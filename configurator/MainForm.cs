// SPDX-License-Identifier: GPL-3.0-only

namespace WicanJ2534Configurator;

internal sealed class MainForm : Form
{
    private readonly RadioButton _wifi = new() { Text = "J2534 over Wi-Fi", AutoSize = true };
    private readonly RadioButton _ble = new() { Text = "J2534 over Bluetooth", AutoSize = true };
    private readonly TextBox _host = new() { Width = 220 };
    private readonly NumericUpDown _port = new()
    {
        Minimum = 1,
        Maximum = 65535,
        Value = J2534Registry.DefaultPort,
        Width = 100,
        Height = 32
    };
    private readonly TextBox _bleAddress = new() { Width = 220 };
    private readonly Label _bleName = new() { AutoSize = true, Padding = new Padding(0, 6, 0, 0) };
    private readonly ListBox _scanList = new() { Width = 440, Height = 100 };
    private readonly NumericUpDown _scanSeconds = new()
    {
        Minimum = 2,
        Maximum = 30,
        Value = 5,
        Width = 60,
        Height = 32
    };
    private readonly Label _driverStatus = new()
    {
        AutoSize = true,
        MaximumSize = new Size(520, 0)
    };
    private readonly Label _logLine = new()
    {
        AutoSize = true,
        MaximumSize = new Size(520, 0),
        Text = "The driver log is " + J2534Registry.DriverLogPath
    };
    private readonly Label _transportNote = new()
    {
        AutoSize = true,
        MaximumSize = new Size(520, 0)
    };
    private readonly Label _activity = new()
    {
        AutoSize = true,
        MaximumSize = new Size(520, 0)
    };
    private readonly Button _save = ActionButton("Save settings", 130);
    private readonly Button _prepare = ActionButton("Prepare WiCAN for Bluetooth", 230);
    private readonly Button _scan = ActionButton("Scan", 100);
    private readonly Button _pair = ActionButton("Pair device", 120);
    private readonly Panel _wifiPanel = new() { AutoSize = true };
    private readonly Panel _blePanel = new() { AutoSize = true };
    private readonly List<BleDevice> _devices = [];
    private readonly CancellationTokenSource _lifetime = new();
    private string? _namedAddress;
    private string? _namedDevice;
    private bool _busy;

    public MainForm()
    {
        Text = "WiCAN J2534 Configurator";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(580, 420);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Font = new Font("Segoe UI", 9F);
        try
        {
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        }
        catch
        {
            // keep the default icon if extraction fails under the debugger
        }

        _wifi.CheckedChanged += (_, _) => UpdateTransportUi();
        _ble.CheckedChanged += (_, _) => UpdateTransportUi();
        _bleAddress.TextChanged += (_, _) => UpdateBleNameLabel();
        _scanList.SelectedIndexChanged += (_, _) => ApplySelectedDevice();
        _scan.Click += async (_, _) => await RunSafeAsync(ScanBle);
        _pair.Click += (_, _) => OpenPairing();
        _save.Click += async (_, _) => await RunSafeAsync(SaveSettings);
        _prepare.Click += async (_, _) => await RunSafeAsync(PrepareDevice);
        AcceptButton = _save;

        var transport = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            AutoSize = true,
            WrapContents = false
        };
        transport.Controls.AddRange(new Control[] { _wifi, _ble });

        _wifiPanel.Controls.Add(BuildWifiFields());
        _blePanel.Controls.Add(BuildBleFields());

