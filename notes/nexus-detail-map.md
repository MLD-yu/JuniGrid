# Nexus 页 / Mod 详情页 / NexusModCard 结构地图

> 目的：改 CSS / 标记前先看清「哪里有行为挂在结构上」。所有行号基于当前快照（2026-11-28）。
> 三个文件：`JuniGrid/Components/Pages/Nexus.razor`（约 1751 行）、`JuniGrid/Components/Pages/ModDetail.razor`（约 2390 行）、`JuniGrid/Components/NexusModCard.razor`（65 行）。
> 证据等级：全部为当前仓库一手代码（Razor 标记 + `@code` 实现 + 代码内注释/事故记录）。

---

## 0. 总览

| 文件 | 路由 | 用途 |
|---|---|---|
| Nexus.razor | `/nexus`（:2） | N 网门户：官网风首页 / 搜索页 / 浏览页 三视图共用一个路由，内部用 `_viewMode` 切换；OAuth 登录入口；用户气泡 |
| ModDetail.razor | `/mod/{ModId:int}/{UniqueID?}`（:2） | 单个 mod 的详情 + 安装中心（版本选择、分类、04 Files、依赖/翻译/更新日志手风琴、Flip 封面放大） |
| NexusModCard.razor | 组件 | 列表卡片，Nexus 页三处网格共用；`ShowMenu` 模式供素材包页用（:3 注释：v1.09 从三处逐字相同 markup 收敛，行为不变） |

注入的服务：Nexus 页 `Cfg/NexusApi/OAuth/ModSvc/Game/Nav/JS/PageRefresh`（:4-11）；详情页 `Cfg/NexusApi/ModSvc/Installer/Game/Updater/JS/Nav`（:4-11）。两页都 `@implements IDisposable`。

---

## 1. Nexus.razor（`/nexus`）

### 1.1 UI 区域与关键 CSS 类

**页头两段式 flex**（:15-135，左 flex:1 logo+搜索岛 / 右 flex:1 登录态）：
- 左：`img.jg-nexus-logo`（点 → 开官网 nexusmods.com/stardewvalley）；搜索岛容器 `.jg-island-wrap`（:26），内含 `.jg-nexus-island#jgNexusIsland` > `button.jg-island-btn#jgNexusIslandBtn`（放大镜，点击由 JS 展开输入框，GSAP back.out）+ `.jg-island-field > input.jg-island-input#jgNexusIslandInput`（placeholder「搜mod名 / N网尾号」）+ `button.jg-island-clear`（✕，有输入时才渲染）。
- 搜索历史面板 `.jg-search-history`（:45-62）：head（`.jg-search-history-head` + 清空按钮 `.jg-search-history-clearall`）、行 `.jg-search-history-row`（`.jg-search-history-text` + `.jg-search-history-del`）。**挂在 `.jg-island-wrap` 层，不在 island 内**（:25 注释：island `overflow:hidden` 会裁掉面板）。显隐完全由 JS 的 `.history-open` class 驱动（:40-42 注释：JS focus() 触发的 focus 事件到不了 Blazor，`@onfocus` 永不触发）。
- 右·已登录：用户气泡 `.jg-user-tip#jgUserTip`（Clerk 风格）> `.jg-user-tip-btn#jgUserTipBtn`（头像 `img.jg-user-tip-avatar#jgUserTipAvatar` 或 `.jg-user-tip-fallback` 首字母）+ `.jg-user-tip-bubble#jgUserTipBubble`：head（`.jg-user-tip-ava-slot/#jgUserTipAvaLand` 头像落点、`.jg-user-tip-username`、`.jg-user-tip-plan` 内 `span.jg-premium-badge`/「免费账户」+ 会员重核按钮 `button.jg-plan-refresh(.busy)`）、`.jg-user-tip-joined`、menu（`.jg-user-tip-darkbtn`×2 查看主页/编辑简介 + `.jg-user-tip-logoutbtn` 退出）。
- 右·未登录：`button.jg-login-btn`（登录）。

