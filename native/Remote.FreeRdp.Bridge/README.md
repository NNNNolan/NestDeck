# Remote.FreeRdp.Bridge ABI v1

Windows x64 原生会话桥接层，封装 FreeRDP `3.34.1` 的连接、帧、输入、证书决定和网关配置。当前目录不包含 C# 托管接入或 RDP 桌面控件。仓库级预编译包位于 `native/runtimes/win-x64`，由 `Remote.UI` 工程按 RID 接线，本目录不承担应用发布配置。

## ABI

导出函数共 17 个。前 10 个为既有会话 ABI，后 7 个为剪贴板合同。

- `remote_rdp_abi_version`
- `remote_rdp_capabilities`
- `remote_rdp_get_version_info`
- `remote_rdp_session_create`
- `remote_rdp_session_start`
- `remote_rdp_session_cancel`
- `remote_rdp_session_resolve_certificate`
- `remote_rdp_session_copy_frame`
- `remote_rdp_session_queue_input`
- `remote_rdp_session_free`
- `remote_rdp_session_register_clipboard_callbacks`
- `remote_rdp_session_clipboard_get_generation`
- `remote_rdp_session_clipboard_publish_text`
- `remote_rdp_session_clipboard_publish_files`
- `remote_rdp_session_clipboard_request_remote_file`
- `remote_rdp_session_clipboard_respond_local_file`
- `remote_rdp_session_clipboard_cancel_file_contents`

`remote_rdp_capabilities()` 返回 `0x0000006F`，即十进制 `111`。

| 能力 | 位 | 状态 |
| --- | ---: | --- |
| SESSION | `0x01` | 已实现 |
| FRAME | `0x02` | 已实现 |
| INPUT | `0x04` | 已实现 |
| CERTIFICATE | `0x08` | 已实现 |
| RESIZE | `0x10` | 未实现，不得声明 |
| GATEWAY | `0x20` | 已实现配置映射 |
| CLIPBOARD | `0x40` | Native 合同已实现，Managed/UI 与真实端点未验 |

当前没有客户端主动调整桌面尺寸的 API，因此 capability 不包含 `RESIZE`。

## 运行契约

配置中的字符串使用 `remote_rdp_utf8_slice_v1` 的指针和长度，不要求 NUL 终止。桥接层拒绝空指针、非法 UTF-8、内嵌 NUL 和超长字段。host 最大 `4096` 字节，其他字段最大 `32768` 字节。桌面宽高范围为 `1..8192`，总帧字节数不超过 `256 MiB`。端口和网关端口必须为非零 `uint16_t`。调用方还必须正确设置 `config.size` 和 `callbacks.size`，并将 `config.reserved` 与 `callbacks.reserved` 均保持为零。

状态回调在会话线程触发。`CONNECTED` 和终态事件都在内部状态锁内完成提交并生成快照，提交后才执行回调。连接成功后先发布 `CONNECTED`，随后最多发布一次 `CANCELLED`、`FAILED` 或 `DISCONNECTED`。取消发生在 `CONNECTED` 提交前时，本次连接只发布取消终态；取消发生在 `CONNECTED` 提交后时，终态按取消处理。已启动会话在连接线程结束前调用 `remote_rdp_session_free` 时，取消原因为 `SHUTDOWN`，并发布一次 `CANCELLED` 终态。若连接线程已经发布终态，`free` 不会重复发布。`free` 等待会话线程退出，返回后不得再有回调。未启动的会话调用 `free` 不伪造终态。

回调内不得调用同一会话的 `start` 或 `free`，这两种调用返回 `REMOTE_RDP_STATUS_BLOCKED_IN_CALLBACK`。取消和证书决定可以从回调内或另一线程发起。

