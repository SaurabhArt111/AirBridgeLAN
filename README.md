# AirBridge LAN

Fast, encrypted file transfer between Windows PCs over an Ethernet or USB4 cable, a LAN or Wi-Fi, and to and from phones: Android with its built-in Quick Share, iPhone through a QR code, and everything else with the free LocalSend app. No internet, no account.

* **Ready when the app runs**: with the firewall option of Setup, nothing in Windows is changed and nobody is asked.
* **Without that option**, Transfer Mode asks for permission, sets the network to *Private*, opens rules for this app and local networks only, and **Stop & Revert to Default** puts everything back. That also happens on close, sign-out, idle timeout, crash and (at the next start) after a power cut.
* **PC to PC**: mutual TLS, parallel streams, SHA-256 of every file, automatic re-send, pause and resume, six-digit confirmation code.
* **Phones and others**: Quick Share (also without a common Wi-Fi), a page behind a QR code, and LocalSend protocol v2 over HTTPS. You accept every transfer.
* **Quick ways to send**: right-click menu, Windows Share, quick panel (Ctrl+Alt+B), drop window, Ctrl+V for files, screenshots, links and text, favorite device.
* **Activity log**: encrypted, searchable, export to CSV/JSON.

## New in 1.6

**Two PCs on a cable: found, and now also reached.** Without a router, both PCs give themselves addresses from 169.254.x.x, and so does every other adapter that has no router (virtual machines, VPNs, a second cable). Announcements went out on all of them, so the PC was found, but Windows opened the connection on the adapter of its choice. AirBridge now connects through the adapter that leads to the other PC. This also concerns USB-C network adapters.

**If a PC lets no connection in, it is asked to connect back.** Its firewall or antivirus keeps connections out, not in. One of the two PCs has to accept connections; both need 1.6.

**Transfer Hub**: up to five favorites around this PC, everybody else outside, and a list of all devices. Favorites keep their place while they are away.

**Right-click menu (Windows 11)**: "Send with AirBridge" opens a list of the devices. A chosen device that is not here yet gets the files as soon as it appears. It always has to accept.

**Bluetooth**: AirBridge asks whether to turn it on when Transfer Mode starts, and turns it off again afterwards, unless it was on before or something is connected.

**Also**: FAQ, What's new and About in Settings; the icon in the Share window; the website and the portfolio page are the same page with the same download.

## New in 1.5

**Android phones without a common Wi-Fi**
* With Bluetooth on, a phone finds this PC in Share > Quick Share even if both are in different networks or in none. The transfer starts over Bluetooth; then the PC opens a small Wi-Fi of its own (WPA2, a new random password each time), the phone moves over, and the link closes afterwards.
* The other way round, phones with their Quick Share screen open appear in AirBridge over Bluetooth, and this PC joins the Wi-Fi the phone opens for the transfer, then returns to its own.
* **Direct link for every phone, also iPhones:** "Show the code" > "Not in the same Wi-Fi?" shows two codes, one to join, one to open the page.
* A phone nearby that has its share sheet open is shown, before it has chosen a device.

**You see what is moving**
* A card "In progress" at the top of the Transfer Hub for every transfer, whatever the device and the way. A phone that sends gets its own place on the radar.
* While you work in another program, a notification with a progress bar.

**AirBridge in the Share window of Windows 11**: Explorer, Photos, Edge and other programs > Share > AirBridge LAN, for files, links and text. It comes with the right-click menu.

**Safer confirmation code between PCs**: until 1.4, somebody in the middle of the network could have tried numbers until both PCs showed the same code. Both sides now commit to their numbers first. AirBridge says so if the other PC still has an older version.

