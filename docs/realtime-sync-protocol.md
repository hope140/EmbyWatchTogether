# EmbyWatchTogether 实时 WebSocket 同步协议（v1）

- 状态：implemented（Phase 2 / Phase 3A 基线）
- 适用范围：`EmbyWatchTogether` 插件（Emby Server 4.9+ / 4.11+）、`embyToLocalPlayer`（mpv）、`EmbyPCClient`（WinUI + WebView2 + CoreMpvPlayer），以及后续其他可控客户端。
- 原则：**新通道优先，旧状态机兜底**。仅当房间内两名已加入成员均通过实时 WebSocket 绑定到同一 `ItemId` 时启用实时通道；任一端不支持、断连、超时、退出播放或切换视频，立即安全回退至既有 `SyncEngine`。

## 1. 传输层与实机约束

- 复用 Emby 现有认证 WebSocket（`/embywebsocket?api_key=<token>&deviceId=<deviceId>`），无需额外端口、外部服务或独立鉴权。
- 插件通过 `IWebSocketListener.ProcessMessage(WebSocketMessageInfo)` 接收消息，通过 `IWebSocketConnection.SendAsync(WebSocketMessage<T>, CancellationToken)` 推送消息。
- **实机强约束（Emby 4.11.0.22 + HTTPS 反代已验证）**：
  - **Client → Server**：外层 JSON 帧的 `Data` 字段**必须是 JSON 编码后的字符串**（例如 `{"MessageType":"WatchTogetherSyncHello","Data":"{\"protocolVersion\":1,...}"}`）。不要直接传 JSON 对象，否则 Emby 服务端 `WebSocketMessageInfo.Data` 的非标准转换会导致字段反序列化丢失。
  - **Server → Client**：插件通过 `WebSocketMessage<T>` 发送，Emby 将 `Data` 序列化为标准 JSON 对象。
- 单条入站 `Data` 上限为 8,192 字符；未认证连接（`Connection.User == null`）一律静默忽略。

## 2. 消息类型清单

### Client → Server

| `MessageType` | 用途 | 核心字段（JSON 字符串内） |
| --- | --- | --- |
| `WatchTogetherSyncHello` | 声明实时能力、绑定设备/会话与当前播放状态 | `protocolVersion: 1`, `deviceId`, `sessionId?`, `clientTag`, `itemId`, `mediaSourceId?`, `playSessionId?`, `positionMs`, `isPaused`, `playbackRate?`, `startupPending?`, `capabilities: ["play","pause","seek","buffering","speed","switch_item"]`, `clientSentUtcMs` |
| `WatchTogetherSyncPing` | 周期心跳（默认 2.5 秒）与时钟校时（RTT） | `protocolVersion: 1`, `seq`, `clientSentUtcMs`, `itemId?`, `positionMs?`, `isPaused?`, `playbackRate?`, `startupPending?` |
| `WatchTogetherSyncEvent` | 上报明确的用户主动操作（须做本地回声过滤） | `protocolVersion: 1`, `eventId`, `baseRevision`, `action: "play"\|"pause"\|"seek"`, `itemId`, `positionMs`, `isPaused`, `clientSentUtcMs` |
| `WatchTogetherSyncBuffer` | 上报真实缓冲状态（如 mpv `paused-for-cache`） | `protocolVersion: 1`, `state: "buffering"\|"ready"`, `itemId`, `positionMs`, `clientSentUtcMs` |
| `WatchTogetherSyncSwitchItem` | 主控切集通知（仅 Primary 可发） | `protocolVersion: 1`, `eventId`, `itemId`, `mediaSourceId?`, `startPositionMs`, `isPaused`, `clientSentUtcMs` |
| `WatchTogetherSyncAck` | 回报已收到并执行某 `revision` 的远端状态 | `protocolVersion: 1`, `eventId`, `revision`, `applied: true\|false`, `actualPositionMs`, `actualPaused`, `error?`, `clientSentUtcMs` |
| `WatchTogetherSyncLeave` | 主动退出实时同步（停止播放、关播放器或切本地模式） | `protocolVersion: 1`, `reason`, `clientSentUtcMs` |

### Server → Client

