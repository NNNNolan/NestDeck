## English

### File transfers and recovery

- NestDeck can start and restore independent transfers even if a checkpoint is damaged. It reports the error, preserves the affected files, and skips tasks that depend on the damaged checkpoint.
- Progress updates now target the active row. Clearing completed tasks takes a single pass through the queue. Downloads, uploads, and remote copies refresh matching destination panes together when several files finish in quick succession.
- Large transfers write checkpoints less often. NestDeck saves progress after at least 1 MiB and one second, or at 8 MiB, whichever comes first. Pausing still saves the latest progress. After an unexpected exit, a partial file that fails verification requires a restart of that transfer.

### Terminals, monitoring, and host search

- SSH and local terminals combine screen updates during continuous output while keeping prompt changes responsive. Plain text that needs no highlighting uses less temporary memory.
- On supported Linux hosts, SSH monitoring reads five system metrics together, reducing a typical sample from seven requests to three. If the combined read fails, NestDeck queries the metrics individually.
- The process panel keeps only the four highest-ranked processes while reading the list. Host search shares the results between the pinned and other sections to avoid copying them.

## 简体中文

### 文件传输与断点恢复

- 个别断点损坏时，NestDeck 仍可启动并恢复其他独立任务。应用会提示恢复异常，保留受影响的断点文件，跳过依赖该断点的任务。
- 传输进度只更新当前任务行，清理已完成任务只需遍历一次队列。下载、上传或远程复制多个文件时，短时间内完成的任务会合并刷新对应的目标目录。
- 大文件传输减少了断点写盘次数。距上次保存满 1 秒且已传输至少 1 MiB，或累计传输达到 8 MiB 时，应用会保存断点。暂停时仍会保存最新进度。异常退出后，若临时文件未通过校验，需要重新开始该任务。

### 终端、监控与主机搜索

- SSH 和本地终端在持续输出时合并画面刷新，提示符变化仍会及时显示。普通文本无需高亮时，渲染所需的临时内存更少。
- 对支持合并采样的 Linux 主机，SSH 监控一次读取 5 项系统数据，每轮请求从 7 次减少到 3 次。合并读取失败时，应用会逐项查询。
- 进程面板在解析列表时只保留排名前 4 的进程。主机搜索的置顶分区和其他分区共用一份搜索结果，减少重复复制。
