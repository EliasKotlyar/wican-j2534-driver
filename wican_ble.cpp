/*
 * SPDX-License-Identifier: GPL-3.0-only
 * Copyright (C) 2026 MeatPi Electronics
 *
 * This file is part of the WiCAN J2534 PassThru driver, free software
 * under the GNU General Public License, version 3: see LICENSE.
 * It comes with NO WARRANTY and is used AT YOUR OWN RISK. The warranty
 * and liability terms in DISCLAIMER.txt are part of the licence
 * (additional terms, GPL section 7).
 */

/*
 * Bluetooth LE transport. One worker thread owns every WinRT object and
 * calls init_apartment(multi_threaded) once. PassThruOpen and the write
 * path post a command and wait. Indications copy bytes into a ring and
 * wake wican_ble_read; the callback does not touch any other WinRT
 * object. A dropped link makes the next read return 0, the same as a
 * TCP close.
 */

#define NOMINMAX
#include "wican_ble.h"

#include <windows.h>

#include <stdint.h>
#include <stdio.h>
#include <string.h>

#include <winrt/base.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.Storage.Streams.h>
#include <winrt/Windows.Devices.Bluetooth.h>
#include <winrt/Windows.Devices.Bluetooth.Advertisement.h>
#include <winrt/Windows.Devices.Bluetooth.GenericAttributeProfile.h>

#include <string>

