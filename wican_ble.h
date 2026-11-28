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
 * wican_ble.h: Bluetooth LE as a reliable byte stream for the existing
 * J2534 wire protocol (wican_wire.h). FFF6 is PC to device (write),
 * FFF5 is device to PC (indicate). Each ATT payload is a slice of that
 * stream, not a frame. The DLL does not pair.
 *
 * Every WinRT call runs on one worker thread (wican_ble.cpp). The host
 * that loaded this DLL may be an STA, and WinRT .get() on that thread
 * can deadlock. wican_ble_read waits on a buffer the indication callback
 * fills; it does not touch WinRT.
 */
#ifndef WICAN_BLE_H
#define WICAN_BLE_H

#ifdef __cplusplus
extern "C" {
#endif

/* 1 on success. On failure err receives a sentence (may be empty). */
int wican_ble_open(const char *address, const char *name, char *err, int err_len);

/* The link is dead. Wakes a blocked wican_ble_read. Call this before
 * waiting for the reader thread. */
void wican_ble_shutdown(void);

/* Drops the WinRT objects. Call after the reader has stopped. */
void wican_ble_close(void);

/* Blocks until n bytes are in hand, or the link dies. 1 ok, 0 fail. */
int wican_ble_read(unsigned char *b, int n);

/* Writes the whole buffer, chunked. 1 ok, 0 fail. */
int wican_ble_write(const unsigned char *b, int n);

#ifdef __cplusplus
}
#endif

#endif /* WICAN_BLE_H */
