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
        private readonly AppDbContext _context;

        public TreasuryController(AppDbContext context)
        {
            _context = context;
        }

        private const string Income = "INCOME";
        private const string Expense = "EXPENSE";
        // Límite de la columna decimal(18,2)
        private const decimal MaxAmount = 9999999999999999.99m;

        // 1. Ver Billeteras y Saldos
        [HttpGet("wallets")]
        public async Task<ActionResult<IEnumerable<WalletDto>>> GetWallets()
        {
            var wallets = await _context.Wallets.Where(w => w.IsActive).ToListAsync();
            return wallets.Select(WalletDto.From).ToList();
        }

        // 2. Crear Nueva Billetera
        [HttpPost("wallets")]
        public async Task<ActionResult<WalletDto>> PostWallet(CreateWalletRequest request)
        {
            var wallet = new Wallet
            {
                Id = Guid.NewGuid(),
                Name = request.Name.Trim(),
                Type = string.IsNullOrWhiteSpace(request.Type) ? "CASH" : request.Type.Trim(),
                Currency = string.IsNullOrWhiteSpace(request.Currency) ? "ARS" : request.Currency.Trim(),
                Balance = 0,
                IsActive = true
            };

            _context.Wallets.Add(wallet);
            await _context.SaveChangesAsync();
            return CreatedAtAction("GetWallets", new { id = wallet.Id }, WalletDto.From(wallet));
        }

        // 3. REGISTRAR MOVIMIENTO
        [HttpPost("transactions")]
        public async Task<ActionResult<FinancialTransaction>> PostTransaction(CreateTransactionRequest request)
        {
            var type = request.Type?.Trim().ToUpperInvariant();
            if (type != Income && type != Expense)
            {
                return BadRequest("Tipo de movimiento inválido. Use INCOME o EXPENSE.");
            }

            var amount = request.Amount;
            if (amount <= 0 || amount > MaxAmount || decimal.Round(amount, 2) != amount)
            {
                return BadRequest("El monto debe ser mayor a cero y tener como máximo 2 decimales.");
            }

            await using var dbTransaction = await _context.Database.BeginTransactionAsync();

            var wallet = await _context.Wallets
                .Where(w => w.Id == request.WalletId)
                .Select(w => new { w.Name })
                .FirstOrDefaultAsync();
            if (wallet == null) return BadRequest("Billetera no encontrada");

            // Control de fondos y actualización en una sola sentencia, para que dos salidas
            // concurrentes no puedan gastar el mismo saldo.
            var updated = type == Income
                ? await _context.Wallets
                    .Where(w => w.Id == request.WalletId)
                    .ExecuteUpdateAsync(s => s.SetProperty(w => w.Balance, w => w.Balance + amount))
                : await _context.Wallets
                    .Where(w => w.Id == request.WalletId && w.Balance >= amount)
                    .ExecuteUpdateAsync(s => s.SetProperty(w => w.Balance, w => w.Balance - amount));

            if (updated == 0)
            {
                return BadRequest($"Fondos insuficientes en {wallet.Name}.");
            }

            var trx = new FinancialTransaction
            {
                Id = Guid.NewGuid(),
                Date = DateTime.UtcNow,
                WalletId = request.WalletId,
                WalletName = wallet.Name,
                Type = type,
                Amount = amount,
                Description = request.Description ?? string.Empty,
                RelatedSupplierInvoiceId = request.RelatedSupplierInvoiceId,
                RelatedSalesInvoiceId = request.RelatedSalesInvoiceId
            };

            _context.FinancialTransactions.Add(trx);

            // 3. Si viene de una factura, actualizar estado
            if (trx.RelatedSupplierInvoiceId != null)
            {
                var inv = await _context.SupplierInvoices.FindAsync(trx.RelatedSupplierInvoiceId);
                // CORRECCIÓN: Usamos Enum para indicar PAGADA
                if (inv != null) inv.Status = InvoiceStatus.Posted; 
            }
            if (trx.RelatedSalesInvoiceId != null)
            {
                var inv = await _context.SalesInvoices.FindAsync(trx.RelatedSalesInvoiceId);
                // CORRECCIÓN: Si SalesInvoice usa string, dejamos string. Si usa Enum, cambiamos.
                // Asumiendo que SalesInvoice todavía usa string (no lo cambiamos a Enum hoy):
                if (inv != null) inv.Status = "Paid"; 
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