**home 视图**（`_viewMode=="home"`，官网风三板块）：
- 板块容器统一 `.jg-home-sec.jg-home-sec-hero.jg-hero-cream`；板块头 `.jg-home-sec-head > .jg-home-sec-title + button.jg-viewall`（含 `ViewAllArrow` 内联 SVG 箭头，`fill=currentColor`）。
- 热门趋势（:140-211）：噪点层 `#jgTrendGrain.jg-trend-grain`；骨架 `.jg-trend-grid > .jg-trend-big.jg-shimmer` + `.jg-trend-smalls > .jg-trend-sm`（骨架与真实布局同构：2 大 + 4 小，v1.2.3）；真实数据：`.jg-trend-grid > .jg-trend-big`（`.jg-trend-big-cover/-info/-name/-sub/-sum`）+ `.jg-trend-smalls > .jg-trend-sm`（`.jg-trend-sm-cover`（无图时 `.jg-trend-sm-fb` 首字母）`/-name/-sub`）。整卡 `@onclick=OpenDetail`。
- 模组板块（:213-257）：tab 芯片 `.jg-chips > button.jg-chip(.active)`（5 个：new/updated/downloads/popular/surprise，`TabIcon()` 内联 SVG 图标）；卡网格 `.jg-browse2 > NexusModCard`；底部胶囊 `button.jg-viewall-cap`。
- 作者推荐 `.jg-featured-sec`（:258-330）：banner `.jg-featured-banner`（`img.jg-featured-avatar` 或 `.jg-featured-avatar-fb`、`.jg-featured-meta > .jg-featured-name(+.jg-featured-tag)/.jg-featured-sub`）；网格 `.jg-browse2.jg-featured-grid`；失败/空态 `.jg-note`。作者硬编码 `FeaturedAuthor="MLD210"`，数据走 GraphQL uploader 过滤。

**search 视图**（:334-457）：
- 头：`button.jg-back-btn`（返回首页并清搜索态）+ 标题 `.jg-home-sec-title`（`搜索：{q}`）+ 模糊兜底说明 `span.jg-search-fuzzy-note`。
- 两个排序下拉：`#jgSearchSortDd`（最新/下载量）与 `#jgSearchDirDd`（正序/倒序，带 `.jg-dd-right` 右对齐——注释：贴近页面右缘，左对齐会被裁掉）。结构统一为 `.jg-sort-dd(.open) > button.jg-sort-trigger + .jg-sort-menu > .jg-sort-menu-in > button.jg-sort-item(.active)`，箭头 `svg.jg-sort-arrow`。
- 遮罩 `.jg-dd-overlay[data-dd=search]`（**常驻 DOM**，open class 控制，`@onclick=CloseAllDd`）。
- 列表 `.jg-browse2` + 分页器 `.jg-pager`（:412-437）：`.jg-pager-side > span.jg-pager-info`、`button.jg-pager-btn(.cur)`、`.jg-pager-dots`(…)、跳页 `input.jg-pager-jump` + Go。失败时分页器**不渲染**（注释：totalCount 会沿用上一次查询）。
- 四分支：loading 骨架 / `_browseFailed`（`.jg-note` + `button.jg-linklike` 重试）/ 无关键词提示 / 「没有找到…」。

**browse 视图**（查看全部，:460-601）：
- 头：返回按钮 + 三个下拉 `#jgKindDd`（类型 5 tab）/ `#jgTimeDd`（6 档时间：all/day/week/2week/month/year）/ `#jgDirDd`（正序/倒序，`.jg-dd-right`）。
- 遮罩 `.jg-dd-overlay[data-dd=browse]`（:525-528，v1.07.0 起常驻 DOM，理由：`@if` 渲染比 JS 开菜单慢一拍，窗口期鼠标穿透到下方 mod 卡）。
- 列表 + 分页器；`_browseKind=="surprise"` 时分页器只有一颗 `🎲 换一批`（换服务端 random 种子重查），其余 tab 才有完整页码器。

**登录对话框**（:612-649）：`.jg-login-overlay`（点遮罩=关闭/取消）> `.jg-login-card(.success)`。Waiting 态：`.jg-login-title/.jg-login-waiting/.jg-login-spinner.large/.jg-login-cancel`。Success 态：`canvas#jg-pixel-reveal.jg-pixel-reveal` + `.jg-login-success-inner`（`.jg-login-avatar(.fallback)`、`.jg-login-success-name/-welcome`）+ `button.jg-login-confirm`。另有顶部浮条 `.jg-login-toast`（:652，定时 2.4s）。

**渐进渲染 CardBudget**（v1.3.30，:14-15、:970-1000、:1022-1060）：首帧卡片额度 `_cardLimit=FirstCards=12`，`CardBudget.Take()` 按 markup 出现顺序消费（Trending→Mods→作者推荐），`Taken+Skipped==本视图总卡数`；`OnAfterRenderAsync` 里 `_cardLimit < _cardTotalNow` 时每 16ms 翻倍+12 补画。**新网格必须用 `cardBudget.Take(...)` 且顺序有意义**。

### 1.2 交互功能清单

