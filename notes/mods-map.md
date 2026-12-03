# Mods.razor 结构地图（UI 改造用）

> 对象：`JuniGrid/Components/Pages/Mods.razor`，共 **10197 行**（标记区约 L17–2240，`@code` 区约 L2243–10197）。
> 路由 `/mods`，Blazor 组件 `Mods`，宿主 WPF + WebView2。本文行号为约值，检索请以类名/方法名为准。
> 用途：之后改 CSS / 标记时对照，避免破坏 JS 逻辑、动画锚点与交互契约。

---

## ① 页面用途与主要 UI 区域（从上到下）

页面 = 星露谷 Mod 管理器的主列表页：扫描 Mods 目录 → 按「分类段 / 状态筛选 / 搜索」展示 mod 行 → 提供启停、更新、删除、分类、覆盖包、回收站等管理能力。**没有右键菜单**——交互菜单全部是左键下拉（行尾「⋮」`.jg-modmenu`、段头「…」`.jg-cat-head-menu`、排序/存档下拉）。

| # | 区域 | 关键 CSS 类 / 属性 | 位置（约） |
|---|------|--------------------|-----------|
| 0 | 页面根 | `.jg-page`；滚动容器是外层 `.jg-main`（滚动恢复、入场观察器都挂它） | L17 |
| 1 | 页头：视图开关 | `.jg-viewtabs`（role=tablist）+ `.jg-viewtabs-thumb`（GSAP 滑块）+ `.jg-viewtabs-item`（Mod 管理 / 回收站，active 类） | L19–45 |
| 2 | 页头：工具按钮 | `.jg-mods-folder-btn`（打开 Mods/回收站目录，`data-tip` 胶囊提示）；本地安装按钮同款（仅非回收站视图） | L47–63 |
| 3 | 页头：统计行 | `.jg-mods-count` + `.jg-auto-category`（「一键分类」按钮）；回收站视图显示回收站统计小字 | L65–91 |
| 4 | 页头：存档下拉 | `.jg-profile-dd`(data-dd=profile) + `.jg-sort-trigger` + `.jg-sort-arrow` + `.jg-sort-menu jg-profile-menu` + `.jg-profile-item`（`.jg-profile-name` / `.jg-profile-del` / `.jg-profile-addcap` / `.jg-profile-input` / `.jg-profile-headinput` / `.jg-profile-headconfirm` / `.jg-profile-rename`）；**回收站视图整块不渲染** | L92–180 |
| 5 | SMAPI 卡片 | `.jg-card.jg-smapi-card` + `.jg-modrow-icon` + `.jg-newver`（`.jg-newver-arrow`/`.jg-newver-label`/`.jg-newver-num`）+ `.jg-update-link`；**回收站视图整块不渲染** | L182–330 |
| 6 | 工具条 | `.jg-mods-toolbar`（nowrap）：排序下拉 `.jg-sort-dd`(data-dd=sort) > `.jg-sort-trigger` + `.jg-sort-menu` > `.jg-sort-item`；遮罩 `.jg-dd-overlay`(data-dd=sort)；筛选 chips `.jg-chips` > `.jg-chip`（active 类，红点为内联样式 span）；失败状态字（**必须在 .jg-chips 外面**）；搜索 `.jg-search-x` > `.jg-search-btn` + `.jg-search-field` > `.jg-search-input` + `.jg-search-clear`；**回收站视图整条不渲染** | L333–412 |
| 7 | 缺失依赖横幅 | `.jg-card.jg-depbar` > `.jg-depbar-head`（`.jg-depbar-title` + `.jg-depbar-tail`：`.jg-depbar-src` + `.jg-pill-ghost.jg-depbar-btn`）+ `.jg-depbar-row`（`.jg-depbar-k` / `.jg-depbar-v` / `.jg-depbar-hint` + `.jg-pill-dark.jg-depbar-btn`）；仅「全部/分类视图」且日志已读且总数>0 时渲染 | L414–545 |
| 8 | 回收站视图 | 吸顶工具条 `.jg-trash-sticky`（刷新/全选/还原 `.jg-pill-ghost`、删除进度 `.jg-pill-danger`、搜索 `.jg-search-x` 手动加 margin-left:auto）；骨架 `.jg-modrows.jg-modrows-skeleton` > `.jg-modrow-shimmer`（`.jg-shimmer-avatar`/`.jg-shimmer-lines`/`.jg-shimmer-line`/`.jg-shimmer-pill`）；空态 `.jg-pk-empty.jg-mods-empty`（`.jg-pk-empty-art`/`.jg-pk-empty-title`）；行 `.jg-modrows` > `.jg-modrow`（组行，`.selected` 高亮）+ 子快照行 `.jg-modrow.jg-modrow-sub`（行尾 `.jg-rowbtn` 还原/删除） | L543–700 |
| 9 | 覆盖包视图 | （筛选 chip=overlay 时替换 mod 列表）`.jg-modrows.jg-overlayrows`；段头 `.jg-cat-head.jg-ov-sechead`（`.jg-ov-secicon`/`.jg-ov-secmark` + `.jg-cat-head-name` + `.jg-cat-head-n` + 三态复选 `.jg-cat-check`(on/some) + 折叠箭头 `.jg-ov-secard`）；段体 `.jg-cat-body`(collapsed 类，id=OverlaySecAnchor)；行 = 同款 `.jg-modrow` + 行尾开关 `.jg-modrow-switch.jg-squish-host` + 「…」`.jg-sort-dd.jg-modmenu`（菜单 id 用 `ov|` 前缀） | L732–840 |
| 10 | mod 分类列表 | 容器 `.jg-modrows`（overlay/回收站/骨架期用 style display:none 隐藏，**不卸载**）；段头 `.jg-cat-head`(collapsed 类，id=CatHeadAnchor，`data-cat-key`/`data-drag-key`/`data-drag-label`)：`.jg-cat-icon`（点击换图标）+ `.jg-cat-head-name`（双击重命名）+ `.jg-cat-head-n` + 三态 `.jg-cat-check` + `.jg-cat-head-more`「…」> `.jg-cat-head-menu`（编辑/上移/下移/删除 `.jg-sort-item`）；段体 `.jg-cat-body`(collapsed 类，id=CatBodyAnchor；平铺视图固定 id=`jg-cat-body-flat`) | L843–965 |
| 11 | 捆绑包父行 | `.jg-modrow.jg-group-head`（`data-drag-key="g:顶层"`）：`.jg-modrow-icon` + 标题（`.name`/`.divider`/`.ver` + `.jg-tag.broken` 缺依赖 + `.jg-tag.jg-tag-new`「刚下载」+ `.jg-newver` 徽标）+ 行尾：整包开关 `.jg-modrow-switch.jg-squish-host` + 「加入分类」`.jg-rowbtn` + 展开 `.jg-rowbtn`（箭头 `.jg-acc-arrow`，id=SubArrowId） | L966–1010 |
| 12 | mod 行 | 子包面板 `.jg-bundle-subs`(open 类，id=SubPanelId，**子行常驻 DOM**)；行 `.jg-modrow`（+ `.jg-modrow-sub` / `.selected` / `.jg-modrow-deleting` / `.jg-modrow-new`；`data-drag-key`="f:folder" 或 "g:顶层"；`@key`="u:UID" 或 "f:folder"；`data-al`）：`.jg-modrow-icon`（或 `.jg-modrow-icon-fallback` 首字母块）> `.jg-modrow-text` > `.jg-modrow-title`（`.name` + `.divider` + `.ver` + 各种 `.jg-tag`：jg-tag-new/jg-tag-deleting/肖像包/已转换/`.jg-newver`/已禁用/无清单/broken 系（依赖被禁、上次未加载、维护徽标、覆盖 ×N），点击型标签各自 `@onclick:stopPropagation`）> `.jg-modrow-desc`（`.jg-cat` 官网分类）+ 依赖红字 `.jg-mod-updmsg.failed`（内含 `.jg-dep-link` 可点依赖名）> 行尾 `.jg-modrow-end`（整块 stopPropagation）：开关 `.jg-modrow-switch.jg-squish-host` > `.jg-switch > .jg-switch-knob`；「…」`.jg-sort-dd.jg-modmenu` > `.jg-modmenu-btn.jg-rowbtn` + `.jg-sort-menu` > `.jg-sort-item`(danger) | L1012–1330 |
| 13 | 空态 | `.jg-pk-empty.jg-mods-empty`（全局类，与内容包页共用）：三种插画 `.jg-pk-empty-art` + `.jg-pk-empty-title` + 按钮 `.jg-pill-dark`（`.jg-pt-act-ico`）+ `.jg-pk-empty-note` | L1420–1530 |
| 14 | 分类抽屉 | 把手 `.jg-catnav`(.open) > `.jg-catnav-open`（箭头 `.jg-catnav-chev` 旋转）；透明遮罩 `.jg-category-list-overlay`；面板 `aside#jgCategoryList.jg-category-list-panel`(.open，**节点常驻 DOM**)：`.jg-category-list-head`（h2 + `.jg-category-list-tools`：`.jg-category-list-edit`/`.jg-category-list-close`）> `.jg-category-list-body`(editing) > `.jg-category-list-item`（浏览态按钮 / 编辑态 div：`.jg-cl-mark` 勾选、`.jg-category-list-icon`、`.jg-cl-rename-field` > `.jg-cl-rename` + `.jg-cl-rename-count`(warn/full)、`.jg-cl-del`）；编辑态底栏 `.jg-category-list-foot`（`.jg-cl-foot-hint`/`.jg-cl-foot-btn`(danger)）。仅「非回收站、非骨架、非 overlay」渲染 | L1546–1740 |
| 15 | 批量操作悬浮条 | `.jg-batchbar-anchor` > `.jg-batchbar`（`.jg-batchbar-count` + `.jg-mini-btn.jg-ico`(danger-outline)）；mod 版在 `_selected.Count>0 && filter!=overlay` 出现；overlay 版独立一条同款 | L1746–1830 |
| 16 | 弹窗群（A：表单类） | 遮罩 `.jg-dlg-overlay` > `.jg-dialog`：备注重命名 `.jg-remark-dialog`（`.jg-remark-title`/`.jg-remark-mod`/`.jg-remark-field` > `.jg-remark-input`(+near-limit) + `.jg-remark-count`(warn/full) + `.jg-dialog-actions` > `.jg-btn`(.primary)）；加入分类 `.jg-cat-dialog`（`.jg-cat-menu` > `.jg-profile-item`（复用 profile 行样式 + `.jg-cat-icon-row` 图标）+ `.jg-cat-foot`（`.jg-profile-addcap`、`.jg-cat-newrow`、`.jg-cat-count-new`）+ `.jg-cat-err`）；本地导入选分类 `.jg-lppick-dialog`（同款 + `.jg-lppick-sub`）；编辑分类对话框（`.jg-cat-edit` > `.jg-cat-icon-big` + `.jg-cat-count-rename`）；图标选择器 `<CategoryIconPicker>` 组件 | L1832–1995 |
| 17 | 弹窗群（B：确认类） | 遮罩 `.jg-modal-overlay` > `.jg-modal`（`.jg-modal-title`/`.jg-modal-body`/`.jg-modal-actions`；取消按钮带 `data-modal-close` 属性）：删除存档（`.jg-mini-btn`）、删除 mod（`.jg-modal-trash-opt` 复选框 + `.jg-pill-ghost`/`.jg-pill-danger`）、重命名分类确认（`.jg-cat-rename-pair`/`-old`/`-arrow`/`-new`/`-hint`）、删除分类确认（`.jg-modal-list`）、覆盖包删除确认、回收站还原顶替确认、永久删除确认、安装缺失依赖（max-width:540px，`.jg-dep-list` > `.jg-dep-row`）、覆盖包清单（max-width:560px，复用 `.jg-dep-list/.jg-dep-row`） | L2010–2240 |
| 18 | 全局遮罩 | `.jg-dd-overlay`×2：data-dd=**modmenu**（行内 ⋮ 菜单共用一个键）与 data-dd=**profile**；**open 必须写在 class 绑定里**（写在 class 外 CSS 匹配不上） | L1998–2002 |

