using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;
using Microsoft.EntityFrameworkCore;

namespace SoctechERP.API.Services
{
    public class PurchaseValidationService
    {
        private readonly AppDbContext _context;
        private const decimal TOLERANCE_PERCENT = 0.02m; // 2% tolerancia automática

        // Estados que ya consumen cantidad de la OC (cuentan como deuda o ya se pagaron)
        private static readonly InvoiceStatus[] BilledStatuses =
        {
            InvoiceStatus.MatchedOK,
            InvoiceStatus.ApprovedByManager,
            InvoiceStatus.Posted
        };

        public PurchaseValidationService(AppDbContext context)
        {
            _context = context;
        }

        public async Task<InvoiceStatus> ValidateInvoiceAsync(Guid invoiceId)
        {
            await using var tx = await _context.Database.BeginTransactionAsync();

            var invoice = await _context.SupplierInvoices
                                .Include(i => i.Items)
                                .FirstOrDefaultAsync(i => i.Id == invoiceId);

            if (invoice == null) throw new Exception("Factura no encontrada");

            // Limpiamos errores viejos (re-intento)
            var oldExceptions = _context.InvoiceExceptions.Where(e => e.SupplierInvoiceId == invoiceId);
            _context.InvoiceExceptions.RemoveRange(oldExceptions);

            var exceptions = new List<InvoiceException>();

            void Block(VarianceType type, string itemName, decimal expected, decimal actual, string description)
            {
                exceptions.Add(new InvoiceException
                {
                    Id = Guid.NewGuid(),
                    SupplierInvoiceId = invoice.Id,
                    Type = type,
                    ItemName = itemName,
                    ExpectedValue = expected,
                    ActualValue = actual,
                    VarianceTotalAmount = actual - expected,
                    Description = description
                });
            }

            PurchaseOrder? po = null;
            if (invoice.RelatedPurchaseOrderId is Guid poId)
            {
                // Serializa validaciones contra la misma OC para que el saldo consumido no se lea dos veces
                await _context.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT 1 FROM \"PurchaseOrders\" WHERE \"Id\" = {poId} FOR UPDATE");

                po = await _context.PurchaseOrders
                            .Include(p => p.Items)
                            .FirstOrDefaultAsync(p => p.Id == poId);
            }

            if (invoice.RelatedPurchaseOrderId == null)
            {
                Block(VarianceType.TotalAmount, "Sin orden de compra", 0m, invoice.TotalAmount,
                    "Factura sin orden de compra vinculada. Requiere aprobación gerencial.");
            }
            else if (po == null)
            {
                Block(VarianceType.TotalAmount, "Orden de compra inexistente", 0m, invoice.TotalAmount,
                    "La orden de compra indicada no existe.");
            }
            else
            {
                await MatchAgainstOrderAsync(invoice, po, Block);
            }

            _context.InvoiceExceptions.AddRange(exceptions);
            invoice.Status = exceptions.Count > 0 ? InvoiceStatus.BlockedByVariance : InvoiceStatus.MatchedOK;

            await _context.SaveChangesAsync();
            await tx.CommitAsync();
            return invoice.Status;
        }

