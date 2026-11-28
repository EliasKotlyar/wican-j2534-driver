// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Enumeration;

namespace WicanJ2534Configurator;

internal sealed record BleDevice(string Address, string Name, ulong BluetoothAddress);

internal static class BleDiscovery
{
    public static async Task<IReadOnlyList<BleDevice>> ScanAsync(TimeSpan timeout, CancellationToken token)
    {
        var found = new Dictionary<ulong, BleDevice>();
        var watcher = new BluetoothLEAdvertisementWatcher
        {
            ScanningMode = BluetoothLEScanningMode.Active
        };

        watcher.Received += (_, args) =>
        {
            string name = args.Advertisement.LocalName ?? "";
            if (!IsWicanName(name))
                return;

            string address = FormatAddress(args.BluetoothAddress);
            lock (found)
            {
                found[args.BluetoothAddress] = new BleDevice(address, name, args.BluetoothAddress);
            }
        };

        watcher.Start();
        try
        {
            await Task.Delay(timeout, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // return what we have
        }
        finally
        {
            watcher.Stop();
        }

        lock (found)
        {
            return found.Values
                .OrderBy(d => d.Name)
                .ThenBy(d => d.Address)
                .ToList();
        }
    }

    public static async Task PairAsync(ulong bluetoothAddress, string? passkey, CancellationToken token)
    {
        BluetoothLEDevice device = await BluetoothLEDevice.FromBluetoothAddressAsync(bluetoothAddress)
            ?? throw new InvalidOperationException("Failed to open the BLE device for pairing.");

        using (device)
        {
            DeviceInformation info = device.DeviceInformation
                ?? throw new InvalidOperationException("BLE device information is unavailable.");
            if (info.Pairing.IsPaired)
                return;
            if (!info.Pairing.CanPair)
                throw new InvalidOperationException("Windows reports that this adapter cannot be paired.");

            DeviceInformationCustomPairing custom = info.Pairing.Custom;
            void OnRequested(DeviceInformationCustomPairing sender, DevicePairingRequestedEventArgs args)
            {
                if (!string.IsNullOrWhiteSpace(passkey))
                    args.Accept(passkey);
                else
                    args.Accept();
            }

            custom.PairingRequested += OnRequested;
            try
            {
                token.ThrowIfCancellationRequested();
                DevicePairingResult result = await custom.PairAsync(
                    DevicePairingKinds.ConfirmOnly | DevicePairingKinds.ProvidePin | DevicePairingKinds.DisplayPin,
                    DevicePairingProtectionLevel.EncryptionAndAuthentication);
                if (result.Status is not DevicePairingResultStatus.Paired
                    and not DevicePairingResultStatus.AlreadyPaired)
                {
                    throw new InvalidOperationException($"BLE pairing failed: {result.Status}.");
                }
            }
            finally
            {
                custom.PairingRequested -= OnRequested;
            }
        }
    }

    public static bool IsWicanName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;
        string lower = name.Trim().ToLowerInvariant();
        return lower.StartsWith("wic_", StringComparison.Ordinal) ||
               lower.StartsWith("wican", StringComparison.Ordinal);
    }

    public static string FormatAddress(ulong address)
    {
        var bytes = new byte[6];
        for (int i = 5; i >= 0; i--)
        {
            bytes[i] = (byte)(address & 0xFF);
            address >>= 8;
        }

        return string.Join(':', bytes.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));
    }

    public static ulong ParseAddress(string text)
    {
        string[] parts = text.Split([':', '-'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 6)
            throw new FormatException($"Invalid BLE address: {text}");

        ulong value = 0;
        foreach (string part in parts)
        {
            if (!byte.TryParse(part, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
                throw new FormatException($"Invalid BLE address: {text}");
            value = (value << 8) | b;
        }

        return value;
    }

    public static bool TryNormalizeAddress(string text, out string normalized)
    {
        try
        {
            normalized = FormatAddress(ParseAddress(text));
            return true;
        }
        catch (FormatException)
        {
            normalized = "";
            return false;
        }
    }
}
