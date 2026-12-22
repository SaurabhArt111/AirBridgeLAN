# AirBridge LAN

Offline, encrypted, very fast file transfer between two Windows PCs over a direct Ethernet cable or an isolated LAN, with **one-click, fully reversible** network setup.

* **Transfer Mode** (one click): finds the wired adapter, sets the network profile to *Private*, gives the adapter a non-conflicting static address when there is no DHCP server, and opens two temporary, subnet-scoped firewall rules.
* **Stop & Revert to Default**: puts everything back exactly as it was: DHCP/static, DNS, gateway, network category, firewall. It also runs automatically on window close, process exit, sign-out/shutdown, idle timeout, and after a crash (on the next start).
* **Transfer engine**: mutual-TLS TCP, parallel streams, 4 MiB chunks, SHA-256 verification of every file, pause / resume / cancel, resume after a dropped cable.
* **Audit log**: encrypted SQLite (SQLCipher) of every system change (before/after), every peer (hostname, IP, MAC) and every transfer. Searchable, exportable to CSV/JSON.
* **UI**: WinUI 3 / Fluent, Mica backdrop, System / Light / Dark theme that follows Windows live.

## New in 1.1

* **Fixed: files reported as "MISMATCH" although they arrived intact.** The verifier could collide with the 2-second resume-state save and hit a sharing violation; every such error was logged as a hash mismatch. The two can no longer overlap, short locks (antivirus, indexer) are waited out, and the log now says what really went wrong.
* **A file that fails verification is sent again automatically**, up to twice, in the same transfer and without a new Accept prompt. A failed send can also be repeated with Resume.
* **Logged speed is the real speed.** It used to include the time the other person took to click Accept.
* **Tray icon + quick panel** in the style of Windows Quick Settings: Transfer Mode, send files / folder, received files, nearby PCs, progress.
* **"Send with AirBridge"** in the File Explorer right-click menu (Windows 11 menu, "Show more options", and Windows 10). Optional in Setup and in Settings > Quick sending.
* **Received Files** page: browse, search, sort, open, show in Explorer, send on, move to the Recycle Bin. Files are opened with your normal rights, never as administrator.
* **USB4 / Thunderbolt** and USB Ethernet links are recognised and named; streams are tuned to the link speed; the app shows the MB/s a link can really deliver.
* Discovery announces only the adapter that is in use, so the other PC never tries an address whose firewall is closed.
* 1.1 and 1.0 can send to each other. Automatic re-sending needs 1.1 on both PCs.

### Which cable?

| Connection between two PCs | Works? | Speed |
|---|---|---|
| USB4 / Thunderbolt 3, 4, 5 port on both PCs + USB4 or Thunderbolt cable | Yes, Windows creates a network adapter for it | Windows reports 20 Gbps; SSDs are usually the limit |
| Ethernet (built-in or USB adapter), Cat 5e / Cat 6 | Yes | 1 Gbps = about 118 MB/s, 2.5 Gbps = about 294 MB/s, 10 Gbps = about 1.2 GB/s |
| Ordinary USB-C to USB-C (USB 3.x ports) | No: two PCs are both USB hosts, so no network link appears | - |
| USB-A to USB-A / USB-A to USB-C, plain cable | No, and plain A-to-A cables between two PCs can damage a port | - |
| Wi-Fi / LAN without internet | Yes | Depends on the router; every byte is sent twice over the air |