---

## ② 交互功能清单

**视图与工具条**
- 视图开关「Mod 管理 ⇄ 回收站」：滑块 thumb 平移（placeViewThumb）+ 列表入场动画（playViewEnter）；切到回收站复位筛选为 all、收抽屉、清编辑态。
- 打开文件夹按钮：mod 视图开 `Mods/`，回收站开 `.junigrid_trash`。
- 从本地文件安装：WPF `OpenFileDialog`（zip/7z/rar 多选）→ 与拖放同一队列（Delivery）→ 安装前弹「安装到哪个分类」单选弹窗（`""`=未分类，null=取消不装）。
- 排序下拉：最新在前/最早在前/首字母（`_sortMode`；注意 `time-asc` 文案是「最新在前」，反着读）；与存档下拉、行内 ⋮ 菜单**三向互斥**。
- 筛选 chips：全部/已启用/已禁用/可更新/无法加载/维护存疑/覆盖包；「可更新」在检查失败时亮红点，「覆盖包」在有待处理包时亮红点。
- 搜索：`.jg-search-x` 点击展开（searchToggle），支持 mod 名/作者/UID/备注名/原名/纯数字=N 网尾号模糊匹配；✕ 清词并强制收起。
- 一键分类：只整理未分类的 MOD（AutoCategorize），busy 时按钮禁用。

