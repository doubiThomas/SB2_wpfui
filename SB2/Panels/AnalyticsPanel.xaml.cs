using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using static System.FormattableString;
using Series = SB2.TracePlot.Series;

namespace SB2;

public partial class AnalyticsPanel : UserControl
{
    private sealed class Samples
    {
        public long Clock;
        public readonly List<(long At, Overview Sample)> History = [];
        public readonly List<(long At, Detail Sample)> Loops = [];
        public Samples Snapshot()
        {
            var result = new Samples { Clock = Clock };
            result.History.AddRange(History);
            result.Loops.AddRange(Loops);
            return result;
        }
    }

    private static readonly Brush[] Colors = new[] { "#007B70", "#245CC9", "#AE5706", "#AA3571" }
        .Select(s => (Brush)new BrushConverter().ConvertFromString(s)!).ToArray();
    private readonly Button[] buttons = new Button[4];
    private readonly TextBlock[] speeds = new TextBlock[4], angles = new TextBlock[4];
    private readonly TracePlot[] plots = new TracePlot[9];
    private Samples live = new();
    private Samples? paused;
    private int selected;
    private bool dirty = true;
    internal byte Subscription => Pid.IsExpanded ? (byte)selected : (byte)255;
    internal event Action? SubscriptionChanged;

