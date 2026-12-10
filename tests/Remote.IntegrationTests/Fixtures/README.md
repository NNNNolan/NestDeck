# SSH 环回 fixture

`ssh-loopback.cjs` 仅用于测试，通过 Node `ssh2` 提供协议级环回服务器。它验证客户端的 SSH 交互，不等同于 OpenSSH 在 Linux 上的兼容性或验收，后者仍需在真实 OpenSSH 主机上验证。

测试需要设置 `REMOTE_SSH2_MODULE` 指向 `artifacts/ssh-fixture/node_modules/ssh2`，未设置时跳过。可选设置 `REMOTE_NODE_EXECUTABLE` 指定 Node。stdout 第一行含随机测试口令，仅供测试进程解析，不作为失败诊断输出。stderr 最多保留 8 KB 用于诊断。

`artifacts/ssh-fixture` 中的脚本和 package 仅测试使用，不随产品发布，`node_modules` 不入库。

权限测试通过 `REMOTE_SFTP_SETSTAT_MODE=apply` 显式启用 fixture 的 SETSTAT 模拟；默认仍拒绝并保持既有测试行为。
