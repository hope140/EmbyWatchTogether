# ADR-003：Playback Stability 的恢复与漂移策略

- 状态：accepted
- 日期：2026-09-16
- 决策修订：2026-10-18，保留 beta 主用户晚到换集行为，明确参与者 Recovery 的适用边界。
- 决策补充：2026-10-31，明确晚到换集的有限远控等待与停止后大位置差的显式确认。
- 决策补充：2026-12-26，纠偏需要两端各自更新的时间轴证据。
- 相关组件：SyncEngine、RoomRuntime、Barrier、SyncDiagnostics、Watch Together 管理页

## 背景

SessionInfo 轮询和客户端连接都可能出现短暂缺失。长期播放时，两端也可能逐步产生小幅时间轴偏移。立即把缺失当作停止，或每轮通过 Seek 追赶，都会把短暂网络波动放大成播放中断和命令风暴。

## 决策

1. `Recovering` 是独立的 transient runtime state，只从 `Watching` 中已绑定的非 Primary 参与者 Session 短暂缺失进入；Primary 缺失继续由既有停止 debounce 和晚到换集候选处理。
2. 参与者缺失恢复只接受同一 User、同一 SessionId、同一 ItemId 的在线会话，并且必须再次经过现有 `Barrier`；Recovery 期间 Primary 的缺失、停止、Session 或 Item 变化会先退出 Recovery，再复用既有停止/Handoff 路径。
3. Recovery 只驻留内存，不写入 `rooms.json`；超时、替换参与者 SessionId、参与者 Item 变化和其他身份变化回到既有安全 `Waiting` 路径。
4. Drift 使用 `Participant.PositionTicks - Primary.PositionTicks` 计算 signed telemetry，同时保留绝对值最大值。
5. 只有双方正常播放且没有 Pending、Handoff、Barrier 或 Recovering 时才考虑自动纠偏。诊断保留原始位置差。纠偏按媒体时间刻度比较，原始偏差和校正偏差必须同向，绝对值都至少为 3 秒。
   - 两端观测相隔不超过 5 秒时，按较早一端的播放速率推算到较晚时刻。
   - 相隔超过 5 秒时，仅在两端最近一次进度变化都表明播放连续时比较。每端相邻两次不同位置的间隔须大于 5 秒且小于 30 秒，实际进度与按播放速率计算的进度相差不超过 0.5 秒。较早的观测必须落在另一端前后两次上报之间，按这两次上报线性插值到较早时刻。
   - 只有双方的位置都比上次采纳的观测更新，才能确认持续偏差。校正后的偏差小于阈值或方向改变时，原计时失效。原本落后的一端单独补报后，若原始和校正后的偏差都在 2 秒容差内，也可撤销计时。单端上报不能确认纠偏。
   - 从上次采纳的双端观测起，达到 30 秒或两倍服务器轮询间隔中较长者时丢弃旧记录。首次确认后至少经过 5 秒，双方新位置再次满足同方向条件才触发一次 Barrier。
6. 不实现 continuous drift chasing；自动纠偏完成或失败后使用 120 秒 time-based cooldown。
7. explicit user action、Handoff、Recovery 和 Barrier 优先于自动纠偏；所有 hold/cooldown 都使用 UTC 时间，不依赖 poll 次数。
8. 主用户停止观察期间，仅原参与者的 raw 远控标志暂失、原 User/Session/Item/时长连续且有效播放能力仍完整时，可保留既有晚到换集候选。期限仍从首次停止观察起算，满 10 秒即失效；身份、媒体、真实停止、权限或房间生命周期变化立即失效。等待不授权向 raw=false 目标发送命令，也不续期已开始的 Handoff。
9. 确认停止后，同视频位置差超过 5 秒仍需用户在房间内显式重新同步，界面应说明如何恢复。请求按当前主用户位置对齐并保留其暂停/播放意图；不同视频仍需既有显式参与者请求才可换片。PlaybackStart 事件接收时间和暂停命令确认均不足以独立证明恢复期间没有新用户操作，不增加自动 Seek。

## 诊断与安全边界

诊断 DTO 只输出 `userA`/`userB` 别名、SessionId/ItemId 短 hash、位置和稳定时间字段，不输出原始身份。Recovery、drift 和事件环均为有界内存状态，服务重启或房间重建后清空。

## 验证依据

- `src/EmbyWatchTogether/SyncEngine.cs`
- `src/EmbyWatchTogether/SyncEngine.Watching.cs`
- `src/EmbyWatchTogether/PositionObservation.cs`
- `src/EmbyWatchTogether/RoomRuntime.cs`
- `src/EmbyWatchTogether/SyncDiagnostics.cs`
- `tests/EmbyWatchTogether.Tests/SyncEngineTests.cs`
- `tests/EmbyWatchTogether.Tests/SyncEngineObservationTests.cs`
- `tests/EmbyWatchTogether.Tests/SyncDiagnosticsTests.cs`
- `tests/EmbyWatchTogether.Tests/StoppedPositionRecoveryTests.cs`
- `tests/ui/specs/stop-recovery.spec.js`

Phase E 的真实双客户端、真实媒体和长时间网络环境验收仍由维护者按最终清单执行；自动测试不替代该验收。
