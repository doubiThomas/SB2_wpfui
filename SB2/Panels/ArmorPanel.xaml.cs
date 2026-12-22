using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Media;

namespace SB2;

public partial class ArmorPanel : UserControl
{
    private readonly TextBlock[] counts = new TextBlock[4];
    private ArmorLog? log;
    private (uint boot, uint cleared, int count) shown;
    private (ArmorLog Log, uint Boot)? clearRequest;
    internal event Action? HistoryCleared;
    private long? previousHits;
    private int page;
    private ArmorEvent[] events = [];

    public ArmorPanel()
    {
        InitializeComponent();
        Records.Collapsed += (_, _) => CancelClear();
        for (int i = 0; i < 4; ++i)
        {
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = $"{ArmorEvent.Directions[i]}侧   ·   方向码 {i}",
                FontWeight = FontWeights.SemiBold });
            counts[i] = new TextBlock { Style = (Style)FindResource("Sub"), Margin = new Thickness(0, 7, 0, 0) };
            panel.Children.Add(counts[i]);
            Faces.Children.Add(new Border { Background = new SolidColorBrush(Color.FromRgb(242,247,252)),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(12), Margin = new Thickness(4,0,0,0), Child = panel });
        }
    }

    internal void Render(ArmorLog source, bool connected, bool demo, long now)
    {
        bool valid = connected && source.Fresh(now);
        State.Text = demo ? "模拟在线" : !connected ? "未连接" : !source.HasStatus ? "等待数据" :
            !valid ? "蓝牙数据过期" : source.Online ? "在线" : "离线";
        State.Foreground = (Brush)FindResource(valid && source.Online ? "Teal" : "Subtle");
        Health.Text = valid && source.Hp != null ? $"血量   {source.Hp} / {source.MaxHp}" +
            (source.DefaultHp ? "（默认）" : "") : "血量   —";
        Gauge.Value = valid && source.MaxHp > 0 ? Math.Min(100, 100d * (source.Hp ?? 0) / source.MaxHp) : 0;
        RenderCounts(source, valid);
        uint count = source.Total - source.Cleared;
        Sync.Text = source.Boot == 0 ? "暂无记录" : (valid ? "" : "上次记录 · ") +
            $"{source.Records.Count} / {count} 条" +
            (source.Pending > 0 ? $" · 待补传 {source.Pending}" : "") + (source.Lost > 0 ? $" · 已覆盖 {source.Lost}" : "");
        bool changed = source != log || shown.boot != source.Boot;
        if (changed)
        {
            CancelClear();
            SaveWarning.Visibility = Visibility.Collapsed;
            log = source;
            NewNote.Text = source.Note;
        }
        Clear.IsEnabled = count > 0 && clearRequest == null;
        Export.IsEnabled = source.Records.Count != 0;
        bool resetPage = changed || shown.cleared != source.Cleared;
        if (resetPage || events.Length != source.Records.Count)
        {
            events = source.Records.Values.Reverse().ToArray();
            Recent.Text = events.FirstOrDefault() is { } last ? $"最近 · {last.Direction}侧 {last.Kind}   {last.Time}" : "";
        }
        if (resetPage) page = 0;
        // 只暂缓表格换行。保留原输入框和输入法状态，统计及最新受击仍实时更新。
        else if (shown.count == events.Length || Rows.IsKeyboardFocusWithin) return;
        ShowPage();
    }

    private void RenderCounts(ArmorLog source, bool trackIncreases)
    {
        var totals = source.Counts();
        long? hits = trackIncreases && totals != null ? totals.Sum(v => (long)v) : null;
        if (source == log && source.Boot == shown.boot && hits > previousHits && SystemParameters.ClientAreaAnimation)
        {
            var offset = new TranslateTransform();
            Totals.RenderTransform = offset;
            offset.BeginAnimation(TranslateTransform.YProperty,
                new System.Windows.Media.Animation.DoubleAnimation(0, -5, TimeSpan.FromMilliseconds(150)) { AutoReverse = true });
        }
        previousHits = hits;
        Totals.Text = totals == null ? "总击中  —     总撞击  —" :
            $"总击中  {totals.Take(4).Sum(v => (long)v)}     总撞击  {totals.Skip(4).Sum(v => (long)v)}";
        for (int i = 0; i < 4; i++)
            counts[i].Text = totals == null ? "弹丸 —    撞击 —" : $"弹丸 {totals[i]}    撞击 {totals[i + 4]}";
    }

    private void NewNoteChanged(object sender, TextChangedEventArgs e)
    {
        if (log != null) log.Note = NewNote.Text;
    }

    private void AskClear(object sender, RoutedEventArgs e)
    {
        if (log == null || log.Total == log.Cleared || log.Boot != shown.boot) return;
        clearRequest = (log, log.Boot);
        ClearPrompt.Visibility = Visibility.Visible;
        Cancel.Focus();
        Clear.IsEnabled = false;
    }

    private void CancelClick(object sender, RoutedEventArgs e) => CancelClear();

    internal void CancelClear()
    {
        if (clearRequest == null) return;
        clearRequest = null;
        ClearPrompt.Visibility = Visibility.Collapsed;
        Clear.IsEnabled = log != null && log.Total > log.Cleared;
    }

    private void ConfirmClick(object sender, RoutedEventArgs e)
    {
        var request = clearRequest;
        CancelClear();
        if (request == null || log == null || request.Value.Log != log || request.Value.Boot != log.Boot) return;
        SaveWarning.Visibility = log.ClearHistory() ? Visibility.Collapsed : Visibility.Visible;
        RenderCounts(log, previousHits != null);
        HistoryCleared?.Invoke();
        Clear.IsEnabled = Export.IsEnabled = false;
        Sync.Text = "0 / 0 条";
        Recent.Text = "";
        events = [];
        page = 0;
        ShowPage();
    }

    private void PageClick(object sender, RoutedEventArgs e)
    {
        page += sender == Older ? 1 : -1;
        ShowPage();
    }

    private void ShowPage()
    {
        int pages = Math.Max(1, (events.Length + 9) / 10);
        page = Math.Clamp(page, 0, pages - 1);
        shown = (log!.Boot, log.Cleared, events.Length);
        PageNumber.Text = $"{page + 1}  /  {pages}";
        Newer.IsEnabled = page > 0;
        Older.IsEnabled = page < pages - 1;
        Rows.Children.Clear();
        AddRow(null);
        foreach (var item in events.Skip(page * 10).Take(10)) AddRow(item);
    }

    private void AddRow(ArmorEvent? item)
    {
        var row = new Grid { Background = Rows.Children.Count % 2 == 0 ?
            new SolidColorBrush(Color.FromRgb(242,247,252)) : Brushes.White };
        foreach (int width in new[] { 115, 155, 125, 113 })
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        uint number = item == null ? 0 : log!.RecordNumber(item);
        string[] cells = item == null ? ["序号", "上电时间", "方向 · 方向码", "类型", "备注"] :
            [number.ToString(), item.Time, $"{item.Direction} · {item.Side}", item.Kind];
        for (int i = 0; i < cells.Length; i++)
        {
            var label = new TextBlock { Text = cells[i], Margin = new Thickness(10,8,0,8),
                VerticalAlignment = VerticalAlignment.Center, FontWeight = item == null ? FontWeights.SemiBold : FontWeights.Normal };
            Grid.SetColumn(label, i);
            row.Children.Add(label);
        }
        if (item != null)
        {
            var editor = new TextBox { MaxLength = 500, Text = item.Note, Margin = new Thickness(6,5,6,5) };
            AutomationProperties.SetName(editor, $"第 {number} 条备注");
            editor.TextChanged += (_, _) => item.Note = editor.Text;
            Grid.SetColumn(editor, 4);
            row.Children.Add(editor);
        }
        Rows.Children.Add(row);
    }

    private void Save(object sender, RoutedEventArgs e)
    {
        if (log != null) FileExport.Save($"靶车受击记录{DateTime.Now:yyyyMMdd-HH-mm-ss}.csv", log.Csv().ToArray());
    }
}
