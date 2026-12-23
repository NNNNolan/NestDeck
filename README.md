# Remote

Remote 是一个基于 .NET 11、Avalonia 和 TKCode.Arc 的 SSH/RDP 桌面管理工具。SSH 工作区以终端为主，文件、Docker、监控、AI 和分屏功能按需展开；RDP 提供远程桌面会话。

版本改动见 [更新日志](CHANGELOG.md)。

## 功能

- 主机库与常见客户端配置导入
- SSH 终端、分屏和快速启动
- SFTP 文件浏览与传输队列
- Docker 容器查看和常用操作
- 会话监控、事件日志和 AI 助手
- RDP 远程桌面与组合键操作

## 数据位置

应用数据统一存放在 `LocalApplicationData/Remote`。主数据库名为 `remote.db`。

| 系统 | 数据目录 | 主数据库 |
| --- | --- | --- |
| Windows | `%LOCALAPPDATA%\Remote` | `%LOCALAPPDATA%\Remote\remote.db` |
| Linux | `${XDG_DATA_HOME:-$HOME/.local/share}/Remote` | `${XDG_DATA_HOME:-$HOME/.local/share}/Remote/remote.db` |
| macOS | `~/Library/Application Support/Remote` | `~/Library/Application Support/Remote/remote.db` |

同目录下的文件用途如下。

- `remote.db` 保存主机、主机密钥信任、事件日志和脱敏 AI 历史。
- `appearance.json` 保存主题、语言、快捷键和登录自启偏好。
- `ai-settings.json` 保存 AI 非秘密配置。
- `close-behavior.json` 保存关闭窗口偏好。

SSH 密码、API Key 等敏感值只写入 Windows Credential Manager 或 Linux Secret Service，不进入数据库和 JSON 文件。

## 工程结构

| 路径 | 内容 |
| --- | --- |
| `src/Remote.UI` | Avalonia 桌面界面、启动入口和依赖注入 |
| `src/Remote.Services` | 应用服务和业务编排 |
| `src/Remote.Core` | 共享模型与接口 |
| `src/Remote.Data` | SQLite 持久化 |
| `src/Remote.Security` | 主机密钥校验和系统凭据存储 |
| `src/Remote.Importers` | 主机配置导入 |
| `src/Remote.Ssh` | VelaShell SSH 会话与终端适配 |
| `src/Remote.Sftp` | 基于 VelaShell SSH 的 SFTP 文件操作 |
| `src/Remote.Rdp` | VelaShell RDP 会话适配与证书、剪贴板集成 |
| `src/Remote.Transfers` | 上传下载队列 |
| `src/Remote.AI` | AI 客户端和历史记录 |
| `tests` | 模块测试与 `Remote.IntegrationTests` |
| `vendor/velashell` | 固定上游提交的 MIT SSH、SFTP 和 RDP 协议源码与许可声明 |
| `docs` | 需求、详细设计和界面原型 |
| `project` | 外部参考项目，不参与当前解决方案构建 |

## 上游与许可

Remote 采用 [MIT 许可证](LICENSE)。仓库中的第三方代码和资源遵循各自的许可条款。

SSH、SFTP 和 RDP 使用 VelaShell 的 C# 协议实现。源码迁入 `vendor/velashell`，固定到以下上游提交，通过 `ProjectReference` 随应用编译，不依赖 `project` 参考目录。

