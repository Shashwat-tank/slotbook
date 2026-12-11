using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SlotBook.Api.Data;

namespace SlotBook.Api.Notifications;

/// <summary>Wakes the email dispatcher right after a save that added outbox rows, instead of waiting for its next poll.</summary>
public sealed class OutboxInterceptor(NotificationSignal signal) : SaveChangesInterceptor
{
    private bool _pending;

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData e, InterceptionResult<int> result, CancellationToken ct = default)
    {
        _pending |= e.Context?.ChangeTracker.Entries<Notification>().Any(x => x.State == EntityState.Added) == true;
        return base.SavingChangesAsync(e, result, ct);
    }

    public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData e, int result, CancellationToken ct = default)
    {
        if (_pending && e.Context?.Database.CurrentTransaction is null)
        {
            _pending = false;
            signal.Notify();
        }
        return await base.SavedChangesAsync(e, result, ct);
    }
}