每个会话只能启动一次。输入队列容量为 256，事件循环每轮最多转发 64 个输入事件，避免持续输入饿死 FreeRDP 事件处理。发送路径只在 `control_lock` 内检查取消、准入批次和取批，FreeRDP 输入 I/O 在锁外执行。取消可在一批输入因发送背压等待时立即提交取消状态并设置 abort，之后不再准入新批次；已进入 dispatch 的单个在途事件允许结束，同批后续事件在 dispatch 前停止。发送失败会在同一状态锁内提交错误并丢弃剩余队列，终态仍按取消优先。释放先在状态锁内提交 `destroying` 和 `SHUTDOWN`，再设置 abort 并等待会话线程退出；abort 不等待发送批次锁。取消或释放时若 FreeRDP abort 失败，函数返回 `REMOTE_RDP_STATUS_PLATFORM_FAILED`；释放不会 join 或销毁句柄，调用方可重试。未被取消的输入发送失败提交 `REMOTE_RDP_STATUS_FREERDP_FAILED`，pre-connect 取消时重新设置 abort 失败提交 `REMOTE_RDP_STATUS_PLATFORM_FAILED`。

## 帧

帧格式固定为 BGRA32。桥接层维护与 GDI 完全一致的 stride，新帧和每次脏矩形复制都会把 alpha 写成 `0xFF`。

`remote_rdp_session_copy_frame` 支持整帧或矩形复制。调用方提供目标缓冲区和目标 stride，函数返回时数据已完成复制，不向调用方暴露 FreeRDP 内部指针。复制前会校验矩形、stride 和缓冲区大小。

帧回调携带当前 generation、serial 和脏矩形。结构体只在回调期间有效。

## 输入

支持键盘、Unicode、普通鼠标、扩展鼠标、焦点和同步事件。

- 键盘 flags 和鼠标 flags 使用严格 bitmask 校验。
- 键盘 code 限制为 8 位，Unicode code 限制为 16 位。
- 鼠标坐标必须落在当前实际帧范围内，帧缩小后发送前会再次校验。
- 未连接、已取消或正在释放的会话拒绝输入。
- 队列满返回 `REMOTE_RDP_STATUS_QUEUE_FULL`。

## 证书

桥接层只注册 `VerifyX509Certificate`，保持 `ExternalCertificateManagement = TRUE` 和 `CertificateCallbackPreferPEM = TRUE`。不再注册旧版 `VerifyCertificateEx` 和 `VerifyChangedCertificateEx`。`AuthenticationLevel = 1`，并显式关闭 `IgnoreCertificate`、`AutoAcceptCertificate` 和 `AutoDenyCertificate`。

证书回调收到原始 PEM 数据、host、port、证书种类、flags 和 `request_id`。会话线程等待 `remote_rdp_session_resolve_certificate` 给出决定。取消或释放会解除等待。条件变量等待失败会拒绝证书、记录 `PLATFORM_FAILED` 并清除 pending 状态。证书数据指针只在本次回调期间有效，应用需要自行复制需要保留的数据。

外部证书管理意味着 FreeRDP 不再执行证书链和主机名校验。桥接层只负责把证书呈现给应用，并把决定同步回 FreeRDP。链路校验、主机名校验、CRL/OCSP、known-hosts 持久化和证书 pin 仍然必须由托管层实现。

回调 flags 已转换为桥接稳定位，不复用 FreeRDP 的数值。

| flag | 值 |
| --- | ---: |
| LEGACY | `0x01` |
| GATEWAY | `0x02` |
| REDIRECT | `0x04` |
| MISMATCH | `0x08` |
| HTTP | `0x10` |
| CHANGED | `0x20` |
| MATCH_LEGACY_SHA1 | `0x40` |
| PEM | `0x80` |

`REMOTE_RDP_CERTIFICATE_DENY` 拒绝本次连接，`REMOTE_RDP_CERTIFICATE_ACCEPT_STORE` 和 `REMOTE_RDP_CERTIFICATE_ACCEPT_ONCE` 都允许本次连接。外部管理分支下 FreeRDP 不负责把证书写入 known-hosts，桥接层也不维护证书策略数据库，因此 `ACCEPT_STORE` 的持久化语义必须由调用方实现。

服务端重定向被拒绝，不会自动建立新的重定向连接。

## NLA 与网关

