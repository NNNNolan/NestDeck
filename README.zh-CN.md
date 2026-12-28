# NestDeck

[English](README.md) | 简体中文 | [下载版本](https://github.com/NNNNolan/NestDeck/releases) | [更新日志](CHANGELOG.md#简体中文)

NestDeck 是一款跨平台的 SSH、SFTP、RDP 和 VNC 客户端，集成本地终端、SSH 隧道以及 Docker 和 Podman 容器管理。项目使用 .NET 11、Avalonia 和 TKCode.Arc 开发。

## 从 Remote 升级

**首次升级桌面版时，请先退出 Remote，手动下载安装 NestDeck 并启动一次。** 旧版按原文件名查找安装包。NestDeck 会沿用原有的主机库、设置和凭据。Windows 安装到原目录或使用 Linux 系统包时，首次启动会迁移已启用的登录自启项。

## 界面预览

以下桌面端截图使用演示主机、模拟连接和示例文件。

![NestDeck 主机库中的 SSH 和 RDP 主机分组](pages/assets/hosts-dark.png)

<details>
<summary>SSH 终端与实时监控</summary>

![SSH 终端及主机资源与网络趋势](pages/assets/terminal-dark.png)

</details>

<details>
<summary>RDP 远程桌面</summary>

![NestDeck 的 RDP 会话显示模拟 Windows 桌面](pages/assets/rdp-dark.png)

</details>

<details>
<summary>SFTP 文件浏览</summary>

![SSH 终端下方的 SFTP 目录树和文件列表](pages/assets/files-dark.png)

</details>

<details>
<summary>容器管理</summary>

![容器运行状态、镜像与端口映射](pages/assets/containers-dark.png)

</details>

## 桌面端

Windows、Linux 和 macOS 版支持 x64 和 ARM64。安装包和便携包均可独立运行。

- **主机与会话** 导入常见客户端的主机配置，快速启动会话，拆分终端窗格，拖动标签页调整顺序。
- **本地终端** 在主机库中选择本机已安装的 Shell。每次打开同一条 Local 配置都会新建独立标签页。
- **SSH** 通过最多 8 台跳板机连接目标主机。每条连接链可配置一个 SOCKS5 或 HTTP CONNECT 代理，代理密码可随主机保存。
- **SSH 隧道** 保存本地转发、远程转发和动态 SOCKS5 转发规则。可为隧道命名、设置连接时启动，或在会话工具栏中手动启停。
- **文件与容器** 使用 SFTP 浏览远程目录、管理上传和下载队列。SSH 连接后自动识别 Docker 或 Podman，可在容器面板查看和管理容器。
- **其他连接** 通过 RDP 或 VNC 访问远程桌面，使用 Telnet 或串口终端连接设备。
- **监控与 AI** 查看 SSH 监控指标和事件日志，使用内置 AI 助手。

### 只读 MCP 服务

在“设置”中选择 MCP，可复制 JSON 或 TOML 配置。通过 stdio 启动 NestDeck（`--mcp`）或开启仅限本机访问的 HTTP 服务，都可以查询应用版本和脱敏主机清单。HTTP 服务还可以查询当前标签页的连接状态、已采集的 SSH 监控指标和容器统计。

## Android 和 iOS

移动端支持管理主机、切换 SSH 和 RDP 会话、通过 SFTP 浏览和传输文件，以及使用 AI 助手。Android 提供 APK。iOS 提供 ARM64 IPA，安装前需要自行签名。

## 数据位置

桌面数据继续存放在 `LocalApplicationData/Remote`。主数据库名为 `remote.db`。

| 系统 | 数据目录 | 主数据库 |
| --- | --- | --- |
| Windows | `%LOCALAPPDATA%\Remote` | `%LOCALAPPDATA%\Remote\remote.db` |
| Linux | `${XDG_DATA_HOME:-$HOME/.local/share}/Remote` | `${XDG_DATA_HOME:-$HOME/.local/share}/Remote/remote.db` |
| macOS | `~/Library/Application Support/Remote` | `~/Library/Application Support/Remote/remote.db` |

- `remote.db` 保存主机、主机密钥信任、事件日志和脱敏 AI 历史。
- `appearance.json` 保存主题、语言、快捷键和字体偏好。
- `ai-settings.json` 保存 AI 非秘密配置。
- `close-behavior.json` 保存关闭窗口偏好。

Windows 使用凭据管理器保存 SSH 密码、代理密码和 API Key。Linux 通过 `secret-tool` 使用 Secret Service。Android 和 iOS 沿用原应用标识 `com.tkcode.remote`。

## 构建与运行

桌面端需要 .NET SDK `11.0.100` 或同一功能带的更新补丁版。执行以下命令可直接启动桌面应用。

```powershell
dotnet run --project src/NestDeck/NestDeck.csproj
```

完整解决方案还需要 Android 和 iOS 工作负载。运行 SSH 环回测试时，按说明配置 Node.js 和 `REMOTE_SSH2_MODULE`。[环回测试说明](tests/NestDeck.IntegrationTests/Fixtures/README.md)

```powershell
dotnet restore NestDeck.slnx --disable-parallel
dotnet build NestDeck.slnx --no-restore --disable-build-servers -maxcpucount:1 -p:UseSharedCompilation=false
dotnet test NestDeck.slnx --no-build --no-restore -maxcpucount:1 -- RunConfiguration.MaxCpuCount=1
```

## 工程结构

解决方案将桌面启动项目 `NestDeck` 放在顶层。其余项目按共享库、协议、移动端和测试分组。[解决方案](NestDeck.slnx) | [PC 启动项目](src/NestDeck/NestDeck.csproj)

| 路径 | 内容 |
| --- | --- |
| `src/NestDeck` | PC 启动入口、Avalonia 桌面界面、托盘和更新器 |
| `src/NestDeck.Mobile` | Android 和 iOS 共用的界面及平台接口 |
| `src/NestDeck.Android`、`src/NestDeck.iOS` | 移动端启动项目及系统集成 |
| `src/NestDeck.Core` | 共享模型与接口 |
| `src/NestDeck.Services` | 应用服务和业务编排 |
| `src/NestDeck.Data` | SQLite 持久化 |
| `src/NestDeck.Security` | 主机密钥校验和系统凭据存储 |
| `src/NestDeck.Importers` | 主机配置导入 |
| `src/Protocols/NestDeck.Protocols.{Ssh,Rdp,Vnc}` | SSH、SFTP、RDP 和 VNC 协议实现 |
| `src/NestDeck.Ssh`、`src/NestDeck.Sftp` | SSH 会话、终端适配和远程文件操作 |
| `src/NestDeck.Rdp`、`src/NestDeck.Vnc` | 远程桌面会话、证书和剪贴板集成 |
| `src/NestDeck.Terminal` | Telnet 和串口会话 |
| `src/NestDeck.Transfers` | 上传下载队列 |
| `src/NestDeck.AI` | AI 客户端和历史记录 |
| `tests` | 模块测试、界面测试及 `NestDeck.IntegrationTests` |
| `build`、`scripts` | 各平台打包、校验和发布脚本 |

## 平台打包

桌面发布使用 Native AOT 单文件，无需安装 .NET。第三方原生库嵌入可执行文件，启动时校验并释放到用户缓存。每个平台必须在对应系统的原生工具链上编译。

| 系统 | RID | 包内单文件主程序 |
| --- | --- | --- |
| Windows x64 | `win-x64` | `NestDeck-win-x64.exe` |
| Windows ARM64 | `win-arm64` | `NestDeck-win-arm64.exe` |
| Linux x64 | `linux-x64` | `NestDeck-linux-x64` |
| Linux ARM64 | `linux-arm64` | `NestDeck-linux-arm64` |
| macOS Intel | `osx-x64` | `NestDeck-osx-x64` |
| macOS Apple 芯片 | `osx-arm64` | `NestDeck-osx-arm64` |

本机打包示例

```powershell
./scripts/publish.ps1 -RuntimeIdentifier win-x64 -Version 1.2.3
```

脚本将单个可执行文件复制到 `artifacts/release`，从该位置运行 `--smoke-test`，验证主机配置、原生终端、外观设置和真实窗口初始化。Linux 构建需要 clang 和 zlib 开发包，运行桌面需要 X11 和 Fontconfig。无显示环境的打包验证使用 `xvfb-run -a pwsh -NoProfile -File scripts/publish.ps1 -RuntimeIdentifier linux-x64 -Version 1.2.3`。Windows 需要 Visual Studio C++ 桌面开发工具，macOS 需要 Xcode 命令行工具。

各平台的发布附件以版本号命名，下表以 `1.2.3` 为例。

| 平台 | Release 附件 |
| --- | --- |
| Windows | `NestDeck-1.2.3-online-setup.exe`，`NestDeck-1.2.3-win-{x64,arm64}-setup.exe`，`NestDeck-1.2.3-win-{x64,arm64}.zip` |
| Linux | `nestdeck-1.2.3-1.{x86_64,aarch64}.rpm`，`nestdeck_1.2.3_{amd64,arm64}.deb`，`NestDeck-1.2.3-{x86_64,aarch64}.AppImage`，`NestDeck-1.2.3-linux-{x64,arm64}.tar.gz` |
| macOS | `NestDeck-1.2.3-osx-{x64,arm64}.dmg`，`NestDeck-1.2.3-osx-{x64,arm64}.tar.gz` |
| Android | `NestDeck-1.2.3-android.apk` |
| iOS | `NestDeck-1.2.3-ios-arm64-unsigned.ipa`，安装前需要签名 |

Windows 安装器使用 Inno Setup，按用户安装并创建快捷方式与卸载入口。在线安装器按系统架构下载同版本 ZIP，并验证编译时记录的 SHA256。离线安装器内置主程序。卸载保留 `%LOCALAPPDATA%\Remote` 中的数据。Linux 系统包提供 `nestdeck` 命令和桌面入口，保留 `remote` 包标识及命令链接。AppImage 添加执行权限后运行，tar.gz 解压后进入目录执行 `./nestdeck`。macOS 的 DMG 包含 `NestDeck.app` 与 Applications 拖放入口，使用 ad hoc 签名，未进行 Apple 公证。

本机生成 Windows 安装包

```powershell
./scripts/write-licenses.ps1
$iscc = ./scripts/install-inno.ps1
./scripts/package-windows.ps1 -Version 1.2.3 -RuntimeIdentifier win-x64 -BinaryPath artifacts/release/NestDeck-win-x64.exe -OutputDirectory artifacts/release -IsccPath $iscc
```

Linux 运行 `bash build/linux-packages/build.sh 1.2.3 linux-x64 artifacts/release/NestDeck-linux-x64 artifacts/release`，macOS 运行 `bash scripts/package-macos.sh 1.2.3 osx-arm64 artifacts/release/NestDeck-osx-arm64 artifacts/release`。两者均需先运行 `./scripts/write-licenses.ps1` 和 `python3 scripts/export-icon.py src/NestDeck/Assets/NestDeck.ico artifacts/package-assets/NestDeck.png`。Linux 打包额外需要 rpm、desktop-file-utils、curl、python3 和 dpkg-deb。AppImage 工具由脚本下载固定版本并验证校验和。

`win-x86` 构建需要 `TKCode.Arc.Terminal` 提供对应的原生终端库。当前发行包面向 x64 和 ARM64。

## GitHub Release

[发布工作流](.github/workflows/release.yml)监听 `v*` 标签推送，校验标签提交属于 `master` 历史，并去掉 `v` 作为应用版本号。六个桌面目标完成 AOT 编译和单文件 smoke 验证后，工作流核对 17 个桌面包、Android APK、`LICENSES.txt` 和 `SHA256SUMS.txt`，公开带更新日志的 Release。

[iOS 工作流](.github/workflows/release-ios.yml)随后独立构建未签名的 ARM64 IPA，上传到同一版本并更新校验和与下载表。GitHub 未能分配运行器时自动重试两次。[手动恢复发布](changelogs/README.md#简体中文)

```powershell
git tag v1.2.3
git push origin v1.2.3
```

工作流优先读取 `changelogs/release-notes-1.2.3.md` 中的中英文更新说明。缺少文件时，工作流会根据上一版本到当前标签的提交生成更新日志。[更新日志说明](changelogs/README.md#简体中文)

## 上游参考与许可

NestDeck 采用 MIT 许可证。三个协议库在本仓库维护，由各端通过 `ProjectReference` 一起构建。第三方代码与资源遵循各自的许可条款。[项目许可](LICENSE)

| 本地库 | 参考来源 | 许可与声明 |
| --- | --- | --- |
| `NestDeck.Protocols.Ssh`（含 SFTP） | [joesdu/VelaShell 的独立 SSH 库，cee32a0](https://github.com/joesdu/VelaShell/tree/cee32a0db41fc213e67aa35503351682f584b442/src/VelaShell.Ssh) | [MIT](src/Protocols/NestDeck.Protocols.Ssh/LICENSE) 和 [NOTICE](src/Protocols/NestDeck.Protocols.Ssh/NOTICE.md) |
| `NestDeck.Protocols.Rdp` | [VelaShell/velashell-plugins 的 RDP 库，afd9ab0](https://github.com/VelaShell/velashell-plugins/tree/afd9ab0907e9591a25c2cad8dd02b1e99fc5697c/src/VelaShell.Rdp) | [MIT](src/Protocols/NestDeck.Protocols.Rdp/LICENSE) 和 [第三方声明](src/Protocols/NestDeck.Protocols.Rdp/THIRD-PARTY-NOTICES.txt) |
| `NestDeck.Protocols.Vnc` | [VelaShell/velashell-plugins 的 VNC 库，afd9ab0](https://github.com/VelaShell/velashell-plugins/tree/afd9ab0907e9591a25c2cad8dd02b1e99fc5697c/src/VelaShell.Vnc) | [MIT](src/Protocols/NestDeck.Protocols.Vnc/LICENSE) |

SSH 的 MIT 许可适用于表中的独立子库，宿主项目采用 AGPL 许可。SSH 源码注释中的 `spec/` 和 `design/` 路径以协议文档的 `zh/ssh` 目录为基准。[SSH 协议文档](https://github.com/VelaShell/velashell-docs/tree/main/zh/ssh)

RDP 图形解码保留 FreeRDP 的 Apache-2.0 许可和 Microsoft 等第三方声明。RDP 剪贴板适配参考插件仓库同一提交的 `RdpClipboardCodec.cs` 和 `RdpClipboardFiles.cs`。[剪贴板参考实现](https://github.com/VelaShell/velashell-plugins/tree/afd9ab0907e9591a25c2cad8dd02b1e99fc5697c/plugins/VelaShell.Plugin.Rdp)

桌面安装包与便携包通过 `LICENSES.txt` 携带版权和许可声明。