**存档（Profile）**
- 下拉切换（切档=批量启禁+依赖联动闭包）；新建（快照当前启用集）；重命名（铅笔 → 按钮变输入框 → Enter 确定/Esc 取消）；删除（确认弹窗）；按游戏版本分账。

**行交互**
- 行启用/禁用开关：`.jg-switch` 挤压回弹动画（junigrid.switch.js）；依赖联动（禁用→递归禁依赖方，启用→递归启依赖）；写回当前存档。
- 整包（捆绑包父行）开关：顶层一次改名 + 包内每个子包依赖联动。
- 行点击=选中/取消（`.selected` 高亮，多选）；行尾控件与点击型标签各自 stopPropagation。
- 行尾「…」菜单：安装/更新依赖、更新到 X、打开 N 网原包页、mod 详情、加入分类、备注/重命名、打开文件所在位置、删除；打开前关排序下拉，菜单贴底部自动翻转到上方（fitModMenu）。
- 长按拖拽（320ms，junigrid.core.js）：mod 行/捆绑包/分类段头皆可拖；拖到分类段头=归类（拖进折叠段会自动弹开）；拖段头到段头=重排分类（before/after 按落点半）；启动时合成自检（dragSelfTest）+ OnDragProbe 探针日志。
- 点击型标签：「依赖被禁」→一键启依赖；「上次未加载」/维护徽标 → 跳替代版页面或详情；「覆盖 ×N」→ 覆盖包清单弹窗；「新版本」徽标 → 更新。
- 分类段头：点击折叠/展开（catToggle 手风琴）；图标按钮点击换图标；名字双击重命名（对话框）；「…」菜单：编辑（名字+图标一起改）/上移一位/下移一位/删除分类（不删 mod）；复选框三态全选本段（只认当前视图）。

