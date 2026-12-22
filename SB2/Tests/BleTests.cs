using System.Reflection;
using System.Windows;
using Windows.Devices.Bluetooth.GenericAttributeProfile;

namespace SB2;

internal static class BleTests
{
    // Generated with webui/protocol.mjs. These bytes catch changes on either side
    // of the protocol that a round trip through the same C# codec would miss.
    static readonly byte[] Status = Convert.FromHexString("a55a0204ac0d2a000000ea0000006707ff000d3a");
    static readonly byte[] PrepareAck = Convert.FromHexString("a55a02031e0001000000eb0000002a000000bb15");
    static readonly byte[] Drive = Convert.FromHexString("a55a0218010001000000ea0000002a0000001885");
    static readonly byte[] Prepare = Convert.FromHexString("a55a011e120001000000ea0000002a000000010000000000003fdc05b80b03014934");

    private static void Check(bool valid, string context)
    {
        if (!valid) throw new InvalidOperationException("BLE · " + context);
    }

    public static void Run()
    {
        Check(Wire.Request(24, 1, 234, 42, [1, 0, 0, 0]).SequenceEqual(Drive), "v2 drive");
        Check(Wire.Request(30, 1, 234, 42, Prepare[18..^2]).SequenceEqual(Prepare), "v1 prepare");
        var wire = new Wire();
        var frames = new List<Frame>();
        byte[] corrupt = (byte[])Status.Clone();
        corrupt[19] ^= 1;
        wire.Feed([0xaa, .. corrupt, 0xa5], frames.Add);
        wire.Feed(Status.AsSpan(1, 3), frames.Add);
        wire.Feed([.. Status[4..], .. PrepareAck], frames.Add);
        Check(wire.CrcErrors == 1 && frames.Count == 2, "CRC and fragmented stream");
        Check(frames[0] is { Type: 4, Sequence: 42, Stamp: 234, Argument: 3500, Body: [103, 7, 255, 0] }, "control status");
        Check(frames[1] is { Type: 3, Sequence: 1, Body: [42, 0, 0, 0, 30, 0, 0, 0, 0, 0] }, "compact ACK");
        var body = new byte[82];
        BitConverter.GetBytes((short)-125).CopyTo(body, 0);
        BitConverter.GetBytes((short)780).CopyTo(body, 6);
        body[48] = 42;
        var overview = Wire.Encode(5, 1, 2, body);
        wire.Feed([.. overview[..20], .. Status], frames.Add);
        Check(frames.Count == 3 && frames[^1].Type == 4, "status preempts partial overview");
        foreach (byte b in overview) wire.Feed([b], frames.Add);
        var expanded = frames[^1];
        Check(expanded is { Type: 1, Body.Length: 114 } && expanded.Body[80] == 42 &&
              BitConverter.ToSingle(expanded.Body, 0) == -1.25f &&
              BitConverter.ToSingle(expanded.Body, 12) == .78f, "compact telemetry");

        var loss = new LossWindow();
        loss.Add(uint.MaxValue, 10);
        loss.Add(1, 20);
        loss.Add(1, 30);
        loss.Add(0, 40);
        Check(loss.Read(50) == (1, 3) && loss.Read(10_020) == (0, 0), "loss, wrap, duplicate, expiry");
        var stats = new LinkStats();
        Check(stats.NextPing(0) == 25 && stats.NextPing(610) == 28 && stats.NextPing(1210) == 28, "legacy tiers");
        stats.Receive(new Frame(9, 42, 1, new byte[9]), 42, 1250);
        Check(stats.NextPing(1300) == 32, "economy ping after link stats");
        for (uint i = 0; i < 110; i++)
        {
            stats.Receive(new Frame(1, i, 0, []), 42, 1400 + 100 * i);
            stats.NextPing(1400 + 100 * i);
        }
        Check(stats.NextPing(12400) == 25, "tier recovery");

        byte[] ascii = TerminalPanel.ParseBytes("?", false, true);
        Check(TerminalPanel.FormatBytes(ascii, true) == "3F 0D 0A", "terminal ASCII");
        Check(TerminalPanel.FormatBytes(TerminalPanel.ParseBytes("3F 0d 0a ff", true, false), false) == @"?\r\n\xFF", "terminal HEX");
        foreach (var (input, hex) in new[] { ("a", true), ("xx", true), ("中", false), (new string('a', 513), false) })
        {
            try { TerminalPanel.ParseBytes(input, hex, false); throw new Exception("invalid terminal input"); }
            catch (FormatException) { }
        }
        Task.Run(TestSessionAsync).GetAwaiter().GetResult();
    }

