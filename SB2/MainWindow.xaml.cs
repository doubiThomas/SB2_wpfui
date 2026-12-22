using System.ComponentModel;
using System.Numerics;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SB2;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer timer = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(20) };
    private readonly ArmorLog armor = new(System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SB2", "armor-clear.json"));
    private DemoFeed? demo;
    private long demoTipUntil;
    private BleLink? link;
    private CancellationTokenSource? reconnect;
    private ControlState? control;
    private PathLimits? limits;
    private Overview? sample;
    private long lastControl, lastSample, nextRender, nextSubscription, nextScene;
    private double hz;
    private bool ready, opening, closing, exiting, allowClose, raw, pending;
    private readonly TextBlock[] metrics = new TextBlock[4], diagnostics = new TextBlock[14];
    private TextBlock powerLabel = null!;
    private static long Now => Environment.TickCount64;
    private bool Fresh => control != null && Now - lastControl < 160;
    private bool Ready => ready && Fresh && link is { Closed: false };
    private bool Live => sample != null && (demo != null || Now - lastSample <
        (link?.Stats.Tier switch { 1 => 220, 2 => 300, _ => 160 }));

    public MainWindow()
    {
        InitializeComponent();
        Width = Math.Max(MinWidth, Math.Min(Width, SystemParameters.WorkArea.Width - 36));
        Height = Math.Max(MinHeight, Math.Min(Height, SystemParameters.WorkArea.Height - 38));
        BuildIndicators();
        armor.Hit += Chassis.Hit;
        Armor.HistoryCleared += Chassis.ClearHits;
        Terminal.ConnectRequested += () => ConnectClick(Terminal, new());
        Tune.Requested += HandleParameter;
        Plots.SubscriptionChanged += () => nextSubscription = 0;
        Take.LostKeyboardFocus += (_, _) => confirmed = false;
        Axis.SelectionChanged += (_, _) => confirmed = false;
        foreach (var field in new[] { Linear, Distance, Angular, RageRate })
            field.TextChanged += (_, _) => confirmed = false;
        VersionLabel.Text = $"应用更新   ·   SB2 v{UpdateService.CurrentVersion.ToString(3)}";
        timer.Tick += Tick;
        ContentRendered += FirstRender;
        ClearStream();
        Render();
    }

    private void FirstRender(object? sender, EventArgs e)
    {
        ContentRendered -= FirstRender;
        if (Environment.GetCommandLineArgs() is [_, UpdateService.CleanupSwitch, var token])
            _ = UpdateService.CleanupAsync(token);
        timer.Start();
        _ = CheckUpdatesAsync();
    }

    private void BuildIndicators()
    {
        string[] labels = ["控制权", "在线电机", "预测行走功率", "蓝牙遥测"];
        string[] glyphs = ["\uE7FC", "\uE950", "\uE945", "\uE9D9"];
        for (int i = 0; i < labels.Length; i++)
        {
            var stack = new StackPanel();
            var label = new TextBlock { Text = labels[i], Style = (Style)FindResource("Sub") };
            if (i == 2) powerLabel = label;
            stack.Children.Add(label);
            stack.Children.Add(metrics[i] = new TextBlock { FontSize = 21, FontWeight = FontWeights.Bold, Margin = new Thickness(0,3,0,0) });
            var box = new DockPanel();
            var icon = new Border { Background = new SolidColorBrush(Color.FromRgb(230,241,255)), Width = 40, Height = 40,
                CornerRadius = new CornerRadius(10), VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { FontFamily = new FontFamily("Segoe MDL2 Assets"), Text = glyphs[i], FontSize = 20,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    Foreground = (Brush)FindResource("Accent") } };
            DockPanel.SetDock(icon, Dock.Right);
            box.Children.Add(icon);
            box.Children.Add(stack);
            Metrics.Children.Add(new Border { Style = (Style)FindResource("Card"), Child = box,
                Margin = new Thickness(6,0,6,14), Padding = new Thickness(16,12,16,12) });
        }

        string[] names = ["总览缺帧率 · 10 s", "单轮缺帧率 · 10 s", "遥测档位", "UART 发送忙 / 错误", "接收 CRC 错误",
            "RTT 最新 / 平均", "启动与切换 / 停止重传", "回执超时", "运动续行帧", "最大间隔",
            "心跳间隔", "总览年龄", "写忙 / 过期 / 失败跳过", "板端撤权 · 最近原因"];
        for (int i = 0; i < names.Length; i++)
        {
            var group = new StackPanel { Margin = new Thickness(0,14,7,0) };
            group.Children.Add(new TextBlock { Text = names[i], Style = (Style)FindResource("Sub") });
            group.Children.Add(diagnostics[i] = new TextBlock { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0,4,0,0) });
            Diagnostics.Children.Add(group);
        }
    }

    private void ResetCamera(object sender, RoutedEventArgs e) => Chassis.ResetCamera();
    private void ToggleDemo(object sender, RoutedEventArgs e)
    {
        if (link != null || opening || closing || reconnect != null) return;
        ClearStream();
        demo = demo == null ? new DemoFeed(Now) : null;
        if (demo != null)
        {
            demo.Armor.Hit += Chassis.Hit;
            demoTipUntil = Now + 3500;
        }
        Notice.Text = demo == null ? "连接蓝牙或播放模拟数据" : "模拟遥测与电机状态 · 不会向车辆发送指令";
        Tick(this, EventArgs.Empty);
    }

    private void ClearStream()
    {
        control = null;
        sample = null;
        limits = null;
        lastControl = lastSample = nextSubscription = nextScene = nextRender = 0;
        hz = 0;
        Chassis.ClearTelemetry();
        Plots.Reset();
        Tune.Reset();
        Angular.Text = "0.5";
        Linear.Clear();
        Distance.Clear();
        RageRate.Clear();
        PathMode.Text = "等待读取模式";
        PathRange.Text = "等待固件上报速度和距离范围";
        SpeedRange.Text = "等待固件上报旋转范围";
        RageRange.Text = "仅限原地旋转 · 等待固件上报范围";
        ResetMotion();
    }

    private async void ConnectClick(object sender, RoutedEventArgs e)
    {
        if (opening || closing || exiting || releasing) return;
        if (reconnect != null || link != null)
        {
            if (Occupied)
            {
                var current = link;
                await ReleaseAsync("断开前请求总暂停");
                if (current != link || exiting) return;
            }
            await DisconnectAsync(reconnect != null ? "已取消自动重连" : "蓝牙已断开");
            return;
        }
        var picker = new DevicePicker { Owner = this };
        if (picker.ShowDialog() != true || picker.SelectedDevice is not { } device) return;
        demo = null;
        await OpenAsync(device, sender == Terminal, 0);
    }

    private async Task OpenAsync(BleDevice device, bool transparent, int attempt)
    {
        opening = true;
        ClearStream();
        raw = transparent;
        armor.Connect((uint)RandomNumberGenerator.GetInt32(1, int.MaxValue));
        string? failure = null;
        BleLink? current = null;
        current = new BleLink(device, f => { if (current == link) Receive(f); }, message =>
        {
            failure = message;
            if (current == link && !opening) _ = RecoverAsync(current!, message, 0);
        }, raw ? Terminal.Receive : null);
        link = current;
        Notice.Text = $"正在连接 {device.Name}，订阅 FFE1 通知";
        Render();
        try
        {
            await current.OpenAsync();
            if (link != current) return;
            if (transparent)
            {
                Notice.Text = $"{device.Name} 透传已连接，驾驶会话未启动";
                return;
            }
            Notice.Text = "正在请求 WebUI 会话";
            await current.HandshakeAsync();
            if (link != current) return;
            Notice.Text = "握手成功，等待独立控制状态";
            long deadline = Now + 2200;
            while (link == current && !current.Closed && !Fresh && Now < deadline) await Task.Delay(25);
            if (link != current) return;
            if (current.Closed || !Fresh)
                throw new InvalidOperationException(failure ?? $"收到 {current.ReceivedBytes} 字节，未取得控制状态，请核对固件与双向链路");
            ready = true;
            Notice.Text = $"蓝牙已连接 · {device.Name}" + (attempt > 0 ? "，监看已恢复，运动需重新启动" : "");
        }
        catch (Exception ex)
        {
            if (link != current) return;
            opening = false;
            await RecoverAsync(current, failure ?? ex.Message, attempt);
        }
        finally
        {
            if (link == current || link == null) opening = false;
            Render();
        }
    }

    private async Task RecoverAsync(BleLink current, string reason, int attempt)
    {
        if (current != link || closing || exiting) return;
        bool retry = !raw && !current.Superseded && (current.Opened || attempt > 0);
        await DisconnectAsync(reason);
        if (exiting || !retry) return;
        int[] delays = [300, 3000, 5000, 8000];
        if (attempt >= delays.Length)
        {
            Notice.Text = reason + "，自动重连未成功，请手动连接";
            return;
        }
        using var cancel = reconnect = new CancellationTokenSource();
        Notice.Text = $"{reason}，已取消运动，准备重连 {attempt + 1} / 4";
        Render();
        try { await Task.Delay(delays[attempt], cancel.Token); }
        catch (OperationCanceledException) { return; }
        if (exiting || reconnect != cancel) return;
        reconnect = null;
        await OpenAsync(current.Device, false, attempt + 1);
    }

    private async Task DisconnectAsync(string message)
    {
        reconnect?.Cancel();
        reconnect = null;
        var old = link;
        closing = true;
        link = null;
        pending = raw = ready = false;
        Terminal.SetConnection(false, null);
        ClearStream();
        Notice.Text = message;
        Render();
        try { if (old != null) await old.CloseAsync(); }
        catch (Exception ex) { Notice.Text = message + " · " + ex.Message; }
        finally { closing = false; Render(); }
    }

    private void Receive(Frame frame)
    {
        if (link == null || link.Closed) return;
        long now = Now;
        switch (frame.Type)
        {
            case 1 when Overview.Parse(frame) is { } overview:
                AcceptSample(overview, now);
                break;
            case 2 when Detail.Parse(frame) is { } detail:
                Plots.Append(detail);
                break;
            case 4 when ControlState.Parse(frame, link.Nonce, control) is { } next:
                if (control == null)
                {
                    Angular.Text = Math.Min(.5f, next.MaxRate).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    SpeedRange.Text = $"范围 ±{next.MaxRate:G} rad/s · 正值逆时针，负值顺时针";
                }
                control = next;
                lastControl = now;
                ObserveMotion(next);
                break;
            case 6 or 7:
                armor.Accept(frame, link.Nonce, now, control == null ? frame.Stamp : unchecked(control.Stamp + (uint)(now - lastControl)));
                break;
            case 8 when limits == null && PathLimits.Parse(frame.Body, link.Nonce) is { } range:
                limits = range;
                Linear.Text = range.Speed.ToString(System.Globalization.CultureInfo.InvariantCulture);
                Distance.Text = range.Distance.ToString(System.Globalization.CultureInfo.InvariantCulture);
                PathMode.Text = range.Timed ? "定时换向" : "轮速里程计 + IMU";
                PathRange.Text = $"速度 0.1–{range.MaxSpeed} m/s · 单程 0.1–{range.MaxDistance} m · 速度 ≥ {range.Threshold} m/s 时，旋转限 ±{range.FastYaw} rad/s";
                RageRange.Text = range.RageMax > 0 ? $"原地 ±{range.RageMax} rad/s · 暂停和接管时减速至停稳" : "当前固件不支持狂暴旋转";
                break;
        }
    }

    private void AcceptSample(Overview next, long now)
    {
        uint delta = sample == null ? 0 : unchecked(next.Stamp - sample.Stamp);
        if (delta > int.MaxValue)
        {
            if (link != null && ready) _ = RecoverAsync(link, "板端时间重新起算", 0);
            return;
        }
        if (delta != 0) hz = hz == 0 ? 1000d / delta : hz * .82 + .18 * 1000 / delta;
        if (sample?.LossCount != null && next.LossCount != null && sample.LossCount != next.LossCount)
            Notice.Text = $"控制权已撤销 · {next.LossReason}，请排查后重新启动";
        sample = next;
        lastSample = now;
        Plots.Append(next, delta);
    }

    private void Tick(object? sender, EventArgs e)
    {
        long now = Now;
        if (demo != null)
        {
            if (demo.Sample(now) is { } value) AcceptSample(value, now);
            if (Plots.Subscription < 4 && sample != null) Plots.Append(demo.Loop(now, sample, Plots.Subscription));
        }
        else Service(now);
        if (now >= nextScene && (demo != null || ready))
        {
            nextScene = now + 45;
            var live = Live ? sample : null;
            Chassis.Update(live?.Mask, live?.Wheels);
        }
        if (now < nextRender) return;
        nextRender = now + (demo == null && link == null ? 250 : 100);
        Render();
    }

    private void Service(long now)
    {
        if (!ready || link == null || control == null) return;
        var current = link;
        long age = now - lastControl;
        if (age >= 3100) { _ = RecoverAsync(current, "控制状态超时", 0); return; }
        if (claimed && (!CanContinueDrive || age >= 1000 ||
            ((!sawActive || control.Motion != (4 | desired)) && now - changeAt >= 1000)))
            _ = ReleaseAsync("运动反馈超时或窗口失焦");
        if (!Ready || releasing || current != link) return;
        current.Service(control.Stamp, age, claimed ? runPayload : null);
        if (current != link || current.Writing || pending || starting) return;
        if (sample != null && sample.Subscription != Plots.Subscription && now >= nextSubscription &&
            current.TrySend(17, control.Stamp, [Plots.Subscription]))
        {
            nextSubscription = now + 800;
            return;
        }
        if (!claimed && armor.Query(now) is { } request) current.TrySend(29, control.Stamp, request);
    }

    private void Render()
    {
        long now = Now;
        var live = Live ? sample : null;
        var state = Ready ? control : null;
        bool terminal = raw && !opening && link != null;
        Status.Text = demo != null ? "模拟遥测" : opening ? "连接中" : terminal ? "BLE 透传" : Ready ? "蓝牙已连接" :
            reconnect != null ? "等待重连" : link != null ? "等待遥测" : "未连接";
        Light.Fill = demo != null || Ready || terminal ? (Brush)FindResource("Teal") : Brushes.SlateGray;
        Connect.Content = reconnect != null ? "取消重连" : link != null ? "断开蓝牙" : "连接蓝牙";
        Connect.IsEnabled = !opening && !closing && !releasing;
        Demo.Content = demo == null ? "模拟数据" : "结束模拟";
        DemoTip.Visibility = demo != null && now < demoTipUntil ? Visibility.Visible : Visibility.Collapsed;
        Demo.IsEnabled = Connect.IsEnabled && link == null && reconnect == null;
        Terminal.SetConnection(Connect.IsEnabled && reconnect == null && (link == null || raw), terminal ? link : null);
        metrics[0].Text = demo != null ? "模拟遥控" : state == null ? "—" : state.Braking ? "减速停车中" :
            state.Tuning ? "调参锁定" : state.Active ? "工作台接管" : state.Standalone ? "无遥控 · 待机" :
            state.Remote ? "遥控档" : state.Web ? "等待启动" : "CH7 档位不明确";
        byte? mask = demo != null ? live?.Mask : state?.Mask;
        metrics[1].Text = mask.HasValue ? $"{BitOperations.PopCount(mask.Value)} / 8" : "—";
        metrics[2].Text = live == null ? "—" : $"{live.Power:F1} W";
        powerLabel.Text = ((live?.Imu ?? 0) & 224) switch
        {
            >= 128 => "预测功率 · 未限流", >= 64 => "功率达预算 · 电流归零", >= 32 => "预测功率 · 限流中", _ => "预测行走功率"
        };
        powerLabel.Foreground = live?.Imu >= 32 ? Brushes.DarkOrange : (Brush)FindResource("Subtle");
        metrics[3].Text = live == null ? "—" : $"{hz:F0} Hz";
        MotorSummary.Text = live == null ? "等待遥测" : live.Mask == 255 ? "八电机在线" : $"离线 {8 - BitOperations.PopCount(live.Mask)} 台";
        var s = ready ? link?.Stats : null;
        string?[] values = [s?.OverviewLoss, Plots.Subscription == 255 ? (sample?.Subscription < 4 ? "取消订阅中" : "未订阅") : s?.DetailLoss,
            s?.TelemetryTier, s?.UartTx, s?.RxCrc, s?.Rtt, s?.RetryCount, s?.AckTimeouts, s?.DriveHz, s?.DriveGap,
            s?.PingGap, s != null && sample != null ? $"{now-lastSample} ms" : null, s?.BusyCount,
            s != null && sample != null ? sample.LossCount == null ? "旧固件无记录" : $"{sample.LossCount} 次 · {sample.LossReason}" : null];
        for (int i = 0; i < values.Length; ++i) diagnostics[i].Text = values[i] ?? "—";
        string hint = demo != null ? "模拟数据模式" : link == null ? "请连接蓝牙" : raw ? "蓝牙透传模式 · 驾驶与调参不可用" :
            !Ready ? "等待控制状态" : "";
        RenderMotion(state, live, hint);
        Tune.Render(state, sample, pending || releasing, Occupied, hint);
        Plots.Render(live, s?.Tier ?? 0, demo != null);
        Armor.Render(demo?.Armor ?? armor, ready || demo != null, demo != null, now);
    }

    private async void HandleParameter(byte type)
    {
        if (pending || !Ready || link == null || releasing) return;
        var current = link;
        pending = true;
        Render();
        try
        {
            Notice.Text = await Tune.ExecuteAsync(type, async (command, extra) =>
            {
                await current.WaitForWriteAsync();
                if (link != current || !Ready || control == null || releasing)
                    throw new InvalidOperationException("控制状态已过期，请检查蓝牙");
                if (command != 18 && (Occupied || !control.Web || !control.Radio || !control.Centered ||
                    (command != 21 && !control.Stopped) || control.Tuning != (command != 19)))
                    throw new InvalidOperationException("调参条件已变化，请重新核对板端状态");
                var reply = await current.CommandAsync(command, control.Stamp, extra);
                if (current != link) throw new OperationCanceledException();
                return reply;
            });
        }
        catch (Exception ex) { if (link == current) Notice.Text = ex.Message; }
        finally { if (link == current) { pending = false; Render(); } }
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        if (UpdateOverlay.IsVisible) SkipClick(this, new());
        Armor.CancelClear();
        _ = ReleaseAsync("总暂停");
    }

    private void OnDeactivate(object? sender, EventArgs e)
    {
        Terminal.StopAuto();
        if (!CanSpinUnfocused) _ = ReleaseAsync("窗口失焦");
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (allowClose) return;
        e.Cancel = true;
        if (exiting) return;
        if (installing) { SkipClick(this, new()); return; }
        exiting = true;
        updateCheck?.Cancel();
        timer.Stop();
        Workspace.IsEnabled = false;
        await ReleaseAsync("正在退出");
        await DisconnectAsync("正在退出");
        allowClose = true;
        _ = Dispatcher.BeginInvoke(Close);
    }
}
