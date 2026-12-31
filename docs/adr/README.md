# ADR 索引与规则

架构决策记录（ADR）用于记录跨模块、长期有效且仅靠代码不易看出的取舍。局部实现细节、一次性排错和任务日志应写入代码注释、测试或 [`lessons-learned.md`](../lessons-learned.md)，不要创建 ADR。

## 目录

| 编号 | 标题 | 状态 |
| --- | --- | --- |
| [ADR-001](001-self-service-invitations.md) | 自助邀请与房间生命周期 | accepted |
| [ADR-002](002-media-handoff.md) | 将主用户媒体切换与时间轴对齐分层 | accepted |
| [ADR-003](003-playback-stability.md) | Playback Stability 的恢复与漂移策略 | accepted |
| [ADR-004](004-reviewed-release-requests.md) | 通过审核的 PR 请求驱动云端签名发布 | accepted |
| [ADR-005](005-sync-notification-dispatch.md) | 将同步提示移出播放控制线程 | accepted |
| [ADR-006](006-realtime-target.md) | 三端按房间最新播放目标执行 | accepted |

## 何时创建

当决定改变公共接口、状态机语义、持久化格式、发布信任边界、并发模型或兼容性承诺，且未来维护者需要理解“为什么”时创建。先搜索现有 ADR，避免重复或冲突；事实变化时更新原 ADR 的状态或补充新 ADR，不改写历史结论。

## 编号和状态

文件名使用三位递增编号和短横线标题，例如 `001-session-identity.md`。状态使用 `proposed`、`accepted`、`superseded` 或 `rejected`。编号只在本目录内递增，已发布编号不复用。

## 最小模板

```markdown
# ADR-NNN: 标题

- 状态: proposed
- 日期: YYYY-MM-DD
- 相关组件: ...

## 背景
## 问题
## 可选方案
## 最终选择
## 选择原因
## 已知代价
## 后续影响
## 验证依据
```

ADR 必须链接相关源码、测试和架构文档；不得包含服务器地址、认证信息、私钥、token 或个人绝对路径。提交前执行 Markdown 链接检查和事实核对。
