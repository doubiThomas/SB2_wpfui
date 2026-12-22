using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SB2;

internal static class Program
{
    private static void Check(bool valid, string what)
    {
        if (!valid) throw new InvalidOperationException("失败 · " + what);
    }

    [STAThread]
    public static void Main(string[] args)
    {
        BleTests.Run();
        Console.WriteLine("PASS BLE + terminal");
        UpdateTests.RunAsync().GetAwaiter().GetResult();
        if (args.Contains("--online"))
            Console.WriteLine("GitCode " + (UpdateService.CheckAsync().GetAwaiter().GetResult()?.Tag ?? "(empty)"));
        if (args.Contains("--bundle"))
        {
            string folder = UpdateService.CurrentVersion.ToString(3);
            string bundle = Path.GetFullPath(Path.Combine("bin", "releases", folder, "SB2.exe"));
            UpdateService.ValidateBundle(bundle, UpdateService.CurrentVersion);
            Console.WriteLine($"PASS single-file bundle {bundle}");
        }
        Console.WriteLine("PASS updates");
        TestControl();
        TestArmor();
        ArmorHistoryTests.Run();
        Console.WriteLine("PASS armor clear, replay, restart, notes and CSV");
        Console.WriteLine("PASS motion, telemetry, armor, parameter encoding");


        var app = new App();
        app.InitializeComponent();
        BleTests.TestDriveFocus();
        Console.WriteLine("PASS focus loss, minimized spin, release and stale feedback");
        var window = new MainWindow();
        TestDashboard(window, args.Contains("--render"));
        Console.WriteLine("PASS WPF initialization, demo, plots, export and tuning");
    }

    private static void TestControl()
    {
        var f = new Frame(4, 42, uint.MaxValue, [39, 3, 255, 0], 3500);
        var s = ControlState.Parse(f, 42, null)!;
        Check(s.CanStart && s.Eligible && s.MaxRate == 3.5f, "准备条件");
        Check(ControlState.Parse(f, 43, null) == null, "会话不匹配");
        var prepared = s with { Flags = 103 };
        Check(!prepared.CanStart && prepared.CanPrepare && !(prepared with { Motion = 5 }).CanPrepare,
            "已准备等待续行时允许同一运行号重试，运行中不允许");
        Check(ControlState.Parse(f with { Stamp = 4 }, 42, s) != null, "板端时钟回绕");
        Check(ControlState.Parse(f with { Stamp = uint.MaxValue - 1 }, 42, s) == null, "拒绝过期帧");
        Check(!(s with { Mask = 254 }).CanStart && !(s with { Imu = 1 }).CanStart &&
              !(s with { Flags = 55 }).CanStart && !(s with { Motion = 1 }).CanStart, "运动联锁");
        byte[] b = new byte[25];
        b[0] = 42;
        int[] values = [1000, 2500, 1500, 6000];
        for (int i = 0; i < 4; ++i) BitConverter.TryWriteBytes(b.AsSpan(4 + 2*i), (ushort)values[i]);
        BitConverter.TryWriteBytes(b.AsSpan(13), 1.5f);
        BitConverter.TryWriteBytes(b.AsSpan(17), 2f);
        BitConverter.TryWriteBytes(b.AsSpan(21), 7f);
        var range = PathLimits.Parse(b, 42)!;
        Check(PathLimits.Parse(b, 41) == null && PathLimits.Parse(b[..13], 42) == null &&
            PathLimits.Parse(b[..21], 42)?.RageMax == 0, "会话与旧版限速");
        Check(range.Conflict(1.5f, -2.1f) && !range.Conflict(1.5f, 2), "组合限速");
        byte[] prep = range.Prepare(1, s, 3, .5f, 1.5f, 3);
        Check(Convert.ToHexString(prep) == "010000000000003FDC05B80B0300", "往返载荷");
        var spin = range.Prepare(2, s with { Flags = 36, Imu = 19 }, 5, -7, 1, 1);
        Check(spin[13] == 1 && BitConverter.ToUInt32(spin, 8) == 0 && spin[12] == 5, "无遥控原地旋转");
        foreach (float rate in new[] { float.NaN, float.PositiveInfinity, 0, 3.501f, -3.501f })
        {
            try { range.Prepare(1, s, 4, rate, 0, 0); throw new Exception("越界角速度"); }
            catch (ArgumentException) { }
        }
        byte[] legacy = new byte[97];
        Check(Overview.Parse(new(1, 0, 0, legacy))?.Legacy == true, "旧总览");
        BitConverter.TryWriteBytes(legacy, float.NaN);
        Check(Overview.Parse(new(1, 0, 0, legacy)) == null, "NaN");
        var p = new Parameters(DefaultParams(2));
        Check(p.Error(false) == null && !p.Changed, "默认参数");
        p.Draft[0] = 125;
        p.CopyWheel(0);
        var payload = p.Serialize(false);
        Check(payload.Length == 272 && BitConverter.ToUInt32(payload) == 2 &&
            BitConverter.ToSingle(payload, 184) == 125, "PID 复制与参数布局");
        p.Draft[3] = 0;
        Check(p.Error(false) != null, "积分限幅");
    }