> ## Verification status of 1.1: read this first
>
> | Area | Status |
> |---|---|
> | Transfer engine (Core) | **Compiled and tested** on Linux: identical-tree check, corruption + automatic re-send, interrupt/resume, pause, cancel, 1.0 <-> 1.1 in both directions. The false MISMATCH was reproduced with the 1.0 code (11 of 14 runs) and did not occur with 1.1 (0 of 560 files). |
> | `AirBridge.ShellExt.dll` | **Compiled (MinGW) and run under Wine**: several items, Unicode names, app running / not running. Not yet built with MSVC or loaded by a real Explorer. |
> | `AirBridge.iss` | **Compiled** with Inno Setup 6.4.1. |
> | PowerShell scripts | Parsed; the logic of `AirBridge-Integration.ps1` was run against fake Windows cmdlets. Package registration itself needs Windows. |
> | WinUI pages, tray icon, quick panel | C# and all `x:Bind` paths type-checked, WinUI members compared with the published API. **Not built or seen on Windows yet.** |
> | USB4 / Thunderbolt | Adapter naming tested; no such hardware was available. |

---

## Folder structure

```
AirBridgeLAN/
├─ AirBridgeLAN.sln
├─ README.md
├─ docs/ARCHITECTURE.md                 revert flow, protocol, security notes
└─ src/
   ├─ AirBridge.Core/                   net8.0-windows, no UI
   │  ├─ Infrastructure/  AppPaths, Helpers (cross-process lock, DPAPI, IPv4 math, link info, ARP)
   │  ├─ Settings/        SettingsStore (settings.json)
   │  ├─ Models/          TransferModeState, AuditEntry, Peer, AdapterCandidate
   │  ├─ Data/            AuditDatabase (SQLCipher, batched writer, CSV/JSON export)
   │  ├─ Security/        DeviceCertificate (self-signed ECDSA, DPAPI), PairingCode
   │  ├─ Network/         NetworkStateManager, FirewallService, RecoveryStore, snapshot models
   │  ├─ Discovery/       PeerDiscoveryService (UDP broadcast + multicast)
   │  ├─ Transfer/        FileTransferService, SendSession, ReceiveSession, Protocol, TransferJob
   │  └─ TransferModeController.cs   orchestrates activate/revert, watchdog, idle timer
   ├─ AirBridge.ShellExt/               C++ DLL for the right-click menu (built by Publish-AirBridge.bat)
   └─ AirBridge.App/                   WinUI 3, unpackaged, self-contained
      ├─ app.manifest                  requireAdministrator, PerMonitorV2
      ├─ Program.cs                    custom Main: UI mode, or `--watchdog <pid>` headless revert helper
      ├─ App.xaml(.cs), MainWindow.xaml(.cs)
      ├─ Services/    AppServices (composition root), ThemeService, TrayIcon, QuickFlyout, ShellActions, WindowsIntegration
      ├─ ViewModels/  Shell, TransferHub, ActiveTransfers, AuditLog, Settings   (CommunityToolkit.Mvvm)
      ├─ Controls/    QuickPanel, StatusPill, RadarView, ThroughputGraph
      └─ Views/       TransferHubPage, ActiveTransfersPage, ReceivedFilesPage, AuditLogPage, SettingsPage
```

## How the pieces fit

```
 UI (Views) ─► ViewModels ─► TransferModeController ─► NetworkStateManager ─► WMI/CIM + FirewallService
                    │                  │                       └─► RecoveryStore (%ProgramData%\AirBridgeLAN\recovery.json)
                    │                  └─► watchdog process (same exe, --watchdog <pid>)
                    ├─► PeerDiscoveryService (UDP 45601)
                    ├─► FileTransferService (TCP 45600, mutual TLS) ─► AuditDatabase
                    └─► AuditDatabase (encrypted)
```

### Network change and revert (the safety-critical part)

