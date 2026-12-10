<h1 align="center">Access</h1>

<p align="center">
  An unofficial Windscribe client for Windows, built for networks that block standard VPN connections.
</p>

<p align="center">
  <a href="https://github.com/unikqqe/access/releases/latest"><img alt="Latest release" src="https://img.shields.io/github/v/release/unikqqe/access?label=release"></a>
  <a href="LICENSE"><img alt="License: GPL-3.0-or-later" src="https://img.shields.io/badge/license-GPL--3.0--or--later-blue"></a>
  <img alt="Windows 10 and 11, 64-bit" src="https://img.shields.io/badge/Windows-10%20%7C%2011%20(64--bit)-0078D6">
</p>

<h3 align="center">
  <a href="https://github.com/unikqqe/access/releases/latest">Download</a>
  <span> · </span>
  <a href="#install">Install</a>
  <span> · </span>
  <a href="#build-from-source">Build</a>
  <span> · </span>
  <a href="docs/MORE-INFO.md">More info</a>
</h3>

<p align="center">
  <img src="docs/screenshots/connected.png" width="342" alt="Access connected to Warsaw, Poland: the Protected status with the public IP and live speed, a Disconnect button and the server pill">
  <img src="docs/screenshots/light.png" width="342" alt="The same window in the light theme, not connected, with a Connect button">
</p>

## Why Access?

The Windscribe browser extension connects over HTTPS proxies on port 443, so it can work where the desktop app's VPN protocols are blocked, but it only covers one browser. Access uses the same servers for **every app** on your PC, with no proxy settings to change.

- **Whole PC:** browsers, Store apps, command-line tools and launchers.
- **No DNS leaks:** lookups stay inside the proxy.
- **Kill switch:** internet stays blocked if the server stops responding, until it recovers or you disconnect.
- **Private:** your password is never stored.
- **TCP only:** UDP is blocked while connected, so many games and voice or video calls won't work. If the Windscribe desktop app works for you, use that instead.

## Install

You need a Windscribe account and a Windows account that can approve the admin prompt (the app creates a virtual network adapter). No .NET install is needed.

1. Download `Access-<version>-win-x64.zip` from the [latest release](https://github.com/unikqqe/access/releases/latest).
2. Right-click the zip, choose **Extract All**, and pick a folder to keep the app in. Don't run it from inside the zip.
3. Run **Access.exe** and approve the admin prompt.

The app isn't code-signed, so Windows may show **Windows protected your PC**: click **More info**, then **Run anyway**. Each release lists the zip's SHA-256 checksum to compare with `Get-FileHash <zip file>`.

- **Update:** quit Access (right-click its notification-area icon, then **Quit**) and replace the folder with the one from the new zip. Your sign-in is kept.
- **Uninstall:** click **Disconnect** and **Sign out**, quit Access, then delete the `Access` folder and `%APPDATA%\Access`.

## Use

| Sign in | Ready to connect |
| :---: | :---: |
| ![Sign-in screen with username and password fields](docs/screenshots/sign-in.png) | ![Not connected, with Poland · Warsaw picked in the server pill](docs/screenshots/ready.png) |

1. Sign in with your Windscribe username and password. If a puzzle appears, drag the piece into place.
2. Click the server pill at the bottom to open the server wheel. Scroll, drag or use the arrow keys to turn it (or type a name to jump), then click the country in the middle, or press Enter, to see its cities. The wheel starts on the city you last picked there, otherwise the fastest one. Click the city in the middle, or press Enter, to pick it; Esc goes back.
3. Press **Connect**. The window shows **Protected**, your new public IP and live speed.
4. To change servers while connected, pick another one and press **Switch**. The tunnel stays up.
5. Close the window when you're done with it. Access keeps running in the notification area; right-click its icon and choose **Quit** to exit.

| Countries | Cities |
| :---: | :---: |
| ![The server wheel of countries, with Poland in the middle and ping times on the right](docs/screenshots/countries.png) | ![Poland's cities on the wheel, with Warsaw in the middle](docs/screenshots/cities.png) |

The icons along the top are, from the left: **Troubleshoot**, **Reset network**, the light/dark toggle, **Sign out** and your account. The account screen shows your plan, data used this month and this session, and an **Appearance** setting (System, Light or Dark).

| Account | Troubleshoot |
| :---: | :---: |
| ![Account screen in the light theme: plan, data used this month and the Appearance setting](docs/screenshots/account.png) | ![Troubleshoot sheet with Activity, Engine log and Diagnostics tabs](docs/screenshots/troubleshoot.png) |

> [!TIP]
> Turn off the Windscribe extension in Edge while connected, or Edge goes through two proxies.

## Troubleshooting

- **Internet stuck after a crash or forced shutdown:** open Access and click **Reset network** (the circular-arrows icon at the top left). If it won't open, end `sing-box.exe` in Task Manager.
- **"Windscribe desktop app is running":** quit that app first, because its firewall blocks this tunnel.
- **Anything else:** click **Troubleshoot** (the pulse icon at the top left), then **Copy diagnostics**, and paste the result into an [issue](https://github.com/unikqqe/access/issues). Passwords and tokens are removed automatically.

## Build from source

Requires [Git](https://git-scm.com/download/win) and the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0). In PowerShell:

```powershell
git clone https://github.com/unikqqe/access.git
cd access
```

Add the tunnel engine, which isn't stored in this repository: download `sing-box-1.14.4-windows-amd64.zip` from the [sing-box 1.14.4 release](https://github.com/SagerNet/sing-box/releases/tag/v1.14.4), check it against the published SHA-256 with `Get-FileHash`, and copy `sing-box.exe` into the `engine\` folder. Then:

```powershell
powershell -ExecutionPolicy Bypass -File .\publish.ps1        # build into dist\ and add a desktop shortcut
powershell -ExecutionPolicy Bypass -File .\publish.ps1 -Zip   # build the release zip in artifacts\ instead
dotnet test tests\Access.Tests                                # run the tests
```

## More info

[docs/MORE-INFO.md](docs/MORE-INFO.md) has the details: what is and isn't covered (TCP, DNS, UDP), how the kill switch and engines behave, the troubleshooting tabs and log locations, privacy, how Access works, and more build notes.

Access is an independent project, not affiliated with or endorsed by Windscribe or sing-box. It uses Windscribe's private client API with your own account, so it can break if Windscribe changes that API, and Windscribe's terms of service may restrict it.

## License

[GNU General Public License v3.0 or later](LICENSE). It comes with no warranty. Bundled third-party components keep their own licenses; see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
