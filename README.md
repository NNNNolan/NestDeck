# NestDeck

English | [简体中文](README.zh-CN.md) | [Download](https://github.com/NNNNolan/NestDeck/releases) | [Changelog](CHANGELOG.md)

NestDeck is a cross-platform SSH, SFTP, RDP, and VNC client with local terminals, SSH tunnels, and container management for Docker and Podman. It uses .NET 11, Avalonia, and TKCode.Arc.

## Upgrading from Remote

**For your first desktop upgrade, quit Remote, download and install NestDeck manually, then open it once.** The old updater looks for packages under their previous names. NestDeck reuses your hosts, settings, and saved credentials. If Remote was set to launch at login, NestDeck migrates that setting on Linux system packages and on Windows installations in the original directory.

## Screenshots

These desktop screenshots use demo hosts, simulated connections, and sample files.

![NestDeck host library with grouped SSH and RDP hosts](pages/assets/hosts-dark.png)

<details>
<summary>SSH terminal and live monitoring</summary>

![SSH terminal with resource and network charts](pages/assets/terminal-dark.png)

</details>

<details>
<summary>RDP remote desktop</summary>

![NestDeck RDP session displaying a simulated Windows desktop](pages/assets/rdp-dark.png)

</details>

<details>
<summary>SFTP file browser</summary>

![SFTP directory tree and file list below an SSH terminal](pages/assets/files-dark.png)

</details>

<details>
<summary>Container management</summary>

![Container status, images, and port mappings](pages/assets/containers-dark.png)

</details>

## Desktop

The Windows, Linux, and macOS releases include self-contained installers and portable packages for x64 and ARM64.

- **Hosts and sessions** Import host profiles from other clients, launch sessions from quick search, split terminals into panes, and drag tabs to reorder them.
- **Local terminals** Choose an installed shell when you add a local host. Opening the same profile again starts a separate terminal in a new tab.
- **SSH** Connect through up to eight jump hosts and one SOCKS5 or HTTP CONNECT proxy. You can save proxy credentials with the host.
- **SSH tunnels** Save local, remote, and dynamic SOCKS5 forwarding rules. Name a tunnel, start it automatically on connection, or control it from the session toolbar.
- **Files and containers** Browse remote directories and queue SFTP transfers. After connecting over SSH, NestDeck detects Docker or Podman so you can manage containers from the same session.
- **Other connections** Access remote desktops over RDP or VNC and connect to devices over Telnet or a serial port.
- **Monitoring and AI** View SSH metrics and event logs or work with the built-in AI assistant.

### Read-only MCP server

Open **Settings → MCP** to copy a JSON or TOML configuration. Both stdio (`--mcp`) and the loopback HTTP server expose the application version and an anonymized host inventory. The HTTP server also reports the connection state of open tabs and the SSH metrics and container statistics already collected by the desktop app.

## Android and iOS

Manage hosts, switch between SSH and RDP sessions, browse and transfer files over SFTP, and use the AI assistant. Install the APK on Android. Sign the ARM64 IPA before installing it on iOS.

## Data and credentials

NestDeck keeps desktop data in the original `Remote` directory.

| System | Data directory | Main database |
| --- | --- | --- |
| Windows | `%LOCALAPPDATA%\Remote` | `%LOCALAPPDATA%\Remote\remote.db` |
| Linux | `${XDG_DATA_HOME:-$HOME/.local/share}/Remote` | `${XDG_DATA_HOME:-$HOME/.local/share}/Remote/remote.db` |
| macOS | `~/Library/Application Support/Remote` | `~/Library/Application Support/Remote/remote.db` |

- `remote.db` stores hosts, trusted host keys, event logs, and redacted AI history.
- `appearance.json` stores theme, language, shortcut, and font preferences.
- `ai-settings.json` stores non-sensitive AI settings.
- `close-behavior.json` stores what happens when you close the window.

Windows uses Credential Manager for SSH passwords, proxy passwords, and API keys. Linux uses Secret Service via `secret-tool`. Android and iOS retain the application ID `com.tkcode.remote`.

## Build and run

Use .NET SDK `11.0.100` or a later patch in the same feature band. Run the desktop app from the repository root.

```powershell
dotnet run --project src/NestDeck/NestDeck.csproj
```

The full solution also requires the Android and iOS workloads. For SSH loopback tests, install Node.js and set `REMOTE_SSH2_MODULE` as described in the [fixture guide](tests/NestDeck.IntegrationTests/Fixtures/README.md).

```powershell
dotnet restore NestDeck.slnx --disable-parallel
dotnet build NestDeck.slnx --no-restore --disable-build-servers -maxcpucount:1 -p:UseSharedCompilation=false
dotnet test NestDeck.slnx --no-build --no-restore -maxcpucount:1 -- RunConfiguration.MaxCpuCount=1
```

## Project layout

The [solution](NestDeck.slnx) opens with the [NestDeck desktop project](src/NestDeck/NestDeck.csproj) at the top level. The other projects are grouped into shared libraries, protocols, mobile apps, and tests.

| Path | Purpose |
| --- | --- |
| `src/NestDeck` | Desktop entry point, Avalonia views, system tray and updater |
| `src/NestDeck.Mobile` | Shared Android and iOS views and platform interfaces |
| `src/NestDeck.Android`, `src/NestDeck.iOS` | Mobile entry points and OS integration |
| `src/NestDeck.Core` | Shared models and interfaces |
| `src/NestDeck.Services` | Application services and session coordination |
| `src/NestDeck.Data` | SQLite persistence |
| `src/NestDeck.Security` | Host key verification and system credential storage |
| `src/NestDeck.Importers` | Host configuration importers |
| `src/Protocols/NestDeck.Protocols.{Ssh,Rdp,Vnc}` | SSH, SFTP, RDP and VNC protocol implementations |
| `src/NestDeck.Ssh`, `src/NestDeck.Sftp` | SSH sessions, terminal integration and remote file operations |
| `src/NestDeck.Rdp`, `src/NestDeck.Vnc` | Remote desktop sessions, certificates and clipboard integration |
| `src/NestDeck.Terminal` | Telnet and serial sessions |
| `src/NestDeck.Transfers` | Upload and download queues |
| `src/NestDeck.AI` | AI client and conversation history |
| `tests` | Module, UI and integration tests, including `NestDeck.IntegrationTests` |
| `build`, `scripts` | Packaging, verification and release scripts |

## Packaging

Desktop builds use Native AOT and run without a separate .NET installation. The executable embeds native libraries, verifies them at startup, and extracts them to a per-user cache. Build each target on its host operating system with the native toolchain.

| System | RID | Executable |
| --- | --- | --- |
| Windows x64 | `win-x64` | `NestDeck-win-x64.exe` |
| Windows ARM64 | `win-arm64` | `NestDeck-win-arm64.exe` |
| Linux x64 | `linux-x64` | `NestDeck-linux-x64` |
| Linux ARM64 | `linux-arm64` | `NestDeck-linux-arm64` |
| macOS Intel | `osx-x64` | `NestDeck-osx-x64` |
| macOS Apple silicon | `osx-arm64` | `NestDeck-osx-arm64` |

For example, publish a Windows x64 build locally with PowerShell.

```powershell
./scripts/publish.ps1 -RuntimeIdentifier win-x64 -Version 1.2.3
```

The script copies the executable to `artifacts/release` and runs `--smoke-test` there to check host profiles, the native terminal, appearance settings, and window initialization.

- **Windows** Install the Visual Studio desktop development tools for C++.
- **Linux** Install Clang and zlib development packages for the build, and X11 and Fontconfig for the desktop app. For a headless build, run `xvfb-run -a pwsh -NoProfile -File scripts/publish.ps1 -RuntimeIdentifier linux-x64 -Version 1.2.3`.
- **macOS** Install the Xcode command line tools.

Release assets include the version in their filenames. These examples use `1.2.3`.

| Platform | Release assets |
| --- | --- |
| Windows | `NestDeck-1.2.3-online-setup.exe`, `NestDeck-1.2.3-win-{x64,arm64}-setup.exe`, `NestDeck-1.2.3-win-{x64,arm64}.zip` |
| Linux | `nestdeck-1.2.3-1.{x86_64,aarch64}.rpm`, `nestdeck_1.2.3_{amd64,arm64}.deb`, `NestDeck-1.2.3-{x86_64,aarch64}.AppImage`, `NestDeck-1.2.3-linux-{x64,arm64}.tar.gz` |
| macOS | `NestDeck-1.2.3-osx-{x64,arm64}.dmg`, `NestDeck-1.2.3-osx-{x64,arm64}.tar.gz` |
| Android | `NestDeck-1.2.3-android.apk` |
| iOS | `NestDeck-1.2.3-ios-arm64-unsigned.ipa` (sign before installing) |

The Windows installer uses Inno Setup and installs per user. The online installer downloads the matching ZIP for the system architecture and checks its SHA-256 digest. The offline installer includes the executable. Uninstalling keeps the data in `%LOCALAPPDATA%\Remote`.

Linux system packages add a desktop entry and the `nestdeck` command, retaining the `remote` package identity and command alias. Mark the AppImage as executable or extract the tarball and run `./nestdeck`. On macOS, drag `NestDeck.app` from the DMG into Applications. The app uses an ad hoc signature and is not notarized by Apple.

Build a Windows installer locally with PowerShell.

```powershell
./scripts/write-licenses.ps1
$iscc = ./scripts/install-inno.ps1
./scripts/package-windows.ps1 -Version 1.2.3 -RuntimeIdentifier win-x64 -BinaryPath artifacts/release/NestDeck-win-x64.exe -OutputDirectory artifacts/release -IsccPath $iscc
```

For Linux and macOS, first run `./scripts/write-licenses.ps1` and `python3 scripts/export-icon.py src/NestDeck/Assets/NestDeck.ico artifacts/package-assets/NestDeck.png`.

- **Linux** Run `bash build/linux-packages/build.sh 1.2.3 linux-x64 artifacts/release/NestDeck-linux-x64 artifacts/release`. Packaging requires rpm, desktop-file-utils, curl, Python 3, and dpkg-deb. The script verifies downloaded AppImage tools against pinned hashes.
- **macOS** Run `bash scripts/package-macos.sh 1.2.3 osx-arm64 artifacts/release/NestDeck-osx-arm64 artifacts/release`.

A `win-x86` build requires a matching native terminal library from `TKCode.Arc.Terminal`. Current desktop releases target x64 and ARM64.

## GitHub releases

The [release workflow](.github/workflows/release.yml) runs when you push a `v*` tag. It checks that the tagged commit belongs to the history of `master` and uses the tag without the leading `v` as the application version. After building and smoke-testing six desktop targets, it verifies and publishes 17 desktop packages, the Android APK, `LICENSES.txt` and `SHA256SUMS.txt`.

The [iOS workflow](.github/workflows/release-ios.yml) then builds an unsigned ARM64 IPA, attaches it to the same release and updates the checksums and download table. It retries twice if GitHub cannot allocate a runner. [Recovery instructions](changelogs/README.md#english)

```powershell
git tag v1.2.3
git push origin v1.2.3
```

For the example above, the workflow reads bilingual release notes from `changelogs/release-notes-1.2.3.md`. If the file is absent, it generates notes from the commits since the previous release. [Release notes guide](changelogs/README.md)

## Upstream projects and licenses

NestDeck uses the [MIT license](LICENSE). The three protocol libraries live in this repository and build with the applications through `ProjectReference`. Third-party code and assets retain their own licenses.

| Local library | Upstream source | License and notices |
| --- | --- | --- |
| `NestDeck.Protocols.Ssh` (including SFTP) | [joesdu/VelaShell SSH library, cee32a0](https://github.com/joesdu/VelaShell/tree/cee32a0db41fc213e67aa35503351682f584b442/src/VelaShell.Ssh) | [MIT](src/Protocols/NestDeck.Protocols.Ssh/LICENSE) and [NOTICE](src/Protocols/NestDeck.Protocols.Ssh/NOTICE.md) |
| `NestDeck.Protocols.Rdp` | [VelaShell/velashell-plugins RDP library, afd9ab0](https://github.com/VelaShell/velashell-plugins/tree/afd9ab0907e9591a25c2cad8dd02b1e99fc5697c/src/VelaShell.Rdp) | [MIT](src/Protocols/NestDeck.Protocols.Rdp/LICENSE) and [third-party notices](src/Protocols/NestDeck.Protocols.Rdp/THIRD-PARTY-NOTICES.txt) |
| `NestDeck.Protocols.Vnc` | [VelaShell/velashell-plugins VNC library, afd9ab0](https://github.com/VelaShell/velashell-plugins/tree/afd9ab0907e9591a25c2cad8dd02b1e99fc5697c/src/VelaShell.Vnc) | [MIT](src/Protocols/NestDeck.Protocols.Vnc/LICENSE) |

The standalone SSH library uses the MIT license. Its upstream host application uses the AGPL. Paths beginning with `spec/` and `design/` in SSH comments are relative to the [SSH documentation directory](https://github.com/VelaShell/velashell-docs/tree/main/zh/ssh).

The RDP graphics decoder retains FreeRDP's Apache-2.0 license and third-party notices, including those from Microsoft. The clipboard integration references `RdpClipboardCodec.cs` and `RdpClipboardFiles.cs` from the [same plugin revision](https://github.com/VelaShell/velashell-plugins/tree/afd9ab0907e9591a25c2cad8dd02b1e99fc5697c/plugins/VelaShell.Plugin.Rdp).

Desktop installers and portable packages include copyright and license notices in `LICENSES.txt`.