        private async Task MatchAgainstOrderAsync(
            SupplierInvoice invoice,
            PurchaseOrder po,
            Action<VarianceType, string, decimal, decimal, string> block)
        {
            if (po.ProviderId != invoice.ProviderId)
            {
                block(VarianceType.TotalAmount, "Proveedor", 0m, invoice.TotalAmount,
                    "El proveedor de la factura no coincide con el de la orden de compra.");
            }

            if (invoice.Items.Count == 0)
            {
                block(VarianceType.TotalAmount, "Sin ítems", 0m, invoice.TotalAmount,
                    "La factura no detalla ítems para comparar contra la orden de compra.");
            }

            // Cantidad ya facturada contra esta OC por otras facturas aceptadas
            var billedByProduct = await _context.SupplierInvoices
                .Where(i => i.RelatedPurchaseOrderId == po.Id
                            && i.Id != invoice.Id
                            && BilledStatuses.Contains(i.Status))
                .SelectMany(i => i.Items)
                .GroupBy(it => it.ProductId)
                .Select(g => new { ProductId = g.Key, Quantity = g.Sum(it => it.Quantity) })
                .ToDictionaryAsync(x => x.ProductId, x => x.Quantity);

            decimal acceptedTotal = 0m;

            foreach (var line in invoice.Items)
            {
                decimal lineValue = Math.Round(line.Quantity * line.UnitPrice, 2, MidpointRounding.AwayFromZero);
                acceptedTotal += lineValue;

                if (line.Quantity <= 0 || line.UnitPrice < 0)
                {
                    block(VarianceType.Quantity, line.Description, 0m, line.Quantity,
                        "Cantidad o precio inválido.");
                }

                if (line.TotalLineAmount != lineValue)
                {
                    block(VarianceType.TotalAmount, line.Description, lineValue, line.TotalLineAmount,
                        "El importe de la línea no coincide con cantidad x precio.");
                }

                var orderLines = po.Items.Where(p => p.ProductId == line.ProductId).ToList();
                if (orderLines.Count == 0)
                {
                    block(VarianceType.Quantity, line.Description, 0m, lineValue,
                        "Producto no incluido en la orden de compra.");
                    continue;
                }

                // LÓGICA 3-WAY MATCH
                decimal orderPrice = orderLines.Max(p => p.UnitPrice);
                decimal maxPrice = orderPrice * (1 + TOLERANCE_PERCENT);

                if (line.UnitPrice > maxPrice)
                {
                    decimal impact = (line.UnitPrice - orderPrice) * line.Quantity;
                    block(VarianceType.Price, line.Description, orderPrice, line.UnitPrice,
                        $"Precio excede tolerancia. Impacto: ${impact}");
                }
            }

            foreach (var group in invoice.Items.GroupBy(i => i.ProductId))
            {
                var orderLines = po.Items.Where(p => p.ProductId == group.Key).ToList();
                if (orderLines.Count == 0) continue;

                decimal ordered = orderLines.Sum(p => (decimal)p.Quantity);
                decimal alreadyBilled = billedByProduct.TryGetValue(group.Key, out var q) ? q : 0m;
                decimal invoiced = group.Sum(i => i.Quantity);

                if (alreadyBilled + invoiced > ordered)
                {
                    block(VarianceType.Quantity, group.First().Description, ordered - alreadyBilled, invoiced,
                        "Cantidad facturada supera la pendiente en la orden de compra.");
                }
            }

            if (invoice.TotalAmount != acceptedTotal)
            {
                block(VarianceType.TotalAmount, "Total", acceptedTotal, invoice.TotalAmount,
                    "El total de la factura no coincide con la suma de los ítems.");
            }
        }

        public async Task ApproveExceptionAsync(Guid exceptionId, string userId, string comments)
        {
            var exception = await _context.InvoiceExceptions.FindAsync(exceptionId);
            if (exception == null) return;

            exception.IsResolved = true;
            if (Guid.TryParse(userId, out Guid uid)) exception.ResolvedByUserId = uid;
            exception.ResolvedAt = DateTime.UtcNow;
            exception.ManagerComment = comments;

            // Verificamos si quedan más problemas pendientes
            bool pendingIssues = await _context.InvoiceExceptions
                .AnyAsync(e => e.SupplierInvoiceId == exception.SupplierInvoiceId && !e.IsResolved);

            if (!pendingIssues)
            {
                var invoice = await _context.SupplierInvoices.FindAsync(exception.SupplierInvoiceId);
                if(invoice != null) invoice.Status = InvoiceStatus.ApprovedByManager;
            }

            await _context.SaveChangesAsync();
        }
    }
}
