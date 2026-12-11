using SlotBook.Api.Notifications;
using SlotBook.Api.Waitlist;

namespace SlotBook.Api.Infrastructure;

/// <summary>
/// Runs a scoped job in a loop: on a timer, or sooner when its signal fires. One failing pass is
/// logged and retried on the next tick rather than killing the worker.
/// </summary>
public abstract class LoopWorker(IServiceScopeFactory scopes, TimeProvider clock, ILogger logger) : BackgroundService
{
    protected abstract TimeSpan Interval { get; }
    protected virtual WorkerSignal? Signal => null;
    protected abstract Task RunOnceAsync(IServiceProvider services, CancellationToken ct);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await RunOnceAsync(scope.ServiceProvider, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogError(ex, "{Worker} pass failed", GetType().Name);
            }

            if (Signal is { } signal)
                await signal.WaitAsync(Interval, ct);
            else
                await Task.Delay(Interval, clock, ct).ContinueWith(_ => { }, TaskScheduler.Default);
        }
    }
}

public sealed class NotificationDispatcher(IServiceScopeFactory s, TimeProvider c, NotificationSignal signal, ILogger<NotificationDispatcher> l)
    : LoopWorker(s, c, l)
{
    protected override TimeSpan Interval => TimeSpan.FromSeconds(10);
    protected override WorkerSignal Signal => signal;
    protected override Task RunOnceAsync(IServiceProvider sp, CancellationToken ct) =>
        sp.GetRequiredService<NotificationJobs>().DispatchAsync(ct);
}

public sealed class ReminderWorker(IServiceScopeFactory s, TimeProvider c, ILogger<ReminderWorker> l) : LoopWorker(s, c, l)
{
    protected override TimeSpan Interval => TimeSpan.FromMinutes(1);
    protected override Task RunOnceAsync(IServiceProvider sp, CancellationToken ct) =>
        sp.GetRequiredService<NotificationJobs>().QueueRemindersAsync(ct);
}

public sealed class WaitlistWorker(IServiceScopeFactory s, TimeProvider c, WaitlistSignal signal, ILogger<WaitlistWorker> l)
    : LoopWorker(s, c, l)
{
    protected override TimeSpan Interval => TimeSpan.FromSeconds(30);
    protected override WorkerSignal Signal => signal;
    protected override Task RunOnceAsync(IServiceProvider sp, CancellationToken ct) =>
        sp.GetRequiredService<WaitlistService>().ProcessAsync(ct);
}