| `MessageType` | 用途 | 核心字段（JSON 对象） |
| --- | --- | --- |
| `WatchTogetherSyncWelcome` | 回复 `Hello`，告知当前房间与模式 | `protocolVersion: 1`, `accepted`, `reason`, `mode: "realtime"\|"waiting"\|"fallback"`, `roomId?`, `userId`, `deviceId`, `matchedSessionId?`, `isPrimary`, `peerConnected`, `peerItemId?`, `heartbeatIntervalMs`, `leaseTimeoutMs`, `state?`, `serverUtcMs` |
| `WatchTogetherSyncPong` | 回复 `Ping`，提供服务端接收/发送时间戳与最新权威状态 | `protocolVersion: 1`, `seq`, `clientSentUtcMs`, `serverReceivedUtcMs`, `serverSentUtcMs`, `mode`, `roomId?`, `requiresHello?`, `isPrimary?`, `peerConnected`, `peerItemId?`, `state?` |
| `WatchTogetherSyncState` | 权威房间状态广播（激活、操作或缓冲等待触发） | `protocolVersion: 1`, `roomId`, `mode: "realtime"`, `revision`, `eventId`, `action: "activate"\|"play"\|"pause"\|"seek"\|"buffer_pause"\|"buffer_resume"\|"resync"`, `actorUserId`, `itemId`, `positionMs`, `isPaused`, `playbackRate`, `waitingForBuffer`, `bufferingUserIds`, `serverUtcMs` |
| `WatchTogetherSyncSwitchItem` | 转发主控切集请求给支持 `switch_item` 的对端 | `protocolVersion: 1`, `roomId`, `eventId`, `actorUserId`, `itemId`, `mediaSourceId?`, `startPositionMs`, `isPaused`, `serverUtcMs` |
| `WatchTogetherSyncAck` | 服务端对发送方 `Event`/`SwitchItem` 的受理回执 | `protocolVersion: 1`, `eventId`, `accepted`, `reason`, `revision`, `serverUtcMs` |
| `WatchTogetherSyncFallback` | 通知存活端立即退出实时模式并交还旧 `SyncEngine` | `protocolVersion: 1`, `roomId?`, `revision`, `reason`, `resetPlaybackRate: true`, `serverUtcMs` |

## 3. 控制权限与权威时钟规则（v1）

1. **激活条件（`RealtimeActive`）**：
   - 房间两名成员均已加入（`JoinedParticipantUserIds.Count == 2`）且服务器 ID 一致；
   - 两名成员均有 `Open` 状态的已认证实时连接、未超过心跳租约（默认 15 秒）；
   - 两端上报了非空且相同的 `itemId`（不区分大小写）。
   - 激活瞬间以**主控（Primary）**当前上报的 `(positionMs, isPaused)` 初始化房间权威时钟，`revision` 递增并向双方广播 `WatchTogetherSyncState(action="activate")`。
2. **双端平等操控（Play / Pause / Seek）**：
   - 实时通道激活且同片播放期间，**双方均可发起 `play`、`pause`、`seek`**；
   - 服务端按接收顺序递增 `revision`，记录最新 `(positionMs, isPaused, serverUtcMs)`，向发送方回 `WatchTogetherSyncAck`，向对端推送 `WatchTogetherSyncState`。
   - 换片/切集仍由主控负责（Phase 3B/4 扩展）。
3. **时钟换算与回声抑制**：
   - 客户端通过 `Ping/Pong` 计算 `rttMs = (tRecv - tSent) - (serverSent - serverReceived)` 与 `clockOffsetMs = ((serverReceived - tSent) + (serverSent - tRecv)) / 2`。
   - 服务端生成 `Pong.State` 时，将播放位置按经过时间和权威倍速推进到快照时间，并返回同一时刻的 `serverUtcMs`。暂停或缓冲时位置保持不变。心跳不改变房间操作序号。
   - 两端只对传输延迟做 10 秒限幅。遇到旧服务端仍返回操作时刻的锚点时，先按 `serverSentUtcMs - state.serverUtcMs` 补齐正常播放时间，再补偿传输延迟。
   - 客户端在本地执行远端 `Play/Pause/Seek` 前后必须开启回声抑制窗口，避免将刚执行的远端命令再次作为用户 `WatchTogetherSyncEvent` 回发。

