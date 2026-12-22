namespace SB2;

internal sealed class LossWindow
{
    private uint? _last;
    private long _missing;
    private readonly Queue<(long At, uint Missing)> _samples = new();

    public void Add(uint sequence, long now)
    {
        uint delta = _last.HasValue ? unchecked(sequence - _last.Value) : 1;
        if (delta is 0 or >= 0x80000000) return;
        _last = sequence;
        _samples.Enqueue((now, delta - 1));
        _missing += delta - 1;
        Read(now);
    }

    public (long Missing, long Total) Read(long now)
    {
        while (_samples.TryPeek(out var sample) && now - sample.At >= 10_000)
            _missing -= _samples.Dequeue().Missing;
        return (_missing, _missing + _samples.Count);
    }

    public override string ToString()
    {
        var (missing, total) = Read(Environment.TickCount64);
        return total > 0 ? $"{100.0 * missing / total:F1}% ({missing}/{total})" : "—";
    }
}

internal sealed class LinkStats
{
    private readonly LossWindow _overview = new(), _detail = new();
    private readonly Queue<long> _rtt = new(), _drives = new();
    private long? _lastOverview, _lastDrive, _pingGap, _healthySince;
    private long _maxGap, _lastRtt;
    private (byte Tier, uint Busy, uint Errors, long At)? _uart;
    private int _requestedTier;
    private static long Now => Environment.TickCount64;
    private bool Recent => _uart.HasValue && Now - _uart.Value.At < 6000;

    internal int CrcErrors, Busy, Stale, Skipped, Retries, StopRetries, Timeouts;
    internal long? LastPing;
    internal uint? SentStamp;

    public int Tier => _uart?.Tier ?? _requestedTier;
    public string OverviewLoss => _overview.ToString();
    public string DetailLoss => _detail.ToString();
    public string TelemetryTier => Recent ? Tier switch
    {
        0 => "正常 · 100 ms", 1 => "降频 · 160 ms", _ => "省流 · 240 ms"
    } : _uart.HasValue ? "诊断过期" : "等待板端确认";
    public string UartTx => Recent ? $"{_uart?.Busy} / {_uart?.Errors}" : "—";
    public string RxCrc => $"{CrcErrors} 次";
    public string Rtt => _rtt.Count > 0 && Now - _lastRtt < 3000
        ? $"{_rtt.Last()} ms / {_rtt.Average():F0} ms" : "—";
    public string RetryCount => $"{Retries} / {StopRetries} 次";
    public string AckTimeouts => $"{Timeouts} 次";
    public string DriveHz => $"{_drives.Count(t => Now - t < 1000)} Hz";
    public string DriveGap => _maxGap > 0 ? $"{_maxGap} ms" : "—";
    public string PingGap => _pingGap.HasValue ? $"{_pingGap} ms" : "—";
    public string BusyCount => $"{Busy} / {Stale} / {Skipped}";

    public void ResetDrive()
    {
        _lastDrive = null;
        SentStamp = null;
    }

    internal void Receive(Frame frame, uint nonce, long now)
    {
        if (frame.Type == 1)
        {
            _overview.Add(frame.Sequence, now);
            _lastOverview = now;
        }
        if (frame.Type == 2) _detail.Add(frame.Sequence, now);
        if (frame.Type == 9 && frame.Sequence == nonce && frame.Body.Length == 9 && frame.Body[0] <= 2)
            _uart = (frame.Body[0], BitConverter.ToUInt32(frame.Body, 1), BitConverter.ToUInt32(frame.Body, 5), now);
    }

    internal void RoundTrip(long sent)
    {
        _lastRtt = Now;
        _rtt.Enqueue(_lastRtt - sent);
        if (_rtt.Count > 10) _rtt.Dequeue();
    }

    internal void Drive(uint stamp, long now)
    {
        SentStamp = stamp;
        if (_lastDrive.HasValue) _maxGap = Math.Max(_maxGap, now - _lastDrive.Value);
        _lastDrive = now;
        _drives.Enqueue(now);
        while (now - _drives.Peek() >= 1000) _drives.Dequeue();
    }

    // Request lower bandwidth immediately, restore only one level per healthy 5 s.
    internal byte NextPing(long now)
    {
        if (LastPing.HasValue) _pingGap = now - LastPing.Value;
        LastPing = now;
        _lastOverview ??= now;
        long age = now - _lastOverview.Value;
        var (missing, total) = _overview.Read(now);
        double loss = total >= 8 ? (double)missing / total : 0;
        int requested = age > 1200 || loss > .15 ? 2 : age > 600 || loss > .05 ? 1 : 0;
        _requestedTier = Math.Max(requested, _requestedTier);
        if (total >= 8 && loss <= .02 && age <= 600 && _requestedTier > 0)
        {
            _healthySince ??= now;
            if (now - _healthySince.Value >= 5000)
            {
                --_requestedTier;
                _healthySince = null;
            }
        }
        else _healthySince = null;
        // EconomyPing requires the new firmware's 0x09 diagnostic frame.
        return _requestedTier == 2 && _uart.HasValue ? (byte)32 : _requestedTier > 0 ? (byte)28 : (byte)25;
    }
}