**批量条**（左键多选后出现）：全选、批量更新、加入分类、启用、禁用、删除、取消选择；overlay 视图有独立一条（启用含「失效重盖」语义）。批量更新按 N 网页号去重后流水线执行，premium/available 兜底开网页。

**删除**：单个/批量/整包统一弹确认（可选「移入 mod 回收站」复选框，默认彻底删）；后台执行（`_deleting` 行灰显 + busyPill 常驻胶囊）；整包全选时收敛为顶层目录一次搬走。

**更新检查**：进页自动跑（smapi.io 批量快道 → N 网指纹批查 → files.json 精查三级）；60 分钟 TTL；顶栏刷新=force 全量；Premium+开自动安装时进页直接跑更新流水线。

**回收站**：组行点击=选中，行尾箭头展开历史版本；还原（同名冲突弹「顶替」确认）；永久删除（按钮就地变进度条，防重入）；后台线程执行。

**覆盖包**：行开关（失效包显示为「关」，点=按副本重盖）；失效/新版本排最前；与同文件的其它包互斥（启用一个自动关另一个）；更新=按 UpdateFileId 直装。

**分类抽屉**：把手开合（300ms transition）；点条目定位段头（渐进渲染外则先全量渲染再滚）；铅笔编辑态：就地改名（回车提交→确认弹窗，失焦=放弃）、点图标换图、多选批量换图标/批量删除、Esc 逐层退。

**弹窗**：全部遮罩点击=取消、内部 stopPropagation；模态打开前统一 CloseDropdownsForDialog（遮罩盖不住已开下拉的交互残留）。

---

## ③ junigridJs.* interop 调用（本页实际调用，共 27 个）

