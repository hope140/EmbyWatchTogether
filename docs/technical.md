# 技术文档（开发者与维护者）

本文记录 Watch Together 的配置、持久化、REST API、构建测试与发布入口。组件边界与同步状态机见[当前架构](architecture.md)，版本规范见[版本号规则](versioning.md)，普通用户说明见 [README](../README.md) 与[使用指南](user-guide.md)。

## 配置与运行时参数

插件配置模型见 [`PluginConfiguration.cs`](../src/EmbyWatchTogether/PluginConfiguration.cs)，以下同步参数保存后通过 `Plugin.ConfigurationChanged` 热更新，下一轮轮询生效并立即唤醒等待中的循环；`UpdateChannel` 供更新计划任务读取，`PendingUpdateVersion` 仅作为安装器内部待重启状态由配置锁保护：

| 配置项 | 默认值 | 说明 |
| --- | --- | --- |
| `UpdateChannel` | `"stable"` | 自动更新通道（`stable` 仅正式版；`beta` 同时接收测试版与更高正式版，未知值回退 `stable`） |
| `PollIntervalSeconds` | `0.5` | 会话轮询间隔（秒，范围 `0.05`–`60`），不开启周期性漂移 Seek |
| `PauseOtherOnPlaybackStop` | `true` | 一方确认停止播放时暂停另一方 |
| `NotifyOtherOnPlaybackStop` | `true` | 一方确认停止播放时向另一方发送提示 |
| `NotifyOnSyncActions` | `true` | 同步完成、重试或管理操作时发送自动提示（不影响管理员主动发送的自定义消息） |
| `PendingUpdateVersion` | `null` | 内部状态：已交由 Emby 安装、等待下次重启生效的版本号（普通设置提交不会覆盖） |

旧版本遗留的 `Enabled`、`MaxRuntimeDifferenceSeconds`、`SeekToleranceSeconds`、`BarrierSeekTimeoutSeconds`、`StaleSessionTimeoutSeconds` 字段已移除，旧配置文件中的多余字段由序列化器自动忽略；GitHub Token 不写入 `PluginConfiguration`。

## 运行时持久化与生命周期

- **`rooms.json`**：存放于 Emby 插件数据目录，仅持久化房间元数据。写入采用先写候选文件、再通过 `File.Replace` 替换并保留 `.bak` 的方式；文件损坏时报告错误而不静默覆盖。
- **`notification-languages.json`**：按用户账号持久化最近一次页面提交的通知语言偏好，无记录或读取失败时默认简体中文。
- **`github-token.json`**：由 `GitHubTokenStore` 独立存放于插件数据目录，仅用于管理员配置的只读 GitHub fine-grained token；不进入通用插件配置，API 只返回配置状态而不回显明文。
- **纯内存状态**：`RoomInvitationManager` 待接受邀请、选中会话快照、Pending/Suppressed、Handoff、Barrier、Recovering、漂移统计与诊断事件环（每房间最多 500 条去重事件，导出最近 50 条）仅驻留内存，房间删除或服务器重启后清空。

## REST API

所有接口均要求 Emby 身份认证（`[Authenticated]`）。服务端独立校验管理员权限、房间成员关系和 `ServerId`，不依赖前端隐藏按钮作为安全边界；运行时未初始化完成时返回可重试的 `503`。

| 方法 | 路径 | 权限 | 用途 |
| --- | --- | --- | --- |
| `GET` | `/WatchTogether/Rooms` | 已认证 | 列出房间；支持 `Scope=mine\|all`（`all` 与 `IncludePlayback=true` 仅限管理员，省略 `Scope` 保持兼容行为） |
| `POST` | `/WatchTogether/Rooms` | 管理员 | 指定两名参与者与主用户创建房间，可选 `Name` 与 `Language` |
| `DELETE` | `/WatchTogether/Rooms/{Id}` | 管理员或任一成员 | 结束房间并解除双方成员关系 |
| `GET` | `/WatchTogether/Rooms/{Id}/State` | 管理员或成员 | 查看房间状态、资格与选中会话快照（非原子展示读） |
| `GET` | `/WatchTogether/Rooms/{Id}/Diagnostics` | 管理员或成员 | 读取只读、有界、脱敏的同步诊断快照与事件 |
| `POST` | `/WatchTogether/Rooms/{Id}/Join` | 成员 | 加入房间同步 |
| `POST` | `/WatchTogether/Rooms/{Id}/Leave` | 成员 | 暂离同步状态（保留成员关系），返回暂停副作用汇总 |
| `POST` | `/WatchTogether/Rooms/{Id}/Resync` | 已加入成员 | 请求重新同步（返回 `accepted`/`busy`/`unavailable` 及稳定原因码） |
| `POST` | `/WatchTogether/Rooms/{Id}/Action` | 管理员 | 执行 `pause`、`resume` 或 `resync`（Barrier/Handoff/Pending 期间拒绝 `pause`/`resume`） |
| `POST` | `/WatchTogether/Rooms/{Id}/Message` | 管理员 | 向在线参与者发送自定义提示，返回 `Sent`/`Failed`/`Skipped` |
| `GET` | `/WatchTogether/Invitations` | 已认证 | 读取当前用户的有效待接受邀请元数据（不含明文码） |
| `POST` | `/WatchTogether/Invitations` | 已认证 | 创建 15 分钟有效的一次性邀请码（仅本次返回明文 `Code`） |
| `DELETE` | `/WatchTogether/Invitations/{Id}` | 创建者或管理员 | 撤销待接受邀请 |
| `POST` | `/WatchTogether/Invitations/{Code}/Accept` | 另一已认证用户 | 原子校验并接受邀请、创建双人房间，可选 `Language` |
| `POST` | `/WatchTogether/NotificationLanguage` | 已认证 | 保存当前账号的自动播放通知语言偏好 |
| `GET` | `/WatchTogether/Users` | 管理员 | 读取服务器用户列表供建房选择 |
| `GET` | `/WatchTogether/Info` | 管理员 | 读取当前插件版本与仓库地址 |
| `GET` | `/WatchTogether/GitHubToken` | 管理员 | 读取 GitHub Token 配置状态（仅返回 `Configured`，不回显明文） |
| `POST` | `/WatchTogether/GitHubToken` | 管理员 | 保存用于 `beta` 更新查询的只读 GitHub Token |
| `DELETE` | `/WatchTogether/GitHubToken` | 管理员 | 清除已保存的 GitHub Token |

