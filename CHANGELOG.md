# 更新日志

## 未发布

记录日期 2026-12-12

### 发布与打包

- 新增 Native AOT 单文件发布，原生库随可执行文件嵌入，启动时校验并释放到用户缓存，无需安装 .NET。
- 配置 Windows、Linux、macOS 各 x64 和 ARM64 的原生构建与运行验证。
- 统一产物命名为 `Remote-<RID>`，例如 `Remote-win-x64.exe`、`Remote-linux-arm64` 和 `Remote-osx-arm64`。
- 新增 GitHub Actions 发布流程，仅接受 `master` 历史中的版本标签，去掉标签前缀 `v` 作为应用版本。
- 所有平台打包与 smoke 验证成功后，发布带更新日志、SHA256 校验和和许可证的 Release。
- 支持按版本维护人工更新日志；未提供时，从真实 Git 提交生成日志，并正确处理稳定版与预发布标签的顺序。
- 支持恢复中断的草稿发布，完整上传产物后再公开 Release。
- 参考 VelaShell 的发布形式，新增 Windows 在线安装器、x64/ARM64 离线安装器和 ZIP 便携包。
- Windows 在线安装器按系统架构下载同版本包并校验 SHA256，离线安装器内置 AOT 主程序；按用户安装，卸载保留用户数据。
- 新增 Linux x64/ARM64 的 RPM、DEB、AppImage 和 tar.gz，提供应用图标、桌面入口及 `remote` 命令。
- 新增 macOS Intel/Apple 芯片的 DMG 和 tar.gz，包含 `Remote.app`，使用 ad hoc 签名。
- 修复 macOS 打包时 `lipo -verify_arch` 的参数顺序，避免将 AOT 文件路径误识别为架构名。
- Release 附件统一采用版本化名称，如 `Remote-1.2.3-win-x64-setup.exe`，包内仍使用 `Remote-win-x64.exe`，不暴露 `Remote.UI` 工程名。
- 发布前校验完整的 17 个安装与便携包，随每个包携带许可证，并对所有 Release 附件生成 SHA256 校验和。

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

- 调整工作区、主机库、SSH/RDP 会话和工具面板的布局与配色。
- 主机分组支持空分组持久化、批量移动和删除，删除分组时保留主机。
- 完善 SSH 内联任务与补全、SFTP 文件图标和面板复用、RDP 全屏交互。
- 移除 1Remote SQLite 导入，保留 JSON 导入与历史格式标识的兼容处理。

### 验证与平台范围

- 130 项定向回归测试通过。
- 64 项 SFTP 图标、文件浏览、面板复用和 SSH 文件面板回归测试通过。
- Windows x64 Native AOT 单文件已从独立发布目录完成 smoke 验证。
- Windows x64 AOT 修复版完成全部文件图标、真实文件列表绘制与子目录导航 smoke，并从已安装程序目录再次验证通过。
- Windows x64 ZIP 与离线安装器已实际生成，ZIP 解压后通过 AOT smoke，主程序与许可证哈希保持一致。
- Windows 在线安装器通过编译验证；本机 ARM64 输入仅用于安装器编译测试，正式 ARM64 产物由原生 CI 构建。
- GitHub Actions 配置检查，以及版本提取、更新日志和主分支标签门禁测试通过。
- Linux、macOS 和 Windows ARM64 由原生 CI 编译与打包验证，本机仅验证 Windows x64。
- 当前终端依赖缺少 `win-x86` 原生库，因此不发布 x86；尝试该 RID 会明确报告缺失依赖。
- 编译仍有部分依赖的 AOT/裁剪警告；Linux 桌面运行仍需要系统的 X11 和 Fontconfig 等依赖。