| 调用名 | 定义处 | 作用与要点 |
|---|---|---|
| `animatedListInit` (×2) | junigrid.core.js:329 | 滚动入场观察器（scale/opacity+顶底渐变）；每次列表渲染后重绑，已绑定行（`__alBound`/`data-al`）零开销跳过；回收站回填后也要显式调一次 |
| `busyPill` / `busyPillHide` | junigrid.ui.js:1164/1195 | 删除进行中的常驻胶囊；与结果 toast 同一落点，必须先收胶囊再 toast |
| `cancelScrollRestore` (×4) | junigrid.scroll.js:21 | 摘掉 `.jg-main` 上「待恢复」隐藏标记（jg-restore-pending），行列表恢复显示 |
| `catToggle` (×3) | junigrid.taskdock.js:161 | 分类段/覆盖包段手风琴（height 0↔auto 弹簧）；**用 getElementById 取 id**；收起时 immediateRender 先挂内联高度，动画回来后 C# 才落 collapsed 状态 |
| `dragSelfTest` | junigrid.core.js:774 | 首帧后 1.5s 合成 pointerdown 自检，结果写日志 |
| `dropdownToggle` (×12) | junigrid.core.js:68 | 排序/存档下拉开关；按 `data-dd` 键配对同步同名遮罩；权威状态是 DOM 上的 data-dd-state，`.open` 只在动画 onComplete 摘（600ms 看门狗兜底）；条目 stagger 只做前 20 条 |
| `fitModMenu` (×1) | junigrid.ui.js:85 | 行内 ⋮ 菜单贴底时整块翻到上方（加 `.up`）；选择器 `.jg-sort-dd.jg-modmenu.open`，**必须在渲染完成后调用**（`_menuFitPending` → OnAfterRenderAsync） |
| `focusAndSelect` (×1) | junigrid.ui.js:968 | 抽屉就地改名框聚焦并全选 |
| `focusElement` (×6) | junigrid.ui.js:961 | 备注输入框、分类新建输入框、抽屉面板、把手等延迟聚焦（autofocus 实测不生效，一律等渲染完） |
| `getScrollState` (×2) | junigrid.scroll.js:93 | 跳详情前抓 {y, atBottom} 快照 |
| `hasElement` (×1) | junigrid.scroll.js:283 | scrollToCategory 前判断段头 id 是否已渲染 |
| `longPressDragInit` (×1) | junigrid.core.js:770 | 注册拖拽回调引用（手势全在 JS：pointerdown 按住 320ms → ghost 跟手 → 松手回调 `OnLongPressDrop`）；WebView2 缓存旧 JS 时此函数不存在=拖动无反应 |
| `markScrollRestorePending` (×2) | junigrid.scroll.js:17 | 给 `.jg-main` 挂「待恢复」标记（返回列表落位前隐藏行列表，防闪屏） |
| `placeViewThumb` (×2) | junigrid.core.js:434 | 视图开关白色滑块定位（首帧 + 每次切换） |
| `playViewEnter` (×2) | junigrid.core.js:463 | 切换视图时只给列表播入场（不碰整页） |
| `readScrollKey` (×1) | junigrid.scroll.js:187 | 读 sessionStorage 里 modslist 键的滚动位置 |
| `remarkCountBump` (×7) | junigrid.ui.js:1026 | 字数计数器弹一下（备注/分类名/抽屉改名共用；满格时弹得更狠） |
| `saveScrollKey` (×3) | junigrid.scroll.js:102 | 双写 sessionStorage（scrollSpy 同 key，持久兜底） |
| `scrollSpy` (×1) | junigrid.ui.js:270 | 首帧起持续记录 `.jg-main` 滚动位置到 modslist 键 |
| `scrollToCategory` (×3) | junigrid.scroll.js:299 | 平滑滚动到段头 id |
| `searchToggle` (×2) | junigrid.core.js:175 | 搜索框 width 收放；关时 clearProps 让宽度回 CSS |
| `setRemarkValue` (×1) | junigrid.ui.js:1035 | 备注输入被过滤（去空格）后回写输入框值 |
| `setScroll` (×2) | junigrid.ui.js:1020 | 直接设 scrollTop（刷新归顶/下载置顶） |
| `setScrollWhenReady` (×2) | junigrid.scroll.js:26 | 轮询等容器高度足够再落位（详情页返回恢复） |
| `taskDrop` (×2) | junigrid.taskdock.js:105 | 捆绑包子面板手风琴（与 catToggle 同款弹簧 + `.open` 稳态类） |
| `toast` (×24) | junigrid.ui.js:192 | 右下角 toast（ok/err） |