1. **Snapshot first.** Per-adapter DHCP/static, IPs, gateway, DNS (static DNS is read from the registry, since WMI hides it when DHCP is on), network category, and the app's firewall rules are captured.
2. **Write `recovery.json` before changing anything** (phase `Applying`, atomic write + fsync). It records the owner PID and its start time, so a reused PID is not mistaken for the app.
3. **Apply**: static IP only if there is no real DHCP lease (or "always use a dedicated address" is on). The subnet is chosen from 192.168.137/173/211, 10.137.137, 172.28.137, avoiding any subnet used by another NIC. The host number is derived from the device id and ARP-probed for conflicts. Then profile → Private, then two inbound allow rules (TCP transfer port, UDP discovery port) scoped to the adapter's subnet and to this exe.
4. **Revert order**: firewall rules → IP/gateway/DNS (back to DHCP, or the original static values) → network category. `recovery.json` is deleted only after a fully successful revert; a partial revert is marked `RevertFailed` and retried at next launch.
5. **Triggers**: Stop & Revert button, window close, `ProcessExit`, unhandled exception, session end, idle timer, the watchdog (if the app is killed or crashes), and `RecoverIfDirtyAsync` at every start (covers power loss).

Details and the wire protocol are in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

---

## Build

**Quick start:** double-click `Setup-AirBridge.bat`. It asks for administrator rights, installs the .NET SDK and Visual Studio (with the .NET *and* C++ workloads that the WinUI XAML compiler needs) through winget if they are missing, builds the app, and opens the solution. If the build ever stops with `GetLatestMSVCVersion` / `VC\Tools\MSVC` errors, the C++ tools are missing: run the script again.

Manual prerequisites on the build PC: Windows 10 1809+ / Windows 11, **.NET 8 SDK**, Visual Studio 2022 17.8+ with the ".NET desktop development" **and "Desktop development with C++"** workloads (the WinUI XAML compiler looks for the MSVC tools; add the "MSVC v143 ARM64" component if you build for ARM64).

```powershell
git clone <your repo> ; cd AirBridgeLAN
dotnet restore
dotnet build -c Debug -p:Platform=x64          # quick check
```

If a package version fails to restore, bump it in the csproj. The pins are `Microsoft.WindowsAppSDK 1.6.250108002`, `Microsoft.Windows.SDK.BuildTools 10.0.26100.1742`, `CommunityToolkit.Mvvm 8.4.0` (App) and `Microsoft.Management.Infrastructure 3.0.0`, `Microsoft.Data.Sqlite.Core 8.0.11`, `SQLitePCLRaw.bundle_e_sqlcipher 2.1.10`, `System.Security.Cryptography.ProtectedData 8.0.0` (Core).

