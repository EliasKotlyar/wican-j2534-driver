// SPDX-License-Identifier: GPL-3.0-only

namespace WicanJ2534Configurator;

internal sealed class PairingForm : Form
{
    private readonly TextBox _passkey = new()
    {
        Width = 140,
        PlaceholderText = "Optional 6-digit PIN"
    };
    private readonly ListBox _scanList = new() { Width = 460, Height = 180 };
    private readonly NumericUpDown _scanSeconds = new()
    {
        Minimum = 2,
        Maximum = 30,
        Value = 5,
        Width = 60,
        Height = 32
    };
    private readonly Label _status = new()
    {
        AutoSize = true,
        MaximumSize = new Size(480, 0)
    };
    private readonly List<BleDevice> _devices = [];
    private readonly CancellationTokenSource _lifetime = new();
    private bool _busy;

    public string? PairedAddress { get; private set; }
    public string? PairedName { get; private set; }

    public PairingForm()
    {
        Text = "Pair WiCAN";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(520, 400);
        Font = new Font("Segoe UI", 9F);
        ShowInTaskbar = false;

        var scan = ActionButton("Scan", 100);
        scan.Click += async (_, _) => await RunSafeAsync(ScanBle);

        var pair = ActionButton("Pair selected", 120);
        pair.Click += async (_, _) => await RunSafeAsync(PairSelected);

        var close = ActionButton("Close", 90);
        close.DialogResult = DialogResult.Cancel;
        CancelButton = close;

        var scanRow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Padding = new Padding(0, 4, 0, 8)
        };
        scanRow.Controls.Add(scan);
        scanRow.Controls.Add(new Label { Text = "Seconds", AutoSize = true, Padding = new Padding(8, 8, 0, 0) });
        scanRow.Controls.Add(_scanSeconds);

        var pinRow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            AutoSize = true,
            WrapContents = false
        };
        pinRow.Controls.Add(new Label { Text = "Passkey", AutoSize = true, Padding = new Padding(0, 6, 8, 0) });
        pinRow.Controls.Add(_passkey);

        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Padding = new Padding(0, 4, 0, 8)
        };
        buttons.Controls.Add(pair);
        buttons.Controls.Add(close);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            Padding = new Padding(16)
        };
        layout.Controls.Add(new Label
        {
            Text = "Scan for a WiCAN, then pair it with Windows. The J2534 driver uses the paired device. A passkey is optional and is only sent if Windows asks for one.",
            AutoSize = true,
            MaximumSize = new Size(480, 0)
        });
        layout.Controls.Add(scanRow);
        layout.Controls.Add(_scanList);
        layout.Controls.Add(pinRow);
        layout.Controls.Add(buttons);
        layout.Controls.Add(_status);
        Controls.Add(layout);

        _status.Text = "Ready.";
        Shown += async (_, _) => await RunSafeAsync(ScanBle);
        FormClosed += (_, _) => _lifetime.Cancel();
    }

    private async Task ScanBle()
    {
        _status.Text = "Scanning for WiCAN Bluetooth devices...";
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

        _status.Text = devices.Count == 0
            ? "No WiCAN Bluetooth devices found. Prepare the WiCAN for Bluetooth, wait for the reboot, then scan again."
            : $"Found {devices.Count} device(s). Select one and click Pair selected.";
        if (_scanList.Items.Count > 0)
            _scanList.SelectedIndex = 0;
    }

    private async Task PairSelected()
    {
        if (_scanList.SelectedIndex is < 0 || _scanList.SelectedIndex >= _devices.Count)
            throw new InvalidOperationException("Select a device from the scan list.");

        BleDevice device = _devices[_scanList.SelectedIndex];
        string? passkey = string.IsNullOrWhiteSpace(_passkey.Text) ? null : _passkey.Text.Trim();
        _status.Text = $"Pairing {device.Name} ({device.Address})...";
        await BleDiscovery.PairAsync(device.BluetoothAddress, passkey, _lifetime.Token);
        if (IsDisposed)
            return;

        PairedAddress = device.Address;
        PairedName = device.Name;
        _status.Text = $"Paired {device.Name} ({device.Address}).";
        MessageBox.Show(this, $"Paired {device.Name}. Click Save settings in the main window to record it.", Text,
            MessageBoxButtons.OK, MessageBoxIcon.Information);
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
            _status.Text = ex.Message;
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
