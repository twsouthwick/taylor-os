using System.Threading.Channels;

namespace TayOs.Services;

internal sealed class JobSignal
{
    private readonly Channel<bool> _channel = Channel.CreateBounded<bool>(1);

    public void Pulse() => _channel.Writer.TryWrite(true);

    public async Task WaitAsync(TimeSpan pollInterval, TimeProvider time, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(pollInterval, time);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            await _channel.Reader.ReadAsync(wait.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // PostgreSQL may have changed without a local signal.
        }
    }
}

internal sealed class JobSignals
{
    public JobSignal Worker { get; } = new();
    public JobSignal InboxSchedule { get; } = new();
}
