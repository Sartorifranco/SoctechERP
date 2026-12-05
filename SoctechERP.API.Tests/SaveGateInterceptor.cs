using Microsoft.EntityFrameworkCore.Diagnostics;

namespace SoctechERP.API.Tests;

/// <summary>
/// Holds the first SaveChanges of a receive so a second receive can run
/// after the status check and before the first write commits.
/// </summary>
public sealed class SaveGateInterceptor : SaveChangesInterceptor
{
    private int _holds;
    private TaskCompletionSource _release = NewSource();
    private TaskCompletionSource _firstEntered = NewSource();

    public bool HoldFirstSave { get; private set; }

    public Task FirstEntered => _firstEntered.Task;

    public void Arm()
    {
        _release = NewSource();
        _firstEntered = NewSource();
        Interlocked.Exchange(ref _holds, 0);
        HoldFirstSave = true;
    }

    public void ReleaseAndDisarm()
    {
        HoldFirstSave = false;
        _release.TrySetResult();
    }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (HoldFirstSave && Interlocked.Increment(ref _holds) == 1)
        {
            var release = _release;
            _firstEntered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
        }

        return await base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    private static TaskCompletionSource NewSource()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