- **登录**：`OpenLoginDialog → OAuth.LoginAsync`（Waiting）→ 成功 `ShowLoginSuccess`（pixelReveal 动画 2.6s → toast「登录成功」2.4s）→ 关卡时若 `_pendingDetailId` 有值自动跳 `/mod/{id}`。失败：红色 toast + `BringMainWindowToFront`。`/nexus?login=1` 进页直弹登录。OAuth2 是唯一登录路径。登出 `LogoutNexus`（清 token/头像/会员态，回 home，toast）。
- **会员状态**：进页 `LoadNexusUserAsync`（缓存秒显 → validate + RefreshAccountAsync 节流核对 → GraphQL 头像缓存 `NexusAvatarDataUri`）；气泡上 `jg-plan-refresh` 强制重核（跳过 25 分钟节流）；`ConfigService.Saved` 订阅回读会员字段。
- **搜索**：输入只记录（`OnIslandInput` 过滤 `*`）；**回车才搜**（`RunSearchAsync`：写历史 ≤10 条入 `cfg.NexusSearchHistory`、置 `_searchTitle`、重置 downloads+DESC、`_page=1`）；纯数字词并行尾号直查 `GetModAsync`，命中且列表没有时插入第一格「按 N 网尾号精确匹配」；0 结果走模糊兜底 `FuzzySearchRetryAsync`（多词拆词合并 / ≥6 字符截尾 2 字重试）并显示 `_searchFuzzyNote`；清空叉 `ClearSearch` 只清输入不清结果并 focus 回输入框。
- **浏览页筛选**：5 tab（surprise 选中态再点=换一批）；时间范围/方向变化 → `ReloadBrowseAsync`（回第 1 页）；切 tab 后 `CloseAllDdCore()` 收全部下拉。
- **分页**：固定 40 条/页（`_pageSize` 常量，v1.04.0 删了每页条数选择）；`GoToPage` 后 `setScroll(".jg-main",0)` 归顶（:1700）；`TotalPages` 来自 `NexusApi.LastBrowseTotalCount`。
- **下拉互斥**：5 个下拉（browse 3 + search 2）统一 `ToggleDdCore/CloseAllDdCore` 管理，开一个关其余。
- **手动刷新**：`PageRefresh.OnRefresh("nexus")` → 清响应缓存 + 归零滚动 + `saveCurrentUrlScroll(0)` + 按视图重查（:1359-1378）。
- **静态快照**：`Dispose` 写 `_sv*`（static 字段：viewMode/kind/page/range/search/exact/sort/dir/browse 列表/trending/homeMods/homeTab/authorMods/filterVer）；下次进页恢复、零请求；成人过滤版本号变了就弃用快照。
- **已安装徽标**：后台线程 `BuildInstalledIds()` 扫 Mods + SMAPI 特判（NexusId=2400），完成后回填 `.jg-modcard2-badge`。
- **跳详情**：`OpenDetail(id)` 未登录 → 暂存 id 弹登录；已登录 `Nav.NavigateTo($"mod/{id}")`。

### 1.3 junigridJs.* interop（全部 7 个）

| 调用 | 位置（行） | 用途 |
|---|---|---|
| `junigridJs.toast(msg, kind)` | 729, 1322, 1574, 1579, 1588 | kind ∈ `"ok"/"err"/"info"`/缺省 |
| `junigridJs.pixelReveal("#jg-pixel-reveal")` | 755 | 登录成功像素揭示（依赖 canvas id） |
| `junigridJs.dropdownToggle("#id", bool)` | 912, 929 | 5 个下拉开合（jgKindDd/jgTimeDd/jgDirDd/jgSearchSortDd/jgSearchDirDd）；`.open` class 由 JS 与菜单同帧翻转 |
| `junigridJs.nexusAfterRender("jgUserTip","jgUserTipBubble","jgNexusIsland","jgNexusIslandBtn","jgNexusIslandInput","#jgTrendGrain")` | 996 | 用户气泡/搜索岛/噪点三个 init 合并为一次调用（v1.2.6，JS 侧幂等） |
| `junigridJs.setScroll(".jg-main", 0)` | 1133, 1369, 1700 | 共享滚动容器 `.jg-main`（MainLayout）归零 |
| `junigridJs.saveCurrentUrlScroll(0)` | 1370 | 手动刷新时写滚动存档 |
| `junigridJs.focusElement("#jgNexusIslandInput")` | 1720 | 清空叉后焦点回输入框 |

---

## 2. ModDetail.razor（`/mod/{id}/{UniqueID?}`）

### 2.1 UI 区域与关键 CSS 类

