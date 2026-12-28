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
| `WatchTogetherSyncHello` | 声明实时能力、绑定设备/会话与当前播放状态 | `protocolVersion: 1`, `deviceId`, `sessionId?`, `clientTag`, `itemId`, `mediaSourceId?`, `playSessionId?`, `positionMs`, `isPaused`, `playbackRate?`, `capabilities: ["play","pause","seek","buffering","speed","switch_item"]`, `clientSentUtcMs` |
| `WatchTogetherSyncPing` | 周期心跳（默认 2.5 秒）与时钟校时（RTT） | `protocolVersion: 1`, `seq`, `clientSentUtcMs`, `itemId?`, `positionMs?`, `isPaused?`, `playbackRate?` |
| `WatchTogetherSyncEvent` | 上报明确的用户主动操作（须做本地回声过滤） | `protocolVersion: 1`, `eventId`, `baseRevision`, `action: "play"\|"pause"\|"seek"`, `itemId`, `positionMs`, `isPaused`, `clientSentUtcMs` |
| `WatchTogetherSyncBuffer` | 上报真实缓冲状态（如 mpv `paused-for-cache`） | `protocolVersion: 1`, `state: "buffering"\|"ready"`, `itemId`, `positionMs`, `clientSentUtcMs` |
| `WatchTogetherSyncSwitchItem` | 主控切集通知（仅 Primary 可发） | `protocolVersion: 1`, `eventId`, `itemId`, `mediaSourceId?`, `startPositionMs`, `isPaused`, `clientSentUtcMs` |
| `WatchTogetherSyncAck` | 回报已收到并执行某 `revision` 的远端状态 | `protocolVersion: 1`, `eventId`, `revision`, `applied: true\|false`, `actualPositionMs`, `actualPaused`, `error?`, `clientSentUtcMs` |
| `WatchTogetherSyncLeave` | 主动退出实时同步（停止播放、关播放器或切本地模式） | `protocolVersion: 1`, `reason`, `clientSentUtcMs` |

### Server → Client

| `MessageType` | 用途 | 核心字段（JSON 对象） |
| --- | --- | --- |
| `WatchTogetherSyncWelcome` | 回复 `Hello`，告知当前房间与模式 | `protocolVersion: 1`, `accepted`, `reason`, `mode: "realtime"\|"waiting"\|"fallback"`, `roomId?`, `userId`, `deviceId`, `matchedSessionId?`, `isPrimary`, `peerConnected`, `peerItemId?`, `heartbeatIntervalMs`, `leaseTimeoutMs`, `state?`, `serverUtcMs` |
| `WatchTogetherSyncPong` | 回复 `Ping`，提供服务端接收/发送时间戳与最新权威状态 | `protocolVersion: 1`, `seq`, `clientSentUtcMs`, `serverReceivedUtcMs`, `serverSentUtcMs`, `mode`, `roomId?`, `peerConnected`, `peerItemId?`, `state?` |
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
   - 应用 `WatchTogetherSyncState` 时：若 `isPaused == true`，目标位置即 `positionMs`；若 `isPaused == false`，按 `positionMs + clamp(estimatedServerNowMs - serverUtcMs, 0, 5000)` 推算目标位置。
   - 客户端在本地执行远端 `Play/Pause/Seek` 前后必须开启回声抑制窗口，避免将刚执行的远端命令再次作为用户 `WatchTogetherSyncEvent` 回发。

## 4. 让权与安全回退顺序

1. **激活让权**：
   - 房间进入 `RealtimeActive` 时，插件清空旧 `SyncEngine` 在途的 `Pending`、`Barrier`、`Handoff`、`Recovery`、`PauseAlign` 与 `Suppressed`，将 `runtime.State` 保持为 `Watching`、`runtime.RealtimeSyncActive = true`。
   - 实时期间 `SyncEngine` 仍继续记录会话快照与诊断，但**不发送任何远控播放命令**（`Pause/Unpause/Seek/PlayItem`）。
2. **安全回退（任一触发即执行）**：
   - 触发条件：任一端 `Connection.Closed`、心跳超租约（> 15 秒）、发送 `WatchTogetherSyncLeave`、上报不同/空 `itemId`、同一用户建立新连接替换旧连接且未对齐、或房间解散/成员离开。
   - **严格顺序**：
     1. 服务端递增 `revision` 作废一切在途实时指令，关闭房间 `RealtimeActive` 标志；
     2. 向仍在线的对端推送 `WatchTogetherSyncFallback(resetPlaybackRate=true)`；客户端收到后立刻丢弃本地排队的实时指令，并将播放器倍速恢复为 `1.0x`；
     3. 插件将 `RoomRuntime` 重置回干净的 `Waiting` 状态（清空 `Previous` 与在途指令），由旧 `SyncEngine` 在下一次轮询按最新 Emby 快照接管，不复活任何迟到命令。

## 5. 缓冲等待、变速追平与主控切集（Phase 3B 已纳入 v1）

- **缓冲等待**：任一端检测到真实缓冲（`paused-for-cache` / `waiting`）即上报 `WatchTogetherSyncBuffer(state="buffering")`，服务端立即暂停对端（`action="buffer_pause"`）并记录原播放意图；缓冲方全部回报 `state="ready"`（或超过 20 秒防死锁上限）后，若原状态为播放则向双方同时广播 `action="buffer_resume"` 同步起播。
- **比例变速漂移收敛**：正常播放且非缓冲期间，客户端在每次 `WatchTogetherSyncPong` 对照权威房间时钟计算 `driftMs = localPosMs - expectedServerPosMs`：
  - `|driftMs| <= 200ms`：死区，若当前倍速非 `1.0x` 则恢复 `1.0x`；
  - `200ms < |driftMs| <= 2000ms`：平滑比例微调倍速 `clamp(1.0 - driftMs / 10000, 0.94, 1.06)` 无感追平；
  - `|driftMs| > 2000ms`：执行单次精确 Seek（带 5 秒冷却）并恢复 `1.0x`。
  - 暂停、缓冲、回退、断连或停止播放时无条件立即恢复 `1.0x`。
- **主控切集**：主控发送 `WatchTogetherSyncSwitchItem`；若对端在 `Hello` 中声明 `switch_item`，服务端直接下发目标 `itemId`/`mediaSourceId`，对端切换后重新 `Hello` 自动重激活；若对端不支持 `switch_item`，安全回退旧 `SyncEngine` Handoff。
