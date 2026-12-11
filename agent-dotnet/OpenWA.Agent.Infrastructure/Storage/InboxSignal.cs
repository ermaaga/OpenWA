namespace OpenWA.Agent.Infrastructure.Storage;

/// <summary>Wakes the inbox worker as soon as a message is stored, instead of waiting for its next poll.</summary>
public sealed class InboxSignal
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    public void Notify()
    {
        try { _signal.Release(); }
        catch (SemaphoreFullException) { } // already signalled
    }

    public Task WaitAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);
}
