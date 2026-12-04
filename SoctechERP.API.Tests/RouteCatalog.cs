namespace SoctechERP.API.Tests;

/// <summary>
/// Every controller action and the module the server must enforce.
/// SUPERADMIN is a role, not a module code. AUTHENTICATED is any logged-in user.
/// STOCK_EITHER accepts STOCK_IN or STOCK_OUT.
/// Login is intentionally absent: it stays anonymous.
/// </summary>
public sealed record ApiRoute(string Name, string Method, string Path, string Module, string? Json)
{
    public static IReadOnlyList<ApiRoute> All { get; } = Build();

    public static IEnumerable<object[]> AnonymousCases()
    {
        foreach (var route in All)
            yield return new object[] { route.Name, route.Method, route.Path, route.Json ?? "" };
    }

    public static IEnumerable<object[]> WrongModuleCases()
    {
        foreach (var route in All)
        {
            if (route.Module is Markers.ModDashboard or Markers.ModAuthenticated)
                continue;
            yield return new object[] { route.Name, route.Method, route.Path, route.Json ?? "" };
        }
    }

    private static List<ApiRoute> Build()
    {
        var employee = Markers.EmployeeId;
        var wallet = Markers.WalletId;
        var project = Markers.ProjectId;
        var product = Markers.ProductId;
        var provider = Markers.ProviderId;
        var po = Markers.PurchaseOrderId;
        var workLog = Markers.WorkLogId;
        var cert = Markers.CertificateId;
        var contractor = Markers.ContractorId;
        var job = Markers.ContractorJobId;
        var branch = Markers.BranchId;
        var warehouse = Markers.WarehouseId;
        var company = Markers.CompanyId;
        var hr = Markers.HrUserId;
        var plain = Markers.PlainUserId;

        string J(object body) => System.Text.Json.JsonSerializer.Serialize(body);

        return
        [
            new("employees-list", "GET", "/api/Employees", Markers.ModHr, null),
            new("employees-by-id", "GET", $"/api/Employees/{employee}", Markers.ModHr, null),
            new("employees-delete-all", "DELETE", "/api/Employees/delete-all", Markers.ModHr, null),
            new("employees-create", "POST", "/api/Employees", Markers.ModHr, J(new
            {
                firstName = "Nueva",
                lastName = "Persona",
                address = "Otra 1",
                dni = "9",
                cuil = "9",
                email = "n@example.invalid",
                phone = "1",
                negotiatedSalary = 10
            })),
            new("employees-import", "POST-CSV", "/api/Employees/import", Markers.ModHr, null),
            new("wage-scales", "GET", "/api/WageScales", Markers.ModHr, null),
            new("worklogs-list", "GET", "/api/WorkLogs", Markers.ModHr, null),
            new("worklogs-create", "POST", "/api/WorkLogs", Markers.ModHr, J(new
            {
                employeeId = employee,
                projectId = project,
                hoursWorked = 4,
                date = "2026-01-01T00:00:00Z",
                description = "extra"
            })),
            new("worklogs-delete", "DELETE", $"/api/WorkLogs/{workLog}", Markers.ModHr, null),

            new("wallets", "GET", "/api/Treasury/wallets", Markers.ModTreasury, null),
            new("wallet-create", "POST", "/api/Treasury/wallets", Markers.ModTreasury, J(new
            {
                name = "Caja nueva",
                type = "CASH",
                currency = "ARS",
                balance = 1
            })),
            new("transactions-list", "GET", "/api/Treasury/transactions", Markers.ModTreasury, null),
            new("transaction-create", "POST", "/api/Treasury/transactions", Markers.ModTreasury, J(new
            {
                walletId = wallet,
                type = "EXPENSE",
                amount = 15,
                description = "unauthorized"
            })),

            new("projects-list", "GET", "/api/Projects", Markers.ModProjects, null),
            new("projects-by-id", "GET", $"/api/Projects/{project}", Markers.ModProjects, null),
            new("projects-create", "POST", "/api/Projects", Markers.ModProjects, J(new { name = "Obra nueva", address = "X" })),
            new("projects-costs", "GET", $"/api/Projects/{project}/costs", Markers.ModProjects, null),
            new("phases-list", "GET", "/api/ProjectPhases", Markers.ModProjects, null),
            new("phases-create", "POST", "/api/ProjectPhases", Markers.ModProjects, J(new { projectId = project, name = "Fase" })),
            new("certificates-list", "GET", "/api/ProjectCertificates", Markers.ModProjects, null),
            new("certificates-by-project", "GET", $"/api/ProjectCertificates/ByProject/{project}", Markers.ModProjects, null),
            new("certificates-create", "POST", "/api/ProjectCertificates", Markers.ModProjects, J(new
            {
                projectId = project,
                percentage = 5,
                amount = 20,
                note = "nuevo"
            })),
            new("certificates-delete", "DELETE", $"/api/ProjectCertificates/{cert}", Markers.ModProjects, null),
            new("contractors-list", "GET", "/api/Contractors", Markers.ModProjects, null),
            new("contractors-create", "POST", "/api/Contractors", Markers.ModProjects, J(new
            {
                name = "Otro",
                cuit = "20-222",
                phone = "1",
                trade = "Gas"
            })),
            new("jobs-list", "GET", "/api/Contractors/jobs", Markers.ModProjects, null),
            new("jobs-by-project", "GET", $"/api/Contractors/jobs/project/{project}", Markers.ModProjects, null),
            new("jobs-create", "POST", "/api/Contractors/jobs", Markers.ModProjects, J(new
            {
                contractorId = contractor,
                projectId = project,
                description = "nuevo",
                agreedAmount = 10
            })),
            new("jobs-pay", "PUT", $"/api/Contractors/jobs/{job}/pay", Markers.ModProjects, null),
            new("products-list", "GET", "/api/Products", Markers.ModProjects, null),
            new("products-create", "POST", "/api/Products", Markers.ModProjects, J(new { name = "Nuevo", sku = "authz-new-sku", unitPrice = 1, costPrice = 1 })),
            new("warehouses", "GET", "/api/Logistics/warehouses", Markers.ModProjects, null),
            new("warehouses-create", "POST", "/api/Logistics/warehouses", Markers.ModProjects, J(new
            {
                name = "Panol",
                location = "Obra",
                branchId = branch
            })),
            new("stock-detail", "GET", $"/api/Logistics/stock-detail/{product}", Markers.ModProjects, null),
            new("warehouse-inventory", "GET", $"/api/Logistics/warehouse-inventory/{warehouse}", Markers.ModProjects, null),
            new("reports-project-costs", "GET", $"/api/Reports/project-costs/{project}", Markers.ModProjects, null),

            new("purchase-orders", "GET", "/api/PurchaseOrders", Markers.ModPurchasing, null),
            new("purchase-order-by-id", "GET", $"/api/PurchaseOrders/{po}", Markers.ModPurchasing, null),
            new("purchase-order-create", "POST", "/api/PurchaseOrders", Markers.ModPurchasing, J(new { providerId = provider, totalAmount = 10 })),
            new("purchase-order-receive", "PUT", $"/api/PurchaseOrders/{po}/receive", Markers.ModPurchasing, null),
            new("providers-list", "GET", "/api/Providers", Markers.ModPurchasing, null),
            new("providers-create", "POST", "/api/Providers", Markers.ModPurchasing, J(new
            {
                name = "Prov nuevo",
                cuit = "30-999",
                contactName = "c",
                phoneNumber = "1",
                email = "p@example.invalid",
                address = "a"
            })),
            new("supplier-invoices-blocked", "GET", "/api/SupplierInvoices/blocked", Markers.ModPurchasing, null),
            new("supplier-invoices-create", "POST", "/api/SupplierInvoices", Markers.ModPurchasing, J(new
            {
                invoiceNumber = "AUTHZ-1",
                invoiceDate = "2026-01-01T00:00:00Z",
                dueDate = "2026-02-01T00:00:00Z",
                providerId = provider,
                providerName = "Prov",
                netAmount = 10,
                vatAmount = 2,
                otherTaxes = 0,
                totalAmount = 12,
                items = Array.Empty<object>()
            })),
            new("supplier-invoices-approve", "POST", $"/api/SupplierInvoices/approve-exception/{Guid.Empty}", Markers.ModPurchasing, "\"no\""),
            new("goods-receipt-pending", "GET", "/api/GoodsReceipt/pending-po", Markers.ModPurchasing, null),
            new("goods-receipt-create", "POST", "/api/GoodsReceipt", Markers.ModPurchasing, J(new
            {
                purchaseOrderId = po,
                providerId = provider,
                providerName = "Prov",
                remitoNumber = "R-1",
                targetWarehouseId = warehouse,
                targetBranchId = branch,
                companyId = company,
                items = Array.Empty<object>()
            })),
            new("goods-receipt-confirm", "POST", $"/api/GoodsReceipt/{Guid.Empty}/confirm", Markers.ModPurchasing, null),
            new("goods-receipt-evidence", "POST", $"/api/GoodsReceipt/{Guid.Empty}/evidence", Markers.ModPurchasing, "\"http://example.invalid/photo\""),
            new("scan-invoice", "POST-EMPTY", "/api/Scan/invoice", Markers.ModPurchasing, null),
            new("ai-scan-invoice", "POST-EMPTY", "/api/Ai/scan-invoice", Markers.ModPurchasing, null),

            new("sales-list", "GET", "/api/SalesInvoices", Markers.ModSales, null),
            new("sales-retained", "GET", "/api/SalesInvoices/retained-balance", Markers.ModSales, null),
            new("sales-create", "POST", "/api/SalesInvoices", Markers.ModSales, J(new
            {
                clientName = "Cliente",
                projectId = project,
                netAmount = 100,
                vatPercentage = 21
            })),

            new("dispatch-list", "GET", "/api/Dispatch", Markers.ModStockOut, null),
            new("dispatch-create", "POST", "/api/Dispatch", Markers.ModStockOut, J(new
            {
                projectId = project,
                note = "salida",
                items = new[] { new { productId = product, quantity = 1, projectPhaseName = "General" } }
            })),
            new("inventory-withdraw", "POST", "/api/Inventory/withdraw", Markers.ModStockOut, J(new
            {
                projectId = project,
                projectPhaseId = project,
                warehouseId = warehouse,
                requestedByUserId = plain,
                withdrawalNumber = "VALE-1",
                description = "salida",
                items = Array.Empty<object>()
            })),
            new("stock-consumption", "POST", "/api/StockMovements", Markers.ModStockOut, J(new
            {
                productId = product,
                branchId = branch,
                sourceWarehouseId = warehouse,
                movementType = "ProjectConsumption",
                quantity = 4,
                unitCost = 10,
                date = "2026-06-01T12:00:00Z",
                description = "consumo",
                reference = "T"
            })),

            new("stock-reception", "POST", "/api/StockMovements", Markers.ModStockIn, J(new
            {
                productId = product,
                branchId = branch,
                targetWarehouseId = warehouse,
                movementType = "PurchaseReception",
                quantity = 3,
                unitCost = 10,
                date = "2026-06-01T12:00:00Z",
                description = "entrada",
                reference = "T"
            })),
            new("inventory-stock", "GET", $"/api/Inventory/stock/{warehouse}", Markers.ModStockEither, null),

            new("dashboard-kpi", "GET", "/api/Dashboard/kpi", Markers.ModDashboard, null),

            new("companies-list", "GET", "/api/Companies", Markers.ModAdmin, null),
            new("companies-create", "POST", "/api/Companies", Markers.ModAdmin, J(new { name = "Otra SA", cuit = "30-22222222-2" })),
            new("branches-list", "GET", "/api/Branches", Markers.ModAdmin, null),
            new("branches-create", "POST", "/api/Branches", Markers.ModAdmin, J(new { name = "Sucursal Norte", location = "Norte" })),

            new("auth-modules", "GET", "/api/Auth/modules", Markers.ModSuperAdmin, null),
            new("auth-users", "GET", "/api/Auth/users", Markers.ModSuperAdmin, null),
            new("auth-permissions-get", "GET", $"/api/Auth/permissions/{hr}", Markers.ModSuperAdmin, null),
            new("auth-permissions-post", "POST", $"/api/Auth/permissions/{hr}", Markers.ModSuperAdmin, "[]"),
            new("auth-register-super", "POST", "/api/Auth/register", Markers.ModSuperAdmin, J(new
            {
                username = "authz-attack-super",
                password = Markers.Password,
                role = "SuperAdmin"
            })),

            // Empty question is rejected by the action after authorization, and does not call the model.
            new("ai-chat-empty", "POST", "/api/Ai/chat", Markers.ModAuthenticated, J(new { question = "" }))
        ];
    }
}