- **顶栏** `.jg-detail-topbar > button.jg-detail-back`（:16-22，`data-tip` 返回）。
- **加载骨架** `.jg-shimmer-hero`（`.jg-shimmer-left > .jg-shimmer-title/-line/-btns/-btn` + `.jg-shimmer-cover`）+ `.jg-shimmer-scrollstack > .jg-shimmer-card×3`（:28-51）。错误态 `.jg-card`。
- **Hero 左字右图** `.jg-dl4-hero`（:54-747，Download-4 版式）：
  - 左 `.jg-dl4-left`：`h1.jg-dl4-title`（+`span.jg-dl4-lastdl` 最后安装时间）、`.jg-dl4-sub` 简介、`.jg-dl4-actions`：CTA `button.jg-dl4-cta`（+`span.jg-dl4-cta-ico` 下载图标）与 `button.jg-dl4-ghost` 官网打开；消息条 `.jg-dl4-msg`。
  - **版本选择弹窗**（`_pickOpen`，:107-339）：`.jg-modal-overlay`（点=关）> `.jg-modal.jg-pick-modal`（`@onclick=OnPickModalBlankClick` 收下拉 + `@onclick:stopPropagation`）。内容：`.jg-pick-title/.jg-pick-sub`；主文件区 `.jg-pick-cap + .jg-pick-list.jg-pick-sm > label.jg-pick-row(.on) > radio[name=jgPickFile] + .jg-pick-main(.jg-pick-name/.jg-pick-meta)`；可选文件区（OPTIONAL 平铺，与主文件共用同一单选组）；「历史版本/更多文件」下拉 `#jgPickVdd`（`.jg-sort-dd.jg-pick-vdd`，触发钮 `jg-sort-trigger.jg-pick-vdd-btn`，文字 `span.jg-pick-vdd-t(.jg-pick-vdd-ph)`）；分类下拉 `#jgPickCat`（菜单内 `.jg-cat-menu > .jg-profile-item(.active) > button.jg-cat-icon.jg-cat-icon-row + button.jg-profile-name`、推荐角标 `span.jg-category-recommend`、`.jg-cat-foot > button.jg-profile-addcap(＋)`、新建行 `.jg-cat-newrow > .jg-remark-field > input.jg-remark-input(.near-limit) + span.jg-remark-count.jg-cat-count-new(.warn/.full)`）；XNB 覆盖包改显说明 `.jg-pick-note`；底部 `.jg-pick-actions > button.jg-pick-btn(.primary)`。两支下拉各自配对 `.jg-dd-overlay[data-dd=pick/pickcat]`。
  - **选分类小弹窗**（`_catPickOpen`，:341-403）：同一套 `.jg-modal.jg-pick-modal` + `.jg-catpick-list`（jg-cat-menu 复用），确认键文案随是否选了分类变化（「不分类，直接安装」/「继续安装」）。
  - `CategoryIconPicker` 共用组件（:406-410，分类图标选择器，渲染在 modal **外**）。
  - 手风琴组 `.jg-about-acc`（:414-674，**多开不互关**）：结构 `.jg-acc(.open)[#jgAcc1..4] > .jg-acc-inner > button.jg-acc-head(span.jg-acc-no + span.jg-acc-name + svg.jg-acc-arrow) + .jg-acc-body`。
    - 01 Requirements `#jgAcc1`（:416-540）：本机 manifest 表（`.jg-req-sub` + `.jg-req-table > .jg-req-th/.jg-req-row > .jg-req-name(> button.jg-req-link + 徽标 span + span.jg-req-only 官网未登记) + .jg-req-notes`）；官网表（同表结构，行可带 `img.jg-req-cover`）+ `div.jg-req-src-note`（解释 SMAPI 只认 manifest）；场外需求（外链行）。徽标类：`jg-req-optional`（可选/推荐未装，橙）、`jg-req-old`（版本过旧）、`jg-req-missing`（未安装）。标题计数 `（N）` = manifest + 官网去重后。
    - 02 Translations `#jgAcc2`（:541-565）：`.jg-acc-row > img.jg-req-cover + button.jg-req-link`（跳翻译 mod 详情）。
    - 03 Changelogs `#jgAcc3`（:566-589）：`.jg-acc-row`（`v版本` + 逐行说明）。
    - 04 Files `#jgAcc4`（:590-673，懒加载）：分组头 `.jg-file-cat > span + span.jg-file-cat-n`；表 `.jg-file-table > .jg-file-row > .jg-file-main(.jg-file-name[title]/.jg-file-meta) + .jg-file-actions(> button.jg-mini-btn.jg-file-btn-done[disabled 已安装] | button.jg-mini-btn.jg-file-btn-main[安装/处理中…])`；`button.jg-file-more`（显示全部/只看主文件）；消息 `.jg-dl4-msg`。SMAPI 详情页（ModId==SmapiNexusId）不渲染安装按钮。
  - 右 `.jg-dl4-right`（:676-730）：封面 `img.jg-dl4-cover.jg-flip-cover[data-flip-src]`（Flip 放大，`#jgFlipModal` :739-745：`.jg-flip-overlay/.jg-flip-content/button.jg-flip-close`）或 `.jg-dl4-cover-fallback` 首字母；meta 行 `.jg-dl4-meta.jg-dl4-meta-under > span.jg-dl4-meta-item + span.jg-dl4-dot`：作者 `span.jg-author-wrap#jgAuthorTip > button.jg-author-name(span.jg-author-hl + span.jg-author-name-txt) + span.jg-author-bubble#jgAuthorBubble(img.jg-author-ava|.jg-author-ava-fb + .jg-author-bubble-txt)`、版本（优先最新 MAIN 文件版本）、下载量（K/M 缩写）、endorsements、大小（0 也显示 0 B）、更新时间。图标 `svg.jg-meta-ico`。
