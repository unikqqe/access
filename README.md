# Access

Routes your **whole PC** through the same Windscribe servers the Windscribe browser extension uses. Those are HTTPS proxies on port 443, so they work on networks where Windscribe's VPN protocols are blocked.

**[Download the latest release](https://github.com/unikqqe/access/releases/latest)** for 64-bit Windows 10 or 11.

![Access connected to a server, with the status card, public IP, live speed and server list](docs/screenshots/connected.png)

| Sign in | Pick a server |
| --- | --- |
| ![Sign-in screen](docs/screenshots/sign-in.png) | ![Server list with ping times, ready to connect](docs/screenshots/ready.png) |

*⚠️ Access is a vibecoded prototype intended purely for personal use. Please report issues and I'll try fixing them.*

## Why use Access

In some countries, the Windscribe browser extension works fine but the Windscribe desktop app doesn't connect. The difference is in how they connect:

- **The desktop app** uses VPN protocols. Some networks block them.
- **The extension** sends traffic through HTTPS proxy servers on port 443, the port secure websites use, so it can work where those VPN protocols are blocked. But it only covers the browser it's installed in. Your other apps still use your normal, restricted connection.

Access fills that gap. It connects through the same kind of servers as the extension, but for your **whole PC**: other browsers, Store apps, command-line tools and launchers, with no proxy settings to change in each one.

Use it if the extension works for you, the desktop app doesn't, and you need more than your browser. It can't promise to work on every network, and it carries TCP only, so apps that need UDP, such as many games and voice or video calls, may not work (see [What it covers](#what-it-covers)). If the Windscribe desktop app already works for you, use that.

## Install

You need a Windscribe account and an account on the PC that can approve the admin prompt. You don't need to install .NET or anything else.

1. From the [latest release](https://github.com/unikqqe/access/releases/latest), download `Access-<version>-win-x64.zip`.
2. Right-click the zip, choose **Extract All**, and pick a folder where you want to keep the app. Don't run it from inside the zip.
3. Open the extracted `Access` folder, run **Access.exe** and approve the admin prompt. Windows asks for it because the app creates a virtual network adapter.

The app isn't code-signed, so Windows may show **Windows protected your PC** the first time. If you downloaded the zip from this repository, click **More info**, then **Run anyway**. Each release lists the zip's SHA-256 checksum; compare it with the output of `Get-FileHash <zip file>`.

Keep all the extracted files together. For a desktop shortcut, right-click `Access.exe` and choose **Show more options → Send to → Desktop** (on Windows 10, just **Send to → Desktop**).

**Update:** disconnect and quit Access (right-click its icon in the notification area, then **Quit**), then replace the folder with the one from the new zip. Your sign-in and settings are stored separately, so they are kept.

**Uninstall:** click **Disconnect**, then **Sign Out**, and quit Access from its notification-area icon. Delete the `Access` folder, any shortcut you made and `%APPDATA%\Access`.

## Use

1. Sign in with your Windscribe username and password. If Windscribe shows a puzzle, drag the piece into place.
2. Pick a location in the **Servers** list on the right. Ping times are measured automatically, and clicking a country picks its fastest city.
3. Press **Connect**. The button turns into a red **Disconnect** while you are connected. The status card at the lower left shows your new public IP and city, live speed and data used.
   - **To change servers while connected**, pick another one in the list and press **Switch**. The tunnel stays up the whole time. Your traffic stays on the current server until the new one answers, then moves over, so nothing goes out over your normal connection in between. If the new server doesn't answer, you stay where you were.
4. **Turn off the Windscribe extension in Edge** while connected, or Edge goes through two proxies. The app warns you if it sees this.
5. Close the window when you're done with it. Access keeps running in the notification area (the **Show hidden icons** arrow on the taskbar), so the connection stays up and supervised. Click the icon to bring the window back. To exit, right-click the icon and choose **Quit**.

## What it covers

| | |
| --- | --- |
| **TCP** | Covered for every app: browsers, Store apps, command-line tools and launchers. |
| **DNS** | Kept inside the proxy, so it doesn't leak. Apps get a temporary stand-in address and the Windscribe server resolves the real name. Lookups that need a real answer, such as Windows' connectivity check, use DNS over HTTPS through the proxy. |
| **UDP** | **Not covered** (many games, voice and video calls). Windscribe's HTTPS proxies can't carry it, so it is **blocked** while connected to avoid exposing your real IP. Browsers fall back to TCP automatically. |

- **Kill switch:** if the Windscribe server stops responding, internet stays blocked until it recovers. The app fails over between servers in the same city, and you can **Switch** to another city without unblocking. Only **Disconnect** restores your normal connection.
- **Quitting** (right-click the notification-area icon, then **Quit**) while connected asks whether to keep the tunnel running. If you keep it, reopen Access later to disconnect. Closing the window doesn't quit; it only hides the window.
- **How it's built:** two sing-box processes. The *tunnel engine* owns the network adapter, DNS and the kill switch and runs for as long as you're connected. A *server engine* carries traffic to one Windscribe location; switching starts a new one next to it and stops the old one. If a server engine crashes, traffic is blocked until the app restarts it.
- **Limit:** if the tunnel engine itself crashes, traffic goes **direct** until the app restarts it. The restart usually takes a second or two, but it isn't guaranteed. The status reads **Not Protected** the whole time, and the event is logged.

## Troubleshooting

- **Internet stuck after a crash or forced shutdown:** open Access and click **Reset Network** in the top bar. This stops the tunnel and flushes DNS. Without the app, end `sing-box.exe` in Task Manager.
- **"Windscribe desktop app is running":** quit the Windscribe desktop app first, because its firewall would block this tunnel.
- **Anything else:** click **Troubleshoot** in the top bar, or **Show details** on an error.

| Tab | What it shows |
| --- | --- |
| **Activity** | What the app did: sign-in, servers chosen, health checks, failovers and errors. Also saved to `%APPDATA%\Access\access.log`, which rotates at 1 MB to `access.log.old`. |
| **Engine log** | The last 200 lines of the tunnel engine's log (`%APPDATA%\Access\run\sing-box.log`) and of the current server engine's (`sing-box-server-a.log` or `-b.log` in the same folder). |
| **Diagnostics** | App and Windows version, admin status, engine path, version and PID, local ports, the target data center and the IPs its servers resolved to, the last health check, the API domain in use, and the last errors. |

**Reporting a bug:** click **Copy Diagnostics** and paste the result. It includes the diagnostics plus the last 80 lines of both logs. Proxy credentials, the session token and the local API secret are replaced with `***`.

If the app crashes, the full stack trace is written to `access.log`, and a dialog says where to find it. A UI crash never drops the tunnel or the kill switch, because sing-box runs as its own process.

## Privacy

Your Windscribe password is never stored. The saved session is encrypted for your Windows account in `%APPDATA%\Access\secrets.bin`, and **Sign Out** deletes it.

## How it works

Access copies what the extension does:

1. It signs in to Windscribe's API: `AuthToken/login`, then `Session`. If `windscribe.com` is blocked it falls back to `totallyacdn.com`.
2. It gets your proxy credentials (`ServerCredentials`) and the server list.
3. It runs [sing-box](https://github.com/SagerNet/sing-box) 1.14.4 (`engine\sing-box.exe`, GPL-3.0) with a Wintun TUN adapter. Every TCP connection is sent through an HTTPS (TLS) proxy connection to the chosen Windscribe server with that username and password.

Access is an independent project, not affiliated with or endorsed by Windscribe or sing-box. It uses Windscribe's private client API with your own account, so it can break if Windscribe changes that API, and Windscribe's terms of service may restrict it. See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## Build from source

You only need this to change the code. It requires [Git](https://git-scm.com/download/win) and the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0). Run these commands in PowerShell.

1. Get the source:
   ```powershell
   git clone https://github.com/unikqqe/access.git
   cd access
   ```
2. Add the tunnel engine, which isn't stored in this repository. From the [sing-box 1.14.4 release](https://github.com/SagerNet/sing-box/releases/tag/v1.14.4), download `sing-box-1.14.4-windows-amd64.zip`. Compare the output of `Get-FileHash <zip file>` with the SHA-256 checksum published for that file. Then copy `sing-box.exe` from it into the `engine\` folder.
3. Build into `dist\` and add a desktop shortcut (`-NoShortcut` skips the shortcut):
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\publish.ps1
   ```
   `-ExecutionPolicy Bypass` applies to this one run only; Windows blocks local scripts by default. To build the release zip in `artifacts\` instead, add `-Zip`.

Run the tests:

```powershell
dotnet test tests\Access.Tests
```

Without the engine in `engine\`, the app still compiles with `dotnet build`, but it can't connect, Troubleshoot → Diagnostics shows the engine as missing, and `publish.ps1` stops with an error.

To debug with a clean profile, set `ACCESS_DATA_DIR` to another folder before starting Access, for example `$env:ACCESS_DATA_DIR="C:\temp\access-test"`. Access then keeps its session, settings and logs there and ignores the normal profile, including a tunnel that is already running.

## License

Access is licensed under the [GNU General Public License v3.0 or later](LICENSE). It comes with no warranty. Bundled third-party components keep their own licenses; see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
