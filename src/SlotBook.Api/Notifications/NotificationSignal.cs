using System.Threading.Channels;

namespace SlotBook.Api.Notifications;

/// <summary>
/// Lets request code wake a background worker immediately instead of waiting for its next poll.
/// Bounded to one pending wake-up, so bursts of signals collapse into a single pass.
/// </summary>
public abstract class WorkerSignal
{
    private readonly Channel<bool> _channel = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public void Notify() => _channel.Writer.TryWrite(true);

    /// <summary>Waits until signalled or until <paramref name="timeout"/> passes.</summary>
    public async Task WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try { await _channel.Reader.ReadAsync(cts.Token); }
        catch (OperationCanceledException) { } // timed out or shutting down; the caller checks ct
    }
}

public sealed class NotificationSignal : WorkerSignal;
public sealed class WaitlistSignal : WorkerSignal;