- **详细介绍** `.jg-detail-section.jg-detail-full > .jg-detail-section-title + .jg-moddetail-desc.jg-desc-with-imgs`（:732-737；HTML 经 `NormalizeGrayColors` 把中性灰字改成 inherit，防暗色模式看不清）。

### 2.2 交互功能清单

- **数据加载**（`OnParametersSetAsync`）：未登录直接 error「还没登录 Nexus…」；本地扫描走 5s TTL 静态缓存 `_scanCache`（key=GamePath）；详情数据走 10 分钟 TTL `_detailCache`（上限 60 条 FIFO，依赖跳转 A→B→A 秒开）；后台并行补：Requirements（失败置 `_reqFailed`）、Translations、Changelogs、N 网下载历史、作者头像。`UniqueID` 参数用于同 UpdateKey 多子包精确定位。
- **CTA 按钮状态机**（:66-93）：`alreadyInstalled = _installedFolder || _smapiInstalled || _overlayInstalled`；`browserOnly = 关一键安装 || (关内置网页下载 && 非Premium)`；文案优先级：安装中… → SMAPI 专属 label → 已装（HasUpdate ?「更新」:「更换版本」）→ browserOnly「在浏览器安装」→「安装」。**禁用条件只有 `_installing || (_smapiInstalled && !HasUpdate)`**（:82-89 注释：以前已装即禁用，版本选择弹窗永远打不开，「下载的版本切换不了」事故）。
- **HasUpdate**：`NexusUpdateTruth.ShouldShowUpdate`，权威远端版本 `EffectiveRemoteVersion` = 最新 MAIN 文件版本，回退 mod.Version（语义化逐段比较）。
- **CTA → OpenVersionPicker**：未登录/关一键安装/关内置网页下载+免费号三种分支各自提示并开官网文件页；正常路径 `_pickOpen=true` → 推荐分类 `LoadCategoryRecommendationAsync` + 复用 04 Files 懒加载 `LoadFilesAsync`；预选顺序：**正装着的文件 → 最新 MAIN → 第一个文件**（v1.6.1：已装预选正装那条，防止降版本的人手快又装回最新）。
- **InstallPicked**：点「下载并安装」**立刻收弹窗** + toast「已加入任务中心」（弹窗开着等几分钟=「点了没反应」事故）；`_pickBusy` 防重入（重复点击 toast 指路任务中心）；premium 错误 = 已开浏览器交接，用 ok toast 不是 err。
- **04 Files 单条安装** `InstallFile`：非内容覆盖（文件名含 xnb 判定为 XNB 素材包 → `PickedIsContentOverride`）先弹「选分类」小弹窗；确认 → `InstallFileCore(fileId)` 指定文件安装。`_fileBusyId` 单条串行禁用其他安装钮。
- **分类**：单选语义（2026-11-09 用户口径：一个 mod 一个分类；配置 `ModUserCategory`/`ModUserCategoryOrder`，老多选值 `"9,10"` 由 `ModCategoryUtil.First` 收敛）；分类栏**始终显示**（v1.3.69，没分类也要能新建）；推荐分类带「推荐」角标（pending 态图标禁用，tip「下载安装后可修改图标」）；＋ 原地变输入框（maxlength 20，16 字 warn、20 字 full 计数，Enter 建并选中、Escape 收）；**详情页只管选，分类增删归 Mods 页**（弹窗里没有删除按钮——2026-11-07 用户要求）。已装时预选当前分类，重装不清归类。
- **手风琴**：`ToggleAcc(n)` 多开并存；GSAP 动画延后到 `OnAfterRenderAsync`（`_pendingAnimAcc/_pendingAnimOpening → accAnimate`）；`accMeasureScroll` 每次渲染执行（内容高度随异步数据变化）；`modDetailInit/authorTipInit` 按 modKey（`"ModId/UniqueID"`）守卫只绑一次。
- **依赖跳转** `GoDep(modId, name)`：modId>0 → `/mod/{id}`；=0 → 开官网搜索。场外需求 `OpenExt` 开外链。未装前置的名字由 `ResolveMissingDepNamesAsync` 后台解析（进程内缓存）。
- **已安装判定** `IsInstalledFile(fileId)` 三层：磁盘（`_installedFolder`/overlay 账本）→ 安装账本（`NexusUpdateTruth.GetInstallRecord` → `ModInstalledFile`）→ 仅最近下载的那条兜底（下载过 ≠ 装过）。
- **返回** `GoBack`：`junigridJs.goBack`（浏览器历史回退，Nexus 快照恢复视图），失败回落 `/mods`。
- `ConfigService.Saved` 订阅：仅会员状态变化才重渲染（browserOnly 文案跟着变）。

