using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SoctechERP.API.Data;

#nullable disable

namespace SoctechERP.API.Migrations
{
    /// <summary>
    /// A supplier bill (provider + invoice number) may exist only once unless it is voided.
    /// The number is compared ignoring case and whitespace. Raw SQL because EF Core cannot
    /// model an expression index, so this index is not part of the model snapshot.
    /// </summary>
    [DbContext(typeof(AppDbContext))]
    [Migration("20261205120000_UniqueOpenSupplierInvoiceNumber")]
    public partial class UniqueOpenSupplierInvoiceNumber : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                CREATE UNIQUE INDEX "IX_SupplierInvoices_ProviderId_InvoiceNumber_Open"
                ON "SupplierInvoices" ("ProviderId", upper(regexp_replace("InvoiceNumber", '\s', '', 'g')))
                WHERE "Status" <> 'Voided';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_SupplierInvoices_ProviderId_InvoiceNumber_Open";""");
        }
    }
}
