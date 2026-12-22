using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace SB2;

public partial class TuningPanel : UserControl
{
    private Parameters? parameters;
    private bool legacy = true, hidePower;
    internal event Action<byte>? Requested;
    public TuningPanel()
    {
        InitializeComponent();
        Scope.SelectionChanged += (_, _) => BuildFields();
        Reset();
    }

    private void Request(object sender, RoutedEventArgs e) => Requested?.Invoke(byte.Parse((string)((Button)sender).Tag));
    private void CopyWheel(object sender, RoutedEventArgs e)
    {
        if (Scope.SelectedIndex == 0) return;
        parameters?.CopyWheel(Scope.SelectedIndex - 1);
        BuildFields();
    }

    internal void Reset()
    {
        parameters = null;
        legacy = true;
        hidePower = false;
        BuildFields();
    }

    internal async Task<string> ExecuteAsync(byte type, Func<byte, byte[]?, Task<Reply>> command)
    {
        async Task<Parameters> ReadBack()
        {
            parameters = new Parameters(await command(18, null));
            BuildFields();
            return parameters;
        }

        switch (type)
        {
            case 18:
                await ReadBack();
                return "已读回板上参数";
            case 19:
                await command(19, null);
                if (parameters == null) await ReadBack();
                return "固件已锁定输出，确认停稳后可应用草稿";
            case 20 when parameters != null:
                var draft = parameters;
                var receipt = await command(20, draft.Serialize(legacy));
                var actual = await ReadBack();
                if (actual.Revision != receipt.Revision || !draft.Draft.SequenceEqual(actual.Draft))
                    throw new InvalidOperationException("参数回读与提交值不一致，请核对板上参数");
                return $"已应用并核对 67 个运行参数，版本 {actual.Revision}";
            case 21:
                await command(21, null);
                return "已退出调参，运动需重新启动";
            default: throw new InvalidOperationException("请先读回参数");
        }
    }

    internal void Render(ControlState? control, Overview? overview, bool busy, bool occupied, string hint)
    {
        if (overview != null && (legacy != overview.Legacy || hidePower != ((overview.Imu & 128) != 0)))
        {
            legacy = overview.Legacy;
            hidePower = (overview.Imu & 128) != 0;
            BuildFields();
        }
        string? error = parameters?.Error(legacy);
        bool enabled = control != null && !busy;
        Read.IsEnabled = enabled;
        Lock.IsEnabled = enabled && !occupied && control is { Eligible: true, Tuning: false };
        Apply.IsEnabled = enabled && !occupied && control is { Eligible: true, Tuning: true }
            && parameters?.Changed == true && error == null;
        Unlock.IsEnabled = enabled && control is { Web: true, Radio: true, Centered: true, Tuning: true };
        Copy.IsEnabled = parameters != null && Scope.SelectedIndex > 0 && !busy;
        Fields.IsEnabled = Scope.IsEnabled = !busy;
        State.Text = hint != "" ? hint : busy ? "等待板端回执" : error ??
            (control?.Standalone == true ? "无遥控可读参，写入及退出调参需接回遥控器并置低档" :
            control?.Tuning == true ? "调参锁定中" : "两个 CH7 档位均可读取参数");
        State.Foreground = error == null ? (Brush)FindResource("Subtle") : Brushes.Firebrick;
    }

    private void BuildFields()
    {
        Fields.Children.Clear();
        var config = parameters;
        Revision.Text = config == null ? "尚未读取参数" : $"板上版本 {config.Revision} · 修改暂存为草稿";
        if (config == null) return;
        int[] targets = Scope.SelectedIndex == 0 ? [0, 1, 2, 3] : [Scope.SelectedIndex - 1];
        string[] groups = ["3508 行走速度", "6020 舵向位置", "6020 舵向速度", "运动规划与保护"];
        for (int section = 0; section < 4; section++)
        {
            Fields.Children.Add(new TextBlock { Text = groups[section], FontWeight = FontWeights.Bold, Margin = new Thickness(0,16,0,0) });
            var grid = new UniformGrid { Columns = section == 3 ? 3 : 5 };
            Fields.Children.Add(grid);
            int count = section < 3 ? 5 : hidePower ? 6 : 7;
            for (int j = 0; j < count; ++j)
            {
                int[] indexes = section == 3 ? [60 + j] : targets.Select(t => 15*t + section*5 + j).ToArray();
                var spec = Parameters.Field(indexes[0], legacy);
                float value = config.Draft[indexes[0]];
                bool mixed = indexes.Any(i => !config.Draft[i].Equals(value));
                var stack = new StackPanel { Margin = new Thickness(0,8,10,0) };
                var label = new TextBlock { Text = spec.Name + (mixed ? " · 各轮不同" : ""), Style = (Style)FindResource("Sub"),
                    Margin = new Thickness(0,0,0,4) };
                var editor = new TextBox { Text = mixed || !float.IsFinite(value) ? "" : value.ToString("R", CultureInfo.InvariantCulture),
                    ToolTip = $"范围 {spec.Min} 至 {spec.Max}" };
                editor.TextChanged += (_, _) =>
                {
                    label.Text = spec.Name;
                    if (!float.TryParse(editor.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out float n)) n = float.NaN;
                    foreach (int index in indexes) config.Draft[index] = n;
                    if (!float.IsFinite(n) || n < spec.Min || n > spec.Max) editor.BorderBrush = Brushes.Firebrick;
                    else editor.ClearValue(BorderBrushProperty);
                };
                stack.Children.Add(label);
                stack.Children.Add(editor);
                grid.Children.Add(stack);
            }
        }
    }
}