4. **执行确认与管理操作**
   - 每次操作仅跟踪本次收到指令的连接。服务端核对当前房间、绑定连接、`eventId` 和 `revision`，检查 `applied`、实际暂停状态及进度误差（不超过 2 秒）。双方都确认激活后才提示对齐或切集完成。
   - 执行失败时重发一次。服务端在轮询中检查 4 秒回执期限（客户端在 `Hello`/`Ping` 中声明 `startupPending: true` 等待首帧与播放页切入时，首次回执期限放宽至 25 秒；收到 `Ack`、`Event`、`Buffer(ready)` 或 `Ping(startupPending: false)` 后立即收敛回 4 秒），首次逾期重发，重试仍失败或逾期则发送 `command_failed` 或 `ack_timeout`，交回轮询引擎。新操作取代旧操作的回执和重试。
   - 实时房间内，管理员暂停、恢复以及管理员或成员重新同步通过同一权威时钟向两端广播，避免写入轮询引擎的待确认队列。缓冲期间保留等待状态，管理员可取消自动恢复。

## 4. 让权与安全回退顺序

1. **激活让权**：
   - 房间进入 `RealtimeActive` 时，插件清空旧 `SyncEngine` 在途的 `Pending`、`Barrier`、`Handoff`、`Recovery`、`PauseAlign` 与 `Suppressed`，将 `runtime.State` 保持为 `Watching`、`runtime.RealtimeSyncActive = true`。
   - 实时期间 `SyncEngine` 仍继续记录会话快照与诊断，但**不发送任何远控播放命令**（`Pause/Unpause/Seek/PlayItem`）。
2. **安全回退（任一触发即执行）**：
   - 触发条件：任一端 `Connection.Closed`、心跳超租约（> 15 秒）、发送 `WatchTogetherSyncLeave`、上报不同/空 `itemId`、同一用户建立新连接替换旧连接且未对齐、或房间解散/成员离开。
   - **严格顺序**：
     1. 服务端递增 `revision` 作废一切在途实时指令，关闭房间 `RealtimeActive` 标志；
     2. 向仍在线的对端推送 `WatchTogetherSyncFallback(resetPlaybackRate=true)`；客户端收到后立刻丢弃本地排队的实时指令，并将播放器倍速恢复为 `1.0x`；
     3. 插件清除在途指令并把控制权交还 `SyncEngine`。明确停播时最多等待 3 秒让 HTTP 状态跟上。若一方已消失且存活端仍与上次有效双端快照的播放身份一致，沿用原有停止确认和暂停开关。其他情况从 `Waiting` 重新选择。
   - 对端暂时离线时，本端保持心跳。丢失租约且没有其他设备接管时，服务端通过 `Pong.requiresHello` 请求重新握手。新连接接管会撤销旧连接的租约，旧设备收到 `connection_replaced` 后停止续租。执行失败回退的两端也需重新握手。

## 5. 缓冲等待、变速追平与主控切集（Phase 3B 已纳入 v1）

- **缓冲等待**：任一端检测到真实缓冲（`paused-for-cache` / `waiting`）即上报 `WatchTogetherSyncBuffer(state="buffering")`，服务端立即暂停对端（`action="buffer_pause"`）并记录原播放意图；缓冲方全部回报 `state="ready"`（或超过 20 秒防死锁上限）后，若原状态为播放则向双方同时广播 `action="buffer_resume"` 同步起播。
- **比例变速漂移收敛**：正常播放且非缓冲期间，客户端在每次 `WatchTogetherSyncPong` 对照权威房间时钟计算 `driftMs = localPosMs - expectedServerPosMs`：
  - `|driftMs| <= 200ms`：死区，若当前倍速非 `1.0x` 则恢复 `1.0x`；
  - `200ms < |driftMs| <= 2000ms`：平滑比例微调倍速 `clamp(1.0 - driftMs / 10000, 0.94, 1.06)` 无感追平；
  - `|driftMs| > 2000ms`：执行单次精确 Seek（带 5 秒冷却）并恢复 `1.0x`。
  - 暂停、缓冲或退出实时控制时恢复纠偏倍速。未参与同步的单人播放保留用户倍速。
- **主控切集**：主控发送 `WatchTogetherSyncSwitchItem`；若对端在 `Hello` 中声明 `switch_item`，服务端直接下发目标 `itemId`/`mediaSourceId`，对端切换后重新 `Hello` 自动重激活；若对端不支持 `switch_item`，安全回退旧 `SyncEngine` Handoff。
