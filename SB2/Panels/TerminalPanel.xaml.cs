using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace SB2;

public partial class TerminalPanel : UserControl
{
    private sealed record Entry(DateTime Time, string Direction, byte[] Bytes)
    {
        public string Format(bool hex) => $"{Time:yyyy-MM-ddTHH:mm:ss.fffZ} {Direction} {FormatBytes(Bytes, hex)}";
    }

    private readonly Queue<Entry> _log = new();
    private readonly DispatcherTimer _automatic = new();
    private readonly DispatcherTimer _scroll = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private BleLink? _active;
    internal event Action? ConnectRequested;

    public TerminalPanel()
    {
        InitializeComponent();
        _automatic.Tick += async (_, _) => await SendAsync();
        _scroll.Tick += (_, _) =>
        {
            _scroll.Stop();
            if (Traffic.Items.Count != 0) Traffic.ScrollIntoView(Traffic.Items[^1]);
        };
        Interval.TextChanged += (_, _) => StopAuto();
        Payload.TextChanged += (_, _) => StopAuto();
        TxMode.SelectionChanged += (_, _) => StopAuto();
        CrLf.Click += (_, _) => StopAuto();
        RxMode.SelectionChanged += (_, _) =>
        {
            Traffic.Items.Clear();
            foreach (Entry entry in _log) Traffic.Items.Add(entry.Format(RxMode.SelectedIndex == 1));
            _scroll.Start();
        };
        Panel.Collapsed += (_, _) => StopAuto();
        Unloaded += (_, _) => StopAuto();
        RefreshButtons();
    }

    internal void SetConnection(bool canClick, BleLink? rawLink)
    {
        ConnectRaw.IsEnabled = canClick;
        if (ReferenceEquals(_active, rawLink)) return;
        StopAuto();
        _active = rawLink;
        Send.IsEnabled = Auto.IsEnabled = rawLink != null;
        ConnectRaw.Content = rawLink == null ? "连接透传" : "断开透传";
        Notice.Text = rawLink == null ? "透传已断开" : "透传已连接";
    }

    private void ConnectClick(object sender, RoutedEventArgs e) => ConnectRequested?.Invoke();

    internal void Receive(byte[] data) => Record("RX", data);

    private void Record(string direction, byte[] data)
    {
        var entry = new Entry(DateTime.UtcNow, direction, data);
        _log.Enqueue(entry);
        if (_log.Count > 1000)
        {
            _log.Dequeue();
            Traffic.Items.RemoveAt(0);
        }
        Traffic.Items.Add(entry.Format(RxMode.SelectedIndex == 1));
        RefreshButtons();
        _scroll.Start();
    }

    private void RefreshButtons()
    {
        Clear.IsEnabled = Export.IsEnabled = _log.Count != 0;
        Empty.Visibility = _log.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ClearClick(object sender, RoutedEventArgs e)
    {
        _log.Clear();
        Traffic.Items.Clear();
        RefreshButtons();
    }

    private void ExportClick(object sender, RoutedEventArgs e)
    {
        StopAuto();
        FileExport.Save("hc08-traffic.txt", _log.Select(r => r.Format(true)).ToArray());
    }

    internal void StopAuto()
    {
        _automatic.Stop();
        Auto.Content = "自动发送";
    }

    private async void AutoClick(object sender, RoutedEventArgs e)
    {
        if (_automatic.IsEnabled)
        {
            StopAuto();
            return;
        }
        if (!int.TryParse(Interval.Text, out int ms) || ms is < 100 or > 60000)
        {
            Notice.Text = "请输入 100～60000 ms 的整数间隔";
            return;
        }
        _automatic.Interval = TimeSpan.FromMilliseconds(ms);
        _automatic.Start();
        Auto.Content = "停止自动发送";
        await SendAsync();
    }

    private async void SendClick(object sender, RoutedEventArgs e) => await SendAsync();

    private async Task SendAsync()
    {
        var link = _active;
        if (link == null || link.Closed)
        {
            StopAuto();
            return;
        }
        try
        {
            byte[] data = ParseBytes(Payload.Text, TxMode.SelectedIndex == 1, CrLf.IsChecked == true);
            bool sent = await link.SendRawAsync(data);
            if (_active != link) return;
            if (sent) Record("TX", data);
            Notice.Text = sent ? $"已提交 {data.Length} 字节" : "写入忙或连接已关闭，已跳过";
        }
        catch (FormatException e)
        {
            StopAuto();
            Notice.Text = e.Message;
        }
    }

    internal static byte[] ParseBytes(string text, bool hex, bool crlf)
    {
        byte[] bytes;
        if (hex)
        {
            var digits = string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
            if (digits.Length == 0 || digits.Length % 2 != 0 || !digits.All(Uri.IsHexDigit))
                throw new FormatException("HEX 请使用完整字节，例如 3F 0D 0A");
            bytes = Convert.FromHexString(digits);
        }
        else
        {
            if (text.Any(c => c > 127)) throw new FormatException("ASCII 仅接受 0～127 字符");
            bytes = Encoding.ASCII.GetBytes(text);
        }
        if (crlf) bytes = [.. bytes, 13, 10];
        if (bytes.Length is 0 or > 512) throw new FormatException("每次可发送 1～512 字节");
        return bytes;
    }

    internal static string FormatBytes(byte[] bytes, bool hex)
    {
        if (hex) return BitConverter.ToString(bytes).Replace('-', ' ');
        var result = new StringBuilder();
        foreach (byte b in bytes)
        {
            if (b == 13) result.Append(@"\r");
            else if (b == 10) result.Append(@"\n");
            else if (b is >= 32 and < 127) result.Append((char)b);
            else result.Append($"\\x{b:X2}");
        }
        return result.ToString();
    }
}