### 2.3 junigridJs.* interop（全部 10 个）

| 调用 | 位置（行） | 用途 |
|---|---|---|
| `junigridJs.setScroll(".jg-main", 0)` | 772 | firstRender 归顶（`.jg-main` 是 MainLayout 共享滚动容器） |
| `junigridJs.modDetailInit()` | 783 | Flip 封面放大等绑定；按 mod 键只跑一次 |
| `junigridJs.authorTipInit("jgAuthorTip","jgAuthorBubble")` | 785 | 作者名 hover 头像气泡（GSAP easeReverse） |
| `junigridJs.accAnimate("jgAcc{n}", open)` | 792 | 手风琴展开/收起动画（DOM 更新后播） |
| `junigridJs.accMeasureScroll()` | 794 | 已展开手风琴内容高度测量（每次渲染） |
| `junigridJs.toast(msg, kind)` | 1354, 1830 | 提示条 |
| `junigridJs.dropdownToggle("#jgPickVdd"/"#jgPickCat", false)` | 1408, 1697 | 关闭弹窗内下拉（幂等；不看字段是否已 false） |
| `junigridJs.dropdownToggleSelf(sel) → bool` | 1679 | 弹窗内下拉**唯一开合入口**：读 DOM 真实状态 + fitPickDd 量落点 + 开合，一次原子 interop（以前拆三次会被「点空白收起」插队 →「关不掉/打不开」） |
| `junigridJs.fitPickDd("#jgPickVdd"/"#jgPickCat")` | 1420, 1421 | 重渲染后重量下拉落点/限高（落点写在 `data-up` 上，重渲染不抹掉；量按钮矩形和菜单 scrollHeight，不受 gsap transform 影响） |
| `junigridJs.remarkCountBump(full, ".jg-cat-count-new")` | 1611 | 新分类名计数器 back.out 弹跳 |
| `junigridJs.goBack()` | 1850 | 历史回退，catch 后 `Nav.NavigateTo("/mods")` |

---

## 3. NexusModCard.razor

- **布局**（:4-61）：根 `.jg-modcard2(.jg-cardmenu-host)`（整卡 `@onclick=OnOpen(Mod.Id)`）：
  - `.jg-modcard2-cover-wrap`（**有 `overflow:hidden`**）：`img.jg-modcard2-cover`（`ThumbnailUrl ?? PictureUrl`）或 `.jg-modcard2-fb` 首字母兜底；`ShowMenu` 时显示三点菜单按钮 `button.jg-cardmenu-btn`（`stopPropagation`）；否则 `Installed` 时显示 `span.jg-modcard2-badge`（已安装）——素材包页「装了=废话」，故换三点菜单（:15 注释）。
  - 菜单 `.jg-cardmenu`（:34-47，**挂在卡片根上、与按钮同坐标 top/right 8px**——cover-wrap 的 overflow:hidden 会裁掉它）：`button.jg-sort-item`（mod 详情页 / 打开文件所在位置 / `danger` 删除），按各 `EventCallback` 的 `HasDelegate` 条件渲染；整块 `stopPropagation` 防触发整卡 OnOpen。
  - `.jg-modcard2-body`（:49-60）：`.jg-modcard2-title[data-tip=全名]`（截断靠 CSS）、`span.jg-modcard2-cat-chip`（分类 chip，无则不渲染）、`.jg-modcard2-summary`（**>90 字符在 C# 里截断加 …**）。
