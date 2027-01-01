# 维护经验

本文件只收录已验证、可复用、仍适用于当前代码的工程约束；历史迭代日志以 Git 记录为准。写入前先查重；旧经验失效时直接更新当前事实。

## 一、同步状态机、身份与停止代次

### 1. 不要把自然播放位移、断报补报或缓冲恢复当成手动 Seek
- `PositionObservation` 按用户保存本次播放位置首次出现的时刻。只有真实的反向位移才可能是回拖。停报后若先补报了少量进度，剩余自然位移最多保留 1 秒，后续报告还需与对端同播放状态且在 2 秒容差内才能免去额外对齐。
- 判断漂移时要对齐采样时刻。同速的两端每 10 秒上报、错开 5 秒，原始偏差能从 −5 秒直接变成 +5 秒。一端每 0.5 秒上报、另一端每 10 秒上报时，即使实际相差 4 秒，原始位置差也可能穿过零点。单端补报追平可撤销偏差计时，普通心跳不能续期或确认。双端都每 10 秒上报、错开 2 秒时，真实领先 4 秒可能交替显示成 2 秒和 12 秒。仅在进度连续时用前后两次上报插值，并按媒体时间刻度比较阈值，避免浮点秒数相减使恰好 3 秒的偏差漏判。成员人数相同时也要核对用户集合，换人后清空两端的位置历史和纠偏计时。回归见 `SyncEngineObservationTests.cs` 和 `SyncEngineTests.cs`。

- V2 的房间位置和锚点时刻必须配对。激活时要投影主控实际播放时间，暂停与等待期间冻结。两次独立可信的主控观测才可校准稳定时钟。验证见 `FreshAnchorAndNoForcedRollback` 和 `AuthoritativeClockOnlyFollowsTwoIndependentStablePrimarySamples`。
- 单程延迟 450 毫秒时，若把收件时刻直接当采样时刻，两端正常播放也会呈现 450 毫秒的落后。每个媒体目标版本只记录首次实际下发时刻，心跳回显不能刷新这个起点。验证见 `ASlowLinkCannotRepeatedlyPullBothClocksBack` 和 `ADelayedPrimaryStillCalibratesARealDriftAtTheSamplingTime`。

### 2. 命令确认与重试必须绑定会话身份
- **结论**：Pending、Suppressed、Barrier 与 Handoff 均绑定 `SessionId + ItemId`，设备重连或身份变化时立即丢弃旧命令，不得跨会话身份确认或重试。
- **验证**：`SessionSelectorTests`、`SyncEngineTests`。

### 3. 播放停止必须由持续快照与播放代次过滤确认
- V2 的选片请求比首条新媒体报告先到。此时核对最新选片的播放编号，避免错用上一集的观测。等待首次绑定时停播须撤销原报告。验证见 `ImmediateStopCanNameTheSelectionBeforeItsFirstReport`、`EarlierPlaybackCannotStopTheFinalSelection` 和 `StopCrossingFirstTargetCancelsOnlyTheUnansweredPlayback`。
- **结论**：`PlaybackStopped` 仅唤醒轮询，并在 `StoppedPlaybackFilter` 中按实际 `SessionInfo` 与 `PlaySessionId` 撤销该播放对象生命周期内的所有历史快照标记（兼容 Emby 4.10 Stop 前先清媒体并替换 `PlayState` 的行为）。内置命令发送器在调用 Emby 前复核目标快照以及房间 gate 内捕获的来源快照停止标记（`Pause` 仅检查目标），不能改为发送时按 `SessionId` 重新查找。 `PlaybackLifetime` 让历史快照共享本次停止信号，同时单独保留播放激活标记，防止同 ID 重开使旧命令恢复有效。
- **边界**：换片识别使用采样时冻结的在线事实（`WasOnlineWhenObserved`），不与可撤销的命令资格混用；确认停止（持续 2 秒）时先显式清除旧 Pending 再执行一次停止副作用；桥接路径停止后的新播放须有明确 Start 证据，单条 Progress 不构成重开证据。
- **验证**：`SyncEngineTests`、`StoppedPlaybackTests`。