    public AnalyticsPanel()
    {
        InitializeComponent();
        for (int i = 0; i < 4; i++)
        {
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock { Text = $"{Overview.Names[i]}    ID {Overview.Ids[i]}", Foreground = Colors[i], FontWeight = FontWeights.Bold });
            stack.Children.Add(speeds[i] = new TextBlock { FontSize = 19, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0,3,0,2) });
            stack.Children.Add(angles[i] = new TextBlock { Style = (Style)FindResource("Sub") });
            buttons[i] = new Button { Content = stack, Tag = i, Padding = new Thickness(10,10,10,10) };
            buttons[i].Click += SelectWheel;
            Wheels.Children.Add(buttons[i]);
        }
        string[] titles = ["轮速 · m/s", "舵角 · rad", "3508 行走速度 · rad/s", "3508 输出 · raw",
            "6020 舵向位置 · rad", "舵角环输出 · rad/s", "6020 舵向速度 · rad/s", "舵速环输出 · raw", "行走限流 · raw"];
        for (int i = 0; i < titles.Length; ++i)
        {
            var panel = new StackPanel { Margin = new Thickness(5,4,5,8) };
            panel.Children.Add(new TextBlock { Text = titles[i], FontWeight = FontWeights.SemiBold });
            panel.Children.Add(plots[i] = new TracePlot());
            (i < 2 ? OverviewPlots : LoopPlots).Children.Add(panel);
        }
        Pid.Expanded += ToggleDetail;
        Pid.Collapsed += ToggleDetail;
        WindowSize.SelectionChanged += (_, _) => dirty = true;
        Highlight();
    }

    private void ToggleDetail(object sender, RoutedEventArgs e)
    {
        dirty = true;
        SubscriptionChanged?.Invoke();
    }

    private void Highlight()
    {
        for (int i = 0; i < 4; i++)
        {
            if (selected == i) buttons[i].BorderBrush = Colors[i];
            else buttons[i].ClearValue(BorderBrushProperty);
        }
    }

    private void SelectWheel(object sender, RoutedEventArgs e)
    {
        int wheel = (int)((Button)sender).Tag;
        if (selected != wheel)
        {
            selected = wheel;
            live.Loops.Clear();
            Unpause();
            Highlight();
            SubscriptionChanged?.Invoke();
        }
        Pid.IsExpanded = true;
    }

    internal void Reset()
    {
        live = new();
        Unpause();
    }

    private void Unpause()
    {
        paused = null;
        Pause.Content = "暂停波形";
        dirty = true;
    }

    private void TogglePause(object sender, RoutedEventArgs e)
    {
        if (paused != null) Unpause();
        else { paused = live.Snapshot(); Pause.Content = "继续波形"; }
    }

    internal void Append(Overview value, uint delta)
    {
        live.Clock += delta;
        live.History.Add((live.Clock, value));
        while (live.History.Count > 800 || live.History[0].At < live.Clock - 30000) live.History.RemoveAt(0);
        dirty |= paused == null;
    }

    internal void Append(Detail value)
    {
        if (Subscription != value.Wheel || live.History.Count == 0) return;
        long at = live.Clock + unchecked((int)(value.Stamp - live.History[^1].Sample.Stamp));
        if (at < live.Clock - 30000 || at > live.Clock + 3000) return;
        live.Loops.Add((at, value));
        while (live.Loops.Count > 1600 || live.Loops[0].At < live.Clock - 30000) live.Loops.RemoveAt(0);
        dirty |= paused == null;
    }

    internal void Render(Overview? current, int tier, bool demo)
    {
        for (int i = 0; i < 4; ++i)
        {
            speeds[i].Text = current?.Online(i, false) == true ? $"{current.Wheels[i][1] * Overview.Radius:F2} m/s" : "—";
            angles[i].Text = current?.Online(i, true) == true ? $"舵角 {current.Wheels[i][3]:F2} rad" : current == null ? "—" : "舵向离线";
        }
        if (!dirty) return;
        dirty = false;
        var data = paused ?? live;
        int seconds = WindowSize.SelectedIndex switch { 0 => 4, 2 => 30, _ => 10 };
        int gap = demo ? 80 : tier switch { 1 => 220, 2 => 300, _ => 160 };
        for (int chart = 0; chart < 2; ++chart)
        {
            bool steer = chart == 1;
            var curves = new List<Series>();
            for (int i = 0; i < 4; ++i)
                for (int j = 0; j < 2; ++j)
                {
                    int column = chart * 2 + j;
                    var points = data.History.Select(s => (s.At, s.Sample.Online(i, steer)
                        ? s.Sample.Wheels[i][column] * (steer ? 1d : Overview.Radius) : double.NaN)).ToArray();
                    curves.Add(new(Colors[i], j == 0, points, steer ? Math.PI : double.PositiveInfinity));
                }
            plots[chart].Set(data.Clock, seconds, gap, curves.ToArray());
        }
        Legend.Text = !Pid.IsExpanded ? "展开订阅，收起节省蓝牙带宽" :
            Overview.Names[selected] + (data.Loops.Count == 0 ? " · 等待该轮数据" : " · 灰色虚线目标 / 轮位色反馈 / 橙色误差");
        if (!Pid.IsExpanded) return;
        gap = demo ? 60 : tier switch { 1 => 720, 2 => 1120, _ => 420 };
        Series Curve(Brush brush, bool dash, Func<Detail, double> value) =>
            new(brush, dash, data.Loops.Select(d => (d.At, d.Sample.Armed ? value(d.Sample) : double.NaN)).ToArray());
        for (int i = 0; i < 3; i++)
        {
            int k = i * 4;
            plots[2 + 2*i].Set(data.Clock, seconds, gap, Curve(Brushes.SlateGray, true, d => d.Values[k]),
                Curve(Colors[selected], false, d => d.Values[k+1]), Curve(Brushes.DarkOrange, false, d => d.Values[k+2]));
            plots[3 + 2*i].Set(data.Clock, seconds, gap, Curve(Colors[selected], false, d => d.Values[k+3]));
        }
        plots[8].Set(data.Clock, seconds, gap, Curve(Brushes.SlateGray, true, d => d.Pending),
            Curve(Colors[selected], false, d => d.Limited));
    }

    private void Export(object sender, RoutedEventArgs e) => FileExport.Save("sb2-telemetry.csv", Csv().ToArray());
    internal IEnumerable<string> Csv()
    {
        var data = paused ?? live;
        yield return "board_ms,wheel,motor_id,series,target,actual,error,output,input_unit,output_unit";
        foreach (var (_, s) in data.History)
            for (int i = 0; i < 4; ++i)
            {
                var row = s.Wheels[i];
                string prefix = $"{s.Stamp},{Overview.Names[i]},{Overview.Ids[i]}";
                yield return Invariant($"{prefix},wheel_speed,{row[0]},{row[1]},,,rad/s,");
                yield return Invariant($"{prefix},steer_angle,{row[2]},{row[3]},,,rad,");
            }
        string[] names = ["wheel_pid", "angle_pid", "steer_speed_pid"];
        foreach (var (_, d) in data.Loops)
        {
            if (!d.Armed) continue;
            string prefix = $"{d.Stamp},{Overview.Names[d.Wheel]},{Overview.Ids[d.Wheel]}";
            for (int i = 0; i < 3; ++i)
            {
                int k = i * 4;
                string unit = i == 1 ? "rad,rad/s" : "rad/s,raw";
                var v = d.Values;
                yield return Invariant($"{prefix},{names[i]},{v[k]},{v[k+1]},{v[k+2]},{v[k+3]},{unit}");
            }
            yield return $"{prefix},current_limit,{d.Pending},{d.Limited},,,raw,";
        }
    }
}
