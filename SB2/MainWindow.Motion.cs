using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SB2;

public partial class MainWindow
{
    private bool confirmed, claimed, starting, releasing, sawActive, spinOnly, rage, hasSpun;
    private int epoch, runId, desired;
    private long changeAt;
    private byte[]? runPayload;
    private bool Occupied => starting || claimed || control is { Active: true } or { Braking: true };
    private bool DriveEnabled => !exiting && Workspace.IsEnabled;
    private bool FocusedForDrive => DriveEnabled && IsActive && WindowState != WindowState.Minimized;
    // 只有直接启动的普通原地旋转可以失焦续行。往返中暂停平移也会得到相同的运动反馈。
    private bool CanSpinUnfocused => DriveEnabled && claimed && sawActive && spinOnly && !rage &&
        desired == 2 && control is { Active: true } && control.Motion == (4 | desired);
    private bool CanContinueDrive => FocusedForDrive || CanSpinUnfocused;
    private static float Value(TextBox field) =>
        float.TryParse(field.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : float.NaN;

    private void ResetMotion()
    {
        epoch++;
        confirmed = claimed = starting = releasing = sawActive = spinOnly = rage = hasSpun = false;
        runPayload = null;
        desired = runId = 0;
    }

    private void ObserveMotion(ControlState state)
    {
        if (!claimed) return;
        if (!sawActive && state.Active && (state.Motion & 4) != 0)
        {
            sawActive = true;
            Notice.Text = spinOnly ? "原地旋转已启动 · 需总暂停并停稳后才能平移" : "板端已开始平移，可叠加旋转 · Esc 总暂停";
        }
        if (!state.Web || state.Tuning || (sawActive && (state.Fault != 0 || !state.Active)))
        {
            claimed = false;
            epoch++;
            Notice.Text = state.Braking ? "控制已撤销，正在减速 · 遥控请回中等待停稳" : "运动许可已撤销，请检查板端状态";
        }
    }

    private async void MotionClick(object sender, RoutedEventArgs e)
    {
        Render();
        if (sender is not Button { IsEnabled: true } || !Ready || pending || !FocusedForDrive ||
            control == null || limits == null || link == null || releasing) return;
        var current = link;
        bool translation = sender == Take;
        if (claimed)
        {
            if (!sawActive || control.Motion != (4 | desired) || runPayload == null || (translation && spinOnly)) return;
            int token = epoch;
            pending = true;
            desired ^= translation ? 1 : 2;
            changeAt = Now;
            try
            {
                await current.SpinCommandAsync(31, [.. runPayload, (byte)desired], () =>
                    token == epoch && claimed && Ready && CanContinueDrive ? control?.Stamp : null);
                if (token == epoch && (desired & 2) != 0) hasSpun = true;
            }
            catch (Exception ex)
            {
                if (token == epoch) await ReleaseAsync("切换失败，取消全部动作 · " + ex.Message);
            }
            finally { if (current == link) { pending = false; Render(); } }
            return;
        }

        int[] axes = [1, 3, 0, 2];
        int axis = translation ? axes[Axis.SelectedIndex] : sender == Rage ? 5 : 4;
        byte[] request;
        try
        {
            request = limits.Prepare(runId + 1, control, axis, Value(axis == 5 ? RageRate : Angular), Value(Linear), Value(Distance));
        }
        catch (ArgumentException ex) { Notice.Text = ex.Message; return; }
        catch (InvalidOperationException ex) { Notice.Text = ex.Message; return; }
        if (translation && !confirmed)
        {
            confirmed = true;
            Notice.Text = "请确认往返路径及周围没有人员或障碍物，再次点击确认平移";
            Render();
            return;
        }
        confirmed = false;
        runId++;
        int generation = ++epoch;
        bool standalone = control.Standalone;
        spinOnly = hasSpun = !translation;
        rage = axis == 5;
        desired = spinOnly ? 2 : 1;
        starting = pending = true;
        Notice.Text = "正在确认行程，随时可停止";
        Render();
        bool CanContinue() => generation == epoch && Ready && FocusedForDrive &&
            control is { CanPrepare: true } && control.Standalone == standalone;
        try
        {
            await current.SpinCommandAsync(30, request, () => CanContinue() ? control!.Stamp : null);
            if (generation != epoch) return;
            if (!CanContinue()) { await ReleaseAsync("启动条件已变化"); return; }
            runPayload = request[..4];
            current.Stats.ResetDrive();
            starting = sawActive = false;
            claimed = true;
            changeAt = Now;
            Notice.Text = spinOnly ? "参数已确认，正在请求原地旋转" : "参数已确认，正在请求平移";
            Service(changeAt);
        }
        catch (Exception ex)
        {
            if (generation == epoch) await ReleaseAsync("启动失败 · " + ex.Message);
        }
        finally { if (current == link) { pending = false; Render(); } }
    }

    private void StopClick(object sender, RoutedEventArgs e) => _ = ReleaseAsync("总暂停");

    private async Task ReleaseAsync(string reason)
    {
        confirmed = false;
        if (releasing || link == null || !(starting || claimed || control?.Active == true)) return;
        // 先使所有在途启动/切换失效，再等待写入和停止回执。
        var current = link;
        int token = ++epoch;
        starting = claimed = sawActive = false;
        runPayload = null;
        releasing = true;
        Notice.Text = reason;
        try
        {
            await current.SpinCommandAsync(23, null, () => current == link && token == epoch ? control?.Stamp ?? 0 : null);
            if (current == link) Notice.Text = reason + " · 板端已撤销运动许可，请确认停稳";
        }
        catch (Exception)
        {
            if (current == link) Notice.Text = reason + " · 停止未确认，请检查车辆并准备断电";
        }
        finally { if (link == current) releasing = false; }
    }

    private void RenderMotion(ControlState? state, Overview? live, string hint)
    {
        bool enabled = state != null && !pending && !releasing;
        bool canStart = enabled && !Occupied && limits != null && state!.CanStart;
        bool canChange = enabled && claimed && sawActive && state!.Motion == (4 | desired);
        bool conflict = !Occupied && limits?.Conflict(Value(Linear), Value(Angular)) == true;
        bool moving = (desired & 1) != 0, rotating = (desired & 2) != 0;
        Axis.IsEnabled = Linear.IsEnabled = Distance.IsEnabled = Angular.IsEnabled = enabled && !Occupied && limits != null;
        RageRate.IsEnabled = Angular.IsEnabled && limits!.RageMax > 0;
        Warning.Visibility = conflict ? Visibility.Visible : Visibility.Collapsed;
        Warning.Text = conflict ? $"开始平移前请将角速度降至 ±{limits!.FastYaw} rad/s 以内，或降低平移速度。仍可单独旋转。" : "";
        if (!canStart || conflict) confirmed = false;
        Take.IsEnabled = claimed ? !spinOnly && canChange : canStart && !conflict;
        Take.Content = claimed ? spinOnly ? "平移已锁定" : moving ? "暂停平移" : "恢复平移" :
            confirmed ? "确认周围安全，开始平移" : "开始平移";
        if (confirmed) Take.Background = Brushes.DarkOrange;
        else Take.ClearValue(BackgroundProperty);
        Spin.IsEnabled = claimed ? !rage && canChange && (moving || hasSpun) : canStart;
        Spin.Content = claimed && rotating && !rage ? "暂停旋转" : claimed && hasSpun && !rage ? "恢复旋转" : "开启旋转";
        Rage.IsEnabled = claimed ? rage && canChange && (rotating || state!.Stopped) : canStart && limits!.RageMax > 0;
        Rage.Content = claimed && rage ? rotating ? "暂停狂暴旋转" : "恢复狂暴旋转" : "开启狂暴旋转";
        Stop.IsEnabled = QuickStop.IsEnabled = !releasing && (starting || claimed || control?.Active == true);
        QuickStop.Visibility = Stop.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        Imu.Text = live == null ? "IMU · 等待详细遥测" : ((state?.Imu ?? live.Imu) & 3) != 3 ? "IMU 离线 · 仅普通遥控可用" :
            $"航向 {live.Yaw * 180 / Math.PI:F1}°    实测 {live.Rate:F2} / 目标 {live.Target:F2} rad/s";
        DriveState.Foreground = state?.Fault > 0 ? Brushes.Firebrick : (Brush)FindResource("Ink");
        DriveState.Text = state == null ? hint : Describe(state);
    }

    private string Describe(ControlState s)
    {
        if (s.Braking) return "狂暴旋转减速中 · 平移锁定，遥控请回中";
        if (s.Tuning) return "调参锁定";
        if (releasing) return "停止确认中";
        if (starting) return "等待启动回执";
        if (s.Fault != 0) return s.Fault switch
        {
            1 => "控制周期异常", 2 => "遥控数据失效", 3 => "电机反馈不全", 4 => "输出提交或就绪异常",
            5 => "IMU 失联停机，恢复后请关闭 CH8 回中或重新启动", _ => $"底盘故障 {s.Fault}"
        };
        if (claimed)
        {
            if (!sawActive) return "等待运动反馈";
            if (s.Motion != (4 | desired)) return "等待切换确认";
            if (rage) return desired != 0 ? "狂暴旋转中 · 平移已锁定" : s.Stopped ? "狂暴旋转已暂停" : "减速中 · 停稳后可恢复";
            if (spinOnly) return desired != 0 ? "原地旋转中 · 失焦后继续旋转 · 平移已锁定" : "旋转已暂停 · 平移已锁定";
            return desired switch { 0 => "平移和旋转已暂停", 1 => "定向往返中", 2 => "平移暂停 · 原地旋转", _ => "定向往返 + 小陀螺" };
        }
        return s.Active ? "等待运动许可撤销" : limits == null ? "等待双档限速参数，请核对固件" :
            !s.ImuReady ? "需要有效 IMU" : s.Mask != 255 ? "请检查八电机反馈" : !s.Web ? "请将 CH7 切至低档" :
            !s.Stopped ? "等待停稳" : s.Standalone ? "无遥控 · 可平移或旋转，请准备独立断电手段" :
            !s.Eligible ? "请回中并检查电机" : "可平移或旋转";
    }
}