    private sealed class MockPort : IBlePort
    {
        public bool Connected { get; private set; }
        public bool Unsubscribed;
        public Action<byte[]> Notify = null!;
        public Action<byte[]>? Sent;
        public List<byte[]> Parts = [];
        public GattCommunicationStatus StatusCode;

        public Task OpenAsync(Action<byte[]> receive, Action<string> disconnected)
        {
            Connected = true;
            Notify = receive;
            return Task.CompletedTask;
        }

        public Task<GattCommunicationStatus> WriteAsync(ReadOnlyMemory<byte> part)
        {
            var data = part.ToArray();
            Parts.Add(data);
            if (part.Span.SequenceEqual("WEBUI_CONNECT\r\n"u8))
            {
                Notify("CLI\r\nWEBUI_OK 0 1\r\nWEBUI_O"u8.ToArray());
                Notify([.. "K 42 210\r\n"u8, .. Status]);
            }
            else if (data.Length == 20 && data[3] == 26) Notify("\r\nWEBUI_BYE\r\n"u8.ToArray());
            else Sent?.Invoke(data);
            return Task.FromResult(StatusCode);
        }

        public Task UnsubscribeAsync()
        {
            Unsubscribed = true;
            return Task.CompletedTask;
        }
        public void Dispose() => Connected = false;
    }

