# 当前架构

本文描述当前代码已实现的结构与核心不变量；配置、构建、打包和 REST API 参考见 [`technical.md`](technical.md)，长期架构取舍见 [`adr/README.md`](adr/README.md)。当前版本与验证范围分别见[发布日志](releases/README.md)与[客户端兼容性](client-compatibility.md)。

## 运行时边界

插件目标框架为 `netstandard2.0`，由 Emby Server 加载，不依赖外部同步服务。`Plugin` 暴露插件元数据、缩略图、配置变更事件与嵌入式页面；`WatchTogetherEntryPoint` 负责启动、配置热更新和停止时释放运行时对象。

## 组件与数据流

```text
Emby SessionManager
        │
        ▼
SessionBridge ──> SessionBridgeSnapshotProvider ──> SessionSelector
        │                                                   │
        └──── SessionBridgeCommandIssuer <──────── SyncEngine

Plugin ──> WatchTogetherEntryPoint ──> RoomManager ──> RoomStore (rooms.json)
      │                           ├──> RoomInvitationManager (memory)
      │                           ├──> NotificationLanguageStore (notification-languages.json)
      │                           └──> WatchTogetherService + embedded Web UI
      ├──> GitHubTokenStore (github-token.json)
      └──> WatchTogetherUpdateTask ──> PluginUpdateManager ──> GitHubReleaseClient + ReleaseSignatureVerifier
```

