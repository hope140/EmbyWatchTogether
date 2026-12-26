# Watch Together 浏览器 UI 回归测试

本目录使用 Playwright 在本地 `127.0.0.1:4179` 加载仓库中的 `watchtogether.html`，并按插件构建规则将 `translations.json` 嵌入 `watchtogether.js`。夹具（`fixture/server.js`）仅提供最小 AMD loader、`BaseView`、Emby custom elements、`mainTabsManager`、`confirm`/`toast` 模块、主题变量、时钟与 `ApiClient` mock，并在顶栏显示 `mock Emby host` 标记；它不连接真实 Emby Server，也不代替真实宿主或双端播放验收。

证据分层与交接要求见[验证与交接](../../docs/validation-and-handoff.md)。

## 本地运行

```powershell
npm ci
npx playwright install chromium
npm test
```

本地复现 CI 约束（单 worker、禁止 `test.only`、不自动重试）：

```powershell
$previousCi = $env:CI
try {
    $env:CI = 'true'
    npm test
} finally {
    $env:CI = $previousCi
}
```

## GitHub CI

`Pull request and branch CI` 在 PR 及 `main`/`beta` push 时并行运行 `Browser UI on Windows`（Node.js 24 + Chromium，总时限 10 分钟，job 上限 15 分钟）。失败时保留截图与 trace，每次运行上传 `ui-browser-results`（保留 7 天，含 `playwright-report` 与 `test-results`）；解压后可执行 `npx playwright show-report <报告路径>` 查看。

## 覆盖范围（`specs/`）

- **核心页面、主题与多语言**：`watchtogether.spec.js`、`cinema-ui.spec.js`、`page-headings.spec.js`、`action-copy.spec.js`、`select-controls.spec.js`（浅/深/HSL 主题、320–1920px 响应式、10 种界面语言、4 个原生单选控件及跨宿主箭头定位、`host=missing` 回退）。
- **权限、后台与生命周期**：`role-access.spec.js`、`admin-preview.spec.js`、`page-actions.spec.js`、`room-auto-refresh.spec.js`、`room-membership-refresh.spec.js`（普通用户与管理员视图隔离、`Scope=mine|all`、前台 1 秒轮询与后台暂停、账号/服务器切换与离页迟到响应清理）。
- **媒体、头像与诊断**：`native-media.spec.js`、`avatars.spec.js`、`diagnostic-disclosure.spec.js`、`stop-recovery.spec.js`（媒体查询门槛与 10 秒新鲜度、同源背景图与成员头像校验、诊断展开/脱敏导出、停止后大进度差恢复指引）。
- **操作确认与反馈分层**：`confirmation.spec.js`、`create-feedback.spec.js`、`optional-name.spec.js`、`rooms-feedback.spec.js`、`toast-form.spec.js`、`config-save-stages.spec.js`（宿主异步 `confirm` 与禁用 `window.confirm`、创建/列表刷新/toast 独立反馈、配置保存读取/提交/回读三阶段）。

所有邀请码、账号、房间与 SVG 媒体均为本地夹具数据；`test-results/` 与 `playwright-report/` 已由 `.gitignore` 忽略。