    private static Reply DefaultParams(uint rev)
    {
        float[] fields = Enumerable.Repeat(1f, 67).ToArray();
        fields[64] = .05f;
        byte[] body = new byte[268];
        Buffer.BlockCopy(fields, 0, body, 0, body.Length);
        return new(rev, body);
    }

    private static void TestArmor()
    {
        var log = new ArmorLog();
        int hits = 0;
        log.Hit += (_, _, _) => hits++;
        log.Connect(3);
        Check(log.Query(0)![0] == 3 && log.Query(1) == null, "首次订阅");
        byte[] status = new byte[45];
        status[0] = 42;
        status[4] = 3;
        status[8] = 5;
        BitConverter.TryWriteBytes(status.AsSpan(13), 514);
        log.Accept(new(6,514,2000,status), 42, 800, 2000);
        Check(log.Pending == 512 && log.Lost == 2 && log.DefaultHp && log.Query(921)![4] == 3, "补传范围");
        byte[] batch = [42,0,0,0,3,0,0,0, 1,0,0,0,2, 200,7,0,0,81];
        var frame = new Frame(7,3,2000,batch);
        log.Accept(frame, 42, 930, 2010);
        log.Accept(frame, 42, 940, 2010);
        Check(hits == 1 && log.Pending == 510 && log.Records[4].Impact && log.Csv().Count() == 3, "去重与过期特效");
        log.Connect(7);
        status[4] = 7;
        log.Accept(new(6,514,100,status), 42, 1000, 100);
        Check(log.Records.Count == 0, "重启隔离");
    }