| 模块 | 上游仓库与源码路径 | 固定提交 | 本地目录 |
| --- | --- | --- | --- |
| SSH / SFTP | [joesdu/VelaShell](https://github.com/joesdu/VelaShell) 的 `src/VelaShell.Ssh` | [`cee32a0db41fc213e67aa35503351682f584b442`](https://github.com/joesdu/VelaShell/commit/cee32a0db41fc213e67aa35503351682f584b442) | `vendor/velashell/ssh` |
| RDP | [VelaShell/velashell-plugins](https://github.com/VelaShell/velashell-plugins) 的 `src/VelaShell.Rdp` | [`afd9ab0907e9591a25c2cad8dd02b1e99fc5697c`](https://github.com/VelaShell/velashell-plugins/commit/afd9ab0907e9591a25c2cad8dd02b1e99fc5697c) | `vendor/velashell/rdp` |

Remote 的 SSH、SFTP 和 RDP 工程负责会话、主机密钥与证书信任、剪贴板及文件操作适配。RDP 剪贴板适配也参考了同一插件仓库提交中的 `RdpClipboardCodec.cs` 和 `RdpClipboardFiles.cs`。

- SSH/SFTP 子目录独立采用 [MIT 许可](vendor/velashell/ssh/LICENSE)，保留 [NOTICE](vendor/velashell/ssh/NOTICE.md)。未引入 VelaShell 主仓库中采用 AGPL 的宿主代码，不将整个 VelaShell 仓库视为 MIT。
- RDP 协议库采用 [MIT 许可](vendor/velashell/rdp/LICENSE)。其中改编自 FreeRDP 的代码保留 Apache-2.0 许可，Microsoft 参考代码及其他依赖保留各自许可，见 [第三方声明](vendor/velashell/rdp/THIRD-PARTY-NOTICES.txt)。
- 保留上游版权与许可声明，并随构建和发布产物携带。迁入记录、本地改动及同步说明见 [vendor/velashell/README.md](vendor/velashell/README.md)。

## 构建与运行

需要 .NET SDK `11.0.100`。

```powershell
dotnet restore Remote.slnx --disable-parallel
dotnet build Remote.slnx --no-restore --disable-build-servers -maxcpucount:1 -p:UseSharedCompilation=false
dotnet test Remote.slnx --no-build --no-restore -maxcpucount:1 -- RunConfiguration.MaxCpuCount=1
dotnet run --project src/Remote.UI/Remote.UI.csproj
```

## 平台打包

发布使用 Native AOT 单文件，无需安装 .NET。第三方原生库嵌入可执行文件，启动时校验并释放到用户缓存。每个平台必须在对应系统的原生工具链上编译。

| 系统 | RID | 包内单文件主程序 |
| --- | --- | --- |
| Windows x64 | `win-x64` | `Remote-win-x64.exe` |
| Windows ARM64 | `win-arm64` | `Remote-win-arm64.exe` |
| Linux x64 | `linux-x64` | `Remote-linux-x64` |
| Linux ARM64 | `linux-arm64` | `Remote-linux-arm64` |
| macOS Intel | `osx-x64` | `Remote-osx-x64` |
| macOS Apple 芯片 | `osx-arm64` | `Remote-osx-arm64` |

本机打包示例

```powershell
./scripts/publish.ps1 -RuntimeIdentifier win-x64 -Version 1.2.3
```

脚本将单个可执行文件复制到 `artifacts/release`，从该位置运行 `--smoke-test`，验证主机配置、原生终端、外观设置和真实窗口初始化。Linux 构建需要 clang 和 zlib 开发包，运行桌面需要 X11 和 Fontconfig；无显示环境的打包验证使用 `xvfb-run -a pwsh -NoProfile -File scripts/publish.ps1 -RuntimeIdentifier linux-x64 -Version 1.2.3`。Windows 需要 Visual Studio C++ 桌面开发工具，macOS 需要 Xcode 命令行工具。

单文件通过验证后，工作流生成以下安装包与便携包，示例版本 `1.2.3`。

| 平台 | Release 附件 |
| --- | --- |
| Windows | `Remote-1.2.3-online-setup.exe`，`Remote-1.2.3-win-{x64,arm64}-setup.exe`，`Remote-1.2.3-win-{x64,arm64}.zip` |
| Linux | `remote-1.2.3-1.{x86_64,aarch64}.rpm`，`remote_1.2.3_{amd64,arm64}.deb`，`Remote-1.2.3-{x86_64,aarch64}.AppImage`，`Remote-1.2.3-linux-{x64,arm64}.tar.gz` |
| macOS | `Remote-1.2.3-osx-{x64,arm64}.dmg`，`Remote-1.2.3-osx-{x64,arm64}.tar.gz` |

Windows 安装器使用 Inno Setup，按用户安装并创建快捷方式与卸载入口。在线安装器按系统架构下载同版本 ZIP，并验证编译时记录的 SHA256；离线安装器内置主程序。卸载保留 `%LOCALAPPDATA%\Remote` 中的数据。Linux 系统包提供 `remote` 命令和桌面入口；AppImage 添加执行权限后运行，tar.gz 解压后进入目录执行 `./remote`。macOS 的 DMG 包含 `Remote.app` 与 Applications 拖放入口，使用 ad hoc 签名，未进行 Apple 公证。

本机生成 Windows 安装包

```powershell
./scripts/write-licenses.ps1
$iscc = ./scripts/install-inno.ps1
./scripts/package-windows.ps1 -Version 1.2.3 -RuntimeIdentifier win-x64 -BinaryPath artifacts/release/Remote-win-x64.exe -OutputDirectory artifacts/release -IsccPath $iscc
```

Linux 运行 `bash build/linux-packages/build.sh 1.2.3 linux-x64 artifacts/release/Remote-linux-x64 artifacts/release`，macOS 运行 `bash scripts/package-macos.sh 1.2.3 osx-arm64 artifacts/release/Remote-osx-arm64 artifacts/release`。两者均需先生成 `artifacts/release/LICENSES.txt`。Linux 打包额外需要 rpm、desktop-file-utils、curl、python3 和 dpkg-deb；AppImage 工具由脚本下载固定版本并验证校验和。

当前 `TKCode.Arc.Terminal` 没有提供 `win-x86` 原生终端库，因此 Release 不包含 x86；尝试该 RID 会明确报出缺少原生库。

## GitHub Release

[发布工作流](.github/workflows/release.yml) 监听 `v*` 标签推送，校验标签提交属于 `master` 历史，并去掉 `v` 作为应用版本号。六个平台的 AOT 编译、独立单文件 smoke 验证和安装包构建全部成功后，汇总 17 个安装包与便携包，生成 `LICENSES.txt` 与 `SHA256SUMS.txt`。所有附件上传并核对完整后，才公开带更新日志的 Release。

```powershell
git tag v1.2.3
git push origin v1.2.3
```

Release 更新日志优先读取 `changelogs/release-notes-1.2.3.md`；未提供时，从上一版本到当前标签的真实提交自动生成。维护方式见 [更新日志说明](changelogs/README.md)。