Run from Visual Studio: it must be started **as Administrator** (the app's manifest demands elevation, and VS refuses to debug an elevated app otherwise).

### One-file installer for the second PC

Double-click **`Publish-AirBridge.bat`** (add `arm64` for ARM PCs). It publishes the app, then writes `dist\AirBridgeLAN-Setup-x64.exe` (a single installer, built with Inno Setup, installed through winget if missing) and `dist\AirBridgeLAN-x64.zip`. Copy the Setup file to the other PC and run it: nothing else has to be installed there. The raw publish folder has 100+ files because a self-contained WinUI app ships the .NET runtime and the Windows App SDK next to the exe; that is normal and is why the installer exists.

### The right-click menu, and what it changes on a PC

Setup's task "Add Send with AirBridge" runs `AirBridge-Integration.ps1 -Action InstallMenu` (also: `RemoveMenu`, `EnableAutoStart`, `DisableAutoStart`, `Status`). It registers `AirBridge.ShellExt.dll` under `HKLM\Software\Classes`. Windows 11 shows third-party entries in its new menu only for apps with a package identity, so the script also registers a tiny identity package (`ShellMenu\AirBridge.ShellMenu.msix`) and adds its **self-signed certificate to Local Computer > Trusted People**. `Publish-AirBridge.bat` creates that certificate once on the build PC; the private key is non-exportable and stays there. Uninstalling removes all of it. With a real code-signing certificate you can sign the package with that instead (change `Publisher` in `AppxManifest.xml`, `ShellExt.manifest` and `Build-ShellMenu.ps1`).

The menu only pre-selects files: it writes their paths to `%LOCALAPPDATA%\AirBridge\inbox`, and you still click the receiving PC. If AirBridge is already running, there is no UAC prompt.

### Publish a self-contained folder by hand (no installer, no runtime needed)

```powershell
dotnet publish src\AirBridge.App -c Release -r win-x64 -p:Platform=x64 --self-contained
# ARM64 PCs: -r win-arm64 -p:Platform=ARM64
```

The publish folder is printed at the end (`...\win-x64\publish\`). Zip that folder; it runs on any Windows 10 1809+ / 11 PC with nothing installed.

## Sign

An unsigned `requireAdministrator` exe shows a yellow "Unknown publisher" UAC prompt and is often flagged by SmartScreen. Sign at least `AirBridge.exe` (ideally every `AirBridge*.dll` too).

**Real certificate (OV/EV code-signing, or Azure Trusted Signing):**

```powershell
signtool sign /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 /f codesign.pfx /p <password> AirBridge.exe
signtool verify /pa /v AirBridge.exe
```

**Self-signed, for your own two PCs only:**

```powershell
$c = New-SelfSignedCertificate -Type CodeSigningCert -Subject "CN=AirBridge Dev" -CertStoreLocation Cert:\CurrentUser\My -NotAfter (Get-Date).AddYears(3)
Export-Certificate -Cert $c -FilePath AirBridgeDev.cer
signtool sign /fd SHA256 /sha1 $c.Thumbprint /td SHA256 AirBridge.exe
# On BOTH PCs (elevated PowerShell): trust it
Import-Certificate -FilePath AirBridgeDev.cer -CertStoreLocation Cert:\LocalMachine\Root
Import-Certificate -FilePath AirBridgeDev.cer -CertStoreLocation Cert:\LocalMachine\TrustedPublisher
```

Remove that certificate from the trust stores when you are done testing.

---

## Two-PC test checklist

Setup: two Windows PCs ("A" and "B"), one Ethernet cable between them (auto-MDI-X makes crossover cables unnecessary on Gigabit), Wi-Fi off on both so nothing else competes. Copy the published folder to both.

**Before you start, on each PC** (elevated PowerShell), record the baseline so you can prove the revert:

```powershell
Get-NetIPConfiguration | Format-List InterfaceAlias,IPv4Address,IPv4DefaultGateway,DNSServer
Get-NetConnectionProfile | Format-Table InterfaceAlias,NetworkCategory
Get-NetFirewallRule -DisplayName "AirBridge LAN*" -ErrorAction SilentlyContinue
```

| # | Test | Expected |
|---|---|---|
| 1 | Start `AirBridge.exe` on A and B (accept UAC). | Pill reads **Protected / Default**. Nothing changed yet. |
| 2 | Click **Start Transfer Mode** on both. | Pill turns **Transfer Mode Active**. Each PC gets a `192.168.137.x/24` address (or keeps its DHCP/APIPA-free address if a DHCP server exists), category Private. The two rules exist (`Get-NetFirewallRule -DisplayName "AirBridge LAN*"`). Each PC appears on the other's radar within ~5 s, with hostname, OS and link speed. |
| 3 | Drag a few files and a nested folder onto B's drop zone for A; pick the peer. | A shows an Accept/Decline dialog with a 6-digit code. **The code must be identical on both PCs.** If they differ, decline: that is the man-in-the-middle signal. |
| 4 | Accept. | Progress, live MB/s graph, ETA. A SHA-256 badge turns to "Verified" per file. On Gigabit expect roughly 100-115 MB/s with SSDs at both ends. |
| 5 | Verify data: `Get-FileHash -Algorithm SHA256` on both sides. | Hashes match. |
| 6 | Pause, then Resume, then Cancel another transfer. | Pause really stops traffic. Cancel leaves no `.abpart`/`.abstate` on the receiver. |
| 7 | Pull the cable mid-transfer, wait, re-plug, send the same folder again. | Sender shows *Interrupted*; the retry skips chunks the receiver already has. |
| 8 | Click **Stop & Revert to Default** on A. | Pill back to Protected. Re-run the baseline commands: IP/gateway/DNS, DHCP vs static, category and firewall rules are identical to the baseline; the AirBridge rules are gone. The Audit page shows a before/after entry. |
| 9 | Re-activate, then close the window with the X. | Reverts first (short "Restoring" overlay), then exits. Baseline matches again. |
| 10 | Re-activate, then kill **only the UI process**: in Task Manager → Details there are two `AirBridge.exe` rows (UI and watchdog); end the one with the larger memory / a window (or use `Get-CimInstance Win32_Process -Filter "Name='AirBridge.exe'" \| select ProcessId,CommandLine` and kill the one **without** `--watchdog`). | Within a few seconds the watchdog reverts. Baseline matches. |
| 11 | Re-activate, then kill **all** AirBridge processes, or pull the power on a test PC. Start the app again. | A "recovered from an unclean shutdown" notice; the system is reverted before the UI is usable. |
| 12 | Switch Settings → Appearance between System / Light / Dark. Flip Windows' own light/dark setting while on System. | Theme changes live, including the title-bar buttons. |
| 13 | Audit page: search for a file name, a peer's IP, a MAC. Export CSV and JSON. | Filters work; exports open in Excel / a text editor. A cell starting with `=` is exported neutralised. |
| 14 | Plug both PCs into a router instead of each other (DHCP present). | Transfer Mode does **not** change the IP address; it only sets Private and adds the rules. |
| 15 | Optional: `Get-NetFirewallRule -Group "AirBridge LAN (temporary)" \| Get-NetFirewallAddressFilter` | `RemoteAddress` is the local subnet, not `Any`. |

Where files are: settings, recovery file, audit DB and its DPAPI-wrapped key are in `%ProgramData%\AirBridgeLAN` (ACL: Administrators and SYSTEM only). Received files go to the download folder in Settings (default: your Downloads\AirBridge).

If a revert ever fails, the UI says so, keeps the recovery file, and retries on next launch. Manual fallback: `Set-NetIPInterface -InterfaceAlias "<name>" -Dhcp Enabled; Set-DnsClientServerAddress -InterfaceAlias "<name>" -ResetServerAddresses; Remove-NetFirewallRule -DisplayName "AirBridge LAN*"; Set-NetConnectionProfile -InterfaceAlias "<name>" -NetworkCategory <Public|Private>`.

---

## Known limitations and design trade-offs

* **Elevated drag-and-drop.** The app must run as administrator to change adapters and firewall rules, and Windows (UIPI) blocks Explorer from dropping files onto an elevated window. `UipiDragDropFix` relaxes the message filter for the drop messages, but this is **unverified**; **Browse files / Browse folder** always works. The cleaner architecture is a non-elevated UI plus a small elevated helper service over a named pipe; that is a larger change and deliberately not done here.
* **Power cut during Transfer Mode** is only covered by start-up recovery. The watchdog handles crashes and kills, not power loss.
* **Firewall COM is late-bound** (`HNetCfg.FwPolicy2` via `dynamic`) rather than a generated `NetFwTypeLib` interop assembly, to keep the build simple. Behaviour is the same API.
* **Pairing** uses a numeric-comparison code (shown on both PCs) plus Accept/Decline, rather than typing a PIN. This is stronger against a man in the middle on the LAN and satisfies "PIN or one-click accept".
* **Empty folders** are not transferred (files are). Each file is read once by the sender and re-read once by the receiver for verification, which costs some speed on slow disks.
* **TLS identity** is a per-device self-signed ECDSA P-256 certificate; trust comes from the pinned fingerprint announced in discovery plus the pairing code, not from a CA. "Remember this device" trusts a fingerprint.
* **Discovery** is IPv4 only. Peers are dropped 9 s after the last announcement.
* **SmartScreen / AV**: a self-contained exe that edits firewall rules and IP settings will look suspicious to some AV products. Sign it.