**Fixed**: a maximized window became small again when a dialog opened; a "Ctrl+V" label floated over the window; "Stop & Revert" was offered although nothing had been changed. If the other device accepts by itself (LocalSend's "Quick Save"), or this PC does because you chose "Always accept", the transfer now says so.

1.0 to 1.6 can send to each other. Connecting back needs **1.6 on both PCs**, the safer code 1.5. **Upgrading from 1.0 / 1.1:** install over it, then use Settings > Data and help > **Import** once.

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

> ## Verification status of 1.6: read this first
>
> | Area | Status |
> |---|---|
> | Quick Share without a common network: messages, change from Bluetooth to Wi-Fi, cancelling at any moment, falling back | **Tested** with stand-ins for the radios, and against a second implementation written separately from Google's published source. **Not tried with an actual phone, Bluetooth adapter or Wi-Fi card yet.** See tests 6c to 6f. |
> | Bluetooth, Wi-Fi Direct and Share code of the app | Checked against the published signatures of the Windows API. **Has not run on Windows yet.** |
> | Cable without router, second adapter with 169.254.x.x | **Reproduced and tested** between two separate network environments (Linux) that were set to choose the adapter like Windows does: 1.5 finds the PC and fails, 1.6 transfers. **Not tried with the USB-C adapter yet.** |
> | Connecting back | **Tested** with a firewall that lets nothing in on one side, on both sides, and with an older version on the other side. |
> | Right-click list | The DLL was run under Wine: list, icons, hand-over. **Not seen in Explorer yet.** |
> | Bluetooth on and off, new Transfer Hub, tabs | Checked against the published signatures. **Have not run on Windows yet.** |
> | Compatibility | **Tested** 1.6 with 1.6, 1.5, 1.4 and 1.3 in both directions. |
> | Finding PCs, transfer engine, huge folders, LocalSend, page for iPhones | All earlier tests repeated. |
> | Windows user interface | C# and all bindings type-checked. **The changed screens have not been seen on Windows yet.** |
> | Installer script, PowerShell | Compiled with Inno Setup; scripts parsed. |

---

## Build

Double-click **`Setup-AirBridge.bat`** once: it installs the .NET 10 SDK and Visual Studio 2026 Community with the .NET and C++ workloads through winget if they are missing, builds the app and opens the solution. .NET 10 needs Visual Studio 2026 (18.x); an older Visual Studio can stay installed.

Then double-click **`Publish-AirBridge.bat`** (add `arm64` for ARM PCs). Result:

```
dist\AirBridgeLAN-Setup-x64.exe     the installer: copy this one file to the other PC
dist\AirBridgeLAN-x64.zip           the same as a plain folder
dist\SHA256SUMS-x64.txt             checksums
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

`website/` is the same page as `airBridge/` in the portfolio: static, no external requests, fonts of Windows. Both offer `AirBridgeLAN-Setup-x64.exe` from the GitHub release `setup.exe`. For a new version, replace the file in that release; the pages do not have to change.

## What it changes on a PC

| What | When | Undone |
|---|---|---|
| Two firewall rules: incoming connections to AirBridge.exe, only from local networks | Setup option, or the switch in Settings | switch in Settings, uninstall |
| *Without that option:* IP address (only if the link has none), network profile, temporary firewall rules | Transfer Mode on | Transfer Mode off, app closed or gone |
| `%LOCALAPPDATA%\AirBridge`: settings, encrypted log, device key | first start | delete the folder |
| `%ProgramData%\AirBridge`: recovery file, written by the helper only | Transfer Mode on | recovery file removed on restore |
| `HKLM\Software\Classes` entries, and on Windows 11 a small identity package with its self-signed certificate in *Local Computer > Trusted People* | right-click menu added | menu removed or app uninstalled |
| A Wi-Fi network "DIRECT-..-AirBridge" of this PC, or a stay in the phone's one | only during a Quick Share transfer without a common network, or while the direct link is open | by itself, right afterwards |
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
| 1 | Install 1.6 with its Setup on **both** PCs, firewall option ticked, and start it | No UAC prompt from AirBridge. "Transfer Mode Active". Each PC appears on the other within about 10 seconds. |
| 2 | `Get-NetFirewallRule -DisplayName "AirBridge LAN*"` | Two allow rules, group "AirBridge LAN". `Get-NetConnectionProfile` is unchanged. |
| 3 | Settings: switch the firewall option off, start Transfer Mode, answer the UAC prompt with No, then with Yes | "Nothing was changed"; then the mode with "Stop & Revert". Switch the option on again. |
| 3c | One PC with its network socket, the other with a USB-C network adapter, one cable between them, no router; send a folder both ways | Found within about a minute, and the transfer works. The log names the speed of the slower end. |
| 3d | Turn Bluetooth off, start Transfer Mode, choose "Turn on"; then turn Transfer Mode off | Bluetooth goes on, and off again. |
| 3e | Right-click a file, "Send with AirBridge" | The devices of the Transfer Hub, and "Search for more devices". |
| 3a | One PC on Wi-Fi, the other on a cable of the same router | They find each other. |
| 3b | Send your whole user folder | Counter while reading, then progress; locked files are listed as left out. |
| 4 | Drag a folder from Explorer onto the other PC | Same six-digit code on both; after Accept: progress, then "SHA-256 verified". |
| 5 | Copy a screenshot (Win+Shift+S), Ctrl+V in AirBridge, pick the PC; the same with a link | A PNG arrives; the link is shown with Copy and Open. |
| 6 | Phone with LocalSend on the same Wi-Fi: send a photo each way, and a text | Works both ways after accepting. |
| 6a | Android: Share > Quick Share > this PC, and the other way with Quick Share open on the phone | Same four digits; works both ways. |
| 6b | iPhone: scan the code from "iPhone or any phone", send a photo, download one | Works both ways after accepting. |
| 6c | Phone and PC in **different** networks (or the phone's Wi-Fi without a network), Bluetooth on for both: Share > Quick Share > this PC, a video of 100 MB or more | It is found, same four digits; the transfer says "Bluetooth", after some seconds "Direct Wi-Fi", and gets fast. |
| 6d | The same the other way: open Quick Share on the phone, everyone nearby may share | The phone appears as "Nearby, Bluetooth". The PC may leave its Wi-Fi for the transfer and returns to it. |
| 6e | Open the share sheet on the phone and do not choose anything | "A phone nearby" appears in the Transfer Hub. |
| 6f | "Show the code" > "Not in the same Wi-Fi?" with an iPhone | It joins the Wi-Fi with the first code and opens the page with the second. |
| 6g | Explorer > Share > AirBridge LAN (perhaps under "More apps"); the same from Photos and with a page in Edge | The quick panel opens with the item ready to send. |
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
