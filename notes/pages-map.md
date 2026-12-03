# JuniGrid 页面功能 + UI 结构地图（Packs / Settings / Tasks / Logs / Home）

> 用途：改 CSS / 标记前对照，避免破坏行为。依据：通读 5 个 .razor + 关键 JS（junigrid.core/ui/packs/guard/switch/widgets/detail/portraits）。
> 注：任务里 @ 提到的 RTK.md 在仓库中不存在，已跳过。原定路径 .zwork/notes/ 受运行时保护不可写，改存 docs/。行号均来自本次实际读取。

---

## 0. 跨页面通用约定（先读这节）

| 约定 | 结构 | 说明 |
|---|---|---|
| 页面根 | `.jg-page`（Logs 另加 `-wide`） | 全页容器 |
| 弹窗 | `.jg-modal-overlay` > `.jg-modal` | 遮罩点击关闭，内容 `@onclick:stopPropagation`；ESC/遮罩关闭依赖按钮上的 `data-modal-close` |
| 下拉三件套 | `.jg-sort-dd(.open)` + `.jg-sort-trigger` + `.jg-sort-menu`（+ `.jg-sort-arrow`） | Blazor 状态管 `.open`，GSAP 只管动画过程（稳态归 CSS） |
| 下拉外点遮罩 | `.jg-dd-overlay(.open)` + `data-dd="同名"` | **常驻 DOM + class 翻转**。项目明确记过教训：改回 `@if` 条件渲染会慢一拍、漏掉外点关闭（Packs 对象弹窗处注释） |
| `.jg-nexus-scope` 作用域 | 该作用域内 `.jg-sort-menu` 被剥成透明外壳，动画/滚动只作用在 `.jg-sort-menu-in` 视觉内层 | 证据：junigrid.core.js:66,92；junigrid.ui.js:120,162-164；Packs.razor 版本下拉注释「不套这一层就是个没有底的菜单」 |
| 胶囊提示 | `data-tip` 属性 → 全局委托 | hover 跟随鼠标；空属性值会弹空气泡（Home 热力图月份标签处注释） |
| 问号气泡 | `.jg-help-tip` > `.jg-help-tip-btn` + `.jg-help-tip-bubble`，方向变体 `--down/--right/--danger` | |
| toast | `junigridJs.toast(text, kind)`，kind=`ok`/`err` | 显示元素各页自带（如 Packs `.jg-pt-toast`） |
| 开关 | `.jg-switch-row(.on/.disabled)` > `.jg-switch` > `.jg-switch-knob` | squish 弹性由 `junigridJs.squishSwitchInit` 测量（junigrid.switch.js:179） |
| 骨架屏 | `.jg-shimmer` + 形状类 | 形状类：`jg-shimmer-line`（Home 统计卡）、`jg-pk-skeleton-card`（Packs）、`jg-pk-cover-wait`、`jg-pk-lb-wait` |
| 按钮族 | `.jg-pill-dark`（主）/ `.jg-pill-ghost` / `.jg-pill-danger` / `.jg-path-btn(.primary)` / `.jg-mini-btn(.danger-outline)` / `.jg-rowbtn` | |

---

## 1. Packs.razor（`/packs` 内容包页）

**用途**：管理直接覆盖游戏本体 Content 的内容包（无需 SMAPI）。两种视图：「按包」整包总开关；「按对象」把可替换对象（NPC/马/房屋等）排成网格逐对象选版本。含孤儿覆盖警示、与留底不一致（strays）标注区。