另有一次性 `JS.InvokeAsync<string>("eval", ...)` 探测 interop.js 新旧（jsVer 诊断）；JS→.NET 回调：`[JSInvokable] OnLongPressDrop(sourceKey, targetCatKey, pos)`、`OnDragProbe(stage, detail)`、`ScrollRestoreReporter.Report(...)`。开关挤压动画走 junigrid.switch.js 的 `squishSwitchInit`（全局挂载，本页不直接调）。

---

## ④ 改 UI 容易踩坏的行为约束

### A. DOM 结构 / 选择器依赖（JS 按类名/属性找元素）

1. **两个硬编码选择器**：`animatedListInit(".jg-main", ".jg-modrows")`（页面内 2 处 + LoadTrash 回填）。改 `.jg-modrows` 类名必须同步全部调用点；行的 `data-al` 属性 + 元素上的 `__alBound` 标记是去重协议，去掉会导致重复绑定或特效丢失。
2. **下拉结构契约**：`.jg-sort-dd` / `.jg-profile-dd` 包裹层内必须有 `.jg-sort-menu`（动画目标）与 `.jg-sort-arrow`（旋转目标）；条目类 `.jg-sort-item` / `.jg-profile-item` 参与 stagger。遮罩 `.jg-dd-overlay` 的 **open 必须写进 class 绑定**（写成独立 HTML 属性 CSS 永远匹配不上），且 **data-dd 值必须与包裹层一致**（sort/profile/modmenu 三套配对，无差别全开会互相拦截点击）。
3. **fitModMenu 依赖 `.jg-sort-dd.jg-modmenu.open`**：`.jg-modmenu` 类挪掉=最后一行菜单翻转失效；它量的是渲染后的矩形，所以 `ToggleMenu` 只设 `_menuFitPending`，在 OnAfterRenderAsync 里调 JS——直接在事件处理器里调会量到旧 DOM。
4. **手风琴 id 契约**：catToggle 用 `getElementById`，段体 id 必须唯一且不含空白。分类段 id 由 `CatDomId` 稳定令牌生成（`jg-cat-body-k1`…），覆盖包段由 `OverlaySecAnchor` 字符合法化生成；**id 撞车的历史 bug**（点空分类折了别人的段）就是序号型 id 造成的——不要改回按序号/分类名拼 id。捆绑包面板/箭头 id（`SubPanelId`/`SubArrowId`）同理用哈希。
5. **折叠动画要求行常驻 DOM**：`.jg-cat-body.collapsed` 与 `.jg-bundle-subs`（CSS：visibility:hidden + height:0，见 mods.css L131/L145）。把折叠改成条件渲染（`@if (open)`）会让 GSAP 量不到真实高度，「啪」地跳出而非弹簧展开。
6. **开关结构**：宿主必须是 `button.jg-modrow-switch.jg-squish-host > span.jg-switch > span.jg-switch-knob`。写成裸 span 时轨道 inline、40×22 失效只剩黑点（覆盖包弹窗注释明确记录过）。`.jg-squish-host` 表示开关自己是拖拽宿主，删掉会改变拖拽起手区域。
7. **拖拽协议属性**：`data-drag-key`（`c:`分类 / `f:`folder / `g:`顶层）、`data-drag-label`（ghost 文案）、段头 `data-cat-key`。JS 在 `closest('[data-drag-key]')` 上起手，且目标在 `button/input/select/textarea/a` 内**不起手**——把行内容包进 button 会杀死长按拖拽。混装包的子行**故意不给** data-drag-key（整包迁移语义）。Razor 注释不能写进标签属性列表（会变成属性值，浏览器 setAttribute 抛 InvalidCharacterError 整页断渲染）。
8. **z-index 层级与互斥**：行内 ⋮ 菜单打开时 `.jg-modrow:has(.jg-modmenu.open)` 提到 9500；工具条 `.jg-mods-toolbar:has(.jg-sort-dd.open)` 也 9500（两者同时开会叠层——代码里为此做了互斥）；抽屉遮罩 9800；模态遮罩更高。改这些层级或删掉 `:has` 规则会复现「排序下拉被行菜单盖住」。
9. **`.jg-modrow-end` 整块 `@onclick:stopPropagation`**：行内任何可点控件（开关/菜单/标签/依赖链接）也各自 stopPropagation——新增行内控件忘了加，点击会顺手选中行。
10. **行 `@key` 规则**：`"u:"+UID` / `"f:"+folder`（v1.1.8）。改回 folder#序号会让启禁（目录改名）每次销毁重建行：封面闪、开关动画被掐断。
11. **搜索框与回收站工具条**：`.jg-search-x` 自带 `margin-left:auto`；回收站视图整条 `.jg-mods-toolbar` 不渲染（剩一个搜索按钮会撑出横贯空白带），搜索并进 `.jg-trash-sticky`。这两个条件渲染是实测修复，别"统一"掉。
12. **覆盖包视图下 mod 列表用 style display:none 隐藏**（不卸载），且 `FilteredMods` 对 overlay 返回空集防双渲染——两道闸缺一不可。
13. **弹窗双体系**：表单类 `.jg-dlg-overlay/.jg-dialog`，确认类 `.jg-modal-overlay/.jg-modal`（取消按钮带 `data-modal-close` 属性）；空态 `.jg-pk-empty*` 是全局类（packs 页共用），改样式会串页。

