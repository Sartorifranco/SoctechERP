using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SoctechERP.API.Services;

namespace SoctechERP.API.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    [Authorize]
    public class AiController : ControllerBase
    {
        public const int MaxQuestionLength = 2000;

        private readonly AiAssistant _aiAssistant;
        private readonly AiInvoiceScanner _scanner;

        // INYECCIÓN DE DEPENDENCIAS:
        // Aquí recibimos los servicios que registraste en Program.cs
        public AiController(AiAssistant aiAssistant, AiInvoiceScanner scanner)
        {
            _aiAssistant = aiAssistant;
            _scanner = scanner;
        }

        [HttpPost("chat")]
        [AiRateLimit(AiRateLimiting.Chat)]
        [RequestSizeLimit(16 * 1024)]
        public async Task<IActionResult> Chat([FromBody] ChatRequest request)
        {
            if (string.IsNullOrEmpty(request.Question))
                return BadRequest("La pregunta no puede estar vacía.");

            if (request.Question.Length > MaxQuestionLength)
                return BadRequest($"La pregunta no puede superar los {MaxQuestionLength} caracteres.");

            // Llamamos a Jarvis
            var response = await _aiAssistant.AskJarvis(request.Question);
            return Ok(new { answer = response });
        }

        [HttpPost("scan-invoice")]
        [AiRateLimit(AiRateLimiting.Scan)]
        [RequestSizeLimit(AiInvoiceScanner.MaxRequestBytes)]
        [RequestFormLimits(MultipartBodyLengthLimit = AiInvoiceScanner.MaxRequestBytes)]
        public async Task<IActionResult> ScanInvoice(IFormFile file)
        {
            if (file == null || file.Length == 0)
                return BadRequest("No se subió ninguna imagen.");

            if (file.Length > AiInvoiceScanner.MaxImageBytes)
                return StatusCode(StatusCodes.Status413PayloadTooLarge, "La imagen supera el tamaño máximo permitido.");

            var image = await AiInvoiceScanner.ReadImageAsync(file);
            if (image == null)
                return StatusCode(StatusCodes.Status415UnsupportedMediaType, "Solo se aceptan imágenes PNG, JPEG, WEBP o HEIC.");

            var result = await _scanner.ScanInvoice(image);
            
            if (result == null)
                return StatusCode(500, "La IA no pudo leer la factura. Intenta con una imagen más clara.");

            return Ok(result);
        }
    }

    public class ChatRequest
    {
        public string Question { get; set; } = string.Empty;
    }
}
