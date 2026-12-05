using System.ComponentModel.DataAnnotations;

namespace SoctechERP.API.Models
{
    // Sin saldo: toda billetera nace en cero y solo se mueve con movimientos registrados.
    public class CreateWalletRequest
    {
        [Required]
        [StringLength(200)]
        public string Name { get; set; } = string.Empty;

        public string? Type { get; set; }

        public string? Currency { get; set; }
    }

    public class CreateTransactionRequest
    {
        public Guid WalletId { get; set; }

        public string? Type { get; set; }

        public decimal Amount { get; set; }

        public string? Description { get; set; }

        public Guid? RelatedSupplierInvoiceId { get; set; }
        public Guid? RelatedSalesInvoiceId { get; set; }
    }

    public record WalletDto(Guid Id, string Name, string Type, string Currency, decimal Balance, bool IsActive)
    {
        public static WalletDto From(Wallet wallet) =>
            new(wallet.Id, wallet.Name, wallet.Type, wallet.Currency, wallet.Balance, wallet.IsActive);
    }
}
