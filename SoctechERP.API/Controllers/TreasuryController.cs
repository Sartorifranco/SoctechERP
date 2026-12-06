using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums; // <--- NECESARIO

namespace SoctechERP.API.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class TreasuryController : ControllerBase
    {
        private const string Income = "INCOME";
        private const string Expense = "EXPENSE";
        private const string SalesInvoiceIssued = "Issued";
        private const string SalesInvoicePaid = "Paid";

        private readonly AppDbContext _context;

        public TreasuryController(AppDbContext context)
        {
            _context = context;
        }

        // 1. Ver Billeteras y Saldos
        [HttpGet("wallets")]
        public async Task<ActionResult<IEnumerable<Wallet>>> GetWallets()
        {
            return await _context.Wallets.Where(w => w.IsActive).ToListAsync();
        }

        // 2. Crear Nueva Billetera
        [HttpPost("wallets")]
        public async Task<ActionResult<Wallet>> PostWallet(Wallet wallet)
        {
            wallet.Id = Guid.NewGuid();
            _context.Wallets.Add(wallet);
            await _context.SaveChangesAsync();
            return CreatedAtAction("GetWallets", new { id = wallet.Id }, wallet);
        }

        // 3. REGISTRAR MOVIMIENTO
        [HttpPost("transactions")]
        public async Task<ActionResult<FinancialTransaction>> PostTransaction(FinancialTransaction trx)
        {
            if (trx.Type != Income && trx.Type != Expense)
            {
                return BadRequest("Tipo de movimiento inválido. Use INCOME o EXPENSE.");
            }
            // Amount se persiste como decimal(18,2): un monto con más decimales se redondearía al guardar.
            if (trx.Amount <= 0 || decimal.Round(trx.Amount, 2) != trx.Amount)
            {
                return BadRequest("El monto debe ser mayor a cero y tener como máximo dos decimales.");
            }

            // Las filas involucradas se bloquean (FOR UPDATE) para que el estado validado
            // y los pagos ya aplicados no cambien hasta confirmar este movimiento.
            await using var dbTransaction = await _context.Database.BeginTransactionAsync();

            var wallet = (await _context.Wallets
                .FromSqlInterpolated($@"SELECT * FROM ""Wallets"" WHERE ""Id"" = {trx.WalletId} FOR UPDATE")
                .ToListAsync()).SingleOrDefault();
            if (wallet == null) return BadRequest("Billetera no encontrada");

            // Validar Saldo si es salida
            if (trx.Type == Expense && wallet.Balance < trx.Amount)
            {
                return BadRequest($"Fondos insuficientes en {wallet.Name}. Saldo: {wallet.Balance}");
            }

            // Una factura de proveedor solo se paga con un egreso, y solo si está aprobada.
            SupplierInvoice? supplierInvoice = null;
            if (trx.Type == Expense && trx.RelatedSupplierInvoiceId is Guid supplierInvoiceId)
            {
                supplierInvoice = (await _context.SupplierInvoices
                    .FromSqlInterpolated($@"SELECT * FROM ""SupplierInvoices"" WHERE ""Id"" = {supplierInvoiceId} FOR UPDATE")
                    .ToListAsync()).SingleOrDefault();
                if (supplierInvoice == null) return BadRequest("Factura de proveedor no encontrada");
                if (supplierInvoice.Status != InvoiceStatus.MatchedOK &&
                    supplierInvoice.Status != InvoiceStatus.ApprovedByManager)
                {
                    return BadRequest($"La factura {supplierInvoice.InvoiceNumber} no está aprobada para pago (estado: {supplierInvoice.Status}).");
                }
            }

            // Una factura de venta solo se cobra con un ingreso, y solo si está emitida.
            SalesInvoice? salesInvoice = null;
            if (trx.Type == Income && trx.RelatedSalesInvoiceId is Guid salesInvoiceId)
            {
                salesInvoice = (await _context.SalesInvoices
                    .FromSqlInterpolated($@"SELECT * FROM ""SalesInvoices"" WHERE ""Id"" = {salesInvoiceId} FOR UPDATE")
                    .ToListAsync()).SingleOrDefault();
                if (salesInvoice == null) return BadRequest("Factura de venta no encontrada");
                if (salesInvoice.Status != SalesInvoiceIssued)
                {
                    return BadRequest($"La factura de venta {salesInvoice.InvoiceNumber} no está pendiente de cobro (estado: {salesInvoice.Status}).");
                }
            }

            // 1. Impactar Saldo
            if (trx.Type == Income) wallet.Balance += trx.Amount;
            else wallet.Balance -= trx.Amount;

            // 2. Guardar Transacción
            trx.Id = Guid.NewGuid();
            trx.WalletName = wallet.Name;
            trx.Date = DateTime.UtcNow;

            _context.FinancialTransactions.Add(trx);

            // 3. Cancelar la factura solo cuando lo aplicado cubre el saldo
            if (supplierInvoice != null)
            {
                var alreadyPaid = await _context.FinancialTransactions
                    .Where(t => t.RelatedSupplierInvoiceId == supplierInvoice.Id && t.Type == Expense && t.Amount > 0)
                    .SumAsync(t => t.Amount);
                if (alreadyPaid + trx.Amount >= supplierInvoice.TotalAmount)
                {
                    supplierInvoice.Status = InvoiceStatus.Posted;
                }
            }
            if (salesInvoice != null)
            {
                var alreadyCollected = await _context.FinancialTransactions
                    .Where(t => t.RelatedSalesInvoiceId == salesInvoice.Id && t.Type == Income && t.Amount > 0)
                    .SumAsync(t => t.Amount);
                if (alreadyCollected + trx.Amount >= salesInvoice.CollectibleAmount)
                {
                    salesInvoice.Status = SalesInvoicePaid;
                }
            }

            await _context.SaveChangesAsync();
            await dbTransaction.CommitAsync();

            return Ok(trx);
        }

        // 4. Ver Movimientos
        [HttpGet("transactions")]
        public async Task<ActionResult<IEnumerable<FinancialTransaction>>> GetTransactions()
        {
            return await _context.FinancialTransactions
                                 .OrderByDescending(t => t.Date)
                                 .Take(50)
                                 .ToListAsync();
        }
    }
}