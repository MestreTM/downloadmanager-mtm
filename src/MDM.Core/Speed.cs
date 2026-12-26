using System.Diagnostics;

namespace Mdm.Core;

/// <summary>Velocidade média dos últimos segundos; Sample() é chamado pelo relógio do gerenciador.</summary>
internal sealed class SpeedMeter
{
    private const int Window = 8;
    private readonly Queue<(long Time, long Bytes)> _samples = new();
    private readonly Lock _lock = new();
    private long _total;

    public double BytesPerSecond { get; private set; }

    public void Add(long bytes) => Interlocked.Add(ref _total, bytes);

    public void Reset()
    {
        lock (_lock)
        {
            _samples.Clear();
            _samples.Enqueue((Stopwatch.GetTimestamp(), Interlocked.Read(ref _total)));
            BytesPerSecond = 0;
        }
    }

    public void Sample()
    {
        lock (_lock)
        {
            var now = (Time: Stopwatch.GetTimestamp(), Bytes: Interlocked.Read(ref _total));
            _samples.Enqueue(now);
            while (_samples.Count > Window) _samples.Dequeue();
            var first = _samples.Peek();
            var seconds = Stopwatch.GetElapsedTime(first.Time, now.Time).TotalSeconds;
            BytesPerSecond = seconds > 0.05 ? (now.Bytes - first.Bytes) / seconds : 0;
        }
    }
}

/// <summary>Limitador por reserva de tempo: várias conexões compartilham o mesmo teto.</summary>
internal sealed class SpeedLimiter
{
    private readonly Lock _lock = new();
    private long _limit;
    private long _next;

    public long BytesPerSecond
    {
        get => Interlocked.Read(ref _limit);
        set { lock (_lock) { if (_limit == value) return; Interlocked.Exchange(ref _limit, value); _next = 0; } }
    }

    /// <summary>Leituras menores quando o limite é baixo, para o fluxo ficar contínuo.</summary>
    public int ChunkSize(int max) => BytesPerSecond is > 0 and var l ? (int)Math.Clamp(l / 10, 1024, max) : max;

    public async ValueTask WaitAsync(int bytes, CancellationToken ct)
    {
        TimeSpan delay;
        lock (_lock)
        {
            if (_limit <= 0) return;
            var now = Stopwatch.GetTimestamp();
            _next = Math.Max(_next, now);
            delay = Stopwatch.GetElapsedTime(now, _next);
            _next += (long)((double)bytes / _limit * Stopwatch.Frequency);
        }
        if (delay > TimeSpan.FromMilliseconds(2)) await Task.Delay(delay, ct).ConfigureAwait(false);
    }
}
