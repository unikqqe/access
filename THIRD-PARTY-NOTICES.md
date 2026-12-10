# Third-party notices

## sing-box

Access runs [sing-box](https://github.com/SagerNet/sing-box) as a separate process
to create the TUN adapter and route traffic.

- Version: 1.14.4
- License: GNU General Public License v3.0 or later, with an additional clause:
  no derivative work may use the name or imply association with sing-box without prior consent.
  The full text is in [engine/LICENSE](engine/LICENSE).
- Source code: <https://github.com/SagerNet/sing-box> (tag `v1.14.4`)
- Copyright (C) 2022 nekohasekai

The sing-box binary (`engine/sing-box.exe`) is **not** stored in this repository, but the release zip
includes it. To build Access, download the official Windows amd64 release of sing-box 1.14.4 from
<https://github.com/SagerNet/sing-box/releases> and copy `sing-box.exe` into `engine/`.
Verify the download against the checksum published with the release.

If you distribute a build of Access that includes this binary, you must also provide the
corresponding sing-box source (the link above satisfies this when the version matches) and
keep `engine/LICENSE` with the binary. Access copies it as `engine/LICENSE.sing-box.txt`.

Access is an independent project. It is not affiliated with or endorsed by sing-box or Windscribe.

## Geist fonts

The interface uses Geist (Light, Regular, Medium and SemiBold), embedded from `src/Access/Assets/Fonts/`.

- Version: 1.9.2 (npm package `geist`)
- License: SIL Open Font License 1.1. The full text is in
  [src/Access/Assets/Fonts/OFL.txt](src/Access/Assets/Fonts/OFL.txt).
- Source: <https://github.com/vercel/geist-font>
- Copyright (c) 2023 Vercel, in collaboration with basement.studio

## Country flags

The flags in `src/Access/Assets/Flags/` are simplified SVG drawings made for this project; emblems and coats
of arms are reduced to simple shapes. National flags themselves are in the public domain.

## Windscribe

Access talks to Windscribe's private client API the same way Windscribe's browser extension does,
using your own Windscribe account. It is unofficial, can break if Windscribe changes that API, and
may be restricted by Windscribe's terms of service. Windscribe is a trademark of its owner.
