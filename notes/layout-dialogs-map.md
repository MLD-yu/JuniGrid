# JuniGrid 布局与弹窗组件 · UI 结构地图

> 用途：改 CSS / 标记前先看这份地图，避免破坏行为。
> 范围：AccountPanel、TaskDock、SelfUpdateButton（Layout/）+ WelcomeGuide、SaveManagerDialog、GameVersionDialog、CategoryIconPicker（Components/）。
> 生成方式：只读勘察 7 个 .razor 源文件，行号均指当前仓库快照（2026-11-28）。
> TitleBar / TopNav / MainLayout 已由用户自行看过，本文不覆盖。
> 注：原计划存 `.zwork/notes/`，该目录为系统保留不可写，故存于 `notes/`。

---

## ① 组件用途 · UI 区域 · 关键 CSS 类

### 1. AccountPanel.razor（Layout/，常驻 MainLayout 侧栏）
用途：启动模式切换（官方/SMAPI）、Steam 头像与账户名、启动/关闭游戏主按钮；内含 3 个弹窗（关闭确认、启动闸门、赞助提示）。

UI 树：
- `aside.jg-account`（[L14](JuniGrid/Components/Layout/AccountPanel.razor#L14)）
  - `.jg-mode-row > .jg-mode-pills @(_cfg.LaunchMode)`（L16，**类名后缀带模式值**，CSS 可按 `.jg-mode-pills.smapi` 分支）
    - `.jg-pill-thumb`（L17，胶囊滑块）+ 两个 `.jg-pill`（active 高亮；SMAPI 那颗可追加 `unavail` 类 + `aria-disabled` + `data-tip`）
  - `.jg-account-mid`（L34）> `.jg-avatar-wrap`（L35）> `.jg-avatar`（头像或内置 steam.svg 兜底）+ `.jg-avatar-dot`（运行中绿点，L47）
  - `.jg-account-name`（L51）/ `.jg-account-sub`（L52）
  - `.jg-launch-row`（L57，状态类 `running` / `launching`）> `button#launch-btn.jg-launch-big`（L58）> `.jg-launch-main` + `.jg-launch-ver`；旁边 `button.jg-close-btn`（✕，data-tip 随状态换文案，L71）
- 关闭确认弹窗：`.jg-dlg-overlay > .jg-dialog > .jg-dialog-body / .jg-dialog-actions`，按钮 `.jg-pill-ghost` / `.jg-pill-danger`（L79-84）
- 启动闸门弹窗：同结构 + inline `max-width:520px;text-align:left`，body 带 `white-space:pre-line;max-height:52vh;overflow:auto`（L95-100）
- 赞助弹窗：`.jg-dlg-overlay > .jg-sponsor-panel`（role=dialog，L113）> `.jg-sponsor-viewport`（L114）
  - 离场层 `.jg-sponsor-pane.jg-sponsor-pane--leaving`（绝对定位淡出，L119）；新一屏 `.jg-sponsor-pane`（可带 `--waiting` 隐身，`@key="_sponsorStep"`，L126）
  - 三屏 RenderFragment 共用 `.jg-sponsor-stage`；文案页：`.jg-sponsor-kicker / -heading / -copy / -actions`；收款码页：`.jg-sponsor-tabs > .jg-sponsor-tab-btn(active)`、`.jg-sponsor-qr-shell`（`jg-qr-anim` 类 + `data-dir` + `@key="_qrTick"`，L153）、`.jg-sponsor-qr-img`、`.jg-sponsor-tip`、`.jg-help-tip(-right)/-btn/-bubble`、`.jg-sponsor-divider`、`.jg-sponsor-or-row`、`.jg-sponsor-afdian`；忘记备注页：`--center` 修饰类；按钮统一 `.jg-sponsor-btn`（`ghost` / `solid`）

### 2. TaskDock.razor（Layout/，右下角任务悬浮球）
用途：任务中心常驻入口；下载/安装实时进度；全部完成时 morph 成圆 + 白对号。

UI 树（渲染条件 `Cfg.Current.ShowTaskDock || Center.ActiveCount > 0`，[L18](JuniGrid/Components/Layout/TaskDock.razor#L18)）：
- `button.jg-taskdock`（状态类 `running` / `done`，data-tip，L22）
  - `.jg-taskdock-fill`（进度填充层，inline `width:N%`，L25）
  - `.jg-taskdock-body` > `.jg-taskdock-title`（L28）/ `.jg-taskdock-sub`（百分比+速度，L34）
  - `svg.jg-taskdock-check`（对号，morph 终态展示，L37）

### 3. SelfUpdateButton.razor（Layout/，自更新按钮）
用途：应用自更新入口；**无更新时整个组件不渲染**（L19 外层 `@if (_selfUpdate is not null)`）。

UI 树：
- `.jg-upd-wrap`（@ref `_wrap`，[L20](JuniGrid/Components/Layout/SelfUpdateButton.razor#L20)）
  - `button.jg-upd-btn`（下载中追加 `jg-upd-running`，L21）> 单一 SVG（viewBox 0 0 24 24，L24）：底环 + `.jg-upd-ring-fill`（stroke-dasharray/offset 画进度弧，r=10.5，L26-28）+ `.jg-upd-icon`（绿盘白箭头，L29）
  - `.jg-upd-tip`（@ref `_bubble`，role=tooltip，L35；显隐由 JS 管）> `.jg-upd-tip-spin`（下载中转圈，L38）

### 4. WelcomeGuide.razor（Components/，首次启动引导）
用途：四步引导（配置环境 → 加群 → 关注作者 → 欢迎）；靠 `WelcomeGuideShown` 记档只弹一次。

UI 树（`.jg-wg-overlay > .jg-wg`，role=dialog，[L21-22](JuniGrid/Components/WelcomeGuide.razor#L21)）：
- `.jg-wg-track`（data-active，L25）> `.jg-wg-glider`（落点由 JS 量，L26）+ `.jg-wg-seg`（data-status = complete/active/upcoming，L33）> `.jg-wg-badge`（L37）/ `.jg-wg-title`（L50，均带 data-status）
- `.jg-wg-view > .jg-wg-pane`（`@key="_step"`，**高度由 junigrid.welcome.js 写在 style 上**，L56-57）
  - 步骤 1：`.jg-wg-h`、`.jg-wg-field > .jg-wg-field-head > .jg-wg-label`、`.jg-wg-inputrow`（data-invalid 标红，L69）、`.jg-wg-input`、`.jg-wg-browse`、`.jg-wg-hint`
  - 步骤 2：`.jg-wg-qqhead > .jg-wg-qq`、`.jg-wg-groups > .jg-wg-group`（copied 状态）> `.jg-wg-tag / -num / -copy`
  - 步骤 3：`.jg-wg-author > .jg-wg-portrait / .jg-wg-name` + `<SocialLoop/>`（跑马灯）
  - 步骤 4：`.jg-wg-welcome`
- `.jg-wg-footer` > `.jg-wg-back`（data-hidden 在第 1 步隐藏，L159）/ `.jg-wg-next`（L166）

### 5. SaveManagerDialog.razor（Components/，存档管理弹窗）
用途：存档列表 + 导入/导出/定位。受控组件：`[Parameter] Open` + `EventCallback OnClose`。

UI 树（`.jg-modal-overlay > .jg-modal.jg-save-modal`，[L10-11](JuniGrid/Components/SaveManagerDialog.razor#L10)）：
- `.jg-saves-head`（L12）> `.jg-saves-headtext`（`.jg-saves-title` / `.jg-saves-sub`）+ `.jg-saves-tools`（`.jg-saves-btn` ×2、`.jg-save-x` 带 **`data-modal-close`**，L45）
- `.jg-saves-msg`（ok / err 提示条，L55）
- 骨架：`.jg-saves-list.jg-saves-skeleton > .jg-save-row.jg-save-row-sk`（**与真实行同构同高**：`.jg-save-ava > .jg-shimmer.jg-sk-ava`、`.jg-save-main > .jg-shimmer(jg-sk-name/jg-sk-k/jg-sk-v)`、`.jg-save-meta > .jg-meta`、`.jg-save-ops.jg-save-ops-sk`，L62-79）
- 空态：`.jg-saves-empty`（L86）
- 列表：`.jg-saves-list > .jg-save-row`（`@key=DirName`，L94）> `.jg-save-ava`（img / `.jg-save-ava-ph` 首字母）+ `.jg-save-main > .jg-save-name`（`.jg-save-farm` 农场名、`.jg-save-warn` 版本警告带 data-tip，L114）+ `.jg-save-meta > .jg-meta(.jg-meta-k/.jg-meta-v)` + `.jg-save-ops > .jg-saves-btn.sm`

### 6. GameVersionDialog.razor（Components/，游戏版本管理弹窗）
用途：历史版本下载/切换/删除、版本锁定、「用 Steam 客户端下载」面板。参数：`Open` / `OnClose` / `OnVersionChanged`。三个弹窗层**并列渲染**。

UI 树：
- 主弹窗：`.jg-modal-overlay > .jg-modal.jg-ver-modal`（[L18-19](JuniGrid/Components/GameVersionDialog.razor#L18)）
  - `.jg-ver-head`（L21）> `.jg-ver-title` + `.jg-ver-head-meta`（`.jg-ver-lockchip`（on 态，整个 chip 可点 = ToggleLock，L24）、`.jg-ver-x`）
  - `.jg-ver-current`（L35）> `.jg-ver-cur-num`（无版本时 shimmer 占位 `.jg-shimmer.jg-shimmer-line`）/ `.jg-ver-cur-meta`
  - `.jg-ver-sec`（L51，inline flex 布局写在标记上）+ 两个 `.jg-ver-mini`（「用 Steam 下载」「导入本地包」，disabled=`SwitchBlocked`）
  - `.jg-ver-vlist`（L66）> `.swipe-row`（has-drawer；**`@key="{ManifestId}|{DisplayName}"`**，L73）> `.swipe-row__clip` > `.swipe-row__rail > .swipe-row__action > .swipe-row__glyph > .swipe-row__icon`（删除 rail，藏在 surface 下，JS 驱动滑出）+ `.swipe-row__surface > button.jg-ver-vbtn`（`cur`=当前版本，L92）> `.jg-ver-vname / .jg-ver-item-meta` + 行内 `.jg-ver-mini`（下载/校验补齐/下载中/排队中）
  - 未授权提示：`.jg-ver-note.danger` + `.jg-ver-mini`（primary 修饰，L116-120）
  - 进行中：`.jg-ver-progress > .jg-ver-state` + `.jg-ver-btn.ghost`（取消）；空闲时 `.jg-ver-note`（danger / ok）
- 删除确认弹窗（**与主弹窗同级，不嵌套**）：`.jg-modal-overlay`（@onclick CancelDelete + `@onclick:stopPropagation`，L155）> `.jg-modal`（stopPropagation）> `.jg-modal-title / .jg-modal-body / .jg-modal-actions`（`.jg-pill-ghost` 带 data-modal-close / `.jg-pill-danger`）
- Steam 下载面板：`.jg-modal-overlay > .jg-modal.jg-steam-dl`（L172-173）> `.jg-modal-body` 内 `.jg-steam-why / -step / -cap / -pick > .jg-steam-pickitem(on) / -cmd / -actions / -status(danger)` + `.jg-modal-actions`（`.jg-pill-ghost` / **`.jg-pill-dark`**）

### 7. CategoryIconPicker.razor（Components/，分类图标选择器）
用途：ModDetail / Mods 两页共用的图标选择（2026-11-12 起收敛成单组件）。参数：`Open` / `Title` / `CurrentSpec` / `OnPick(IconPick{Spec, KeepOpen})` / `OnCleared` / `OnClose`。

UI 树（`.jg-dlg-overlay > .jg-dialog.jg-cat-icon-dialog`，[L17-18](JuniGrid/Components/CategoryIconPicker.razor#L17)）：
- `div[data-notrans].jg-remark-title`（L19，翻译系统跳过）
- `.jg-icon-tabs`（data-active=TabIndex，L21）> `.jg-icon-glider`（JS 贴当前项定位，L22）+ 4 个 `.jg-icon-tab`（on）+ `.jg-remark-input.jg-icon-search`（仅 portrait/item 页签）
- `.jg-icon-body`（**高度补间作用对象**，L34）> 加载态 `.jg-icon-loading`（3 个 span）/ `.jg-icon-grid`（L44）> 自定义页首格 `.jg-icon-opt.jg-icon-add`（上传，L48）/ `.jg-icon-cell`（**`data-custom="0|1"`**，L279-280）> `.jg-icon-opt`（on 高亮 + data-tip）> `.jg-icon-opt-img / .jg-icon-opt-name` + `.jg-icon-del`（×，L294）/ `.jg-icon-empty`
- `.jg-dialog-actions > .jg-btn`
- 裁剪层（叠在 dialog 内）：`.jg-crop-overlay > .jg-crop-panel`（L78-79）> `.jg-crop-hint`、`.jg-crop-stage`（**`#jgCropImg`**，L83；`.jg-crop-grid`）、`.jg-crop-tools`（`.jg-mini-btn` ±、`.jg-wake` **`#jgCropWake`** 带 data-min/data-max（L90）> `.jg-wake-track > .jg-wake-bar ×22 + .jg-wake-handle`、重置）、`.jg-dialog-actions`

---

## ② 交互功能清单

**AccountPanel**
- 模式切换 `SetMode`：SMAPI 不可用时即使被键盘/脚本触发也 toast 拦截；busy/运行中禁用两颗 pill。
- 主按钮/✕ 共用 `OnButtonClick` 三态分流：`_launching` → `CancelLaunch`（中断等待 + 20s 看门狗清场迟到拉起的进程）；`_isRunning` → 关闭确认弹窗；否则 `Launch()`。
- `Launch`：先翻「启动中…」并 `popAnimate` → 点启动时重探本地版本 → 后台线程启动（避免白屏十几秒）→ SMAPI 成功自动跳 `/logs` → `WaitForRunningAsync`（45s 超时，Steam 模式剩 20s 时提示）→ 成功后里程碑赞助检查。
- `KillGame`：Kill 后 `KillAgainAndExplain` 复查被 WerFault 扣住的进程，toast 报出卡住者。
- 闸门弹窗（存档版本不匹配/云同步中断）：整段显示 +「仍然启动」直接重走 Launch。
- 赞助弹窗：三屏 stepper（文案 → 收款码 → 忘记备注）；换屏先 `sponsorMeasure` 量高度再换屏号，离场层 700ms 后摘除；微信/支付宝 tab 切换靠 `_qrTick++` 重挂元素播动画；「已支持」只记时间不改弹窗频率；爱发电走 `MainWindow.OpenExternalUrl`（系统浏览器）。
- 后台循环：进程轮询 1.5s；`ConfigService.Saved` 80ms 合并突发重探版本；`PageRefresh("version")` 重探；启动后 200ms 与每小时各一次赞助检查。

**TaskDock**
- 左键 `Go`：已在 `/tasks` → `junigridJs.goBack`，否则导航去任务中心。
- 右键 `HideFromMenu`：仅无活动任务时落盘 `ShowTaskDock=false`（运行中右键故意无效）。
- `Center.OnChanged` → Refresh（窗口不可见时跳过重绘）；单任务失败红 toast（成功不叠）；`ConfigService.Saved` 即时显隐。
- 胶囊 ↔ 圆 morph：`_done` 状态翻转时调 `taskDockMorph`（首渲染瞬时置态不播动画）。

**SelfUpdateButton**
- 首渲染 1s 后静默检查（整段裹 catch，失败保持隐藏）。
- 点击状态机：未下载 → 断点续传下载（圆环同步进度）；已缓存 → 直接弹安装向导；下载中点击不响应；失败/校验不通过 → 对应文案重试；缓存存在但无官方凭据（unverified）→ 停住等第二次点击。
- `LaunchInstallerAndExit`：分离式 PowerShell 等本进程退出后启动安装器；本进程 500ms 后 Shutdown，3.5s 看门狗 `Environment.Exit(0)` 强释文件锁。

**WelcomeGuide**
- 出现即 `MarkShown()`（在任何 await 之前）；`StartupOverlayGate.DeclareWelcome/WelcomeFinished` 与赞助提示互斥排队；延迟 900ms 避开 splash。
- 步骤条只能回跳已到达的步骤（`n <= _reached` 才可点）。
- 步骤 1：游戏目录输入框可手填（回车/失焦校验「目录里有 Stardew Valley.exe」，无效标红 + toast 且不覆盖旧配置）；「浏览」是唯一选择入口；空白时静默自动检测（用户填过不覆盖）；落库后 `PageRefresh.Request("version")`。缓存目录失焦/回车才迁移；`_migrating` 期间禁用输入框与浏览按钮；清空 = 回默认位置。
- 步骤 2：点群号复制（WPF 剪贴板优先，失败回退 `junigridJs.copyText`）。
- 步骤 3：`BindStepFx` 每次换步重新绑定跑马灯（`@key=_step` 重建 DOM）。
- 第 1 步「下一步」拦无效目录。

**SaveManagerDialog**
- `Open` false→true 跳变（`OnParametersSet` 捕捉）才扫描；扫描+头像合成+版本读取全在后台线程。
- 导入（zip/rar/7z OpenFileDialog）、刷新、导出（SaveFileDialog zip）、定位（explorer 打开目录）；`_busy` 期间禁相关按钮；结果走 `.jg-saves-msg`（ok/err）。
- 「当前版本打不开」警示：存档版本 > 当前游戏版本时显示（存档单向升级）。

**GameVersionDialog**
- 打开时后台 `LoadAsync` + 订阅 `Center.OnChanged`；关闭时退订 + 停目录监听。
- 锁定 chip `ToggleLock`：改 appmanifest 防 Steam 覆盖。
- 版本行点击七重拦截：游戏运行中 / `_busy` / `IsApplyInProgress` / 缺 Manifest / 已是当前 / 该版还在下载或排队 / 半截包（`Complete=false`）→ 有完整缓存包才 `ApplyStagedAsync`。
- `ApplyStagedAsync` 成功链：非最新官方版自动上锁 → 写 `LastHistorical{Manifest,Label,InternalVersion}` → `ModsIndexStore.SyncIfVersionChanged` 账本同步 → 读 `LastApplyWarning`（③失败不抛异常）→ `PageRefresh.Request("mods"/"version")` → `OnVersionChanged`。
- 行内「下载」= 只进缓存抽屉 `applyToGame:false`，绝不碰游戏目录；无授权时直接转开 Steam 面板。
- swipe 删除面板（JS 驱动）→ `AskDelete` 记目标 → 同级确认弹窗 → `DoDeleteStaged`（硬删不进回收站）。
- 导入本地包：有版本下载/排队任务时拒绝（防半成品混进抽屉）。
- Steam 面板：`OpenSteamPanel`（运行中拒绝，默认选第一个无缓存版本）→ `SelectSteamVersion`（量目录基线）→ `CopyAndOpenConsole`（复制命令+开 Steam 控制台+启动目录体积与控制台日志双监听）→ 写完自动导入；手动导入前 2.5s 双量体积防半截包。
- FLIP 入退场：`flipModal("jgVerCard", …)`，关闭先播收回动画 `Delay(320)` 再 `OnClose`。

**CategoryIconPicker**
- `SwitchTab`：记动画方向 → 清搜索 → 重置分页 → item 页签当场 `EnsureItems` 后台解析 → `_scrollBound=false`（网格元素被换，滚动监听要重挂）。
- 搜索过滤（portrait 按名字/spec，item 按名字）。
- 物品懒加载：`iconGridInfinite` 挂滚动监听 → `[JSInvokable] LoadMoreIcons` 每批 140。
- 选图标 → `OnPick(spec, KeepOpen:false)`。
- 自定义流：`iconPickFile` 选图 → 裁剪层（拖动定位、滚轮/滑块缩放）→ `iconCropSave` → `[JSInvokable] SaveCustomIcon` 存盘 → 自动切到 custom 页签 + `KeepOpen:true`。
- 删自制图标：正被当前分类用着 → 先 `OnCleared` 让页面清回默认再删文件。

---

## ③ junigridJs.* interop 调用汇总

| 组件 | 调用（参数要点） | 位置 |
|---|---|---|
| AccountPanel | `tiltPerspective("#launch-btn")`（光标透视倾斜） | L278 |
| | `popAnimate("#launch-btn")`（点击弹跳） | L391 |
| | `sponsorMorph()`（换屏高度弹簧） | L292 |
| | `sponsorMeasure()`（换屏前量高） | L660 |
| | `toast(text, "ok"/"err")` | L375/719/798 |
| TaskDock | `taskDockTilt(".jg-taskdock")`（只绑一次） | L60 |
| | `makeTaskDockDraggable(".jg-taskdock")`（每次渲染补绑） | L63 |
| | `taskDockMorph(sel, done, animate)`（胶囊↔圆） | L74/80 |
| | `goBack()`、`toast` | L125/115 |
| SelfUpdateButton | `updTipInit(wrap, bubble)`（气泡显隐，JS 侧防重绑） | L96 |
| WelcomeGuide | `welcomeMount()`（挂载/量 glider/写高度） | L290 |
| | `welcomeStep(dir)`（换步动画 ±1） | L297 |
| | `initLogoLoop(".jg-wg-author .jg-logoloop")`（跑马灯，每步重绑） | L309 |
| | `copyText(text)` → bool（剪贴板兜底）、`toast` | L572 等 |
| SaveManagerDialog | **无任何 interop**（连 IJSRuntime 都未注入） | — |
| GameVersionDialog | `flipModal("jgVerCard", bool)`（FLIP 入退场，锚点=首页版本卡 id） | L326/1077 |
| | `swipeRowsInit(".jg-ver-vlist")`（swipe 删除面板） | L330 |
| | `toast(text, kind)`（十余处拦截/结果反馈） | 全文 |
| CategoryIconPicker | `iconGridInfinite(dotnetRef)` → bool（懒加载监听，切页签重挂） | L189 |
| | `iconMount()`（glider 落位） | L196 |
| | `iconTabSwitch(dir)`（高度补间） | L202 |
| | `iconCropMount()` → bool（裁剪层挂载，false=图读不出） | L210 |
| | `iconPickFile()` → string?（选图，null=取消） | L375 |
| | `iconCropZoomBy(factor)` / `iconCropReset()` / `iconCropClose()` | L386-398 |
| | `iconCropSave(dotnetRef)` → bool（导出裁剪） | L409 |
| | `toast` | — |
| [JSInvokable] 回调 | `CategoryIconPicker.LoadMoreIcons()`（滚到底加一批）、`SaveCustomIcon(dataUrl, name)` → string?（存盘并选中） | L359/417 |

`toast` 约定：`junigridJs.toast(text)` 信息、`(text, "ok")` 成功、`(text, "err")` 错误（红底白字）。

---

## ④ 改 UI 易踩坏的行为约束

### 全局
1. 对话框固定三层模式：遮罩 `@onclick=关闭` + 内层容器 `@onclick:stopPropagation`——动任一层都要保住 stopPropagation，否则点内容=点遮罩。
2. 提示有两套并存：`data-tip`（全局 `.jg-cursor-tip` 鼠标跟随胶囊）与原生 `title`（jg-ver-mini、icon-del 等仍在用）。新增提示优先 `data-tip`（TaskDock 注释明确原生 title 灰底方角、固定延迟 1s，与界面不搭）。
3. 后台线程回调必须 `InvokeAsync` 回渲染线程（存档扫描、图标解析都是这个模式）；事件订阅在 Dispose 里成对退订。

### AccountPanel
4. **`#launch-btn` id 不能改**：`tiltPerspective`/`popAnimate` 按选择器找它。
5. SMAPI pill 用 `aria-disabled` 而非真 `disabled`（真 disabled 浏览器不派发鼠标事件，data-tip 气泡弹不出来）；置灰态类是 `unavail`。
6. 闸门弹窗必须整段显示（`white-space:pre-line` + `max-height:52vh`）——压成 toast 会被 60 字截断，切掉「仍然启动」出口。
7. 赞助弹窗换屏时序是链式的：`--leaving` 离场层（700ms 后摘）→ 新屏 `--waiting` 隐身 → `sponsorMorph` 高度弹簧 → 入场动画带 165ms 延迟（"框够高了内容才浮现"）。改这些 CSS 时序会出现「矮框里看到被切的按钮」。
8. 二维码切换动画依赖 `@key=_qrTick` 重挂元素 + `data-dir` 方向类；`.jg-qr-anim` 类只在 `_qrTick>0` 时挂。
9. 配置写入必须走 `SaveCfg`（在 `Cfg.Current` 最新对象上改）——直接改 `_cfg` 再整份 Save 会回滚别的写入方刚落盘的字段。
10. 赞助/确认弹窗挂在常驻布局上：SMAPI 启动成功会 `NavigateTo("/logs")`，弹窗不能挪进会随导航卸载的页面组件。

### TaskDock
11. 显隐条件、`running`/`done` 类、fill 的 inline width% 是 morph 与进度样式的全部状态源，别改成静态类。
12. `Refresh` 里 `WindowVisible` 跳过不能删：窗口最小化时 StateHasChanged 实测挂 150 秒（WebView2 已 Collapsed）。
13. `makeTaskDockDraggable` 每次渲染后补绑（元素随显隐切换被重建）；「拖超 5px 吞掉本次点击」逻辑在 JS 侧，改按钮标记时留意。
14. 悬浮窗是 `<button>`：右键 `@oncontextmenu:preventDefault` 必须保留，否则弹出浏览器菜单。

### SelfUpdateButton
15. 外层 `@if (_selfUpdate is not null)` 不能拆到内部元素：无更新时完全不渲染是产品要求。
16. SVG 环/盘/箭头在同一 24×24 viewBox 坐标系（r=10.5）；改半径/尺寸必须同步 `RingCircumference = 2π·10.5` 与 `RingOffset` 公式，否则进度弧错位。
17. `.jg-upd-tip` 的显隐完全归 `updTipInit` JS 管（`__updTipBound` 防重绑、wrap 重建自动补绑）；Blazor 只负责换文案分支——别在 CSS 里另做 hover 显隐。
18. 点击「已缓存」直接弹安装向导并退出应用是定稿行为（v1.0.14 分离式启动修竞态），别改回本进程直接拉起安装器。

### WelcomeGuide
19. `MarkShown()` 必须先于任何 await（"先记档再显示"）——挪后会导致崩溃/秒关后再次弹，违反「只弹一次」硬要求。
20. 引导与赞助提示的互斥靠 `StartupOverlayGate`（`DeclareWelcome` / `WelcomeFinished`，Dispose 里也要放行）——改出现时机时保持这条链。
21. glider 落点、`.jg-wg-view` 高度都是 JS 量出来写在 style 上的，不要在 CSS 里固定高度/定位。
22. `@key="_step"` 每次换步重建整个 pane → `initLogoLoop` 每步都要重绑（选择器 `.jg-wg-author .jg-logoloop`）；改第 3 步结构时保住这个选择器。
23. 游戏目录的校验尺子是「目录里有 Stardew Valley.exe」，与设置页同一把；`data-invalid` 标红 + Next 拦截是成对的。
24. 缓存目录迁移只在失焦/回车触发；`_migrating` 时禁用输入框与浏览按钮是防「两个迁移打架」，别删 disabled 绑定。

### SaveManagerDialog
25. 骨架行与真实行同构同高（共用 `.jg-save-row` 及内部结构）——改行内布局必须两处同步，否则首次打开弹窗「从一条缝撑开」。
26. `.jg-save-x` 的 `data-modal-close` 属性挂全局关闭机制，别只看 @onclick。
27. `Open` 是父组件控制的受控参数，扫描只在 false→true 跳变时发生——不要加自己的可见性状态。

### GameVersionDialog
28. 版本行 `@key="{ManifestId}|{DisplayName}"` 不能去：GSAP 给行写 inline transform，无 key 重排（下载完置顶）时上一行的位移会串到另一行。
29. **删除确认弹窗必须与版本弹窗同级渲染**（不能挪进 `.jg-ver-modal` 内部）：主遮罩带 `@onclick=Close`，嵌套后点空白会连版本弹窗一起关；现在两道 `@onclick:stopPropagation` 都要保留。
30. `.swipe-row__rail`（藏在 surface 下）与 `swipeRowsInit(".jg-ver-vlist")` 是配套的 JS 滑出结构——改 rail/surface 层级或类名会让删除面板失效。
31. FLIP 入退场依赖首页 `#jgVerCard` id 与关闭时 `Delay(320)` 等收回动画——改关闭逻辑别把延迟删了（会看到弹窗凭空消失）。
32. 行按钮的 disabled 矩阵（`SwitchBlocked` / `IsDownloading` / `IsInstalled` / 半截包拦截）是防闪退的硬闸：半截包进档在 NPC 构造处空引用闪退（有 WER 实录），改 UI 时别放宽。
33. 「下载」按钮语义 = 只进缓存抽屉不碰游戏目录（旧行为是点一下就覆盖游戏目录，明确不要回退）；切换成功后的连锁（锁版本判断、LastHistorical 三件套、账本同步、`PageRefresh.Request("mods"/"version")`、`OnVersionChanged`）不属于纯 UI，别在重构 markup 时误删调用点。

### CategoryIconPicker
34. `.jg-icon-del` 是「永远渲染 + CSS 按 `data-custom=0` 隐藏」——不要改回 `@if(IsCustom)` 条件渲染（实测 RenderFragment 模板里那段条件块根本不渲染，× 消失，注释 2026-11-12 记录了这个坑）。
35. `.jg-icon-body` 是 `iconTabSwitch` 高度补间的作用对象；`.jg-icon-glider` 由 JS 贴当前项定位——改 tab 结构保住这两个元素。
36. 切页签会换掉 `.jg-icon-grid` 元素 → `_scrollBound=false` 触发重挂 `iconGridInfinite`；改网格容器类名/层级会让物品懒加载失效。
37. `#jgCropImg`、`#jgCropWake` id 与 `.jg-wake` 的 `data-min/data-max` 被 JS 直接引用；改裁剪层标记先查 `junigrid.iconCrop*` 的选择器。
38. `OnPick(spec, KeepOpen)` 契约：`KeepOpen=true` 时页面不关弹窗（刚上传的图要留在列表里给人看）——改「选中即关」逻辑时区分两条路径。
39. 组件实例跨开关复用（`@if` 只控制渲染），打开时的状态重置在 `OnParametersSet` 的 false→true 跳变里——新加字段记得同步重置。

---

## 待证项 / 边界
- CSS 实际定义（shell.css / mods.css 等）未读：类名清单以 .razor 标记为准，具体样式规则（如 `.jg-mode-pills.smapi` 分支、`.jg-icon-del` 的 data-custom 隐藏规则）需到 wwwroot 的 CSS 里核对后再动。
- `junigridJs.*` 的 JS 侧实现（welcome.js、taskDock 相关函数签名）未逐个打开核对，表中参数以 C# 调用点为准。
