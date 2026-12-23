# VelaShell 协议源码

Remote 使用此目录中的 SSH、SFTP 和 RDP 协议库。源码固定到下列上游提交，通过项目引用参与构建。

| 目录 | 上游仓库 | 上游路径 | 提交 |
| --- | --- | --- | --- |
| `ssh` | [joesdu/VelaShell](https://github.com/joesdu/VelaShell) | `src/VelaShell.Ssh` | `cee32a0db41fc213e67aa35503351682f584b442` |
| `rdp` | [VelaShell/velashell-plugins](https://github.com/VelaShell/velashell-plugins) | `src/VelaShell.Rdp` | `afd9ab0907e9591a25c2cad8dd02b1e99fc5697c` |

迁入日期为 2026-12-11。保留上游命名空间、源码中的版权声明和以下许可文件。

## 许可

- SSH 和 SFTP 使用 [ssh/LICENSE](ssh/LICENSE) 中的 MIT 许可，第三方组件与独立实现声明见 [ssh/NOTICE.md](ssh/NOTICE.md)。只引入独立 MIT 授权的 SSH 子目录，VelaShell 宿主其他目录的 AGPL 许可不适用于这些源码。
- RDP 使用 [rdp/LICENSE](rdp/LICENSE) 中的 MIT 许可。改编自 FreeRDP 的图形代码和 Microsoft 协议测试代码，以及 ManagedCodecs 等组件，分别保留原有许可，完整声明见 [rdp/THIRD-PARTY-NOTICES.txt](rdp/THIRD-PARTY-NOTICES.txt)。
- 构建和发布会携带 `licenses/VelaShell.Ssh-LICENSE.txt`、`licenses/VelaShell.Ssh-NOTICE.md`、`licenses/VelaShell.Rdp-LICENSE.txt` 和 `VelaShell.Rdp.THIRD-PARTY-NOTICES.txt`。

## 本地集成

`src/Remote.Ssh`、`src/Remote.Sftp` 和 `src/Remote.Rdp` 实现 Remote 的会话接口、主机密钥与证书信任、错误映射和文件操作。业务适配放在这些工程中。

迁入时未复制上游的 `bin`、`obj` 和代理开发说明文件。新增本目录的 `Directory.Build.props` 继承 Remote 的构建配置，并补充许可文件的输出和发布规则。依赖版本统一由仓库根目录 `Directory.Packages.props` 管理，保留上游所选版本。

本地协议改动如下。所有改动均基于表中的固定上游提交。

- `rdp/RdpCertificateRejectedException.cs` 增加 `IsGateway`，区分网关与目标服务器的证书审批。
- `rdp/Wire/RdpGatewayStream.cs` 在网关 TLS 验证拒绝时保留叶证书 PEM，并抛出带网关标识的证书异常。证书校验和独立 SHA-256 pin 策略保持不变。
- `rdp/Channels/CliprdrChannel.cs` 和 `rdp/RdpManagedSession.cs` 暴露已协商的文件剪贴板能力，使 Remote 能明确拒绝不受支持的文件发布。
- `rdp/Input/FastPathInput.cs`、`rdp/RdpConnection.cs`、`rdp/RdpManagedSession.cs` 和 `rdp/RdpSessionContract.cs` 补齐额外鼠标按钮、锁定键同步、Unicode 按下与松开，以及 Extended1 扫描码，保持 Remote 已有输入契约。
- `rdp/Channels/SmartCardPcscNative.cs` 将 macOS `PCSC.framework` 改为运行时通过 `NativeLibrary` 按需加载，避免在程序集元数据中留下静态框架引用导致 iOS 原生链接失败。

`src/Remote.Rdp/RdpClipboardCodec.cs` 中的剪贴板编解码与文件处理基于同一提交的 `plugins/VelaShell.Plugin.Rdp/RdpClipboardCodec.cs` 和 `RdpClipboardFiles.cs` 适配，沿用 `rdp/LICENSE` 的 MIT 许可。

同步上游时先核对上述提交，比较各协议子目录的差异，保留许可与第三方声明，再运行 Remote 的协议、服务和 UI 验收测试。上游 README 中的测试数量和平台验证状态属于上游描述，不代表 Remote 集成的验证结果。
