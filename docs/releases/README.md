# 发布日志

本页按正式版和测试版分组，各组历史按四段数字版本从高到低排列。GitHub Releases 的显示顺序可能不同。普通用户先看对应版本的 Release Notes；开发者和维护者还应阅读 [`docs/versioning.md`](../versioning.md) 与 [`docs/technical.md`](../technical.md)。

## 当前正式版

- [v1.8.1.0 发布说明](v1.8.1.0.md) · [GitHub Release 与下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.0)：新增界面语言，改进多房间同步及房间操作。

## 当前测试版

- [v1.8.1.19 测试版说明](v1.8.1.19.md) · [GitHub Pre-release 下载页](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.19)。两端需支持 V2。修复 Emby Web 4.11 中创建房间时参与者和主用户下拉框变窄的问题。


## 历史正式版

- [v1.8.0.0 说明](v1.8.0.0.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.0.0)

- [v1.7.3.0 说明](v1.7.3.0.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.3.0)
- [v1.7.1.0 说明](v1.7.1.0.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.1.0)
- [v1.6.1.0](v1.6.1.0.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.6.1.0)
- [v1.5.0.0](v1.5.0.0.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.5.0.0)
- [v1.4.5.0](v1.4.5.0.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.4.5.0)
- [v1.4.4.0](v1.4.4.0.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.4.4.0)
- [v1.4.3.0](v1.4.3.0.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.4.3.0)
- [v1.4.2.0](v1.4.2.0.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.4.2.0)
- [v1.4.1.0](v1.4.1.0.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.4.1.0)
- [v1.4.0.0](v1.4.0.0.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.4.0.0)
- [v1.3.0.0](v1.3.0.0.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.3.0.0)
- [v1.2.0.1](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.2.0.1)
- [v1.1.0.0](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.1.0.0)
- [v1.0.0.0](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.0.0.0)

## 历史测试版

- [v1.8.1.18](v1.8.1.18.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.18)。两端需支持 V2。改进慢网校时、起播和切集后停播，修复房间进度与偏差显示。
- [v1.8.1.17](v1.8.1.17.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.17)。两端需支持 V2。统一房间目标与播放确认，改进缓冲等待和连续换集。
- [v1.8.1.16](v1.8.1.16.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.16)。实时 WebSocket v1 协议新增可选 `startupPending` 起播就绪状态与 25 秒有界首帧回执窗口，配合 EmbyPCClient 修复主控暂停时被控端进房卡转圈的问题。
- [v1.8.1.15 测试版说明](v1.8.1.15.md) · [GitHub Pre-release 下载页](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.15)。修复实时同步权威时钟推进、同账号多设备隔离、指令回执确认与重试、管理员控制冲突、一方退出暂停交接与多房间删房清理。
- [v1.8.1.14 测试版说明](v1.8.1.14.md) · [GitHub Pre-release 下载页](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.14)。为原生 WebSocket v1 实时同步通道补齐非阻塞多语言 Toast 提示（对齐、暂停/继续/跳转、缓冲等待与主控切集），复用原有通知开关与能力过滤。
- [v1.8.1.13 测试版说明](v1.8.1.13.md) · [GitHub Pre-release 下载页](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.13)。新增可选 Emby 原生 WebSocket v1 实时同步通道（双端播放/暂停/跳转、缓冲等待、主控切集），异常或断连时自动无缝回退原有纯服务端同步。
- [v1.8.1.12 测试版说明](v1.8.1.12.md) · [GitHub Pre-release 下载页](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.12)。改进两端错开上报时的进度同步，减少补报后的意外暂停，支持在设置页修正旧配置。
- [v1.8.1.11 测试版说明](v1.8.1.11.md) · [GitHub Pre-release 下载页](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.11)。修复同账号多设备误控和重新同步跟随旧影片的问题，减少起播及进度补报时的意外暂停。
- [v1.8.1.10 测试版说明](v1.8.1.10.md) · [GitHub Pre-release 下载页](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.10)。改进播放进度判断，减少上报短暂延迟或缓冲恢复时误触发的暂停与跳转。
- [v1.8.1.9 测试版说明](v1.8.1.9.md) · [GitHub Pre-release 下载页](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.9)。恢复内置 GitHub 签名自动更新（计划任务、更新通道与可选 GitHub Token 设置，支持 10 种界面语言），缓存键升至 `V45`。
- [v1.8.1.8 测试版说明](v1.8.1.8.md) · [GitHub Pre-release 下载页](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.8)。优化多房间接力调度、按需唤醒、长时运行内存边界、状态查询减锁与诊断准确性，缓存键升至 `V44`。需手动安装。
- [v1.8.1.7 测试版说明](v1.8.1.7.md) · [GitHub Pre-release 下载页](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.7)。完善起播位置就绪超时、暂停对齐停稳目标与不可用状态清理。需手动安装。
- [v1.8.1.6 测试版说明](v1.8.1.6.md) · [GitHub Pre-release 下载页](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.6)。改进主控端已暂停时被控端入房一直转圈的问题，先确认进度推进后再定格暂停。需手动安装。
- [v1.8.1.5 测试版说明](v1.8.1.5.md) · [GitHub Pre-release 下载页](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.5)。修复同账号多设备同影片来回切换，统一用户 ID 大小写比较并清理同步冗余。需手动安装。
- [v1.8.1.4 测试版说明](v1.8.1.4.md) · [GitHub Pre-release 下载页](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.4)。修复重开同一视频和房间刷新问题，调整同步提示。需手动安装。
- [v1.8.0.5 测试版说明](v1.8.0.5.md) · [GitHub Pre-release 下载页](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.0.5)。改进多房间同步、命令计时、暂离暂停、结束房间与换集显示。

