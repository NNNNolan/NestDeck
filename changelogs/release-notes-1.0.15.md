## English

### Docker terminal on desktop

- Open a container from Docker management to get offline command, subcommand, option and command-history suggestions. Use the arrow keys to choose and **Tab** or **Enter** to accept.
- Select output by clicking and dragging, double-click a word, or keep dragging while scrolling through history. Press **Ctrl+C** (**⌘C** on macOS) or right-click to copy, and **Ctrl+V** (**⌘V** on macOS) or right-click to paste.
- After the container shell exits, existing output can still be selected and copied, but input is disabled.
- Containers without Bash 4.4 or newer fall back to `/bin/sh`. Selection and copying still work, and path completion remains available through the shell's native **Tab** completion.

The container terminal uses offline suggestions and does not add inline AI.

## 简体中文

### 桌面端容器终端

- 从容器管理进入容器后，可使用离线命令、子命令、选项和历史记录候选。按方向键选择，按 **Tab** 或 **Enter** 接受。
- 支持鼠标点击、跨行拖动、双击选词以及回看历史时继续拖动选择。按 **Ctrl+C**（macOS 上按 **⌘C**）或右键复制，按 **Ctrl+V**（macOS 上按 **⌘V**）或右键粘贴。
- 容器 Shell 退出后仍可选择和复制已有输出，但不能再发送输入。
- 未安装 Bash 4.4 或更高版本的容器会回退到 `/bin/sh`。鼠标选择和复制仍可使用，路径补齐继续通过 Shell 原生 **Tab** 完成。

容器终端仅使用离线候选，不增加行内 AI。