    // 在未激活的离屏窗口里注入模拟会话，检查失焦事件和周期任务实际发送的帧。
    public static void TestDriveFocus()
    {
        var window = new MainWindow();
        const BindingFlags members = BindingFlags.DeclaredOnly | BindingFlags.NonPublic | BindingFlags.Instance;
        void Set(string name, object value) => typeof(MainWindow).GetField(name, members)!.SetValue(window, value);
        void Call(string name, params object[] args) => typeof(MainWindow).GetMethod(name, members)!.Invoke(window, args);

        var port = new MockPort();
        var link = new BleLink(new BleDevice("QYGNB", 0), f => Call("Receive", f),
            error => throw new InvalidOperationException(error), port: port);
        Set("link", link);
        link.OpenAsync().GetAwaiter().GetResult();
        link.HandshakeAsync().GetAwaiter().GetResult();
        Set("ready", true);
        port.Sent = data =>
        {
            if (data[3] == 23)
                port.Notify(Wire.Encode(3, BitConverter.ToUInt32(data, 6), 500, [42, 0, 0, 0], 23));
        };

        uint stamp = 300;
        Set("limits", new PathLimits(1, 2.5f, 1.5f, 6, false, 1.5f, 2, 7));
        port.Notify(Wire.Encode(4, 42, stamp, [39, 3, 255, 0], 3500));
        Call("Render");
        Check(window.Rage.IsEnabled && window.Rage.Opacity == 1 &&
            window.Rage.Foreground.ToString() == "#FF953B09" && window.Rage.Background.ToString() == "#FFFFF6EB" &&
            window.Rage.BorderBrush.ToString() == "#FFE9B786", "狂暴旋转启用配色");

        void Prepare(bool spinOnly = true, bool rage = false, int desired = 2, byte motion = 6, bool starting = false)
        {
            Call("ResetMotion");
            Set("starting", starting);
            Set("claimed", !starting);
            Set("spinOnly", spinOnly);
            Set("rage", rage);
            Set("desired", desired);
            Set("runPayload", BitConverter.GetBytes(1));
            Set("changeAt", Environment.TickCount64);
            port.Notify(Wire.Encode(4, 42, ++stamp, [99, 3, 255, (byte)(motion << 5)], 3500));
            port.Parts.Clear();
        }

        void CheckLoss(string scenario, bool keepSpinning = false, long age = 0)
        {
            Call("OnDeactivate", window, EventArgs.Empty);
            Check(port.Parts.Any(p => p[3] == 23) != keepSpinning, scenario + " · 失焦事件");
            long now = Environment.TickCount64;
            Set("lastControl", now - age);
            Call("Service", now);
            bool drive = keepSpinning && age < 80;
            Check(port.Parts.Any(p => p[3] == 24) == drive, scenario + " · 续行帧");
            Check(port.Parts.Any(p => p[3] == 23) == (!keepSpinning || age >= 1000), scenario + " · 停止帧");
        }

        Prepare();
        CheckLoss("普通原地旋转", keepSpinning: true);
        Call("Render");
        Check(window.DriveState.Text.Contains("失焦后继续旋转"), "普通旋转显示失焦提示");
        port.Parts.Clear();
        Call("StopClick", window.Stop, new RoutedEventArgs());
        Call("Service", Environment.TickCount64);
        Check(port.Parts.Any(p => p[3] == 23) && !port.Parts.Any(p => p[3] == 24), "总暂停仍撤权并取消续行");

        window.WindowState = WindowState.Minimized;
        Prepare();
        CheckLoss("最小化后续转", keepSpinning: true);
        port.Parts.Clear();
        port.Notify(Wire.Encode(4, 42, ++stamp, [99, 3, 255, 4 << 5], 3500));
        Call("Service", Environment.TickCount64);
        Check(port.Parts.Any(p => p[3] == 23) && !port.Parts.Any(p => p[3] == 24),
            "后台运动反馈不再匹配时立即停止");
        Prepare();
        CheckLoss("过期反馈不续行", keepSpinning: true, age: 80);
        Prepare();
        CheckLoss("反馈超时仍撤权", keepSpinning: true, age: 1000);
        Prepare(rage: true);
        CheckLoss("狂暴旋转");
        Prepare(spinOnly: false, desired: 1, motion: 5);
        CheckLoss("平移往返");
        Prepare(spinOnly: false, desired: 3, motion: 7);
        CheckLoss("边走边转");
        Prepare(spinOnly: false);
        CheckLoss("往返中暂停平移");
        Prepare(motion: 0, starting: true);
        CheckLoss("启动握手");
        Prepare(motion: 0);
        CheckLoss("尚未收到运行反馈");
        Prepare(desired: 0);
        CheckLoss("正在暂停");
        Prepare(desired: 0, motion: 4);
        CheckLoss("已暂停");
        Prepare(motion: 4);
        CheckLoss("恢复未确认");
        link.CloseAsync().GetAwaiter().GetResult();
    }