- [v1.8.0.4 测试版说明](v1.8.0.4.md) · [GitHub Pre-release 下载页](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.0.4)。新增西班牙语和巴西葡萄牙语。
- [v1.8.0.3 测试版说明](v1.8.0.3.md) · [GitHub Pre-release 下载页](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.0.3)。修复等待位置时的暂停、换片恢复时的漏报，以及俄语窄屏按钮溢出。
- [v1.8.0.2 测试版说明](v1.8.0.2.md) · [GitHub Pre-release 下载页](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.0.2)。新增日语、韩语、俄语、法语和德语。
- [v1.8.0.1 测试版说明](v1.8.0.1.md) · [GitHub Pre-release 下载页](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.0.1)。更新邀请与房间状态显示，修复缺失位置引起的错误跳转。
- [v1.7.3.5 测试版说明](v1.7.3.5.md) · [GitHub Pre-release 与下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.3.5)，修复同步恢复后仍显示旧错误。
- [v1.7.3.4 测试版说明](v1.7.3.4.md) · [GitHub Pre-release 与下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.3.4)，房间每秒自动刷新、空邀请码提示和后台双层卡片。
- [v1.7.3.3 测试版说明](v1.7.3.3.md) · [GitHub Pre-release 与下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.3.3)，管理员后台、本人房间过滤与邀请页反馈。保留简体中文、繁体中文和英文界面。
- [v1.7.3.1 测试版说明](v1.7.3.1.md) · [GitHub Pre-release](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.3.1)，多语言界面及按账号保存的播放通知语言。
- [v1.7.2.20 测试版说明](v1.7.2.20.md) · [GitHub 发布状态与下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.20)：重新同步按钮和管理员设置页文案。
- [v1.7.2.19 测试版说明](v1.7.2.19.md) · [GitHub 发布状态与下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.19)：可选房间名称、随机四位编号与邀请复制反馈。
- [v1.7.2.18 测试版说明](v1.7.2.18.md) · [GitHub 发布状态与下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.18) · [发布核验](../maintenance/v1.7.2.18-beta-publication.md)：卡片图与双人图标、普通账号角色读取及 V21 缓存更新。
- [v1.7.2.17 测试版说明](v1.7.2.17.md) · [GitHub 发布状态与下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.17)：精简操作文案，区分结束与删除反馈。
- [v1.7.2.16 测试版说明](v1.7.2.16.md) · [GitHub 发布状态与下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.16) · [发布状态核查](../maintenance/v1.7.2.16-beta-publication.md)：成功通知、创建表单与配置保存阶段结果反馈；保存异常由自动测试覆盖。
- [v1.7.2.15 测试版说明](v1.7.2.15.md) · [GitHub 发布状态与下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.15)：页面文案与标题整理、列表刷新失败就近反馈；真实客户端继续日常观察。
- [v1.7.2.14 测试版说明](v1.7.2.14.md) · [GitHub 发布状态与下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.14)：宿主通用确认框与过期操作保护。
- [v1.7.2.13 测试版说明](v1.7.2.13.md) · [GitHub 发布状态与下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.13) · [发布状态核查](../maintenance/v1.7.2.13-beta-publication.md)：自动等待提示与提前继续后的自然对齐恢复；用户于 2026-11-11 宣布总体验收通过，并继续一周观察，逐项证据边界见[兼容性记录](../client-compatibility.md)。
- [v1.7.2.12 测试版说明](v1.7.2.12.md)：换集提示合并、失效复核与通知开关的逐条生效边界。 · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.12)
- [v1.7.2.11 测试版说明](v1.7.2.11.md)：停止来源的排队命令撤销与 Theater 换集能力兼容。 · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.11)
- [v1.7.2.10 测试版说明](v1.7.2.10.md)：停止后晚到换集历史与控制资格分离。 · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.10)
- [v1.7.2.9 测试版说明](v1.7.2.9.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.9)，停止播放代次与旧快照保护。
- [v1.7.2.8 测试版说明](v1.7.2.8.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.8)，停止播放代次与旧快照保护。
- [v1.7.2.7 测试版说明](v1.7.2.7.md) · [发布核验记录](../maintenance/v1.7.2.7-beta-publication.md)：换集暂停等待与停止后恢复确认。 · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.7)
- [v1.7.2.6 测试版说明](v1.7.2.6.md) · [GitHub Pre-release 与下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.6) · [发布核验记录](../maintenance/v1.7.2.6-beta-publication.md)：创建表单显示明确成功与失败结果，列表刷新失败保留创建成功事实。
- [v1.7.2.5 测试版说明](v1.7.2.5.md) · [GitHub Pre-release 与下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.5) · [发布核验记录](../maintenance/v1.7.2.5-beta-publication.md)：停止同步、提示发送和更新安装的边界保护，以及诊断提示与打包修正；真实服务器升级和双端播放验收尚待执行。
- [v1.7.2.4 测试版说明](v1.7.2.4.md) · [GitHub Pre-release](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.4) · [发布核验记录](../maintenance/v1.7.2.4-beta-publication.md)：待生效更新版本保护与文档整理。
- [v1.7.2.3 测试版说明](v1.7.2.3.md) · [GitHub Pre-release](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.3)：同步提示与快照保护改进。
- [v1.7.2.2 测试版说明](v1.7.2.2.md) · [GitHub Pre-release](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.2)。
- [v1.7.0.1](v1.7.0.1.md) 测试版说明 · [发布核验记录](../maintenance/v1.7.0.1-beta-publication.md)。 · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.0.1)
- [v1.7.0.0 测试版说明](v1.7.0.0.md) · [GitHub Pre-release](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.0.0)：原生分页、视频信息与用户头像展示。
- [v1.6.0.5](v1.6.0.5.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.6.0.5)
- [v1.6.0.4](v1.6.0.4.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.6.0.4)
- [v1.6.0.3](v1.6.0.3.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.6.0.3)
- [v1.6.0.2](v1.6.0.2.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.6.0.2)
- [v1.6.0.1](v1.6.0.1.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.6.0.1)
- [v1.5.0.3](v1.5.0.3.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.5.0.3)
- [v1.5.0.2](v1.5.0.2.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.5.0.2)
- [v1.5.0.1](v1.5.0.1.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.5.0.1)
- [v1.4.5.2](v1.4.5.2.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.4.5.2)
- [v1.4.5.1](v1.4.5.1.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.4.5.1)
- [v1.4.4.6](v1.4.4.6.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.4.4.6)
- [v1.4.4.5](v1.4.4.5.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.4.4.5)
- [v1.4.4.4](v1.4.4.4.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.4.4.4)
- [v1.4.4.3](v1.4.4.3.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.4.4.3)
- [v1.4.4.2](v1.4.4.2.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.4.4.2)
- [v1.4.4.1](v1.4.4.1.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.4.4.1)
- [v1.4.3.2](v1.4.3.2.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.4.3.2)
- [v1.4.3.1](v1.4.3.1.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.4.3.1)
- [v1.4.2.2](v1.4.2.2.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.4.2.2)
- [v1.4.2.1](v1.4.2.1.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.4.2.1)
- [v1.3.0.6](v1.3.0.6.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.3.0.6)
- [v1.3.0.2](v1.3.0.2.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.3.0.2)
- [v1.3.0.1](v1.3.0.1.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.3.0.1)
- [v1.2.0.16](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.2.0.16)
- [v1.2.0.15](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.2.0.15)
- [v1.2.0.13](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.2.0.13)
- [v1.2.0.9](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.2.0.9)

