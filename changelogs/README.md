# Release notes

[English](#english) | [简体中文](#简体中文)

## English

Before tagging a release, summarize the changes in the [changelog](../CHANGELOG.md#english) and commit `changelogs/release-notes-<version>.md`. Write the English section first and the Simplified Chinese section second. Start with `## English` and `## 简体中文`, using third-level headings within each section. See [1.0.8](release-notes-1.0.8.md) for an example.

Pushing a tag such as `v1.2.3` or `v1.2.3-beta.1` on a commit in the history of `master` triggers the release workflow. It strips the leading `v` and uses the matching file as the release body. If the file is missing, the workflow groups commits since the previous tag by type. For the first release, it uses the full history.

The workflow adds the title, download table, installation instructions, and comparison link. It builds and smoke-tests six Native AOT desktop targets and publishes 17 desktop packages, the Android APK, checksums and licenses. NestDeck iOS builds the IPA from the same commit using the original run number, then updates the assets, checksums and download table. Runner allocation failures trigger two retries after 2 and 4 minutes.

For manual recovery, select **Run workflow** on `master` and enter the original tag run ID (the number after `/actions/runs/`) in `source_run_id`. Choose **NestDeck Desktop and Mobile Release** if the original run ended before publication and its desktop, Android and notes artifacts are still available. Choose **NestDeck iOS** for an editable release with a pending IPA. Leave `attempt` at 1.

## 简体中文

打标签前，请在[更新日志](../CHANGELOG.md#简体中文)中概括变动，并提交对应版本的双语说明。先写 `## English`，再写 `## 简体中文`，每种语言下使用三级标题。可参考 [1.0.8 更新说明](release-notes-1.0.8.md)。

推送 `master` 历史中的 `vMAJOR.MINOR.PATCH` 标签会触发发布，例如 `v1.2.3`。预发布标签支持 `v1.2.3-beta.1`。

工作流从标签去掉 `v` 得到应用版本。六个桌面目标通过 Native AOT 编译和单文件 smoke 验证后，先发布 17 个桌面包、Android APK、校验和与许可证。NestDeck iOS 使用原标签提交和原构建号生成 IPA，补到同一版本并更新校验和与下载表。若 GitHub 确认未分配到运行器，依次等待 2 分钟和 4 分钟后重试，最多尝试 3 次。

手动恢复时，在 Actions 中选择下列工作流，点击 **Run workflow**，选择 `master`，在 `source_run_id` 填入原标签构建链接中 `/actions/runs/` 后的数字。

- **NestDeck Desktop and Mobile Release** 适用于原构建已结束、尚未公开发布，且桌面包、Android APK 和发布说明的构建产物仍可下载的情况。发布后自动触发 iOS 构建。
- **NestDeck iOS** 适用于已公开且可编辑、下载表显示 IPA 待补充的版本。`attempt` 保持 1。若 IPA 已上传，工作流会跳过编译并继续更新校验和与下载表。

工作流会读取 `changelogs/release-notes-<版本>.md` 的正文，例如 `release-notes-1.2.3.md`，并自动添加版本标题、下载表、安装说明和版本对比链接。

没有人工日志时，工作流从上一版本标签到当前标签的真实提交生成更新日志，分别列出新增与改进、修复和其他变更，并附完整比较链接。首个版本使用全部历史提交。
