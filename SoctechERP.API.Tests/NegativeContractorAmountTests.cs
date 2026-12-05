using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace SoctechERP.API.Tests;

/// <summary>
/// Spec for subcontract agreed amounts. A job whose agreed amount is not greater than zero
/// must be rejected with 400, and the row must not be stored. The project cost screen adds
/// every stored agreed amount into the contractor cost, so a stored negative amount lowers
/// the total shown for that project.
/// PostJob is the only action that writes AgreedAmount. GetJobs, GetJobsByProject, and
/// MarkAsPaid do not assign it, and there is no update action.
/// </summary>
[Collection("erp-api")]
public sealed class NegativeContractorAmountTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _client;

    public NegativeContractorAmountTests(ErpApiFixture fixture)
    {
        _client = fixture.Client;
    }

    [Fact]
    public async Task NegativeAgreedAmount_IsRejected_AndProjectCostDoesNotFall()
    {
        var projectId = await CreateProjectAsync();
        var contractorId = await CreateContractorAsync();

        const decimal legitimate = 80000.00m;
        var positive = await PostJobAsync(contractorId, projectId, "Instalacion real", legitimate);
        Assert.True(positive.Status == HttpStatusCode.OK, positive.Body);

        var before = await SumAgreedAmountsAsync(projectId);
        Assert.Equal(legitimate, before);

        var negative = await PostJobAsync(contractorId, projectId, "Ajuste negativo", -150000.50m);
        var afterAllJobs = await SumAgreedAmountsAsync(projectId);
        var afterByProject = await SumAgreedAmountsByProjectAsync(projectId);
        var storedNonPositive = await NonPositiveAmountsAsync(projectId);

        Assert.True(
            negative.Status == HttpStatusCode.BadRequest
            && afterAllJobs == legitimate
            && afterByProject == legitimate
            && storedNonPositive.Count == 0,
            $"A negative agreed amount must be refused and must not change the amount the cost screen adds. " +
            $"status={(int)negative.Status} body={negative.Body} sumFromAllJobs={afterAllJobs} " +
            $"sumFromProjectQuery={afterByProject} nonPositive=[{string.Join(", ", storedNonPositive)}]");
    }

    [Fact]
    public async Task ZeroAgreedAmount_IsRejected_AndIsNotStored()
    {
        var projectId = await CreateProjectAsync();
        var contractorId = await CreateContractorAsync();

        var zero = await PostJobAsync(contractorId, projectId, "Monto cero", 0m);
        var omitted = await PostJobWithoutAmountAsync(contractorId, projectId, "Monto omitido");
        var stored = await NonPositiveAmountsAsync(projectId);

        Assert.True(
            zero.Status == HttpStatusCode.BadRequest
            && omitted.Status == HttpStatusCode.BadRequest
            && stored.Count == 0,
            $"An agreed amount that is not greater than zero must be refused and must not be stored. " +
            $"zeroStatus={(int)zero.Status} zeroBody={zero.Body} omittedStatus={(int)omitted.Status} " +
            $"omittedBody={omitted.Body} stored=[{string.Join(", ", stored)}]");
    }

    [Fact]
    public async Task PositiveAgreedAmount_IsStoredAndCountsTowardProjectCost()
    {
        var projectId = await CreateProjectAsync();
        var contractorId = await CreateContractorAsync();

        var first = await PostJobAsync(contractorId, projectId, "Tabique", 12500.25m);
        var second = await PostJobAsync(contractorId, projectId, "Pintura", 500.00m);

        var sum = await SumAgreedAmountsAsync(projectId);
        Assert.True(
            first.Status == HttpStatusCode.OK && second.Status == HttpStatusCode.OK && sum == 13000.25m,
            $"status1={(int)first.Status} body1={first.Body} status2={(int)second.Status} body2={second.Body} sum={sum}");
    }

    private async Task<string> CreateProjectAsync()
    {
        var name = $"Obra {Guid.NewGuid():N}";
        var response = await SendAsync(HttpMethod.Post, "/api/Projects", new
        {
            name,
            address = "Calle Falsa 123",
            isActive = true,
        });
        Assert.True(response.Status == HttpStatusCode.Created, response.Body);
        return ReadId(response.Body);
    }

    private async Task<string> CreateContractorAsync()
    {
        var response = await SendAsync(HttpMethod.Post, "/api/Contractors", new
        {
            name = $"Contratista {Guid.NewGuid():N}",
            trade = "Electricista",
            cuit = Guid.NewGuid().ToString("N")[..11],
            isActive = true,
        });
        Assert.True(response.Status == HttpStatusCode.Created, response.Body);
        return ReadId(response.Body);
    }

    private Task<ApiResponse> PostJobAsync(string contractorId, string projectId, string description, decimal agreedAmount)
    {
        return SendAsync(HttpMethod.Post, "/api/Contractors/jobs", new
        {
            contractorId,
            projectId,
            description,
            agreedAmount,
            isPaid = false,
        });
    }

    private Task<ApiResponse> PostJobWithoutAmountAsync(string contractorId, string projectId, string description)
    {
        return SendAsync(HttpMethod.Post, "/api/Contractors/jobs", new
        {
            contractorId,
            projectId,
            description,
            isPaid = false,
        });
    }

    private async Task<ApiResponse> SendAsync(HttpMethod method, string path, object body)
    {
        using var request = new HttpRequestMessage(method, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        using var response = await _client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return new ApiResponse(response.StatusCode, text);
    }

    private async Task<decimal> SumAgreedAmountsAsync(string projectId)
    {
        var jobs = await GetJobsAsync("/api/Contractors/jobs");
        return jobs.Where(job => job.ProjectId == projectId).Sum(job => job.AgreedAmount);
    }

    private async Task<decimal> SumAgreedAmountsByProjectAsync(string projectId)
    {
        var jobs = await GetJobsAsync($"/api/Contractors/jobs/project/{projectId}");
        return jobs.Sum(job => job.AgreedAmount);
    }

    private async Task<List<decimal>> NonPositiveAmountsAsync(string projectId)
    {
        var jobs = await GetJobsAsync("/api/Contractors/jobs");
        return jobs.Where(job => job.ProjectId == projectId && job.AgreedAmount <= 0)
            .Select(job => job.AgreedAmount)
            .ToList();
    }

    private async Task<List<StoredJob>> GetJobsAsync(string path)
    {
        using var response = await _client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        return JsonSerializer.Deserialize<List<StoredJob>>(body, JsonOptions) ?? [];
    }

    private static string ReadId(string body)
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("id").GetString()
            ?? throw new InvalidOperationException($"Response did not include an id: {body}");
    }

    private sealed record ApiResponse(HttpStatusCode Status, string Body);

    private sealed record StoredJob(string ProjectId, decimal AgreedAmount);
}
