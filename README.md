# AirBridge LAN

Fast, encrypted file transfer between Windows PCs over an Ethernet or USB4 cable, a LAN or Wi-Fi, and to and from phones: Android with its built-in Quick Share, iPhone through a QR code, and everything else with the free LocalSend app. No internet, no account.

* **Ready when the app runs**: with the firewall option of Setup, nothing in Windows is changed and nobody is asked.
* **Without that option**, Transfer Mode asks for permission, sets the network to *Private*, opens rules for this app and local networks only, and **Stop & Revert to Default** puts everything back. That also happens on close, sign-out, idle timeout, crash and (at the next start) after a power cut.
* **PC to PC**: mutual TLS, parallel streams, SHA-256 of every file, automatic re-send, pause and resume, six-digit confirmation code.
* **Phones and others**: Quick Share, a page behind a QR code, and LocalSend protocol v2 over HTTPS. You accept every transfer.
* **Quick ways to send**: right-click menu, quick panel (Ctrl+Alt+B), drop window, Ctrl+V for files, screenshots, links and text, favorite device.
* **Activity log**: encrypted, searchable, export to CSV/JSON.

## New in 1.4

**Devices find each other, and sending arrives**
* AirBridge listens on **every** network adapter at the same time. Before, it used one, so a PC on Wi-Fi and a PC on the cable of the same router did not see each other.
* If a router swallows announcements between its devices, AirBridge asks the neighbours directly.
* It tests whether a found PC can really be reached, over which address, and says so **before** you send: "Blocked by its firewall", with what to do.
* Leftover "block" rules of Windows Firewall for AirBridge (created when its question was closed) are the usual reason for "did not answer". They are now switched off while AirBridge runs, or for good with the option in Setup.
* **No permission question any more**: Setup can allow AirBridge in the firewall for local networks. Transfer Mode then starts with the app, changes nothing in Windows and does not switch itself off in the middle of a job. Both can be changed in Settings.

**Huge folders**
* The connection is made first and the folder is read afterwards, with a counter. 758,315 files no longer time out.
* Files that are locked, vanish, or have a name Windows cannot store are **left out and listed**; the rest arrives. Before, one such file ended everything.
* Small files are checked in parallel and use far less memory: 200,000 files in 16 seconds in the test.

**Quick Share from Android**: photos were cancelled while the question was still on the screen, because the phone's status messages were taken for "gave up". Fixed.

**Interface**: quick panel in clear sections (waiting, nearby, transfers), three cards for PC, Android and iPhone instead of a block of text, messages at the top that go away when they no longer apply, and the accept question also as a notification with Accept and Decline.

1.0 to 1.4 can send to each other; the improvements for huge folders and for finding devices need **1.4 on both PCs**. **Upgrading from 1.0 / 1.1:** install over it, then use Settings > Data and help > **Import** once.

### Which cable?

| Connection between two PCs | Works? | Speed |
|---|---|---|
| USB4 / Thunderbolt 3, 4, 5 port on both PCs + USB4 or Thunderbolt cable | Yes, Windows creates a network adapter for it | Windows reports 20 Gbps; SSDs are usually the limit |
| Ethernet (built-in or USB adapter), Cat 5e / Cat 6 | Yes | 1 Gbps = about 118 MB/s, 2.5 Gbps = about 294 MB/s, 10 Gbps = about 1.2 GB/s |
| Ordinary USB-C to USB-C (USB 3.x ports) | No: two PCs are both USB hosts, so no network link appears | - |
| USB-A to USB-A / USB-A to USB-C, plain cable | No, and plain A-to-A cables between two PCs can damage a port | - |
| Wi-Fi / LAN without internet | Yes | Depends on the router; every byte is sent twice over the air |

### Not included, and why

* **AirDrop itself.** It uses a direct Wi-Fi link (AWDL) that normal Windows drivers do not offer. It can be done on a PC, but only by replacing the driver of the Wi-Fi card, separately for each card model, with a self-signed driver certificate. If that goes wrong, Wi-Fi is gone until the driver is repaired. AirBridge installs no driver. For iPhones use the QR code or LocalSend.
* **Microsoft's Nearby Sharing.** It only connects Windows PCs with each other, and AirBridge on both PCs does that faster.
* Account-based sharing of phone makers.

