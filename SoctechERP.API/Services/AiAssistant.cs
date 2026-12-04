using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SoctechERP.API.Data;

namespace SoctechERP.API.Services
{
    public class AiAssistant
    {
        private readonly AppDbContext _context;
        private readonly GeminiClient _gemini;

        public AiAssistant(AppDbContext context, GeminiClient gemini)
        {
            _context = context;
            _gemini = gemini;
        }

        public async Task<string> AskJarvis(string userQuestion)
        {
            if (!_gemini.IsConfigured)
                return "El servicio de IA no está configurado (falta Gemini:ApiKey).";

            // 1. INTENTAR OBTENER DATOS DEL ERP (BLINDADO)
            string contextText = "No hay datos del sistema disponibles por error de BD.";
            try 
            {
                var totalCash = await _context.Wallets.SumAsync(w => w.Balance);
                var activeProjects = await _context.Projects.CountAsync(p => p.IsActive);
                contextText = $"Caja actual: ${totalCash:N2}. Obras activas: {activeProjects}.";
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ADVERTENCIA DB]: No se pudo leer la base de datos: {ex.Message}");
                // No retornamos error, seguimos adelante para que al menos la IA responda el saludo
            }

            // 2. LLAMAR A GOOGLE
            try 
            {
                var requestBody = new
                {
                    contents = new[]
                    {
                        new { parts = new[] { new { text = $"Eres el asistente de Soctech ERP. {contextText}\n\nUsuario: {userQuestion}" } } }
                    }
                };

                using var response = await _gemini.GenerateContentAsync(requestBody);
                var jsonString = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode)
                {
                    Console.WriteLine($"[ERROR IA HTTP] {response.StatusCode}: {jsonString}");
                    return $"Error de conexión con Google ({response.StatusCode}).";
                }

                using var doc = JsonDocument.Parse(jsonString);
                if (doc.RootElement.TryGetProperty("candidates", out var candidates) && candidates.GetArrayLength() > 0)
                {
                    return candidates[0].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString()!;
                }
                
                return "La IA no devolvió respuesta.";
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ERROR CRITICO IA]: {ex.Message}");
                return "Error interno en el servicio de IA.";
            }
        }
    }
}