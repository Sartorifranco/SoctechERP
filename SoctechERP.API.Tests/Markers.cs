namespace SoctechERP.API.Tests;

/// <summary>
/// Fixed rows the fixture rewrites before every test. Identifiers are test data, not secrets.
/// </summary>
public static class Markers
{
    public static readonly Guid EmployeeId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    public static readonly Guid WalletId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    public static readonly Guid ProjectId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    public static readonly Guid ProductId = Guid.Parse("44444444-4444-4444-4444-444444444444");
    public static readonly Guid ProductStockId = Guid.Parse("44444444-4444-4444-4444-444444444445");
    public static readonly Guid ProviderId = Guid.Parse("55555555-5555-5555-5555-555555555555");
    public static readonly Guid PurchaseOrderId = Guid.Parse("66666666-6666-6666-6666-666666666666");
    public static readonly Guid PurchaseOrderItemId = Guid.Parse("66666666-6666-6666-6666-666666666667");
    public static readonly Guid WorkLogId = Guid.Parse("77777777-7777-7777-7777-777777777777");
    public static readonly Guid CertificateId = Guid.Parse("88888888-8888-8888-8888-888888888888");
    public static readonly Guid ContractorId = Guid.Parse("99999999-9999-9999-9999-999999999999");
    public static readonly Guid ContractorJobId = Guid.Parse("99999999-9999-9999-9999-999999999991");
    public static readonly Guid CompanyId = Guid.Parse("cccccccc-cccc-cccc-cccc-ccccccccccc1");
    public static readonly Guid BranchId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    public static readonly Guid WarehouseId = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");

    public static readonly Guid SuperAdminId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaa01");
    public static readonly Guid HrUserId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaa02");
    public static readonly Guid TreasuryUserId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaa03");
    public static readonly Guid ProjectsUserId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaa04");
    public static readonly Guid StockInUserId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaa05");
    public static readonly Guid StockOutUserId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaa06");
    public static readonly Guid PurchasingUserId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaa07");
    public static readonly Guid SalesUserId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaa08");
    public static readonly Guid DashboardUserId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaa09");
    public static readonly Guid AdminModuleUserId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaa0a");
    public static readonly Guid PlainUserId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaa0b");
    public static readonly Guid RoleAdminUserId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaa0c");

    public const string Address = "Calle Reserva 4242";
    public const string SalaryText = "424242.5";
    public const string BalanceText = "424242.42";
    public const string Password = "placeholder";
    public const string ProductSku = "AUTHZ-SKU";

    public const string SuperAdmin = "authz-super";
    public const string HrUser = "authz-hr";
    public const string TreasuryUser = "authz-treasury";
    public const string ProjectsUser = "authz-projects";
    public const string StockInUser = "authz-stock-in";
    public const string StockOutUser = "authz-stock-out";
    public const string PurchasingUser = "authz-purchasing";
    public const string SalesUser = "authz-sales";
    public const string DashboardUser = "authz-dashboard";
    public const string AdminModuleUser = "authz-admin-module";
    public const string PlainUser = "authz-plain";
    public const string RoleAdminUser = "authz-role-admin";

    public const string ModHr = "HR";
    public const string ModTreasury = "TREASURY";
    public const string ModProjects = "PROJECTS";
    public const string ModStockIn = "STOCK_IN";
    public const string ModStockOut = "STOCK_OUT";
    public const string ModPurchasing = "PURCHASE_ORDERS";
    public const string ModSales = "SALES";
    public const string ModDashboard = "DASHBOARD";
    public const string ModAdmin = "ADMIN_USERS";
    public const string ModAuthenticated = "AUTHENTICATED";
    public const string ModSuperAdmin = "SUPERADMIN";
    public const string ModStockEither = "STOCK_EITHER";
}
