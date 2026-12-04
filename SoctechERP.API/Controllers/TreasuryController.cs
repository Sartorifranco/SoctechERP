using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums; // <--- NECESARIO
using SoctechERP.API.Security;

namespace SoctechERP.API.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize(Policy = TreasuryAccessHandler.PolicyName)]
    public class TreasuryController : ControllerBase
    {
        private const string Income = "INCOME";
        private const string Expense = "EXPENSE";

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
            if (!IsValidAmount(wallet.Balance))
                return BadRequest("El saldo inicial no puede ser negativo y debe tener como máximo dos decimales.");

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
                return BadRequest($"Tipo de movimiento inválido. Use {Income} o {Expense}.");

            if (!IsValidAmount(trx.Amount) || trx.Amount == 0)
                return BadRequest("El monto debe ser mayor a cero y tener como máximo dos decimales.");

            if (trx.RelatedSupplierInvoiceId != null && trx.Type != Expense)
                return BadRequest("Una factura de proveedor sólo puede cancelarse con un egreso.");
            if (trx.RelatedSalesInvoiceId != null && trx.Type != Income)
                return BadRequest("Una factura de venta sólo puede cobrarse con un ingreso.");

            var wallet = await _context.Wallets.FindAsync(trx.WalletId);
            if (wallet == null) return BadRequest("Billetera no encontrada");

            SupplierInvoice? supplierInvoice = null;
            if (trx.RelatedSupplierInvoiceId != null)
            {
                supplierInvoice = await _context.SupplierInvoices.FindAsync(trx.RelatedSupplierInvoiceId);
                if (supplierInvoice == null) return BadRequest("Factura de proveedor no encontrada");
            }

            SalesInvoice? salesInvoice = null;
            if (trx.RelatedSalesInvoiceId != null)
            {
                salesInvoice = await _context.SalesInvoices.FindAsync(trx.RelatedSalesInvoiceId);
                if (salesInvoice == null) return BadRequest("Factura de venta no encontrada");
            }

            // 1. Impactar Saldo
            if (trx.Type == Expense)
            {
                if (wallet.Balance < trx.Amount)
                    return BadRequest($"Fondos insuficientes en {wallet.Name}. Saldo: {wallet.Balance}");
                wallet.Balance -= trx.Amount;
            }
            else
            {
                wallet.Balance += trx.Amount;
            }

            // 2. Guardar Transacción
            var movement = new FinancialTransaction
            {
                Id = Guid.NewGuid(),
                Date = DateTime.UtcNow,
                WalletId = wallet.Id,
                WalletName = wallet.Name,
                Type = trx.Type,
                Amount = trx.Amount,
                Description = trx.Description,
                RelatedSupplierInvoiceId = supplierInvoice?.Id,
                RelatedSalesInvoiceId = salesInvoice?.Id
            };
            _context.FinancialTransactions.Add(movement);

            // 3. Si viene de una factura, actualizar estado
            if (supplierInvoice != null) supplierInvoice.Status = InvoiceStatus.Posted;
            if (salesInvoice != null) salesInvoice.Status = "Paid";

            try
            {
                // Balance es token de concurrencia: si otro movimiento cambió el saldo desde que
                // lo leímos, el UPDATE no afecta filas y no se guarda nada de este movimiento.
                await _context.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                return Conflict($"El saldo de {wallet.Name} cambió durante la operación. Reintente.");
            }

            return Ok(movement);
        }

        private static bool IsValidAmount(decimal amount)
        {
            // La columna es decimal(18,2): un monto con más decimales se redondearía al guardarse.
            return amount >= 0 && decimal.Round(amount, 2) == amount;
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