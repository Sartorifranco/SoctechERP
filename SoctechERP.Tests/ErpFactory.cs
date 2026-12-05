using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using SoctechERP.API.Controllers;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;

namespace SoctechERP.Tests;

public sealed class ErpFactory : WebApplicationFactory<AuthController>, IAsyncLifetime
{
    public const string DatabaseName = "soctech_dup_invoice_tests";

    public static string ConnectionString { get; } =
        $"Host=/var/run/postgresql;Username={Environment.UserName};Database={DatabaseName}";

    public SupplierInvoiceInsertGate InsertGate { get; } = new();

    public ErpFactory()
    {
        Environment.SetEnvironmentVariable("ConnectionStrings__DefaultConnection", ConnectionString);
    }

    public async Task InitializeAsync()
    {
        EnsureDatabase();
        using var client = CreateClient();
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var connectionString = db.Database.GetConnectionString() ?? string.Empty;
        if (!connectionString.Contains(DatabaseName, StringComparison.Ordinal))
            throw new InvalidOperationException("The API host is not using the supplier-invoice test database.");

        await db.Database.MigrateAsync();
        await InstallInsertAuditAsync(db);
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await base.DisposeAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:DefaultConnection", ConnectionString);
        builder.ConfigureTestServices(services =>
        {
            var remove = services.Where(d =>
                d.ServiceType == typeof(DbContextOptions<AppDbContext>) ||
                d.ServiceType == typeof(DbContextOptions) ||
                d.ServiceType == typeof(AppDbContext)).ToList();
            foreach (var descriptor in remove)
                services.Remove(descriptor);

            services.AddDbContext<AppDbContext>(options =>
                options.UseNpgsql(ConnectionString).AddInterceptors(InsertGate));
        });
    }

    public async Task ResetAsync()
    {
        InsertGate.Disarm();
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlRawAsync("DELETE FROM supplier_invoice_insert_audit");
        await db.InvoiceExceptions.ExecuteDeleteAsync();
        await db.SupplierInvoiceItems.ExecuteDeleteAsync();
        await db.SupplierInvoices.ExecuteDeleteAsync();
        await db.FinancialTransactions.ExecuteDeleteAsync();
        await db.PurchaseOrderItems.ExecuteDeleteAsync();
        await db.PurchaseOrders.ExecuteDeleteAsync();
        await db.SalesInvoices.ExecuteDeleteAsync();
        await db.Wallets.ExecuteDeleteAsync();

        // GetKpis sums wallets, this month's sales, and matched bills. Each SQL SUM
        // errors when its set is empty, so the debt total is only returned once
        // those other totals have a row. A zero bill keeps that sum at zero.
        var today = DateTime.UtcNow;
        db.Wallets.Add(new Wallet { Name = "Caja", Balance = 0m });
        db.SalesInvoices.Add(new SalesInvoice
        {
            ClientName = "Seed",
            ClientCuit = "0",
            ProjectName = "Seed",
            Concept = "Seed",
            InvoiceDate = today,
            GrossTotal = 0m
        });
        db.SupplierInvoices.Add(new SupplierInvoice
        {
            InvoiceNumber = "SEED-ZERO",
            ProviderId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
            ProviderName = "Seed",
            Status = InvoiceStatus.MatchedOK,
            TotalAmount = 0m,
            InvoiceDate = today,
            DueDate = today
        });
        await db.SaveChangesAsync();
    }

    public async Task<IReadOnlyList<SupplierInvoice>> BillsAsync(Guid providerId, string invoiceNumber)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.SupplierInvoices
            .AsNoTracking()
            .Include(i => i.Items)
            .Where(i => i.ProviderId == providerId && i.InvoiceNumber == invoiceNumber)
            .ToListAsync();
    }

    public async Task<int> CommittedInsertsAsync(Guid providerId, string invoiceNumber)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var counts = await db.Database.SqlQueryRaw<int>(
            """
            SELECT COUNT(*)::int AS "Value"
            FROM supplier_invoice_insert_audit
            WHERE provider_id = {0} AND invoice_number = {1}
            """,
            providerId,
            invoiceNumber).ToListAsync();
        return counts.Single();
    }

    public async Task<Guid> SingleExceptionIdAsync(Guid invoiceId)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.InvoiceExceptions
            .Where(e => e.SupplierInvoiceId == invoiceId)
            .Select(e => e.Id)
            .SingleAsync();
    }

    public async Task<(Guid Id, string Role, int Permissions)> UserAsync(string username)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await db.Users
            .Where(u => u.Username == username)
            .Select(u => new { u.Id, u.Role })
            .SingleAsync();
        var permissions = await db.UserPermissions.CountAsync(p => p.UserId == user.Id && p.IsEnabled);
        return (user.Id, user.Role, permissions);
    }

    public async Task SetStatusAsync(Guid invoiceId, InvoiceStatus status)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var invoice = await db.SupplierInvoices.SingleAsync(i => i.Id == invoiceId);
        invoice.Status = status;
        await db.SaveChangesAsync();
    }

    private static void EnsureDatabase()
    {
        var admin = $"Host=/var/run/postgresql;Username={Environment.UserName};Database=postgres";
        using var connection = new NpgsqlConnection(admin);
        try
        {
            connection.Open();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "These tests need PostgreSQL listening on the local socket with peer auth for the current user. " +
                "Create that role and start the server, then run dotnet test again.",
                ex);
        }

        using var exists = new NpgsqlCommand("SELECT 1 FROM pg_database WHERE datname = @name", connection);
        exists.Parameters.AddWithValue("name", DatabaseName);
        if (exists.ExecuteScalar() is not null)
            return;

        using var create = new NpgsqlCommand($"CREATE DATABASE \"{DatabaseName}\"", connection);
        create.ExecuteNonQuery();
    }

    private static async Task InstallInsertAuditAsync(AppDbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS supplier_invoice_insert_audit (
                invoice_id uuid NOT NULL,
                invoice_number text NOT NULL,
                provider_id uuid NOT NULL
            )
            """);
        await db.Database.ExecuteSqlRawAsync(
            """
            CREATE OR REPLACE FUNCTION supplier_invoice_insert_audit_fn()
            RETURNS trigger
            LANGUAGE plpgsql
            AS $fn$
            BEGIN
                INSERT INTO supplier_invoice_insert_audit (invoice_id, invoice_number, provider_id)
                VALUES (NEW."Id", NEW."InvoiceNumber", NEW."ProviderId");
                RETURN NEW;
            END
            $fn$
            """);
        await db.Database.ExecuteSqlRawAsync(
            """
            DROP TRIGGER IF EXISTS supplier_invoice_insert_audit_trg ON "SupplierInvoices"
            """);
        await db.Database.ExecuteSqlRawAsync(
            """
            CREATE TRIGGER supplier_invoice_insert_audit_trg
            AFTER INSERT ON "SupplierInvoices"
            FOR EACH ROW
            EXECUTE FUNCTION supplier_invoice_insert_audit_fn()
            """);
    }
}
