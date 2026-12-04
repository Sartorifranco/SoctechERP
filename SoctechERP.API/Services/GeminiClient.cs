using System.Text;
using System.Text.Json;

namespace SoctechERP.API.Services
{
    // The API key is read from configuration ("Gemini:ApiKey", e.g. the Gemini__ApiKey environment
    // variable or user-secrets) and must never be committed to the repository.
    public class GeminiClient
    {
        private const string GenerateContentUrl = "https://generativelanguage.googleapis.com/v1beta/models/gemini-flash-latest:generateContent";

        private readonly HttpClient _http;
        private readonly string? _apiKey;

        public GeminiClient(HttpClient http, IConfiguration configuration)
        {
            _http = http;
            _apiKey = configuration["Gemini:ApiKey"];
        }

        public bool IsConfigured => !string.IsNullOrWhiteSpace(_apiKey);

        public async Task<HttpResponseMessage> GenerateContentAsync(object requestBody)
        {
            if (!IsConfigured)
                throw new InvalidOperationException("Gemini:ApiKey no está configurada.");

            using var request = new HttpRequestMessage(HttpMethod.Post, GenerateContentUrl)
            {
                Content = new StringContent(JsonSerializer.Serialize(requestBody), Encoding.UTF8, "application/json")
            };
            // Sent as a header so the key never appears in request URLs or logs.
            request.Headers.Add("x-goog-api-key", _apiKey);

            return await _http.SendAsync(request);
        }
    }
}