namespace ble {

using namespace winrt::Windows::Devices::Bluetooth;
using namespace winrt::Windows::Devices::Bluetooth::GenericAttributeProfile;
using winrt::Windows::Devices::Bluetooth::Advertisement::BluetoothLEAdvertisementWatcher;
using winrt::Windows::Devices::Bluetooth::Advertisement::BluetoothLEScanningMode;
using winrt::Windows::Devices::Bluetooth::Advertisement::BluetoothLEAdvertisementReceivedEventArgs;
using winrt::Windows::Storage::Streams::DataWriter;

constexpr int BLE_RX_CAP = 256 * 1024;
constexpr int BLE_SCAN_MS = 8000;
constexpr int BLE_CHUNK_MIN = 20;
constexpr int BLE_CHUNK_MAX = 490;

constexpr char ERR_NO_ADDR[] =
    "Bluetooth address is not set (registry BleAddress or WICAN_J2534_BLE)";
constexpr char ERR_BAD_ADDR[] =
    "Bluetooth address must look like AA:BB:CC:DD:EE:FF";
constexpr char ERR_NO_ADV[] =
    "J2534 over Bluetooth is not advertised. Enable j2534_server on the WiCAN and reboot.";
constexpr char ERR_UNPAIRED[] =
    "WiCAN is not paired or not in range. Pair it with the WiCAN J2534 Configurator.";
constexpr char ERR_WORKER[] =
    "BLE transport failed to start its worker thread";

enum {
    CMD_NONE = 0,
    CMD_OPEN,
    CMD_WRITE,
    CMD_CLOSE
};

CRITICAL_SECTION g_rx_cs;
CRITICAL_SECTION g_cmd_cs;
CRITICAL_SECTION g_post_cs;
HANDLE g_rx_ev;          /* manual-reset: bytes are waiting, or the link is dead */
HANDLE g_cmd_ev;         /* auto-reset: the worker has a command */
HANDLE g_done_ev;        /* auto-reset: the command finished */
HANDLE g_init_ev;        /* manual-reset: the worker finished init_apartment */
HANDLE g_worker;
INIT_ONCE g_once = INIT_ONCE_STATIC_INIT;
volatile LONG g_apt_ok;
volatile LONG g_inited;

unsigned char g_rx[BLE_RX_CAP];
int g_rx_r, g_rx_w, g_rx_n;
volatile LONG g_dead = 1;
volatile LONG g_link_up;
volatile LONG g_chunk = BLE_CHUNK_MIN;

BluetoothLEDevice g_device{ nullptr };
GattSession g_session{ nullptr };
GattCharacteristic g_fff5{ nullptr };
GattCharacteristic g_fff6{ nullptr };
winrt::event_token g_tok_rx{};
winrt::event_token g_tok_conn{};
winrt::event_token g_tok_mtu{};

int g_cmd;
int g_cmd_result;
char g_cmd_err[256];
char g_cmd_addr[32];
char g_cmd_name[128];
const unsigned char *g_cmd_wptr;
int g_cmd_wlen;

void set_ble_err(char *err, int err_len, const char *msg)
{
    if (!err || err_len <= 0) return;
    strncpy(err, msg, (size_t)err_len - 1);
    err[err_len - 1] = 0;
}

void rx_kill(void)
{
    /* Set the flag and the event under the same lock the reader holds
     * across its empty-check and ResetEvent. Otherwise a shutdown can
     * clear the wake and leave the read blocked. */
    if (!g_inited || !g_rx_ev) {
        InterlockedExchange(&g_dead, 1);
        return;
    }
    EnterCriticalSection(&g_rx_cs);
    InterlockedExchange(&g_dead, 1);
    SetEvent(g_rx_ev);
    LeaveCriticalSection(&g_rx_cs);
}

void rx_reset(void)
{
    EnterCriticalSection(&g_rx_cs);
    g_rx_r = g_rx_w = g_rx_n = 0;
    InterlockedExchange(&g_dead, 0);
    ResetEvent(g_rx_ev);
    LeaveCriticalSection(&g_rx_cs);
}

void rx_push(const uint8_t *p, int n)
{
    if (n <= 0 || !p) return;
    EnterCriticalSection(&g_rx_cs);
    if (g_dead || n > BLE_RX_CAP - g_rx_n) {
        InterlockedExchange(&g_dead, 1);
        SetEvent(g_rx_ev);
        LeaveCriticalSection(&g_rx_cs);
        return;
    }
    int first = BLE_RX_CAP - g_rx_w;
    if (first > n) first = n;
    memcpy(g_rx + g_rx_w, p, (size_t)first);
    if (n > first) memcpy(g_rx, p + first, (size_t)(n - first));
    g_rx_w = (g_rx_w + n) % BLE_RX_CAP;
    g_rx_n += n;
    SetEvent(g_rx_ev);
    LeaveCriticalSection(&g_rx_cs);
}

/* The indication buffer itself. IBufferByteAccess is that buffer's byte
 * pointer, not a second WinRT object. */
void rx_push_ibuffer(winrt::Windows::Storage::Streams::IBuffer const& buffer)
{
    uint32_t len = 0;
    uint8_t *data = nullptr;
    try {
        len = buffer.Length();
        if (len == 0) return;
        winrt::com_ptr<winrt::impl::IBufferByteAccess> access;
        HRESULT hr = reinterpret_cast<IUnknown *>(winrt::get_abi(buffer))->QueryInterface(
            winrt::guid_of<winrt::impl::IBufferByteAccess>(), access.put_void());
        if (hr < 0 || !access) return;
        if (access->Buffer(&data) < 0 || !data) return;
    } catch (...) {
        return;
    }
    rx_push(data, (int)len);
}

LONG chunk_from_pdu(uint16_t pdu)
{
    int att = (int)pdu - 3;
    if (att < BLE_CHUNK_MIN) att = BLE_CHUNK_MIN;
    if (att > BLE_CHUNK_MAX) att = BLE_CHUNK_MAX;
    return (LONG)att;
}

int gatt_down(GattCommunicationStatus st)
{
    return st == GattCommunicationStatus::Unreachable
        || st == GattCommunicationStatus::AccessDenied;
}

void release_link(void)
{
    InterlockedExchange(&g_link_up, 0);
    try {
        if (g_fff5 && g_tok_rx.value) {
            g_fff5.ValueChanged(g_tok_rx);
            g_tok_rx = {};
        }
        if (g_device && g_tok_conn.value) {
            g_device.ConnectionStatusChanged(g_tok_conn);
            g_tok_conn = {};
        }
        if (g_session && g_tok_mtu.value) {
            g_session.MaxPduSizeChanged(g_tok_mtu);
            g_tok_mtu = {};
        }
    } catch (...) {
    }
    g_fff5 = nullptr;
    g_fff6 = nullptr;
    g_session = nullptr;
    g_device = nullptr;
}

/* AA:BB:CC:DD:EE:FF or dashes. The first octet is the high byte of the
 * Windows 48-bit BluetoothAddress. */
int parse_ble_address(const char *s, uint64_t *out)
{
    unsigned v[6];
    char sep[5];
    if (!s || !s[0] || strlen(s) != 17) return 0;
    if (sscanf(s, "%2x%c%2x%c%2x%c%2x%c%2x%c%2x",
               &v[0], &sep[0], &v[1], &sep[1], &v[2], &sep[2],
               &v[3], &sep[3], &v[4], &sep[4], &v[5]) != 11)
        return 0;
    if (sep[0] != ':' && sep[0] != '-') return 0;
    for (int i = 1; i < 5; i++) if (sep[i] != sep[0]) return 0;
    for (int i = 0; i < 6; i++) if (v[i] > 0xFF) return 0;
    *out = ((uint64_t)v[0] << 40) | ((uint64_t)v[1] << 32) | ((uint64_t)v[2] << 24) |
           ((uint64_t)v[3] << 16) | ((uint64_t)v[4] << 8) | (uint64_t)v[5];
    return 1;
}

int scan_for_name(const char *name, uint64_t *out, char *err, int err_len)
{
    int nw = MultiByteToWideChar(CP_UTF8, 0, name, -1, NULL, 0);
    if (nw <= 1) {
        set_ble_err(err, err_len, ERR_UNPAIRED);
        return 0;
    }
    std::wstring want((size_t)nw - 1, L'\0');
    MultiByteToWideChar(CP_UTF8, 0, name, -1, &want[0], nw);

    struct hit_t {
        CRITICAL_SECTION cs;
        HANDLE ev;
        uint64_t addr;
        int got;
    } hit;
    InitializeCriticalSection(&hit.cs);
    hit.ev = CreateEventA(NULL, TRUE, FALSE, NULL);
    hit.addr = 0;
    hit.got = 0;
    if (!hit.ev) {
        DeleteCriticalSection(&hit.cs);
        set_ble_err(err, err_len, ERR_UNPAIRED);
        return 0;
    }

    BluetoothLEAdvertisementWatcher watcher;
    watcher.ScanningMode(BluetoothLEScanningMode::Active);
    auto token = watcher.Received([&hit, &want](auto const&,
            BluetoothLEAdvertisementReceivedEventArgs const& args) {
        try {
            auto local = args.Advertisement().LocalName();
            if (local.empty()) return;
            if (_wcsicmp(local.c_str(), want.c_str()) != 0) return;
            EnterCriticalSection(&hit.cs);
            if (!hit.got) {
                hit.addr = args.BluetoothAddress();
                hit.got = 1;
                SetEvent(hit.ev);
            }
            LeaveCriticalSection(&hit.cs);
        } catch (...) {
        }
    });

    int started = 0;
    try {
        watcher.Start();
        started = 1;
        WaitForSingleObject(hit.ev, BLE_SCAN_MS);
    } catch (...) {
    }
    if (started) {
        try { watcher.Stop(); } catch (...) {}
    }
    try { watcher.Received(token); } catch (...) {}
    int ok = 0;

    EnterCriticalSection(&hit.cs);
    if (hit.got) { *out = hit.addr; ok = 1; }
    LeaveCriticalSection(&hit.cs);
    CloseHandle(hit.ev);
    DeleteCriticalSection(&hit.cs);
    if (!ok) set_ble_err(err, err_len, ERR_UNPAIRED);
    return ok;
}

int do_open(const char *address, const char *name, char *err, int err_len)
{
    err[0] = 0;
    release_link();
    rx_kill();

    uint64_t addr = 0;
    if (address && address[0]) {
        if (!parse_ble_address(address, &addr)) {
            set_ble_err(err, err_len, ERR_BAD_ADDR);
            return 0;
        }
    } else if (!name || !name[0]) {
        set_ble_err(err, err_len, ERR_NO_ADDR);
        return 0;
    } else if (!scan_for_name(name, &addr, err, err_len)) {
        return 0;
    }

    g_device = BluetoothLEDevice::FromBluetoothAddressAsync(addr).get();
    if (!g_device) {
        set_ble_err(err, err_len, ERR_UNPAIRED);
        return 0;
    }

    g_session = GattSession::FromDeviceIdAsync(g_device.BluetoothDeviceId()).get();
    if (!g_session) {
        set_ble_err(err, err_len, ERR_UNPAIRED);
        release_link();
        return 0;
    }
    g_session.MaintainConnection(true);

    auto svc_uuid = BluetoothUuidHelper::FromShortId(0xFFF0);
    auto rx_uuid = BluetoothUuidHelper::FromShortId(0xFFF5);
    auto tx_uuid = BluetoothUuidHelper::FromShortId(0xFFF6);

    auto svc_res = g_device.GetGattServicesForUuidAsync(
        svc_uuid, BluetoothCacheMode::Uncached).get();
    /* Success and an empty list: the link is up, the J2534 service is not.
     * Anything else: not paired, or not in range. */
    if (svc_res.Status() != GattCommunicationStatus::Success || svc_res.Services().Size() == 0) {
        set_ble_err(err, err_len,
                    svc_res.Status() == GattCommunicationStatus::Success ? ERR_NO_ADV : ERR_UNPAIRED);
        release_link();
        return 0;
    }
    auto service = svc_res.Services().GetAt(0);

    auto rx_res = service.GetCharacteristicsForUuidAsync(
        rx_uuid, BluetoothCacheMode::Uncached).get();
    if (rx_res.Status() != GattCommunicationStatus::Success || rx_res.Characteristics().Size() == 0) {
        /* A missing FFF5 is its own error. Unreachable is the link. */
        set_ble_err(err, err_len, gatt_down(rx_res.Status()) ? ERR_UNPAIRED : ERR_NO_ADV);
        release_link();
        return 0;
    }
    g_fff5 = rx_res.Characteristics().GetAt(0);

    auto tx_res = service.GetCharacteristicsForUuidAsync(
        tx_uuid, BluetoothCacheMode::Uncached).get();
    if (tx_res.Status() != GattCommunicationStatus::Success || tx_res.Characteristics().Size() == 0) {
        if (gatt_down(tx_res.Status()))
            set_ble_err(err, err_len, ERR_UNPAIRED);
        else
            set_ble_err(err, err_len, ERR_NO_ADV);
        release_link();
        return 0;
    }
    g_fff6 = tx_res.Characteristics().GetAt(0);

    uint16_t pdu = 23;
    try { pdu = g_session.MaxPduSize(); } catch (...) { pdu = 23; }
    InterlockedExchange(&g_chunk, chunk_from_pdu(pdu));
    if (pdu == 23) {
        g_tok_mtu = g_session.MaxPduSizeChanged([](GattSession const& sender, winrt::Windows::Foundation::IInspectable const&) {
            try {
                InterlockedExchange(&g_chunk, chunk_from_pdu(sender.MaxPduSize()));
            } catch (...) {
            }
        });
    }

    rx_reset();
    g_tok_rx = g_fff5.ValueChanged([](GattCharacteristic const&, GattValueChangedEventArgs const& args) {
        rx_push_ibuffer(args.CharacteristicValue());
    });

    auto cst = g_fff5.WriteClientCharacteristicConfigurationDescriptorAsync(
        GattClientCharacteristicConfigurationDescriptorValue::Indicate).get();
    if (cst != GattCommunicationStatus::Success) {
        set_ble_err(err, err_len, gatt_down(cst) ? ERR_UNPAIRED : ERR_NO_ADV);
        release_link();
        rx_kill();
        return 0;
    }

    /* Register the drop callback before publishing the link, then look
     * once more. A disconnect that lands in between still takes rx_kill,
     * which sets the dead flag and the wake under the same lock the
     * reader holds across its empty-check and ResetEvent. */
    InterlockedExchange(&g_link_up, 1);
    g_tok_conn = g_device.ConnectionStatusChanged([](BluetoothLEDevice const& sender, winrt::Windows::Foundation::IInspectable const&) {
        try {
            if (!InterlockedCompareExchange(&g_link_up, 0, 0)) return;
            if (sender.ConnectionStatus() == BluetoothConnectionStatus::Disconnected)
                rx_kill();
        } catch (...) {
        }
    });
    if (g_device.ConnectionStatus() == BluetoothConnectionStatus::Disconnected) {
        set_ble_err(err, err_len, ERR_UNPAIRED);
        release_link();
        rx_kill();
        return 0;
    }
    return 1;
}

int do_write(void)
{
    const unsigned char *b = g_cmd_wptr;
    int n = g_cmd_wlen;
    if (n < 0) return 0;
    if (n == 0) return 1;
    if (!g_fff6 || InterlockedCompareExchange(&g_dead, 0, 0)) return 0;
    int off = 0;
    while (off < n) {
        if (InterlockedCompareExchange(&g_dead, 0, 0)) return 0;
        int chunk = (int)InterlockedCompareExchange(&g_chunk, 0, 0);
        if (chunk < BLE_CHUNK_MIN) chunk = BLE_CHUNK_MIN;
        if (chunk > BLE_CHUNK_MAX) chunk = BLE_CHUNK_MAX;
        int take = n - off;
        if (take > chunk) take = chunk;
        DataWriter writer;
        winrt::array_view<uint8_t const> view(
            reinterpret_cast<uint8_t const *>(b + off), (uint32_t)take);
        writer.WriteBytes(view);
        auto st = g_fff6.WriteValueAsync(writer.DetachBuffer(), GattWriteOption::WriteWithResponse).get();
        if (st != GattCommunicationStatus::Success) {
            rx_kill();
            return 0;
        }
        off += take;
    }
    return 1;
}

DWORD WINAPI ble_worker(LPVOID)
{
    int apt = 0;
    try {
        winrt::init_apartment(winrt::apartment_type::multi_threaded);
        apt = 1;
    } catch (...) {
        apt = 0;
    }
    InterlockedExchange(&g_apt_ok, apt);
    SetEvent(g_init_ev);
    if (!apt) return 0;

    for (;;) {
        WaitForSingleObject(g_cmd_ev, INFINITE);
        EnterCriticalSection(&g_cmd_cs);
        int cmd = g_cmd;
        LeaveCriticalSection(&g_cmd_cs);
        if (cmd == CMD_NONE) continue;

        char addr[32], name[128], err[256];
        const unsigned char *wptr;
        int wlen;
        EnterCriticalSection(&g_cmd_cs);
        strncpy(addr, g_cmd_addr, sizeof(addr) - 1);
        addr[sizeof(addr) - 1] = 0;
        strncpy(name, g_cmd_name, sizeof(name) - 1);
        name[sizeof(name) - 1] = 0;
        wptr = g_cmd_wptr;
        wlen = g_cmd_wlen;
        LeaveCriticalSection(&g_cmd_cs);

        err[0] = 0;
        int result = 0;
        try {
            if (cmd == CMD_OPEN) result = do_open(addr, name, err, (int)sizeof(err));
            else if (cmd == CMD_WRITE) {
                g_cmd_wptr = wptr;
                g_cmd_wlen = wlen;
                result = do_write();
            } else if (cmd == CMD_CLOSE) { release_link(); rx_kill(); result = 1; }
        } catch (winrt::hresult_error const&) {
            if (cmd == CMD_OPEN) {
                if (!err[0]) set_ble_err(err, (int)sizeof(err), ERR_UNPAIRED);
                release_link();
                rx_kill();
            } else if (cmd == CMD_WRITE) {
                rx_kill();
            }
            result = 0;
        } catch (...) {
            if (cmd == CMD_OPEN) {
                if (!err[0]) set_ble_err(err, (int)sizeof(err), ERR_UNPAIRED);
                release_link();
                rx_kill();
            } else if (cmd == CMD_WRITE) {
                rx_kill();
            }
            result = 0;
        }

        EnterCriticalSection(&g_cmd_cs);
        g_cmd_result = result;
        strncpy(g_cmd_err, err, sizeof(g_cmd_err) - 1);
        g_cmd_err[sizeof(g_cmd_err) - 1] = 0;
        g_cmd = CMD_NONE;
        LeaveCriticalSection(&g_cmd_cs);
        SetEvent(g_done_ev);
    }
}

BOOL CALLBACK once_init(PINIT_ONCE, PVOID, PVOID *)
{
    InitializeCriticalSection(&g_rx_cs);
    InitializeCriticalSection(&g_cmd_cs);
    InitializeCriticalSection(&g_post_cs);
    g_rx_ev = CreateEventA(NULL, TRUE, FALSE, NULL);
    g_cmd_ev = CreateEventA(NULL, FALSE, FALSE, NULL);
    g_done_ev = CreateEventA(NULL, FALSE, FALSE, NULL);
    g_init_ev = CreateEventA(NULL, TRUE, FALSE, NULL);
    /* Critical sections are live. Returning FALSE would make InitOnce
     * call this again and initialize them twice. */
    g_worker = (g_rx_ev && g_cmd_ev && g_done_ev && g_init_ev)
        ? CreateThread(NULL, 0, ble_worker, NULL, 0, NULL) : NULL;
    if (g_worker) WaitForSingleObject(g_init_ev, 5000);
    InterlockedExchange(&g_inited, 1);
    return TRUE;
}

int ensure_worker(char *err, int err_len)
{
    if (!InitOnceExecuteOnce(&g_once, once_init, NULL, NULL)) {
        set_ble_err(err, err_len, ERR_WORKER);
        return 0;
    }
    if (!g_apt_ok) {
        set_ble_err(err, err_len, ERR_WORKER);
        return 0;
    }
    return 1;
}

/* g_post_cs is held by the caller for the whole command, so the inputs
 * the worker snapshots cannot change under it. */
int submit(int cmd, char *err, int err_len)
{
    EnterCriticalSection(&g_cmd_cs);
    g_cmd_err[0] = 0;
    g_cmd_result = 0;
    g_cmd = cmd;
    LeaveCriticalSection(&g_cmd_cs);
    ResetEvent(g_done_ev);
    SetEvent(g_cmd_ev);
    WaitForSingleObject(g_done_ev, INFINITE);
    EnterCriticalSection(&g_cmd_cs);
    int result = g_cmd_result;
    if (err && err_len > 0) {
        strncpy(err, g_cmd_err, (size_t)err_len - 1);
        err[err_len - 1] = 0;
    }
    LeaveCriticalSection(&g_cmd_cs);
    return result;
}

extern "C" int wican_ble_open(const char *address, const char *name, char *err, int err_len)
{
    if (err && err_len > 0) err[0] = 0;
    if (!ensure_worker(err, err_len)) return 0;
    EnterCriticalSection(&g_post_cs);
    strncpy(g_cmd_addr, address ? address : "", sizeof(g_cmd_addr) - 1);
    g_cmd_addr[sizeof(g_cmd_addr) - 1] = 0;
    strncpy(g_cmd_name, name ? name : "", sizeof(g_cmd_name) - 1);
    g_cmd_name[sizeof(g_cmd_name) - 1] = 0;
    int result = submit(CMD_OPEN, err, err_len);
    LeaveCriticalSection(&g_post_cs);
    return result;
}

extern "C" void wican_ble_shutdown(void)
{
    rx_kill();
}

extern "C" void wican_ble_close(void)
{
    if (!g_inited || !g_apt_ok) return;
    EnterCriticalSection(&g_post_cs);
    submit(CMD_CLOSE, NULL, 0);
    LeaveCriticalSection(&g_post_cs);
}

extern "C" int wican_ble_read(unsigned char *b, int n)
{
    if (n <= 0) return 1;
    if (!b || !g_inited || !g_rx_ev) return 0;
    int got = 0;
    while (got < n) {
        EnterCriticalSection(&g_rx_cs);
        if (g_rx_n > 0) {
            int take = n - got;
            if (take > g_rx_n) take = g_rx_n;
            int first = BLE_RX_CAP - g_rx_r;
            if (first > take) first = take;
            memcpy(b + got, g_rx + g_rx_r, (size_t)first);
            if (take > first) memcpy(b + got + first, g_rx, (size_t)(take - first));
            g_rx_r = (g_rx_r + take) % BLE_RX_CAP;
            g_rx_n -= take;
            got += take;
            if (g_rx_n == 0 && !g_dead) ResetEvent(g_rx_ev);
            LeaveCriticalSection(&g_rx_cs);
            continue;
        }
        if (g_dead) {
            LeaveCriticalSection(&g_rx_cs);
            return 0;
        }
        ResetEvent(g_rx_ev);
        LeaveCriticalSection(&g_rx_cs);
        WaitForSingleObject(g_rx_ev, INFINITE);
    }
    return 1;
}

extern "C" int wican_ble_write(const unsigned char *b, int n)
{
    if (n < 0) return 0;
    if (n == 0) return 1;
    if (!b || !g_inited || !g_apt_ok) return 0;
    if (InterlockedCompareExchange(&g_dead, 0, 0)) return 0;
    EnterCriticalSection(&g_post_cs);
    g_cmd_wptr = b;
    g_cmd_wlen = n;
    int result = submit(CMD_WRITE, NULL, 0);
    LeaveCriticalSection(&g_post_cs);
    return result;
}

} /* namespace ble */
