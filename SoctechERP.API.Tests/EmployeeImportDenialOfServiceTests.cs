using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using Xunit;

namespace SoctechERP.API.Tests;

/// <summary>
/// Spec for the unbounded employee import denial of service.
/// These tests fail while an anonymous or self-registered caller can persist every row of an
/// uploaded file, and while GET /api/Employees materializes every active employee.
///
/// Not covered here, because they are separate operations: POST /api/Employees (one row),
/// DELETE /api/Employees/delete-all (loads every employee, then deletes them), and
/// GET /api/WorkLogs (loads every work log when no project filter is supplied).
/// </summary>
[CollectionDefinition(Name)]
public sealed class EmployeeImportCollection : ICollectionFixture<EmployeeApiFactory>
{
    public const string Name = "employee-import";
}

[Collection(EmployeeImportCollection.Name)]
public sealed class EmployeeImportDenialOfServiceTests
{
    private const string PlaceholderPassword = "placeholder-not-a-secret";
    private readonly EmployeeApiFactory _api;

    public EmployeeImportDenialOfServiceTests(EmployeeApiFactory api)
    {
        _api = api;
    }

    [Fact]
    public async Task Anonymous_SmallImport_IsRejected_AndPersistsNothing()
    {
        await ResetPersonnelAsync();

        var response = await ImportAsync(BuildCsv(1), token: null);

        Assert.False(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(0, await CountEmployeesAsync());
    }

    [Fact]
    public async Task Anonymous_OverRowCap_IsRejected_AndPersistsNothing()
    {
        await ResetPersonnelAsync();

        var response = await ImportAsync(BuildCsv(EmployeeImportLimits.MaxRows + 1), token: null);

        Assert.False(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(0, await CountEmployeesAsync());
    }

    [Fact]
    public async Task SelfRegisteredSuperAdmin_CannotImport_AndPersistsNothing()
    {
        await ResetPersonnelAsync();
        var username = $"self-{Guid.NewGuid():N}";
        var registered = await _api.Client.PostAsJsonAsync("/api/Auth/register", new
        {
            username,
            password = PlaceholderPassword,
            role = "SuperAdmin"
        });
        Assert.True(registered.IsSuccessStatusCode, await registered.Content.ReadAsStringAsync());

        var token = await LoginAsync(username);
        var response = await ImportAsync(BuildCsv(1), token);

        Assert.False(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(0, await CountEmployeesAsync());
    }

    [Fact]
    public async Task ProvisionedAdmin_CannotImport_AndPersistsNothing()
    {
        await ResetPersonnelAsync();
        var username = await ProvisionUserAsync("Admin");

        var response = await ImportAsync(BuildCsv(1), await LoginAsync(username));

        Assert.False(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(0, await CountEmployeesAsync());
    }

    [Fact]
    public async Task ProvisionedSuperAdmin_SmallImport_IsAccepted()
    {
        await ResetPersonnelAsync();
        var token = await LoginAsync(await ProvisionUserAsync("SuperAdmin"));

        var response = await ImportAsync(BuildCsv(2), token);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(2, await CountEmployeesAsync());
    }

    [Fact]
    public async Task ProvisionedSuperAdmin_ImportAtRowCap_IsAccepted()
    {
        await ResetPersonnelAsync();
        var token = await LoginAsync(await ProvisionUserAsync("SuperAdmin"));

        var response = await ImportAsync(BuildCsv(EmployeeImportLimits.MaxRows), token);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(EmployeeImportLimits.MaxRows, await CountEmployeesAsync());
    }

    [Fact]
    public async Task ProvisionedSuperAdmin_OverRowCap_IsRejected_AndPersistsNothing()
    {
        await ResetPersonnelAsync();
        var token = await LoginAsync(await ProvisionUserAsync("SuperAdmin"));

        // Leading rows are valid. A check that still inserts them before rejecting fails this count.
        var response = await ImportAsync(BuildCsv(EmployeeImportLimits.MaxRows + 1), token);

        Assert.False(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(0, await CountEmployeesAsync());
    }

    [Fact]
    public async Task ProvisionedSuperAdmin_OverSizeCap_IsRejected_AndPersistsNothing()
    {
        await ResetPersonnelAsync();
        var token = await LoginAsync(await ProvisionUserAsync("SuperAdmin"));
        var csv = BuildCsv(rows: 2, minimumBytes: EmployeeImportLimits.MaxFileBytes + 1);

        var response = await ImportAsync(csv, token);

        Assert.False(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(0, await CountEmployeesAsync());
    }

    [Fact]
    public async Task RepeatedImports_DoNotMakeTheEmployeeListLoadEveryRow()
    {
        await ResetPersonnelAsync();
        var token = await LoginAsync(await ProvisionUserAsync("SuperAdmin"));
        const int batch = 100;
        Assert.True(batch < EmployeeImportLimits.MaxRows);

        var first = await ImportAsync(BuildCsv(batch), token);
        var second = await ImportAsync(BuildCsv(batch, idOffset: batch), token);
        Assert.True(first.IsSuccessStatusCode, await first.Content.ReadAsStringAsync());
        Assert.True(second.IsSuccessStatusCode, await second.Content.ReadAsStringAsync());
        Assert.Equal(batch * 2, await CountEmployeesAsync());

        _api.QueryGuard.Reset();
        _api.QueryGuard.Armed = true;
        var listed = await _api.Client.GetAsync("/api/Employees");
        _api.QueryGuard.Armed = false;

        Assert.True(listed.IsSuccessStatusCode, await listed.Content.ReadAsStringAsync());
        var body = await listed.Content.ReadAsStringAsync();
        var page = ReadEmployeePage(body);
        Assert.InRange(page.Count, 1, EmployeeImportLimits.MaxPageSize);
        Assert.False(
            _api.QueryGuard.SawUnboundedEmployeeRead,
            "Employee list query had no row limit: " + _api.QueryGuard.Offender);

        _api.QueryGuard.Reset();
        _api.QueryGuard.Armed = true;
        var firstPage = await _api.Client.GetAsync("/api/Employees?page=1&pageSize=100");
        var secondPage = await _api.Client.GetAsync("/api/Employees?page=2&pageSize=100");
        _api.QueryGuard.Armed = false;

        Assert.True(firstPage.IsSuccessStatusCode, await firstPage.Content.ReadAsStringAsync());
        Assert.True(secondPage.IsSuccessStatusCode, await secondPage.Content.ReadAsStringAsync());
        var pageOne = ReadEmployeePage(await firstPage.Content.ReadAsStringAsync());
        var pageTwo = ReadEmployeePage(await secondPage.Content.ReadAsStringAsync());
        Assert.Equal(EmployeeImportLimits.MaxPageSize, pageOne.Count);
        Assert.Equal(EmployeeImportLimits.MaxPageSize, pageTwo.Count);
        Assert.Empty(pageOne.Intersect(pageTwo));
        Assert.False(
            _api.QueryGuard.SawUnboundedEmployeeRead,
            "Paged employee list query had no row limit: " + _api.QueryGuard.Offender);
    }

    private async Task ResetPersonnelAsync()
    {
        _api.QueryGuard.Reset();
        using var scope = _api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Employees.RemoveRange(await db.Employees.ToListAsync());
        db.UserPermissions.RemoveRange(await db.UserPermissions.ToListAsync());
        db.Users.RemoveRange(await db.Users.ToListAsync());
        await db.SaveChangesAsync();
    }

    private async Task<string> ProvisionUserAsync(string role)
    {
        var username = $"provisioned-{role}-{Guid.NewGuid():N}";
        using var scope = _api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Users.Add(new User
        {
            Id = Guid.NewGuid(),
            Username = username,
            Password = PlaceholderPassword,
            Role = role
        });
        await db.SaveChangesAsync();
        return username;
    }

    private async Task<string> LoginAsync(string username)
    {
        var response = await _api.Client.PostAsJsonAsync("/api/Auth/login", new
        {
            username,
            password = PlaceholderPassword
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (json.RootElement.TryGetProperty("token", out var camel) && camel.GetString() is { Length: > 0 } camelToken)
        {
            return camelToken;
        }

        if (json.RootElement.TryGetProperty("Token", out var pascal) && pascal.GetString() is { Length: > 0 } pascalToken)
        {
            return pascalToken;
        }

        throw new InvalidOperationException("Login response did not include a token.");
    }

    private async Task<HttpResponseMessage> ImportAsync(string csv, string? token)
    {
        using var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.Latin1.GetBytes(csv));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        content.Add(file, "file", "employees.csv");

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/Employees/import")
        {
            Content = content
        };
        if (!string.IsNullOrEmpty(token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await _api.Client.SendAsync(request);
    }

    private async Task<int> CountEmployeesAsync()
    {
        using var scope = _api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Employees.CountAsync();
    }

    private static List<string> ReadEmployeePage(string body)
    {
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        JsonElement array;
        if (root.ValueKind == JsonValueKind.Array)
        {
            array = root;
        }
        else if (root.TryGetProperty("items", out var items))
        {
            array = items;
        }
        else if (root.TryGetProperty("data", out var data))
        {
            array = data;
        }
        else
        {
            throw new InvalidOperationException("Employee list response was not a page: " + body[..Math.Min(body.Length, 300)]);
        }

        var ids = new List<string>();
        foreach (var row in array.EnumerateArray())
        {
            if (row.TryGetProperty("id", out var id))
            {
                ids.Add(id.GetString() ?? id.ToString());
            }
            else if (row.TryGetProperty("Id", out var pascal))
            {
                ids.Add(pascal.GetString() ?? pascal.ToString());
            }
            else
            {
                ids.Add(row.ToString());
            }
        }

        return ids;
    }

    private static string BuildCsv(int rows, int idOffset = 0, int minimumBytes = 0)
    {
        var builder = new StringBuilder();
        builder.Append("ID,Nombre,Fecha,Direccion,Localidad,Telefono,Email\n");
        for (var i = 0; i < rows; i++)
        {
            var id = idOffset + i + 1;
            builder.Append("C").Append(id)
                .Append(",Ada Lovelace,1815-12-10,Street,City,555,ada@example.com\n");
        }

        if (minimumBytes > 0)
        {
            var padding = minimumBytes - Encoding.Latin1.GetByteCount(builder.ToString());
            if (padding > 0)
            {
                builder.Append('x', padding);
            }
        }

        return builder.ToString();
    }
}
