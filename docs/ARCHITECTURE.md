# AirBridge LAN: architecture notes

## Processes

One executable, two roles:

| Role | Command line | Purpose |
|---|---|---|
| UI | `AirBridge.exe` | The WinUI app. Single instance (`Global\AirBridgeLAN.SingleInstance` mutex). |
| Watchdog | `AirBridge.exe --watchdog <pid>` | Headless. Started when Transfer Mode is activated; waits for the UI process to exit and, if Transfer Mode is still applied, reverts it. Killed by the UI only after a clean revert. |

Both are elevated (`requireAdministrator`).

## Recovery file

`%ProgramData%\AirBridgeLAN\recovery.json` (directory ACL: Administrators + SYSTEM).

| Phase | Meaning |
|---|---|
| `Applying` | Written before the first change. A crash here is rolled back at the next start. |
| `Active` | All changes applied. |
| `RevertFailed` | A revert finished only partly; retried at the next start; the UI shows the failure. |

The file is removed only after a fully successful revert. It contains the adapter snapshot (DHCP/static, addresses, gateway, DNS, category), the names of the firewall rules that were created, `OwnerPid` and the owner's process start time. A cross-process file lock (`netstate.lock`) serialises the UI and watchdog so they never apply and revert at the same time.

## Revert ordering

Firewall rules, then IP configuration (DHCP, or the original static address, gateway and DNS), then network category. Firewall first so the machine is never left more exposed than the user started, even if a later step fails. Each step is attempted even if an earlier one fails, and failures are recorded.

## Static IP policy

A static address is assigned only if the adapter has no real DHCP lease and no existing static address, or the user enabled "always use a dedicated transfer address". The subnet is the first of 192.168.137, 192.168.173, 10.137.137, 172.28.137, 192.168.211 that does not overlap another NIC. The host part (10..249) is derived from the device id, then probed with ARP and checked against the DAD state; on a conflict another host number is tried.

## Discovery (UDP, default 45601)

Every 2 s, on each Up IPv4 interface, a JSON announcement (magic `ABLAN1`) is sent to the directed broadcast, `255.255.255.255` and multicast `239.255.77.77`. It contains device name, OS version, link type and speed, transfer port and the certificate fingerprint. Input is validated as hostile: size-capped, field-checked, at most 64 peers. MACs are resolved by ARP in the background.

## Transfer protocol v1 (TCP, default 45600, mutual TLS 1.2/1.3)

* One **control** connection: length-prefixed JSON messages (`hello`, `hello_ack`, `request`, `accept`, `decline`, `filehash`, `fileresult`, `done`, `pause`, `resume`, `cancel`, `error`).
* N **data** connections (default 4), each opened with `data_hello` carrying a session token. Frames: `[int32 fileId][int32 chunkIndex][int32 length][bytes]`; `fileId = -1` ends the stream.
* The sender reads each file once, sequentially, hashing as it reads, into a bounded channel consumed by the stream workers.
* The receiver writes each chunk at its absolute offset into `name.abpart`; progress is kept in `name.abstate` (chunk bitmap, flushed every 2 s). When all chunks are in and the SHA-256 matches, the file is renamed into place.
* Resume: the `accept` message carries the bitmaps of chunks the receiver already has; the sender skips those.
* Pairing code: `SHA-256(sorted(fingerprintA, fingerprintB) | senderNonce | receiverNonce) mod 10^6`, shown on both PCs. An active man in the middle would produce different codes on the two sides.

### Hostile-input handling

Relative paths are validated by `SafePath.Resolve`: no `..`, absolute or drive paths, reserved device names (CON, NUL, ...), trailing dots/spaces, invalid characters, or `.abpart` / `.abstate` suffixes. The manifest has file-count and size caps, pre-authentication connections are limited (16) with a 10 s timeout, and tokens are compared in constant time.

## Audit database

`audit.db` is SQLCipher-encrypted with a random 32-byte key stored DPAPI-wrapped (LocalMachine scope) in `audit.key`. One `activity` table (category, title, detail, before/after, peer name/IP/MAC, transfer fields, hash status, timestamps) and a `peers` table (with the trusted flag). Writes are batched on a background thread. CSV export prefixes cells that start with `=`, `+`, `-`, `@` so spreadsheets do not execute them.

## UI notes

* The theme is applied by setting `RequestedTheme` on the root element. `ElementTheme.Default` follows Windows live; `ThemeService` also re-colours the caption buttons on `ActualThemeChanged`.
* File and folder dialogs use WinForms common dialogs, because WinRT pickers are unreliable in an elevated process.
* Views coalesce progress updates (about 4 per second) so thousands of chunk events do not flood the UI thread.