### UI 区域 → 关键类名
- 根：`.jg-page.jg-nexus-scope.jg-packs-page`（**带 nexus-scope，见 §0**）
- 头部 `.jg-packs-head`：h1 + `.jg-help-tip--down`；统计小字；动作区 `.jg-pt-actions`（孤儿覆盖 `.jg-pill-ghost`、全部还原按钮，图标 `.jg-pt-act-ico`）
- 骨架屏：`.jg-pt-grid.jg-pk-grid` 内 12× `.jg-shimmer.jg-pk-skeleton-card`（`_initialLoading` 闸门，与空态互斥）
- 工具行 `.jg-mods-toolbar`：分段 `.jg-pk-seg`/`.jg-pk-seg-btn(.active)`（按包/按对象）；分类 chips `.jg-chips`/`.jg-chip(.active)`；搜索 `.jg-search-x(.open)`/`.jg-search-btn`/`.jg-search-field`/`.jg-search-input`/`.jg-search-clear`
- 分区：`section.jg-home-sec` + `.jg-home-sec-head`/`.jg-home-sec-title`
- 按对象网格：`.jg-pt-grid.jg-pk-grid` > `.jg-pt-slot` > `button.jg-pt-card.jg-pk-card[data-tip]` > `.jg-pt-tilt` > `.jg-pk-cover`（img / 字体回落 `.jg-pk-cover-font`-`-a`/`-b` / 加载 `.jg-shimmer.jg-pk-cover-wait`）+ `.jg-pt-name` + `.jg-pk-sub(.on/.drift)`
- 按包网格：`.jg-browse2` 内 `NexusModCard`（三点菜单 `ShowMenu/MenuOpen/OnMenu*`）
- 对象弹窗：`.jg-modal.jg-pk-tmodal`：`.jg-pk-tmodal-sub`（当前包链接 `.jg-pk-curlink[data-tip]`）；形象 chips `.jg-chips.jg-pk-variant-chips`；手势提示 `.jg-pk-gesture-hint`；版本列表 `.jg-pk-verlist` > `button.jg-pk-ver(.active/.pressing)`（`.jg-pk-ver-thumbs`/`.jg-pk-ver-thumb(.tall/.miss)`/`.jg-pk-ver-meta`/`-name`/`-sub`/`-off`；徽标 `.jg-pk-ver-on(--drift)`/`.jg-pk-ver-off(--ok)`）+ 行尾配色下拉 `.jg-sort-dd.jg-pk-vardd(.open)`（**两层** `.jg-sort-menu` > `.jg-sort-menu-in`）
- 大图弹层：`.jg-modal-overlay.jg-pk-lb-overlay` > `.jg-pk-lb`：`.jg-pk-lb-head/-title/-sub/-close`；`.jg-pk-lb-body` > `.jg-pk-lb-canvas` > **`.jg-pk-lb-inner`**（JS 写 zoom，必须在 razor 标记里）> `figure.jg-pk-lb-fig` > `.jg-pk-lb-frame`（img / `.jg-shimmer.jg-pk-lb-wait`）；`.jg-pk-lb-actions`
- 包详情弹窗：`.jg-modal.jg-pk-dmodal`（max-width:600px）：`.jg-pk-dmodal-head` + `.jg-pk-dmodal-folder`；分类 chip `.jg-modcard2-cat-chip`；行结构同版本行 + 配色 chips `.jg-chips.jg-pk-color-chips`；跳过行 `.jg-pk-ver--skip`/`.jg-pk-ver-thumb--skip`；尺寸备注行 `.jg-pk-ver--rz`/`.jg-pk-ver-thumb--rz`
- 其它：卡片菜单遮罩 `.jg-dd-overlay[data-dd=pkcard]`；删除确认 `.jg-modal`（`.jg-pill-danger`）；toast `.jg-pt-toast`；空状态 `.jg-pk-empty`：`svg.jg-pk-empty-art`（viewBox 220×180，v1.6.14 调过）+ `.jg-pk-empty-title` + `.jg-pk-empty-note`

### 交互清单
视图切换 `SetView`；分类 `SetCat`/`SetTCat`；搜索 `ToggleSearch`/`ClearSearchAndClose`（`searchToggle`）；对象卡点击 `OpenTarget`；**长按手势**：`PressStart/PressEnd/PressCancel`（`_pressKey` → `.pressing` class；`@onpointerdown/up/leave/cancel` + `@oncontextmenu:preventDefault`；对象弹窗单击=当前形象、长按=全部形象）；配色下拉 `ToggleVarDd`/`PickFromVarDd`；lightbox `OpenTargetLightbox`/`OpenPackItemLightbox`/`OpenSkipLightbox`；包卡三点菜单 `ToggleCardMenu`（打开的卡靠 CSS `:has` 抬到遮罩之上）；包详情 `TogglePack`/`OpenPackFolder`/`PickColor`；删除确认流 `_pendingDeletePack`；`OnRevertAll`；ESC 关闭（`packsEsc` + DotNetRef）。