## 构建、测试与打包

环境要求：PowerShell、.NET 10 SDK（插件目标 `netstandard2.0`，测试项目目标 `net10.0`），以及可还原 `MediaBrowser.Server.Core` `4.9.0.52-beta` 的 NuGet 源。完整验证入口见[验证与交接](validation-and-handoff.md)。

```powershell
dotnet restore src/EmbyWatchTogether.sln --nologo
dotnet test tests/EmbyWatchTogether.Tests/EmbyWatchTogether.Tests.csproj -c Release --nologo -v minimal
dotnet build src/EmbyWatchTogether.sln -c Release --nologo
```

一键构建、测试、发布并打包单 DLL：

```powershell
.\scripts\build.ps1 -Configuration Release
```

成功后输出：

```text
dist/EmbyWatchTogether/Emby.Plugins.WatchTogether.dll
dist/EmbyWatchTogether.zip
```

`build.ps1` 使用 `.publish/` 作为临时发布目录，并校验 `-OutputDirectory` 必须避开仓库源码、测试、脚本、文档、协作配置和符号链接/reparse point；可传 `-ValidatePathsOnly` 只读预检。

## 签名发布与自动更新

版本号格式、通道规则与发版检查见[版本号规则](versioning.md)，审核式云端发布流程见[发布请求](release-requests.md)。插件内置 Emby 计划任务 **Watch Together → Update Plugin** 执行签名更新：

- `stable` 通道直接访问 `releases/latest/download/<asset>` 固定资产，不调用 GitHub REST API；`beta` 通道通过 GitHub Releases API（20 秒超时，可选携带管理员配置的只读 fine-grained token）在非 draft stable 与 prerelease 中选择最高规范版本，再按精确 tag 下载固定资产（60 秒超时，固定资产下载不携带 Token）。
- 测试版查询在取得响应之前遇到连接 I/O 中断时，等待 5 秒后最多重试一次原查询。取消、认证错误、无效响应和签名校验失败不触发此重试。下载及安装不随查询重复执行。
- 两种通道均通过 `ReleaseSignatureVerifier` 与 `ReleaseTrustStore`（内置生产公钥 `prod-2026-08`）严格校验 canonical manifest（UTF-8/LF）、RSA PKCS#1 v1.5 + SHA-256 签名、流式 SHA-256、文件大小与程序集身份，任一失败均 fail closed。
- 验证通过后交由 Emby 插件安装器排队安装并在下次重启生效，插件不自行覆写 DLL 或重启服务器；已安装版本写入 `PendingUpdateVersion`，重启前不重复安装。
- `scripts/release/New-ReleaseSigningKey.ps1`：在仓库外生成 RSA PKCS#8 私钥与 `RSAKeyValue` 公钥。
- `scripts/release/Sign-ReleaseManifest.ps1`：校验 DLL 身份、计算 SHA-256 并生成 canonical manifest 与 detached signature。
- `.github/workflows/release.yml`：支持手动 `workflow_dispatch` 与 `release-request.yml` 复用的 `workflow_call`，校验四段版本、分支与通道匹配、两份 README 及发布索引链接，构建测试签名后发布四个固定资产（不部署服务器）。
- 门禁测试：`tests/build-path-guard.tests.ps1`、`tests/release-signing.tests.ps1`、`tests/release-workflow.tests.ps1`、`tests/ci-workflow.tests.ps1` 与 `tests/release-request.tests.cjs`。

## 项目结构

```text
src/EmbyWatchTogether/        插件入口、房间与邀请、会话桥接、同步引擎、REST API 和嵌入式页面
src/EmbyWatchTogether/Web/Configuration/  页面、AMD 控制器和构建时内嵌的翻译词典
tests/EmbyWatchTogether.Tests/ .NET 单元测试与同步边界回归测试
tests/ui/                     Playwright mock 宿主浏览器回归测试
scripts/build.ps1             构建、测试、发布 DLL 并生成 ZIP
scripts/release/              签名密钥、清单签名与发布请求校验脚本
tests/*.tests.ps1 / *.cjs     构建路径、签名、发布与 CI workflow 门禁测试
.github/workflows/            CI、手动签名发布与审核式发布请求 workflow
docs/                         用户指南、架构与技术文档、ADR、协作及发布规则
```

## 相关文档

- [安装与首次同播](../README.md) · [使用指南](user-guide.md)
- [当前架构](architecture.md) · [换集诊断日志](handoff-diagnostics.md)
- [验证与交接](validation-and-handoff.md) · [浏览器测试](../tests/ui/README.md)
- [版本号规则](versioning.md) · [审核式发布请求](release-requests.md)
