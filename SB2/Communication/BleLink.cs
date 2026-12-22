using System.Globalization;
using System.Text;
using Windows.Devices.Bluetooth.GenericAttributeProfile;

namespace SB2;

internal sealed class BleLink
{
    private sealed record Pending(byte Type, long Sent, TaskCompletionSource<Reply> Completion);
    private static readonly string[] Errors = ["成功", "数据或参数不合法", "接管模式已变化或未满足 CH7 低档回中条件",
        "未确认停稳或输出锁定", "尚未进入调参", "状态或参数版本已变化", "固件繁忙"];
    private readonly IBlePort _port;
    private readonly Action<Frame> _onFrame;
    private readonly Action<string> _onClose;
    private readonly Action<byte[]>? _onRaw;
    private readonly Wire _wire = new();
    private readonly Dictionary<uint, Pending> _pending = [];
    private readonly Dictionary<uint, long> _pings = [];
    private readonly StringBuilder _line = new();
    private TaskCompletionSource? _handshake, _bye;
    private Task<bool> _writing = Task.FromResult(true);
    private bool _closing;
    private uint _sequence;
    private int _failedWrites;

    public BleDevice Device { get; }
    public bool Closed { get; private set; }
    public bool Opened { get; private set; }
    public bool Superseded { get; private set; }
    public bool Writing => !_writing.IsCompleted;
    public uint Nonce { get; private set; }
    public long ReceivedBytes { get; private set; }
    public long ReceivedFrames { get; private set; }
    public LinkStats Stats { get; } = new();
    private bool Ready => Opened && Nonce != 0 && !Closed && !_closing && !Writing;

    public static Task ScanAsync(Action<BleDevice> found, CancellationToken ct) => GattPort.ScanAsync(found, ct);

    public BleLink(BleDevice device, Action<Frame> onFrame, Action<string> onClose,
        Action<byte[]>? onRaw = null, IBlePort? port = null)
    {
        Device = device;
        _onFrame = onFrame;
        _onClose = onClose;
        _onRaw = onRaw;
        _port = port ?? new GattPort(device);
    }

    public async Task OpenAsync()
    {
        try
        {
            await _port.OpenAsync(Receive, Fail);
            if (Closed || _closing) throw new InvalidOperationException("连接已关闭");
            Opened = true;
        }
        catch (Exception e)
        {
            End();
            throw new InvalidOperationException($"{Device.Name} 连接失败，请核对 FFE0 / FFE1 和蓝牙权限（{e.Message}）", e);
        }
    }

    public async Task HandshakeAsync()
    {
        if (!Opened || Closed || _closing || Writing || _onRaw != null || Nonce != 0 || _handshake != null)
            throw new InvalidOperationException("当前连接无法握手");
        _handshake = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _ = Submit("WEBUI_CONNECT\r\n"u8.ToArray());
            await _handshake.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (TimeoutException)
        {
            throw new TimeoutException("未收到 WEBUI_OK，请检查 UART7 双向链路、115200 8N1 和固件版本");
        }
        finally { _handshake = null; }
    }

    private void Receive(byte[] bytes)
    {
        if (Closed || bytes.Length == 0) return;
        ReceivedBytes += bytes.Length;
        if (_onRaw != null)
        {
            _onRaw(bytes);
            return;
        }
        // The handshake and the first binary frame may share one notification.
        int offset = 0;
        while (offset < bytes.Length && (Nonce == 0 || _closing))
        {
            byte b = bytes[offset++];
            if (b != '\n')
            {
                if (_line.Length >= 96) _line.Remove(0, 1);
                _line.Append((char)b);
                continue;
            }
            string line = _line.ToString().Trim();
            _line.Clear();
            if (_closing)
            {
                if (line == "WEBUI_BYE") _bye?.TrySetResult();
                continue;
            }
            if (_handshake != null && line.Split(' ') is ["WEBUI_OK", var id, var stamp]
                && uint.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out uint nonce) && nonce > 0
                && uint.TryParse(stamp, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                Nonce = nonce;
                _handshake.TrySetResult();
            }
        }
        if (offset < bytes.Length) _wire.Feed(bytes.AsSpan(offset), Consume);
        Stats.CrcErrors = _wire.CrcErrors;
    }