### junigridJs.* 调用
`packsEsc`（Packs.razor:976,1015）、`ptMagnetic`（:1011，文档级委托的卡片磁吸，只注册一次）、`chipsDrag`（:1013，chips 行溢出时横向拖动，拖过阈值掐掉那次点击）、`fitPkVar`（:1022，版本下拉按最近 `.jg-modal` 量矩形、放不下翻到上方）、`pkZoomInit`（:1027，lightbox 滚轮缩放 Z 1–8）、`searchToggle`（:1239,1246）、`toast`。

---

## 2. Settings.razor（`/settings`）

**用途**：账号（Steam/Nexus）、Steam 下载授权（账密+扫码+Guard 验证码）、语言、颜色主题、游戏目录/启动项/版本锁定、Nexus 安装开关、内容过滤、任务悬浮窗、内存管理、缓存与存储、关于（含赞助）。

### UI 区域（`.jg-page` 下一排 `.jg-card`）→ 关键类名
- 账号卡：头像 img + `.jg-auth-badge` / `.jg-premium-badge`；`.jg-nexus-login-btn`/`.jg-nexus-logout-btn`
- Steam 登录弹窗 `.jg-modal.jg-steam-login`（**遮罩带 `data-backdrop-keep`，点遮罩不关窗**）：`.jg-steam-cols` > `.jg-steam-col`/`-title`；`.jg-steam-label`；输入 `.jg-ver-input`；`.jg-steam-actions`/`.jg-steam-submit`/`.jg-steam-submit-busy`/`.jg-login-spinner`；二维码 `.jg-qr-stage(.vector/.fail)`（`.veil`/`.hub`/`.ring`、`.jg-qr-refresh`、`img.qr`）；`.jg-qr-hint`、`.jg-qr-err.jg-steam-err`；footer `.jg-steam-footer`
- Steam Guard 弹窗 `.jg-modal.jg-guard-modal`（`data-backdrop-keep`）：**`#jg-guard-slots`**（类 `.gs`）> `.gs-row`：隐形 `input.gs-input`（autocomplete=one-time-code）+ 5×`.gs-slot`（`.gs-fill`/`.gs-digit`）+ `.gs-caret`(`-line`) + `.gs-wash`；`.jg-guard-sub`/`-err`/`-busy`/`-cancel`；手机确认弹窗含 `.jg-mobile-wait`
- 语言卡：`.jg-sort-dd.jg-lang-dd[data-dd=lang]` + `.jg-dd-overlay[data-dd=lang]`
- 颜色主题卡：`.jg-accent-grid` > `button.jg-accent-card(.cur)[data-key]` > `.jg-accent-mock[style --mock-accent]`（`.jg-mock-bar`/`.jg-mock-dot(.on)`/`.jg-mock-panel`）+ `.jg-accent-name`
- 游戏目录卡：`.jg-ver-input`、`.jg-path-btn(.primary)`；启动项行 + `.jg-help-tip`；版本锁定 `.jg-switch-row(.on)`
- Nexus 安装卡 / 内容过滤卡 / 任务管理卡：`.jg-switch-row(.on/.disabled)`（自动安装更新非 Premium 带 `.disabled`）
- 内存管理卡：`.jg-mem-line`；`.jg-kv-grid` > `.jg-kv`(`.k`/`.v`/`.jg-kv-sub`)；两个 `.jg-switch-row` + 各自 `.jg-slider-panel`（**初始隐藏由 Blazor inline `style="display:none"` 决定，不依赖 JS 时序**）> `.jg-slider-row`/`.jg-slider-label` + `.e-slider[data-min][data-max][data-step][data-suffix]`（`.es-track-wrap`/`.es-track`/`.es-fill`/`.es-value`）
- 缓存与存储卡：`.jg-store-row` > `.jg-store-main`/`.jg-store-name`/`.jg-store-path`/`.jg-store-size`/`.jg-store-tag`/`.jg-store-warn` + `.jg-mini-btn`；版本缓存手风琴：`button.jg-acc-head[aria-expanded][aria-controls]` + `svg.jg-acc-chev` + **`#jg-vercache-panel`** `.jg-acc-panel(.open)` > `.jg-acc-inner` > `.jg-acc-item`(`-name`/`-size`)；`.jg-note`
- 关于卡：`.jg-card.jg-cursor-grid`；`.jg-about`/`-main`/`-leftcol`/`-top`/`-id`/`-title-row`/`-title-side`/`-desc`/`-vline`；像素字 `.jg-pixel-title`/`.jg-pixel-name`；`.jg-shiny`；`.jg-author-row`/`.jg-author-avatar`；QQ 区 `.jg-qqblock`(`-head`/`-list`) + `.jg-qqchip[data-copy][data-copy-label]`；`<SocialLoop/>`；赞助 `.jg-sponsor`(`-title`/`-sub`/`-tabs`/`-tab(.active)`/`-qr`/`-note`/`-forgot`)
- 其它弹窗：更改缓存目录确认、清理确认（`.jg-path-btn(.primary)` + `data-modal-close`）；忘记备注 `.jg-dlg-overlay` > `.jg-sponsor-panel`(`-heading--center`/`-qr-shell`/`-qr-img`/`-actions--center`/`.jg-sponsor-btn.solid`)