### B. 动画锚点与时序（先 JS 后状态的铁律）

1. **catToggle / taskDrop**：必须「先调 JS，动画回来再落 collapsed/open 状态」。先落状态 = CSS height:0 抢跑（实测快 ~10ms），动画 0→0 空播、收起瞬间跳变。收起分支靠 `immediateRender:true` 先写内联高度压住 class。
2. **dropdownToggle**：`.open` 只在动画 onComplete 摘，data-dd-state 才是权威状态，C# 字段（_sortOpen/_profileOpen）只是镜像；关闭动画途中点按钮判"关"的歧义已由 data-* 修掉。开关下拉时同步翻转对应遮罩 class。
3. **视图切换动画**：首帧 placeViewThumb；切换时 placeViewThumb + playViewEnter；回收站列表异步回填，`_trashEnterPending` 等回填完才播——动画锚点是 `.jg-viewtabs-thumb` 与 `.jg-modrows`，结构动了要重新对位。
4. **OnAfterRenderAsync 顺序敏感**（改动前先读整个方法）：拖拽初始化放最前 → 渐进渲染补画分支提前 return → 视图滑块/入场 → fitModMenu → 各焦点 → 下载置顶 → 滚动恢复 → animatedListInit → scrollSpy。顺序错位会导致补画时 UI 卡顿或 JS 量到旧 DOM。
5. **渐进渲染额度**：首帧 40 行（FirstRenderRows）翻倍补齐；额度**只跟视图键（筛选+搜索）走**，后台重扫/启禁/拖动分类不重置（否则 40 行后分类被截空、闪出 0 个空段再补回）；启禁/切档收尾用 `_forceFullRenderOnce` + `_holdListSnapshot`（列表按住旧快照一次切换）防"先闪没再闪回"。
6. **scrollToCategory**：先 `hasElement` 判断段头是否已渲染（渐进渲染外）；未渲染则 `_renderLimit=0` 全量渲染 + `_pendingCategoryAnchor` 在下一帧滚——直接滚会滚不到。
7. **滚动恢复链**：`.jg-main` 是滚动容器 + 「待恢复」标记宿主；详情页返回用专用快照（getScrollState → markScrollRestorePending → setScrollWhenReady 落位后揭标记）；刚下载置顶时 cancelScrollRestore + setScroll(0) 覆盖它。删掉标记逻辑会重现「列表先在顶部闪一帧」。
8. **菜单关闭是硬关**（摘 open 类、无收起动画）：`.jg-modmenu .jg-sort-menu` 关态 `transition:none` 是故意的（.up 菜单收起动画会弹回按钮下方）。别给它加关机动画。
9. **busyPill → toast 顺序**：两者同一落点，删除完成必须先 busyPillHide 再 ShowNotice。
10. **抽屉**：节点常驻 DOM（空壳藏屏外）才有稳定 transition 初值；内容由 `_categoryListMounted` 延迟 320ms 摘除，连点开关用 `_catListRev` 作废旧卸载任务；把手与面板靠 `.jg-catnav.open`（right 偏移）+ `.jg-category-list-panel.open` 两条 transition 同步。把面板改成条件渲染会闪。
11. **hover 显隐**：行尾按钮**全部常显**（v1.5 收进 … 后无 hover 显隐，勿按"hover 才出现"设计）；唯一的显隐过渡是搜索框 `.jg-search-field`（常态 visibility:hidden，`.jg-search-x.open` 展开）；`data-tip` 胶囊提示依赖 data-tip 属性（导航栏同款实现）。
12. **data-tip 长度**：多条注释记录过"提示横贯整行/糊住半个列表"的返工——新加 tooltip 只写一句能动手的话。

