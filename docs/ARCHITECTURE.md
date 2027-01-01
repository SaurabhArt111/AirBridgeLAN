# AirBridge LAN: architecture notes

## Processes

One executable, four roles:

| Role | Command line | Rights | Purpose |
|---|---|---|---|
| App | `AirBridge.exe` | the user's normal rights (`asInvoker`) | User interface, all network parsing, files. Single instance (`Global\AirBridgeLAN.SingleInstance` mutex). |
| Helper | `AirBridge.exe --helper <pipe> <app pid>` | administrator, through UAC | Changes and restores adapter, profile and firewall. Lives only while Transfer Mode is on (or for one menu change). |
| Firewall | `AirBridge.exe --firewall add\|remove` | administrator (Setup, uninstall) | Adds or removes the two lasting firewall rules and exits. |
| Autostart | `AirBridge.exe --autostart on\|off` | normal | Used by Setup, sets the `HKCU` Run entry and exits. |

### App and helper

* The helper creates a named pipe with a random name (`FirstPipeInstance`, one instance). Its ACL admits administrators, SYSTEM and the user of the app; network logons are denied.
* The helper serves only the process whose id was given, checks that this process is the same exe, and compares the pipe client's process id. The app compares the server's process id with the process it started.
* Messages are single-line JSON (`HelperProtocol.cs`), at most 64 KB towards the helper. Requests: `activate`, `revert`, `recover`, `firewall`, `menu`, `legacy`, `legacy-delete`, `exit`. Options are validated again in the helper. There is no way to pass a command, path or script.
* The pipe closing or the app process ending is the signal to restore; the helper is its own watchdog. What it logs after the app is gone goes to `last-session.json`, which the app copies into its log at the next start.
* UAC is not a security boundary against malware that already runs as the same user. The split is there so that a flaw in code handling network data does not run as administrator.

## Two ways to be active

`TransferModeController` first asks `FirewallService.IsPermanentlyAllowed()`: our two rules exist (group "AirBridge LAN", this exe only, remote addresses `LocalSubnet` and `169.254.0.0/16`), no enabled block rule exists for this exe, and the firewall is not set to block everything.

* **Yes, "light"**: no helper, no change in Windows, no idle timeout. The app then only listens. `ReadyAtStart` starts this mode together with the app.
* **No**: the helper makes the temporary changes described below. It also disables block rules for this exe and enables them again on revert (`DisabledBlockRules` in the recovery file).

## Recovery file

`%ProgramData%\AirBridge\recovery.json`. Administrators and SYSTEM may write; users may read, so that the app can see without a prompt that something is left to restore. Because any user can create folders in `%ProgramData%`, the helper uses an existing folder only if an administrator or SYSTEM owns it and it is not a link.

| Phase | Meaning |
|---|---|
| `Applying` | Written before the first change. |
| `Active` | All changes applied. |
| `RevertFailed` | A revert finished only partly; offered again at the next start. |

It is removed only after a fully successful revert. A file lock (`netstate.lock`) serialises helpers. Only firewall rules of our group, or with our name prefix, are ever deleted.

## Revert ordering

Firewall rules, then IP configuration (DHCP, or the original static address, gateway and DNS), then network category. Firewall first so the machine is never left more exposed than the user started, even if a later step fails. Each step is attempted even if an earlier one fails, and failures are recorded.

## Static IP policy

On a cable without a router Windows gives itself an address (169.254.x.x) after some seconds; that is enough, and AirBridge waits up to 40 s for it. A static address is assigned only if even that does not appear, or the user enabled "always use a dedicated transfer address". The subnet is the first of 192.168.137, 192.168.173, 10.137.137, 172.28.137, 192.168.211 that does not overlap another NIC. The host part (10..249) is derived from the device id, then probed with ARP and checked against the DAD state; on a conflict another host number is tried.

## Discovery (UDP, default 45601)

Every 2 s, on **each** connected IPv4 adapter, a JSON announcement (magic `ABLAN1`) is sent to the directed broadcast, `255.255.255.255`, multicast `239.255.77.77` and every known device. It contains device name, OS version, link type and speed, transfer port, the certificate fingerprint and short ids of the devices this PC sees. Input is validated as hostile: size-capped, field-checked, at most 64 peers; an id that suddenly comes with another fingerprint is ignored while the first one is alive.

* **Nobody found**: the same announcement goes to every address of small networks (up to /24), after 4 s, 14 s, then twice a minute while a window is open, rarely while hidden.
* **Routes**: a PC may have several addresses. Each is tried with a TCP connection to the transfer port; the best one that works is shown and used. `Reachable = false` is what the interface calls "Blocked by its firewall". `Dialer` tries all addresses 250 ms apart when a transfer starts.
* **The right adapter** (`Wire`): every outgoing connection starts from a local address in the network of the target, because several adapters may have the same network (169.254.0.0/16 without a router). Windows uses the strong host model, so the local address decides the adapter. Without one, or if it does not answer, Windows chooses.
* **Connecting back** (`calls: true`, since 1.6): if PC B accepts no connection, A sends the datagram `call` with a 128-bit number to B. B checks that it knows A with this fingerprint from this address, connects to A's transfer port and sends `ABCALL1 ` and the number. A hands that connection to the waiting transfer; from then on A is the TLS client and B the server as always, so nothing changes in who is checked and who is asked. Announcements are sent from the discovery port, so that what comes back counts as an answer for B's firewall.