### 交互清单
语言下拉 `ToggleLang/CloseLang/PickLang`（持久化 + `Loc.OnChanged` 就地重渲染）；主题点击 `SetAccent`（**时序：`StateHasChanged()` → `Task.Delay(16)` → `applyAccentWave(key, hex, x, y)`**，先让选中描边落位再拍旧画面快照，顺序错了波形铺完会跳；JS 不支持 View Transitions 时退化为瞬间切换）；Steam 授权 QR/账密两路互斥（`_ddQrOpen` 流程，会话闸、代计数 `_ddOpenGen/_ddRunGen`）；Guard 槽位输满自动提交（判错红染倒序退场 `guardSlotsError`、判对 `guardSlotsSuccess`）；内存滑杆 `elasticInit`（回调 `_sliderCb`）；手风琴 `ToggleVerCache`；滑杆面板 `collapseToggle`；各开关 Toggle 系列；缓存清理/迁移确认流；QQ 号点击复制（data-copy）。

### junigridJs.* 调用
`dropdownToggle`(.jg-lang-dd, :722,728,733)、`applyAccentWave`(:770)、`guardSlotsError`(:1159)、`guardSlotsSuccess`(:1245)、`collapseToggle`(:1528)、`accordionToggle`(#jg-vercache-panel, :1619)、`initGsapFx`/`initPixelHover`/`initCursorGrid`(.jg-cursor-grid)/`initLogoLoop`(.jg-logoloop)/`squishSwitchInit`（:1899-1903，关于卡+开关初始化）、`elasticInit`×2（:1908-1909）、`guardSlotsInit`(#jg-guard-slots, :1920)、`guardSlotsDestroy`(:1925)、`toast`（大量）。

---

## 3. Tasks.razor（`/tasks` 任务中心）

**用途**：下载/安装/解压任务中心。左侧汇总+批量操作，右侧筛选+任务卡列表（含下载信息时间线下拉）。

### UI 区域 → 关键类名
- 根 `.jg-page.jg-tasks-page` > `.jg-tasks-inner`（flex）
- 左栏 `aside.jg-tasks-side`（flex:0 0 200px）：返回按钮 `.jg-tasks-back[data-tip]`；总进度/速度/剩余；批量按钮 `.jg-tasks-clear[data-tip]`（全部继续/暂停/删除）
- 右侧 `section`：筛选 `.jg-tfilters` > `button.jg-tfilter(.active)`（all/running/done/failed）
- 任务卡 `.jg-card[@key=t.Id]`：行按钮 `.jg-rowbtn`（⏸ ▶ ↻ / 解压 svg / ×）；触发按钮 `.jg-taskdrop-trigger` + **`svg#jgArr-{guid:N}`**；进度条：容器 inline（`var(--jg-track)`），内为不定条 `.jg-taskbar-indet` 或实心条（failed 色 `#e11d48`，其余 `var(--jg-ink)`）
- 时间线下拉：**`.jg-taskdrop-menu(.open)#jgDrop-{guid:N}`** > `.jg-tl` > `.jg-tl-row[data-status=running|error|final|done][style --c:颜色]` > `.jg-tl-icon`（运行中=`.jg-pxgrid` 9 块，`i.center` + `i[style --i:环序]`，环序数组 `{0,1,2,5,8,7,6,3}`；完成/失败=`.jg-tl-mark`/`.jg-tl-check`）+ `.jg-tl-text`；步骤连接线 `.jg-tl-connector`；空态 `.jg-tl-empty`
- 确认弹窗：`.jg-tasks-confirm-mask` > `.jg-tasks-confirm`（**不是** `.jg-modal-overlay/.jg-modal` 体系）；按钮 `.jg-tasks-cancel`/`.jg-tasks-clear`
- 空态 `.jg-note`

### 交互清单
筛选 `SetFilter`；行级 ⏸/▶/↻/手动解压/×（`Pause/Resume/Retry/ManualExtract/Remove`；重试带 `NexusId` 原地重发 `RedispatchAsync`）；下拉 `ToggleDrop`（`_openDrops` HashSet + `.open` class 双轨稳态）；全部继续/暂停/删除（确认弹窗 `_confirmClear`）；返回 = `goBack`（history.back）；走秒器（1s Timer，有 running 才重绘；350ms 通知节流；最小化时不重绘、还原补画）。

### junigridJs.* 调用
`taskDrop`(#jgDrop-…, #jgArr-…, Tasks.razor:420，GSAP 弹簧高度)、`taskTimelineWatch`(:366，观察「像素方块→对勾」切换并播形变动画，每个展开面板挂一次)、`goBack`(:720)、`toast`。

### 行为约束
- **id 是 JS 选择器**：`jgDrop-{Guid:N}` / `jgArr-{Guid:N}` 格式不能改。
- 面板渲染条件与触发按钮一致（`log.Count > 0`），否则 JS 因 `#jgDrop-*` 不存在静默 return（v1.08.1 教训，注释在 markup）。
- 展开态靠 class（`_openDrops`）保住，重渲染不丢；动画结束 JS 清内联样式，稳态归 CSS。

---

## 4. Logs.razor（`/logs` SMAPI 日志）

**用途**：SMAPI 控制台镜像 + 命令桥输入。筛选分类、加载小结、崩溃报告入口。

### UI 区域 → 关键类名
- 根 `.jg-page.jg-page-wide`；头 `.jg-logs-head`
- 标题行 `.jg-logs-title`：h1 + **命令桥开关** `span.jg-squish-host.jg-logs-switch(.on)[role=switch][aria-checked][data-tip]`（内嵌 `.jg-switch`/`.jg-switch-knob`，与立绘页换肤开关同 markup）+ `.jg-help-tip--down`
- 筛选行 `.jg-filterrow`：下拉 `.jg-sort-dd#jgLogFilter[data-dd=logfilter]`（trigger + `.jg-sort-menu` > `.jg-sort-item(.active)`）；加载小结 `.jg-loadsum` > `.jg-loadsum-item`（变体 `.jg-loadsum-link`/`.bad`/`.jg-loadsum-warn`）；遮罩 `.jg-dd-overlay[data-dd=logfilter]`
- 动作区 `.jg-logs-actions`：`.jg-pill-dark`×3（打开日志/清空/复制全部）
- 主体 `.jg-card`（padding:0）：**`.jg-logview`**（滚动容器；空态 inline 样式；行 `div.jg-logline.{Cls}`，URL 段渲染成 `<a>`）；输入区 `.jg-loginput` > `.jg-cmdcaps`（`input` + `button.jg-cmdsend`）；页脚 `.jg-logfooter`
- 清空确认：`.jg-modal-overlay` > `.jg-modal`（取消 `.jg-pill-ghost[data-modal-close]` / 确定 `.jg-pill-dark`）

### 交互清单
筛选下拉 `ToggleFilterMenu/CloseFilter/SelectFilter`（all/err/skip/warn/upd/loaded）；小结条可点（崩溃→打开报告文件；跳过→切 skip 筛选；失败→切 err）；命令桥开关 `OnToggleBridge`（改动需重启游戏生效）；命令输入 `HandleCommandKey`（回车）→ `SubmitCommand`（桥未就绪只报原因，文字留框）；URL 点击 `OpenUrl`（`@onclick:preventDefault` + Process.Start，防 WebView 整页导航）；自动滚底（`_pendingScroll`/`_pendingScrollForce`，新行仅在用户位于底部附近时跟随，JS 判定）；250ms 防抖合并渲染。

### junigridJs.* 调用
`scrollToBottom`(".jg-logview", force, Logs.razor:295)、`dropdownToggle`(#jgLogFilter, :304,310,318)、`toast`（:370 等）。

### 行为约束
- 行颜色数组 `_classes` 由 `LogLineClassifier.ClassifyAll` **整页**算：无级别头的续行要沿用上一条头颜色，单行判定会把 WARN 多行正文后半截变白。
- 滚动容器选择器 `.jg-logview` 被 JS 引用，改名断滚底跟随。
- `.jg-squish-host` 开关依赖全局 `squishSwitchInit` 测量。

---

## 5. Home.razor（第 80 行以后：统计卡尾部、热力图、弹窗挂载）

**用途**：首页后半段 = 存档统计卡、游玩时长热力图（GitHub contributions 风格）、两个弹窗组件挂载。

### UI 区域 → 关键类名
- 统计卡（SMAPI/最近游玩/存档卡）：`.jg-card`（可点的加 `.jg-card-click`）> `.jg-stat-label`/`.jg-stat-num`/`.jg-stat-sub`；加载占位 `.jg-shimmer.jg-shimmer-line`（inline width/height）；副行 `.jg-ver-card-sub`/`.jg-ver-hint`；存档卡 `.jg-save-card`（警示 `.jg-save-card-when.warn`）
- **版本卡 `div#jgVerCard.jg-card.jg-card-click`**（Home.razor:51）
- 热力图卡 `.jg-card.jg-heat-card`：`.jg-heat-head`（`.jg-heat-title` + 年份下拉 `.jg-sort-dd.jg-dd-right.jg-heat-yeardd[data-dd=heatyear]` + `.jg-dd-overlay[data-dd=heatyear]`）；`.jg-heat-scroll` > `table.jg-heat-grid`（`th.jg-heat-wday`；`th.jg-heat-month` > `span[data-tip][data-month]`）；格子 `td` > `span.jg-heat-cell.l0–l4[.future][data-tip][data-m]`；`.jg-heat-foot` > `.jg-heat-legend`（`l0–l4` 色块 + data-tip 档位文案）
- 弹窗组件：`<GameVersionDialog Open OnClose OnVersionChanged/>`、`<SaveManagerDialog Open OnClose/>`

### 交互清单
版本卡 `OpenVersionMgr` / 存档卡 `OpenSaveMgr`（**两入口互斥**：打开一个先关另一个，防两层遮罩抢焦点）；年份下拉 `ToggleYearDd/CloseYearDd/PickYear`；热力图格子/月份标签/图例 hover（data-tip 全局委托）；`RebuildHeat`（PlayTime.OnChanged 实时刷新；列从 1/1 所在周的周日铺到 12/31）。

### junigridJs.* 调用
`dropdownToggle`(".jg-heat-yeardd", Home.razor:431,438)；（经 GameVersionDialog.razor:326,1077）**`flipModal("jgVerCard", open)`**。

### 行为约束（本页重点）
1. **FLIP 动画锚点**：`id="jgVerCard"` 是版本管理弹窗 FLIP 入场/退场的源矩形（junigrid.ui.js:778 `flipModal(srcId, open)`，源卡矩形 → `.jg-ver-modal`，spring 0.35/0.25）。删掉/改名该 id → 弹窗失去放大动画。GameVersionDialog.razor:320 注释「DOM 就绪后从 Home 版本卡（#jgVerCard）放大到弹窗」。
2. **热力图 data-* 契约**（junigrid.ui.js 据此工作）：月份标签 `data-month` + 格子 `data-m` → hover 月份时 JS 圈出整月描边；无月份的占位 `th` **必须不渲染这两个属性**（防属性存在选择器命中空值弹空气泡）；非本年溢出格不渲染任何元素（GitHub 同款留白）；`l0–l4` 等级类与 `HeatCell.Level` 阈值（0 / <1h / 1–2h / 2–4h / ≥4h）一一对应。
3. **月份标签绝对定位浮在列上方，不占表格列宽**（占宽会周期性撑宽月份列：小屏顶出横向滚动、大屏留大空隙）——改布局别把它塞回表格流。
4. 统计卡 shimmer 受 `_statsReady`/`_saveReady` 闸门控制：探测回来前不许按 0/「未安装」当最终值显示。

---

## 6. 改 UI 易踩坏的行为约束（汇总清单）

1. **FLIP 锚点 id**：`#jgVerCard`（Home:51 ↔ GameVersionDialog.razor:326,1077 → junigridJs.flipModal）。
2. **`.jg-nexus-scope` 作用域**（Packs 根节点）：其中 `.jg-sort-menu` 必须双层（外层透明壳 + `.jg-sort-menu-in` 视觉层），否则弹性动画没底、滚动层级错（junigrid.core.js:66,92；junigrid.ui.js:120,162）。
3. **骨架屏 shimmer**：`.jg-shimmer` 是动画本体，形状类（`jg-pk-skeleton-card` / `jg-shimmer-line` / `jg-pk-cover-wait` / `jg-pk-lb-wait`）不可拆开替换；Packs 骨架屏容器 `.jg-pt-grid.jg-pk-grid` 同时是正式网格的布局类。
4. **常驻 DOM + class 翻转**：`.jg-dd-overlay`、`.jg-taskdrop-menu` 等靠 `.open` class 稳态；改回 `@if` 条件渲染会漏一次「点外部关闭」（仓库注释明示的教训）。
5. **JS 委托契约属性**：`data-tip`（全局胶囊提示）、`data-dd`（遮罩配对）、`data-modal-close`（ESC/遮罩关窗按钮）、`data-backdrop-keep`（Settings 登录弹窗遮罩不关窗）、`data-copy`/`data-copy-label`（QQ 复制）、热力图 `data-month`/`data-m`、`.e-slider[data-min/max/step/suffix]`。
6. **JS 选择器参数类 id**：`jgDrop-{Guid:N}`、`jgArr-{Guid:N}`、`#jg-guard-slots`、`#jg-vercache-panel`、`#jgLogFilter` 都是 interop 的选择器实参，改名即断。
7. **Settings 主题切换时序**：先 `StateHasChanged` 让选中描边落位 → 等 16ms → `applyAccentWave` 拍旧画面快照；顺序反了波形铺完瞬间会跳。
8. **`.jg-slider-panel` 初始隐藏**由 Blazor inline style 决定（`display:none`），开合动画才归 JS；别改成 CSS 类控制初始态。
9. **`.jg-pk-lb-inner` 必须写在 razor 标记里**（JS 只往它写 zoom；JS 自建容器会让 Blazor 差分找不到子节点）。
10. **长按手势**：版本行/包图行的 `@onpointerdown/up/leave/cancel` 四件套 + `.pressing` class（`_pressKey`）+ `@oncontextmenu:preventDefault`；改标记时事件链丢一个手势就坏。
11. **版本行是 `<button>`，内部不能再嵌按钮**：缩略图点击、配色下拉都做在行外/行尾绝对定位 + `@onclick:stopPropagation`（Yomi 发型包下拉的教训注释在 markup）。
12. **Logs**：滚动容器 `.jg-logview`、行色整页算（`ClassifyAll`），拆行渲染/改名会破坏续行颜色与滚底跟随。
13. **热力图列宽**：月份标签绝对定位（见 §5.3）；`jg-heat-cell` 的 `.future` 与「不渲染」三分支不能合并。

## 7. junigridJs.* 调用总表（仅这 5 页 + 相关弹窗组件）

| 页面 | 函数 |
|---|---|
| Packs | `packsEsc` `ptMagnetic` `chipsDrag` `fitPkVar` `pkZoomInit` `searchToggle` `toast` |
| Settings | `dropdownToggle` `applyAccentWave` `guardSlotsInit/Destroy/Error/Success` `collapseToggle` `accordionToggle` `initGsapFx` `initPixelHover` `initCursorGrid` `initLogoLoop` `squishSwitchInit` `elasticInit` `toast` |
| Tasks | `taskDrop` `taskTimelineWatch` `goBack` `toast` |
| Logs | `scrollToBottom` `dropdownToggle` `toast` |
| Home | `dropdownToggle`；（GameVersionDialog）`flipModal` |
