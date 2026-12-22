using System.Windows;
using System.Windows.Controls;

namespace SB2;

public partial class DevicePicker : Window
{
    private CancellationTokenSource? _scan;
    internal BleDevice? SelectedDevice { get; private set; }

    public DevicePicker() => InitializeComponent();

    private async void OnLoaded(object sender, RoutedEventArgs e) => await ScanAsync();
    private async void RetryClick(object sender, RoutedEventArgs e) => await ScanAsync();
    private void OnClosed(object? sender, EventArgs e) => _scan?.Cancel();

    private async Task ScanAsync()
    {
        using var scan = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _scan = scan;
        Retry.IsEnabled = false;
        Devices.Items.Clear();
        Placeholder.Text = "正在查找附近的设备…";
        Placeholder.Visibility = Scanning.Visibility = Visibility.Visible;
        Hint.Text = "扫描中，请确认 Windows 蓝牙已打开，设备正在广播。";
        try
        {
            await BleLink.ScanAsync(device =>
            {
                Devices.Items.Add(device);
                Placeholder.Visibility = Visibility.Collapsed;
                Hint.Text = $"找到 {Devices.Items.Count} 个设备，请核对名称和地址后连接。";
            }, scan.Token);
            if (Devices.Items.Count == 0)
            {
                Placeholder.Text = "未发现匹配设备";
                Hint.Text = "请检查蓝牙开关、设备供电和广播名称，然后重新扫描。";
            }
        }
        catch (Exception e)
        {
            Placeholder.Text = "无法扫描蓝牙设备";
            Hint.Text = e.Message;
        }
        finally
        {
            _scan = null;
            Retry.IsEnabled = true;
            Scanning.Visibility = Visibility.Hidden;
        }
    }

    private void SelectDevice(object sender, SelectionChangedEventArgs e) =>
        Choose.IsEnabled = Devices.SelectedItem is BleDevice;

    private void ChooseClick(object sender, RoutedEventArgs e)
    {
        if (Devices.SelectedItem is not BleDevice device) return;
        SelectedDevice = device;
        DialogResult = true;
    }
}
