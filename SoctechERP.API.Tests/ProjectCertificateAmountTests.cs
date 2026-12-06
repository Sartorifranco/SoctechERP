using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SoctechERP.API.Tests;

/// <summary>
/// Spec for progress-certificate amounts. The income screen loads
/// GET /api/ProjectCertificates and adds every amount for the project
/// (soctech_frontend/lib/project_certificates_screen.dart). These tests
/// call that route with no credentials and require the stored sum to stay
/// inside the contract. They fail while create accepts a non-positive amount,
/// an amount that pushes the certified total over the contract, or a percentage
/// outside 0..100.
/// </summary>
public sealed class ProjectCertificateAmountTests : IClassFixture<ErpAppFactory>
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly ErpAppFactory _factory;
    private readonly HttpClient _client;

    public ProjectCertificateAmountTests(ErpAppFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        _client.DefaultRequestHeaders.Authorization = null;
    }

    [Fact]
    public async Task Negative_amount_is_rejected_and_does_not_reduce_certified_to_date()
    {
        var projectId = await CreateProjectAsync(1000m);
        var accepted = await PostCertificateAsync(projectId, 400m, 40d);
        Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        Assert.Equal(400m, await CertifiedToDateAsync(projectId));

        var rejected = await PostCertificateAsync(projectId, -250.50m, 10d);

        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(400m, await CertifiedToDateAsync(projectId));
        Assert.DoesNotContain(await CertificatesForAsync(projectId), c => c.Amount < 0);
    }

    [Fact]
    public async Task Zero_amount_is_rejected_and_is_not_certified()
    {
        var projectId = await CreateProjectAsync(1000m);

        var rejected = await PostCertificateAsync(projectId, 0m, 0d);

        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(0m, await CertifiedToDateAsync(projectId));
    }

    [Fact]
    public async Task Amount_above_the_contract_is_rejected()
    {
        var projectId = await CreateProjectAsync(1000m);

        var rejected = await PostCertificateAsync(projectId, 5000m, 10d);

        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(0m, await CertifiedToDateAsync(projectId));
        Assert.True(await CertifiedToDateAsync(projectId) <= 1000m);
    }

    [Fact]
    public async Task Amount_one_cent_over_the_contract_is_rejected()
    {
        var projectId = await CreateProjectAsync(1000m);

        var rejected = await PostCertificateAsync(projectId, 1000.01m, 10d);

        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(0m, await CertifiedToDateAsync(projectId));
    }

    [Fact]
    public async Task Positive_amount_on_a_zero_contract_is_rejected()
    {
        var projectId = await CreateProjectAsync(0m);

        var rejected = await PostCertificateAsync(projectId, 1m, 10d);

        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(0m, await CertifiedToDateAsync(projectId));
    }

    [Fact]
    public async Task Certificate_that_would_push_the_running_total_over_the_contract_is_rejected()
    {
        var projectId = await CreateProjectAsync(1000m);
        var first = await PostCertificateAsync(projectId, 600m, 60d);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        var second = await PostCertificateAsync(projectId, 500m, 10d);

        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);
        Assert.Equal(600m, await CertifiedToDateAsync(projectId));
    }

    [Fact]
    public async Task Amount_that_lands_exactly_on_the_contract_is_stored_and_summed()
    {
        var projectId = await CreateProjectAsync(1000m);

        var first = await PostCertificateAsync(projectId, 600m, 60d);
        var second = await PostCertificateAsync(projectId, 400m, 40d);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal(1000m, await CertifiedToDateAsync(projectId));
    }

    [Fact]
    public async Task Valid_certificate_is_stored_without_an_authorization_header_and_added_to_certified_to_date()
    {
        var projectId = await CreateProjectAsync(1000m);

        var created = await PostCertificateAsync(projectId, 250m, 25d);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(250m, await CertifiedToDateAsync(projectId));
        Assert.Null(_client.DefaultRequestHeaders.Authorization);
    }

    [Fact]
    public async Task Percentage_above_one_hundred_is_not_stored_out_of_range()
    {
        var projectId = await CreateProjectAsync(1000m);

        var response = await PostCertificateAsync(projectId, 100m, 250d);
        var stored = await CertificatesForAsync(projectId);

        AssertPercentageInRangeOrRejected(response.StatusCode, stored, 100m);
    }

    [Fact]
    public async Task Negative_percentage_is_not_stored_out_of_range()
    {
        var projectId = await CreateProjectAsync(1000m);

        var response = await PostCertificateAsync(projectId, 100m, -20d);
        var stored = await CertificatesForAsync(projectId);

        AssertPercentageInRangeOrRejected(response.StatusCode, stored, 100m);
    }

    [Fact]
    public async Task Percentage_of_zero_and_one_hundred_can_be_stored()
    {
        var projectId = await CreateProjectAsync(1000m);

        var zero = await PostCertificateAsync(projectId, 100m, 0d);
        var full = await PostCertificateAsync(projectId, 100m, 100d);

        Assert.Equal(HttpStatusCode.Created, zero.StatusCode);
        Assert.Equal(HttpStatusCode.Created, full.StatusCode);
        var stored = await CertificatesForAsync(projectId);
        Assert.Contains(stored, c => c.Percentage == 0d);
        Assert.Contains(stored, c => c.Percentage == 100d);
        Assert.All(stored, c => Assert.InRange(c.Percentage, 0d, 100d));
    }

    [Fact]
    public async Task Two_concurrent_certificates_cannot_push_certified_to_date_over_the_contract()
    {
        var projectId = await CreateProjectAsync(1000m);
        var insertsBefore = _factory.Barrier.TotalInserts;
        _factory.Barrier.Arm(2);
        try
        {
            var posts = await Task.WhenAll(
                PostCertificateAsync(projectId, 600m, 60d),
                PostCertificateAsync(projectId, 600m, 60d));

            var total = await CertifiedToDateAsync(projectId);
            var created = posts.Count(p => p.StatusCode == HttpStatusCode.Created);

            Assert.True(_factory.Barrier.TotalInserts > insertsBefore);
            Assert.Equal(1, created);
            Assert.Equal(600m, total);
            Assert.True(total <= 1000m);
            Assert.DoesNotContain(await CertificatesForAsync(projectId), c => c.Amount <= 0);
        }
        finally
        {
            _factory.Barrier.Disarm();
        }
    }

    private async Task<Guid> CreateProjectAsync(decimal contractAmount)
    {
        var response = await _client.PostAsJsonAsync("/api/Projects", new
        {
            name = "Obra " + Guid.NewGuid().ToString("N"),
            address = "Sitio",
            totalContractAmount = contractAmount
        });

        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var project = JsonSerializer.Deserialize<ProjectBody>(body, JsonOptions);
        Assert.NotNull(project);
        Assert.Equal(contractAmount, project.TotalContractAmount);
        return project.Id;
    }

    private async Task<HttpResponseMessage> PostCertificateAsync(Guid projectId, decimal amount, double percentage)
    {
        var response = await _client.PostAsJsonAsync("/api/ProjectCertificates", new
        {
            projectId,
            amount,
            percentage,
            note = "Certificado de avance"
        });
        return response;
    }

    private async Task<decimal> CertifiedToDateAsync(Guid projectId)
    {
        var certificates = await AllCertificatesAsync();
        return certificates.Where(c => c.ProjectId == projectId).Sum(c => c.Amount);
    }

    private async Task<List<CertificateBody>> CertificatesForAsync(Guid projectId)
    {
        var certificates = await AllCertificatesAsync();
        return certificates.Where(c => c.ProjectId == projectId).ToList();
    }

    private async Task<List<CertificateBody>> AllCertificatesAsync()
    {
        var response = await _client.GetAsync("/api/ProjectCertificates");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<List<CertificateBody>>(body, JsonOptions) ?? new List<CertificateBody>();
    }

    private static void AssertPercentageInRangeOrRejected(
        HttpStatusCode status,
        List<CertificateBody> stored,
        decimal acceptedAmount)
    {
        if (status == HttpStatusCode.Created)
        {
            Assert.Single(stored);
            Assert.Equal(acceptedAmount, stored[0].Amount);
            Assert.InRange(stored[0].Percentage, 0d, 100d);
            return;
        }

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Empty(stored);
    }

    private sealed record ProjectBody(Guid Id, decimal TotalContractAmount);

    private sealed record CertificateBody(Guid Id, Guid ProjectId, decimal Amount, double Percentage, string? Note);
}