    private static async Task TestSessionAsync()
    {
        var device = new BleDevice("QYGNB", 0);
        var port = new MockPort();
        var frames = new List<Frame>();
        var errors = new List<string>();
        var link = new BleLink(device, frames.Add, errors.Add, port: port);
        await link.OpenAsync();
        await link.HandshakeAsync();
        Check(link.Nonce == 42 && frames.Single().Type == 4, "handshake + binary tail");
        port.Parts.Clear();
        link.Service(234, 0, [1, 0, 0, 0]);
        link.Service(234, 1, [1, 0, 0, 0]);
        link.Service(235, 80, [1, 0, 0, 0]);
        Check(port.Parts[0].SequenceEqual(Drive) && port.Parts[1][3] == 25 &&
              port.Parts.Count(p => p[3] == 24) == 1 && link.Stats.Stale == 1, "single fresh drive + ping");
        port.Parts.Clear();
        uint sequence = 0;
        port.Sent = data =>
        {
            if (data.Length == 20) sequence = BitConverter.ToUInt32(data, 6);
            if (port.Parts.Count != 4) return; // Drop first ACK.
            port.Notify(Wire.Encode(3, sequence - 1, 5, [42, 0, 0, 0], 30 | 0x100));
            port.Notify(Wire.Encode(3, sequence, 5, [41, 0, 0, 0], 30 | 0x100));
            port.Notify(Wire.Encode(3, sequence, 5, [42, 0, 0, 0], 31 | 0x100));
            port.Notify(Wire.Encode(3, sequence, 5, [42, 0, 0, 0], 30));
        };
        uint stamp = 240;
        await link.SpinCommandAsync(30, Prepare[18..^2], () => ++stamp);
        Check(link.Stats.Retries == 1 && link.Stats.Timeouts == 1 && port.Parts.Count == 4 &&
              port.Parts[0].Length == 20 && port.Parts[1].Length == 14 &&
              BitConverter.ToUInt32(port.Parts[0], 6) + 1 == sequence && stamp == 242, "retry and match ACK");
        try
        {
            await link.SpinCommandAsync(30, Prepare[18..^2], () => null);
            throw new Exception("cancelled prepare not rejected");
        }
        catch (InvalidOperationException) { Check(port.Parts.Count == 4, "no cancelled motion"); }

        // Parameter packets must stay intact over 15 ATT fragments. A submitted
        // write alone is not confirmation of the new revision.
        port.Parts.Clear();
        var board = new Wire();
        byte[] settings = Enumerable.Range(0, 272).Select(i => (byte)i).ToArray();
        bool matches = false;
        port.Sent = data => board.Feed(data, request =>
        {
            matches = request.Type == 20 && request.Body.AsSpan(4).SequenceEqual(settings);
            port.Notify(Wire.Encode(3, request.Sequence, 300, [42, 0, 0, 0, 20, 0, 6, 0, 0, 0]));
        });
        var result = await link.CommandAsync(20, 250, settings);
        Check(matches && result.Revision == 6 && port.Parts.Count == 15, "fragmented apply / revision");
        port.Sent = null;
        port.Notify(Wire.Encode(4, 41, 245, [1, 1, 1, 1], 1000));
        Check(!link.Closed, "late status");
        port.Notify(Wire.Encode(4, 43, 245, [1, 1, 1, 1], 1000));
        Check(link.Closed && link.Superseded && errors.Count == 1 && !port.Unsubscribed, "session replacement");

        port = new MockPort();
        link = new BleLink(device, frames.Add, errors.Add, port: port);
        await link.OpenAsync();
        await link.HandshakeAsync();
        port.StatusCode = GattCommunicationStatus.Unreachable;
        for (uint i = 0; i < 3; i++) link.Service(260 + i, 0, null);
        Check(link.Closed && errors.Count == 2 && link.Stats.Skipped == 2, "periodic write failure");

        port = new MockPort();
        link = new BleLink(device, frames.Add, errors.Add, port: port);
        await link.OpenAsync();
        await link.HandshakeAsync();
        await link.CloseAsync();
        Check(link.Closed && port.Parts[^1][3] == 26 && port.Unsubscribed && errors.Count == 2, "BYE");

        port = new MockPort();
        byte[]? received = null;
        link = new BleLink(device, frames.Add, errors.Add, data => received = data, port);
        await link.OpenAsync();
        port.Notify(Status);
        Check(await link.SendRawAsync(new byte[512]), "raw submit");
        await link.CloseAsync();
        Check(received == Status && port.Parts.Count == 26 && port.Parts[^1].Length == 12 &&
              port.Parts.All(p => p.Length <= 20) && port.Unsubscribed, "raw mode excludes protocol");
    }
}
