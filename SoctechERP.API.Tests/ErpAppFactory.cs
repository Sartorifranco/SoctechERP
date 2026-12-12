using Microsoft.AspNetCore.Mvc.Testing;
using SoctechERP.API.Controllers;

namespace SoctechERP.API.Tests;

public sealed class ErpAppFactory : WebApplicationFactory<InventoryController>
{
    public ErpAppFactory()
    {
        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Production");
        Environment.SetEnvironmentVariable(
            "ConnectionStrings__DefaultConnection",
            WarehouseAuthorizationFixture.ConnectionString);
    }
}
