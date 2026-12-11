# Remote

Remote 是一个基于 .NET 11、Avalonia 和 TKCode.Arc 的 SSH/RDP 桌面管理工具。SSH 工作区以终端为主，文件、Docker、监控、AI 和分屏功能按需展开；RDP 提供远程桌面会话。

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

以下命令生成自包含发布目录，不包含安装器或代码签名。

Windows x64

```powershell
dotnet publish src/Remote.UI/Remote.UI.csproj -c Release -r win-x64 --self-contained true -o artifacts/publish/win-x64
```

Linux x64

```bash
dotnet publish src/Remote.UI/Remote.UI.csproj -c Release -r linux-x64 --self-contained true -o artifacts/publish/linux-x64
```

Linux ARM64

```bash
dotnet publish src/Remote.UI/Remote.UI.csproj -c Release -r linux-arm64 --self-contained true -o artifacts/publish/linux-arm64
```

macOS Apple 芯片

```bash
dotnet publish src/Remote.UI/Remote.UI.csproj -c Release -r osx-arm64 --self-contained true -o artifacts/publish/osx-arm64
```

macOS Intel

```bash
dotnet publish src/Remote.UI/Remote.UI.csproj -c Release -r osx-x64 --self-contained true -o artifacts/publish/osx-x64
```
