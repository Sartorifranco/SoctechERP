using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SoctechERP.API.Data;
using SoctechERP.API.Models;

namespace SoctechERP.API.Controllers
{
    // Solo los datos que carga el usuario. Fecha, estado, número, CAE e importes calculados los pone el servidor.
    public class SalesInvoiceRequest
    {
        public string InvoiceType { get; set; } = "A";
        public string SalePoint { get; set; } = "0001";

        [Required]
        public string ClientName { get; set; } = string.Empty;
        public string ClientCuit { get; set; } = string.Empty;

        public Guid ProjectId { get; set; }
        public string Concept { get; set; } = string.Empty;

        public decimal NetAmount { get; set; }
        public decimal VatPercentage { get; set; } = 21;
        public decimal RetainagePercentage { get; set; } = 0;
    }

    [Route("api/[controller]")]
    [ApiController]
    public class SalesInvoicesController : ControllerBase
    {
        private static readonly decimal[] AllowedVatPercentages = { 0m, 10.5m, 21m };
        private static readonly string[] AllowedInvoiceTypes = { "A", "B", "C" };

        // Máximo representable en las columnas decimal(18,2)
        private const decimal MaxStoredAmount = 9_999_999_999_999_999.99m;

        private readonly AppDbContext _context;

        public SalesInvoicesController(AppDbContext context)
        {
            _context = context;
        }

        // GET: Historial de Facturación
        [HttpGet]
        public async Task<ActionResult<IEnumerable<SalesInvoice>>> GetSalesInvoices()
        {
            return await _context.SalesInvoices.OrderByDescending(x => x.InvoiceDate).ToListAsync();
        }

        // POST: Emitir Factura (Cálculo Automático)
        [HttpPost]
        public async Task<ActionResult<SalesInvoice>> PostSalesInvoice(SalesInvoiceRequest request)
        {
            // 1. Validar datos de entrada
            if (request.NetAmount <= 0 || request.NetAmount != Math.Round(request.NetAmount, 2))
                return BadRequest("El neto debe ser mayor a cero y tener como máximo 2 decimales.");

            if (!AllowedVatPercentages.Contains(request.VatPercentage))
                return BadRequest("La alícuota de IVA debe ser 0%, 10.5% o 21%.");

            if (request.RetainagePercentage < 0 || request.RetainagePercentage > 100
                || request.RetainagePercentage != Math.Round(request.RetainagePercentage, 2))
                return BadRequest("El fondo de reparo debe estar entre 0% y 100%.");

            if (!AllowedInvoiceTypes.Contains(request.InvoiceType))
                return BadRequest("El tipo de factura debe ser A, B o C.");

            // 2. Validar Obra
            var project = await _context.Projects.FindAsync(request.ProjectId);
            if (project == null) return BadRequest("La obra seleccionada no existe.");

            var invoice = new SalesInvoice
            {
                Id = Guid.NewGuid(),
                InvoiceType = request.InvoiceType,
                SalePoint = request.SalePoint,
                InvoiceDate = DateTime.UtcNow,
                ClientName = request.ClientName,
                ClientCuit = request.ClientCuit,
                ProjectId = project.Id,
                ProjectName = project.Name,
                Concept = request.Concept,
                NetAmount = request.NetAmount,
                VatPercentage = request.VatPercentage,
                RetainagePercentage = request.RetainagePercentage,
                Status = "Issued"
            };

            // 3. LÓGICA FINANCIERA AUTOMÁTICA
            // El usuario manda el Neto. Nosotros calculamos el resto.

            // A. IVA
            invoice.VatAmount = Math.Round(invoice.NetAmount * (invoice.VatPercentage / 100), 2, MidpointRounding.AwayFromZero);

            // B. Total de la Factura (Legal)
            if (invoice.NetAmount > MaxStoredAmount - invoice.VatAmount)
                return BadRequest("El importe de la factura excede el máximo permitido.");
            invoice.GrossTotal = invoice.NetAmount + invoice.VatAmount;

            // C. Fondo de Reparo (Retención de Garantía)
            // Se calcula sobre el Neto.
            invoice.RetainageAmount = Math.Round(invoice.NetAmount * (invoice.RetainagePercentage / 100), 2, MidpointRounding.AwayFromZero);

            // D. Monto a Cobrar (Lo que entra al banco)
            // Total Factura - Fondo de Reparo
            invoice.CollectibleAmount = invoice.GrossTotal - invoice.RetainageAmount;

            // 4. Simulación de AFIP (CAE)
            invoice.InvoiceNumber = new Random().Next(100, 9999).ToString("D8"); // Simula número 00000123
            invoice.CAE = "74123456789123"; // Simulado
            invoice.VtoCAE = DateTime.Now.AddDays(10);

            _context.SalesInvoices.Add(invoice);
            await _context.SaveChangesAsync();

            return CreatedAtAction("GetSalesInvoices", new { id = invoice.Id }, invoice);
        }

        // BI: ¿Cuánto dinero tenemos retenido en la calle? (Fondo de Reparo acumulado)
        [HttpGet("retained-balance")]
        public async Task<ActionResult<decimal>> GetTotalRetained()
        {
            return await _context.SalesInvoices.SumAsync(x => x.RetainageAmount);
        }
    }
}
