## English

### Android and iOS clients

- Manage hosts, connect to SSH terminals and RDP desktops, switch sessions, and use the AI assistant on Android and iOS.
- Open SFTP from an SSH session to browse directories, upload and download files, create folders, and track transfers.
- Improved mobile RDP authentication and TLS protocol selection on iOS. RDP uses TCP and adjusts the remote resolution as the viewport changes.

### Desktop SSH terminal

- Fixed Tab completion for paths containing hyphens. For example, typing `cd dsh-` suggests only directories whose names start with `dsh-`.
- Completion now considers the command and argument position. Commands such as `cd` and `pushd` suggest directories, while `cp`, `mv`, `vi`, `vim`, and `nano` suggest files and directories.
- Selecting a directory shows its contents for the next Tab press. Completion handles spaces and single quotes in names.
- Each split pane has its own scrollbar when output exceeds the viewport. Scroll through history with the mouse wheel or scrollbar. Typing returns to the bottom.

### Desktop AI assistant

- Choose how to approve SSH operations. Ask for approval before each operation, let AI approve low-risk commands and status or directory queries, or allow all SSH operations in the current conversation.
- Drag to resize the assistant sidebar. It remembers its width when reopened.
- Terminal AI tasks recognize multiline JSON instructions. If the terminal only redraws its prompt and the task cannot confirm the result, it stops and explains why.

### Icons and releases

- The desktop tray, taskbar, and mobile apps share a white `>_` icon on black. The mobile splash screen centers the icon on a black background.
- GitHub Actions builds an Android APK and an unsigned iOS ARM64 IPA alongside the desktop packages and generates SHA-256 checksums for both mobile packages.

## 简体中文

### Android 和 iOS 客户端

- 新增 Android 和 iOS 客户端，支持管理主机、连接 SSH 终端和 RDP 远程桌面、切换会话及使用 AI 助手。
- 在 SSH 会话中可直接切换到 SFTP 文件管理，浏览目录、上传和下载文件、创建文件夹及查看传输进度。
- 适配移动端 RDP 身份验证和 iOS 的 TLS 协议选择，远程桌面使用 TCP 连接并支持动态调整分辨率。

### 桌面端 SSH 终端

- 修复按 Tab 补全含连字符的路径时误弹命令建议的问题。例如输入 `cd dsh-` 后，只提示名称以 `dsh-` 开头的目录。
- 根据命令和参数位置匹配路径。`cd`、`pushd` 等命令只提示目录，`cp`、`mv`、`vi`、`vim`、`nano` 等命令可补全文件和目录。
- 选中目录后自动列出下一层候选项，可连续按 Tab 补全多级路径。支持名称中含空格或单引号的文件和目录。
- 输出超过一屏时，终端右侧自动显示滚动条。可拖动滑块或使用滚轮查看历史，继续输入时自动回到底部。各分屏独立滚动。

### 桌面端 AI 助手

- SSH 操作支持三种审批模式。“请求审批”会在执行前询问。“帮我批准”由 AI 审查命令，仅自动批准低风险命令、状态查询和目录查询。“完全控制”会自动批准当前对话中的所有 SSH 操作。
- 支持拖动调整 AI 助手侧栏宽度，关闭再打开时保留上次的宽度。
- 终端内的 AI 任务可识别跨行的 JSON 指令。若终端只重绘提示符，无法确认命令执行结果，任务会停止并提示原因。

### 图标与发布

- 桌面托盘、任务栏和移动端应用图标统一采用黑底白色 `>_` 标识。移动端启动页改为纯黑背景，标识居中显示。
- GitHub Actions 在发布桌面版本时同步打包 Android APK 和未签名的 iOS ARM64 IPA，并为两个移动端安装包生成 SHA256 校验和。
