using System.Net;
using Xunit;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SoctechERP.API.Controllers;
using SoctechERP.API.Data;

namespace SoctechERP.API.Tests;

/// <summary>
/// Spec for password storage. These tests fail while registration persists the
/// submitted secret and login accepts that stored value. They pass once the
/// stored credential is a salted one-way hash, login verifies the secret
/// against that hash, and registration returns only the username and role.
/// </summary>
public sealed class PlaintextPasswordStorageTests : IAsyncLifetime
{
    // Obvious placeholder. Not a credential from the product.
    private const string SubmittedSecret = "placeholder-not-a-secret";
    private const string RejectedSecret = "placeholder-not-a-secret-rejected";

    private readonly RecordingLoggerProvider _logs = new();
    private WebApplication? _app;
    private HttpClient? _client;
    private string? _databasePath;

    public async Task InitializeAsync()
    {
        _databasePath = Path.Combine(Path.GetTempPath(), $"soctech-password-{Guid.NewGuid():N}.db");

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(_logs);
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        builder.Services.AddDbContext<AppDbContext>(options => options.UseSqlite($"Data Source={_databasePath}"));
        builder.Services.AddAuthorization();
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(AuthController).Assembly)
            .AddJsonOptions(options =>
            {
                options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
            });

        _app = builder.Build();

        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.EnsureCreatedAsync();
        }

        // Same authorization posture as Program.cs: middleware is on, and no fallback policy is set.
        _app.UseAuthorization();
        _app.MapControllers();
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()) };
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        if (_databasePath is not null)
        {
            TryDelete(_databasePath);
            TryDelete(_databasePath + "-journal");
            TryDelete(_databasePath + "-wal");
            TryDelete(_databasePath + "-shm");
        }
    }

    [Fact]
    public async Task Register_StoresACredentialThatIsNotTheSubmittedSecret()
    {
        var username = "storage-user";
        var registered = await RegisterAsync(username, SubmittedSecret, "Admin");
        Assert.Equal(HttpStatusCode.OK, registered.StatusCode);

        var stored = await ReadPasswordColumnAsync(username);

        Assert.False(string.IsNullOrEmpty(stored));
        Assert.NotEqual(SubmittedSecret, stored);
        Assert.False(IsRecoverableEncoding(stored, SubmittedSecret));
        AssertLogsOmitSecret();
    }

    [Fact]
    public async Task Login_WithPasswordColumnValue_IsRejected_WhileSubmittedSecretStillSignsIn()
    {
        var username = "login-user";
        const string role = "SuperAdmin";
        var registered = await RegisterAsync(username, SubmittedSecret, role);
        Assert.Equal(HttpStatusCode.OK, registered.StatusCode);

        var stored = await ReadPasswordColumnAsync(username);

        var accepted = await LoginAsync(username, SubmittedSecret);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        using (var acceptedJson = JsonDocument.Parse(accepted.Body))
        {
            Assert.Equal(role, ReadString(acceptedJson.RootElement, "role"));
            Assert.False(string.IsNullOrWhiteSpace(ReadString(acceptedJson.RootElement, "token")));
            var permissions = ReadProperty(acceptedJson.RootElement, "permissions");
            Assert.Equal(JsonValueKind.Array, permissions.ValueKind);
            var codes = permissions.EnumerateArray().Select(item => item.GetString()).ToArray();
            Assert.Contains("DASHBOARD", codes);
            Assert.Contains("STOCK_IN", codes);
            Assert.Contains("PROJECTS", codes);
        }

        var rejected = await LoginAsync(username, RejectedSecret);
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);

        var recovered = await LoginAsync(username, stored);
        Assert.Equal(HttpStatusCode.Unauthorized, recovered.StatusCode);
        AssertLogsOmitSecret();
    }

    [Fact]
    public async Task Register_ResponseContainsUsernameAndRoleOnly()
    {
        var username = "response-user";
        const string role = "Admin";
        var registered = await RegisterAsync(username, SubmittedSecret, role);
        Assert.Equal(HttpStatusCode.OK, registered.StatusCode);

        var stored = await ReadPasswordColumnAsync(username);
        Assert.False(string.IsNullOrEmpty(stored));
        Assert.DoesNotContain(SubmittedSecret, registered.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(stored, registered.Body, StringComparison.Ordinal);
        AssertResponseCarriesNoSecret(registered, SubmittedSecret, stored);

        using var json = JsonDocument.Parse(registered.Body);
        Assert.Equal(username, ReadString(json.RootElement, "username"));
        Assert.Equal(role, ReadString(json.RootElement, "role"));
        Assert.DoesNotContain(
            json.RootElement.EnumerateObject().Select(property => property.Name),
            name => name.Contains("password", StringComparison.OrdinalIgnoreCase));
        AssertLogsOmitSecret();
    }

    [Fact]
    public async Task Register_SameSecretProducesDistinctStoredCredentials()
    {
        var first = await RegisterAsync("salt-user-a", SubmittedSecret, "Admin");
        var second = await RegisterAsync("salt-user-b", SubmittedSecret, "User");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);

        var storedA = await ReadPasswordColumnAsync("salt-user-a");
        var storedB = await ReadPasswordColumnAsync("salt-user-b");

        Assert.NotEqual(storedA, storedB);
        Assert.NotEqual(SubmittedSecret, storedA);
        Assert.NotEqual(SubmittedSecret, storedB);

        var loginA = await LoginAsync("salt-user-a", SubmittedSecret);
        var loginB = await LoginAsync("salt-user-b", SubmittedSecret);
        Assert.Equal(HttpStatusCode.OK, loginA.StatusCode);
        Assert.Equal(HttpStatusCode.OK, loginB.StatusCode);
        using var jsonA = JsonDocument.Parse(loginA.Body);
        using var jsonB = JsonDocument.Parse(loginB.Body);
        Assert.Equal("Admin", ReadString(jsonA.RootElement, "role"));
        Assert.Equal("User", ReadString(jsonB.RootElement, "role"));

        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync("salt-user-a", storedA)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync("salt-user-b", storedB)).StatusCode);
        AssertLogsOmitSecret();
    }

    private async Task<HttpResult> RegisterAsync(string username, string secret, string role)
    {
        var payload = JsonSerializer.Serialize(new { username, password = secret, role });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client!.PostAsync("/api/Auth/register", content);
        var body = await response.Content.ReadAsStringAsync();
        return new HttpResult(response.StatusCode, body, response.Headers);
    }

    private async Task<HttpResult> LoginAsync(string username, string secret)
    {
        var payload = JsonSerializer.Serialize(new { username, password = secret });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await _client!.PostAsync("/api/Auth/login", content);
        var body = await response.Content.ReadAsStringAsync();
        return new HttpResult(response.StatusCode, body, response.Headers);
    }

    private async Task<string> ReadPasswordColumnAsync(string username)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        };

        await using var connection = new SqliteConnection(builder.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT \"Password\" FROM \"Users\" WHERE \"Username\" = $username";
        command.Parameters.AddWithValue("$username", username);
        var value = await command.ExecuteScalarAsync();
        Assert.IsType<string>(value);
        return (string)value;
    }

    private void AssertLogsOmitSecret()
    {
        foreach (var message in _logs.Messages)
        {
            Assert.DoesNotContain(SubmittedSecret, message, StringComparison.Ordinal);
            Assert.DoesNotContain(RejectedSecret, message, StringComparison.Ordinal);
        }
    }

    private static void AssertResponseCarriesNoSecret(HttpResult response, string secret, string stored)
    {
        foreach (var header in response.Headers)
        {
            foreach (var value in header.Value)
            {
                Assert.DoesNotContain(secret, value, StringComparison.Ordinal);
                Assert.DoesNotContain(stored, value, StringComparison.Ordinal);
            }
        }
    }

    private static bool IsRecoverableEncoding(string stored, string secret)
    {
        if (string.Equals(stored, secret, StringComparison.Ordinal))
        {
            return true;
        }

        var utf8 = Encoding.UTF8.GetBytes(secret);
        if (string.Equals(stored, Convert.ToBase64String(utf8), StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(stored, Convert.ToHexString(utf8), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(stored));
            if (string.Equals(decoded, secret, StringComparison.Ordinal))
            {
                return true;
            }
        }
        catch (FormatException)
        {
        }

        return stored.Contains(secret, StringComparison.Ordinal);
    }

    private static JsonElement ReadProperty(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value;
            }
        }

        throw new Xunit.Sdk.XunitException($"Response did not include '{name}'.");
    }

    private static string? ReadString(JsonElement element, string name)
    {
        var property = ReadProperty(element, name);
        return property.ValueKind == JsonValueKind.String ? property.GetString() : property.ToString();
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
    }

    private sealed record HttpResult(HttpStatusCode StatusCode, string Body, HttpResponseHeaders Headers);

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        public List<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new RecordingLogger(Messages);

        public void Dispose()
        {
        }

        private sealed class RecordingLogger(List<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                messages.Add(formatter(state, exception));
            }
        }
    }
}
