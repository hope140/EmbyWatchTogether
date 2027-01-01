# 当前架构

本文描述当前代码已实现的结构与核心不变量；配置、构建、打包和 REST API 参考见 [`technical.md`](technical.md)，长期架构取舍见 [`adr/README.md`](adr/README.md)。当前版本与验证范围分别见[发布日志](releases/README.md)与[客户端兼容性](client-compatibility.md)。

## 运行时边界

插件目标框架为 `netstandard2.0`，由 Emby Server 加载，不依赖外部同步服务。`Plugin` 暴露插件元数据、缩略图、配置变更事件与嵌入式页面；`WatchTogetherEntryPoint` 负责启动、配置热更新和停止时释放运行时对象。

## 组件与数据流

```text
Emby 已认证 WebSocket ──> RealtimeSyncCoordinator ──> 房间目标与执行报告
Emby 会话事件 ──> SessionBridge ──> 连接唤醒和身份核验
页面读取 ──> SessionBridgeSnapshotProvider ──> SessionSelector
房间提示 ──> SyncNotificationDispatcher ──> SessionBridgeCommandIssuer

Plugin ──> WatchTogetherEntryPoint ──> RoomManager ──> RoomStore (rooms.json)
      │                           ├──> RoomInvitationManager (memory)
      │                           ├──> NotificationLanguageStore (notification-languages.json)
      │                           └──> WatchTogetherService + embedded Web UI
      ├──> GitHubTokenStore (github-token.json)
      └──> WatchTogetherUpdateTask ──> PluginUpdateManager ──> GitHubReleaseClient + ReleaseSignatureVerifier
```