### 4. Seek 失败必须冻结原目标并有界重试
- **结论**：Seek 未确认期间保持固定目标与原播放意图，在 15 秒总预算内重试，不随锚点漂移重新采样；仅检测到锚点无法由当前远程命令解释的新操作时显式重建 Barrier。两端确认对齐并重新进入 `Watching` 时清除旧控制错误。
- **验证**：`SyncEngineTests`。

### 5. Waiting Pause 配额按目标条件独立维护，Barrier 不省命令后的快照确认
- **结论**：单端过期或失联时按目标清理 Pending，不能用整房 reset 刷新另一未变目标已耗尽的 Waiting Pause 配额，只有完整双端恢复资格进入新 Barrier 才清空周期。Barrier 仅在当前快照已满足且无 Pending 时同轮推进下一阶段；实际发出命令后必须等待后续轮询快照确认。
- **验证**：`SyncEngineTests`、`SyncEnginePerformanceTests`。

### 6. 会话选择必须传入当前时间，并避免多设备与多共同 Item 抖动
- **结论**：`SessionSelector.Select*` 必须显式传入采样时间 `now` 以启用 60 秒过期过滤。多共同 Item 采用对称 maximin 评分，完全同分时安全等待。单账号多设备播放同一影片时，经 60 秒过期、15 秒相对落后与共同 Item 过滤后，若存在唯一与已绑定 `SessionId + ItemId` 一致且保持原始远控资格的会话，应维持原绑定，避免被更活跃设备抢占；原会话退出、停止、换片、失去远控、落后超 15 秒或显式重新同步后解除绑定。多会话诊断按候选/处置签名去重。
- **验证**：`SessionSelectorTests`、`SyncEngineTests`。

### 7. 缓存能力不代表远控可用；参与者恢复不抢占主控停止与换片
- **结论**：原始 `SupportsRemoteControl=false` 但有效能力仍在时，`Watching` 的 8 秒恢复窗与主控停止后的 10 秒晚到换片候选均只允许观察等待，绝不向 `raw=false` 目标发送命令。Emby Theater 的 `GeneralCommands` 可能省略 `Pause`/`Unpause`/`Seek`，候选保留、被控检查与主控等待暂停三处必须共用与发送器一致的播放命令兼容判断。
- **边界**：`Recovering`（10 秒）仅限非 Primary 参与者短暂缺失；其间主控缺失、停止或身份/媒体变化时先退出 Recovery，交还既有 2 秒停止与 10 秒晚到换片路径。确认停止后若双方同视频进度差 >5 秒，保持 `Waiting` 并提示显式重新同步，不自动 Seek。
- **验证**：`SyncEngineTests`、`StoppedPositionRecoveryTests`、`StoppedPlaybackTests`。

### 8. 提前暂停与主控暂停入房须绑定加载观察与恢复意图
- **结论**：Item 出现或固定正位置不代表首帧就绪。自动 Handoff 需主控与被控各自在同一目标/会话/媒体下观察 ≥1 秒且位置推进后再暂停，Pause 须等后续快照 ACK 且保留原暂停/播放意图；主控提前恢复播放则退休旧意图，转为原 10 秒期限内无控制自然对齐观察（稳定窗口起点与相邻样本连续性分开判定）。身份失效检查必须先于目标替换与 rebind，须覆盖 Session 与 Item 同时变化。
- **主控暂停入房**：普通从 `Waiting` 首次自动进 `Barrier` 时，若主控已暂停而被控处于播放态，同位置先观察被控进度推进（≥100ms 且满 1 秒或接近 2 秒容差，最长 5 秒兜底）再发 `Pause`；跨位置先趁播放态 `Seek` 落地并观察推进后再 `Pause`，主控保持暂停时不发 `Unpause`。主控在起播跳转确认前恢复时，先等当前跳转结束，再按最新意图推进。
- **起播就绪与首次对齐分别确认。** JS 的播放开始不能证明视频页已经就绪。使用当前播放实例的原生事件或连续推进证据。只有已确认的媒体才能阻塞房间时钟，缓冲位置不能作为新锚点。被控端只在主动请求重新同步且身份唯一时才可首次跨片加载。
- **验证**见 `SlowSeekAndReplacementDoNotPublishZero`、`DifferentMediaRequiresExplicitFollowerResync` 及 [三端联测](../tests/realtime/README.md)。原轮询路径的历史回归仅作为测试参考。

## 二、房间并发、异步通道与反馈

