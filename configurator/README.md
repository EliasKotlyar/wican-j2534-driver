# WiCAN J2534 Configurator

GPL-3.0-only, the same licence as the rest of this repository (`../LICENSE`).

This tool records how the official `wican_j2534.dll` reaches the WiCAN. It does not copy the DLL, it does not register a PassThru device, and it does not write a channel URL. The Inno Setup installer does the registration.

## Build

The .NET 9 SDK is required.

```
dotnet build wican-j2534-configurator.csproj
```

`build.ps1` publishes a framework-dependent single-file executable for win-x64 into `dist\`. `Microsoft.Windows.SDK.NET.dll` and `WinRT.Runtime.dll` stay beside the exe. The manifest requests administrator because the program writes HKLM.

## Registry

`HKLM\SOFTWARE\WiCAN\J2534` is written in both the 32-bit and 64-bit views (the 32-bit DLL reads the 32-bit view). On a 32-bit OS the missing 64-bit view is skipped.

- `Transport` (REG_SZ): `tcp` or `ble`. A `serial` value is left unchanged until Save settings.
- `Host` (REG_SZ) and `Port` (REG_DWORD): Wi-Fi. Empty values are shown as `192.168.80.1` and `6809`.
- `BleAddress` (REG_SZ): paired device, `AA:BB:CC:DD:EE:FF`.
- `BleName` (REG_SZ): optional advertised name.

Prepare WiCAN for Bluetooth uses the Wi-Fi address over HTTP. It GETs each settings object, sets `j2534_server.enabled` and `ble_manager.enabled` / `security_request`, drops the injected `degraded` and `pending_reboot` keys, PUTs the object back, then POSTs `/api/settings/submit`. The device reboots. FFF5 and FFF6 appear only after that reboot.

The driver log is `C:\Users\Public\Documents\WiCAN\wican_j2534.log`.