- **`SessionBridge`** 将 Emby 会话与播放事件适配为快照及连接唤醒。同步目标通过已绑定的 WebSocket 下行，页面与提示按需查询会话。
- **`SessionSelector`**：按 60 秒过期、同用户 15 秒相对落后、共同 Item 对称 maximin 评分和能力等级选择会话，并绑定 session identity。同分或同账号多设备播放同一影片时，若存在唯一与当前已绑定 `SessionId + ItemId` 一致且保持原始远控资格的会话，优先维持该绑定，避免被更活跃的同账号设备抢占；原会话退出、停止、换片、失去远控、落后超 15 秒或显式重新同步后恢复正常重选。多共同 Item 完全同分或无有效唯一绑定时安全等待。
- **`RoomManager` / `RoomStore`**：`RoomManager` 管理房间元数据与每房间 `RoomRuntime`；房间命令、消息目标和暂离副作用均在每房间 gate 内重新校验当前房间引用、成员关系、服务器和会话身份，消息网络发送在退出 gate 后通过 5 秒有界 issuer 执行。`RoomStore` 只持久化房间元数据（含 `CreatorUserId`、`IsSelfService`），空白房间名在锁内分配不重复的四位编号并持久化（按创建/接受页面语言生成默认前缀，缺省回退简体中文）。 执行暂离时先在房间锁内记录原播放对象，管理员批量控制和提示也按首次选中的设备逐端复核。加载房间时用大小写无关的成员集合检查重复归属。
- **`RoomInvitationManager`**：纯内存管理 15 分钟有效的一次性邀请码，只保存 SHA-256 校验值与元数据（每创建者最多 3 个、全局 100 个；接受按用户每分钟 5 次、全局每分钟 100 次限流）。接受操作在同一串行边界内原子创建双人房间并清除该创建者的全部待接受邀请；服务器重启清空未接受邀请。取舍见 [ADR-001](adr/001-self-service-invitations.md)。
- **实时同步**由 [RealtimeSyncCoordinator](../src/EmbyWatchTogether/RealtimeSyncCoordinator.cs) 管理生命周期，[Timeline](../src/EmbyWatchTogether/RealtimeSyncCoordinator.Timeline.cs) 维护房间目标，[Delivery](../src/EmbyWatchTogether/RealtimeSyncCoordinator.Delivery.cs) 在锁外按连接发送。协议和实机验收边界见 [V2](realtime-sync-protocol.md) 和 [ADR-006](adr/006-realtime-target.md)。
- **`BoundedSessionDispatch` / `SessionBridgeCommandIssuer`**：独立 5 秒有界等待覆盖同步阻塞与不响应取消的 Task；同一 Session 的播放控制与 `PlayItem` 共用 `playback:` 槽位，`DisplayMessage` 使用独立 `message:` 槽位，两类通道共享每 issuer 64 个未完成传输上限。超时后不回写迟到结果，同一通道未完成期间拒绝叠加；已进入底层的物理发送不可撤回。
- **`SyncNotificationDispatcher`**：每引擎单发送 worker 与按需唤醒 Timer，队列上限 64 条、单调时钟寿命 10 秒。发送前在房间 gate 内复核房间、服务器、成员、Session/Item、快照保护、通知开关与业务语义，门外发送，不修改同步状态。停止时清空队列并取消在途请求，不等待阻塞的取消回调。管理员主动 `Message` 不受自动通知开关限制。取舍见 [ADR-005](adr/005-sync-notification-dispatch.md)。
- **`WatchTogetherService`**：提供 REST 接口并在服务端独立校验认证、管理员权限、成员关系与房间初始化状态；房间响应只含当前房间两名参与者的受限摘要，不暴露全站用户目录。`GET /WatchTogether/Rooms/{Id}/Diagnostics` 在房间 gate 内返回只读、有界、脱敏的内存诊断 DTO（`userA`/`userB` 别名、短 hash、稳定错误码，不含用户名/GUID/Token/路径/异常文本）。
- **多语言与通知语言**：页面打开时向 `/WatchTogether/NotificationLanguage` 提交当前界面语言，按账号持久化于 `notification-languages.json`（无记录或读取失败默认简体中文，同账号多设备以最后成功保存为准）；固定播放通知按接收者语言翻译，管理员自定义消息保留原文。
- **配置锁与内置更新任务**：`Plugin` 的普通设置保存与安装后的 `PendingUpdateVersion` 持久化共用配置锁；普通设置提交保留当前内部 `PendingUpdateVersion`，更新管理器仅在安装确认后写入待重启版本。`WatchTogetherUpdateTask` 的管理员更新提示通过按 `ISessionManager` 共享的有界发送槽位执行（最多等待 5 秒），提示失败或超时不阻断安装、不改写已安装事实。

## 同步控制与运行时边界

- 房间内双方均可暂停、继续和定位，主控决定媒体和基础倍速。所有动作统一更新目标。加入、离开、撤权或设备更换会使不再匹配的目标失效。
- 唤醒时按房间成员建立一次查询表，只检查待配对设备的连接状态。主控的就绪观测提供首次播放位置，首帧、播放会话和队列确认由客户端负责。只有已确认的媒体才能影响共同缓冲。用户暂停优先于临时等待。
- 管理员请求播放卡片时，在房间锁外按需一次读取主控候选会话。两端的暂停状态分别取自该媒体的有效报告。进度使用主控实测位置，只有设备、会话、影片和媒体源指向唯一且新鲜的时长时才计算百分比。用于匹配的设备和会话标识不进入卡片。
- 服务端共用一个一次性定时器。绑定、退出或截止时间提前时重新计算最近一次检查。稳定上报只延长租约时沿用原定时器，唤醒后复核实际截止时间，不为每条心跳扫描所有连接。空闲时不启用播放轮询，稳定状态下使用执行报告校时。
- 旧轮询代码仅存放在测试项目的 PollingReference，用于对照旧行为。旧的轮询间隔设置不控制 V2 的续租和进度采样。

## 嵌入式 UI