`use_nla = 1` 只启用 `NlaSecurity` 和 `ExtSecurity`，同时显式关闭 `TlsSecurity`、`RdpSecurity`、`RdstlsSecurity` 和 `AadSecurity`。`NegotiateSecurityLayer` 保持启用，但协商范围限定在 NLA/EXT 协议位，不会降级到 TLS 或标准 RDP security。`use_nla = 0` 关闭 NLA/EXT，保留 TLS 和标准 RDP security，RDSTLS/AAD 仍然关闭。

启用网关时要求非空 host、非零 port、非空独立用户名和非空独立密码，域可选。`GatewayUseSameCredentials` 固定为 `FALSE`，凭据来源固定为 `TSC_PROXY_CREDS_MODE_USERPASS`，不会隐式复用桌面凭据。网关模式固定为 `TSC_PROXY_MODE_DIRECT`。无网关时固定为 `TSC_PROXY_MODE_NONE_DIRECT`，并拒绝单独提供网关端口或凭据。

桥接层自有密码副本在设置写入 FreeRDP 后立即清零，FreeRDP settings 中的主密码和网关密码在连接返回后清空，会话配置在释放时再清零。该行为不等同于对整个进程内存的密码生命周期审计。

## 依赖

- FreeRDP `3.34.1`
- WinPR `3.34.1`
- OpenSSL `3.5.9` 运行时
- Visual Studio x64 C 工具链
- CMake `3.24` 或更高版本

FreeRDP 源码包 SHA256

```text
2f20a4936ee0b996e99f9c4dbedc1aabc5c780552b12a3932871a1e343211c59
```

OpenSSL 源码包 SHA256

```text
603f5602e2eef00d77fbd429d34dcd5822bb301757a1bc9cdb24c670f1eb859a
```

OpenSSL 运行时来自本机现有 vcpkg 缓存包，包 SHA256 为 `5df485e03aed9384b87e6dfbf3f91de001436694cd2922372b249564782525a1`。该二进制组合不作为正式 SDK 发布。

## 构建与测试

在 Windows x64 Developer 环境中执行。

```powershell
$Root = (Resolve-Path '.').Path
$Bridge = Join-Path $Root 'native\Remote.FreeRdp.Bridge'
$Deps = Join-Path $Root 'artifacts\verify\r17-clipboard\install\freerdp-3.34.1'
$OpenSsl = Join-Path $Root 'artifacts\verify\r09-native-abi\install\openssl-3.5.9'
$Build = Join-Path $Root 'artifacts\verify\rdp-native-package-20261208\rebuild'
$Cmake = 'C:\Program Files\Microsoft Visual Studio\18\Community\Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe'
$Ninja = 'C:\Program Files\Microsoft Visual Studio\18\Community\Common7\IDE\CommonExtensions\Microsoft\CMake\Ninja\ninja.exe'

& $Cmake -S $Bridge -B $Build -G Ninja `
  -DCMAKE_MAKE_PROGRAM="$Ninja" `
  -DCMAKE_BUILD_TYPE=Release `
  -DCMAKE_MSVC_RUNTIME_LIBRARY=MultiThreadedDLL `
  -DCMAKE_PREFIX_PATH="$Deps" `
  -DREMOTE_RDP_OPENSSL_RUNTIME_DIR="$OpenSsl\bin" `
  -DREMOTE_RDP_WINDOWS_RUNTIME_DIR="$Deps\bin"
& $Cmake --build $Build --parallel 4
$env:PATH = "$env:SystemRoot\System32"
& (Join-Path (Split-Path $Cmake) 'ctest.exe') --test-dir $Build --output-on-failure
```

`$Deps` 与 `$OpenSsl` 使用本机保留的验收前缀；`$Build` 是新输出目录，由 CMake 创建。旧 native build 与第三方源缓存已清理，不能复用已删除目录做增量构建，桥接仍可使用上述 R17 FreeRDP prefix 重建。

CTest 包含八个目标。

