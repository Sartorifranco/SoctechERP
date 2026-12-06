using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace SoctechERP.API.Services
{
    public class AiInvoiceScanner
    {
        // TU CLAVE (La misma del chat)
        private readonly string _apiKey = "AIzaSyAfjsPjApA__1GkGPHD4nZL_med05sWItw"; 

        public const long MaxImageBytes = 4 * 1024 * 1024;
        public const long MaxRequestBytes = MaxImageBytes + 64 * 1024;

        private static readonly string[] HeicBrands = { "heic", "heix", "hevc", "hevx", "heim", "heis", "hevm", "hevs" };
        private static readonly string[] HeifBrands = { "mif1", "msf1" };

        private readonly IHttpClientFactory _httpClientFactory;

        public AiInvoiceScanner(IHttpClientFactory httpClientFactory)
        {
            _httpClientFactory = httpClientFactory;
        }

        // Devuelve null si el archivo no es una imagen soportada (según su contenido, no su nombre).
        public static async Task<InvoiceImage?> ReadImageAsync(IFormFile file)
        {
            if (file.Length <= 0 || file.Length > MaxImageBytes) return null;

            var bytes = new byte[file.Length];
            await using (var stream = file.OpenReadStream())
            {
                await stream.ReadExactlyAsync(bytes);
            }

            var mimeType = DetectImageMimeType(bytes);
            return mimeType == null ? null : new InvoiceImage(file.FileName, mimeType, bytes);
        }

        private static string? DetectImageMimeType(ReadOnlySpan<byte> data)
        {
            if (data.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return "image/png";
            if (data.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF })) return "image/jpeg";
            if (data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8) && data[8..12].SequenceEqual("WEBP"u8)) return "image/webp";
            if (data.Length >= 12 && data[4..8].SequenceEqual("ftyp"u8))
            {
                var brand = Encoding.ASCII.GetString(data[8..12]);
                if (HeicBrands.Contains(brand)) return "image/heic";
                if (HeifBrands.Contains(brand)) return "image/heif";
            }
            return null;
        }

        public async Task<ScanResult?> ScanInvoice(InvoiceImage image)
        {
            try 
            {
                Console.WriteLine($"[SCANNER] Enviando imagen: {image.FileName} como {image.MimeType}");

                // 3. URL Gemini
                string url = $"https://generativelanguage.googleapis.com/v1beta/models/gemini-flash-latest:generateContent?key={_apiKey}";

                // 4. Prompt Estricto
                var requestBody = new
                {
                    contents = new[]
                    {
                        new
                        {
                            parts = new object[]
                            {
                                new { text = "Analiza esta imagen. IMPORTANTE: Responde ÚNICAMENTE con un JSON crudo. NO uses bloques de código markdown (```json). El JSON debe tener: providerName, invoiceNumber, date (YYYY-MM-DD), totalAmount (decimal), netAmount, vatAmount y items array." },
                                // byte[] se serializa como Base64 directamente, sin una copia intermedia en string
                                new { inline_data = new { mime_type = image.MimeType, data = image.Bytes } }
                            }
                        }
                    }
                };

                var client = _httpClientFactory.CreateClient(GeminiHttp.ClientName);
                var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(requestBody));
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };

                // 5. Enviar a Google
                var response = await client.PostAsync(url, content);
                var jsonString = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode) 
                {
                    Console.WriteLine($"[ERROR HTTP GOOGLE] {response.StatusCode}: {jsonString}");
                    return null;
                }

                // 6. Parsear respuesta con cirugía
                using var doc = JsonDocument.Parse(jsonString);
                
                if (!doc.RootElement.TryGetProperty("candidates", out var candidates)) return null;
                if (candidates.GetArrayLength() == 0) return null;

                var rawText = candidates[0]
                                .GetProperty("content").GetProperty("parts")[0]
                                .GetProperty("text").GetString();

                if (rawText != null)
                {
                    Console.WriteLine($"[IA RAW]: {rawText}"); // Debug

                    // Limpieza de Markdown y búsqueda de llaves
                    rawText = rawText.Replace("```json", "").Replace("```", "").Trim();
                    
                    int firstBrace = rawText.IndexOf('{');
                    int lastBrace = rawText.LastIndexOf('}');

                    if (firstBrace >= 0 && lastBrace > firstBrace)
                    {
                        rawText = rawText.Substring(firstBrace, lastBrace - firstBrace + 1);
                    }

                    var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                    return JsonSerializer.Deserialize<ScanResult>(rawText, options);
                }
                return null;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[EXCEPCION FATAL SCANNER]: {ex.Message}");
                return null;
            }
        }
    }

    // Modelos
    public sealed record InvoiceImage(string FileName, string MimeType, byte[] Bytes);

    public class ScanResult
    {
        public string? ProviderName { get; set; }
        public string? InvoiceNumber { get; set; }
        public string? Date { get; set; }
        public decimal TotalAmount { get; set; }
        public decimal NetAmount { get; set; }
        public decimal VatAmount { get; set; }
        public List<ScanItem> Items { get; set; } = new List<ScanItem>();
    }

    public class ScanItem
    {
        public string? Description { get; set; }
        public decimal Quantity { get; set; }
        public decimal UnitPrice { get; set; }
        public decimal Total { get; set; }
    }
}