using Microsoft.EntityFrameworkCore;
using Npgsql;
using SoctechERP.API.Data;

namespace SoctechERP.API.Tests;

internal sealed class RaceDatabase : IAsyncDisposable
{
    // Obvious placeholder for the local test role. Not an application secret.
    public const string PlaceholderPassword = "placeholder";

    private readonly string _adminConnectionString;
    private readonly string _databaseName;

    public string ConnectionString { get; }

    private RaceDatabase(string adminConnectionString, string databaseName, string connectionString)
    {
        _adminConnectionString = adminConnectionString;
        _databaseName = databaseName;
        ConnectionString = connectionString;
    }

    public static async Task<RaceDatabase> CreateAsync()
    {
        var admin = Environment.GetEnvironmentVariable("SOCTECH_TEST_ADMIN_CONNECTION")
            ?? $"Host=127.0.0.1;Port=5432;Database=postgres;Username=soctech_test;Password={PlaceholderPassword}";

        var databaseName = "race_" + Guid.NewGuid().ToString("N");
        await using (var adminConn = new NpgsqlConnection(admin))
        {
            await adminConn.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", adminConn);
            await create.ExecuteNonQueryAsync();
        }

        var builder = new NpgsqlConnectionStringBuilder(admin)
        {
            Database = databaseName
        };
        var connectionString = builder.ConnectionString;

        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options;
        await using (var setup = new AppDbContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
        }

        return new RaceDatabase(admin, databaseName, connectionString);
    }

    public AppDbContext Open()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(ConnectionString).Options;
        return new AppDbContext(options);
    }

    public (AppDbContext Left, AppDbContext Right, StockReadBarrier Barrier) OpenRacers(string table)
    {
        var barrier = new StockReadBarrier(table, parties: 2);
        AppDbContext OpenOne()
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(ConnectionString)
                .AddInterceptors(barrier)
                .Options;
            return new AppDbContext(options);
        }

        return (OpenOne(), OpenOne(), barrier);
    }

    public async ValueTask DisposeAsync()
    {
        var builder = new NpgsqlConnectionStringBuilder(ConnectionString);
        await using (var pooled = new NpgsqlConnection(builder.ConnectionString))
        {
            NpgsqlConnection.ClearPool(pooled);
        }

        await using var adminConn = new NpgsqlConnection(_adminConnectionString);
        await adminConn.OpenAsync();
        await using (var kill = new NpgsqlCommand(
            "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = @db AND pid <> pg_backend_pid()",
            adminConn))
        {
            kill.Parameters.AddWithValue("db", _databaseName);
            await kill.ExecuteNonQueryAsync();
        }

        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_databaseName}\"", adminConn);
        await drop.ExecuteNonQueryAsync();
    }
}