- **页面与缓存键**：共享嵌入式 HTML/AMD 控制器拆分为房间、创建与邀请、设置、后台管理（仅管理员）四页，当前页面与控制器键为 `WatchTogetherRoomsV49`、`WatchTogetherInviteV49`、`WatchTogetherSettingsV49`、`WatchTogetherAdminV49` 与 `WatchTogetherNativeV49.js`（仅房间页注册到用户菜单；菜单名按服务器 `UICulture` 显示“同映”或“Watch Together”）。词典独立存放在 `translations.json`，构建时嵌入同一个 AMD 控制器。修改页面、脚本或词典时同步递增这些键。
- **权限与生命周期**：页面通过 `getCurrentUser({ enableCache: false })` 核对当前用户 ID 与 `Policy.IsAdministrator` 后再注册 `mainTabsManager` 标签；角色读取失败不授予管理权限，仅管理员请求 `/WatchTogether/Users` 与 `/WatchTogether/GitHubToken`（Token 不回显，离页清空敏感输入）。所有异步回写、确认对话框、图片事件和离页清理均绑定页面代次、账号与服务器身份；清理时同步恢复静态操作按钮状态。
- **布局与控件**：沿用宿主 `readOnlyContent auto-center` 侧栏对齐，在插件作用域扩展至最大 1180px，窄屏堆叠单列；表单控件使用宿主原生 `emby-input`、`emby-select`（4 个单选控件）、`emby-checkbox`、`emby-button`（保留动态构造类，显式 flex 居中，普通操作 `raised raised-outline`，主操作 `raised button-submit`）。
- **轮询、媒体与反馈**：房间页请求 `Scope=mine`，后台页请求 `Scope=all&IncludePlayback=true`，前台每秒轮询、后台暂停并按路径去重。房间片名与背景图在严格状态/成员/同 Item 校验及 10 秒新鲜度内通过当前用户 `getItem` 与同源 `getImageUrl` 读取；头像仅取当前房间两名成员并经同源 `getUserImageUrl` 加载，失败回退首字并在代次内抑制重试。片名与图片地址不进入诊断导出。创建结果、列表刷新错误与配置保存三阶段（读取/提交/回读）分别独立反馈。设置页允许修正旧配置。保存前重新读取配置，只覆盖三个开关与更新通道，回读时四项类型和值均匹配才提示成功。页面一旦读到有效的轮询间隔，后续配置响应都须包含该字段且为有限正数。

## 发布与更新信任边界

插件通过 Emby 计划任务 `Watch Together → Update Plugin`（`WatchTogetherUpdateTask` / `PluginUpdateManager` / `GitHubReleaseClient`）检查与安装来自 GitHub Releases 的签名更新：`stable` 仅通过固定 `releases/latest/download/<asset>` 地址获取正式版，`beta` 通过 GitHub Releases API 在非 draft stable 与 prerelease 中选择最高规范版本（可选附带只读 GitHub Token，固定资产下载与 `stable` 不携带 Token）。两种通道均须通过 `ReleaseSignatureVerifier` 与 `ReleaseTrustStore`（内置生产公钥 `prod-2026-08`）对 canonical manifest、RSA PKCS#1 v1.5 + SHA-256 签名、流式 SHA-256、文件大小与程序集身份的 fail closed 校验；校验通过后交由 Emby 插件安装器在下次重启时替换 DLL（插件不自行覆写 DLL 或重启服务器）。GitHub Actions 的签名发布流程同时支持手动 `workflow_dispatch` 与[审核式发布请求 PR](release-requests.md)（独立 checkout 受信任控制器与源码，复用 `release` Environment 与串行锁，不覆盖已有 tag 或 Release），取舍见 [ADR-004](adr/004-reviewed-release-requests.md)。

## 证据与维护

上述结论对应 [`src/EmbyWatchTogether`](../src/EmbyWatchTogether) 与 [`tests/EmbyWatchTogether.Tests`](../tests/EmbyWatchTogether.Tests) 实现。跨组件变更应先补测试或证据再更新本文，长期架构取舍另建 ADR。