### C. 状态口径与渲染行为（改标记前先确认的语义）

1. **启禁用=磁盘目录改名**（`X ↔ .X`，顶层一次改名）：所有按 folder 索引的缓存（封面/分类/用户分类/预查七本字典）都要跟着迁移（MigrateFolderCaches + PreSwitchNames）。UI 上新增任何「按 folder 存状态」的缓存都要挂进迁移链，否则拨一下开关就丢。
2. **回收站视图是"平行视图"不是叠加筛选**：存档下拉、SMAPI 卡、工具条、依赖横幅、分类抽屉、批量条、一键分类**整块不渲染**（各有实测理由：空白带、口径误导）；切进去强制 `_filter="all"`。把这些块挪出条件渲染会复现用户报过的截图 bug。
3. **状态筛选/搜索不分段**（updatable/missing/broken/overlay + 非空 SearchText 时平铺）；**空分类也要画段头**（拖拽落点）且只在「全部+无搜索」时补；「未分类」段也要补——分段逻辑在 `RenderedGroups`/`BuildCategorySections`，段头即拖拽目标。
4. **分类键=顶层目录**（CategoryKeyOf），读取侧兼容 `.SVE`/`SVE` 双写法（CategoryKeyVariants）；一个 mod 一个分类（多选值取第一个）。段头复选框与全选只认当前视图（FilteredMods）。
5. **滚动/入场对时序的依赖**：animatedListInit 在每次渲染后重绑是设计行为（幂等）；删掉会丢新行特效。
6. **模态打开前必调 CloseDropdownsForDialog**；Esc 分层退出：改名框 → 编辑态 → 关抽屉。
7. **性能红线**：Groups/DepSummary/MissingDeps 等都是带键缓存的 getter，每次渲染被高频访问；在标记里给每行新增"现算"逻辑前先想缓存键（历史 bug：每帧全表 LINQ 造成 344ms 切页卡顿）。`_checkNotifyPending`（900ms 合并）与 `QueueRescan`（120ms 合并）是防抖闸门，别把 StateHasChanged 挂进高频回调。

---

### 快速检索锚点（改哪个区先看哪段代码）

| 想改的东西 | 标记区（约） | 逻辑入口（方法名） |
|---|---|---|
| 视图开关/入场 | L19–45 | ShowModsView / ShowTrashView / ToggleTrash |
| 排序/筛选/搜索 | L333–412 | ToggleSort / SetSort / SetFilter / ToggleSearch / FilteredMods |
| 依赖横幅 | L414–545 | DepRowKindOf / DepSummary / AskInstallMissingDeps |
| 回收站 | L543–700 | LoadTrash / DoRestoreAsync / ConfirmDeleteTrashAsync |
| 覆盖包视图 | L732–840 | OverlaySections / OnOverlaySwitch / UpdateOverlayAsync |
| 分类段头/列表 | L843–1330 | ToggleCategoryCollapse / ToggleCategorySelectAll / SetDisabled / SetBundleDisabled |
| 空态 | L1420–1530 | GameLocated / FilteredMods.Count==0 分支 |
| 分类抽屉 | L1546–1740 | ToggleCategoryList / ToggleCategoryEdit / BeginCatRename |
| 批量条 | L1746–1830 | BatchUpdate / BatchSetDisabled / AskBatchDelete |
| 弹窗群 | L1832–2240 | OpenRemark / OpenCategoryDialog / AskLocalPackCategoryAsync / ConfirmDeleteMods |
| 拖拽 | — | OnLongPressDrop / MoveCategory / AssignModsToCategory（手势在 junigrid.core.js:560 起） |
