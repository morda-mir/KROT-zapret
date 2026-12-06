# TG WS Proxy runtime

KROT bundles a console-only Windows x64 build of
[Flowseal/tg-ws-proxy](https://github.com/Flowseal/tg-ws-proxy) `v1.12.0`.

- Upstream commit: `3fc8b9ee984fc36f52d59b2323735dc8d681864d`
- Output: `tg-ws-proxy-v1.12.0/TgWsProxy_console.exe`
- SHA-256: `a64a183db95a280c3041bf841d0936a027b7b72d359f135f920cd9d7c45bf665`
- Python: `3.13.3`
- PyInstaller: `6.16.0`
- cryptography: `46.0.5`
- certifi: `2025.10.5`
- psutil: `7.0.0`
- HTTPX: `0.28.1`
- h2: `4.4.1`

The binary invokes the unmodified upstream console entry point
`proxy.tg_ws_proxy:main`. UI-only modules are excluded from the PyInstaller
bundle because KROT owns the process lifecycle and user interface.

The reproducible build command is documented in
`scripts/build-tg-ws-proxy.ps1`. The upstream MIT license is stored at
`third_party/licenses/TgWsProxy-MIT.txt`.