    private void Consume(Frame frame)
    {
        if (Closed || _closing) return;
        if (frame.Type == 4 && frame.Argument > 0 && frame.Sequence != 0 &&
            unchecked((int)(frame.Sequence - Nonce)) > 0)
        {
            Superseded = true;
            Fail("检测到新的工作台会话，已退出并停止自动重连");
            return;
        }
        ++ReceivedFrames;
        if (frame.Type == 3)
        {
            AcceptReply(frame);
            return;
        }
        Stats.Receive(frame, Nonce, Environment.TickCount64);
        if (frame.Type != 9) _onFrame(frame);
    }

    private void AcceptReply(Frame frame)
    {
        byte[] body = frame.Body;
        if (body.Length < 10 || BitConverter.ToUInt32(body) != Nonce) return;
        if (body[4] == 25)
        {
            if (_pings.Remove(frame.Sequence, out long sent)) Stats.RoundTrip(sent);
            return;
        }
        if (!_pending.TryGetValue(frame.Sequence, out var request) || request.Type != body[4]) return;
        _pending.Remove(frame.Sequence);
        Stats.RoundTrip(request.Sent);
        if (body[5] == 0)
            request.Completion.TrySetResult(new Reply(BitConverter.ToUInt32(body, 6), body[10..]));
        else
            request.Completion.TrySetException(new InvalidOperationException(
                body[5] < Errors.Length ? Errors[body[5]] : "固件拒绝请求"));
    }

    private async Task<GattCommunicationStatus> WriteChunksAsync(byte[] bytes)
    {
        for (int i = 0; i < bytes.Length; i += 20)
        {
            if (Closed || !_port.Connected) throw new InvalidOperationException("蓝牙已断开");
            var status = await _port.WriteAsync(bytes.AsMemory(i, Math.Min(20, bytes.Length - i)));
            if (status != GattCommunicationStatus.Success) return status;
        }
        return GattCommunicationStatus.Success;
    }

    // Only one batch can be in flight. Periodic targets are dropped, never queued.
    private Task<bool> Submit(byte[] bytes, bool periodic = false) =>
        _writing = WriteBatchAsync(bytes, periodic);

    private async Task<bool> WriteBatchAsync(byte[] bytes, bool periodic)
    {
        try
        {
            var status = await WriteChunksAsync(bytes).WaitAsync(TimeSpan.FromMilliseconds(500));
            if (status == GattCommunicationStatus.Success)
            {
                _failedWrites = 0;
                return true;
            }
            if (periodic && status == GattCommunicationStatus.Unreachable && !Closed && _port.Connected &&
                ++_failedWrites < 3)
            {
                ++Stats.Skipped;
                Stats.SentStamp = null;
                Stats.LastPing = null;
                return false;
            }
            Fail($"蓝牙写入失败（{status}）");
        }
        catch (TimeoutException) { Fail("蓝牙写入超时"); }
        catch (Exception e) { Fail($"蓝牙写入失败（{e.Message}）"); }
        return false;
    }

    public Task<bool> SendRawAsync(byte[] data) =>
        _onRaw != null && Opened && !Closed && !_closing && !Writing && data.Length is > 0 and <= 512
            ? Submit(data) : Task.FromResult(false);

    public bool TrySend(byte type, uint stamp, byte[] extra)
    {
        if (!Ready || type is not (17 or 29)) return false;
        _ = Submit(Wire.Request(type, ++_sequence, stamp, Nonce, extra), true);
        return true;
    }