### 9. 房间副作用必须在 gate 内重新授权，展示读避免重复解引用
- **结论**：控制、消息和暂离后的暂停必须在每房间 gate 内重新校验当前房间引用、joined 成员、`ServerId` 和目标 Session/Item，锁外快照不能授权外部发送。手动 `pause`/`resume` 冲突检查须同时覆盖 Handoff。非原子展示读取应先捕获局部 `Error` 引用再判空分类，避免并发清空引发空引用。 暂离会重置绑定，必须在变更前捕获原设备和播放标记。管理员批量操作的后续目标只可复核，不能换设备。显式重新同步则应弃用请求受理前开始的快照批次。
- **验证**：`RoomManagerTests`、`WatchTogetherServiceRoomTests`。

### 10. 取消令牌与有界等待是两个独立约束
- **结论**：不响应取消的 Task 或同步阻塞调用必须由独立 5 秒有界等待兜底（`BoundedSessionDispatch`）。播放控制/`PlayItem` 与 `DisplayMessage` 分占 `playback:` 与 `message:` 会话槽并共享每 issuer 64 个未完成传输上限；准入时同时依据 `Task.IsCompleted` 清理，避免 continuation 稍晚误拒正常命令。引擎停止先发布停止态再异步取消传输，不在锁内等待取消回调。
- **验证**：`SessionBridgeCommandIssuerTests`、`SyncEngineTests.Shutdown*`。

### 11. 同步提示队列需要有界资源、单调寿命与全语义复核
- **结论**：每引擎单提示 worker、上限 64 条、单调时钟寿命 10 秒；出队后、等待 gate 后和发送前均复核寿命与当前双端状态/通知开关，在 gate 外发送。停止提示的 0.5 秒合并窗使用独立内存通知代次（不受停止确认 reset 影响），不延迟真实 Pause。服务端批量消息与暂离暂停均按目标隔离异常并如实汇总成功/失败/跳过；底层异常只记日志，对外仅返回稳定错误码。
- **验证**：`SyncNotificationDispatcherTests`、`SyncEnginePerformanceTests`、`SyncToastTests`、`SyncToastReplayTests`、`WatchTogetherServiceRoomTests`。

### 12. 入口对象仅在引擎启动成功后发布
- **结论**：`WatchTogetherEntryPoint` 仅在同步引擎成功启动后发布运行时对象，停止时只清理自己拥有的引用；服务未就绪时明确返回可重试错误。
- **验证**：`WatchTogetherEntryPointTests`、`WatchTogetherServiceRoomTests`。

## 三、嵌入式 UI、宿主兼容与缓存

### 13. 修改嵌入式 HTML/JS 必须同步递增页面与控制器缓存键
- **结论**：修改嵌入式页面或脚本时，同步递增 `Plugin.GetPages()` 中的全部页面名、控制器名和 HTML `data-controller`，并用 `PluginPagesTests` 锁定三者一致，避免 Web 与桌面客户端因 304 缓存混用旧模块。
- **验证**：`PluginPagesTests`。

### 14. 角色与权限必须通过 `getCurrentUser` 显式判定
- **结论**：Emby 4.10 将管理员接口的 `UnauthorizedAccessException` 映射为 HTTP 500，不能用探测管理员接口失败来识别普通用户。页面先调用 `getCurrentUser({ enableCache: false })` 核对当前用户 ID 与 `Policy.IsAdministrator`，仅管理员请求 `/WatchTogether/Users`；角色读取失败不授予管理权限。宿主 `mainTabsManager.setTabs` 对同 owner 具有粘性，必须在权限确定后首次注册，并在离页清理前核对当前标签仍属于本页。
- **验证**：`tests/ui/specs/role-access.spec.js`、`tests/ui/specs/watchtogether.spec.js`。

