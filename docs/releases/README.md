# 发布日志

本页按正式版和测试版分组，各组历史按四段数字版本从高到低排列。普通用户直接查看对应版本的发布说明；版本号规则与发版检查见 [`docs/versioning.md`](../versioning.md)，审核式云端发布见 [`docs/release-requests.md`](../release-requests.md)。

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
- [v1.8.1.15](v1.8.1.15.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.15)。修复实时同步权威时钟推进、同账号多设备隔离、指令回执确认与重试、管理员控制冲突、一方退出暂停交接与多房间删房清理。
- [v1.8.1.14](v1.8.1.14.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.14)。为原生 WebSocket v1 实时同步通道补齐非阻塞多语言 Toast 提示（对齐、暂停/继续/跳转、缓冲等待与主控切集），复用原有通知开关与能力过滤。

- [v1.8.1.13](v1.8.1.13.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.13)。新增复用 Emby 原生 WebSocket 的可选 v1 实时同步通道（支持双端播放/暂停/跳转、缓冲等待、主控切集与无缝回退旧状态机）。
- [v1.8.1.12](v1.8.1.12.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.12)。改进两端错开上报时的进度同步，减少补报后的意外暂停，支持在设置页修正旧配置。
- [v1.8.1.11](v1.8.1.11.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.11)。修复同账号多设备误控和重新同步跟随旧影片的问题，减少起播及进度补报时的意外暂停。
- [v1.8.1.10](v1.8.1.10.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.10)：修复短暂断报后一次补齐播放进度被误判为手动跳转的问题。
- [v1.8.1.9](v1.8.1.9.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.9)：恢复内置 GitHub 签名自动更新（计划任务、更新通道与可选 GitHub Token 设置，支持 10 种界面语言），缓存键升至 `V45`。
- [v1.8.1.8](v1.8.1.8.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.8)：优化多房间接力调度、按需唤醒、长时运行内存边界、状态查询减锁与诊断准确性。
- [v1.8.1.7](v1.8.1.7.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.7)：完善起播位置就绪超时、暂停对齐停稳目标与不可用状态清理。
- [v1.8.1.6](v1.8.1.6.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.6)：主控暂停时被控播放态入房先确认推进再定格暂停。
- [v1.8.1.5](v1.8.1.5.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.5)：修复同账号多设备同影片来回切换，统一用户 ID 大小写比较。
- [v1.8.1.4](v1.8.1.4.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.4)：修复同片重开和房间状态刷新，更新同步与控制提示。
- [v1.8.1.3](v1.8.1.3.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.3)：改进同播加入、重开对齐与旧指令处理。
- [v1.8.1.2](v1.8.1.2.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.2)：优化重新同步与诊断操作，移除内置 GitHub 更新。
- [v1.8.0.5](v1.8.0.5.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.0.5)：改进多房间同步、命令计时、暂离暂停、结束房间与换集显示。
- [v1.8.0.4](v1.8.0.4.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.0.4)：新增西班牙语和巴西葡萄牙语。
- [v1.8.0.3](v1.8.0.3.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.0.3)：修复等待位置暂停、换片恢复漏报及俄语窄屏按钮溢出。
- [v1.8.0.2](v1.8.0.2.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.0.2)：新增日语、韩语、俄语、法语和德语。
- [v1.8.0.1](v1.8.0.1.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.0.1)：更新邀请与房间状态显示，修复缺失位置引起的错误跳转。
- [v1.7.3.5](v1.7.3.5.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.3.5)：修复同步恢复后仍显示旧错误。
- [v1.7.3.4](v1.7.3.4.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.3.4)：房间每秒自动刷新、空邀请码提示和后台双层卡片。
- [v1.7.3.3](v1.7.3.3.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.3.3)：管理员后台、本人房间过滤与邀请页反馈。
- [v1.7.3.1](v1.7.3.1.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.3.1)：多语言界面及按账号保存的播放通知语言。
- [v1.7.2.20](v1.7.2.20.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.20)：重新同步按钮和管理员设置页文案。
- [v1.7.2.19](v1.7.2.19.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.19)：可选房间名称、随机四位编号与邀请复制反馈。
- [v1.7.2.18](v1.7.2.18.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.18)：卡片图与双人图标、普通账号角色读取及缓存键更新。
- [v1.7.2.17](v1.7.2.17.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.17)：精简操作文案，区分结束与删除反馈。
- [v1.7.2.16](v1.7.2.16.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.16)：成功通知、创建表单与配置保存阶段结果反馈。
- [v1.7.2.15](v1.7.2.15.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.15)：页面文案与标题整理、列表刷新失败就近反馈。
- [v1.7.2.14](v1.7.2.14.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.14)：宿主通用确认框与过期操作保护。
- [v1.7.2.13](v1.7.2.13.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.13)：自动等待提示与提前继续后的自然对齐恢复。
- [v1.7.2.12](v1.7.2.12.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.12)：换集提示合并、失效复核与通知开关逐条生效边界。
- [v1.7.2.11](v1.7.2.11.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.11)：停止来源的排队命令撤销与 Theater 换集能力兼容。
- [v1.7.2.10](v1.7.2.10.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.10)：停止后晚到换集历史与控制资格分离。
- [v1.7.2.9](v1.7.2.9.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.9)：停止播放代次与旧快照保护。
- [v1.7.2.8](v1.7.2.8.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.8)：停止播放代次与旧快照保护。
- [v1.7.2.7](v1.7.2.7.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.7)：换集暂停等待与停止后恢复确认。
- [v1.7.2.6](v1.7.2.6.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.6)：创建表单成功/失败与列表刷新结果隔离。
- [v1.7.2.5](v1.7.2.5.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.5)：停止同步、提示发送和更新安装边界保护。
- [v1.7.2.4](v1.7.2.4.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.4)：待生效更新版本保护与文档整理。
- [v1.7.2.3](v1.7.2.3.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.3)：同步提示与快照保护改进。
- [v1.7.2.2](v1.7.2.2.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.2.2)
- [v1.7.0.1](v1.7.0.1.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.0.1)
- [v1.7.0.0](v1.7.0.0.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.7.0.0)：原生分页、视频信息与用户头像展示。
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
- [v1.3.0.5](v1.3.0.5.md)、[v1.3.0.4](v1.3.0.4.md)、[v1.3.0.3](v1.3.0.3.md)
- [v1.3.0.2](v1.3.0.2.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.3.0.2)
- [v1.3.0.1](v1.3.0.1.md) · [下载](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.3.0.1)
- [v1.2.0.16](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.2.0.16)
- [v1.2.0.15](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.2.0.15)
- [v1.2.0.13](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.2.0.13)
- [v1.2.0.9](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.2.0.9)

## 未公开发布记录

- [v1.7.2.1](v1.7.2.1.md)、[v1.7.2.0](v1.7.2.0.md)、[v1.5.0.4](v1.5.0.4.md)：测试候选或发布尝试记录，非公开 GitHub Release。

## 发布说明约定

- 通道、版本号与发版同步检查统一以 [`docs/versioning.md`](../versioning.md) 为准。每个新建的 stable 或 beta tag 均须包含对应的中文 `docs/releases/v<version>.md`（UTF-8 无 BOM），面向普通用户说明可见变化、配置兼容与升级注意，并同步更新中英文 README 及本页当前版本入口。
- 新 Release 标题格式为 `<tag> 正式版`（stable）或 `<tag> 测试版`（beta）。

```markdown
# Watch Together vX.Y.Z.W

## 本次更新

- 面向用户的变化。

## 安装和更新

- 安装、配置兼容性与升级说明。
```
