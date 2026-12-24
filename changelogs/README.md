# Release notes

[English](#english) | [简体中文](#简体中文)

## English

Before tagging a release, summarize the changes in the [changelog](../CHANGELOG.md#english) and commit `changelogs/release-notes-<version>.md`. Write the English section first and the Simplified Chinese section second. Start with `## English` and `## 简体中文`, using third-level headings within each section. See [1.0.8](release-notes-1.0.8.md) for an example.

Pushing a tag such as `v1.2.3` or `v1.2.3-beta.1` on a commit in the history of `master` triggers the release workflow. It strips the leading `v` and uses the matching file as the release body. If the file is missing, the workflow groups commits since the previous tag by type. For the first release, it uses the full history.

The workflow adds the title, download table, installation instructions, and comparison link. It builds and smoke-tests six Native AOT desktop targets and verifies 17 desktop packages, an Android APK, and an iOS IPA before publishing. The release also includes checksums and licenses.

## 简体中文

打标签前，请在[更新日志](../CHANGELOG.md#简体中文)中概括变动，并提交对应版本的双语说明。先写 `## English`，再写 `## 简体中文`，每种语言下使用三级标题。可参考 [1.0.8 更新说明](release-notes-1.0.8.md)。

推送 `master` 历史中的 `vMAJOR.MINOR.PATCH` 标签会触发发布，例如 `v1.2.3`。预发布标签支持 `v1.2.3-beta.1`。

工作流从标签去掉 `v` 得到应用版本。六个桌面目标的 Native AOT 单文件全部通过编译和 smoke 验证，并生成 17 个桌面安装与便携包、Android APK 和 iOS IPA 共 19 个包后，才发布 NestDeck Release。Release 正文包含实际更新日志、各平台包名和安装说明，附件包含校验和与许可证。

工作流会读取 `changelogs/release-notes-<版本>.md` 的正文，例如 `release-notes-1.2.3.md`，并自动添加版本标题、下载表、安装说明和版本对比链接。

没有人工日志时，工作流从上一版本标签到当前标签的真实提交生成更新日志，分别列出新增与改进、修复和其他变更，并附完整比较链接。首个版本使用全部历史提交。
