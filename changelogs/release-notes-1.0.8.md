## English

### Upgrading from Remote

Remote is now NestDeck. **For your first desktop upgrade, quit Remote, download and install NestDeck manually, then open it once.** The old updater looks for packages under their previous names. NestDeck reuses your hosts, settings, and saved credentials and checks the new repository for future updates.

- If Remote was set to launch at login, NestDeck migrates that setting on first launch for Linux system packages and for Windows installations in the original directory.
- Linux system packages support both the new `nestdeck` command and the existing `remote` command. Android and iOS keep their application IDs.

### SSH and containers on desktop

- Connect through up to eight jump hosts and one SOCKS5 or HTTP CONNECT proxy per route. You can save the proxy password with the host.
- Name local, remote, and dynamic SOCKS5 tunnels. Start and stop them manually or enable **Start on connect**.
- In an SSH session, choose **Add tunnel**, then **Save and start**. NestDeck saves the rule to the host and syncs it to other open tabs for that host.
- The container panel now supports Podman. NestDeck detects the engine after connecting and prefers Docker when both are available.

### Local terminals and tabs

- The desktop host library lists **Local** directly after **All**. Choose an installed shell when creating a profile. Each time you open the profile, NestDeck starts an independent terminal in a new tab.
- Fixed a race on macOS that could trigger a cleanup error after a local shell exited normally. The same issue could cause the `osx-x64` Native AOT smoke test to fail.
- Drag session tabs to reorder them. Windows taskbar and tray icons render more clearly at different display scales.

### Read-only MCP server

- In **Settings → MCP**, copy the JSON or TOML configuration to query the app version and anonymized host inventory over stdio.
- Enable the loopback HTTP server to also read session status, cached SSH metrics, and container statistics.

### Project page and screenshots

- The new bilingual project page lets you switch between light and dark screenshots, find downloads by platform, and browse release notes by version.
- Both READMEs now show the host library, SSH terminal, RDP desktop, SFTP file browser, and container panel.

## 简体中文

### 从 Remote 升级

Remote 更名为 NestDeck。**首次升级桌面版时，请退出 Remote，手动下载安装 NestDeck 并启动一次。** 旧版更新器按原文件名查找安装包。NestDeck 会沿用已有的主机库、设置和凭据，后续更新从新仓库获取。

- Windows 安装到原目录或使用 Linux 系统包时，首次启动会迁移已启用的登录自启项。
- Linux 系统包提供 `nestdeck` 命令，也可继续使用 `remote`。Android 和 iOS 沿用原应用标识。

### 桌面端 SSH 与容器管理

- SSH 连接最多可经过 8 台跳板机。每条连接链可配置一个 SOCKS5 或 HTTP CONNECT 代理，代理密码可随主机保存。
- 支持本地转发、远程转发和动态 SOCKS5 转发。可以为隧道命名，选择手动启停或连接时自动启动。
- 在 SSH 会话中添加隧道时，点击“保存并启动”即可将规则保存到主机，并同步到该主机已打开的其他标签页。
- 容器面板支持 Podman。连接后自动检测可用的容器引擎，Docker 和 Podman 都可用时优先使用 Docker。

### 本地终端与工作区

- 桌面主机库新增 Local 分组，排在“全部”之后。新建本地终端时可选择本机已安装的 Shell。重复打开同一配置会创建独立的终端标签页。
- 修复了 macOS 上本地 Shell 正常退出后偶发的清理错误。该问题也会导致 `osx-x64` 的 Native AOT 冒烟测试失败。
- 支持拖动会话标签调整顺序。改进了 Windows 任务栏和托盘图标在不同缩放比例下的清晰度。

### 只读 MCP 服务

- 在桌面端的“设置”中打开 MCP，可复制 JSON 或 TOML 配置，通过 stdio 查询应用版本和脱敏主机清单。
- 启用仅限本机访问的 HTTP 服务后，还可查询当前会话的连接状态，以及已采集的 SSH 监控指标和容器统计。

### 项目主页与截图

- 新增中英文项目主页，可切换深色和浅色界面截图，按平台查找安装包，按版本查看更新说明。
- 中英文 README 补充了主机库、SSH 终端、RDP 远程桌面、SFTP 文件浏览器和容器面板的截图。
