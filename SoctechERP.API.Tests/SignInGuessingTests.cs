using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SoctechERP.API.Data;
using Xunit;

namespace SoctechERP.API.Tests;

/// <summary>
/// Spec for sign-in guessing. These assertions fail until the API:
/// stops handing every username to anonymous and non-admin callers,
/// locks an account after 5 failed sign-in attempts even if the next
/// attempt comes from a new source address,
/// rate-limits a source address after 5 failed sign-in attempts even if
/// the next attempt is for a different account,
/// and stores a password verifier that is not the submitted password.
/// A lockout or rate-limit response must not include a token. The attempt
/// that immediately follows the fifth failure must already be rejected.
/// </summary>
public sealed class SignInGuessingTests : IClassFixture<SignInApiFactory>
{
    private const string PlaceholderPassword = "placeholder-not-a-secret";
    private const string WrongPassword = "placeholder-not-a-secret-no";
    private const int MaxFailuresBeforeLockout = 5;

    private static int _nextOctet = 1;

    private readonly SignInApiFactory _factory;
    private readonly HttpClient _client;

    public SignInGuessingTests(SignInApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task Login_FirstCorrectPassword_ReturnsTokenCarryingThatAccountsRole()
    {
        var username = NewUsername("first");
        var address = NewAddress();
        await RegisterAsync(username, PlaceholderPassword, "Employee", NewAddress());

        var response = await LoginAsync(username, PlaceholderPassword, address);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(TryReadToken(body, out var token), "A correct password did not return a token.");
        Assert.Equal("Employee", RoleFromToken(token));
        Assert.Equal("Employee", ReadString(body, "role"));
    }

    [Fact]
    public async Task Login_AfterFiveFailures_RejectsCorrectPasswordFromANewAddress()
    {
        var username = NewUsername("locked");
        var failureAddress = NewAddress();
        var laterAddress = NewAddress();
        await RegisterAsync(username, PlaceholderPassword, "Employee", NewAddress());

        var firstFailure = await LoginAsync(username, WrongPassword, failureAddress);
        Assert.Equal(HttpStatusCode.Unauthorized, firstFailure.StatusCode);

        for (var attempt = 1; attempt < MaxFailuresBeforeLockout; attempt++)
            await LoginAsync(username, WrongPassword, failureAddress);

        var locked = await LoginAsync(username, PlaceholderPassword, laterAddress);
        var body = await locked.Content.ReadAsStringAsync();

        Assert.False(
            locked.IsSuccessStatusCode && TryReadToken(body, out _),
            $"Sign-in issued a token after {MaxFailuresBeforeLockout} failures (HTTP {(int)locked.StatusCode}).");

        var otherUsername = NewUsername("unlocked");
        var otherAddress = NewAddress();
        await RegisterAsync(otherUsername, PlaceholderPassword, "Employee", NewAddress());
        var other = await LoginAsync(otherUsername, PlaceholderPassword, otherAddress);
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
    }

    [Fact]
    public async Task Login_AfterFiveFailuresFromOneAddress_RejectsADifferentAccountOnThatAddress()
    {
        var sharedAddress = NewAddress();
        var freshAddress = NewAddress();

        for (var attempt = 0; attempt < MaxFailuresBeforeLockout; attempt++)
        {
            var username = NewUsername("spray");
            await RegisterAsync(username, PlaceholderPassword, "Employee", NewAddress());
            var failure = await LoginAsync(username, WrongPassword, sharedAddress);
            if (attempt == 0)
                Assert.Equal(HttpStatusCode.Unauthorized, failure.StatusCode);
        }

        var freshUsername = NewUsername("fresh");
        await RegisterAsync(freshUsername, PlaceholderPassword, "Employee", NewAddress());

        var blocked = await LoginAsync(freshUsername, PlaceholderPassword, sharedAddress);
        var blockedBody = await blocked.Content.ReadAsStringAsync();
        Assert.False(
            blocked.IsSuccessStatusCode && TryReadToken(blockedBody, out _),
            $"Sign-in issued a token from an address that already failed {MaxFailuresBeforeLockout} times (HTTP {(int)blocked.StatusCode}).");

        var allowed = await LoginAsync(freshUsername, PlaceholderPassword, freshAddress);
        var allowedBody = await allowed.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.True(TryReadToken(allowedBody, out var token), "The same account was rejected from a new source address.");
        Assert.Equal("Employee", RoleFromToken(token));
    }

    [Fact]
    public async Task GetUsers_AnonymousCaller_DoesNotReceiveUsernamesOrRoles()
    {
        var username = NewUsername("listed");
        await RegisterAsync(username, PlaceholderPassword, "SuperAdmin", NewAddress());

        var response = await SendAsync(HttpMethod.Get, "/api/Auth/users", NewAddress(), null);
        var body = await response.Content.ReadAsStringAsync();

        var disclosedAccount = body.Contains(username, StringComparison.Ordinal);
        var disclosedRole = body.Contains("SuperAdmin", StringComparison.Ordinal);
        Assert.True(
            response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound,
            $"Anonymous user list returned HTTP {(int)response.StatusCode} (account listed: {disclosedAccount}, role listed: {disclosedRole}).");
        Assert.False(disclosedAccount, "Anonymous user list included an account name.");
        Assert.False(disclosedRole, "Anonymous user list included a role.");
    }

    [Fact]
    public async Task GetUsers_AuthenticatedNonAdmin_DoesNotReceiveOtherAccounts()
    {
        var hiddenUsername = NewUsername("hidden");
        var callerUsername = NewUsername("caller");
        await RegisterAsync(hiddenUsername, PlaceholderPassword, "SuperAdmin", NewAddress());
        await RegisterAsync(callerUsername, PlaceholderPassword, "Employee", NewAddress());

        var login = await LoginAsync(callerUsername, PlaceholderPassword, NewAddress());
        var loginBody = await login.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.True(TryReadToken(loginBody, out var token), "Non-admin sign-in did not return a token.");

        var response = await SendAsync(HttpMethod.Get, "/api/Auth/users", NewAddress(), token);
        var body = await response.Content.ReadAsStringAsync();

        var disclosedOtherAccount = body.Contains(hiddenUsername, StringComparison.Ordinal);
        Assert.True(
            response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound,
            $"Non-admin user list returned HTTP {(int)response.StatusCode} (other account listed: {disclosedOtherAccount}).");
        Assert.False(disclosedOtherAccount, "Non-admin user list included another account.");
    }

    [Fact]
    public async Task Register_StoresAVerifierThatIsNotTheSubmittedPassword()
    {
        var username = NewUsername("stored");
        await RegisterAsync(username, PlaceholderPassword, "Employee", NewAddress());

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stored = await db.Users.AsNoTracking().SingleAsync(user => user.Username == username);

        Assert.False(
            string.Equals(stored.Password, PlaceholderPassword, StringComparison.Ordinal),
            "The account stored the submitted password.");

        var login = await LoginAsync(username, PlaceholderPassword, NewAddress());
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        var mismatch = await LoginAsync(username, WrongPassword, NewAddress());
        Assert.Equal(HttpStatusCode.Unauthorized, mismatch.StatusCode);
    }

    private async Task RegisterAsync(string username, string password, string role, string clientAddress)
    {
        var response = await SendAsync(
            HttpMethod.Post,
            "/api/Auth/register",
            clientAddress,
            bearer: null,
            payload: new { username, password, role });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private Task<HttpResponseMessage> LoginAsync(string username, string password, string clientAddress)
    {
        return SendAsync(
            HttpMethod.Post,
            "/api/Auth/login",
            clientAddress,
            bearer: null,
            payload: new { username, password });
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string path,
        string clientAddress,
        string? bearer,
        object? payload = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.TryAddWithoutValidation(SignInApiFactory.ClientAddressHeader, clientAddress);
        if (!string.IsNullOrEmpty(bearer))
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
        if (payload != null)
            request.Content = JsonContent.Create(payload);
        return await _client.SendAsync(request);
    }

    private static string NewUsername(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    private static string NewAddress()
    {
        var octet = Interlocked.Increment(ref _nextOctet);
        return $"203.0.113.{octet}";
    }

    private static bool TryReadToken(string body, out string token)
    {
        token = "";
        if (string.IsNullOrWhiteSpace(body))
            return false;
        try
        {
            using var document = JsonDocument.Parse(body);
            foreach (var name in new[] { "token", "Token" })
            {
                if (document.RootElement.TryGetProperty(name, out var value)
                    && value.ValueKind == JsonValueKind.String)
                {
                    token = value.GetString() ?? "";
                    return token.Length > 0;
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
    }

    private static string? ReadString(string body, string name)
    {
        using var document = JsonDocument.Parse(body);
        if (document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
            return value.GetString();
        var pascal = char.ToUpperInvariant(name[0]) + name[1..];
        if (document.RootElement.TryGetProperty(pascal, out var pascalValue) && pascalValue.ValueKind == JsonValueKind.String)
            return pascalValue.GetString();
        return null;
    }

    private static string? RoleFromToken(string token)
    {
        var parts = token.Split('.');
        if (parts.Length < 2)
            return null;
        var json = Encoding.UTF8.GetString(DecodeBase64Url(parts[1]));
        using var document = JsonDocument.Parse(json);
        foreach (var name in new[]
        {
            "role",
            "http://schemas.microsoft.com/ws/2008/06/identity/claims/role"
        })
        {
            if (!document.RootElement.TryGetProperty(name, out var value))
                continue;
            if (value.ValueKind == JsonValueKind.String)
                return value.GetString();
            if (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0)
                return value[0].GetString();
        }

        return null;
    }

    private static byte[] DecodeBase64Url(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2: padded += "=="; break;
            case 3: padded += "="; break;
        }

        return Convert.FromBase64String(padded);
    }
}
