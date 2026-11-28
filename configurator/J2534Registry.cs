// SPDX-License-Identifier: GPL-3.0-only

using System.Security;
using Microsoft.Win32;

namespace WicanJ2534Configurator;

internal sealed class DriverRegistration
{
    public bool View32Ok { get; init; }
    public string? Library32 { get; init; }
    public bool View64Present { get; init; }
    public bool View64Ok { get; init; }
    public string? Library64 { get; init; }

    public bool IsRegistered => View32Ok && (!View64Present || View64Ok);
}

internal sealed class J2534Settings
{
    public string Transport { get; init; } = "";
    public string Host { get; init; } = J2534Registry.DefaultHost;
    public int Port { get; init; } = J2534Registry.DefaultPort;
    public string? BleAddress { get; init; }
    public string? BleName { get; init; }
    public DriverRegistration Registration { get; init; } = new();
}

internal static class J2534Registry
{
    public const string DefaultHost = "192.168.80.1";
    public const int DefaultPort = 6809;
    public const string DriverLogPath = @"C:\Users\Public\Documents\WiCAN\wican_j2534.log";
    public const string OfficialDll = "wican_j2534.dll";

    private const string ConfigKey = @"SOFTWARE\WiCAN\J2534";
    private const string PassThruKey = @"SOFTWARE\PassThruSupport.04.04\WiCAN";

    public static J2534Settings Read()
    {
        string transport = "";
        string host = "";
        int port = 0;
        string? bleAddress = null;
        string? bleName = null;

        try
        {
            using RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
            using RegistryKey? key = root.OpenSubKey(ConfigKey, writable: false);
            if (key != null)
            {
                transport = (key.GetValue("Transport") as string ?? "").Trim();
                host = (key.GetValue("Host") as string ?? "").Trim();
                port = ReadPort(key.GetValue("Port"));
                bleAddress = BlankToNull(key.GetValue("BleAddress") as string);
                bleName = BlankToNull(key.GetValue("BleName") as string);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            throw new InvalidOperationException(
                "Could not read HKLM\\SOFTWARE\\WiCAN\\J2534 (32-bit view): " + ex.Message, ex);
        }

        return new J2534Settings
        {
            Transport = transport,
            Host = string.IsNullOrWhiteSpace(host) ? DefaultHost : host,
            Port = port is >= 1 and <= 65535 ? port : DefaultPort,
            BleAddress = bleAddress,
            BleName = bleName,
            Registration = ReadRegistration()
        };
    }

    public static void SaveWifi(string host, int port)
    {
        string trimmed = RequireHost(host);
        if (port is < 1 or > 65535)
            throw new InvalidOperationException("Port must be between 1 and 65535.");

        WriteBoth(key =>
        {
            key.SetValue("Transport", "tcp", RegistryValueKind.String);
            key.SetValue("Host", trimmed, RegistryValueKind.String);
            key.SetValue("Port", port, RegistryValueKind.DWord);
        });
    }

    public static void SaveBluetooth(string address, string? name)
    {
        if (!BleDiscovery.TryNormalizeAddress(address, out string normalized))
            throw new InvalidOperationException("Enter a Bluetooth address as AA:BB:CC:DD:EE:FF.");

        string? trimmedName = BlankToNull(name);
        WriteBoth(key =>
        {
            key.SetValue("Transport", "ble", RegistryValueKind.String);
            key.SetValue("BleAddress", normalized, RegistryValueKind.String);
            if (trimmedName == null)
                key.DeleteValue("BleName", throwOnMissingValue: false);
            else
                key.SetValue("BleName", trimmedName, RegistryValueKind.String);
        });
    }

    public static string RequireHost(string host)
    {
        string trimmed = host.Trim();
        if (trimmed.Length == 0 || trimmed.IndexOfAny([' ', '/', '\\', '?', '#']) >= 0 || trimmed.Contains(':'))
            throw new InvalidOperationException("Enter an IP address or host name.");
        return trimmed;
    }

    public static string DescribeRegistration(DriverRegistration registration)
    {
        if (registration.IsRegistered)
            return "PassThruSupport.04.04\\WiCAN FunctionLibrary points at wican_j2534.dll.";

        string bit32 = string.IsNullOrWhiteSpace(registration.Library32) ? "not set" : registration.Library32;
        string bit64 = !registration.View64Present
            ? "view not present"
            : (string.IsNullOrWhiteSpace(registration.Library64) ? "not set" : registration.Library64!);
        return "The official installer has not registered the driver yet."
            + Environment.NewLine
            + $"32-bit FunctionLibrary: {bit32}"
            + Environment.NewLine
            + $"64-bit FunctionLibrary: {bit64}";
    }

    private static DriverRegistration ReadRegistration()
    {
        string? library32 = ReadLibrary(RegistryView.Registry32);
        bool view64Present = false;
        string? library64 = null;
        if (Environment.Is64BitOperatingSystem)
        {
            try
            {
                library64 = ReadLibrary(RegistryView.Registry64);
                view64Present = true;
            }
            catch (Exception ex) when (ex is PlatformNotSupportedException or ArgumentException or NotSupportedException)
            {
                view64Present = false;
            }
        }

        return new DriverRegistration
        {
            Library32 = library32,
            View32Ok = IsOfficialDll(library32),
            View64Present = view64Present,
            Library64 = library64,
            View64Ok = IsOfficialDll(library64)
        };
    }

    private static string? ReadLibrary(RegistryView view)
    {
        using RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
        using RegistryKey? key = root.OpenSubKey(PassThruKey, writable: false);
        return BlankToNull(key?.GetValue("FunctionLibrary") as string);
    }

    private static void WriteBoth(Action<RegistryKey> write)
    {
        try
        {
            WriteView(RegistryView.Registry32, write);
            try
            {
                WriteView(RegistryView.Registry64, write);
            }
            catch (Exception ex) when (!Environment.Is64BitOperatingSystem
                                       || ex is PlatformNotSupportedException or ArgumentException or NotSupportedException)
            {
                // A 32-bit OS has only the default registry view. The 32-bit DLL reads that view.
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new InvalidOperationException(
                "Saving settings needs administrator rights (HKLM\\SOFTWARE\\WiCAN\\J2534).", ex);
        }
    }

    private static void WriteView(RegistryView view, Action<RegistryKey> write)
    {
        using RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
        using RegistryKey key = root.CreateSubKey(ConfigKey, writable: true)
            ?? throw new InvalidOperationException("Could not open HKLM\\SOFTWARE\\WiCAN\\J2534.");
        write(key);
    }

    private static int ReadPort(object? value)
    {
        return value switch
        {
            int port => port,
            long port => (int)port,
            _ => 0
        };
    }

    private static bool IsOfficialDll(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        string file = Path.GetFileName(path.Trim().Trim('"'));
        return file.Equals(OfficialDll, StringComparison.OrdinalIgnoreCase);
    }

    private static string? BlankToNull(string? text)
    {
        string trimmed = (text ?? "").Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }
}
