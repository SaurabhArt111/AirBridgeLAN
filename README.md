# AirBridge LAN

Fast, encrypted file transfer between Windows PCs over an Ethernet or USB4 cable, a LAN or Wi-Fi, and to and from phones, tablets, Macs and Linux through the free LocalSend app. No internet, no account.

* **Transfer Mode** (one click, one UAC prompt): gives a direct cable an address if it has none, sets the network to *Private*, and opens firewall rules for this app and this subnet only.
* **Stop & Revert to Default** puts everything back. It also happens on close, sign-out, idle timeout, crash and (at the next start) after a power cut.
* **PC to PC**: mutual TLS, parallel streams, SHA-256 of every file, automatic re-send, pause and resume, six-digit confirmation code.
* **Phones and others**: LocalSend protocol v2 over HTTPS; you accept every transfer, with an optional PIN.
* **Quick ways to send**: right-click menu, quick panel (Ctrl+Alt+B), drop window, Ctrl+V for files, screenshots, links and text, favorite device.
* **Activity log**: encrypted, searchable, export to CSV/JSON.

## New in 1.2

**Security**
* The app runs with **normal rights**. Only a small helper runs as administrator, only while Transfer Mode is on, and it accepts nothing but "apply", "restore", "add/remove menu entry" and "read the old 1.1 data". It parses no data from the network. In 1.1 the whole app ran as administrator.
* Built on **.NET 10** (long-term support until November 2028) and **Windows App SDK 2.7**; .NET 8 and App SDK 1.6 no longer get updates. The unmaintained database library was replaced.
* Received files carry Windows' "from another computer" mark, so SmartScreen and Office Protected View check them (Settings > Receiving files).
* Settings, log and device key moved from a machine-wide folder to your own profile, readable by your account only.
* Choose who may send: everyone after you accept, remembered devices only, or nobody.

**Features**
* iPhone, iPad, Android, Mac and Linux through LocalSend, both directions, files and text.
* Paste to send, text and link messages, drop window, global shortcut, favorite device, sorting by file type, adding a device by address, troubleshooting report without personal data.
* Website in `website/`.

**Fixes**
* The quick panel was slightly too short and cut off its last line; the taskbar icon could be a blank square.
* Drag and drop from Explorer now simply works (it was blocked while the app was elevated).
* Cancelling at the wrong moment could leave a partial file behind.
* Slow (2.4 GHz) Wi-Fi is recognised and explained.

**Upgrading from 1.1:** install over it, then use Settings > Data and help > **Import** once to take over your settings, log and remembered devices. Until then the PC looks like a new device to others. 1.0, 1.1 and 1.2 can send to each other.

### Which cable?

| Connection between two PCs | Works? | Speed |
|---|---|---|
| USB4 / Thunderbolt 3, 4, 5 port on both PCs + USB4 or Thunderbolt cable | Yes, Windows creates a network adapter for it | Windows reports 20 Gbps; SSDs are usually the limit |
| Ethernet (built-in or USB adapter), Cat 5e / Cat 6 | Yes | 1 Gbps = about 118 MB/s, 2.5 Gbps = about 294 MB/s, 10 Gbps = about 1.2 GB/s |
| Ordinary USB-C to USB-C (USB 3.x ports) | No: two PCs are both USB hosts, so no network link appears | - |
| USB-A to USB-A / USB-A to USB-C, plain cable | No, and plain A-to-A cables between two PCs can damage a port | - |
| Wi-Fi / LAN without internet | Yes | Depends on the router; every byte is sent twice over the air |

### Not included, and why

Apple's native AirDrop, and the account-based sharing of phone makers. On Windows, AirDrop needs a replacement Wi-Fi driver, a self-signed driver certificate and a permanent system service. That contradicts the point of this app, which installs no driver and no service.

