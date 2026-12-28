## English

### Desktop session memory

- Switching RDP tabs keeps the last frame available. Closing a tab clears its displayed or cached frame as soon as shutdown starts, even if disconnecting takes longer.
- Closing a VNC tab releases the displayed bitmap and cursor. The session drops its pixel buffer once the receive loop stops.
- Closing a session now schedules memory collection even when another connection or file transfer is active. Closing several tabs in quick succession combines these requests.

## 简体中文

### 桌面端会话内存

- 切换 RDP 页签时保留最后一帧。关闭页签时立即清理正在显示或缓存的画面，无需等待网络连接断开。
- 关闭 VNC 页签时释放画面和鼠标指针，接收循环结束后清理像素缓冲区。
- 即使还有其他连接或文件传输正在运行，关闭会话页签后也会安排内存回收。连续关闭多个页签时合并回收请求。