        var connection = new GroupBox
        {
            Text = "Connection",
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Top,
            Padding = new Padding(12, 12, 12, 16)
        };
        var connectionLayout = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            Dock = DockStyle.Top,
            Padding = new Padding(0, 4, 0, 8)
        };
        connectionLayout.Controls.Add(transport);
        connectionLayout.Controls.Add(_wifiPanel);
        connectionLayout.Controls.Add(_blePanel);
        connection.Controls.Add(connectionLayout);

        var actions = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Padding = new Padding(0, 8, 0, 8)
        };
        actions.Controls.AddRange(new Control[] { _save, _prepare });

        var driver = new GroupBox
        {
            Text = "Driver",
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Top,
            Padding = new Padding(12, 12, 12, 16)
        };
        var driverLayout = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            Dock = DockStyle.Top,
            Padding = new Padding(0, 4, 0, 8)
        };
        driverLayout.Controls.Add(_driverStatus);
        driverLayout.Controls.Add(_logLine);
        driverLayout.Controls.Add(_transportNote);
        driverLayout.Controls.Add(actions);
        driverLayout.Controls.Add(_activity);
        driver.Controls.Add(driverLayout);

        var root = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            Padding = new Padding(16, 16, 16, 20)
        };
        root.Controls.Add(connection);
        root.Controls.Add(driver);
        Controls.Add(root);

        _host.Text = J2534Registry.DefaultHost;
        UpdateBleNameLabel();
        Load += (_, _) => LoadSettings();
        FormClosed += (_, _) => _lifetime.Cancel();
        UpdateTransportUi();
    }

    private Control BuildWifiFields()
    {
        var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 2 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.Controls.Add(new Label { Text = "IP address", AutoSize = true, Padding = new Padding(0, 6, 8, 0) }, 0, 0);
        layout.Controls.Add(_host, 1, 0);
        layout.Controls.Add(new Label { Text = "Port", AutoSize = true, Padding = new Padding(0, 6, 8, 0) }, 0, 1);
        layout.Controls.Add(_port, 1, 1);
        return layout;
    }

    private Control BuildBleFields()
    {
        var scanRow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Padding = new Padding(0, 4, 0, 8)
        };
        scanRow.Controls.Add(_scan);
        scanRow.Controls.Add(_pair);
        scanRow.Controls.Add(new Label
        {
            Text = "Seconds",
            AutoSize = true,
            Padding = new Padding(8, 8, 0, 0)
        });
        scanRow.Controls.Add(_scanSeconds);

        var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 2 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.Controls.Add(new Label { Text = "Address", AutoSize = true, Padding = new Padding(0, 6, 8, 0) }, 0, 0);
        layout.Controls.Add(_bleAddress, 1, 0);
        layout.SetColumnSpan(_bleName, 2);
        layout.Controls.Add(_bleName, 0, 1);
        layout.SetColumnSpan(scanRow, 2);
        layout.Controls.Add(scanRow, 0, 2);
        layout.SetColumnSpan(_scanList, 2);
        layout.Controls.Add(_scanList, 0, 3);
        return layout;
    }

    private void UpdateTransportUi()
    {
        _wifiPanel.Visible = _wifi.Checked;
        _blePanel.Visible = _ble.Checked;
    }

    private void UpdateBleNameLabel()
    {
        bool match = _namedDevice != null
            && string.Equals(_bleAddress.Text.Trim(), _namedAddress, StringComparison.OrdinalIgnoreCase);
        _bleName.Text = match ? "Name: " + _namedDevice : "Name: (not set)";
    }

    private void RememberBle(string address, string? name)
    {
        _namedAddress = address.Trim();
        _namedDevice = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        _bleAddress.Text = _namedAddress;
        UpdateBleNameLabel();
    }

    private void ApplySelectedDevice()
    {
        if (_scanList.SelectedIndex is < 0 || _scanList.SelectedIndex >= _devices.Count)
            return;
        BleDevice device = _devices[_scanList.SelectedIndex];
        RememberBle(device.Address, device.Name);
        _ble.Checked = true;
    }

    private void OpenPairing()
    {
        using var dialog = new PairingForm();
        dialog.ShowDialog(this);
        if (IsDisposed || string.IsNullOrWhiteSpace(dialog.PairedAddress))
            return;

        _ble.Checked = true;
        RememberBle(dialog.PairedAddress, dialog.PairedName);
        _activity.Text = "Paired. Click Save settings to record this device.";
        UpdateTransportUi();
    }

    private void LoadSettings()
    {
        J2534Settings settings = J2534Registry.Read();
        _host.Text = settings.Host;
        _port.Value = settings.Port;
        if (!string.IsNullOrWhiteSpace(settings.BleAddress))
            RememberBle(settings.BleAddress, settings.BleName);
        else
        {
            _bleAddress.Text = "";
            _namedAddress = null;
            _namedDevice = null;
            UpdateBleNameLabel();
        }

        if (settings.Transport.Equals("ble", StringComparison.OrdinalIgnoreCase))
            _ble.Checked = true;
        else if (settings.Transport.Equals("tcp", StringComparison.OrdinalIgnoreCase)
                 || settings.Transport.Length == 0)
            _wifi.Checked = true;
        else
        {
            _wifi.Checked = false;
            _ble.Checked = false;
        }

        _driverStatus.Text = J2534Registry.DescribeRegistration(settings.Registration);
        _transportNote.Text = DescribeTransport(settings.Transport);
        _activity.Text = "";
        UpdateTransportUi();
    }

    private static string DescribeTransport(string transport)
    {
        if (transport.Equals("serial", StringComparison.OrdinalIgnoreCase))
            return "USB COM port is selected; saving here switches to Wi-Fi or Bluetooth";
        if (transport.Equals("tcp", StringComparison.OrdinalIgnoreCase))
            return "Current transport: Wi-Fi.";
        if (transport.Equals("ble", StringComparison.OrdinalIgnoreCase))
            return "Current transport: Bluetooth.";
        if (transport.Length == 0)
            return "No transport is saved yet.";
        return $"Current transport is \"{transport}\". Saving here switches to Wi-Fi or Bluetooth.";
    }

    private Task SaveSettings()
    {
        if (_wifi.Checked)
            J2534Registry.SaveWifi(_host.Text, (int)_port.Value);
        else if (_ble.Checked)
        {
            string? name = string.Equals(_bleAddress.Text.Trim(), _namedAddress, StringComparison.OrdinalIgnoreCase)
                ? _namedDevice
                : null;
            J2534Registry.SaveBluetooth(_bleAddress.Text, name);
        }
        else
        {
            throw new InvalidOperationException("Choose J2534 over Wi-Fi or J2534 over Bluetooth.");
        }

        LoadSettings();
        _activity.Text = "Settings saved.";
        MessageBox.Show(this, "Settings saved.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
        return Task.CompletedTask;
    }

    private async Task PrepareDevice()
    {
        string host = _host.Text.Trim();
        _activity.Text = "Contacting http://" + host + "/ ...";
        string message = await DevicePrepare.EnableBluetoothAsync(host, _lifetime.Token);
        if (IsDisposed)
            return;
        _activity.Text = message;
        MessageBox.Show(this, message, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private async Task ScanBle()
    {
        _activity.Text = "Scanning for WiCAN Bluetooth devices...";
        IReadOnlyList<BleDevice> devices = await BleDiscovery.ScanAsync(
            TimeSpan.FromSeconds((double)_scanSeconds.Value),
            _lifetime.Token);
        if (IsDisposed)
            return;

        _devices.Clear();
        _devices.AddRange(devices);
        _scanList.Items.Clear();
        foreach (BleDevice device in devices)
            _scanList.Items.Add($"{device.Address}    {device.Name}");

        _activity.Text = devices.Count == 0
            ? "No WiCAN Bluetooth devices found. Prepare the WiCAN for Bluetooth, wait for the reboot, then scan again."
            : $"Found {devices.Count} WiCAN device(s). Select one, or pair it.";
        _ble.Checked = true;
        UpdateTransportUi();
    }

    private async Task RunSafeAsync(Func<Task> action)
    {
        if (_busy)
            return;
        _busy = true;
        try
        {
            await action();
        }
        catch (Exception ex) when (IsDisposed || _lifetime.IsCancellationRequested)
        {
            _ = ex;
        }
        catch (Exception ex)
        {
            _activity.Text = ex.Message;
            MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _busy = false;
        }
    }

    private static Button ActionButton(string text, int width) => new()
    {
        Text = text,
        Width = width,
        Height = 32,
        AutoSize = false,
        Margin = new Padding(0, 0, 8, 4),
        UseVisualStyleBackColor = true
    };
}
