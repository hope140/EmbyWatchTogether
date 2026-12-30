# Emby Watch Together · 同映

中文 · [English](README.en.md)

在同一台 Emby Server 上，两个人用各自的账号一起看。插件会同步暂停、继续和进度，主用户换片时也会尝试带另一方跟上，无需额外部署同步服务。

![Watch Together 房间页面示意](docs/images/watch-together-preview.png)

## 选择版本

| 通道 | 下载 | 适合谁 |
| --- | --- | --- |
| 正式版 | [v1.8.1.0](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.0) · [说明](docs/releases/v1.8.1.0.md) | 首次安装、日常使用 |
| 测试版 | [v1.8.1.16](https://github.com/hope140/EmbyWatchTogether/releases/tag/v1.8.1.16) · [说明](docs/releases/v1.8.1.16.md) | 实时 WebSocket v1 同步新增 `startupPending` 起播就绪协调（25 秒有界首帧回执窗口与就绪即收紧），配合 EmbyPCClient 修复主控暂停时被控进房卡转圈的问题。 |

## 安装

1. 从所选 Release 下载 `EmbyWatchTogether.zip`。
2. 停止 Emby Server，把解压得到的 `Emby.Plugins.WatchTogether.dll` 直接放进服务器数据目录下的 `plugins` 文件夹。如果是升级，先备份旧 DLL。
3. 启动服务器，在 **控制台 → 插件 → Watch Together** 确认已加载。

## 开始一起观看

1. 在 Emby 用户菜单打开 **Watch Together**（也可能显示为「同映」）。
2. 让管理员建房，或由一人生成邀请码，另一人在「邀请」里接受。
3. 两人用不同账号打开同一视频，必要时点「加入房间」，等同步完成。

## 文档与帮助

[使用指南：房间、更新、语言和排错](docs/user-guide.md#中文) · [客户端兼容性](docs/client-compatibility.md) · [版本记录](docs/releases/README.md) · [开发与翻译](docs/README.md)

[Apache License 2.0](LICENSE)
