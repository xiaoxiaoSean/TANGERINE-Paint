using ModelContextProtocol;

namespace TANGERINE_Paint;

internal sealed record OperationProgress(string OperationId, string Kind, string Stage, string Status, long? Completed, long? Total, string? Error);
internal sealed class PaintOperation(string kind, CancellationToken request, Action notify, IProgress<ProgressNotificationValue>? client)
{
    private readonly CancellationTokenSource _source = CancellationTokenSource.CreateLinkedTokenSource(request);
    private OperationProgress _state = new(Guid.NewGuid().ToString("N"), kind, "prepare", "running", null, null, null);
    private long _lastUpdate;
    private bool _disposed, _committed;
    private readonly object _lifetime = new();
    public OperationProgress State => Volatile.Read(ref _state);
    public CancellationToken Token => _source.Token;
    public void Cancel() { lock (_lifetime) { if (!_disposed && !_committed && State.Status == "running") _source.Cancel(); } }
    public void Commit(Action commit)
    {
        lock (_lifetime)
        {
            _source.Token.ThrowIfCancellationRequested(); commit(); _committed = true;
        }
    }
    public void Phase(string stage) => Update(stage, null, null, force: true);
    public void Update(string stage, long? completed, long? total, bool force = false)
    {
        if (State.Status != "running") return;
        var previous = State;
        Volatile.Write(ref _state, previous with { Stage = stage, Completed = completed, Total = total });
        var now = Environment.TickCount64;
        if (!force && previous.Stage == stage && now - Interlocked.Read(ref _lastUpdate) < 100) return;
        Interlocked.Exchange(ref _lastUpdate, now);
        notify();
        if (completed is long n)
        {
            // Protocol progress must keep increasing even when the displayed measurement changes phase.
            long value = Interlocked.Increment(ref _sequence);
            client?.Report(new() { Progress = value, Message = total is long t ? $"{stage}: {n}/{t}" : $"{stage}: {n}" });
        }
    }
    private long _sequence;
    public void End(string state, string? error = null)
    {
        var previous = State;
        Volatile.Write(ref _state, previous with { Status = state, Error = error, Stage = state == "completed" ? "complete" : previous.Stage });
        lock (_lifetime) { if (!_disposed) { _disposed = true; _source.Dispose(); } }
        notify();
    }
}