> ## Verification status of 1.2: read this first
>
> | Area | Status |
> |---|---|
> | Transfer engine PC to PC | **Tested** on .NET 10 (Linux): identical folder tree, corruption and re-send, interrupt/resume, pause, cancel, text, sorting, receive filter. |
> | Phones (LocalSend protocol) | **Tested against the real LocalSend app 1.18.0 and 1.17.0 (Linux build)**: discovery, files both ways, text; checksums identical. Also with hostile input. Not tried with an actual phone. |
> | Elevated helper | Pipe, process checks and restore-after-kill **tested with the Windows .NET 10 runtime under Wine**. The network changes behind it are the 1.1 code, which runs on Windows. |
> | Right-click DLL, installer script, PowerShell | DLL run under Wine; installer compiled with Inno Setup 6.4.1; scripts parsed and their logic run with fakes. |
> | Windows user interface | C# and all bindings type-checked, members compared with the published WinUI API. **Not built or seen on Windows yet**, and the new package versions could not be restored here. |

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

`website/` is a static site without external requests: `index.html`, an icon and three font files (Barlow, SIL Open Font License, see `fonts/OFL.txt`). Upload the whole folder to any web space after running `Publish-AirBridge.bat`; the download button and the checksum then work by themselves.

## What it changes on a PC

| What | When | Undone |
|---|---|---|
| IP address (only if the link has none), network profile, firewall rules | Transfer Mode on | Transfer Mode off, app closed or gone |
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
   LocalSend/               phones: discovery, HTTPS server, sending, receiving
   Data/ Security/ Settings/ Infrastructure/ Models/
src/AirBridge.App/          WinUI 3 user interface
src/AirBridge.ShellExt/     C++ DLL for the right-click menu
```

## Test checklist for two PCs

Record the baseline first: `Get-NetIPConfiguration`, `Get-NetConnectionProfile`, `Get-NetFirewallRule -DisplayName "AirBridge LAN*"`.

| # | Test | Expected |
|---|---|---|
| 1 | Start AirBridge on both PCs | No UAC prompt. "Protected / Default". |
| 2 | Start Transfer Mode on both | One UAC prompt each. Status "Transfer Mode Active", each PC appears on the other. Task Manager > Details: two `AirBridge.exe`, only one of them elevated. |
| 3 | Answer the UAC prompt with No | "Nothing was changed", status stays Default. |
| 4 | Drag a folder from Explorer onto the other PC | Same six-digit code on both; after Accept: progress, then "SHA-256 verified". |
| 5 | Copy a screenshot (Win+Shift+S), Ctrl+V in AirBridge, pick the PC; the same with a link | A PNG arrives; the link is shown with Copy and Open. |
| 6 | Phone with LocalSend on the same Wi-Fi: send a photo each way, and a text | Works both ways after accepting. |
| 7 | Pull the cable during a big file, plug it back, press Resume | Continues instead of starting over. |
| 8 | Stop & Revert | Baseline as before; the elevated process is gone. |
| 9 | Start again, then end the app in Task Manager (the process with the window) | The helper restores the baseline within seconds; the next start shows a notice. |
| 10 | Start again, then end both processes | The next start asks for permission and restores. |
| 11 | Open a received `.exe` | SmartScreen checks it. |

If a restore ever fails, AirBridge says so and keeps the recovery file. By hand: `Set-NetIPInterface -InterfaceAlias "<name>" -Dhcp Enabled; Set-DnsClientServerAddress -InterfaceAlias "<name>" -ResetServerAddresses; Remove-NetFirewallRule -DisplayName "AirBridge LAN*"; Set-NetConnectionProfile -InterfaceAlias "<name>" -NetworkCategory <Public|Private>`.

## Known limits

* Phones: transfers cannot be resumed, LocalSend sends no checksums, and it shows no confirmation code, so AirBridge asks every time unless you remember a device that proved its identity with a certificate (current LocalSend versions do).
* Only one program can use port 53317: close the LocalSend app on the PC while AirBridge is receiving from phones.
* Empty folders are not transferred. Discovery is IPv4 only.
* The right-click menu is installed for the account that approves the UAC prompt; with a separate administrator account the entry may appear only under "Show more options".
