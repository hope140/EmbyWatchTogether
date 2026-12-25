# Watch Together 使用指南 / User Guide

[中文](#中文) · [English](#english)

## 中文

[下载安装](../README.md#安装)

### 房间和邀请

- 每个房间两个人，使用同一台 Emby Server 上的不同账号。每个账号一次只参加一个房间。
- 管理员可在「创建与邀请」指定双方和主用户；普通用户也可以在「邀请」生成或接受邀请码。邀请码有效 15 分钟，只能用一次；可以手动复制或撤销，未接受的邀请会在服务器重启后失效。
- 在房间页查看双方状态、加入、暂离或重新同步。暂离会保留成员关系；结束房间会解除双方关系，不会删除媒体。
- 主用户换片时，插件会尝试让另一方打开同一视频并重新对齐；另一方自行换片不会把主用户带走。

### 管理、更新与语言

- 「后台管理」可查看全部房间、双方播放状态和主用户进度，也可结束同步。「设置」可调整一方停止时是否暂停另一方、停止提示、同步操作提示、更新通道（`stable` / `beta`）以及可选的只读 GitHub Token（缓解测试版查询限流，保存后不回显）。播放通知开关保存后在下一轮同步生效。
- 正式版 v1.8.1.0 与测试版 v1.8.1.9 起均内置 **控制台 → 计划任务 → Watch Together → Update Plugin** 自动检查并安装签名更新，安装后重启 Emby 生效。若当前运行的是历史测试版 v1.8.1.2–v1.8.1.8，请先[手动替换 DLL](../README.md#安装)升级到 v1.8.1.9，之后即可继续自动更新。
- 界面优先跟随 Emby 语言，取不到时尝试页面和浏览器语言。支持简体中文、繁体中文、英语、日语、韩语、俄语、法语、德语、西班牙语、巴西葡萄牙语；不支持的语言回退到英语。更改 Emby 语言后重新打开插件页即可。
- 播放通知沿用账号最近成功打开插件页时的语言，未保存过则用简体中文；同账号多设备以最后一次成功保存为准。管理员自定义文字保留原文。默认房间名在创建时确定，通过邀请码建房则按接受方页面的语言生成，不随之后的语言切换改名。

### 没有同步怎么办

1. 检查双方都在线、已加入房间，并打开了同一视频。尽量保持 1 倍速。
2. 用 Emby 自带的远控确认播放设备能接收暂停、继续和进度跳转。EWT 依赖客户端远控，不保证逐帧同步。已知差异见[兼容性记录](client-compatibility.md)。
3. 在房间页点「重新同步」。问题仍在时，展开「诊断」并点「导出」，提交脱敏文件，同时写上发生时间、服务器和双方客户端版本、操作步骤及实际结果。不要公开令牌或未脱敏的完整日志。

## English

[Download and install](../README.en.md#install)

### Rooms and invitations

- A room has two people using separate accounts on the same Emby Server. Each account can be in one room at a time.
- Administrators can choose both members and the primary user under **Create and Invite**. Regular users can generate or accept a code under **Invitations**. A code expires after 15 minutes and works once. You can copy or revoke it; restarting the server invalidates any unaccepted codes.
- In the room, you can check both players’ status, join, temporarily leave, or resync. Leaving preserves membership. Ending the room removes both members without deleting any media.
- When the primary user switches videos, the plugin tries to open the same video for the other viewer and realign playback. If the other viewer changes videos on their own, the primary stays on the current video.

### Administration, updates, and language

- **Administration** shows all rooms, both players’ status, and the primary user’s progress. It can also end sync. **Settings** controls whether stopping pauses the other player, stop notices, sync notices, the update channel (`stable` / `beta`), and an optional read-only GitHub token (for beta API rate limits; never shown after saving). Playback setting changes apply on the next sync cycle.
- Stable v1.8.1.0 and beta v1.8.1.9 onward include **Dashboard → Scheduled Tasks → Watch Together → Update Plugin** to check and install signed GitHub updates (restart Emby after installation). If you are on beta v1.8.1.2–v1.8.1.8, [replace the DLL manually](../README.en.md#install) once to reach v1.8.1.9 and resume automatic updates.
- The interface uses Emby’s language when available, otherwise the page or browser language. Supported languages are Simplified Chinese, Traditional Chinese, English, Japanese, Korean, Russian, French, German, Spanish, and Brazilian Portuguese. Unsupported languages fall back to English. Reopen the plugin page after changing Emby’s language.
- Playback notices use the language from the account’s last successful plugin page visit. The latest successful save wins across devices; the default is Simplified Chinese. Custom administrator messages are unchanged. Default room names are set at creation, using the accepting page’s language for invite-created rooms. Changing languages later does not rename a room.

### If playback does not sync

1. Check that both users are online, have joined the room, and have opened the same video. Use 1× playback speed.
2. Try Emby’s own remote controls to confirm the playback device receives pause, resume, and seek. EWT relies on those controls and does not promise frame-accurate sync. See [client compatibility](client-compatibility.md).
3. Select **Resync** in the room. If the issue persists, open **Diagnostics**, select **Export**, and include the redacted file with the time, server and client versions, steps, and what happened. Do not post tokens or unredacted logs.