### 15. 异步请求、确认框、媒体与头像均受页面代次与身份隔离
- **结论**：账号/服务器变化或离页使整个页面 generation 失效，同步停止轮询、清除旧数据/错误、恢复静态创建/接受按钮的 busy 状态，并校验 `details` toggle 仍属于当前面板。危险操作使用宿主异步 `confirm` 模块而非 `window.confirm`（桌面 WebView 可能禁用原生 script dialog），且加载失败不得静默跳过确认。
- **媒体与头像**：片名与背景图需严格满足状态/成员/同 Item/10 秒新鲜度门槛，通过当前用户 `getItem` 与同源 HTTP(S) `getImageUrl` 加载（禁止空 `userId` 回退全局接口）；头像仅取当前房间两名成员并在代次内抑制 403/404 重试。片名与图片地址不进入诊断导出。分页链接使用宿主相对路由 `configurationpage?name=`，不依赖旧 `Dashboard` 全局。
- **验证**：`tests/ui/specs/confirmation.spec.js`、`page-actions.spec.js`、`native-media.spec.js`、`cinema-ui.spec.js`、`avatars.spec.js`。

### 16. 原生主题、控件与反馈分层约束
- **结论**：主题变量优先完整色并兼容 HSL 分量，禁止用 `prefers-color-scheme` 推断宿主主题或硬编码按钮/卡片底色；动态原生控件用 `classList.add` 保留构造器类；`emby-button` 显式 flex 居中并用 `raised raised-outline` 区分普通按钮；`emby-select` 沿用默认单选模式并兼容旧/新宿主箭头结构，`fillSelect` 仅在选项变化时重建；媒体容器使用可收缩宽度避免窄屏溢出。
- **创建房间下拉框**：Emby Web 4.11.0.28 的 `emby-select_6.css` 将 `.selectLabel` 横向排列，`.emby-select-wrapper` 靠右且最大宽度为 50%。单改 `select` 宽度无法铺满所在栏。仅在 `#wtAdminSection` 内将标签和包装层上下排列，保留旧版同级箭头定位及设置页原生布局。
- **反馈分层**：列表刷新错误、房间操作结果、宿主 toast（仅传固定可信文案，失败不重发业务请求）与配置保存三阶段（读取/提交/回读）各自独立，自动刷新不得覆盖创建成功或操作失败提示。保存前允许旧配置缺少可编辑字段或使用大小写不同的通道名。加载、提交前和回读都可能首次拿到轮询间隔。页面只记住它是否出现过，每次保存都使用服务端最新返回的有限正数，缺失或异常时不能提交或确认成功。空对象、无关数据和只有无效占位值的对象不能用来合并配置。保存后回读不完整时保留表单，回读完整但不一致时展示服务端实际值，两种情况都不提示保存成功。
- **验证**：`tests/ui/specs/select-controls.spec.js`、`create-feedback.spec.js`、`rooms-feedback.spec.js`、`toast-form.spec.js`、`config-save-stages.spec.js`。

## 四、构建、签名与协作门禁

### 17. 发布资产验签必须 fail closed
- **结论**：验证公开发布资产时须完整核对 canonical manifest、文件大小、SHA-256、程序集身份、规范四段 tag 及 Base64 解码后的 RSA PKCS#1 v1.5/SHA-256 签名；未知 key 或任一校验失败直接拒绝，不把 MD5 当信任根。
- **验证**：`ReleaseTrustStoreTests`、`ReleaseSignatureVerifierTests`、`tests/release-signing.tests.ps1`。

### 18. 构建输出清理必须避开源码与路径别名
- **结论**：`scripts/build.ps1` 的 `-OutputDirectory` 必须避开源码、测试、脚本、文档、协作配置和 `.publish/`，且输出、归档、暂存路径及其祖先不得经过符号链接或 reparse point。
- **验证**：`tests/build-path-guard.tests.ps1`。

### 19. 子代理执行状态须以真实 worktree 证据核验
- **结论**：判断子代理是否产生写入或完成任务，必须核对代理终态以及目标 worktree 的 `HEAD`、工作区状态、未跟踪文件与完整 diff，不以暂时无输出或文字报告作为验收依据。

### 20. 隔离主动阻塞线程的计时测试
- `SyncEnginePerformanceTests` 和 `SyncNotificationDispatcherTests` 通过 `TransportTimingCollection` 与其他集合串行，保留原有的 5 秒等待断言。排查超时要分别核对发送器开始、取消回调和实际业务断言，不能把等待发送器启动超时归为后续能力判断失败。
- `RoomStore.Reload` 加载时一次检查成员占用，避免万房间用例在构造数据时重复扫描。重复 ID 和跨房重复成员仍应拒绝，见 `RoomStoreTests` 与 `RoomNamingTests`。