> ## Verification status of 1.4: read this first
>
> | Area | Status |
> |---|---|
> | Finding and reaching PCs | **Tested** between two separate network environments (Linux): two networks, one of them blocked, all blocked, broadcasts swallowed, program closed. |
> | Transfer engine, huge folders, skipped files | **Tested** with up to 200,000 files, vanished, changed and unsuitable files, and against version 1.3 in both directions. |
> | Quick Share | **Tested** against a second implementation written separately from the public protocol description, now including phones that send messages while the question is open. **The fix has not been tried with an actual phone yet.** |
> | LocalSend, page for iPhones | All earlier tests repeated. The page works on an actual iPhone (1.3). |
> | Windows Firewall rules, starting without a question | Logic **tested** with a stand-in; the calls to Windows Firewall itself **have not run on Windows yet**. See test 2. |
> | Windows user interface | C# and all bindings type-checked, members compared with the published Windows API. **The changed screens have not been seen on Windows yet.** |
> | Installer script, PowerShell | Compiled with Inno Setup; scripts parsed. |

---

## Build

Double-click **`Setup-AirBridge.bat`** once: it installs the .NET 10 SDK and Visual Studio 2026 Community with the .NET and C++ workloads through winget if they are missing, builds the app and opens the solution. .NET 10 needs Visual Studio 2026 (18.x); an older Visual Studio can stay installed.

Then double-click **`Publish-AirBridge.bat`** (add `arm64` for ARM PCs). Result:

```
dist\AirBridgeLAN-Setup-x64.exe     the installer: copy this one file to the other PC
dist\AirBridgeLAN-x64.zip           the same as a plain folder
dist\SHA256SUMS-x64.txt             checksums
website\download\                   the installer again, ready to upload with the website
```

By hand: `dotnet restore`, then `dotnet build -c Debug -p:Platform=x64`. Package versions are in the two `.csproj` files. Restoring reports packages with known vulnerabilities.

### Keeping it patched

The installer contains its own copy of .NET, so Windows Update does not patch it. About once a month, after Microsoft's patch day: `winget upgrade Microsoft.DotNet.SDK.10`, run `Publish-AirBridge.bat` (it prints the .NET version inside) and install the new Setup on your PCs.

### Signing

Without a code-signing certificate, Windows shows "Unknown publisher" and SmartScreen warns on other PCs. With one in your certificate store:

```
set AIRBRIDGE_SIGN=<thumbprint>
Publish-AirBridge.bat
```

## Website

`website/` is a static site without external requests: `index.html` and an icon. It uses the fonts of Windows. Upload the whole folder to any web space after running `Publish-AirBridge.bat`; the download button and the checksum then work by themselves.

## What it changes on a PC

| What | When | Undone |
|---|---|---|
| Two firewall rules: incoming connections to AirBridge.exe, only from local networks | Setup option, or the switch in Settings | switch in Settings, uninstall |
| *Without that option:* IP address (only if the link has none), network profile, temporary firewall rules | Transfer Mode on | Transfer Mode off, app closed or gone |
| `%LOCALAPPDATA%\AirBridge`: settings, encrypted log, device key | first start | delete the folder |
| `%ProgramData%\AirBridge`: recovery file, written by the helper only | Transfer Mode on | recovery file removed on restore |
| `HKLM\Software\Classes` entries, and on Windows 11 a small identity package with its self-signed certificate in *Local Computer > Trusted People* | right-click menu added | menu removed or app uninstalled |
| `HKCU\...\Run` entry | "Start with Windows" switched on | switched off or uninstalled |

`Publish-AirBridge.bat` creates the certificate for the Windows 11 menu once on the build PC; its private key cannot be exported. That store only allows app packages signed with this key to be installed; it does not make Windows trust programs or websites.

## Folder structure