- `remote_rdp_abi_preflight` 动态加载 DLL，校验 17 个导出、capability、版本和安全 DLL 搜索路径。
- `remote_rdp_session_contract` 校验创建参数、状态机、证书边界、取消终态和释放行为。
- `remote_rdp_settings_contract` 校验严格 NLA、证书设置、网关映射、输入、证书 flags、剪贴板开关与特征掩码，以及帧 stride 和 alpha。
- `remote_rdp_security_contract` 校验 UTF-8 指针长度、网关独立凭据、X509 PEM 回调、pin 决策、`free` 终态和回调内 `free` 拒绝。
- `remote_rdp_start_winsock_regression` 校验真实启动路径完成 Winsock 初始化并在 FreeRDP 生命周期结束后清理。
- `remote_rdp_lifecycle_contract` 校验 `CONNECTED` 和终态提交顺序、剪贴板通道连接与断开经真实 PubSub context 的回归、取消优先级、FreeRDP 清除 abort 后的真实 `freerdp_connect` pre-connect 取消、取消和释放及 pre-connect 的 abort 失败传播、实际帧输入边界、发送背压期间的取消与 abort、首事件成功后停止同批剩余事件、释放的 abort-before-join、证书等待期间取消或释放，以及条件变量失败。
- `remote_rdp_clipboard_contract` 校验公开剪贴板 ABI 的参数、回调注册一次性和发布边界。
- `remote_rdp_clipboard_state_contract` 校验七个 x64 结构尺寸、远端 SIZE 回写以及本地零长度 RANGE 拒绝。

本轮最终候选位于 `artifacts/verify/rdp-f5-fix/native-release`，使用无 `vctip.exe` 的隔离 MSVC `19.52.37029`、Windows SDK `10.0.26100.0` 和 Ninja 完成 Release 构建。桥接层以 `/W4 /WX` 编译，CTest `8/8` 通过，包括新增 PubSub 通道生命周期回归、Winsock 启动回归和既有剪贴板状态合同。最终 DLL 的 SHA256 为 `f9facb249d63a043e04aa66b86698e1e51d53abeaf64c148099e703e0370ab79`，已复制到运行包，认证桌面仍未验证。

## 未完成

- X509 只完成了 PEM 回调和同步决定契约。托管层尚未实现证书链校验、主机名校验、CRL/OCSP、证书 pin 或 known-hosts 持久化。
- NLA 只完成了 settings 层面的无降级契约，尚未用真实端点验证 NLA 凭据和协商行为。
- Managed 与 UI 已接入 Native 会话及剪贴板 ABI，真实交互路径仍未端到端验证。
- 未连接真实 RDP 端点，未完成端到端桌面显示验证。
- 剪贴板 Native 合同已实现并通过原生生命周期回归，最终候选已复制到运行包；真实 RDP、系统剪贴板、本机文件读取和保存目录写入仍未验证。
- 未实现音频、设备重定向、全屏或客户端主动 resize。
- 未验证真实网关路由或持久化证书交互。
- 未进行正式安全审计、性能验收或发布打包。

## 发布包边界

- 当前 `native/runtimes/win-x64/native` 为六个 DLL：`Remote.FreeRdp.Bridge.dll`、`freerdp-client3.dll`、`freerdp3.dll`、`winpr3.dll`、`libcrypto-3-x64.dll`、`libssl-3-x64.dll`。
- `Remote.UI.csproj` 仅在显式 `RuntimeIdentifier=win-x64` 或 Windows x64 SDK 主机无 RID 构建时，把六个 DLL 和 `manifest.json` 复制到输出与发布目录。Linux 不生成占位 DLL，也不加载 native。
- `manifest.json` 记录 ABI 1、capability `111`（`0x6F`）、六个 DLL 及哈希，`production_ready=false`。当前 bridge 哈希指向 `artifacts/verify/rdp-f5-fix/native-release` 的最终候选，验收与复制入库由独立步骤完成；认证桌面仍未验证。
- 许可证原文和第三方 notice 位于 `native/third-party`，构建输出复制到 `licenses`。
- 日常 MSBuild 不调用 CMake、不联网；native 重编和版本升级走独立流程。
- 部署机必须安装官方 Microsoft Visual C++ x64 Runtime，已验版本 `14.52.37029`。`vcruntime140.dll` 等 Microsoft runtime 不随包分发；Windows UCRT 和 System DLL 由系统提供。