- **`SessionBridge`**：将 Emby 会话与播放事件适配为快照、远程命令与立即轮询唤醒；`SendPlayItemAsync` 封装 Emby `SendPlayCommand` 请求会话打开目标 Item。内置命令发送器对外只返回稳定错误码，底层异常仅写入服务器日志。
- **`SessionSelector`**：按 60 秒过期、同用户 15 秒相对落后、共同 Item 对称 maximin 评分和能力等级选择会话，并绑定 session identity。同分或同账号多设备播放同一影片时，若存在唯一与当前已绑定 `SessionId + ItemId` 一致且保持原始远控资格的会话，优先维持该绑定，避免被更活跃的同账号设备抢占；原会话退出、停止、换片、失去远控、落后超 15 秒或显式重新同步后恢复正常重选。多共同 Item 完全同分或无有效唯一绑定时安全等待。
- **`RoomManager` / `RoomStore`**：`RoomManager` 管理房间元数据与每房间 `RoomRuntime`；房间命令、消息目标和暂离副作用均在每房间 gate 内重新校验当前房间引用、成员关系、服务器和会话身份，消息网络发送在退出 gate 后通过 5 秒有界 issuer 执行。`RoomStore` 只持久化房间元数据（含 `CreatorUserId`、`IsSelfService`），空白房间名在锁内分配不重复的四位编号并持久化（按创建/接受页面语言生成默认前缀，缺省回退简体中文）。 执行暂离时先在房间锁内记录原播放对象，管理员批量控制和提示也按首次选中的设备逐端复核。加载房间时用大小写无关的成员集合检查重复归属。
- **`RoomInvitationManager`**：纯内存管理 15 分钟有效的一次性邀请码，只保存 SHA-256 校验值与元数据（每创建者最多 3 个、全局 100 个；接受按用户每分钟 5 次、全局每分钟 100 次限流）。接受操作在同一串行边界内原子创建双人房间并清除该创建者的全部待接受邀请；服务器重启清空未接受邀请。取舍见 [ADR-001](adr/001-self-service-invitations.md)。
- **`SyncEngine`**：后台轮询每轮拉取一批快照，最多并行推进 4 个房间（`MaxConcurrentRoomPolls = 4`），同一房间串行在各自 gate 内推进状态机且不堆积旧轮询任务。命令在调用 Emby 传输时计时，观察时间用于快照与状态判定。快照提供器连续故障 2 秒进入 `Waiting` 保护并清除待确认命令，恢复需连续成功 2 秒。 房间和候选数都超过 4 时按成员为本轮建立快照索引，保留同账号全部设备及停止记录。成员或管理员请求重新同步时，已开始采样的旧批次不得消费新请求。
- **`WatchTogetherRealtimeWebSocketListener` / `RealtimeSyncCoordinator`**：通过 Emby 自动发现的 `IWebSocketListener` 复用已认证 WebSocket 提供可选 v1 实时同步通道（详见 [`realtime-sync-protocol.md`](realtime-sync-protocol.md)，Client→Server `Data` 须为 JSON 字符串）。仅当房间两名已加入成员均持有有效租约并绑定同一 `ItemId` 时激活 `RealtimeSyncActive`，由实时通道接管双端 `Play/Pause/Seek`、缓冲等待与主控 `SwitchItem`。管理员控制和成员重新同步也通过实时通道处理。每次心跳按权威时钟生成当前位置。执行回执由 `RealtimeSyncCoordinator.Delivery.cs` 跟踪（常规 4 秒窗口；客户端声明 `startupPending=true` 时首帧启动放宽至 25 秒，收到就绪 `Ping`/`Buffer(ready)` 后立即收紧回 4 秒），失败或超时重试一次，再次失败交还 `SyncEngine`。停播交接时保留原双端身份用于确认，丢弃旧命令。
- **`BoundedSessionDispatch` / `SessionBridgeCommandIssuer`**：独立 5 秒有界等待覆盖同步阻塞与不响应取消的 Task；同一 Session 的播放控制与 `PlayItem` 共用 `playback:` 槽位，`DisplayMessage` 使用独立 `message:` 槽位，两类通道共享每 issuer 64 个未完成传输上限。超时后不回写迟到结果，同一通道未完成期间拒绝叠加；已进入底层的物理发送不可撤回。
- **`SyncNotificationDispatcher`**：每引擎单发送 worker 与按需唤醒 Timer，队列上限 64 条、单调时钟寿命 10 秒。发送前在房间 gate 内复核房间、服务器、成员、Session/Item、快照保护、通知开关与业务语义，门外发送，不修改同步状态。停止时清空队列并取消在途请求，不等待阻塞的取消回调。管理员主动 `Message` 不受自动通知开关限制。取舍见 [ADR-005](adr/005-sync-notification-dispatch.md)。
- **`WatchTogetherService`**：提供 REST 接口并在服务端独立校验认证、管理员权限、成员关系与房间初始化状态；房间响应只含当前房间两名参与者的受限摘要，不暴露全站用户目录。`GET /WatchTogether/Rooms/{Id}/Diagnostics` 在房间 gate 内返回只读、有界、脱敏的内存诊断 DTO（`userA`/`userB` 别名、短 hash、稳定错误码，不含用户名/GUID/Token/路径/异常文本）。
- **多语言与通知语言**：页面打开时向 `/WatchTogether/NotificationLanguage` 提交当前界面语言，按账号持久化于 `notification-languages.json`（无记录或读取失败默认简体中文，同账号多设备以最后成功保存为准）；固定播放通知按接收者语言翻译，管理员自定义消息保留原文。
- **配置锁与内置更新任务**：`Plugin` 的普通设置保存与安装后的 `PendingUpdateVersion` 持久化共用配置锁；普通设置提交保留当前内部 `PendingUpdateVersion`，更新管理器仅在安装确认后写入待重启版本。`WatchTogetherUpdateTask` 的管理员更新提示通过按 `ISessionManager` 共享的有界发送槽位执行（最多等待 5 秒），提示失败或超时不阻断安装、不改写已安装事实。

## 同步状态机与核心不变量

`SyncEngine.cs` 负责采样、调度、命令与换片。`SyncEngine.Barrier.cs` 和 `SyncEngine.Watching.cs` 分别实现对齐阶段与同步观看逻辑，仍共享原有的房间锁和引擎生命周期。`PositionObservation.cs` 负责单端位置历史与手动跳转判断。