- **参数**：`Mod`（NexusModListEntry，必填）、`Installed`、`OnOpen`（必填）；素材包页可选 `ShowMenu/MenuOpen/OnMenuToggle/OnMenuDetail/OnMenuFolder/OnMenuDelete`——不传时行为与旧版完全一致（:64-71）。
- **无任何 junigridJs.* interop 调用**（全文件核对过）。
- N 网卡片骨架是 Nexus.razor 里内联的 `.jg-modcard2.jg-modcard2-skel`（shimmer 占位），不经过本组件。

---

## 4. 改 UI 易踩坏的行为约束（⚠ 重点）

1. **`.jg-sort-dd` 的 class 必须恒定**（ModDetail:178-183 明确警告）：弹窗内 `#jgPickVdd/#jgPickCat` 不能写 `@(_pickVddOpen ? "open" : "")`——字段一变就重渲染，Blazor 用整串 class 覆盖属性，把 JS 维护的 `open`/`data-up` 抹掉 → 关下拉时菜单从按钮上方「啪」跳回下方（2026-11-11 用户截图）。Nexus 页那 5 个下拉是「JS 同帧翻转 + Blazor 重渲染兜底对齐」的混合模式，别改成纯 Blazor 驱动。
2. **`.jg-sort-menu` 内必须保留 `.jg-sort-menu-in` 内层**（ModDetail:251-258）：淡出/弹性动画与皮肤（背景/边框/阴影/内边距）都作用在视觉内层（junigrid.core.js：`vis = :scope > .jg-sort-menu-in || menu`），外层只管定位/限高/滚动。少了这层 → 下拉整个变透明（2026-11-11 事故，分类下拉踩过）。Nexus 页 5 个下拉全有这层。
3. **`.jg-dd-overlay` 必须常驻 DOM**（Nexus:525-528；ModDetail:209-211）：`@if` 条件渲染比 JS 开菜单慢一拍（Blazor 重渲染排在 interop 之后），会出现「菜单已弹出、遮罩还没铺上」的鼠标穿透窗口期。open class 与菜单同帧由 JS 翻转。全局 z-index 9000 会盖住菜单——弹窗内配对遮罩必须压到菜单下面。
4. **弹窗收下拉的点击链**（ModDetail:113-127, 1666-1692）：`.jg-modal` 的 `animation` 留下的 transform（恒等 scale(1) 也建立包含块）使 `position:fixed` 遮罩只铺满弹窗 420px，菜单探出弹窗的那截没有遮罩可点 → 靠弹窗本体 `@onclick=OnPickModalBlankClick` + 下拉容器 `@onclick:stopPropagation`（容器上必须挂 `@onclick=Noop` 空处理器，否则 stopPropagation 不生效）。`_pickDdTouchedAt` 200ms 跳过刚点触发器的那一击（同一 click 冒泡会当场收回刚开的菜单）。**别动这套事件结构**。
5. **id 锚点被 JS 依赖**，改名即断功能：`jgUserTip/jgUserTipBubble`（气泡）、`jgNexusIsland/jgNexusIslandBtn/jgNexusIslandInput`（搜索岛展开+focus）、`#jgTrendGrain`（噪点）、`jg-pixel-reveal`（登录揭示 canvas）、`jgAuthorTip/jgAuthorBubble`（作者气泡）、`jgPickVdd/jgPickCat`（弹窗下拉）、`jgAcc1..4`（手风琴动画 id 前缀 `jgAcc`+n）。
6. **滚动容器选择器 `.jg-main`** 是 MainLayout 共享滚动容器：进详情/翻页/刷新归零（setScroll）与 `saveCurrentUrlScroll` 存档恢复成对出现，动了容器类名滚动记忆就断。
7. **搜索历史面板位置**：必须挂在 `.jg-island-wrap`（:24-25），放进 `.jg-nexus-island` 会被 island 的 `overflow:hidden` 裁掉；显隐由 JS `.history-open` class 驱动，Blazor `@onfocus` 收不到 JS focus() 触发的事件（:40-42）——别改回 DOM 事件驱动。
8. **NexusModCard 菜单挂点**：`.jg-cardmenu` 必须挂在卡片根（不能进 cover-wrap，overflow:hidden 会裁掉）；整卡 `@onclick` 依赖按钮/菜单的 `stopPropagation` 保护。骨架卡 `.jg-modcard2-skel` 是内联 markup，与本组件无关。
9. **渐进渲染 CardBudget**（Nexus:14-15, 1022-1060）：每个网格必须用 `cardBudget.Take(list)` 按 markup 顺序领额度；补画判据是 `_cardLimit < _cardTotalNow`（Taken+Skipped），新增/删除网格或改顺序会改变首帧哪些板块可见。
10. **GSAP 箭头旋转交给 dropdownToggle**（ModDetail:283-285）：别在下拉箭头上自加 `.flip` 之类 transform 类，两套 transform 互相覆盖。
11. **disabled 语义有讲究**：「下载并安装」下载中**不 disable**（disabled 连 onclick 都不触发，用户只会觉得点了没反应，ModDetail:330-333）；CTA 已装时不 disable（唯一例外 SMAPI）——它是换版本/更新通道（ModDetail:82-89）；改动前先读那段事故注释。
12. **失败态 ≠ 空态**：`_browseFailed` 单独显示「网络或代理异常 + 重试」，且失败时隐藏分页器（totalCount 是上一次查询的残留）；null（网络失败）与空列表（真没结果）合并显示正是 2026-11-23 断网事故的根因。动列表渲染分支时保持三分支结构。
13. **本地化**：所有用户可见文案走 `Loc.T/Loc.F`；**不许把 null 交给 `Loc.T`**（Nexus:895-900：英文模式抛 ArgumentNullException，整页每渲染一次抛一次；中文模式只表现为标签空白所以难发现）。`data-notrans` 标记分类名不翻译。
14. **分类下拉清理链**：`ClosePickCat` 内含 `ResetNewCategoryInput`（收新建输入行）；`_catIconPickOpen` 开着时 `ClosePickCat` 必须**直接 return**（ModDetail:1684-1694：图标选择器渲染在 modal 外，点击会穿透遮罩走到这里，把用户刚输的「新建分类」草稿清掉）。
15. **手风琴动画链**：点击 → `ToggleAcc` 改 `_openAccs` → DOM 更新 → `OnAfterRenderAsync` 用 `_pendingAnimAcc` 播 `accAnimate` → `accMeasureScroll` 量高（标题吸顶/内滚依赖 `.jg-acc-inner/.jg-acc-head/.jg-acc-body` 结构）。改手风琴 DOM 结构会影响 JS 测量与动画。
16. **静态快照**（Nexus:795-806, 1499-1512）：`_sv*` 全是 static 字段、`Dispose` 写入、进页恢复；改字段名/生命周期会影响「详情返回恢复视图/页码/tab」。
17. **`junigridJs.nexusAfterRender` 合并调用**（Nexus:986-1000）：三个 init 合成一次 IPC（v1.2.6：以前六轮渲染 18 次 IPC 压首屏）。别拆回多次 JS 调用。
18. **SVG 图标与行为标记**：大量内联 SVG 用 `fill/stroke=currentColor` 随字色换肤，改配色保留 currentColor；`data-tip`（tooltip）、`data-flip-src`（Flip 放大源）、`data-dd`（遮罩配对键：search/browse/pick/pickcat）、`data-notrans`（分类名不翻译）都是行为标记，删改前确认无 JS 依赖。
19. **Requirements 手风琴是两份清单合成**：本机 manifest（SMAPI 实际判定的）+ 官网手填表，`SameReq` 去重；「官网未登记」仅在 `_requirements` 非 null 且未失败时才显示（`NexusRegistered` 数据没到时一律返回 true）。删分支前先读 :420-470 的注释（「说满了」「说错了」的历史事故）。
20. **版本弹窗关闭**：`ClosePicker` 下载中放行（后台继续 + toast）；v1.3.18 注释解释过：拦住不关会让 `.closing` 动画后的遮罩永远留在 DOM 吃掉全部点击（「整个页面点什么都没反应」事故，ModDetail:1339-1356）。

---

## 5. 待证项 / 未深挖

- `junigridJs.*` 各函数的 JS 侧实现（`junigrid.core.js` / `junigrid.ui.js` 等）本轮未读——第 4 节约束均来自 Razor 端注释与调用点，具体动画参数与幂等护栏以 JS 文件为准。建议改下拉/遮罩/手风琴相关 CSS 前先读 JS 实现。
- CSS 定义文件（`.jg-dl4-*`、`.jg-modcard2` 等的样式表位置）未定位；如需「类名 → 样式文件」映射可再查 `wwwroot` 下样式资源。
- NexusModCard 的 `ShowMenu` 模式实际宿主（素材包页）不在本次三个文件范围内，菜单行为以调用方为准。
