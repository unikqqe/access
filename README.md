# Access

Routes your **whole PC** through the same Windscribe servers the Windscribe browser extension uses. Those are HTTPS proxies on port 443, so they work on networks where Windscribe's VPN protocols are blocked.

## Use
1. Open **Access** (desktop shortcut or `dist\Access.exe`). Windows asks for admin, because the app creates a virtual network adapter.
2. Sign in with your Windscribe username and password. If Windscribe shows a puzzle, drag the piece into place.
3. Pick a location on the right. Ping times are measured automatically, and clicking a country picks its fastest city. Then press **Connect**.
4. The left panel shows your new public IP and city, live speed and data used.
5. **Turn off the Windscribe extension in Edge** while connected, or Edge goes through two proxies. The app warns you if it sees this.

## What it does and doesn't cover
- **Covered:** all TCP traffic from every app (browsers, Store apps, command-line tools, launchers). DNS is resolved over HTTPS through the proxy, so it doesn't leak.
- **Not covered: UDP** (many games, voice/video calls). Windscribe's HTTPS proxies can't carry it, so it is **blocked** while connected to avoid exposing your real IP. Browsers fall back to TCP automatically.
- **Kill switch:** if the Windscribe server stops responding, internet stays blocked until it recovers. The app fails over between servers in the same city. Only **Disconnect** restores your normal connection.
- **Closing the window** while connected asks whether to keep the tunnel running. If you keep it, reopen Access later to disconnect.
- **Limit:** if the engine process itself crashes, traffic goes **direct** until the app restarts it. The restart usually takes a second or two, but it isn't guaranteed. The status turns red, **NOT PROTECTED**, the whole time, and the event is logged.

## Troubleshooting
- **Internet stuck after a crash or forced shutdown:** open Access and click **Reset network**. This stops the tunnel and flushes DNS. Without the app, end `sing-box.exe` in Task Manager.
- **"Windscribe desktop app is running":** quit the Windscribe desktop app first, because its firewall would block this tunnel.
- **Logs:** click **Log** in the app. The engine log is at `%APPDATA%\Access\run\sing-box.log`.
- **Sign out** deletes the saved session. Data is stored encrypted for your Windows account in `%APPDATA%\Access\secrets.bin`. Your password is never stored.

## How it works
The app copies what the extension does:
1. It signs in to Windscribe's API: `AuthToken/login` then `Session`. If `windscribe.com` is blocked it falls back to `totallyacdn.com`.
2. It gets your proxy credentials (`ServerCredentials`) and the server list.
3. It runs [sing-box](https://github.com/SagerNet/sing-box) 1.14.4 (`engine\sing-box.exe`, GPL-3.0) with a Wintun TUN adapter. Every TCP connection is sent through an HTTPS (TLS) proxy connection to the chosen Windscribe server with that username and password.

Note: this uses Windscribe's private client API the way their extension does, with your own account. It can break if Windscribe changes that API.

## Build
```
dotnet test
.\publish.ps1
```