房间运行时状态包括 `Waiting`、`Handoff`、`Barrier`、`Watching`、`Recovering`、`Unavailable`。所有运行时状态、待确认命令、恢复窗口和诊断事件仅驻留内存，不写入 `rooms.json`；服务器不匹配进入 `Unavailable` 时通过 `RoomRuntime.MarkUnavailable` 完整清理所有内存瞬态状态。

- **起播 `Barrier`**：按 `Pause → Seek（仅非锚点端）→ Restore` 推进，已满足且无 Pending 的阶段在同轮继续，发出命令后等待后续快照确认。等待客户端上报首个有效播放位置时受独立 15 秒就绪超时保护（`BarrierPositionReadyTimeoutSeconds`），避免慢加载被过早打断或异常会话永久卡住。Seek 失败冻结原目标与原播放意图并在 15 秒总预算内重试，仅检测到锚点无法由当前命令解释的新操作时显式重建。
- **主控暂停时的播放态入房**。被控先在播放态执行必要的 `Seek`，随后观察进度（至少 100ms 且观察满 1 秒或接近 2 秒容差上限，最长 5 秒）再请求暂停。起播跳转未确认时记录主控最新的暂停或播放意图，等跳转确认或失效后再处理，避免过早向主控发出暂停。主控一直暂停时不发 `Unpause`。
- **正常 `Watching` 与 `Recovering`**：传播明确暂停/继续和明显手动 Seek（阈值随观测的命令确认延迟上调，默认 4 秒起）。仅原始远控标志短暂丢失、同 Session/Item 有效能力仍在且无 Pending 时，给予 8 秒内存恢复窗口（不发命令）。仅非 Primary 参与者会话短暂消失时进入 `Recovering`（10 秒窗口，只接受原 User/SessionId/ItemId 恢复后重跑 Barrier）。双方正常播放且无进行中操作时记录原始位置差。两端上报相隔不超过 5 秒时按播放速率校正，超过时仅在双方进度连续且观测区间重叠时插值。原始与校正后的偏差绝对值均达到 3 秒且同向，至少 5 秒后双方新上报再次确认才发起对齐，冷却 120 秒。补报追平或证据过期时撤销计时。取舍见 [ADR-003](adr/003-playback-stability.md)。
- **主控换片与 `Handoff`**：主控在 `Watching` 中切换 Item 时进入独立 `Handoff` runtime（绑定目标 Item、两端 Session identity 和 generation），向非 Primary 端发出有界 `PlayItem` 并等待同身份目标确认后再入 `Barrier`。自动换片需等待参与者加载时，主控在同一目标/会话/媒体至少观察 1 秒且位置推进后请求暂停（需后续快照 ACK），确认后保留原播放意图并向主控发送等待提示；若主控提前恢复播放则退休旧恢复意图，改为原 10 秒期限内无控制自然对齐观察（双方稳定播放且误差 ≤2 秒持续 1 秒即进 `Watching`），失败则置内存 `HandoffRequiresResync` 直到显式重新同步。参与者自行换片不触发主控跟随。取舍见 [ADR-002](adr/002-media-handoff.md)。
- **停止确认与播放代次过滤**：`PlaybackStopped` 只唤醒轮询并在 `StoppedPlaybackFilter` 按实际 `SessionInfo` 与 `PlaySessionId` 通过共享的停止信号撤销同一次播放的所有快照，不强引用每次替换的状态标记（兼容 Emby 4.10 Stop 前替换 `PlayState` 的行为）；内置命令发送器在调用 Emby 前复核目标快照以及房间 gate 内捕获的来源快照停止标记（`Pause` 仅复核目标）。`Watching` 停止/离线持续 2 秒确认停止（同时作为换片观察窗），之后保留最多 10 秒晚到换片候选（允许原参与者仅 raw 远控暂失时只等待不发命令）。确认停止后若双方同视频进度差 >5 秒，保持 `Waiting` 并返回 `stop_resume_confirmation_required`，由房间内显式重新同步恢复。

## 嵌入式 UI

