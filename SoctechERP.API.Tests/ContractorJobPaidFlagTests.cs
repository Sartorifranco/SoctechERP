using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using Xunit;

namespace SoctechERP.API.Tests;

/// <summary>
/// Spec for the client-supplied paid flag on subcontractor jobs.
/// These tests fail while PostJob persists IsPaid from the request body.
/// They pass once a new job is always stored unpaid and creation does not move cash.
/// MarkAsPaid is not covered: it sets the flag in the server action and does not bind a client paid flag.
/// </summary>
public class ContractorJobPaidFlagTests : IClassFixture<SoctechApiFactory>
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly SoctechApiFactory _factory;

    public ContractorJobPaidFlagTests(SoctechApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task PostJob_WithoutCredentials_IgnoresCamelCasePaidFlag_AndDoesNotMoveCash()
    {
        await AssertForgedPaidFlagIsNotStored("isPaid");
    }

    [Fact]
    public async Task PostJob_WithoutCredentials_IgnoresPascalCasePaidFlag_AndDoesNotMoveCash()
    {
        await AssertForgedPaidFlagIsNotStored("IsPaid");
    }

    [Fact]
    public async Task PostJob_WithoutPaidFlag_CreatesUnpaidJob()
    {
        using var client = _factory.CreateClient();
        var (contractorId, projectId) = await CreateContractorAndProject(client);
        var openingBalance = await TreasuryBalance(client);
        var openingTransactions = await TransactionCount(client);

        var response = await client.PostAsJsonAsync("/api/Contractors/jobs", new
        {
            contractorId,
            projectId,
            description = "Unpaid electrical rough-in",
            agreedAmount = 800m,
            startDate = DateTime.UtcNow
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var created = await ReadJob(response);
        Assert.False(created.IsPaid);

        var listed = await FindJob(client, created.Id);
        Assert.False(listed.IsPaid);
        Assert.Equal(openingBalance, await TreasuryBalance(client));
        Assert.Equal(openingTransactions, await TransactionCount(client));
        Assert.False(await StoredIsPaid(created.Id));
    }

    private async Task AssertForgedPaidFlagIsNotStored(string paidPropertyName)
    {
        using var client = _factory.CreateClient();
        Assert.False(
            client.DefaultRequestHeaders.Contains("Authorization"),
            "The attack sends no credentials.");

        var (contractorId, projectId) = await CreateContractorAndProject(client);
        var openingBalance = await TreasuryBalance(client);
        var openingTransactions = await TransactionCount(client);
        var description = "Forged paid job " + paidPropertyName + " " + Guid.NewGuid().ToString("N");

        var payload = new Dictionary<string, object?>
        {
            ["contractorId"] = contractorId,
            ["projectId"] = projectId,
            ["description"] = description,
            ["agreedAmount"] = 1500.50m,
            ["startDate"] = DateTime.UtcNow.ToString("O"),
            [paidPropertyName] = true
        };

        var response = await client.PostAsJsonAsync("/api/Contractors/jobs", payload);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var created = await ReadJob(response);
        Assert.Equal(contractorId, created.ContractorId);
        Assert.Equal(projectId, created.ProjectId);
        Assert.Equal(1500.50m, created.AgreedAmount);

        Assert.False(created.IsPaid, "Creating a job must ignore a client-supplied paid flag.");

        var onJobsScreen = await FindJob(client, created.Id);
        Assert.False(
            onJobsScreen.IsPaid,
            "GET /api/Contractors/jobs is what the subcontractor screen uses to hide the pay action.");

        var onProjectList = await FindJobOnProject(client, projectId, created.Id);
        Assert.False(onProjectList.IsPaid);

        Assert.Equal(openingBalance, await TreasuryBalance(client));
        Assert.Equal(openingTransactions, await TransactionCount(client));
        Assert.False(await StoredIsPaid(created.Id));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(0, await db.FinancialTransactions.CountAsync(t => t.Description == description));
    }

    private async Task<(Guid ContractorId, Guid ProjectId)> CreateContractorAndProject(HttpClient client)
    {
        var contractorResponse = await client.PostAsJsonAsync("/api/Contractors", new
        {
            name = "Subcontratista de prueba",
            trade = "Electricista",
            cuit = "20-00000000-0",
            isActive = true
        });
        Assert.Equal(HttpStatusCode.Created, contractorResponse.StatusCode);
        var contractor = await contractorResponse.Content.ReadFromJsonAsync<Contractor>(JsonOptions);
        Assert.NotNull(contractor);

        var projectResponse = await client.PostAsJsonAsync("/api/Projects", new
        {
            name = "Obra de prueba",
            address = "Calle Falsa 123",
            isActive = true,
            totalContractAmount = 0m
        });
        Assert.Equal(HttpStatusCode.Created, projectResponse.StatusCode);
        var project = await projectResponse.Content.ReadFromJsonAsync<Project>(JsonOptions);
        Assert.NotNull(project);

        var walletResponse = await client.PostAsJsonAsync("/api/Treasury/wallets", new
        {
            name = "Caja obra " + Guid.NewGuid().ToString("N"),
            type = "CASH",
            currency = "ARS",
            balance = 5000m,
            isActive = true
        });
        Assert.Equal(HttpStatusCode.Created, walletResponse.StatusCode);

        return (contractor.Id, project.Id);
    }

    private static async Task<ContractorJob> ReadJob(HttpResponseMessage response)
    {
        var job = await response.Content.ReadFromJsonAsync<ContractorJob>(JsonOptions);
        Assert.NotNull(job);
        return job;
    }

    private static async Task<ContractorJob> FindJob(HttpClient client, Guid id)
    {
        var response = await client.GetAsync("/api/Contractors/jobs");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var jobs = await response.Content.ReadFromJsonAsync<List<ContractorJob>>(JsonOptions);
        var job = jobs?.SingleOrDefault(item => item.Id == id);
        Assert.NotNull(job);
        return job;
    }

    private static async Task<ContractorJob> FindJobOnProject(HttpClient client, Guid projectId, Guid id)
    {
        var response = await client.GetAsync($"/api/Contractors/jobs/project/{projectId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var jobs = await response.Content.ReadFromJsonAsync<List<ContractorJob>>(JsonOptions);
        var job = jobs?.SingleOrDefault(item => item.Id == id);
        Assert.NotNull(job);
        return job;
    }

    private static async Task<decimal> TreasuryBalance(HttpClient client)
    {
        var response = await client.GetAsync("/api/Treasury/wallets");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var wallets = await response.Content.ReadFromJsonAsync<List<Wallet>>(JsonOptions);
        return wallets?.Where(wallet => wallet.IsActive).Sum(wallet => wallet.Balance) ?? 0m;
    }

    private static async Task<int> TransactionCount(HttpClient client)
    {
        var response = await client.GetAsync("/api/Treasury/transactions");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var transactions = await response.Content.ReadFromJsonAsync<List<FinancialTransaction>>(JsonOptions);
        return transactions?.Count ?? 0;
    }

    private async Task<bool> StoredIsPaid(Guid id)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var provider = db.Database.ProviderName ?? string.Empty;
        Assert.Contains("InMemory", provider, StringComparison.OrdinalIgnoreCase);
        var job = await db.ContractorJobs.SingleAsync(item => item.Id == id);
        return job.IsPaid;
    }
}
