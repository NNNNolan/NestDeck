# Changelog

[English](#english) | [简体中文](#简体中文)

## English

### 1.0.15

Desktop Docker container terminals add offline command completion plus mouse selection, word selection, drag selection, copying and pasting. [Full release notes](changelogs/release-notes-1.0.15.md#english)

### 1.0.14

Linux packages are now built on Ubuntu 22.04, so the AppImage starts on older distributions. [Full release notes](changelogs/release-notes-1.0.14.md#english)

### 1.0.13

Connect to HTTP AI gateways on your network. On desktop, pressing Alt preserves your SSH scroll position, and you can resize the directory tree and copy selected Docker details. [Full release notes](changelogs/release-notes-1.0.13.md#english)

### 1.0.12

Fixed an issue where scrolling during text selection in a desktop SSH terminal could change the text copied to the clipboard. [Full release notes](changelogs/release-notes-1.0.12.md#english)

### 1.0.11

Desktop update checks show release notes in the app language. SFTP editing cleans up synced temporary files when editing ends. [Full release notes](changelogs/release-notes-1.0.11.md#english)

### 1.0.10

Desktop sessions release graphics resources sooner when you close an RDP or VNC tab. [Full release notes](changelogs/release-notes-1.0.10.md#english)

### 1.0.9

Improved desktop file transfers, terminal rendering, and SSH monitoring. [Full release notes](changelogs/release-notes-1.0.9.md#english)

- A damaged transfer checkpoint no longer prevents startup or recovery of unrelated transfers.
- Large transfer queues update individual rows and refresh only the affected destination folders.
- Terminals combine screen updates during heavy output. Linux monitoring can collect a sample in three SSH requests instead of seven.
- Host searches use less temporary memory when displaying pinned and other hosts.

### 1.0.8

Remote is now NestDeck. For the first desktop upgrade, quit Remote, install NestDeck manually, and open it once. Your hosts, settings, and saved credentials carry over. [Full release notes](changelogs/release-notes-1.0.8.md#english)

- Configure SSH jump hosts, SOCKS5 or HTTP CONNECT proxies, and named tunnels that can start automatically.
- Open independent local terminals and drag tabs to reorder them. Windows tray and taskbar icons scale more clearly across displays.
- Fixed an intermittent error when closing local terminals on macOS after the shell exited.
- Manage Docker or Podman containers with automatic engine detection after SSH connects.
- Query anonymized host information and session status through the read-only MCP server.
- Explore desktop screenshots, downloads, and release notes on the new bilingual project page.

### 1.0.7

Added Android and iOS clients and improved path completion, terminal scrolling, and AI command approval on desktop. [Full release notes](changelogs/release-notes-1.0.7.md#english)

## 简体中文

### 1.0.15

桌面端容器终端补齐离线命令提示，并支持鼠标选择、选词、拖动选择、复制和粘贴。[1.0.15 更新说明](changelogs/release-notes-1.0.15.md#简体中文)

### 1.0.14

Linux 安装包改用 Ubuntu 22.04 构建，AppImage 可在较旧的发行版上启动。[1.0.14 更新说明](changelogs/release-notes-1.0.14.md#简体中文)

### 1.0.13

AI 设置支持局域网 HTTP 网关。桌面端 SSH 终端按 Alt 时保留滚动位置，文件目录树可拖动调宽，Docker 容器信息可选中复制。[1.0.13 更新说明](changelogs/release-notes-1.0.13.md#简体中文)

### 1.0.12

修复桌面端 SSH 终端拖选文字时滚动滚轮导致选区错位、复制内容变化的问题。[1.0.12 更新说明](changelogs/release-notes-1.0.12.md#简体中文)

### 1.0.11

桌面端检查更新时按软件语言显示更新日志。结束 SFTP 文件编辑后自动清理已同步的临时副本。[1.0.11 更新说明](changelogs/release-notes-1.0.11.md#简体中文)

### 1.0.10

修复桌面端关闭 RDP 和 VNC 页签后画面资源释放延迟的问题。[1.0.10 更新说明](changelogs/release-notes-1.0.10.md#简体中文)

### 1.0.9

改进桌面端文件传输、终端渲染和 SSH 监控。[1.0.9 更新说明](changelogs/release-notes-1.0.9.md#简体中文)

- 修复传输断点损坏可能导致启动失败、其他任务无法恢复的问题。
- 大批量传输时按行更新进度，任务完成后仅刷新受影响的目标目录。
- 终端持续输出时合并画面刷新。支持合并采样的 Linux 主机每轮 SSH 监控请求从 7 次减少到 3 次。
- 减少搜索主机时展示置顶和其他主机所需的临时内存。

### 1.0.8

Remote 更名为 NestDeck。首次升级桌面版时，请先退出 Remote，手动下载安装 NestDeck 并启动一次。原有主机、设置和已保存的凭据可继续使用。[1.0.8 更新说明](changelogs/release-notes-1.0.8.md#简体中文)

- SSH 支持多级跳板、SOCKS5 和 HTTP CONNECT 代理，以及可命名、保存和自动启动的隧道。
- 桌面端新增 Local 本地终端，支持多开和拖动标签排序。优化 Windows 任务栏和托盘图标的清晰度。
- 修复 macOS 本地 Shell 正常退出后偶发的终端关闭错误。
- SSH 连接后自动识别 Docker 或 Podman，可在同一面板管理容器。
- 新增只读 MCP 服务，可查询脱敏主机清单和会话状态。
- 新增中英文项目主页，提供桌面端截图、各平台下载入口和历次更新说明。

### 1.0.7

新增 Android 和 iOS 客户端，改进桌面 SSH 路径补全、终端滚动和 AI 操作审批。[1.0.7 更新说明](changelogs/release-notes-1.0.7.md#简体中文)

## 开发与验证记录

### 发布与打包

- 新增 Native AOT 单文件发布，原生库随可执行文件嵌入，启动时校验并释放到用户缓存，无需安装 .NET。
- 配置 Windows、Linux、macOS 各 x64 和 ARM64 的原生构建与运行验证。
- 产品更名为 NestDeck，桌面启动项目改为 `src/NestDeck/NestDeck.csproj`，协议库迁入 `src/Protocols`。
- 桌面主程序统一命名为 `NestDeck-<RID>`，例如 `NestDeck-win-x64.exe`、`NestDeck-linux-arm64` 和 `NestDeck-osx-arm64`。
- 新增 GitHub Actions 发布流程，仅接受 `master` 历史中的版本标签，去掉标签前缀 `v` 作为应用版本。
- 所有平台打包与 smoke 验证成功后，发布带更新日志、SHA256 校验和和许可证的 Release。
- 支持按版本维护人工更新日志；未提供时，从真实 Git 提交生成日志，并正确处理稳定版与预发布标签的顺序。
- 支持恢复中断的草稿发布，完整上传产物后再公开 Release。
- 新增 Windows 在线安装器、x64/ARM64 离线安装器和 ZIP 便携包。
- Windows 在线安装器按系统架构下载同版本包并校验 SHA256，离线安装器内置 AOT 主程序；按用户安装，卸载保留用户数据。
- 新增 Linux x64/ARM64 的 RPM、DEB、AppImage 和 tar.gz，提供应用图标、桌面入口及 `nestdeck` 命令，保留 `remote` 兼容入口。
- 新增 macOS Intel/Apple 芯片的 DMG 和 tar.gz，包含 `NestDeck.app`，使用 ad hoc 签名。
- 修复 macOS 打包时 `lipo -verify_arch` 的参数顺序，避免将 AOT 文件路径误识别为架构名。
- 应用内更新和 Release 使用同一套附件名，如 `NestDeck-1.2.3-win-x64-setup.exe`。从 Remote 首次升级需要手动下载安装。
- 发布前校验 17 个桌面安装与便携包、Android APK 和 iOS ARM64 IPA，生成许可证文件和 SHA256 校验和。

### AOT 兼容性修复

- 修复 AOT 版本点击 SFTP 或打开文件目录时闪退，文件类型图标改用带类型的预编译资源字典加载。
- AOT smoke 增加全部文件类型图标、真实 SFTP 文件列表和子目录导航，覆盖首次渲染时的资源加载。
- 主机配置、AI 设置、外观设置、关闭偏好和传输检查点改用源码生成的 JSON 元数据，保留现有数据格式。
- 补齐 `ReadOptions<T>` 的全部调用，修复新增元数据参数后遗漏调用导致的编译错误。
- 终端任务、补全和 AI 会话权限指纹改为显式写入 JSON，保持字段顺序、转义和指纹格式。
- 内置终端主题改为嵌入资源，单文件运行时可以加载 `simple` 和 `powerline`。
- 保留代码创建的界面绑定所需元数据，并补齐原生终端库的加载路径。
- 新增隔离数据目录的 `--smoke-test`，验证原生终端解析、SSH/RDP 配置、设置读写、内置主题和真实窗口初始化。

### 界面与主机管理

- 快速搜索通过快捷键或入口重新打开时清空上次查询，并将焦点放回搜索输入框。
- SSH 私钥配置改为文件选择，显示已选路径并禁止手动输入；取消选择保留原值。
- RDP 远程桌面按实际视口尺寸与 DPI 自适应，窗口缩放及显示比例变化时更新远程分辨率。
- 调整工作区、主机库、SSH/RDP 会话和工具面板的布局与配色。
- 主机分组支持空分组持久化、批量移动和删除，删除分组时保留主机。
- 完善 SSH 内联任务与补全、SFTP 文件图标和面板复用、RDP 全屏交互。
- 移除 1Remote SQLite 导入，保留 JSON 导入与历史格式标识的兼容处理。

### 验证与平台范围

- 130 项定向回归测试通过。
- 64 项 SFTP 图标、文件浏览、面板复用和 SSH 文件面板回归测试通过。
- 50 项快速搜索和主机编辑 UI 回归通过，包含重复快捷键、私钥选择、取消及迟到结果保护。
- RDP 视口、DPI、全屏与帧呈现 UI 回归，以及 14 项 RDP 分辨率和会话生命周期测试通过。
- Windows x64 Native AOT 单文件已从独立发布目录完成 smoke 验证。
- Windows x64 AOT smoke 增加快速搜索和真实 SSH 私钥编辑器，验证清空、焦点、选择、取消、渲染和保存。
- Windows x64 AOT 修复版完成全部文件图标、真实文件列表绘制与子目录导航 smoke，并从已安装程序目录再次验证通过。
- Windows x64 ZIP 与离线安装器已实际生成，ZIP 解压后通过 AOT smoke，主程序与许可证哈希保持一致。
- Windows 在线安装器通过编译验证；本机 ARM64 输入仅用于安装器编译测试，正式 ARM64 产物由原生 CI 构建。
- GitHub Actions 配置检查，以及版本提取、更新日志和主分支标签门禁测试通过。
- Linux、macOS 和 Windows ARM64 由原生 CI 编译与打包验证，本机仅验证 Windows x64。
- 当前终端依赖缺少 `win-x86` 原生库，因此不发布 x86；尝试该 RID 会明确报告缺失依赖。
- 编译仍有部分依赖的 AOT/裁剪警告；Linux 桌面运行仍需要系统的 X11 和 Fontconfig 等依赖。
