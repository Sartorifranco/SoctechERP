using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SoctechERP.API.Services;

namespace SoctechERP.API.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class ScanController : ControllerBase
    {
        private readonly AiInvoiceScanner _scanner;

        public ScanController(AiInvoiceScanner scanner)
        {
            _scanner = scanner;
        }

        [HttpPost("invoice")]
        [AiRateLimit(AiRateLimiting.Scan)]
        [RequestSizeLimit(AiInvoiceScanner.MaxRequestBytes)]
        [RequestFormLimits(MultipartBodyLengthLimit = AiInvoiceScanner.MaxRequestBytes)]
        public async Task<ActionResult> ScanInvoice(IFormFile file)
        {
            if (file == null || file.Length == 0) return BadRequest("No se subió archivo");

            if (file.Length > AiInvoiceScanner.MaxImageBytes)
                return StatusCode(StatusCodes.Status413PayloadTooLarge, "La imagen supera el tamaño máximo permitido.");

            var image = await AiInvoiceScanner.ReadImageAsync(file);
            if (image == null)
                return StatusCode(StatusCodes.Status415UnsupportedMediaType, "Solo se aceptan imágenes PNG, JPEG, WEBP o HEIC.");

            // Llamamos a la Inteligencia Artificial
            var result = await _scanner.ScanInvoice(image);

            if (result == null) return StatusCode(500, "La IA no pudo leer la factura o falta configurar la API Key.");

            return Ok(result);
        }
    }
}