    private static void TestDashboard(MainWindow w, bool render)
    {
        static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(!w.Take.IsEnabled && !w.Tune.Apply.IsEnabled && !w.Rage.IsEnabled, "默认禁止操作");
        Check(w.Rage.Opacity == .48, "狂暴旋转禁用透明度与网页一致");
        w.CheckUpdatesAsync(_ => Task.FromResult<AppRelease?>(new("v99.1.0", new Version(99, 1, 0, 0), "测试新版", "SB2.exe", null))).GetAwaiter().GetResult();
        Check(w.Install.IsEnabled && w.UpdateOverlay.Visibility == Visibility.Visible && !w.Workspace.IsEnabled, "新版确认");
        Click(w.Skip);
        Check(w.Workspace.IsEnabled && w.UpdateOverlay.Visibility == Visibility.Collapsed, "跳过更新");
        w.CheckUpdatesAsync(_ => Task.FromResult<AppRelease?>(null)).GetAwaiter().GetResult();
        Check(!w.Install.IsEnabled && w.Skip.IsEnabled, "空发布列表");
        Click(w.Skip);
        w.CheckUpdatesAsync(_ => Task.FromException<AppRelease?>(new IOException("offline"))).GetAwaiter().GetResult();
        Check(w.Skip.IsEnabled && w.Install.IsEnabled && w.Install.Content.Equals("重试"), "断网可重试");
        Click(w.Skip);
        var buttons = ((StackPanel)w.Connect.Parent).Children;
        Check(buttons.IndexOf(w.Connect) + 1 == buttons.IndexOf(w.Demo), "连接蓝牙位于模拟数据左侧");
        Click(w.Demo);
        Check(w.DemoTip.Visibility == Visibility.Visible, "进入模拟显示 UI 测试提示");
        Check(w.Status.Text == "模拟遥测" && !w.Spin.IsEnabled && !w.Take.IsEnabled, "模拟模式");
        var sim = new DemoFeed(0);
        w.Plots.Pid.IsExpanded = true;
        w.Plots.Reset();
        for (int ms = 0; ms < 12000; ms += 40)
        {
            var sample = sim.Sample(ms)!;
            w.Plots.Append(sample, ms == 0 ? 0u : 40u);
            w.Plots.Append(sim.Loop(ms, sample, 0));
            if (ms == 11960) w.Plots.Render(sample, 0, true);
        }
        Check(w.Plots.Csv().Count() == 3601, "总览和单轮 CSV");
        Click(w.Plots.Pause);
        w.Plots.Append(sim.Sample(12000)!, 40);
        Check(w.Plots.Csv().Count() == 3601, "暂停快照");
        Click(w.Plots.Pause);
        Check(w.Plots.Csv().Count() == 3609, "继续波形");
        w.Armor.Render(sim.Armor, true, true, 12000);
        w.Armor.Records.IsExpanded = true;
        Check(w.Armor.Rows.Children.Count == 8, "受击分页");
        var panel = w.Armor;
        TextBox FirstNote() => (TextBox)((Grid)panel.Rows.Children[1]).Children[4];
        panel.NewNote.Text = "第二轮 · 靶位 A";
        sim.Sample(14000);
        panel.Render(sim.Armor, true, true, 14000);
        Check(FirstNote().Text == "第二轮 · 靶位 A" && FirstNote().MaxLength == 500, "新记录备注预填");
        FirstNote().Text = "复核左侧";
        Check(sim.Armor.Records[8].Note == "复核左侧", "逐条修改");
        Click(panel.Clear);
        Check(panel.ClearPrompt.Visibility == Visibility.Visible && sim.Armor.Records.Count == 8, "等待清空确认");
        Click(panel.Cancel);
        Check(panel.ClearPrompt.Visibility == Visibility.Collapsed && panel.Clear.IsEnabled &&
            sim.Armor.Records.Count == 8, "取消清空保留明细");
        Click(panel.Clear);
        var separate = new DemoFeed(0);
        separate.Sample(0);
        panel.Render(separate.Armor, true, true, 0);
        Click(panel.Confirm);
        Check(separate.Armor.Records.Count == 1 && sim.Armor.Records.Count == 8 &&
            panel.NewNote.Text == "", "切换模式丢弃旧确认");
        panel.Render(sim.Armor, true, true, 14000);
        Check(FirstNote().Text == "复核左侧" && panel.NewNote.Text == "第二轮 · 靶位 A", "恢复原模式备注");
        w.Tune.ExecuteAsync(18, (_, _) => Task.FromResult(DefaultParams(1))).GetAwaiter().GetResult();
        Check(w.Tune.Fields.Children.Count == 8, "调参表单");
        byte[]? written = null;
        var editor = (TextBox)((StackPanel)((Panel)w.Tune.Fields.Children[1]).Children[0]).Children[1];
        editor.Text = "22.5";
        var confirmation = w.Tune.ExecuteAsync(20, (type, extra) =>
        {
            if (type == 20) written = extra;
            return Task.FromResult(new Reply(2, type == 20 ? [] : written![4..]));
        }).GetAwaiter().GetResult();
        Check(confirmation.Contains("核对 67") && BitConverter.ToSingle(written!, 64) == 22.5f, "四轮联调回读");
        try
        {
            w.Tune.ExecuteAsync(20, (type, _) => Task.FromResult(DefaultParams(type == 20 ? 3u : 4u))).GetAwaiter().GetResult();
            throw new Exception("版本不匹配时错误地接受了回读");
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("不一致")) { }
        if (render)
        {
            var body = (FrameworkElement)w.Content;
            void Draw(string name, int width, int height, double offset)
            {
                body.Measure(new Size(width, height));
                body.Arrange(new Rect(0,0,width,height));
                w.Scroll.ScrollToVerticalOffset(offset);
                body.UpdateLayout();
                var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(body);
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(bitmap));
                using var stream = File.Create(Path.Combine("bin", name + ".png"));
                png.Save(stream);
            }
            Draw("preview", 1260, 880, 0);
            Draw("narrow", 965, 800, 0);
            Draw("armor", 990, 900, 785);
            Click(panel.Clear);
            Draw("armor-confirm", 990, 900, 815);
            Click(panel.Cancel);
            Draw("plots", 1150, 910, 1680);
            Draw("settings", 1100, 900, 3000);
            w.CheckUpdatesAsync(_ => Task.FromResult<AppRelease?>(null)).GetAwaiter().GetResult();
            Draw("update", 1000, 660, 0);
            Click(w.Skip);
        }
        for (int ms = 16000; ms <= 22000; ms += 2000) sim.Sample(ms);
        panel.Render(sim.Armor, true, true, 22000);
        Click(panel.Older);
        Check(panel.Rows.Children.Count == 3 && panel.Newer.IsEnabled, "受击记录第二页");
        string health = panel.Health.Text;
        Check(panel.Totals.Text == "总击中  6     总撞击  6", "清空前两种受击计数");
        Click(panel.Clear);
        Click(panel.Confirm);
        Check(panel.Totals.Text == "总击中  0     总撞击  0" && panel.Health.Text == health,
            "确认后立即重置两类计数并保留血量");
        foreach (Border face in panel.Faces.Children)
            Check(((TextBlock)((StackPanel)face.Child).Children[1]).Text == "弹丸 0    撞击 0", "四面计数归零");
        Check(sim.Armor.Cleared == 12 && panel.Rows.Children.Count == 1 &&
            !panel.Export.IsEnabled && !panel.Newer.IsEnabled && !panel.Clear.IsEnabled, "确认清空后页码和按钮复位");
        sim.Sample(24000);
        panel.Render(sim.Armor, true, true, 24000);
        Check(sim.Armor.Records.Keys.SequenceEqual([13u]) && FirstNote().Text == "第二轮 · 靶位 A" &&
            panel.Clear.IsEnabled && panel.Export.IsEnabled, "继续记录新事件");
        Check(((TextBlock)((Grid)panel.Rows.Children[1]).Children[0]).Text == "1" &&
            System.Windows.Automation.AutomationProperties.GetName(FirstNote()) == "第 1 条备注" &&
            sim.Armor.Csv().Last().StartsWith("1,") && panel.Totals.Text == "总击中  0     总撞击  1",
            "表格、辅助功能和 CSV 从 1 开始，仅显示本轮新撞击");
        Click(w.Demo);
        Check(w.Status.Text == "未连接" && !w.Stop.IsEnabled, "停止模拟");
        Check(w.DemoTip.Visibility == Visibility.Collapsed, "退出模拟隐藏提示");
    }
}
