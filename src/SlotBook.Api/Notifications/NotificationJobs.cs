using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SlotBook.Api.Bookings;
using SlotBook.Api.Data;

namespace SlotBook.Api.Notifications;

public sealed class NotificationJobs(
    AppDbContext db, IEmailSender sender, Outbox outbox, IOptions<BookingOptions> options,
    TimeProvider clock, ILogger<NotificationJobs> log)
{
    public const int MaxAttempts = 5;

    /// <summary>
    /// Sends due outbox emails. Rows are locked with FOR UPDATE SKIP LOCKED, so several app instances
    /// can run this at once without sending anything twice. Failures retry with exponential backoff.
    /// </summary>
    public async Task<int> DispatchAsync(CancellationToken ct, int batchSize = 25)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var due = await db.Notifications
            .FromSql($"""
                SELECT * FROM notifications
                WHERE sent_at IS NULL AND NOT failed AND next_attempt_at <= {now}
                ORDER BY id
                LIMIT {batchSize}
                FOR UPDATE SKIP LOCKED
                """)
            .ToListAsync(ct);

        var sent = 0;
        foreach (var n in due)
        {
            n.Attempts++;
            try
            {
                await sender.SendAsync(n.ToEmail, n.Subject, n.Body, ct);
                n.SentAt = now;
                n.LastError = null;
                sent++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                n.LastError = ex.Message.Length > 500 ? ex.Message[..500] : ex.Message;
                n.Failed = n.Attempts >= MaxAttempts;
                n.NextAttemptAt = now + Backoff(n.Attempts);
                log.LogWarning(ex, "Email {Id} failed (attempt {Attempt})", n.Id, n.Attempts);
            }
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return sent;
    }

    /// <summary>30s, 1m, 2m, 4m... between attempts.</summary>
    public static TimeSpan Backoff(int attempts) => TimeSpan.FromSeconds(30 * Math.Pow(2, attempts - 1));

    /// <summary>Queues a reminder for each confirmed booking starting within the reminder window.</summary>
    public async Task<int> QueueRemindersAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var horizon = now.AddHours(options.Value.ReminderHoursBefore);
        var due = await db.Bookings.Include(b => b.Client).Include(b => b.Service).Include(b => b.Staff)
            .Where(b => b.Status == BookingStatus.Confirmed && b.ReminderSentAt == null && b.StartsAt > now && b.StartsAt <= horizon)
            .OrderBy(b => b.StartsAt)
            .Take(200)
            .ToListAsync(ct);

        foreach (var b in due)
        {
            b.ReminderSentAt = now;
            outbox.Reminder(b.Client, b, b.Service, b.Staff);
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another instance (or a reschedule) touched one of these rows first; the next pass retries.
            return 0;
        }
        return due.Count;
    }
}
