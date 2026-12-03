using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using JuniGrid.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Web.WebView2.Core;

namespace JuniGrid;

public partial class MainWindow : Window
{
    private static readonly string LogPath = Path.Combine(StoragePaths.AppDataDir, "startup.log");

    internal static void Log(string line)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, $"[{DateTime.Now:HH:mm:ss.fff}] {line}\n");
        }
        catch { }
    }

    /// <summary>
    /// Blazor WebView 的 StaticWebAssetsLoader 会给清单里每个 ContentRoot 建
    /// PhysicalFileProvider，目录不存在就 DirectoryNotFoundException（启动即崩）。
    /// Debug 下清单会登记 IntermediateOutputPath\scopedcss\bundle、jsmodules\ 等
    /// 中间目录 —— 无对应产物时 SDK 不一定创建它们。这里扫清单 + SDK 约定路径，
    /// 缺哪个建哪个。
    /// </summary>
    private static void EnsureStaticWebAssetContentRoots()
    {
        try
        {
            var created = new System.Collections.Generic.List<string>();
            void Touch(string? root)
            {
                if (string.IsNullOrWhiteSpace(root)) return;
                try
                {
                    if (!Directory.Exists(root))
                    {
                        Directory.CreateDirectory(root);
                        created.Add(root);
                    }
                }
                catch { }
            }

            // ① 清单里登记的全部 ContentRoot
            foreach (var manifest in Directory.EnumerateFiles(AppContext.BaseDirectory, "*staticwebassets*.json"))
            {
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifest));
                    if (doc.RootElement.TryGetProperty("ContentRoots", out var roots)
                        && roots.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        foreach (var r in roots.EnumerateArray())
                            Touch(r.GetString());
                    }
                }
                catch { }
            }

            // ② SDK 约定的中间目录（与 Microsoft.NET.Sdk.StaticWebAssets.JSModules.targets 等对齐）
            // BaseDirectory = <proj>\bin\<cfg>\<tfm>\  →  Intermediate = <proj>\obj\<cfg>\<tfm>\
            var tfm = Path.GetFileName(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, '/'));
            var cfg = Path.GetFileName(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..")));
            var projectRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", ".."));
            var intermediate = Path.Combine(projectRoot, "obj", cfg, tfm);
            Touch(Path.Combine(intermediate, "scopedcss", "bundle"));
            Touch(Path.Combine(intermediate, "scopedcss", "projectbundle"));
            Touch(Path.Combine(intermediate, "jsmodules"));

            if (created.Count > 0)
                Log("StaticWebAsset ContentRoots 已补齐: " + string.Join(" | ", created));
        }
        catch (Exception ex) { Log("EnsureStaticWebAssetContentRoots: " + ex.Message); }
    }

    /// <summary>把缩略图缓存目录挂到 https://junigrid-assets/ 。
    /// 用 WebResourceRequested 动态吐文件（跟着当前 CacheRoot 走，迁移缓存目录也不用重映射）。</summary>
    private static void MapAssetThumbHost(CoreWebView2 core)
    {
        try
        {
            Directory.CreateDirectory(StoragePaths.InCache("portrait-covers"));
            Directory.CreateDirectory(StoragePaths.CustomIconDir);
            core.AddWebResourceRequestedFilter(
                "https://junigrid-assets/*", CoreWebView2WebResourceContext.All);
            // 2026-11-12：用户上传的分类图标单开一条通道 —— 它们不是缓存（清缓存不该带走），
            // 所以住在另一个目录。虚拟主机只映射一个目录，另开一个 host 比混着更干净。
            core.AddWebResourceRequestedFilter(
                "https://junigrid-icons/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested -= OnThumbWebResourceRequested;
            core.WebResourceRequested += OnThumbWebResourceRequested;
            Services.PackThumbService.ThumbHostBase = "https://junigrid-assets";
            Log("素材缩略图短 URL 通道已挂上 → " + StoragePaths.InCache("portrait-covers"));
            Log("自定义图标短 URL 通道已挂上 → " + StoragePaths.CustomIconDir);
        }
        catch (Exception ex) { Log("MapAssetThumbHost 失败: " + ex.Message); }
    }

    private static void OnThumbWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        CoreWebView2? core = sender as CoreWebView2;
        try
        {
            var uri = new Uri(e.Request.Uri);
            var host = uri.Host;
            string dir;
            if (host.Equals("junigrid-assets", StringComparison.OrdinalIgnoreCase))
                dir = StoragePaths.InCache("portrait-covers");
            else if (host.Equals("junigrid-icons", StringComparison.OrdinalIgnoreCase))
                dir = StoragePaths.CustomIconDir;
            else return;

            var name = Path.GetFileName(uri.LocalPath);
            static CoreWebView2WebResourceResponse? NotFound(CoreWebView2? c) =>
                c?.Environment.CreateWebResourceResponse(Stream.Null, 404, "Not Found", "Content-Type: text/plain");
            if (string.IsNullOrEmpty(name) || name.Contains("..")
                || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                e.Response = NotFound(core);
                return;
            }
            var path = Path.Combine(dir, name);
            if (!File.Exists(path))
            {
                e.Response = NotFound(core);
                return;
            }
            // 2026-11-12：交给 WebView2 的是内存副本，不是文件句柄。
            // 直接用 File.OpenRead 的话，这个流会被 WebView2 一直攥着（哪怕图早就显示完了），
            // 结果是那张图在应用退出前都删不掉、改名也报「另一个程序正在使用」——
            // 自制图标要支持「换一张 / 删掉」就绕不过这一条。图标只有几十 KB，读进内存不心疼。
            var bytes = File.ReadAllBytes(path);
            e.Response = core?.Environment.CreateWebResourceResponse(
                new MemoryStream(bytes, writable: false), 200, "OK",
                "Content-Type: image/png\r\nCache-Control: public, max-age=31536000, immutable\r\n");
        }
        catch
        {
            try { e.Response = core?.Environment.CreateWebResourceResponse(Stream.Null, 500, "Error", ""); } catch { }
        }
    }

    public MainWindow()
    {
        try
        {
            Log("=== JuniGrid boot ===");
            Log($"BaseDir = {AppContext.BaseDirectory}");
            // 必须在 BlazorWebView 测量/Show 之前：静态资源清单里的 ContentRoot
            // 缺目录会让 PhysicalFileProvider 直接抛 DirectoryNotFoundException
            EnsureStaticWebAssetContentRoots();
            var wwwrootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot", "index.html");
            Log($"wwwroot/index.html exists? {File.Exists(wwwrootPath)} @ {wwwrootPath}");

            // v0.2.2：配置最早加载 —— 缓存位置（含 WebView2 目录）由它决定
            ConfigService configService;
            using (Services.PerfScope.Enter("启动/配置载入"))
                configService = new ConfigService();

            // v1.3.13：下载层（NexusService / SegmentDownloader 都是静态类）读不到 DI 的配置，
            // 这里挂两个"现读"的钩子：设置页拨开关后立刻生效，不用重启进程。
            SegmentDownloader.EnabledHook = () => configService.Current.SegmentDownload;
            SegmentDownloader.LanesHook = () => configService.Current.SegmentDownloadLanes;

            // v1.3.15：卡顿探针 —— 只在日志里留痕，不影响任何业务
            StartUiJankProbe();

            // v1.2.7：默认缓存落点已从 %TEMP%\JuniGrid 改成安装目录 —— "配置里那一栏空着"的含义
            // 变了，所以必须先把历史默认位置里的东西搬过来，WebView2 才能定地址（它只能在
            // 初始化之前搬）。搬不动的 webview2 会写进 PendingWebView2MoveFrom，下面的待搬链
            // 于是本会话继续用旧目录，绝不静默切到空的新目录。
            string? wv2StuckFromTemp = null;
            using (Services.PerfScope.Enter("启动/旧缓存迁移"))
            {
                StorageService.MigrateFromLegacyTempRoot(configService.Current.CacheRoot,
                    out wv2StuckFromTemp, out var tempMoved);
                if (tempMoved > 0) Log($"旧默认缓存位置已搬入 {StoragePaths.DefaultCacheRoot}（{tempMoved} 项）");
            }
            if (wv2StuckFromTemp is not null
                && string.IsNullOrWhiteSpace(configService.Current.PendingWebView2MoveFrom))
            {
                configService.Current.PendingWebView2MoveFrom = wv2StuckFromTemp;
                configService.Save(configService.Current);
            }

            // v0.2.2：上次更改缓存目录时 WebView2 正被占用无法搬 → 趁 WebView2 还没初始化，先执行遗留迁移
            var wv2Use = StoragePaths.WebView2Dir;
            var wv2From = configService.Current.PendingWebView2MoveFrom;
            using (Services.PerfScope.Enter("启动/WebView2 数据迁移"))
            {
            if (!string.IsNullOrWhiteSpace(wv2From) && Directory.Exists(wv2From))
            {
                if (string.Equals(Path.GetFullPath(wv2From), Path.GetFullPath(wv2Use), StringComparison.OrdinalIgnoreCase))
                {
                    configService.Current.PendingWebView2MoveFrom = null;
                }
                else
                {
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(wv2Use)!);
                        if (Services.StorageService.TryMoveTree(wv2From, wv2Use))
                        {
                            Log($"WebView2 数据已迁移到 {wv2Use}");
                            configService.Current.PendingWebView2MoveFrom = null;
                        }
                        else
                        {
                            wv2Use = wv2From;   // 部分文件占用 → 本会话继续用旧目录，下次启动再试
                            Log("WebView2 数据迁移不完整（部分文件被占用），本会话继续使用 " + wv2From);
                        }
                    }
                    catch (Exception ex)
                    {
                        wv2Use = wv2From;
                        Log("WebView2 数据迁移失败: " + ex.Message + "（本会话继续使用 " + wv2From + "）");
                    }
                }
            }
            else if (!string.IsNullOrWhiteSpace(wv2From))
            {
                configService.Current.PendingWebView2MoveFrom = null;   // 原目录已不存在
            }
            if (configService.Current.PendingWebView2MoveFrom is null && wv2From is not null)
            {
                configService.Save(configService.Current);
            }
            }

            // v0.2.2：可迁移项默认位置统一挪到 %TEMP%\JuniGrid —— 未设置缓存目录时，
            // 把旧默认位置（LocalAppData）的既有数据一次性搬过去（WebView2 必须在初始化前搬完）
            if (StoragePaths.CacheRoot is null)
            {
                using var _legacyScope = Services.PerfScope.Enter("启动/旧默认缓存搬移");
                var legacyPairs = new (string From, string To)[]
                {
                    (Path.Combine(StoragePaths.LocalAppDataDir, "smapi-installer"), StoragePaths.SmapiInstallerDir),
                    (Path.Combine(StoragePaths.LocalAppDataDir, "mods-backup"), StoragePaths.ModsBackupDir),
                    (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JuniGrid_WV2"), StoragePaths.WebView2Dir),
                };
                foreach (var (from, to) in legacyPairs)
                {
                    try
                    {
                        if (!Directory.Exists(from) || Directory.Exists(to)) continue;
                        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                        if (Services.StorageService.TryMoveTree(from, to))
                            Log($"旧默认缓存已迁移到 {to}");
                        else
                            Log($"旧默认缓存迁移不完整（部分文件被占用），留在原处可稍后清理: {from}");
                    }
                    catch (Exception ex) { Log("旧默认缓存迁移失败: " + ex.Message); }
                }
            }

            // 遗留的 depot-staging\smapi-cache（旧版"没有版本抽屉时"的安装包兜底落点）一次性并进
            // 通用安装包缓存下的 keep 子目录 —— 那才是它该在的地方：界面上有这一行，空间可回收。
            // ⚠ 按文件摊平搬：旧目录里还套着一层 smapi-installer\，整树并过去会落错一层
            //   （第一版就踩过：变成 smapi-installer\smapi-installer\*.zip，代码再也找不到）。
            try
            {
                using var _smapiScope = Services.PerfScope.Enter("启动/SMAPI 包合并");
                var legacySmapiZip = Path.Combine(StoragePaths.DepotStagingDir, "smapi-cache");
                if (Directory.Exists(legacySmapiZip))
                {
                    var keepDir = Path.Combine(StoragePaths.SmapiInstallerDir, "keep");
                    Directory.CreateDirectory(keepDir);
                    int moved = 0, skipped = 0;
                    foreach (var f in Directory.EnumerateFiles(legacySmapiZip, "*", SearchOption.AllDirectories))
                    {
                        try
                        {
                            File.Move(f, Path.Combine(keepDir, Path.GetFileName(f)), overwrite: true);
                            moved++;
                        }
                        catch (Exception one) { skipped++; Log($"SMAPI 安装包副本没搬动（{Path.GetFileName(f)}）: {one.Message}"); }
                    }
                    try { Directory.Delete(legacySmapiZip, true); } catch { }
                    Log($"遗留的 SMAPI 安装包副本已并入通用安装包缓存的 keep：挪 {moved} 个" + (skipped > 0 ? $"，占用中留下 {skipped} 个" : ""));
                }
            }
            catch (Exception ex) { Log("SMAPI 安装包副本迁移失败: " + ex.Message); }

            // Isolate the Blazor WebView2 user-data folder.
            // 注意：不要再 pin WEBVIEW2_BROWSER_EXECUTABLE_FOLDER ——
            // WebView2 运行时自动更新后旧版本目录会被删除，固定路径会变成
            // 无效目录，导致初始化直接报 0x8007139F（状态错误）。交给系统
            // 自动定位运行时即可。
            Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", wv2Use);

            var services = new ServiceCollection();
            services.AddWpfBlazorWebView();
#if DEBUG
            services.AddBlazorWebViewDeveloperTools();
#endif
            services.AddSingleton(configService);   // v0.2.2：最早加载的那个实例直接注册，避免二次实例化
            services.AddSingleton<GameService>();
            services.AddSingleton<ModService>();
            services.AddSingleton<LauncherService>();
            services.AddSingleton<SteamService>();
            services.AddSingleton<DepotDownloaderService>(); // v1.4.1：历史版本（DD 扫码）
            services.AddSingleton<VersionDownloadService>(); // v1.4.5：版本后台下载进任务中心
            services.AddSingleton<UpdateService>();
            services.AddSingleton<NexusService>();
            services.AddSingleton<PageRefreshService>();
            services.AddSingleton<TaskCenterService>();
            // v1.2.10：免费账号的应用内无感下载（隐藏 WebView2 代按 Slow download）
            services.AddSingleton<NexusWebDownloadService>();
            services.AddSingleton<InstallService>();
            // v1.8.x：本地压缩包拖放/文件选择 —— WPF 宿主层与 Blazor 页之间的交接点
            services.AddSingleton<LocalPackDelivery>();
            services.AddSingleton<NexusOAuthService>();
            // v0.2.1：缓存与存储管理 + 内存管理
            services.AddSingleton<StorageService>();
            services.AddSingleton<MemoryService>();
            // v1.0.2：应用自更新检查
            services.AddSingleton<SelfUpdateService>();
            // v1.1.5：每日游玩时长统计（首页 GitHub 式热力图数据源）
            services.AddSingleton<PlayTimeService>();
            // v1.1.2：内置翻译器（谷歌引擎 + 磁盘缓存 + 微批），详情页/日志页共用
            services.AddSingleton<TranslationService>();
            // 命令桥：日志页的输入框要能把命令真的交给 SMAPI（详见 CommandBridgeService）
            services.AddSingleton<CommandBridgeService>();
            // i18n：源文本即 key 的轻量本地化服务（中/EN）
            services.AddSingleton<LocService>();
            var provider = services.BuildServiceProvider();
            Resources.Add("services", provider);
            App.Services = provider;
            // 隐藏窗口截到的 nxm:// 直接走「网页一键安装」的回流管线：外部协议那条路
            // 在屏幕外的 WebView2 里会被确认框挡住（没人点得到），链接会无声丢掉。
            NexusWebDownloadService.NxmLinkDetected += App.DispatchNxm;
            Log("DI configured");

            // 星露谷历史版本表：先同步读本机缓存（5KB，可以忽略耗时），再后台拉在线签名副本。
            // 顺序不能反 —— 后台那份是异步的，界面随时可能读表，先让"上次看到的新版本"在。
            // 「加一个游戏版本不用发版」靠的就是这一步，见 docs/游戏版本表托管.md。
            using (Services.PerfScope.Enter("启动/版本表"))
            {
                GameVersionCatalog.LoadDiskCache();
                GameVersionCatalog.RefreshInBackground();
            }

            // 上次切换被打断时，② 挪进 .junigrid-old-body 的旧本体没人收尾 —— 补完那个已决定的删除
            using (Services.PerfScope.Enter("启动/切换残留收尾"))
                Services.DepotDownloaderService.ReclaimInterruptedSwitch(
                    provider.GetRequiredService<ConfigService>().Current.GamePath);

            // 孤儿/残包里的 mod 归位回版本抽屉。存储页不再单独列那几个桶，
            // 靠这一步保证用户的 mod 不会躺在看不见的地方。
            using (Services.PerfScope.Enter("启动/孤儿 Mods 归位"))
                provider.GetRequiredService<DepotDownloaderService>().RehomeOrphanMods(
                    provider.GetRequiredService<ConfigService>().Current.GamePath);

            // 切版本后把内容包覆盖层与台账对齐（覆盖字节写在 Content 里，会被当旧本体换掉）
            Services.DepotDownloaderService.ReconcileContentPacks = gp =>
                Services.ContentOverrideService.ReconcileAfterVersionSwitch(
                    provider.GetRequiredService<ConfigService>(), gp);
            // v1.6.14：内容包的应用状态按版本分账，老账先按「开着 + 记录版本」回填一次，
            // 否则它们会被判成"哪一版都没应用"，切一次版本就从盘上消失了。
            try
            {
                Services.ContentOverrideService.BackfillAppliedVersions(
                    provider.GetRequiredService<ConfigService>(),
                    provider.GetRequiredService<ConfigService>().Current.GamePath);
            }
            catch (Exception ex) { Services.AppLog.Warn("ContentOverride", "内容包版本记忆回填失败：" + ex.Message); }
            // 切版本【前】把内容包退回原版：⓪ 收存会把当前 Content 整目录烤进版本包，
            // 带着我们的覆盖存下去以后就永远还原成 mod 的图了。只退字节，不动"哪一版应用过"。
            // 2026-11-17：还原数量只进日志，不再当 warning 返回 —— 每次切换都会例行还原，
            // 弹一条红色「切换前还原了 21 张内容包图像」纯属噪音（用户要求删掉）。
            Services.DepotDownloaderService.RevertContentPacksBeforeSwitch = gp =>
            {
                var (n, held) = Services.ContentOverrideService.RevertAllForSwitch(
                    provider.GetRequiredService<ConfigService>(), gp);
                if (n == 0 && held == 0) return null;
                var loc = provider.GetRequiredService<LocService>();
                var msg = held > 0
                    ? loc.F("切换前还原了 {0} 张内容包图像（{1} 张被别的程序改过，未动）", n, held)
                    : loc.F("切换前还原了 {0} 张内容包图像", n);
                AppLog.Info("ContentOverride", msg);
                return null;
            };

            // 启动恢复 OAuth2 持久会话（有 token 则挂上 Bearer，过期则后台刷新）
            using (Services.PerfScope.Enter("启动/OAuth 会话恢复"))
                provider.GetRequiredService<NexusOAuthService>().RestoreSession();

            // 会员状态自动同步：登录时签发的 JWT 里 premium_expiry 只是一份快照，
            // 用户在浏览器里开通会员后不会自己变 —— 常驻一轮后台核对，界面与会员通道
            // 才能在一轮之内（免费号 30 分钟）跟上，不必重启应用。
            provider.GetRequiredService<NexusOAuthService>().StartAccountWatcher();

            // access token 会在会话中途过期：把刷新器挂到静态的 NexusService 上，
            // 让每个带 Bearer 的请求在发出前自己续期 —— 否则用到一半就"拉取失败、重登才好"。
            // 守卫必须留在这里：RefreshAsync 不看余量，只要手里有 refresh_token 就真发请求，
            // 不判 NeedsRefresh 就等于每 10s 白打一次令牌端点（令牌本身还有半小时才到期）。
            NexusService.EnsureFreshToken = async () =>
            {
                var oauth = provider.GetRequiredService<NexusOAuthService>();
                if (oauth.NeedsRefresh) await oauth.RefreshAsync();
            };

            // 游戏在运行但不是本程序启动的（如 JuniGrid 重启）→ 接上现有 SMAPI 日志
            provider.GetRequiredService<LauncherService>().AttachIfGameRunning();

            // 命令桥的"期望状态 = 目录在不在"这条对齐：用户开着桥、而我们这次发版换了桥的
            // DLL，就在他下次启动 JuniGrid 时把 Mods 里那份覆盖成新的（游戏在跑则跳过）。
            using (Services.PerfScope.Enter("启动/命令桥对齐"))
                provider.GetRequiredService<CommandBridgeService>().ReconcileOnStartup();

            // v0.2.1：内存管理后台循环随启动常驻 —— 定时/阈值自动压缩不依赖设置页是否打开过
            _ = provider.GetRequiredService<MemoryService>();

            // v1.1.5：游玩时长统计循环随启动常驻 —— 不管首页开不开都在累计
            _ = provider.GetRequiredService<PlayTimeService>();

            // 下载/安装临时目录超过 24 小时自动清掉（启动后立刻一遍，之后每小时一遍）
            provider.GetRequiredService<StorageService>().StartDownloadAutoClean();

            // v1.3.19：回收上一次会话没删完的残骸。
            // 删除现在只把目录改名进 .junigrid_trash，逐文件清理在后台队列里做 ——
            // 应用被强杀/崩溃时那批文件会留在原地白占空间（实测一次就 268MB）。
            // 这里把「一次性 guid 命名」的目录重新排进清理队列。
            // ⚠ 只认 toTrash=false 的落点命名（<名字>_<8位hex>）；用户主动移进回收站的
            // 是 <名字>_<yyyyMMdd_HHmmss>，绝不能被这里扫到。
            var bootGamePath = configService.Current.GamePath;
            if (!string.IsNullOrWhiteSpace(bootGamePath))
                _ = Task.Run(() => ModDeleteService.PurgeOrphanedStaging(bootGamePath));

            // v1.0.2：启动后台检查一次应用新版本（不阻塞 UI，失败静默）
            // v1.7.x：同一次调用里认出「更新已落地」（旧安装包缓存被清掉），顺手硬删旧肖像页
            // 遗留在各版本 Mods 里的覆盖包 —— 页面已经没了，留着会被 CP 继续加载。
            provider.GetRequiredService<SelfUpdateService>().StartBackgroundCheck(
                configService.Current.GamePath,
                provider.GetRequiredService<DepotDownloaderService>());

            using (Services.PerfScope.Enter("启动/界面构建"))
                InitializeComponent();
            // v1.1.2b：拖拽最小尺寸完全由 WM_GETMINMAXINFO hook 强制（v1.2.11 起为
            // CSS 像素下限 480×420 × 本窗缩放，见 MonitorMinTrackSize）。
            // 必须放在 InitializeComponent 之后 —— XAML 里的 MinWidth/MinHeight(1100/650 DIP)
            // 会在高 DPI 下换算成更大的物理值把窗口二次拉大，覆盖这里清零前的设置。
            // WPF 属性清零让位给 hook。
            MinWidth = 0;
            MinHeight = 0;
            // v0.35.0：吞掉 "no browser renderer with ID" 未观察异常（页面切换时残留的 JS 调用打到已销毁 renderer）
            // v0.43.0：全项目未处理异常 / 未观察任务异常统一写入 juni-grid.log
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                Services.AppLog.Error("AppDomain", e.ExceptionObject?.ToString() ?? "unknown");
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                Services.AppLog.Error("Task", e.Exception?.ToString() ?? "unknown");
                if (e.Exception?.ToString().Contains("no browser renderer") == true)
                {
                    e.SetObserved();
                    Log("swallowed renderer-ID exception");
                }
            };

            Log("InitializeComponent done");

            // 实测通道：JUNIGRID_CDP_PORT=<端口> 时给主 WebView2 开远程调试端口，
            // 供 agent-browser / playwright 连 CDP 真实点界面做端到端实测。
            // 不设该环境变量时（正常用户环境）这段完全不生效。
            blazorWebView.BlazorWebViewInitializing += (_, e) =>
            {
                if (!int.TryParse(Environment.GetEnvironmentVariable("JUNIGRID_CDP_PORT"), out var cdpPort)
                    || cdpPort <= 0) return;
                e.EnvironmentOptions ??= new CoreWebView2EnvironmentOptions();
                e.EnvironmentOptions.AdditionalBrowserArguments =
                    (e.EnvironmentOptions.AdditionalBrowserArguments ?? "")
                    + " --remote-debugging-port=" + cdpPort;
                Log("[CDP] 远程调试端口已开启：" + cdpPort);
            };

            // v0.19.0：监听前端 postMessage('ui-ready')，通知 App 层去淡出 Splash + 滑入主窗
            blazorWebView.BlazorWebViewInitialized += (_, args) =>
            {
                try
                {
                    _wv2 = args.WebView;   // v0.2.1：留存引用，最小化时挂起 WebView2 省内存
                    // v1.8.x：本地 mod 压缩包拖放 —— 把外部拖放从 WebView2 手里收回来，
                    // 由 WPF 窗口这一层接（只有 WPF 拿得到真实磁盘路径；网页侧 DataTransfer
                    // 只有 File 对象，几百 MB 的包不可能走 JS interop 转字节）。
                    // 见 HookLocalPackDrop 的说明与 OnWindowDrop。
                    HookLocalPackDrop(args.WebView);
                    // 未渲染帧的兜底色默认是白色：最小化恢复/可见性切换的瞬间会先闪白再出
                    // 内容（浅色主题下是"白→内容"跳变）。设为 shell 主题色后，
                    // 任何"还没内容"的帧都是界面本来的浅色，恢复全程无色跳。
                    args.WebView.DefaultBackgroundColor =
                        System.Drawing.Color.FromArgb(0xFF, 0xF3, 0xF6, 0xFB);
                    // v1.7.37：缩略图走虚拟主机短 URL（https://junigrid-assets/xxx.png）。
                    // 以前每张封面都是 data URI 塞进 Blazor 树，进页面要 diff/解码几百 KB
                    // base64，封面才慢慢亮起来。映射到磁盘缓存目录后浏览器自己缓存图片。
                    MapAssetThumbHost(args.WebView.CoreWebView2);
                    PackThumbService.RemapThumbHost = () =>
                    {
                        try
                        {
                            if (_wv2?.CoreWebView2 is { } core)
                                MapAssetThumbHost(core);
                        }
                        catch { }
                    };
                    args.WebView.CoreWebView2.WebMessageReceived += (_, e) =>
                    {
                        try
                        {
                            var msg = e.TryGetWebMessageAsString();
                            if (msg == "ui-ready")
                            {
                                App.NotifyUiReady();
                                ProbeJsApiAsync();   // v1.3.51：确认页面跑的是新 JS
                            }
                            else if (msg is not null && msg.StartsWith("click:", StringComparison.Ordinal))
                            {
                                // v1.3.17 点击探针：JS 在 document 捕获阶段发的，比任何
                                // stopPropagation 都早。与 MainLayout 的 [Click] blazor 配对：
                                // 只有 dom 没有 blazor ⇒ 事件没送进 .NET；两个都没有 ⇒ 点击没落到页面。
                                if (provider.GetRequiredService<ConfigService>().Current.UiClickProbe)
                                    AppLog.Info("Click",
                                        "dom  " + msg.Substring(6) + " t=" + DateTime.Now.ToString("HH:mm:ss.fff"));
                            }
                        }
                        catch { }
                    };
                    // ⚠ 这里不要再挂 NewWindowRequested 自己去开浏览器：WPF 版
                    // BlazorWebView 内部已经挂了一个（Microsoft.AspNetCore.Components.WebView.Wpf
                    // 里的 CoreWebView2_NewWindowRequested），target=_blank 就是它用
                    // UseShellExecute 交给系统默认浏览器的。v1.3.1 曾在这里补过一次，
                    // 结果每个图标点一下开两个网站（两个处理器各开一次，实测同一次点击
                    // 发出两条顶层导航、间隔 ~9ms），现已移除。
                    // v1.0.9：WebView2 子进程崩溃自愈 —— 渲染进程挂掉时 Reload 重启它，
                    // 浏览器进程挂掉时记录日志（此时只能整窗重建，先保证不无声死掉）
                    args.WebView.CoreWebView2.ProcessFailed += (_, pf) =>
                    {
                        try
                        {
                            Log($"WebView2 进程失败: kind={pf.ProcessFailedKind}, exitCode={pf.ExitCode}, reason={pf.FailureSourceModulePath}");
                            if (pf.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive
                                || pf.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited)
                            {
                                Dispatcher.BeginInvoke(() =>
                                {
                                    try { args.WebView.CoreWebView2.Reload(); Log("WebView2 渲染进程已 Reload 恢复"); }
                                    catch (Exception rex) { Log("Reload 恢复失败: " + rex.Message); }
                                });
                            }
                        }
                        catch (Exception pex) { Log("ProcessFailed 处理异常: " + pex.Message); }
                    };
                }
                catch (Exception ex) { Log("WebMessageReceived hook failed: " + ex.Message); }
            };

            // 主窗的出场由 SplashWindow 统一接管，这里不再做 Opacity 淡入淡出。
            // 之前 Loaded 里 Opacity=0+淡入，会被某种第二次 Loaded/切换再次置 0，
            // 导致主窗虽 Visible 却全透明——表现为“主界面不出现、进程却活着”。
            // 去掉那段淡入：主窗默认全不透明显示。

            // 无边框窗口最小化的"影残"修复
            // 最小化到任务栏后，WPF 主窗口虽已收起，但无边框窗口 + WebView2 的
            // 渲染宿主窗口（独立的 Chrome_Widget HWND）不一定会跟着一并从屏幕撤下，
            // 会在桌面层残留一个"不可见的可命中窗口"，把鼠标点击吃掉
            // （现象：最小化后只有桌面/桌面图标点不动，应用/开始/任务栏正常）。
            // 这里在进入 Minimized 时强制把 WebView2 宿主隐藏（不再驻留屏幕），
            // 还原时再恢复可见，杜绝该残留命中区。
            //
            // 恢复闪烁修复（v1.0.9）：此前恢复时 WebView 要延迟 60ms 才显示，
            // 期间露出窗口底色；WebView2 又被 TrySuspendAsync 挂起，Resume 后
            // 渲染器要几百毫秒才产出新帧，未渲染帧按默认白色呈现 ——
            // 黑一闪 → 白一闪 → 内容，就是"一闪一闪"。现在：
            // ① 窗口底色与 WebView2 DefaultBackgroundColor 都 = 浅色主题色；
            // ② 恢复时立即显示 WebView（不再等待）；
            // ③ 只用 MemoryUsageTargetLevel Low/Normal 省内存（官方文档明确
            //    不许与 TrySuspendAsync/Resume 混用），不中断帧呈现 ——
            //    恢复瞬间直接重现最小化前的最后一帧，全程无色跳。
            StateChanged += (_, e2) =>
            {
                var isMin = WindowState == System.Windows.WindowState.Minimized;
                // 先同步告诉 UI 层「窗口不可见了」：WebView 一旦 Collapsed，
                // 任何 StateHasChanged 都会挂在渲染批次上（实机卡过 150 秒，见 AppUiState 注释），
                // 所以这个标记必须在隐藏 WebView 之前落地。
                Services.AppUiState.SetWindowVisible(!isMin);
                Dispatcher.BeginInvoke(() =>
                {
                    var target = isMin ? Visibility.Collapsed : Visibility.Visible;
                    if (blazorWebView.Visibility == target) return;
                    try { blazorWebView.Visibility = target; }
                    catch (Exception ex) { Log("WebView 可见性同步异常: " + ex.Message); }
                    if (isMin)
                        EnterLowMemoryMode();
                    else
                        ExitLowMemoryMode();
                });
            };

            // ---- 关闭淡出（打开淡入移除，避免 Opacity=0 让主窗透明不可见） ----
            Closing += (_, e) =>
            {
                if (_closing) return;
                _closing = true;
                e.Cancel = true;
                var fadeOut = new System.Windows.Media.Animation.DoubleAnimation(
                    Opacity, 0, new Duration(TimeSpan.FromMilliseconds(180)))
                {
                    EasingFunction = new System.Windows.Media.Animation.CubicEase
                    { EasingMode = System.Windows.Media.Animation.EasingMode.EaseIn }
                };
                fadeOut.Completed += (_, _) => Close();
                BeginAnimation(OpacityProperty, fadeOut);
            };

            // v1.3.43：启动就把安装服务建出来 —— 它构造函数里订阅了「网页登录成功」事件，
            // 用来把「因内置网页没登录而失败」的任务自动重跑。懒加载会让这个订阅在
            // 用户第一次下载之前根本不存在（实测：只进设置页登录，回调一次都没触发）。
            _ = provider.GetRequiredService<InstallService>();

            // 如果这次启动本身就是被 nxm:// 链接拉起的，现在 DI 好了，交给安装服务
            if (App.PendingNxmLink is { } pending)
            {
                App.PendingNxmLink = null;
                _ = provider.GetRequiredService<InstallService>().HandleNxmLinkAsync(pending);
            }

            if (!File.Exists(wwwrootPath))
            {
                System.Windows.MessageBox.Show(
                    $"关键文件缺失！\n\nwwwroot/index.html 没有被打包到:\n{wwwrootPath}\n\n" +
                    "这就是白屏的原因。请检查 csproj 是否正确包含 wwwroot 文件夹。",
                    "JuniGrid 诊断", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            Log($"CRASH: {ex}");
            System.Windows.MessageBox.Show(
                $"JuniGrid 初始化失败\n\n{ex.Message}\n\n完整日志: {LogPath}",
                "启动错误", MessageBoxButton.OK, MessageBoxImage.Error);
            throw;
        }
    }

    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;
    private const int DWMWCP_DONOTROUND = 1;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    // ── 自绘窗口圆角 ────────────────────────────────────────────────
    // 为什么不交给 DWM：DWMWCP_ROUND 的系统圆角在 150% 缩放下也只有约 8 物理像素
    // （2026-11-29 实测：截图上弧线只跨 8px），CSS 把 border-radius 从 10 改到 16
    // 完全看不出变化 —— 圆角是操作系统裁的，跟样式无关。想更大只能自己裁窗口区域。
    // 代价：区域裁剪是一位的，边缘没有抗锯齿。所以半径别开太大，20 DIP 是折中。
    // 必须同时把 DWM 圆角关掉，否则系统那 8px 会盖在自裁区域里面，等于没改。
    private const double CornerRadiusDip = 20;

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateRoundRectRgn(
        int left, int top, int right, int bottom, int widthEllipse, int heightEllipse);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool redraw);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    /// <summary>按当前 DPI 把窗口裁成圆角矩形；最大化时清除区域（否则四个角会露出桌面）。</summary>
    private void ApplyCornerRegion()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            if (WindowState == WindowState.Maximized)
            {
                SetWindowRgn(hwnd, IntPtr.Zero, true);
                return;
            }

            var src = HwndSource.FromHwnd(hwnd);
            var scale = src?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            int w = (int)Math.Round(ActualWidth * scale);
            int h = (int)Math.Round(ActualHeight * scale);
            if (w <= 0 || h <= 0) return;

            int r = (int)Math.Round(CornerRadiusDip * scale);
            var rgn = CreateRoundRectRgn(0, 0, w + 1, h + 1, r * 2, r * 2);
            if (rgn == IntPtr.Zero) return;
            // 成功时区域归系统所有（后续替换时由系统释放），失败才自己删
            if (SetWindowRgn(hwnd, rgn, true) == 0) DeleteObject(rgn);
        }
        catch { }
    }

    // Win32 窗口状态命令（对无边框窗口最小化最可靠）。
    // 无边框（WindowStyle=None + CaptionHeight=0）时 WindowState.Minimized
    // 在部分系统上不会真正把窗口从屏幕撤掉，会残留一个透明交互窗口，
    // 把下面的桌面鼠标点拦截（最小化后原区域点不动）。用 ShowWindow
    // 强制系统级最小化，会连同 WebView 子窗口一起正确处理。
    // ══════════════════════════════════════════════════════════════
    // v1.8.x：本地 mod 压缩包拖放（OLE drop target 直接接管 HWND）
    // ══════════════════════════════════════════════════════════════
    // 为什么必须在 WPF 层接：网页侧的 DataTransfer 只暴露 File 对象、不暴露磁盘路径，
    // 而一个 mod 包动辄几十上百 MB，不可能走 JS interop 转字节。
    //
    // 为什么不用 WPF 的 AllowDrop/Drop 事件（2026-10-21 实机证伪 + 窗口属性实测）：
    // Composition 宿主在主窗里只建了一个 0×0 的 Chrome_WidgetWin_0 子窗（不盖客户区）；
    // 主窗 HWND 上的 OleDropTargetInterface 属性指向的是旧构建自己开 Window.AllowDrop
    // 时 WPF 注册的 target（vtable 在 coreclr 托管 thunk）。WPF 的 target 以命中元素
    // 的 AllowDrop 为准：光标下是 WebView2 控件，它没开，DragEnter 直接判 None ——
    // 窗口上的 DragEnter/Drop 一次都不会触发，光标全程禁止。
    //
    // 现在的做法：初始化完成后 RevokeDragDrop 摘掉既有 target，RegisterDragDrop
    // 换上我们自己的（WindowFileDropTarget），不经过 WPF 的命中判定。1s/3s、
    // 导航完成、窗口重新激活时各补一次注册，兜住迟到/重注册的竞态。

    private WindowFileDropTarget? _dropTarget;
    private bool _dropHooked;
    private IntPtr _dropTargetProp;          // 我们注册后 OLE 写在主窗上的 target 指针
    private System.Windows.Threading.DispatcherTimer? _dropWatch;

    // ---- v1.3.15：UI 卡顿探针 ----
    // 用户报「下载/删除时卡死」时，肉眼和截图都定位不到是哪一段在占渲染线程。
    // 这里挂一个 200ms 的 DispatcherTimer：两次回调间隔一旦明显超标，就说明
    // 这中间有同步活把 UI 线程占住了，直接把 gap 写进日志。
    // 成本是每秒 5 次空回调（微秒级）；Warn 只进内存缓冲，不同步落盘。
    private System.Windows.Threading.DispatcherTimer? _jankProbe;
    private long _jankLastTick;
    private TimeSpan _jankLastGc;
    private const int JankTickMs = 200;
    // v1.3.18：450 → 300。450 只抓得到"整段冻住"，而用户报的"发木"其实是
    // 一连串 300~400ms 的小卡，每一拍都够让你在按下按钮的那一下丢掉反馈。
    // 低到 300 又不会把 GC 抖动当卡顿。
    private const int JankReportMs = 300;

    private void StartUiJankProbe()
    {
        if (_jankProbe is not null) return;
        _jankLastTick = Environment.TickCount64;
        _jankProbe = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(JankTickMs),
        };
        // v1.3.28：GC 暂停增量。阻塞式 GC 会停掉包括 UI 线程在内的所有托管线程，
        // 探针看到的 gap 和「有段代码在同步跑」长得一模一样。把这段扣掉才能分清
        // 「我们自己的活慢」还是「堆压力大」，否则永远只能写「无可归因段」。
        _jankLastGc = GC.GetTotalPauseDuration();
        _jankProbe.Tick += (_, _) =>
        {
            var now = Environment.TickCount64;
            var prev = _jankLastTick;
            var gap = now - prev;
            _jankLastTick = now;
            var gcNow = GC.GetTotalPauseDuration();
            var gcMs = (gcNow - _jankLastGc).TotalMilliseconds;
            _jankLastGc = gcNow;
            if (gap < JankReportMs) return;
            // v1.3.28：归因改成读 PerfScope 的真实标记。原来那句「前一条 Perf/Download
            // 日志就是嫌疑段」是拿日志顺序猜的，实测三次启动期超时全被它指到了下载头上，
            // 而当时线程其实卡在目录迁移/配置解析里 —— 那段的慢从不写 Perf 日志。
            var gcNote = gcMs >= gap * 0.5
                ? $"其中 GC 暂停 {gcMs:F0}ms（{GC.CollectionCount(2)} 次 gen2 累计）"
                : $"GC 仅 {gcMs:F0}ms ⇒ 非 GC";
            AppLog.Warn("Perf", $"UI 线程被占住 {gap}ms · {Services.PerfScope.Describe(prev)} · {gcNote}");
        };
        _jankProbe.Start();
    }

    /// <summary>WebView2 初始化完成后调用：摘掉它的 OLE 拖放目标，换上我们的。</summary>
    private void HookLocalPackDrop(Microsoft.Web.WebView2.Wpf.WebView2CompositionControl webView)
    {
        try
        {
            // 让 WebView2 自己对"外部拖放"失去兴趣（它的 target 马上会被摘掉；
            // 万一哪天又被它注册回来，这个开关保证它拒绝而不是吞掉）。
            webView.AllowExternalDrop = false;
        }
        catch (Exception ex) { Log("关掉 WebView2 外部拖放失败: " + ex.Message); }

        if (_dropHooked) return;
        _dropHooked = true;

        _dropTarget = new WindowFileDropTarget(
            show => Dispatcher.BeginInvoke(() => { if (show) ShowDropHint(); else ResetDropHint(); }),
            files => Dispatcher.BeginInvoke(() => OnFilesDropped(files)),
            line => Log(line));

        RegisterOurDropTarget("init");
        // 竞态兜底：WebView2 的初始化收尾可能晚于本事件，各再查一次。
        ScheduleDropTargetRetry(TimeSpan.FromSeconds(1), "retry1");
        ScheduleDropTargetRetry(TimeSpan.FromSeconds(3), "retry3");

        // 导航/重新激活后 WebView2 有可能把 target 注册回来。这里只「查」不「换」：
        // 指针还是我们的就什么都不做 —— 每次激活都 Revoke+Register 会在拖拽刚进入时
        // 把 target 摘掉，正是「有时候光标是禁止符」的来源。
        try
        {
            webView.CoreWebView2.NavigationCompleted += (_, _) =>
                Dispatcher.BeginInvoke(() => EnsureOurDropTarget("NavigationCompleted"));
        }
        catch (Exception ex) { Log("[drop] 挂 NavigationCompleted 失败: " + ex.Message); }
        Activated += (_, _) => EnsureOurDropTarget("Activated");

        // 1s 看门狗：读窗口属性判断 target 有没有被换掉；顺带清掉子窗上可能迟到的 target。
        _dropWatch = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _dropWatch.Tick += (_, _) => EnsureOurDropTarget("watch");
        _dropWatch.Start();

        Deactivated += (_, _) => _dropTarget?.ForceLeave();   // 切走时强制收蒙层，防卡死
        Log("本地包拖放：OLE drop target 接管已发起");
    }

    private void ScheduleDropTargetRetry(TimeSpan delay, string reason)
    {
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = delay };
        timer.Tick += (_, _) => { timer.Stop(); EnsureOurDropTarget(reason); };
        timer.Start();
    }

    /// <summary>只读窗口上的 <c>OleDropTargetInterface</c>：还是我们注册的那个就跳过，
    /// 只有被换掉/被摘掉才重新接管。拖拽进行中绝不 Revoke（会打断 OLE 会话）。</summary>
    private void EnsureOurDropTarget(string reason)
    {
        if (_dropTarget is null) return;
        if (_dropTarget.IsDragging) return;   // 拖拽进行中绝不 Revoke（会打断 OLE 会话）
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            var current = WindowFileDropTarget.GetDropTargetPointer(hwnd);
            if (current != _dropTargetProp || current == IntPtr.Zero)
            {
                Log($"[drop] {reason}: target 指针 0x{_dropTargetProp:X} → 0x{current:X}，重新接管");
                RegisterOurDropTarget(reason);
            }
            // 只读检查，不在这里碰 OLE：原生文件对话框打开期间，任何 Revoke/Register
            // 都可能与它的 Shell OLE 会话抢锁（表现就是“点从本地文件安装后卡住”）。
        }
        catch (Exception ex) { Log($"[drop] {reason} 检查异常: {ex.Message}"); }
    }

    /// <summary>摘掉主窗既有 target，换上我们的；顺手摘掉子窗上的（有则摘，没有是常态）。
    /// <para>2026-10-21 实测：主窗 HWND 有 <c>OleDropTargetInterface</c> 属性、0×0 的
    /// <c>Chrome_WidgetWin_0</c> 子窗没有 —— 旧 WPF AllowDrop 路线失败是命中元素
    /// （WebView2 控件）没开 AllowDrop，不是子窗截胡。日志保留 revoke/register 的
    /// HRESULT 与子窗清单，下一轮实机可直接判读。</para></summary>
    private void RegisterOurDropTarget(string reason)
    {
        if (_dropTarget is null) return;
        if (_dropTarget.IsDragging)
        {
            Log($"[drop] {reason}: 拖拽进行中，跳过重注册");
            return;
        }
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) { Log($"[drop] {reason}: HWND=0"); return; }
            int oleHr = WindowFileDropTarget.OleInitialize(IntPtr.Zero);   // 已初始化返回 S_FALSE，无害
            int revokeHr = WindowFileDropTarget.RevokeDragDrop(hwnd);      // 有则摘，没有报 NOTREGISTERED
            int regHr = WindowFileDropTarget.RegisterDragDrop(hwnd, _dropTarget);
            _dropTargetProp = WindowFileDropTarget.GetDropTargetPointer(hwnd);
            Log($"[drop] {reason}: ole={WindowFileDropTarget.HrName(oleHr)} " +
                $"revoke(main)={WindowFileDropTarget.HrName(revokeHr)} " +
                $"register={WindowFileDropTarget.HrName(regHr)} prop=0x{_dropTargetProp:X}");

            var children = WindowFileDropTarget.RevokeChildDropTargets(hwnd);
            if (children.Count == 0) Log($"[drop] {reason}: 无子 HWND");
            foreach (var c in children)
                Log($"[drop] {reason}: child hwnd=0x{c.Hwnd:X} class={c.ClassName} " +
                    $"{c.Width}x{c.Height} vis={c.Visible} revoke={WindowFileDropTarget.HrName(c.RevokeHr)}");
        }
        catch (Exception ex) { Log($"[drop] {reason} 异常: {ex.Message}"); }
    }

    /// <summary>松手后拿到路径。粗筛在这一层做完：拖进来的如果是文件夹或 .txt，
    /// 根本不该跳到 Mod 管理页、更不该开任务。</summary>
    private void OnFilesDropped(string[] dropped)
    {
        if (dropped.Length == 0) return;
        var packs = InstallService.FilterLocalPacks(dropped);
        if (packs.Count == 0)
        {
            Log($"拖放的 {dropped.Length} 个条目里没有可用压缩包");
            NotifyDroppedNothing(dropped.Length);
            return;
        }
        Log($"拖入 {packs.Count} 个本地包");
        App.Services?.GetService<LocalPackDelivery>()?.Deliver(packs);
    }

    // 拖放蒙层的颜色：前端回传 "mode|实际强调色"。
    // system（默认）主题是中性黑白，蒙层用白色；命名主题才用其强调色。
    private static readonly System.Windows.Media.Color DropHintNeutral =
        System.Windows.Media.Color.FromRgb(0xF3, 0xF6, 0xFB);
    private System.Windows.Media.Color _dropAccent = DropHintNeutral;

    /// <summary>前端 applyAccent 之后调用，参数是 "mode|强调色"。
    /// 默认/system 模式取 <see cref="DropHintNeutral"/>（黑白主题），其余取强调色。</summary>
    public static void ApplyAccent(string? info)
    {
        var w = Application.Current?.MainWindow as MainWindow;
        if (w is null) return;
        w.Dispatcher.BeginInvoke(() =>
        {
            try
            {
                var raw = (info ?? "").Trim();
                var sep = raw.IndexOf('|');
                var mode = sep > 0 ? raw[..sep] : "system";
                var accentHex = sep > 0 ? raw[(sep + 1)..] : raw;
                var color = string.Equals(mode, "system", StringComparison.OrdinalIgnoreCase)
                    ? DropHintNeutral
                    : System.Windows.Media.ColorConverter.ConvertFromString(accentHex)
                        is System.Windows.Media.Color parsed ? parsed : DropHintNeutral;
                w._dropAccent = color;
                w.RefreshDropHintBrushes();
                Log($"[drop] 蒙层颜色 = #{color.R:X2}{color.G:X2}{color.B:X2} " +
                    $"(mode={mode}, accent={accentHex})");
            }
            catch (Exception ex) { Log("ApplyAccent 失败: " + ex.Message); }
        });
    }

    private void RefreshDropHintBrushes()
    {
        try
        {
            var c = _dropAccent;
            DropHintFrame.BorderBrush = new System.Windows.Media.SolidColorBrush(c);
            DropHintFrame.Background = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromArgb(0x14, c.R, c.G, c.B));
            DropHintIconBg.Background = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromArgb(0x24, c.R, c.G, c.B));
        }
        catch { }
    }

    private void ShowDropHint()
    {
        try
        {
            DropHintTitle.Text = LocService.Tr("松手即安装");
            DropHintSub.Text = LocService.Tr("支持 zip / 7z / rar · mod / 内容包");
            RefreshDropHintBrushes();
            DropHint.Visibility = Visibility.Visible;
        }
        catch { }
    }

    private void ResetDropHint()
    {
        try { DropHint.Visibility = Visibility.Collapsed; } catch { }
    }

    /// <summary>拖进来的东西一个都用不上 —— 交给前端弹 toast（WPF 这边没有 toast 能力）。
    /// 用 ExecuteScriptAsync 直接调全站已有的 toast，不额外造一条通道。</summary>
    private void NotifyDroppedNothing(int count)
    {
        try
        {
            var msg = LocService.Tf("只支持压缩包（zip / 7z / rar），已忽略这 {0} 个文件", count);
            _ = _wv2?.ExecuteScriptAsync(
                $"window.junigridJs && junigridJs.toast({System.Text.Json.JsonSerializer.Serialize(msg)}, 'err')");
        }
        catch { }
    }

    private const int SW_MINIMIZE = 6;

    [DllImport("user32.dll", PreserveSig = true, SetLastError = true)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        Log("OnSourceInitialized (WPF window HWND created)");

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        // 关掉系统圆角（DWMWCP_ROUND 只有 ~8px，且不受 CSS 影响），改由 ApplyCornerRegion 自裁
        int preference = DWMWCP_DONOTROUND;
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref preference, sizeof(int));
        ApplyCornerRegion();
        SizeChanged += (_, _) => ApplyCornerRegion();
        StateChanged += (_, _) => ApplyCornerRegion();
        Log($"window corner region applied ({CornerRadiusDip} DIP)");

        // v1.1.5：启动默认尺寸 = 所在显示器的 77.1% × 72.7%（响应式）。
        // 在 2560×1600 的屏上即 1974×1163 物理像素；DIP 值按 DPI 缩放换算，
        // 其他用户千奇百怪的显示器/缩放比例自动适配。XAML 里的 1600×1000 只是兜底。
        // v1.1.8：尺寸算好后同屏同源算出居中坐标【存起来】——此时窗口还挂在屏外
        // (-32000)，不能直接挪回，否则 Splash 播完前主窗就露出来了；现身时由
        // RevealAtStartupPosition 应用。旧流程在 App.RevealMain 里按创建时的
        // XAML 尺寸(1600×1000)预算位置，尺寸后来变了位置没跟着算 → 打开偏离中心。
        try
        {
            var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(monitor, ref mi))
            {
                var dpiT = HwndSource.FromHwnd(hwnd).CompositionTarget.TransformToDevice;
                var monW = (double)(mi.rcMonitor.Right - mi.rcMonitor.Left);
                var monH = (double)(mi.rcMonitor.Bottom - mi.rcMonitor.Top);
                Width = Math.Max(MinWidth, monW * 0.7711 / dpiT.M11);
                Height = Math.Max(MinHeight, monH * 0.7269 / dpiT.M22);
                // 工作区物理像素 → DIP：WPF 应用 Left/Top 时按窗口当前 DPI 换算回物理，
                // 这里取其逆变换，单屏与同缩放多屏下精确居中
                _startupLeft = mi.rcWork.Left / dpiT.M11
                               + ((mi.rcWork.Right - mi.rcWork.Left) / dpiT.M11 - Width) / 2;
                _startupTop = mi.rcWork.Top / dpiT.M22
                              + ((mi.rcWork.Bottom - mi.rcWork.Top) / dpiT.M22 - Height) / 2;
                _startupCentered = true;
                Log($"startup size = {Width:0}x{Height:0} DIP (monitor {monW:0}x{monH:0} px @ {dpiT.M11:0.00}), centered target ({_startupLeft:0},{_startupTop:0})");
            }
        }
        catch { }

        // 无边框窗口最大化时会超出工作区（约 8px，被系统裁掉），
        // 导致 WebView 底部内容（滚动到底的那几行）被切、滚不完全。
        // 拦截 WM_GETMINMAXINFO，把最大尺寸/位置限制在系统工作区（避开任务栏）。
        var src = HwndSource.FromHwnd(hwnd);
        src?.AddHook(WndProcClampMaximized);
        // v1.1.8：已最大化时跨屏拖动 → DPI 变更，最大化几何需要按新屏重算
        DpiChanged += (_, _) =>
        {
            if (WindowState == System.Windows.WindowState.Maximized)
                VerifyMaximizedPlacement();
        };
        // v1.1.2b：窗口尺寸检查点 —— 到达 1974×1383PX / 1536×864PX 时记录窗口状态
        SizeChanged += OnWindowSizeChanged;
    }

    // ─── v1.1.8：启动现身位置 ───
    // OnSourceInitialized 在窗口还挂在屏外时按【所在显示器】算好的居中坐标（DIP）。
    // 旧流程在 App.RevealMain 里用创建时的 XAML 尺寸（1600×1000）预算位置，而窗口
    // 随后被改成显示器 77.1%×72.7%，尺寸变了位置没跟着算 → 打开整体偏离中心。
    private double _startupLeft, _startupTop;
    private bool _startupCentered;

    /// <summary>App 启动流程现身主窗时调用：挪到所在显示器工作区的正中。</summary>
    public void RevealAtStartupPosition()
    {
        if (_startupCentered)
        {
            Left = _startupLeft;
            Top = _startupTop;
            return;
        }
        // 兜底：按屏居中没算成（GetMonitorInfo 失败等异常路径）—— 用主屏工作区 + 当前实际尺寸
        var wa = SystemParameters.WorkArea;
        Left = wa.Left + (wa.Width - ActualWidth) / 2;
        Top = wa.Top + (wa.Height - ActualHeight) / 2;
    }

    // ─── v1.3.8：揭幕 = logo 卡片弹簧展开成整个界面（Pokopia modal 式）───
    // 展开动画在透明 SplashWindow（WPF 分层窗口）里做：卡片之外就是桌面，展开的是
    // 「真实界面截图」—— 这里负责在 ui-ready 后给视口截一张图交给 splash。
    // 截不到（WebView 未就绪 / 屏外窗口不出帧）返回 null，宿主退回无动画揭幕。
    /// <summary>给当前视口截图（PNG 字节）。主窗此刻仍挂在屏外，Chromium 偶尔会因「窗口被遮挡」
    /// 暂停出帧导致截图超时，所以限时等待。</summary>
    public async Task<byte[]?> CaptureUiSnapshotAsync(int timeoutMs = 1500)
    {
        try
        {
            var core = _wv2?.CoreWebView2;
            if (core is null) { Log("CaptureUiSnapshot: CoreWebView2 未就绪"); return null; }
            using var ms = new MemoryStream();
            var capture = core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, ms);
            var done = await Task.WhenAny(capture, Task.Delay(timeoutMs));
            if (done != capture) { Log($"CaptureUiSnapshot: 超时（{timeoutMs}ms）"); return null; }
            await capture;   // 抛异常即为失败（走下面的 catch）
            var bytes = ms.ToArray();
            Log($"CaptureUiSnapshot: {bytes.Length / 1024} KB");
            return bytes;
        }
        catch (Exception ex)
        {
            Log("CaptureUiSnapshot failed: " + ex.Message);
            return null;
        }
    }

    /// <summary>读页面解析后的真实强调色（--jg-accent，含深色变体 / system 模式）。
    /// 展开前用它校准 splash 背景圆的颜色。ExecuteScriptAsync 返回 JSON 字符串，反序列化后用。</summary>
    public async Task<string?> GetPageAccentAsync()
    {
        try
        {
            var core = _wv2?.CoreWebView2;
            if (core is null) return null;
            var json = await core.ExecuteScriptAsync(
                "(getComputedStyle(document.documentElement).getPropertyValue('--jg-accent')||'').trim()");
            if (string.IsNullOrWhiteSpace(json)) return null;
            var s = System.Text.Json.JsonSerializer.Deserialize<string>(json);
            return (s is { Length: > 6 } && s[0] == '#') ? s.ToUpperInvariant() : null;
        }
        catch { return null; }
    }

    /// <summary>启动现身矩形（DIP，屏幕坐标）：OnSourceInitialized 按所在显示器算好的，供 splash 对位。</summary>
    public Rect StartupRectDIP => new(_startupCentered ? _startupLeft : Left, _startupCentered ? _startupTop : Top, Width, Height);

    /// <summary>
    /// 揭幕结束（splash 撤掉的那一帧）通知网页。
    /// <para>v1.3.15：网页侧已把这一步改成空实现。原因是「揭幕后再让内容淡入」必须有
    /// 一段内容不可见的时间（截图里要藏住才能播），那一段就是用户看到的「启动成功
    /// 还空白好几帧」。现在内容直接进截图，揭幕那一刻界面已完整，不再需要这一声；
    /// 方法保留，作为揭幕完成的信号点。</para>
    /// </summary>
    public void PlayShellEnter()
    {
        try
        {
            var core = _wv2?.CoreWebView2;
            if (core is null) return;
            _ = core.ExecuteScriptAsync(
                "window.junigridJs && window.junigridJs.enterPlay && window.junigridJs.enterPlay();");
        }
        catch (Exception ex) { Log("PlayShellEnter: " + ex.Message); }
    }

    // 把最大化的范围锁定到工作区，消除无边框最大化的底部越界裁切。
    private const int WM_GETMINMAXINFO = 0x0024;
    private const int MONITOR_DEFAULTTONEAREST = 2;
    private IntPtr WndProcClampMaximized(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_GETMINMAXINFO) return IntPtr.Zero;
        // 多显示器：用窗口当前所在屏的工作区（避开任务栏）。
        var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref mi)) return IntPtr.Zero;
        var wa = mi.rcWork;
        var mm = Marshal.PtrToStructure<MINMAXINFO>(lParam);
        // v1.1.8b：ptMaxPosition 的语义是【相对显示器原点的偏移】，不是绝对坐标！
        // （DefWindowProc 会把它再加到显示器原点上。）此前写绝对值 wa.Left/Top：
        // 主屏原点 (0,0) 时绝对==相对碰巧正确；任何副屏上最大化都落在
        // 「原点×2」（平板@(2560,0) 实测 (5120,0)，正好屏外一个屏宽 →「最大化后消失」）。
        // 兜底随后 SetWindowPos 摆正，又会让 Windows 把最大化当手动调整、WPF 同步回
        // Normal → 触发还原逻辑，「点了最大化又缩回去」。改为相对偏移后一次落位正确。
        mm.ptMaxPosition = new POINT32(wa.Left - mi.rcMonitor.Left, wa.Top - mi.rcMonitor.Top);
        mm.ptMaxSize = new POINT32(wa.Right - wa.Left, wa.Bottom - wa.Top);
        mm.ptMaxTrackSize = new POINT32(wa.Right - wa.Left, wa.Bottom - wa.Top);
        // v1.1.5：任务栏【自动隐藏】时 rcWork == 整个显示器，最大化窗口恰好盖满全屏，
        // Windows 会抑制自动隐藏任务栏的边缘唤出（鼠标压底边无效）。此处把最大化
        // 高度减 1 物理像素 —— 窗口不再"恰好盖满全屏"，边缘唤出立即恢复，而这 1px
        // 在视觉上不可见。可见任务栏时 rcWork 本就挖掉了任务栏，不受影响。
        if (AutoHideBottomBarHeight(mi.rcMonitor) is int barH && barH > 0)
        {
            var maxH = Math.Max(0, wa.Bottom - wa.Top - 1);
            mm.ptMaxSize = new POINT32(wa.Right - wa.Left, maxH);
            mm.ptMaxTrackSize = new POINT32(wa.Right - wa.Left, maxH);
        }
        // v1.1.2：拖拽最小尺寸强制 —— hook 里的一切坐标都是物理像素，不要再乘 DPI。
        // 更早版本则根本没设此项，窗口能拖到几百像素宽。
        // v1.2.11：最小尺寸不再随显示器等比 —— 响应式布局已支持窄窗，改为固定小下限，
        // 超小屏让位本屏 95%（见 MonitorMinTrackSize）。
        try
        {
            var (minW, minH) = MonitorMinTrackSize(mi.rcMonitor, GetDpiForWindow(hwnd) / 96.0);
            mm.ptMinTrackSize = new POINT32(minW, minH);
        }
        catch { }
        Marshal.StructureToPtr(mm, lParam, false);
        handled = true;
        return IntPtr.Zero;
    }

    // v1.2.11：本屏拖拽最小尺寸（物理像素）—— 响应式布局（home.css 断点阶梯）已支持窄窗，
    // 下限不再随显示器等比放大：旧的 60%×54% 在 2K 屏上强制最小 1536×864PX，
    // 想把窗口拖小的用户拖不动。下限按 CSS 像素钉死 480×420 再乘本窗缩放 —— 断点媒体查询
    // 读的是 CSS 像素，这样任何 DPI 缩放下最小窗都正好落在布局实测过的最窄档上
    // （固定物理值在 200% 屏上会漏到 350 CSS 宽，比实测下限还窄）。超小屏让位本屏 95%。
    // WndProcClampMaximized 与尺寸检查点日志共用，保证两处口径永远一致。
    private static (int W, int H) MonitorMinTrackSize(RECT32 monitorRect, double scale)
    {
        var w = monitorRect.Right - monitorRect.Left;
        var h = monitorRect.Bottom - monitorRect.Top;
        return ((int)Math.Min(w * 95 / 100.0, Math.Ceiling(480 * scale)),
                (int)Math.Min(h * 95 / 100.0, Math.Ceiling(420 * scale)));
    }



    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT32 { public int X, Y; public POINT32(int x, int y) { X = x; Y = y; } }
    [StructLayout(LayoutKind.Sequential)]
    private struct RECT32 { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT32 rcMonitor;
        public RECT32 rcWork;
        public uint dwFlags;
    }

    // ─── v1.1.5：自动隐藏任务栏检测（最大化 WebView2 底部避让用）───
    private const int ABM_GETAUTOHIDEBAR = 0x0007;
    private const int ABE_BOTTOM = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct APPBARDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public RECT32 rc;
        public IntPtr lParam;
    }

    [DllImport("shell32.dll")]
    private static extern IntPtr SHAppBarMessage(uint dwMessage, ref APPBARDATA pData);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT32 lpRect);

    /// <summary>查询指定显示器底部是否有【自动隐藏】任务栏，返回它的厚度（像素）；
    /// 没有返回 0；查询异常返回 null（调用方按无自动隐藏处理）。</summary>
    private static int? AutoHideBottomBarHeight(RECT32 monitorRect)
    {
        try
        {
            var abd = new APPBARDATA
            {
                cbSize = Marshal.SizeOf<APPBARDATA>(),
                uEdge = (uint)ABE_BOTTOM,
                rc = monitorRect,
            };
            var hBar = SHAppBarMessage(ABM_GETAUTOHIDEBAR, ref abd);
            if (hBar == IntPtr.Zero) return 0;   // 本屏底部没有自动隐藏任务栏
            if (GetWindowRect(hBar, out var r))
                return Math.Max(0, r.Bottom - r.Top);
            return null;
        }
        catch { return null; }
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT32 ptReserved, ptMaxSize, ptMaxPosition, ptMinTrackSize, ptMaxTrackSize;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    // ==================================================================
    // 内置 Nexus 浏览器（主窗口覆盖层）
    // ==================================================================
    private bool _closing;

    // v0.2.1：最小化省内存 —— WebView2 是常驻内存大头（渲染整个 UI 的 Chromium 多进程）。
    // v1.0.9：只切 MemoryUsageTargetLevel Low/Normal（官方给后台窗口的省内存姿态，
    // 文档明确要求与 TrySuspendAsync/Resume 二选一、不得混用）。不再挂起 WebView2：
    // 挂起会停掉帧呈现，恢复时渲染器唤醒要几百毫秒，是"最小化恢复一闪一闪"的主因之一；
    // Low 档同样会把浏览器进程内存大量换出磁盘，且不中断呈现，恢复即显最后一帧。
    // 宿主自身的工作集仍一并换出。
    private Microsoft.Web.WebView2.Wpf.WebView2CompositionControl? _wv2;

    // v1.3.51 诊断：页面一就绪就问一句「新 JS 在不在」。
    // index.html 里的 ?v= 没顶掉时 WebView2 会继续用缓存的旧 JS —— 那种情况下
    // C# 调新加的 junigridJs.* 只会抛「Could not find …」，功能静默失效，日志里毫无痕迹。
    private void ProbeJsApiAsync()
    {
        var core = _wv2?.CoreWebView2;
        if (core is null) return;
        // WebView2 的 ExecuteScriptAsync 只能在 UI 线程上调（换线程直接抛
        // 「调用线程无法访问此对象」），所以走 Dispatcher 而不是 Task.Run。
        _ = Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                var json = await core.ExecuteScriptAsync(
                    "JSON.stringify({" +
                    "longPress: !!(window.junigridJs && window.junigridJs.longPressDragInit)," +
                    "catToggle: !!(window.junigridJs && window.junigridJs.catToggle)," +
                    "dragTarget: !!(window.junigridJs && window.junigridJs.dragTarget)" +
                    "})");
                AppLog.Info("Startup", "[JS] 接口探测: " + json);
            }
            catch (Exception ex)
            {
                AppLog.Warn("Startup", "[JS] 接口探测失败: " + ex.Message);
            }
        });
    }

    private void EnterLowMemoryMode()
    {
        // 注意：CoreWebView2 的 getter 在 WebView2 尚未初始化或浏览器进程已崩溃时
        // 会直接抛异常，必须整体包进 try/catch，否则最小化/还原一瞬间就炸掉 UI 线程
        try
        {
            var core = _wv2?.CoreWebView2;
            if (core is not null)
            {
                try { core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low; }
                catch { /* 旧 WebView2 运行时不支持该属性，跳过 */ }
            }
        }
        catch (Exception ex) { Log("EnterLowMemoryMode 跳过: " + ex.Message); }
        try { Services.MemoryService.TrimWorkingSet(); } catch { }
    }

    private void ExitLowMemoryMode()
    {
        try
        {
            var core = _wv2?.CoreWebView2;
            if (core is null) return;
            try { core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal; }
            catch { /* 同上 */ }
        }
        catch (Exception ex) { Log("ExitLowMemoryMode 跳过: " + ex.Message); }
    }

    // ══════════════════════════════════════════════════════════════
    // v1.1.2：主题切换圆形揭示（CapturePreview 快照 + WPF 挖洞动画）
    // View Transitions 的快照层在 WebView2 合成渲染路径下偶发「整层空白/
    // 渲染器停摆」，无法根治 —— 改用完全普通的绘制路径：
    //   1) CoreWebView2.CapturePreviewAsync 截当前（旧主题）页面；
    //   2) 截图铺在 WebView 上方的覆盖层 Image 里（盖住页面）；
    //   3) 通知 JS 立即（无动画）切到新主题；
    //   4) 覆盖层 OpacityMask 从开关位置挖一个不断变大的圆洞露出新主题；
    //   5) 动画结束摘除覆盖层。两个方向同一段代码，对称且不会白屏。
    // ══════════════════════════════════════════════════════════════
    private static bool _themeRevealing;

    /// <summary>圆形揭示动画时长。</summary>
    public static int ThemeRevealMs = 400;

    /// <summary>由 TitleBar 调用：从 (cssX, cssY)（CSS 像素 = WPF DIP）开始圆形揭示到新主题。</summary>
    public static async Task RevealThemeSwitchAsync(
        double cssX, double cssY, string nextTheme, Func<string, Task> applyThemeJs)
    {
        var app = System.Windows.Application.Current;
        var w = app?.MainWindow as MainWindow;
        if (w is null || MainWindow._themeRevealing)
        {
            await applyThemeJs(nextTheme);   // 正在揭示/无窗口：直接瞬时切换
            return;
        }
        MainWindow._themeRevealing = true;
        try
        {
            var core = w._wv2?.CoreWebView2;
            var overlay = w.ThemeRevealOverlay;
            if (core is null || overlay is null)
            {
                await applyThemeJs(nextTheme);   // 兜底：无法截图时瞬时切换
                return;
            }

            // 1. 截当前（旧主题）页面
            using var ms = new System.IO.MemoryStream();
            await core.CapturePreviewAsync(
                Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, ms);
            ms.Position = 0;
            var bmp = new System.Windows.Media.Imaging.BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();   // 跨线程可用

            // 2. 覆盖层铺旧画面（盖住页面）
            overlay.Source = bmp;
            overlay.Visibility = Visibility.Visible;

            // 3. 页面立即（无动画）切到新主题，并让宿主底色跟随
            await applyThemeJs(nextTheme);
            ApplyShellTheme(nextTheme == "dark");
            await Task.Delay(60);   // 给新主题至少一帧绘制时间

            // 4. OpacityMask 从开关位置挖圆洞（洞内透明露出新主题，洞外不透明旧画面）
            double wd = overlay.ActualWidth, ht = overlay.ActualHeight;
            if (wd < 1 || ht < 1)
            {
                await applyThemeJs(nextTheme);
                return;
            }
            double endR = Math.Sqrt(
                Math.Pow(Math.Max(cssX, wd - cssX), 2) +
                Math.Pow(Math.Max(cssY, ht - cssY), 2));
            var brush = new System.Windows.Media.RadialGradientBrush
            {
                MappingMode = System.Windows.Media.BrushMappingMode.Absolute,
                Center = new System.Windows.Point(cssX, cssY),
                GradientOrigin = new System.Windows.Point(cssX, cssY)
            };
            System.Windows.Media.Animation.DoubleAnimation anim;
            if (nextTheme == "dark")
            {
                // 明变暗：旧浅色截图【只显示在以开关为圆心的收缩圆内】（圆外透明，
                // 露出已翻转的真实暗色页面）—— 圆半径从全屏收缩到 0，
                // 白色随圆缩回开关，四周先入夜，与官网「浅色向按钮收回」一致
                brush.GradientStops.Add(new System.Windows.Media.GradientStop(
                    System.Windows.Media.Colors.Black, 0.0));
                brush.GradientStops.Add(new System.Windows.Media.GradientStop(
                    System.Windows.Media.Colors.Black, 0.985));
                brush.GradientStops.Add(new System.Windows.Media.GradientStop(
                    System.Windows.Media.Colors.Transparent, 1.0));
                brush.RadiusX = endR;
                brush.RadiusY = endR;
                overlay.OpacityMask = brush;
                anim = new System.Windows.Media.Animation.DoubleAnimation(
                    endR, 0.001, TimeSpan.FromMilliseconds(ThemeRevealMs))
                {
                    EasingFunction = new System.Windows.Media.Animation.CubicEase
                    {
                        EasingMode = System.Windows.Media.Animation.EasingMode.EaseIn
                    }
                };
            }
            else
            {
                // 变亮：旧暗色截图铺满，圆洞从开关扩大露出新浅色页面
                //（浅色从按钮处向四周发散）
                brush.GradientStops.Add(new System.Windows.Media.GradientStop(
                    System.Windows.Media.Colors.Transparent, 0.0));
                brush.GradientStops.Add(new System.Windows.Media.GradientStop(
                    System.Windows.Media.Colors.Transparent, 0.985));
                brush.GradientStops.Add(new System.Windows.Media.GradientStop(
                    System.Windows.Media.Colors.Black, 1.0));
                brush.RadiusX = 0.001;
                brush.RadiusY = 0.001;
                overlay.OpacityMask = brush;
                anim = new System.Windows.Media.Animation.DoubleAnimation(
                    0.001, endR, TimeSpan.FromMilliseconds(ThemeRevealMs))
                {
                    EasingFunction = new System.Windows.Media.Animation.CubicEase
                    {
                        EasingMode = System.Windows.Media.Animation.EasingMode.EaseIn
                    }
                };
            }
            var tcs = new TaskCompletionSource();
            anim.Completed += (_, _) => tcs.TrySetResult();
            brush.BeginAnimation(System.Windows.Media.RadialGradientBrush.RadiusXProperty, anim);
            brush.BeginAnimation(System.Windows.Media.RadialGradientBrush.RadiusYProperty, anim);
            await tcs.Task;

            // 5. 清理
            overlay.OpacityMask = null;
            overlay.Source = null;
            overlay.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            Log("主题圆形揭示失败，回退为瞬时切换: " + ex.Message);
            try { await applyThemeJs(nextTheme); } catch { }
        }
        finally
        {
            var w2 = app?.MainWindow as MainWindow;
            if (w2 is not null)
            {
                MainWindow._themeRevealing = false;
                var o = w2.ThemeRevealOverlay;
                if (o is not null)
                {
                    o.OpacityMask = null;
                    o.Source = null;
                    o.Visibility = Visibility.Collapsed;
                }
            }
        }
    }

    /// <summary>Blazor 页面调这里：在主窗口内打开 Nexus 浏览覆盖层。</summary>
    public static void OpenNexusOverlay(string url) => OpenExternalUrl(url);

    /// <summary>
    /// 用系统默认浏览器打开外链。WebView2 里 target=_blank 的行为不可靠（可能把整个应用
    /// 导航走），所以页面上的外链入口统一走这里。
    /// </summary>
    public static void OpenExternalUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return;
        try
        {
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex) { Log("打开系统浏览器失败: " + ex.Message); }
    }

    // ─── v1.1.5/v1.1.8：窗口尺寸策略 ───
    // 启动即窗口化、按所在屏 77.1%×72.7% 居中现身（见 OnSourceInitialized/RevealAtStartupPosition）；
    // 拖拽最小尺寸按 CSS 像素钉死 480×420 再乘本窗缩放（超小屏让位本屏 95%，见 MonitorMinTrackSize）。
    // 从最大化点「还原」时恢复到所在屏工作区的 77.1%×72.6%，不用系统 RestoreBounds
    // 里记的旧尺寸（那可能是很久之前随手拖出来的小窗，还原出来突兀）。
    private bool _wasMaximized;

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == System.Windows.WindowState.Maximized)
        {
            _wasMaximized = true;
            VerifyMaximizedPlacement();
            return;
        }
        if (WindowState == System.Windows.WindowState.Normal && _wasMaximized)
        {
            _wasMaximized = false;
            // 还原动画期间直接改尺寸会被状态机打回，调度到本布局拍之后执行
            Dispatcher.BeginInvoke(new Action(() =>
            {
                // v1.1.2c：还原尺寸（开源通用）—— 按【工作区比例】锁定，而非固定物理像素。
                // 校准基准：2560×1528 工作区上为 1974×1110PX（16:9），即宽 77.1%、高 72.6%。
                // 任何分辨率/缩放下都占工作区相同比例：作者屏上精确 1974×1110PX；
                // 1080p 小屏自动等比缩小不裁剪；4K 大屏等比放大保持观感一致（主流软件行为）。
                // v1.1.8：工作区取自【窗口实际所在屏】（MonitorFromWindow + GetMonitorInfo，
                // 物理像素，无需 DPI 换算）—— 原用 SystemParameters.WorkArea 只描述主屏，
                // 副屏上最大化后还原会按主屏算尺寸（偏小）、越界判断还会把窗口拽回主屏。
                var hwnd = new WindowInteropHelper(this).Handle;
                var dpi = hwnd != IntPtr.Zero ? (int)GetDpiForWindow(hwnd) : 96;
                if (dpi <= 0) dpi = 96;
                var scale = dpi / 96.0;
                double waPhysW, waPhysH, waLeft, waTop;
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (hwnd != IntPtr.Zero && GetMonitorInfo(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), ref mi))
                {
                    waPhysW = mi.rcWork.Right - mi.rcWork.Left;
                    waPhysH = mi.rcWork.Bottom - mi.rcWork.Top;
                    waLeft = mi.rcWork.Left;
                    waTop = mi.rcWork.Top;
                }
                else
                {
                    // 兜底：取不到所在屏（理论不发生）—— 退回主屏工作区
                    var wa = SystemParameters.WorkArea;
                    waPhysW = wa.Width * scale;
                    waPhysH = wa.Height * scale;
                    waLeft = wa.Left * scale;
                    waTop = wa.Top * scale;
                }

                var physW = Math.Min(waPhysW - 16, Math.Max(400.0, waPhysW * (1974.0 / 2560.0)));
                var physH = Math.Min(waPhysH - 16, Math.Max(300.0, waPhysH * (1110.0 / 1528.0)));

                Width = Math.Max(MinWidth, Math.Round(physW / scale));
                Height = Math.Max(MinHeight, Math.Round(physH / scale));
                _restoreTargetPhysW = physW;   // 供尺寸检查点比对（本屏的还原期望尺寸）
                _restoreTargetPhysH = physH;

                // 还原位置越界兜底（同一块屏的工作区，物理像素）—— Normal 位置若还停在
                // 屏外挂载的 -32000 附近（旧版本启动时留下的），还原后窗口整个在屏幕外，
                // 表现为"窗口消失"。
                var leftPhys = Left * scale;
                var topPhys = Top * scale;
                if (leftPhys < waLeft - 100 || leftPhys + Width * scale > waLeft + waPhysW + 100
                    || topPhys < waTop - 100 || topPhys + Height * scale > waTop + waPhysH + 100)
                {
                    Left = Math.Round((waLeft + (waPhysW - Width * scale) / 2) / scale);
                    Top = Math.Round((waTop + (waPhysH - Height * scale) / 2) / scale);
                }
                Log($"[还原] 所在屏工作区 {waPhysW:F0}×{waPhysH:F0}PX 的 77.1%×72.6%（={physW:F0}×{physH:F0}PX）→ 实际 " +
                    $"Width={Width:F0} Height={Height:F0} DIP = {Width * scale:F0}×{Height * scale:F0}PX (dpi={dpi}, scale={scale:0.##})");
                // v1.1.2c：检查点必然记录（SizeChanged 版本可能因布局时序漏触发）
                Log($"[尺寸检查点] ★ 到达还原标准尺寸（本屏期望 {physW:F0}×{physH:F0}PX，" +
                    $"实际 {Width * scale:F0}×{Height * scale:F0}PX，Width={Width:F0} Height={Height:F0} DIP，" +
                    $"dpi={dpi}，WindowState={WindowState}，Left={Left:F0} Top={Top:F0}）");
            }));
        }
    }

    // 本屏还原期望尺寸（物理像素），由还原逻辑写入，供尺寸检查点比对
    private double _restoreTargetPhysW, _restoreTargetPhysH;

    // ─── v1.1.8：最大化落位保险丝 ───
    // 两层问题、一道兜底：
    // ① 无 manifest 时进程是 System DPI 感知，副屏坐标被系统虚拟化，最大化直接
    //    落到屏外整整一个屏宽（实测 (5120,0)）→ app.manifest 切 PerMonitorV2 根治；
    // ② PMv2 下跨屏（拖到 DPI 不同的副屏立刻最大化）存在 WM_DPICHANGED 与
    //    SC_MAXIMIZE 的竞态：最大化消息按旧 DPI 环境处理，几何被按新旧 DPI 比例
    //    缩放（实测落 (1707,0) 尺寸÷1.5，卡在主屏右缘）。
    // 兜底：最大化落定后若几何 ≠ 本屏工作区，强制摆正。双段检查覆盖竞态：
    // 布局拍后一次 + 120ms 后（DPI 变更落定）复查一次。
    private void VerifyMaximizedPlacement()
    {
        Dispatcher.BeginInvoke(() => CheckMaximizedGeometry());
        var t = new System.Windows.Threading.DispatcherTimer
        { Interval = TimeSpan.FromMilliseconds(120) };
        t.Tick += (_, _) => { t.Stop(); CheckMaximizedGeometry(); };
        t.Start();
    }

    private void CheckMaximizedGeometry()
    {
        try
        {
            if (WindowState != System.Windows.WindowState.Maximized) return;
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var r)) return;
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), ref mi)) return;
            // 目标几何与 WM_GETMINMAXINFO hook 完全同口径：工作区 + 自动隐藏任务栏 1px 让位
            var barH = AutoHideBottomBarHeight(mi.rcMonitor);
            var targetW = mi.rcWork.Right - mi.rcWork.Left;
            var targetH = mi.rcWork.Bottom - mi.rcWork.Top - (barH > 0 ? 1 : 0);
            var off = Math.Abs(r.Left - mi.rcWork.Left) > 2 || Math.Abs(r.Top - mi.rcWork.Top) > 2
                   || Math.Abs(r.Right - r.Left - targetW) > 2 || Math.Abs(r.Bottom - r.Top - targetH) > 2;
            if (!off) return;
            Log($"[最大化兜底] 窗口 ({r.Left},{r.Top})-({r.Right},{r.Bottom}) ≠ 所在屏工作区 " +
                $"({mi.rcWork.Left},{mi.rcWork.Top}) {targetW}×{targetH} → 强制摆正");
            SetWindowPos(hwnd, IntPtr.Zero,
                mi.rcWork.Left, mi.rcWork.Top, targetW, targetH,
                SWP_NOZORDER | SWP_NOACTIVATE);
        }
        catch (Exception ex) { Log("最大化落位检查失败: " + ex.Message); }
    }

    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int X, int Y, int cx, int cy, uint uFlags);

    // v1.1.2b：用户要求 —— 窗口到达规定尺寸时记录状态。
    // 还原尺寸检查点 = 本屏还原期望值（2560×1528 参考屏上即 1974×1110PX）；
    // 最小尺寸检查点 = 本屏最小尺寸（工作区 43%×42.5%，与拖拽下限同口径）。
    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            var dpi = (int)GetDpiForWindow(hwnd);
            if (dpi <= 0) return;
            var scale = dpi / 96.0;
            var pw = ActualWidth * scale;
            var ph = ActualHeight * scale;
            if (_restoreTargetPhysW > 0 && Math.Abs(pw - _restoreTargetPhysW) < 4 && Math.Abs(ph - _restoreTargetPhysH) < 4)
                Log($"[尺寸检查点] ★ 到达还原标准尺寸（本屏期望 {_restoreTargetPhysW:F0}×{_restoreTargetPhysH:F0}PX，" +
                    $"实际 {pw:F0}×{ph:F0}PX，Width={ActualWidth:F0} Height={ActualHeight:F0} DIP，dpi={dpi}，WindowState={WindowState}，Left={Left:F0} Top={Top:F0}）" +
                    (_restoreTargetPhysW < 1970 ? " ≈ 1974×1110PX 基准" : ""));
            else
            {
                // v1.1.8b：最小尺寸检查点 —— 与 WndProcClampMaximized 同口径（固定小下限，
                // 见 MonitorMinTrackSize）。
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), ref mi))
                {
                    var (minW, minH) = MonitorMinTrackSize(mi.rcMonitor, scale);
                    if (Math.Abs(pw - minW) < 4 && Math.Abs(ph - minH) < 4)
                        Log($"[尺寸检查点] ★ 到达本屏最小尺寸 {minW}×{minH}PX（实际 {pw:F0}×{ph:F0}PX，" +
                            $"Width={ActualWidth:F0} Height={ActualHeight:F0} DIP，dpi={dpi}，WindowState={WindowState}，Left={Left:F0} Top={Top:F0}）");
                }
            }
        }
        catch { }
    }

    /// <summary>用 Win32 ShowWindow 强制作最小化，确保无边框窗口真正从屏幕撤出，避免残留透明交互窗拦截鼠标。</summary>
    public static void MinimizeWindow()
    {
        var w = System.Windows.Application.Current?.MainWindow as MainWindow;
        if (w is null) return;
        var hwnd = new System.Windows.Interop.WindowInteropHelper(w).Handle;
        if (hwnd != IntPtr.Zero) ShowWindow(hwnd, SW_MINIMIZE);
        else w.WindowState = System.Windows.WindowState.Minimized;
    }

    // ─── v1.1.1：深浅主题 —— 窗口底色与 WebView2 兜底帧色跟随前端 data-theme ───
    // 圆角外壳外的四角露出的是 WPF 窗口底色；WebView2 未出帧的瞬间显示 DefaultBackgroundColor。
    // 两者必须与前端 shell 底色一致，否则深色主题下四角/恢复瞬间会闪浅色。
    private static readonly System.Windows.Media.Color ThemeColorLight =
        System.Windows.Media.Color.FromArgb(0xFF, 0xF3, 0xF6, 0xFB);
    private static readonly System.Windows.Media.Color ThemeColorDark =
        System.Windows.Media.Color.FromArgb(0xFF, 0x1C, 0x1E, 0x23);

    /// <summary>前端切换主题后调用（TitleBar）：同步 WPF 窗口底色 + WebView2 兜底帧色。</summary>
    public static void ApplyShellTheme(bool dark)
    {
        var app = System.Windows.Application.Current;
        var w = app?.MainWindow as MainWindow;
        if (w is null) return;
        w.Dispatcher.Invoke(() =>
        {
            var color = dark ? ThemeColorDark : ThemeColorLight;
            w.Background = new System.Windows.Media.SolidColorBrush(color);
            try
            {
                if (w._wv2 is not null)
                    w._wv2.DefaultBackgroundColor = System.Drawing.Color.FromArgb(color.A, color.R, color.G, color.B);
            }
            catch { }
        });
    }
}