## Transfer protocol v1 (TCP, default 45600, mutual TLS 1.2/1.3)

* One **control** connection: length-prefixed JSON messages (`hello`, `hello_ack`, `request`, `accept`, `decline`, `filehash`, `fileresult`, `done`, `pause`, `resume`, `cancel`, `error`).
* N **data** connections (default 4), each opened with `data_hello` carrying a session token. Frames: `[int32 fileId][int32 chunkIndex][int32 length][bytes]`; `fileId = -1` ends the stream.
* The sender reads each file once, sequentially, hashing as it reads, into a bounded channel consumed by the stream workers.
* The receiver writes each chunk at its absolute offset into `name.abpart`; progress is kept in `name.abstate` (chunk bitmap, flushed every 2 s). When all chunks are in and the SHA-256 matches, the file is renamed into place.
* Resume: the `accept` message carries the bitmaps of chunks the receiver already has; the sender skips those.
* Extensions of 1.4 (both sides send `caps: 1` in `hello` / `hello_ack`; otherwise the old behaviour is used): `wait` while a big folder is read, `files` for lists in parts of 5,000, `skip` for a file that cannot be read, and `accept.skip` for names the receiver cannot store. Skipped files do not fail the transfer; both sides list them.
* Pairing code: `SHA-256(sorted(fingerprintA, fingerprintB) | senderNonce | receiverNonce) mod 10^6`, shown on both PCs. An active man in the middle would produce different codes on the two sides.
* Since 1.5 (`caps: 2`) each nonce has two halves. The receiver sends the hash of its second half in `hello_ack`; then the sender reveals its own, then the receiver, and the sender checks the hash. Without this, somebody in the middle, who sees one side's nonce before choosing his own, could search for one that gives the same six digits: a million tries, less than a second. With it he has one guess in a million. If the other side does not offer `caps: 2`, the old code is used and both screens say so.

## Phones: LocalSend protocol v2 (TCP and UDP, default 53317)

Own implementation from the published protocol description, in `src/AirBridge.Core/LocalSend`.

* **Discovery**: multicast `224.0.0.167` on every adapter, three announcements at start, then one every 10 s; others answer with `POST /register`. While nobody is found, the port is tried on every address of small networks. Devices disappear after 35 s. Devices that announce plain HTTP are ignored.
* **Server**: HTTPS only, with the device certificate. A client certificate is requested but optional; "remember" is offered only if one was presented and matches the claimed fingerprint. `HttpConnection.cs` is a small HTTP/1.1 reader with fixed limits (header 16 KB, list 32 MB, body exactly the announced size, 40 connections, time-outs) and refuses ambiguous framing.
* **Client**: accepts exactly the certificate whose SHA-256 the device announced, uses no proxy and follows no redirect.
* Files are written as `name.abpart`, checked for their exact size (and SHA-256 if the sender gives one), then renamed. Names are repaired (`SafePath.Clean`) and then pass the same validation as PC-to-PC names.
* A PIN is compared in constant time; five wrong ones lock that address out until Transfer Mode restarts.

## Android: Quick Share (TCP, default 45610; multicast DNS, UDP 5353)

Own implementation from the public protocol description and Google's published `.proto` files, in `src/AirBridge.Core/QuickShare`.

* **Discovery**: service `_FC9F5ED42C8A._tcp` on every adapter. The endpoint id is random and new at every start. The address of a device is always the sender of the packet, never an address inside it.
* **Key exchange**: UKEY2 with P-256 and a SHA-512 commitment, then AES-256-CBC with HMAC-SHA256 and sequence numbers. There are no certificates; the four digits derived from the handshake detect somebody in the middle, so "remember" is never offered.
* While the person decides, the connection is read on: keep-alives, receipts and other status messages are harmless, only a cancel, a goodbye or the end of the connection counts as "gave up". Data that arrives early waits.
* Files must have been announced, arrive in order and match their size exactly. Messages are limited to 5 MB, connections to 8, the handshake to 15 s.
* While a window is visible, `NearbyBeacon` sends the Bluetooth advertisement that makes phones appear on the network.

### Without a common network (`Nearby.cs`, `NearbyRadio.cs`)

From Google's `nearby` repository (Apache 2.0), formats only. `INearbyRadio` separates the protocol (Core, tested) from the Windows APIs (App).

