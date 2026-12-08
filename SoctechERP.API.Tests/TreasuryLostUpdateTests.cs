using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SoctechERP.API.Controllers;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using Xunit;

namespace SoctechERP.API.Tests;

/// <summary>
/// Cash movements compute a new wallet balance in memory and save that absolute
/// value. These tests hold every save until each request has already read the
/// wallet, so a second lookup inserted before SaveChanges still sees the
/// original balance. They stay red until the stored balance is updated
/// atomically with the movement row.
/// </summary>
public class TreasuryLostUpdateTests : IDisposable
{
    private readonly string _databasePath;
    private readonly SaveBarrierInterceptor _barrier = new();

    public TreasuryLostUpdateTests()
    {
        _databasePath = Path.Combine(Path.GetTempPath(), $"treasury-lost-update-{Guid.NewGuid():N}.db");
        using var setup = new AppDbContext(Options());
        setup.Database.EnsureCreated();
    }

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" })
        {
            try
            {
                File.Delete(_databasePath + suffix);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task Concurrent_full_balance_expenses_do_not_both_persist()
    {
        var walletId = await SeedWalletAsync(100m);

        await RunPairAsync(walletId, "EXPENSE", 100m);

        var (wallet, rows) = await ReadAsync(walletId);
        var spent = rows.Where(row => row.Type == "EXPENSE").Sum(row => row.Amount);

        Assert.True(
            spent <= 100m,
            $"Opening balance 100 covered one expense, but stored expenses total {spent} " +
            $"across {rows.Count} rows while the wallet balance is {wallet.Balance}.");
        Assert.Equal(100m - spent, wallet.Balance);
    }

    [Fact]
    public async Task Concurrent_expenses_whose_sum_exceeds_the_balance_do_not_all_persist()
    {
        var walletId = await SeedWalletAsync(100m);

        await RunPairAsync(walletId, "EXPENSE", 60m);

        var (wallet, rows) = await ReadAsync(walletId);
        var spent = rows.Where(row => row.Type == "EXPENSE").Sum(row => row.Amount);

        Assert.True(
            spent <= 100m,
            $"Opening balance 100 cannot fund two 60 expenses. Stored {spent} " +
            $"across {rows.Count} rows while the wallet balance is {wallet.Balance}.");
        Assert.Equal(100m - spent, wallet.Balance);
    }

    [Fact]
    public async Task Concurrent_incomes_update_the_balance_by_every_stored_row()
    {
        var walletId = await SeedWalletAsync(100m);

        await RunPairAsync(walletId, "INCOME", 40m);

        var (wallet, rows) = await ReadAsync(walletId);
        var net = Net(rows);

        Assert.Equal(100m + net, wallet.Balance);
    }

    [Fact]
    public async Task Concurrent_non_income_movements_update_the_balance_by_every_stored_row()
    {
        var walletId = await SeedWalletAsync(100m);

        await RunPairAsync(walletId, "TRANSFER", 30m);

        var (wallet, rows) = await ReadAsync(walletId);
        var net = Net(rows);

        Assert.Equal(100m + net, wallet.Balance);
    }

    private async Task RunPairAsync(Guid walletId, string type, decimal amount)
    {
        var gate = new SaveRaceGate();
        _barrier.Gate = gate;
        try
        {
            await using var left = new AppDbContext(Options());
            await using var right = new AppDbContext(Options());
            var first = new TreasuryController(left);
            var second = new TreasuryController(right);

            await Task.WhenAll(
                InvokeAsync(first, Movement(walletId, type, amount)),
                InvokeAsync(second, Movement(walletId, type, amount)));
        }
        finally
        {
            _barrier.Gate = null;
        }
    }

    private static async Task InvokeAsync(TreasuryController controller, FinancialTransaction movement)
    {
        try
        {
            await controller.PostTransaction(movement);
        }
        catch (Exception)
        {
            // A rejected concurrent update may throw. The assertions read the database.
        }
    }

    private async Task<Guid> SeedWalletAsync(decimal balance)
    {
        await using var context = new AppDbContext(Options());
        var wallet = new Wallet
        {
            Id = Guid.NewGuid(),
            Name = "Caja",
            Type = "CASH",
            Currency = "ARS",
            Balance = balance,
            IsActive = true
        };
        context.Wallets.Add(wallet);
        await context.SaveChangesAsync();
        return wallet.Id;
    }

    private async Task<(Wallet Wallet, List<FinancialTransaction> Rows)> ReadAsync(Guid walletId)
    {
        await using var context = new AppDbContext(Options());
        var wallet = await context.Wallets.SingleAsync(candidate => candidate.Id == walletId);
        var rows = await context.FinancialTransactions
            .Where(row => row.WalletId == walletId)
            .ToListAsync();
        return (wallet, rows);
    }

    private DbContextOptions<AppDbContext> Options()
    {
        return new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_databasePath}")
            .AddInterceptors(_barrier)
            .Options;
    }

    private static FinancialTransaction Movement(Guid walletId, string type, decimal amount)
    {
        return new FinancialTransaction
        {
            WalletId = walletId,
            Type = type,
            Amount = amount,
            Description = type
        };
    }

    private static decimal Net(IEnumerable<FinancialTransaction> rows)
    {
        return rows.Sum(row => row.Type == "INCOME" ? row.Amount : -row.Amount);
    }
}

/// <summary>
/// Releases both callers only after each has entered SaveChanges, which is after
/// the balance was read and replaced in memory. If the other caller never arrives,
/// the first proceeds so a row lock taken before save can commit and unblock it.
/// </summary>
internal sealed class SaveRaceGate
{
    private int _arrived;
    private readonly TaskCompletionSource _peerArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task ArriveAsync()
    {
        if (Interlocked.Increment(ref _arrived) == 1)
        {
            await Task.WhenAny(_peerArrived.Task, Task.Delay(TimeSpan.FromSeconds(3)));
            _release.TrySetResult();
            return;
        }

        _peerArrived.TrySetResult();
        await _release.Task;
    }
}

internal sealed class SaveBarrierInterceptor : SaveChangesInterceptor
{
    public SaveRaceGate? Gate { get; set; }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (Gate != null)
        {
            await Gate.ArriveAsync();
        }

        return result;
    }

    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result)
    {
        if (Gate != null)
        {
            Gate.ArriveAsync().GetAwaiter().GetResult();
        }

        return result;
    }
}