## 测试候选记录

- [v1.7.2.1](v1.7.2.1.md)、[v1.7.2.0](v1.7.2.0.md)：测试候选记录，并非公开 GitHub Release。

## 发布通道

- `main` 对应 stable，`beta` 对应 prerelease；维护者可手动运行发布 workflow，或通过[经审核的发布请求](../release-requests.md)按通道发布。
- 新 tag 使用四段数字格式，例如 `v1.6.1.0`；不得添加 `-beta` 或 `-rc` 后缀。
- 插件默认使用 `stable`；管理员可在配置页选择 `beta`，更新任务按所选通道获取并安装。
- 静态测试、自动安装和维护者检查不等于真实客户端验收；Release Notes 只描述已有证据。

新 Release 标题使用 `<tag> 正式版`（stable）或 `<tag> 测试版`（beta），tag 与后缀之间为一个半角空格；旧审核请求的重试沿用原始标题。

发版时同步更新中英文 README、相应通道的当前版本和历史索引，具体见[发布检查](../versioning.md#发布检查)。每个新建的 stable 或 beta tag 必须对应一个 `docs/releases/v<version>.md` 文件。正文使用简体中文，面向普通用户说明用户可见变化、配置兼容性和升级注意事项，不包含内部协作过程、敏感信息或未经验证的夸大描述。历史公开 Release 若仓库没有对应本地文件，索引直接链接其 GitHub Release 页面；这不改变新版本 Release Notes 门禁。

## 模板

```markdown
# Watch Together vX.Y.Z.W

## 新增与改进

- 面向用户的变化。

## 配置与兼容性

- 配置默认值、热更新和兼容性说明。

## 升级注意

- 重启、回滚或人工验收要求。
```