- **页面与缓存键**：共享嵌入式 HTML/AMD 控制器拆分为房间、创建与邀请、设置、后台管理（仅管理员）四页，当前页面与控制器键为 `WatchTogetherRoomsV48`、`WatchTogetherInviteV48`、`WatchTogetherSettingsV48`、`WatchTogetherAdminV48` 与 `WatchTogetherNativeV48.js`（仅房间页注册到用户菜单；菜单名按服务器 `UICulture` 显示“同映”或“Watch Together”）。词典独立存放在 `translations.json`，构建时嵌入同一个 AMD 控制器。修改页面、脚本或词典时同步递增这些键。
- **权限与生命周期**：页面通过 `getCurrentUser({ enableCache: false })` 核对当前用户 ID 与 `Policy.IsAdministrator` 后再注册 `mainTabsManager` 标签；角色读取失败不授予管理权限，仅管理员请求 `/WatchTogether/Users` 与 `/WatchTogether/GitHubToken`（Token 不回显，离页清空敏感输入）。所有异步回写、确认对话框、图片事件和离页清理均绑定页面代次、账号与服务器身份；清理时同步恢复静态操作按钮状态。
- **布局与控件**：沿用宿主 `readOnlyContent auto-center` 侧栏对齐，在插件作用域扩展至最大 1180px，窄屏堆叠单列；表单控件使用宿主原生 `emby-input`、`emby-select`（4 个单选控件）、`emby-checkbox`、`emby-button`（保留动态构造类，显式 flex 居中，普通操作 `raised raised-outline`，主操作 `raised button-submit`）。
- **轮询、媒体与反馈**：房间页请求 `Scope=mine`，后台页请求 `Scope=all&IncludePlayback=true`，前台每秒轮询、后台暂停并按路径去重。房间片名与背景图在严格状态/成员/同 Item 校验及 10 秒新鲜度内通过当前用户 `getItem` 与同源 `getImageUrl` 读取；头像仅取当前房间两名成员并经同源 `getUserImageUrl` 加载，失败回退首字并在代次内抑制重试。片名与图片地址不进入诊断导出。创建结果、列表刷新错误与配置保存三阶段（读取/提交/回读）分别独立反馈。设置页允许修正旧配置。保存前重新读取配置，只覆盖三个开关与更新通道，回读时四项类型和值均匹配才提示成功。页面一旦读到有效的轮询间隔，后续配置响应都须包含该字段且为有限正数。

## 发布与更新信任边界

插件通过 Emby 计划任务 `Watch Together → Update Plugin`（`WatchTogetherUpdateTask` / `PluginUpdateManager` / `GitHubReleaseClient`）检查与安装来自 GitHub Releases 的签名更新：`stable` 仅通过固定 `releases/latest/download/<asset>` 地址获取正式版，`beta` 通过 GitHub Releases API 在非 draft stable 与 prerelease 中选择最高规范版本（可选附带只读 GitHub Token，固定资产下载与 `stable` 不携带 Token）。两种通道均须通过 `ReleaseSignatureVerifier` 与 `ReleaseTrustStore`（内置生产公钥 `prod-2026-08`）对 canonical manifest、RSA PKCS#1 v1.5 + SHA-256 签名、流式 SHA-256、文件大小与程序集身份的 fail closed 校验；校验通过后交由 Emby 插件安装器在下次重启时替换 DLL（插件不自行覆写 DLL 或重启服务器）。GitHub Actions 的签名发布流程同时支持手动 `workflow_dispatch` 与[审核式发布请求 PR](release-requests.md)（独立 checkout 受信任控制器与源码，复用 `release` Environment 与串行锁，不覆盖已有 tag 或 Release），取舍见 [ADR-004](adr/004-reviewed-release-requests.md)。

## 证据与维护

上述结论对应 [`src/EmbyWatchTogether`](../src/EmbyWatchTogether) 与 [`tests/EmbyWatchTogether.Tests`](../tests/EmbyWatchTogether.Tests) 实现。跨组件变更应先补测试或证据再更新本文，长期架构取舍另建 ADR。