    public void Service(uint stamp, double ageMs, byte[]? drive)
    {
        long now = Environment.TickCount64;
        bool ping = !Stats.LastPing.HasValue || now - Stats.LastPing.Value >= 100;
        if (drive != null && ageMs >= 80)
        {
            ++Stats.Stale;
            drive = null;
        }
        if (Stats.SentStamp == stamp) drive = null;
        if (drive == null && !ping) return;
        if (Writing) ++Stats.Busy;
        if (!Ready) return;

        byte[] batch = [];
        if (drive != null)
        {
            batch = Wire.Request(24, ++_sequence, stamp, Nonce, drive);
            Stats.Drive(stamp, now);
        }
        if (ping)
        {
            var heartbeat = Wire.Request(Stats.NextPing(now), ++_sequence, stamp, Nonce);
            _pings[_sequence] = now;
            if (_pings.Count > 16) _pings.Remove(_pings.MinBy(p => p.Value).Key);
            batch = batch.Length > 0 ? [.. batch, .. heartbeat] : heartbeat;
        }
        _ = Submit(batch, true);
    }

    public async Task WaitForWriteAsync()
    {
        if (Writing) await Task.WhenAny(_writing, Task.Delay(120));
    }

    public Task<Reply> CommandAsync(byte type, uint stamp, byte[]? extra = null) =>
        RequestAsync(type, stamp, extra, 1500);

    private async Task<Reply> RequestAsync(byte type, uint stamp, byte[]? extra, int timeoutMs)
    {
        if (!Ready) throw new InvalidOperationException("蓝牙写入不可用");
        uint sequence = ++_sequence;
        var bytes = Wire.Request(type, sequence, stamp, Nonce, extra);
        var request = new Pending(type, Environment.TickCount64, new(TaskCreationOptions.RunContinuationsAsynchronously));
        _pending.Add(sequence, request);
        try
        {
            _ = Submit(bytes);
            return await request.Completion.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
        }
        catch (TimeoutException)
        {
            ++Stats.Timeouts;
            throw new TimeoutException("回执超时，请读回状态后重试");
        }
        finally { _pending.Remove(sequence); }
    }

    public async Task<Reply> SpinCommandAsync(byte type, byte[]? extra, Func<uint?> getStamp)
    {
        if (type is not (30 or 31 or 23)) throw new ArgumentException("无效运动请求");
        for (int attempt = 0; ; ++attempt)
        {
            if (Writing) await _writing;
            if (!Ready || getStamp() is not uint stamp) throw new InvalidOperationException("运动请求已取消");
            if (attempt != 0)
            {
                if (type == 23) ++Stats.StopRetries;
                else ++Stats.Retries;
            }
            try { return await RequestAsync(type, stamp, extra, 90); }
            catch (TimeoutException) when (attempt < 9) { }
        }
    }

    private void Fail(string reason)
    {
        if (Closed) return;
        End(reason);
        if (!_closing) _onClose(reason);
    }

    private void End(string reason = "蓝牙已断开")
    {
        if (Closed) return;
        Closed = true;
        _handshake?.TrySetException(new InvalidOperationException(reason));
        _bye?.TrySetResult();
        foreach (var request in _pending.Values)
            request.Completion.TrySetException(new InvalidOperationException(reason));
        _pending.Clear();
        _port.Dispose();
    }

    public async Task CloseAsync()
    {
        if (Closed || _closing) return;
        _closing = true;
        try
        {
            if (Writing) await Task.WhenAny(_writing, Task.Delay(100));
            if (Nonce != 0 && !Writing && !Closed)
            {
                _bye = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var sent = Submit(Wire.Request(26, ++_sequence, 0, Nonce));
                await Task.WhenAny(Task.WhenAll(sent, _bye.Task), Task.Delay(180));
            }
            if (Opened && !Closed && !Writing)
                await _port.UnsubscribeAsync().WaitAsync(TimeSpan.FromMilliseconds(300));
        }
        catch (TimeoutException) { /* Closing a broken connection must not hold up recovery. */ }
        finally { End(); }
    }
}