* **Being found**: service data of `FEF3` in two forms: the long one (device name, endpoint id, Bluetooth address) as an extended advertisement if the adapter can, and a 17-byte header (Bloom filter and hash) on a connectable GATT service whose first characteristic holds the long form. Runs while Transfer Mode is on; the adapter does it without the processor.
* **Finding**: only while a window is visible. Long forms are listed; short ones are read once over GATT. `FE2C` with `FC 12 8E` means that a phone has its share sheet open.
* **Transfer**: RFCOMM, UUID `a82efa21-ae5c-3dde-9bbc-f16da7b16c5a`, the same messages and encryption as over the network. Nothing is paired.
* **Change to Wi-Fi** for more than 1 MB: the receiving side offers `WIFI_LAN` if the phone names an address in one of our networks, otherwise `WIFI_HOTSPOT` with a Wi-Fi Direct group owner that ordinary clients can join. The phone connects to the ordinary Quick Share port and says which transfer it belongs to; the connection is only accepted for a transfer that waits for one. Then `LAST_WRITE` / `SAFE_TO_CLOSE` in both directions empty the old connection before anything is sent on the new one, because keys and message numbers continue. Any failure leaves the transfer on Bluetooth.
* **Sending** to a phone: the phone opens the Wi-Fi. AirBridge joins it (`WiFiAdapter`), accepts only private addresses, and afterwards leaves it, deletes its profile and reconnects to the previous network. Windows may ask for the location permission, because Wi-Fi names reveal places.
* The direct link behind the QR code is the same group owner, held open until the page is turned off.

## Phones without an app (TCP, default 45612)

`WebPageService` serves one page over plain HTTP, only after a click and until Transfer Mode stops. The path contains a 128-bit random token; the `Host` header must match (against DNS rebinding); the page has a strict Content Security Policy and `no-store`. Uploads use the same receive session, limits and accept question as LocalSend. Files for the phone are offered on the page for 10 minutes; several files are streamed as a zip, and an aborted one is visibly incomplete to the browser.

### Hostile-input handling

Relative paths are validated by `SafePath.Resolve`: no `..`, absolute or drive paths, reserved device names (CON, NUL, ...), trailing dots/spaces, invalid characters, or `.abpart` / `.abstate` suffixes. The manifest has file-count and size caps, pre-authentication connections are limited (16) with a 10 s timeout, and tokens are compared in constant time.

## Audit database

`activity.db` in `%LOCALAPPDATA%\AirBridge` is encrypted (SQLite3 Multiple Ciphers) with a random 32-byte key that is stored DPAPI-wrapped for the current user in `activity.key`. "Import" reads the SQLCipher database of 1.0/1.1. One `activity` table (category, title, detail, before/after, peer name/IP/MAC, transfer fields, hash status, timestamps) and a `peers` table (with the trusted flag). Writes are batched on a background thread. CSV export prefixes cells that start with `=`, `+`, `-`, `@` so spreadsheets do not execute them.

## In the background

`PowerSaver` knows whether the window or the quick panel is visible and whether a transfer runs. Hidden and idle: countdown, graph and radar stop, the process gets EcoQoS (`SetProcessInformation`, execution speed), and after 8 s the working set is trimmed. Files from the right-click menu are reported by a `FileSystemWatcher`. The quick panel, the drop window and, when started with `--tray`, the pages are built when first used.

A remembered device is a row in `peers` with `trusted = 1`. Announcements are not authenticated and can never change such a row; only `AuditDatabase.Trust`, after the person ticked the box, can.

## Share window (Windows 11)

The identity package of the right-click menu also declares `windows.shareTarget`. Windows then starts a second `AirBridge.exe` with that identity. `ShareTarget` copies what lives in private folders to the outbox, writes paths (`*.txt`) or text (`*.say`) to the same inbox the right-click menu uses, and ends. If AirBridge is not running it is started through Explorer, so that the main process never has the package identity.

## Right-click menu

`AirBridge.ShellExt.dll` has two classes: one with a submenu for the Windows 11 menu, a plain one for the classic menu. The list comes from `devices.txt`, which the app writes when devices come and go (favorites while Transfer Mode is off). A chosen device is the first line `to|<id>` in the inbox; `SendPendingWhenHere` sends at once or when the device appears. The pictures of the identity package have to be in `Assets` of the install folder, because Windows resolves them there.

## Bluetooth

`BluetoothSwitch` offers to turn the radio on when Transfer Mode starts and the window is visible. `BluetoothIsOurs` in the settings remembers that it has to go off again, also after a crash. It stays on if a device is connected by then.

## UI notes

* The theme is applied by setting `RequestedTheme` on the root element. `ElementTheme.Default` follows Windows live; `ThemeService` also re-colours the caption buttons on `ActualThemeChanged`.
* File and folder dialogs are the classic Win32 ones, called directly.
* Received web links open only if they are http or https. Received files are opened through explorer.exe, so SmartScreen sees them.
* Views coalesce progress updates (about 4 per second) so thousands of chunk events do not flood the UI thread.