```
AirBridgeLAN.sln, global.json, Setup-AirBridge.bat, Publish-AirBridge.bat
docs/ARCHITECTURE.md        processes, protocols, security notes
installer/                  Inno Setup script, menu registration, signing
website/                    the product page
src/AirBridge.Core/         engine, no user interface
   Network/                 INetworkState, NetworkStateManager + FirewallService (elevated), HelperServer/Host/Client/Protocol
   Transfer/  Discovery/    PC-to-PC protocol
   LocalSend/               LocalSend app: discovery, HTTPS server, sending, receiving
   QuickShare/              Android: multicast DNS, key exchange, sending, receiving
   WebPage/                 the page behind the QR code
   Data/ Security/ Settings/ Infrastructure/ Models/
src/AirBridge.App/          WinUI 3 user interface
src/AirBridge.ShellExt/     C++ DLL for the right-click menu
```

## Test checklist for two PCs

Record the baseline first: `Get-NetIPConfiguration`, `Get-NetConnectionProfile`, `Get-NetFirewallRule -DisplayName "AirBridge LAN*"`.

| # | Test | Expected |
|---|---|---|
| 1 | Install 1.4 with its Setup on **both** PCs, firewall option ticked, and start it | No UAC prompt from AirBridge. "Transfer Mode Active". Each PC appears on the other within about 10 seconds. |
| 2 | `Get-NetFirewallRule -DisplayName "AirBridge LAN*"` | Two allow rules, group "AirBridge LAN". `Get-NetConnectionProfile` is unchanged. |
| 3 | Settings: switch the firewall option off, start Transfer Mode, answer the UAC prompt with No, then with Yes | "Nothing was changed"; then the mode with "Stop & Revert". Switch the option on again. |
| 3a | One PC on Wi-Fi, the other on a cable of the same router | They find each other. |
| 3b | Send your whole user folder | Counter while reading, then progress; locked files are listed as left out. |
| 4 | Drag a folder from Explorer onto the other PC | Same six-digit code on both; after Accept: progress, then "SHA-256 verified". |
| 5 | Copy a screenshot (Win+Shift+S), Ctrl+V in AirBridge, pick the PC; the same with a link | A PNG arrives; the link is shown with Copy and Open. |
| 6 | Phone with LocalSend on the same Wi-Fi: send a photo each way, and a text | Works both ways after accepting. |
| 6a | Android: Share > Quick Share > this PC, and the other way with Quick Share open on the phone | Same four digits; works both ways. |
| 6b | iPhone: scan the code from "iPhone or any phone", send a photo, download one | Works both ways after accepting. |
| 6c | Tick "Always accept" for the other PC, send again | No question; a notification at the end. |
| 6d | Close the window, wait 10 seconds, look at Task Manager | About 0 % CPU, efficiency mode, little memory. Ctrl+Alt+B opens the panel. |
| 7 | Pull the cable during a big file, plug it back, press Resume | Continues instead of starting over. |
| 8 | (Firewall option off) Stop & Revert | Baseline as before; the elevated process is gone. |
| 9 | Start again, then end the app in Task Manager (the process with the window) | The helper restores the baseline within seconds; the next start shows a notice. |
| 10 | Start again, then end both processes | The next start asks for permission and restores. |
| 11 | Open a received `.exe` | SmartScreen checks it. |

If a restore ever fails, AirBridge says so and keeps the recovery file. By hand: `Set-NetIPInterface -InterfaceAlias "<name>" -Dhcp Enabled; Set-DnsClientServerAddress -InterfaceAlias "<name>" -ResetServerAddresses; Remove-NetFirewallRule -DisplayName "AirBridge LAN*"; Set-NetConnectionProfile -InterfaceAlias "<name>" -NetworkCategory <Public|Private>`.

## Known limits

* Phones: transfers cannot be resumed, LocalSend sends no checksums, and it shows no confirmation code, so AirBridge asks every time unless you remember a device that proved its identity with a certificate (current LocalSend versions do).
* Quick Share proves no identity, so those devices cannot be remembered. For the PC to see an Android phone, the PC needs Bluetooth or the phone must already be searching; the other direction does not need it.
* The page behind the QR code is plain HTTP, because browsers cannot check a certificate of a private address. Its address contains 128 random bits and is new every time.
* Only one program can use port 53317: close the LocalSend app on the PC while AirBridge is receiving from phones.
* Empty folders are not transferred. Discovery is IPv4 only.
* The right-click menu is installed for the account that approves the UAC prompt; with a separate administrator account the entry may appear only under "Show more options".
