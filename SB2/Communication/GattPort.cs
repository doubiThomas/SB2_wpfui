using System.Windows.Threading;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace SB2;

internal sealed record BleDevice(string Name, ulong Address)
{
    internal BluetoothAddressType AddressType { get; init; }
    public override string ToString() => $"{Name}   {Address:X12}";
}

internal interface IBlePort : IDisposable
{
    Task OpenAsync(Action<byte[]> receive, Action<string> disconnected);
    Task<GattCommunicationStatus> WriteAsync(ReadOnlyMemory<byte> part);
    Task UnsubscribeAsync();
    bool Connected { get; }
}

// WinRT events come from worker threads. Marshal once here, so all session state
// and UI callbacks can use the same WPF dispatcher without cross-thread locks.
internal sealed class GattPort(BleDevice selected) : IBlePort
{
    private static readonly Guid ServiceId = BluetoothUuidHelper.FromShortId(0xffe0);
    private static readonly Guid CharacteristicId = BluetoothUuidHelper.FromShortId(0xffe1);
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly CancellationTokenSource _lifetime = new();
    private BluetoothLEDevice? _device;
    private GattDeviceService? _service;
    private GattCharacteristic? _channel;
    private GattWriteOption _write;
    private Action<byte[]>? _receive;
    private Action<string>? _disconnect;
    public bool Connected => _device?.ConnectionStatus == BluetoothConnectionStatus.Connected;

    public static async Task ScanAsync(Action<BleDevice> found, CancellationToken ct)
    {
        Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
        var seen = new HashSet<ulong>();
        var watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Received(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs e)
        {
            string name = e.Advertisement.LocalName;
            if (!name.Equals("QYGNB", StringComparison.OrdinalIgnoreCase) &&
                !name.StartsWith("HC-08", StringComparison.OrdinalIgnoreCase) &&
                !name.StartsWith("HC08", StringComparison.OrdinalIgnoreCase) &&
                !e.Advertisement.ServiceUuids.Contains(ServiceId)) return;
            var device = new BleDevice(string.IsNullOrWhiteSpace(name) ? "BLE · FFE0" : name, e.BluetoothAddress)
            {
                AddressType = e.BluetoothAddressType
            };
            dispatcher.InvokeAsync(() =>
            {
                if (!done.Task.IsCompleted && seen.Add(device.Address)) found(device);
            });
        }
        void Stopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs e)
        {
            if (e.Error == BluetoothError.Success) done.TrySetResult();
            else done.TrySetException(new InvalidOperationException($"蓝牙扫描失败，请检查蓝牙开关和权限（{e.Error}）"));
        }
        watcher.Received += Received;
        watcher.Stopped += Stopped;
        using var cancel = ct.Register(() => done.TrySetResult());
        try
        {
            if (!ct.IsCancellationRequested) watcher.Start();
            await done.Task;
        }
        finally
        {
            watcher.Received -= Received;
            watcher.Stopped -= Stopped;
            watcher.Stop();
        }
    }

    public async Task OpenAsync(Action<byte[]> receive, Action<string> disconnected)
    {
        _receive = receive;
        _disconnect = disconnected;
        var ct = _lifetime.Token;
        var device = await BluetoothLEDevice.FromBluetoothAddressAsync(selected.Address, selected.AddressType)
            .AsTask(ct).WaitAsync(TimeSpan.FromSeconds(12), ct);
        if (device == null) throw new InvalidOperationException("设备不可用，请重新扫描");
        if (ct.IsCancellationRequested) device.Dispose();
        ct.ThrowIfCancellationRequested();
        _device = device;
        var services = await device.GetGattServicesForUuidAsync(ServiceId, BluetoothCacheMode.Uncached)
            .AsTask(ct).WaitAsync(TimeSpan.FromSeconds(12), ct);
        if (services.Status != GattCommunicationStatus.Success || services.Services.Count == 0)
            throw new InvalidOperationException($"未找到 FFE0 服务（{services.Status}）");
        if (ct.IsCancellationRequested)
            foreach (var service in services.Services) service.Dispose();
        ct.ThrowIfCancellationRequested();
        _service = services.Services[0];
        foreach (var extra in services.Services.Skip(1)) extra.Dispose();
        var chars = await _service.GetCharacteristicsForUuidAsync(CharacteristicId, BluetoothCacheMode.Uncached)
            .AsTask(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
        ct.ThrowIfCancellationRequested();
        if (chars.Status != GattCommunicationStatus.Success || chars.Characteristics.Count == 0)
            throw new InvalidOperationException($"未找到 FFE1 特征（{chars.Status}）");
        var channel = chars.Characteristics[0];
        var properties = channel.CharacteristicProperties;
        if (!properties.HasFlag(GattCharacteristicProperties.Notify))
            throw new InvalidOperationException("FFE1 不支持 Notify");
        if (properties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse)) _write = GattWriteOption.WriteWithoutResponse;
        else if (properties.HasFlag(GattCharacteristicProperties.Write)) _write = GattWriteOption.WriteWithResponse;
        else throw new InvalidOperationException("FFE1 不支持写入");

        _channel = channel;
        device.ConnectionStatusChanged += ConnectionChanged;
        channel.ValueChanged += OnValue;
        var status = await channel.WriteClientCharacteristicConfigurationDescriptorAsync(
                GattClientCharacteristicConfigurationDescriptorValue.Notify)
            .AsTask(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
        ct.ThrowIfCancellationRequested();
        if (status != GattCommunicationStatus.Success || !Connected)
            throw new InvalidOperationException($"开启 FFE1 通知失败（{status}）");
    }

    private void ConnectionChanged(BluetoothLEDevice sender, object args) =>
        _dispatcher.InvokeAsync(() =>
        {
            // An event already queued before Dispose must not touch the released WinRT handle.
            if (_disconnect != null && !Connected) _disconnect("蓝牙连接已断开");
        });

    private void OnValue(GattCharacteristic sender, GattValueChangedEventArgs e)
    {
        using var reader = DataReader.FromBuffer(e.CharacteristicValue);
        var bytes = new byte[reader.UnconsumedBufferLength];
        reader.ReadBytes(bytes);
        _dispatcher.InvokeAsync(() => _receive?.Invoke(bytes));
    }

    public Task<GattCommunicationStatus> WriteAsync(ReadOnlyMemory<byte> part)
    {
        using var writer = new DataWriter();
        writer.WriteBytes(part.ToArray());
        return _channel!.WriteValueAsync(writer.DetachBuffer(), _write).AsTask(_lifetime.Token);
    }

    public async Task UnsubscribeAsync()
    {
        if (_channel == null || !Connected) return;
        var status = await _channel.WriteClientCharacteristicConfigurationDescriptorAsync(
            GattClientCharacteristicConfigurationDescriptorValue.None).AsTask(_lifetime.Token);
        if (status != GattCommunicationStatus.Success)
            throw new InvalidOperationException($"停止 FFE1 通知失败（{status}）");
    }

    public void Dispose()
    {
        _receive = null;
        _disconnect = null;
        _lifetime.Cancel();
        if (_channel != null) _channel.ValueChanged -= OnValue;
        if (_device != null) _device.ConnectionStatusChanged -= ConnectionChanged;
        _service?.Dispose();
        _device?.Dispose();
        _device = null;
        _service = null;
        _channel = null;
        _lifetime.Dispose();
    }
}
