using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace JuniGrid.Services;

/// <summary>
/// Handles nxm:// links handed over by Windows (via the single-instance
/// named pipe, or startup args), downloads the file and installs it into
/// Mods/. Works for FREE Nexus accounts: the key+expires inside the nxm
/// link come from the user clicking "Mod Manager Download" on the website.
/// </summary>
public sealed partial class InstallService
{
    private readonly ConfigService _cfg;
    private readonly NexusService _nexus;
    private readonly ModService _mods;
    private readonly TaskCenterService _center;
    private readonly UpdateService _updater;
    private readonly GameService _game;
    private readonly PageRefreshService _pageRefresh;
    private readonly NexusWebDownloadService _webDownload;

    public InstallService(ConfigService cfg, NexusService nexus, ModService mods,
        TaskCenterService center, UpdateService updater,
        GameService game, PageRefreshService pageRefresh,
        NexusWebDownloadService webDownload)
    {
        _cfg = cfg;
        _nexus = nexus;
        _mods = mods;
        _center = center;
        _updater = updater;
        _game = game;
        _pageRefresh = pageRefresh;
        _webDownload = webDownload;

        // v1.3.43：网页登录成功后，把「因为没登录而失败」的任务自动重跑一遍。
        // 用户在登录窗口里登完就不必再回任务页手动点重试。
        // 判空：测试里会用 null! 构造本服务（WorkerCancellationAndOverlayTests）。
        if (_webDownload is not null) _webDownload.SignedInChanged += OnWebSignedIn;
    }

    /// <summary>v1.3.43：挑出「该在登录成功后自动重跑」的任务。
    /// <para>三条同时满足才算：打过登录墙标记、当前确实是失败、有 NexusId（没 id 没法重新发起）。</para></summary>
    internal static List<TaskItem> PendingLoginRetries(IEnumerable<TaskItem> tasks)
        => tasks.Where(t => t.NeedsLoginRetry && t.Status == "failed" && t.NexusId is > 0).ToList();

    /// <summary>v1.3.43：登录成功 → 自动重跑刚才被登录墙挡下的任务。
    /// <para>只挑打了 <see cref="TaskItem.NeedsLoginRetry"/> 且当前仍是 failed 的行，
    /// 重跑前先把标记清掉，避免下次登录又触发一遍。</para></summary>
    private void OnWebSignedIn(bool signedIn)
    {
        AppLog.Info("Download", $"网页登录状态变化回调：signedIn={signedIn}");
        if (!signedIn) return;
        List<TaskItem> pending;
        try
        {
            pending = PendingLoginRetries(_center.Snapshot());
        }
        catch { return; }

        AppLog.Info("Download", $"登录成功回调：待重跑 {pending.Count} 条（因登录受阻失败的任务）");
        foreach (var t in pending)
        {
            t.NeedsLoginRetry = false;
            var id = t.NexusId!.Value;
            AppLog.Info("Download", $"网页已登录，自动重试因登录受阻的任务：{t.Title}");
            _ = InstallModDirectAsync(id);
        }
    }

    public event Action? OnChanged;

    // v1.1.6：RecentStatus 列表已删 —— 只写不读的死状态（全仓库无任何读取方），
    // OnChanged 事件本身仍被 Mods.razor 使用，保留。

    // v1.3.4：并行安装 —— 下载互不干扰可并存（不同文件各下各的）；只有【写入 Mods
    // 目录的安装段】必须串行（同名目录/回收站/解压覆盖互斥），用 _installGate 排队。
    // Busy 改为活动任务计数：有任何任务在跑就 true（UI 禁用按钮的语义不变），
    // 不再用于入口拒绝 —— 点多个 mod 的安装会全部开始下载，依次写入。
    private int _busyCount;
    public bool Busy => Volatile.Read(ref _busyCount) > 0;

    private static readonly SemaphoreSlim _installGate = new(1, 1);
    // 计数跟着锁走：锁是 static（全局一把），排队数也必须是 static，否则多实例会各自少报
    private static int _installQueue;   // 正在排队等写入的安装数（进度提示用，近似值）

    internal static async Task EnterInstallGateAsync(Action<string, double?, double?> Step,
        double pct, CancellationToken ct)
    {
        var pos = Interlocked.Increment(ref _installQueue);
        try
        {
            if (pos > 1)
                Step(LocService.Tf("排队等待写入 Mods…（前面还有 {0} 个安装）", pos - 1), pct, null);
            // 必须带 ct。不带 token 的 WaitAsync 谁都取消不掉它 —— 暂停的那一跑会一直排在门外，
            // 于是「前面还有 N 个安装」里的 N 有一多半是自己上一跑留下的僵尸（实测 2026-10-07
            // 09:22:07 那 39 秒：新一跑排在同一行任务暂停前的旧跑后面，白等）。
            await _installGate.WaitAsync(ct);
        }
        finally
        {
            Interlocked.Decrement(ref _installQueue);
        }
    }

    internal static void ExitInstallGate() => _installGate.Release();

    /// <summary>这一跑还能不能把半截 zip 当垃圾删掉 —— 下载完才发现被取消的那道闸、
    /// 以及 OCE 收尾用的都是它。
    /// <para>两种情况必须留着包：<b>暂停</b>（下一跑要靠它续传）、<b>被取代</b>
    /// （新一跑正拿同一个路径在下载/解压，删了就是它的事）。</para>
    /// <para>旧写法只看 <c>task.Status</c>，那是<b>行级</b>的、会被新一跑改回 running ——
    /// 于是 2026-10-07 09:22:46 一个暂停了 40 秒的僵尸照旧走"用户取消了，清半截包"，
    /// 把新一跑正要装的包删了，真错误「这个包要盖在…上」被假错误「Could not find file」盖掉。</para>
    /// </summary>
    internal static bool MayDiscardHalfPack(TaskItem task, CancellationToken ct)
        => task.Status != "paused" && !IsStaleRun(task, ct);

    /// <summary>这一跑还是不是这条任务行的【当前】那一跑。「继续」会换一个全新的 CTS
    /// （<see cref="TaskItem.ResetCts"/>），所以对不上号的都是被取代的旧跑。
    /// <para>旧跑一律不许再碰共享的东西：半截 zip 见 <see cref="MayDiscardHalfPack"/>，
    /// 行状态见各 worker 拿到安装锁后的那道 <c>IsStaleRun</c> 闸。</para>
    /// </summary>
    internal static bool IsStaleRun(TaskItem task, CancellationToken ct) => ct != task.Cts.Token;

    /// <summary>
    /// v1.09.0 收尾兜底：<b>OperationCanceledException ≠ 用户点了取消</b>。
    /// <para>
    /// HttpClient 的超时（Http.Timeout=15s / SlowHttp=45s）抛的是 TaskCanceledException，
    /// 而它<b>继承自 OperationCanceledException</b> —— 于是"网络超时"会一路穿过所有
    /// <c>catch (OperationCanceledException)</c>，落进"已取消"分支。而那些分支旧写法
    /// <b>只 return、不 Finish</b>：任务行就永远停在 running，界面最后一行进度永远转圈。
    /// </para>
    /// <para>
    /// 实测（2026-10-05 02:34，一键装依赖卡 45%「正在获取 Scale Up Unofficial 的文件信息…」）：
    /// 请求 15s 超时 → 工人 <b>02:34:55 就已经退出</b> → 之后进程零 TCP 连接。
    /// 所以"卡住时 netstat 全 0"不是"卡在进程内等待"，而是<b>人已经走了、留下一行僵尸 running</b>。
    /// 重启后 RestoreStatus 把 running 兜成 failed，所以下次开机看着又"正常"。
    /// </para>
    /// <para>
    /// 判据：真被取消/移除时 <c>task.Cts.IsCancellationRequested</c> 为 true；
    /// 超时是"没人要求取消，只是请求自己断了"，该落failed 而不该静默退出。
    /// </para>
    /// </summary>
    /// <returns>处理了"伪装成取消的超时"则返回给调用方带错误信息的字符串；否则 null，调用方按原语义返回「已取消/已暂停」。</returns>
    internal string? FinishIfTimeout(TaskItem task, Exception ex, CancellationToken ct)
    {
        if (IsStaleRun(task, ct)) return null;             // 被「继续」取代的旧跑：行归新一跑管
        if (task.Status != "running") return null;         // 已 paused/已落终态，别覆盖
        if (!_center.Contains(task)) return null;          // 用户已移除该行：静默，不弹幽灵 toast
        if (task.Cts.IsCancellationRequested) return null; // 真·用户取消：保持静默
        var msg = LocService.Tr("网络请求超时或被中断，本步已中止") + "：" + ex.Message;
        _center.Finish(task, false, msg);
        return msg;
    }

    // ------------------------------------------------------------------
    // 直接安装（免弹内置浏览器）
    // ------------------------------------------------------------------
    // 在 ModDetail / 榜单页点「安装」时，后台向 Nexus 请求一次性下载
    // 链接并流式下载安装，全程不出启动器。免费账户限速约 1MB/s；
    // 命中 403（该 mod 强制 Premium）时的出路见 <see cref="PremiumNeedsWebFallback"/>。
    // ------------------------------------------------------------------

    /// <summary>免费账号撞 Premium 的统一出口：打开该 mod 的文件页，并回一句给调用方的话。
    /// <para>为什么开页面写在服务里而不是调用方：这条出口有三个入口会走到（详情页那颗
    /// 「安装」、任务面板的「↻ 重试」、重启后按 NexusId 重新发起），后两个拿不到 worker 的
    /// 返回值 —— 以前打开动作只挂在详情页那一个调用方上，于是任务面板重试时界面写着
    /// 「已改为网页方式」而浏览器一次都没弹（2026-10-07 09:34 实机，mod 20581）。</para>
    /// <para>v1.2.10：URL 带上 file_id —— 用户点的是哪个文件就落到哪个文件，
    /// 而不是每次都让他自己在文件列表里重找一遍。</para>
    /// <para><paramref name="open"/> 由调用点给（生产传 <c>UpdateService.OpenUrl</c>），
    /// 为的是这条出口能在不开真浏览器的情况下被验证。</para>
    /// </summary>
    internal static string PremiumNeedsWebFallback(int modId, long fileId, Action<string> open, string? reason = null)
    {
        // Nexus 文件页 —— 免费账号直链被 403 时把用户领到这里点「Mod Manager Download」，
        // nxm 接管链路会自己把包装进 Mods。
        open($"https://www.nexusmods.com/stardewvalley/mods/{modId}?tab=files&file_id={fileId}");
        var msg = LocService.Tr("premium：应用内自动下载没成功（已打开文件页，可在页上点 Mod Manager Download）");
        return string.IsNullOrWhiteSpace(reason) ? msg : msg + "（" + reason + "）";
    }

    /// <summary>设置里关掉「通过内置 N 网网页下载」时的出口：不开内置窗口，直接把文件页交给系统浏览器。
    /// <para>为什么不再是失败：这个开关只表达「别偷偷开内置网页」。旧版（v1.3.84）把它做成了硬失败 ——
    /// 抛一句「已关闭…免费账号无法自动获取下载链接」，用户看到红 toast「安装失败」，明明浏览器那边
    /// 一步就能装上（2026-11-09 用户反馈：关掉之后本该直接弹浏览器去 N 网点下载）。</para>
    /// <para>返回值必须带 <c>premium：</c> 前缀 —— 调用方（详情页 / 任务面板 / 更新流水线）就是靠这个
    /// 关键字认「已经替他开过网页了，别再开一次，也别把这句话拼成『安装失败』」。</para>
    /// </summary>
    internal static string BuiltinWebOffFallback(int modId, long fileId, Action<string> open)
    {
        // fileId = 0：还不知道要装哪一条（详情页那颗「安装」可能还没走进文件列表），
        // 那就只落文件页，让用户在页面上自己挑。
        open($"https://www.nexusmods.com/stardewvalley/mods/{modId}?tab=files"
             + (fileId > 0 ? $"&file_id={fileId}" : ""));
        return LocService.Tr("premium：已关闭「通过内置 N 网网页下载」，已改为在系统浏览器打开文件页 —— 点 Mod Manager Download 即可自动安装");
    }

    /// <summary>
    /// 【更新 / 依赖】也要走的一条取链通道：API 直链 → 免费账号 403 时自动转应用内隐藏窗口。
    /// <para>为什么单独抽出来：一键直装（<see cref="InstallModDirectAsync"/>）里内联了同样的
    /// 两段逻辑，但「批量更新」「单条更新」「装缺失依赖」这三条路以前各自判断
    /// <c>NeedsPremium</c> 就直接放弃 —— 于是同一个 mod，点「安装」能在应用内下完，
    /// 点「更新」却跳外部浏览器，用户看到的是两套行为。</para>
    /// <para>返回的 <see cref="NexusDownloadResult.NeedsPremium"/> 只有在【两条路都不通】
    /// 或【设置里关掉了「通过内置 N 网网页下载」】时才为 true，调用方据此决定退不退回打开网页
    /// （后者不开内置窗口，直接走系统浏览器）。</para>
    /// </summary>
    public async Task<NexusDownloadResult> ResolveDownloadUrlAsync(
        int modId, long fileId,
        Action<string, double?, double?>? report = null,
        CancellationToken ct = default,
        TaskItem? task = null)
    {
        var dl = await _nexus.GetDownloadUrlAsync(modId, fileId, ct, patient: true);
        if (dl.Url is not null) return dl;
        if (!dl.NeedsPremium) return dl;   // 网络/其他错误：别去开窗口，原样交给调用方

        // v1.3.85：设置里关掉「通过内置 N 网网页下载」→ 不开内置窗口，但也【不是失败】：
        // 返回 NeedsPremium = true 交给调用方开系统浏览器（更新 / 依赖 / 批量更新都靠这个标志）。
        // 旧版这里返回 false + 一条长解释，调用方只会把它当普通错误显示成红 toast，
        // 用户明明只关了「内置网页」，却被告知「取不到下载链接」。
        if (!_cfg.Current.EnableBuiltinWebDownload)
            return new NexusDownloadResult(null,
                LocService.Tr("已关闭「通过内置 N 网网页下载」"), true);

        report?.Invoke(LocService.Tr("正在通过应用内页面获取下载（不需要操作）…"), null, null);
        // 应用内取链最长 100 秒（要等一个被节流过的倒计时周期），这期间没有任何进度可报。
        // 不登记豁免的话，僵尸看门狗 60 秒就会把这条任务判死 ——
        // 2026-11-04 实测：两条更新都卡在「正在从 Nexus 页面获取下载链接…」被看门狗杀掉。
        using var longRun = task is null ? null : (IDisposable)_center.BeginLongRunning(task);
        var auto = await _webDownload.TryGetDirectUrlAsync(modId, fileId, report, ct, task);
        if (auto.Url is not null) return NexusDownloadResult.Ok(auto.Url, auto.Mirrors);

        // v1.3.42：撞登录墙时别把用户丢给系统浏览器 —— 内置网页已经打开了，
        // 让他登完再点一次重试。这里 NeedsPremium 置 false 正是「别再开浏览器」的信号，
        // 调用方只会把 Error 显示在任务行上。
        if (_webDownload.LastFailureWasLoginWall)
            return new NexusDownloadResult(null, auto.Error ?? dl.Error, false);

        return new NexusDownloadResult(null, auto.Error ?? dl.Error, true);
    }

    /// <summary>校验值只是加固项：元数据接口偶发失败时不能阻断本来可用的下载。</summary>
    private async Task<string?> ExpectedMd5Async(int modId, long fileId, CancellationToken ct)
    {
        try { return (await _nexus.GetFileByIdAsync(modId, fileId, patient: true, ct))?.Md5; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLog.Warn("Download", $"读取 Nexus MD5 失败 mod={modId} file={fileId}: {ex.Message}");
            return null;
        }
    }

    private void TrackPartialDownload(TaskItem task, string? path, CancellationToken ct)
    {
        if (!_center.SetPartialDownloadPath(task, path) && path is not null)
            throw new OperationCanceledException("任务已移除", ct);
    }

    /// <summary>下载缓存里已经有这个 (mod, 文件) 的完整压缩包了吗？有就返回它的路径。
    /// <para>三条下载通道各用各的文件名（<c>direct-</c> 一键直装、<c>nxm-</c> 网页 nxm:// 回流、
    /// <c>dep-</c> 依赖），认的是【文件身份】不是【当初从哪条通道来】：实测 #11209 当初从
    /// nxm:// 下的（<c>nxm-11209-52234.zip</c>），重启后界面上的「重试」按 modId 重新发起走的是
    /// 直装通道 —— 只看 <c>direct-</c> 那一个名字就永远等不到本机已有的那份，而免费账号的
    /// API 直链必然 403，这条任务就再也重试不动了。</para></summary>
    private static string? CachedPack(int modId, long fileId)
        => NexusDownloadCache.FindReusable(StoragePaths.DownloadsDir, modId, fileId);

    /// <summary>
    /// 一键直装：后台下载并安装指定 mod 的最新 MAIN 文件。
    /// 返回 null 表示成功；否则返回错误消息（含 "premium" 关键字表示需要 Premium ——
    /// 这种情况本方法已经自己打开过文件页了，调用方只负责把话显示出来，别再开一次）。
    /// 进度接入任务中心：右下角出现任务，/tasks 页能看到下载百分比/速度/每步详情。
    /// </summary>
    /// <param name="fileId">指定要装的文件；null = 最新 MAIN（详情页那颗「安装」的老行为）。
    /// <para>详情页的「文件」列表用它装【指定那一条】：同一个 mod 常常同时挂 CP 主包、
    /// AT 素材包、旧版本好几个文件，只按「最新 MAIN」挑会让玩家永远装不到自己要的变体
    /// （实测 mod 1915 就有 CP/AT 两条并行发布）。</para></param>
    /// <param name="fileLabel">拿不到 files.json 时的兜底显示名（任务标题用）。</param>
    /// <summary>「同一个 mod 已经有一行在跑」的返回值。
    /// <para>调用方要把它当<b>用户可忽略的状态</b>处理（别拼「安装失败：」前缀）——
    /// 任务管理里那一行就是用户要看的东西。用固定标记而不是本地化文案：它只在进程内比对，
    /// 永远不显示给人看。</para></summary>
    public const string AlreadyRunning = "already-running";

    public async Task<string?> InstallModDirectAsync(int modId, long? fileId = null, string? fileLabel = null, string? category = null, string? categorySource = null)
    {
        var cfg = _cfg.Current;
        if (!NexusService.IsAuthenticated)
            return LocService.Tr("还没登录 Nexus —— 先到「Nexus」页登录");
        if (string.IsNullOrWhiteSpace(cfg.GamePath))
            return LocService.Tr("还没设置游戏目录 —— 先到「设置」页选择");

        // v1.3.44：入口气味诊断。以前这条路径一句日志都没有，两个任务行是怎么冒出来的
        // 只能靠猜（2026-11-05 03:02 那次排查就是这么卡住的）。
        AppLog.Info("Download", $"一键直装请求 mod={modId} file={(fileId?.ToString() ?? "最新 MAIN")}");

        // v1.3.1：Nexus mod 2400 = SMAPI —— 它的 Nexus 包是官方安装器而非 mod
        //（zip 里没有 manifest.json），普通安装管线必报"没有 manifest.json"。
        // 转调 SMAPI 专属通道：GitHub 官方安装包静默安装（与首页 SMAPI 更新同管线）。
        if (modId == SmapiNexusId)
            return await InstallSmapiFromNexusEntryAsync();

        // v1.3.85：这个开关的初衷就是「没 Premium + 网络过不了人机验证」的人 —— 关掉时
        // 软件内本来也拿不到直链（免费账号的 API 直链必然 403），再白跑一趟慢网络请求
        // 只会让人干等十几秒。直接把 N 网文件页交给系统浏览器，用户在页上点
        // Mod Manager Download，nxm 回流照样装进 Mods（2026-11-09 用户明确要求：
        // 关掉就要「顺畅地弹浏览器」，不要报失败、也不要先卡在取链那一步）。
        // Premium 账号不受影响：它们走 API 直链，压根不需要内置网页。
        if (!cfg.EnableBuiltinWebDownload && !cfg.NexusIsPremium)
        {
            AppLog.Info("Download", $"内置网页下载已关 + 非 Premium → 直接交浏览器 mod={modId} file={fileId?.ToString() ?? "-"}");
            return BuiltinWebOffFallback(modId, fileId ?? 0, UpdateService.OpenUrl);
        }

        var taskTitle = await ResolveModTitleAsync(modId, null);
        // 带号入场：这个 mod 上一次失败/暂停的那一行就地重开，而不是在任务管理里
        // 再排一条 —— 同一次下载点两下多出两行是错的。
        // v1.3.44：正在跑的那一行也算「同一次下载」—— 见 StartOrRestart 的 alreadyRunning。
        var task = _center.StartOrRestart($"下载并安装 {taskTitle}", "install", modId, out var alreadyRunning);
        if (alreadyRunning)
        {
            // 两条通道同时发起同一个 mod（实测：登录后自动重跑 + nxm 回流 / 用户再点一次）。
            // 再挂一个 worker 会让两跑往同一个 zip 路径写，包必坏 —— 直接收手，
            // 任务管理里那一行已经在跑，用户什么也不缺。
            AppLog.Info("Download", $"同一 mod 已有任务在跑，忽略重复请求 mod={modId}（行 {task.Id}）");
            return AlreadyRunning;
        }

        task.InstallCategory = category;
        task.InstallCategorySource = categorySource;
        // v1.1.7：整段工作可重入 —— 暂停后继续会重新挂 worker；半截包由 ResumableDownload 续传
        async Task<string?> RunAsync(CancellationToken ct)
        {
            void Step(string msg, double? pct = null, double? speed = null) =>
                _center.Report(task, msg, pct, speed);

            Interlocked.Increment(ref _busyCount);
            string? zipPath = null;   // v1.1.3：取消时清理半截包用（catch 里拿不到 try 内的局部量）
            // v1.2.10：应用内自动下载（免费账号）的两块状态 —— catch 里要判断
            // 「这次是从隐藏窗口拿的链接吗」，失败时才好退回打开文件页那条老路。
            long mainFileId = 0;
            var usedWebChannel = false;
            try
            {
                Step(LocService.Tr("正在获取文件信息…"), 2);
                // 指定文件（详情页文件列表）→ 按 fileId 精确取；否则还是「最新 MAIN」。
                var file = fileId is long wantFileId
                    ? await _nexus.GetFileByIdAsync(modId, wantFileId, patient: true, ct: ct)
                    : await _nexus.GetLatestMainFileAsync(modId, patient: true, ct: ct);
                ct.ThrowIfCancellationRequested();
                // files.json 里没有这一条（文件已下架 / 接口抖动）也别直接判死：
                // 带着 fileId 继续，直链那一步会给出确切原因，比「找不到可下载的文件」有用。
                if (file is null && fileId is long missingId)
                    file = new NexusFileInfo(missingId, fileLabel ?? LocService.Tr("所选文件"), "", "");
                if (file is null) { _center.Finish(task, false, LocService.Tr("找不到可下载的文件")); return LocService.Tr("找不到可下载的文件"); }
                mainFileId = file.FileId;
                // 把「这一跑下的是哪个文件」记到任务行上（落盘）：重启后点继续/重试时靠它
                // 落回同一个 zip，否则重新解析「最新 MAIN」可能拿到另一个 fileId，
                // 断点文件名对不上，21 MB 已经下好的部分就白费了（2026-11-07 05:07 实机）。
                _center.SetDownloadFileId(task, mainFileId);
                // 只有 MAIN 才记「已装文件快照」（见下面 RecordInstall 那段的说明）
                var isMainFile = string.IsNullOrEmpty(file.Category)
                    || file.Category.Equals("MAIN", StringComparison.OrdinalIgnoreCase);

                var zip = Path.Combine(StoragePaths.DownloadsDir,
                    $"direct-{modId}-{file.FileId}.zip");
                zipPath = zip;
                Directory.CreateDirectory(Path.GetDirectoryName(zip)!);

                // 缓存里已经有【这一个文件】了 ⇒ 直链和下载两步都跳过。文件名按 fileId 取，
                // 作者换新文件 fileId 就变，所以复用的只会是同一个文件；而"重试"要的正是
                // 把上次那一步重跑一遍，不是重新下载。实测 2026-10-08：#11209 的 4.5 MB
                // 04:37 就完整下好了，界面上点「重试」却卡在「需要 Nexus Premium 会员」——
                // 免费账号的 API 直链必然 403，于是这条任务永远重试不动。
                // 复用时刻意不改 zipPath：那是"移除任务时清掉半截包"的目标，本机已有的完整包不该被它删掉。
                var pack = zip;
                var cached = CachedPack(modId, file.FileId);
                if (cached is not null
                    && await DownloadIntegrity.CheckMd5Async(cached, file.Md5, ct,
                        progress: (b, _) => Step(LocService.Tf("正在校验缓存包完整性…（{0}）",
                            ResumableDownload.FormatBytes(b)), null, 0)) == DownloadIntegrity.Md5Verdict.Mismatch)
                {
                    AppLog.Warn("Download", $"缓存 MD5 不符，丢弃后重新下载 mod={modId} file={file.FileId}");
                    try { File.Delete(cached); } catch { }
                    cached = null;
                }
                if (cached is not null)
                {
                    TrackPartialDownload(task, null, ct);
                    pack = cached;
                    Step(LocService.Tf("正在安装（用本机已下载的 {0}）…", file.Name), 8);
                }
                else
                {
                    Step(LocService.Tr("正在获取下载地址…"), 5);
                    // v1.3.13：一次取回这个文件的全部 CDN 候选（旧实现拿第一个就 return，
                    // 首选节点抽风时整条下载只能从头重试）
                    var dl = await _nexus.GetDownloadUrlsAsync(modId, file.FileId, ct, patient: true);
                    ct.ThrowIfCancellationRequested();
                    if (dl.NeedsPremium && !_cfg.Current.EnableBuiltinWebDownload)
                    {
                        // v1.3.85：关掉内置网页 ≠ 不给下载。旧版这里直接 throw 一条「已关闭…」，
                        // 用户看到红 toast「安装失败」，其实开关只表达「别偷偷开内置窗口」。
                        // 现在退回系统浏览器打开文件页 —— 页上点 Mod Manager Download，nxm 回流
                        // 照样把包装进 Mods（这就是 v1.3.84 之前的老行为）。
                        _center.Finish(task, false,
                            LocService.Tr("已关闭「通过内置 N 网网页下载」，已改为在浏览器打开文件页"), announce: false);
                        return BuiltinWebOffFallback(modId, file.FileId, UpdateService.OpenUrl);
                    }
                    if (dl.NeedsPremium)
                    {
                        // v1.2.10：免费账号的直链必然 403。先走应用内的隐藏窗口
                        // （自动按下网页上那颗 Slow download，把一次性直链取回来），
                        // 拿不到才退回「打开系统浏览器」的老路 —— 这条通道不改变
                        // 任何后续逻辑，直链到手后与 Premium 用户走完全相同的下载/安装。
                        Step(LocService.Tr("正在通过应用内页面获取下载（不需要操作）…"), 6, null);
                        // 同 ResolveDownloadUrlAsync：取链这段最长 100 秒零进度，登记豁免别让看门狗误杀
                        using var webRun = _center.BeginLongRunning(task);
                        var auto = await _webDownload.TryGetDirectUrlAsync(modId, file.FileId,
                            (msg, pct, spd) => Step(msg, pct, spd), ct, task);
                        ct.ThrowIfCancellationRequested();
                        if (auto.Url is null)
                        {
                            // v1.3.42：撞登录墙时不要把用户丢给系统浏览器 —— 内置网页已经打开了，
                            // 让他在那儿登录再点重试。这条分支正是「下载并安装」的现场（截图里
                            // 「应用内没取到直链，已改为打开网页」就是从这来的）。
                            if (_webDownload.LastFailureWasLoginWall)
                            {
                                var needLogin = LocService.Tr("需要先在内置网页登录 Nexus 账号（已打开登录窗口，登录后再试一次）");
                                _center.Finish(task, false, needLogin);
                                return needLogin;
                            }
                            // v1.3.45：交接不算「失败」—— 网页那条路随后还能把包接上，
                            // 先弹一条红 toast 会让人以为整件事没成（announce:false）。
                            // v1.3.6（2026-11-20 用户截图）：任务行必须写清「为什么没取到」。
                            // 以前这一行只有一句「应用内没取到直链，已改为打开网页」，用户截图
                            // 发过来谁也分不清是「内置网页没登录」「页面改版」还是「人机验证没过」，
                            // 只能让他再跑一遍。更新那条路（Mods.razor）早就把 dl.Error 拼进去了，
                            // 两条路对同一件事的话术要一致。
                            var handoff = string.IsNullOrWhiteSpace(auto.Error)
                                ? LocService.Tr("应用内没取到直链，已改为打开网页")
                                : LocService.Tr("应用内没取到直链：") + auto.Error
                                  + LocService.Tr("（已改为打开网页）");
                            _center.Finish(task, false, handoff, announce: false);
                            return PremiumNeedsWebFallback(modId, file.FileId, UpdateService.OpenUrl, auto.Error);
                        }
                        usedWebChannel = true;
                        dl = NexusDownloadResult.Ok(auto.Url, auto.Mirrors);
                    }
                    if (dl.Url is null)
                    { _center.Finish(task, false, LocService.Tr("获取下载地址失败：") + (dl.Error ?? "未知错误")); return LocService.Tr("获取下载地址失败：") + (dl.Error ?? "未知错误"); }

                    var progress = new Progress<NexusDownloadProgress>(p =>
                        Step(p.Message, p.Percent, p.SpeedMBps));
                    // v1.3.32：进下载段 —— 行首状态从「准备中」切「下载中」，
                    // 百分比与速度从这一行开始才是真的（准备段那几个 2/5/6 是阶段刻度）。
                    task.Downloading = true;
                    Step(LocService.Tf("正在下载 {0}…", file.Name), 8, 0);
                    TrackPartialDownload(task, zip, ct);
                    await _nexus.DownloadFileAsync(dl.Url, zip, progress, ct, dl.Mirrors, file.Md5,
                        preservePartialOnCancellation: () => !MayDiscardHalfPack(task, ct));
                    TrackPartialDownload(task, null, ct);

                    // 下完先按文件头验一次：取链那几层偶尔会把网页静态资源当直链
                    // （2026-11-04 04:43 实机：avatars.nexusmods.com 的 100×100 头像被 Chromium
                    // 标成 application/octet-stream，两条更新都下回一张 jpg，最后报「压缩包损坏」）。
                    // 在下载落盘这一步就拦下来：删坏包 + 报准确原因，别让用户猜。
                    var packFmt = ModService.DetectArchiveFormat(zip);
                    if (packFmt is "jpeg" or "gif" or "webp" or "html" or "unknown" or "empty")
                    {
                        try { File.Delete(zip); } catch { }
                        var why = packFmt switch
                        {
                            "jpeg" or "gif" or "webp" => LocService.Tr("下载到的是图片而不是压缩包：取到的直链其实是网页上的静态资源"),
                            "html" => LocService.Tr("下载到的是网页而不是压缩包（可能被网络拦截）"),
                            _ => LocService.Tr("下载到的文件不是可识别的压缩包"),
                        };
                        var bad = why + LocService.Tr("，已清理坏包，请重试");
                        _center.Finish(task, false, bad);
                        return bad;
                    }
                    if (ct.IsCancellationRequested)   // 下完才发现被移除/暂停 → 别装了
                    {
                        if (MayDiscardHalfPack(task, ct))
                        { try { File.Delete(zip); } catch { } }
                        throw new OperationCanceledException(ct);
                    }
                }

                // Keep the completed package attached to the task so a failed automatic install
                // can offer manual extraction without downloading the archive again.
                task.ArchivePath = pack;
                task.Downloading = false;   // 下载段结束：后面没有字节进度了（v1.3.32）

                // v1.3.4：安装段 —— 写入 Mods 全局串行（下载阶段已完成，多任务在此依次写入）
                // v1.1.8：InstallNew 是同步重活（解压/肖像校验/CP 转换，实测可达 50s+）。
                // 若 await 之后续体落在 Blazor UI 线程，整个界面会冻住、任务胶囊停在
                // 最后一帧进度（「91% · 3.1 M/s」假死）。强制丢到线程池执行。
                string? err;
                string? modName = null;
                var notes = new List<string>();
                // 豁免覆盖【等安装锁 + 解压 + 扫描】整段：InstallNew 实测可达 50s+，装几百 MB 的
                // 合集包会到几分钟，加上等_lock 和后续 Scan，这期间一行进度都不报。
                // 不登记豁免的话，僵尸看门狗（60s 宽限）会把正在正常安装的任务误杀。
                using var longRun = _center.BeginLongRunning(task);
                // 下载已完成后立即切入安装阶段，连等待 Mods 写入锁也不再显示“暂停”。
                task.Installing = true;
                await EnterInstallGateAsync(Step, 100, ct);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    // 下载已经跑完了 → 进度直接满格、状态切「安装中」。
                    // 这一段（解压 + 探针 + 落盘）没有任何字节进度可报，卡在 95% 只会让人
                    // 以为还差 5% 没下完，一直盯着一个不动的数字等（2026-11-04 用户反馈）。
                    Step(LocService.Tr("正在安装到 Mods…"), 100);
                    // Portraiture 肖像包（无 manifest+全是图片+页面登记了 Portraiture 前置）由
                    // ModService 装进框架的 Portraits/ 目录，不转 CP、不烤本体。包名用任务标题（可能被翻译
                    // 服务机翻，仅作目录名/展示，无碍功能）。
                    var (packReqs, packDesc) = await PackRequirementsIfManifestlessAsync(pack, modId);
                    err = await Task.Run(() => _mods.InstallNew(cfg.GamePath, pack, out modName, modId,
                        portraiturePackName: taskTitle, cfg: _cfg, installNotes: notes,
                        packRequirements: packReqs, portraitureDescription: packDesc,
                        progress: msg => _center.Report(task, msg), ct: ct), ct);
                }
                finally { ExitInstallGate(); }
                // 被「继续」取代的那一跑到此为止：它可能真把包装进去了，但行状态、记账、
                // 提示都交给当前那一跑去写 —— 两跑装的是同一个 zip，结果一致，而僵尸先落终态
                // 会让界面在新一跑还在跑时闪一条假失败。
                if (IsStaleRun(task, ct)) return "已暂停";
                if (err is not null)
                { _center.Finish(task, false, LocService.Tr("安装失败：") + err); return LocService.Tr("安装失败：") + err; }

                // v0.69.0：记录「最后下载日期」（详情页标题下 + 文件页签绿色✓ 用）
                cfg.ModLastDownload[modId.ToString()] = DateTime.Now.ToString("yyyy-MM-dd");
                cfg.ModFileLastDownload[file.FileId.ToString()] = DateTime.Now.ToString("yyyy-MM-dd");
                cfg.ModInstalledFile[modId.ToString()] = file.FileId.ToString();
                // 记 N 网 MAIN 安装快照（只记账，不动作者的 manifest —— 见 RecordInstall 的说明：
                // 那个字段的读者是 SMAPI，抄进单段号会让整个 mod 不加载）。
                // 「N 网文件 1 / 包内 Version 0.0.1」那种永远显示可更新，由 ShouldShowUpdate
                // 的「单段 vs 多段 = 不同编号体系」那道闸处理，认领则靠 fileId，都不需要改安装物。
                // v1.3.5：从文件列表装的【非 MAIN】文件（CP/AT 素材包、旧版本）不记账 ——
                // 记了就等于宣称「这个 mod 装的是这份可选文件」，而更新检查拿它跟远程 MAIN
                // 的 fileId 比，会让这一行永远挂着 ⇧ 更新。
                if (isMainFile && (!string.IsNullOrWhiteSpace(modName) || modId > 0))
                {
                    var folderGuess = modName ?? "";
                    // Scan 是磁盘全量扫描，同样别落在 UI 线程
                    var scanned = await Task.Run(() => _mods.Scan(cfg.GamePath), ct);
                    var entry = NexusUpdateTruth.FindInstalledEntry(scanned, modId, folderGuess);
                    if (entry is not null)
                    {
                        entry.NexusModId ??= modId;
                        NexusUpdateTruth.RecordInstall(cfg, entry, modId, file.FileId, file.Version ?? "");
                    }
                    else
                    {
                        NexusUpdateTruth.RecordInstallByModId(cfg, folderGuess.Length > 0 ? folderGuess : modId.ToString(),
                            modId, file.FileId, file.Version ?? "");
                    }
                }
                else if (!isMainFile && modId > 0)
                {
                    // v1.3.45：非 MAIN 文件也可能是【同一个 mod 的旧版本】—— 它把盘上的文件
                    // 整个换掉了，账本却还停在上一次 MAIN（更新）上。更新检查据此判「最新版
                    // 已装」，用户明明降级却看不到 ⇧（2026-11-06 实机：Simple Hoard Chest 从
                    // 文件列表装了 1.39，账本仍是 1.43/189961，刷新多少次都不报更新）。
                    // 只认「包内 UniqueID 与某条已有安装记录相同」= 同一个 mod 换版本；
                    // CP/AT 素材包是独立 UID，照旧不记 —— 否则拿素材包的版本去改本体的账，
                    // 本体就会永远显示可更新（v1.3.5 的教训）。
                    var uids = ModService.PackageUniqueIds(pack);
                    if (uids.Any(u => cfg.ModNexusInstalls.ContainsKey(u)))
                    {
                        var scanned = await Task.Run(() => _mods.Scan(cfg.GamePath), ct);
                        var entry = NexusUpdateTruth.FindInstalledEntry(scanned, modId, modName ?? "");
                        if (entry is not null && uids.Contains(entry.UniqueID))
                            NexusUpdateTruth.RecordInstall(cfg, entry, modId, file.FileId, file.Version ?? "");
                        else
                        {
                            // 扫出来的条目对不上（改名/子包）时直接改账本键，至少让「这一版已装」
                            // 不再骗更新检查。磁盘上的事实是这一条文件，不是上一条 MAIN。
                            foreach (var uid in uids)
                            {
                                if (!cfg.ModNexusInstalls.TryGetValue(uid, out var old) || old is null) continue;
                                cfg.ModNexusInstalls[uid] = new NexusInstallRecord
                                {
                                    NexusModId = modId,
                                    FileId = file.FileId,
                                    RemoteVersion = file.Version ?? "",
                                    InstalledAtUtc = DateTime.UtcNow,
                                };
                            }
                        }
                    }
                }
                if (category is not null && !file.Name.Contains("xnb", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var categoryMods = await Task.Run(() => _mods.Scan(cfg.GamePath)
                            .Where(m => m.NexusModId == modId).ToList());
                        ModCategoryUtil.AssignInstalled(cfg, categoryMods, category, categorySource);
                    }
                    catch (Exception ex) { AppLog.Warn("Install", "安装后归类失败：" + ex.Message); }
                }
                _cfg.Save(cfg);
                // 覆盖包搬过文件时 notes 里有一条去向（汉化文件放根目录不会生效）——
                // 不说的话用户查不到 zh.json 到底落在哪。
                var done = $"安装完成：{modName ?? "新 Mod"}"
                    + (notes.Count > 0 ? " · " + string.Join(" · ", notes) : "");
                _center.Finish(task, true, done);
                Notify();
                // P0-3：直装可能落入 Portraiture 肖像子包（装在框架目录里面，watcher 看不见）→ Mods 页重扫
                NotifyPortraits();
                return null;
            }
            catch (OperationCanceledException ex)
            {
                if (!MayDiscardHalfPack(task, ct)) return "已暂停";   // 包留着：暂停=续传，被取代=新一跑在用
                // v1.1.3：用户移除了任务 → 清半截包，静默退出（任务条目已不在列表）
                try { if (zipPath is not null && File.Exists(zipPath)) File.Delete(zipPath); } catch { }
                return FinishIfTimeout(task, ex, ct) ?? "已取消";
            }
            catch (Exception ex)
            {
                // v1.2.10：应用内通道拿回来的直链如果下不动（拦到的是 N 网中间页、
                // 一次性签名过期、CDN 拒绝无浏览器上下文的请求），别把用户堵在一条
                // 他自己没法处理的消息上 —— 直接退回「打开文件页」那条老路，
                // nxm 回流仍然能把包接上。
                if (usedWebChannel && !ct.IsCancellationRequested && mainFileId > 0)
                {
                    // 同上：改成网页方式不是失败，别弹红 toast。
                    _center.Finish(task, false, LocService.Tr("应用内下载失败，已改为网页方式"), announce: false);
                    return PremiumNeedsWebFallback(modId, mainFileId, UpdateService.OpenUrl, ex.Message);
                }
                _center.Finish(task, false, ex.Message);
                Notify();
                return ex.Message;
            }
            finally
            {
                task.Installing = false;
                task.Downloading = false;   // v1.3.37：暂停/取消也要摘掉「下载中」——否则「继续」的准备段会被当成正在下载
                Interlocked.Decrement(ref _busyCount);
                // 失败不摘 worker —— 「重试」要用它，条目在 Remove 时回收
                if (task.Status == "done")
                    _center.UnregisterResume(task);
            }
        }

        _center.RegisterResume(task, ct => Task.Run(() => RunAsync(ct), CancellationToken.None));
        return await Task.Run(() => RunAsync(task.Cts.Token));
    }

    /// <summary>
    /// 详情页「文件」列表里的「仅下载」：把选中的那一条存到下载缓存目录，**不装进 Mods**。
    /// <para>为什么单独一条：有些文件不是独立 mod（散 xnb 素材、旧版本备份、给别的管理器用的
    /// 补丁），装进去反而多一行垃圾；但用户又确实想拿到文件本身。</para>
    /// <para>取链与直装完全同一条（Premium 直链 → 免费账号应用内隐藏窗口），下完在资源管理器里定位。</para>
    /// </summary>
    public async Task<string?> DownloadFileOnlyAsync(int modId, long fileId, string fileName)
    {
        if (!NexusService.IsAuthenticated)
            return LocService.Tr("还没登录 Nexus —— 先到「Nexus」页登录");

        var safe = SafeFileName(fileName);
        if (!safe.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) safe += ".zip";
        var task = _center.Start($"下载文件 {safe}", "download");

        async Task<string?> RunAsync(CancellationToken ct)
        {
            void Step(string msg, double? pct = null, double? speed = null) =>
                _center.Report(task, msg, pct, speed);
            Interlocked.Increment(ref _busyCount);
            try
            {
                Step(LocService.Tr("正在获取下载地址…"), 3);
                var dl = await ResolveDownloadUrlAsync(modId, fileId,
                    (msg, pct, spd) => Step(msg, pct, spd), ct, task);
                ct.ThrowIfCancellationRequested();
                if (dl.Url is null)
                {
                    // 原因就写在 dl.Error 里（登录墙 / 关掉了内置网页…）—— 以前一律甩
                    // 「可能需要登录 Nexus 网页版」，关掉开关的用户会被这句猜错方向的话误导。
                    _center.Finish(task, false, string.IsNullOrWhiteSpace(dl.Error)
                        ? LocService.Tr("应用内没能取到下载链接（可能需要登录 Nexus 网页版）")
                        : LocService.Tr("获取下载地址失败：") + dl.Error);
                    return dl.Error;
                }

                Directory.CreateDirectory(StoragePaths.DownloadsDir);
                var dest = Path.Combine(StoragePaths.DownloadsDir, safe);
                // 同名文件不覆盖：加 (2)(3) 后缀，免得用户下了两版旧文件只剩一份
                dest = UniquifyPath(dest);
                Step(LocService.Tf("正在下载 {0}…", safe), 8, 0);
                task.Downloading = true;   // v1.3.32：进下载段
                var progress = new Progress<NexusDownloadProgress>(p => Step(p.Message, p.Percent, p.SpeedMBps));
                var expectedMd5 = await ExpectedMd5Async(modId, fileId, ct);
                TrackPartialDownload(task, dest, ct);
                await _nexus.DownloadFileAsync(dl.Url, dest, progress, ct, dl.Mirrors, expectedMd5,
                    preservePartialOnCancellation: () => !MayDiscardHalfPack(task, ct));
                TrackPartialDownload(task, null, ct);
                task.Downloading = false;  // v1.3.32：下载段结束
                ct.ThrowIfCancellationRequested();

                _center.Finish(task, true, LocService.Tf("已下载到 {0}", dest));
                try
                {
                    // 落到文件夹并选中该文件（windowsVerbatimArguments 那套在 ProcessStartInfo 里
                    // 靠参数串自己拼引号，路径带空格也不会断）
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"/select,\"{dest}\"",
                        UseShellExecute = true,
                    });
                }
                catch { /* 定位失败不影响已下好的文件 */ }
                return null;
            }
            catch (OperationCanceledException)
            {
                _center.Finish(task, false, LocService.Tr("已取消"));
                return "已取消";
            }
            catch (Exception ex)
            {
                // v1.3.51：这一段以前只把 ex.Message 抛给界面，日志里一个字都没有。
                // 「无法加载文件或汇编 SharpCompress…」这种只给结论不给位置的错误，
                // 现场排查全靠猜 —— 现在把类型 + 堆栈完整落进日志。
                AppLog.Error("Download", $"直装失败 mod={modId}: {ex}");
                _center.Finish(task, false, ex.Message);
                return ex.Message;
            }
            finally { task.Downloading = false; Interlocked.Decrement(ref _busyCount); }
        }

        return await Task.Run(() => RunAsync(task.Cts.Token));
    }

    /// <summary>文件名清洗：去掉 Windows 非法字符和结尾的点/空格（NTFS 会吃掉尾点，
    /// 之后 File.Exists 就永远找不到自己刚写的那个文件）。</summary>
    private static string SafeFileName(string? name)
    {
        var s = string.IsNullOrWhiteSpace(name) ? "nexus-file" : name.Trim();
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        s = s.TrimEnd('.', ' ');
        return s.Length == 0 ? "nexus-file" : s;
    }

    private static string UniquifyPath(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 2; i < 1000; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
        return path;
    }

    /// <summary>SMAPI 在 Nexus 上的 mod ID（nexusmods.com/stardewvalley/mods/2400）。</summary>
    public const int SmapiNexusId = 2400;

    /// <summary>
    /// v1.3.2：nxm 回流装 SMAPI —— 用户在 Nexus 文件页点了某个具体文件（如旧文件
    /// SMAPI 4.5.1）的「模组管理器下载」。尊重用户的选择：按 fileId 从 Nexus 下载
    /// 【那个版本】的官方安装器包（Nexus 的 SMAPI zip 就是官方安装器，结构与 GitHub
    /// release 相同），再走 RunSmapiInstallerAsync 同款的静默安装流程。
    /// 不再无视用户选择强拉 GitHub 最新版。
    /// </summary>
    private async Task InstallSmapiFromNxmAsync(
        TaskItem task, JuniGridConfig cfg,
        int modId, int fileId, string? key, string? exp,
        Action<string, double?, double?> Step, CancellationToken ct = default)
    {
        // v1.3.4：Busy 由调用方（HandleNxmLinkAsync）管理 —— 旧版这里重复置位/复位
        // 会让外层 finally 提前解锁。
        string? zipPath = null;
        try
        {
            Step(LocService.Tf("正在获取下载地址（SMAPI 文件 #{0}）…", fileId), 8, null);
            var dl = await _nexus.GetNxmDownloadUrlAsync(modId, fileId, key, exp);
            if (dl.Url is null)
            {
                var refreshed = await ResolveDownloadUrlAsync(modId, fileId,
                    (msg, pct, speed) => Step(msg, pct, speed), ct, task);
                if (refreshed.Url is not null) dl = refreshed;
            }
            ct.ThrowIfCancellationRequested();
            if (dl.Url is null)
            {
                var msg = dl.Error ?? "获取下载地址失败";
                _center.Finish(task, false, msg);
                Notify();
                return;
            }

            zipPath = Path.Combine(StoragePaths.DownloadsDir, $"nxm-{modId}-{fileId}.zip");
            Directory.CreateDirectory(Path.GetDirectoryName(zipPath)!);
            var dlProgress = new Progress<NexusDownloadProgress>(
                p => Step(p.Message, p.Percent, p.SpeedMBps));
            task.Downloading = true;    // v1.3.32：进下载段
            Step(LocService.Tr("正在下载 SMAPI 安装器（你选择的版本）…"), 10, 0);
            var expectedMd5 = await ExpectedMd5Async(modId, fileId, ct);
            TrackPartialDownload(task, zipPath, ct);
            await _nexus.DownloadFileAsync(dl.Url, zipPath, dlProgress, ct, dl.Mirrors, expectedMd5,
                preservePartialOnCancellation: () => !MayDiscardHalfPack(task, ct));
            TrackPartialDownload(task, null, ct);
            if (ct.IsCancellationRequested)
            {
                if (MayDiscardHalfPack(task, ct))
                { try { File.Delete(zipPath); } catch { } }
                throw new OperationCanceledException(ct);
            }

            task.ArchivePath = zipPath;
            task.Downloading = false;   // v1.3.32：下载段结束
            Step(LocService.Tr("正在静默安装 SMAPI…"), 90, null);
            var progress = new Progress<UpdateService.InstallProgress>(
                p => Step(p.Message, p.Percent, p.SpeedMBps));
            task.Installing = true;
            await EnterInstallGateAsync(Step, 90, ct);
            string? err;
            try { err = await _updater.InstallSmapiZipAsync(zipPath, cfg.GamePath, progress); }
            finally { ExitInstallGate(); task.Installing = false; }
            if (err is not null)
            { _center.Finish(task, false, err); Notify(); return; }

            cfg.ModLastDownload[modId.ToString()] = DateTime.Now.ToString("yyyy-MM-dd");
            cfg.ModFileLastDownload[fileId.ToString()] = DateTime.Now.ToString("yyyy-MM-dd");
            cfg.ModInstalledFile[modId.ToString()] = fileId.ToString();
            _cfg.Save(cfg);
            var done = "安装完成：SMAPI（你选择的版本）";
            _center.Finish(task, true, done);
            Notify();
        }
        catch (OperationCanceledException)
        {
            if (!MayDiscardHalfPack(task, ct)) return;   // 包留着：暂停=续传，被取代=新一跑在用
            try { if (zipPath is not null && File.Exists(zipPath)) File.Delete(zipPath); } catch { }
            _center.Finish(task, false, LocService.Tr("已取消"));
        }
        catch (Exception ex)
        {
            _center.Finish(task, false, ex.Message);
            Notify();
        }
        finally { task.Installing = false; task.Downloading = false; }
    }

    /// <summary>
    /// v1.3.1：从 Nexus 页的 SMAPI 条目点「安装」→ 走 SMAPI 专属通道。
    /// 不碰 Nexus 的 zip（那是安装器不是 mod），直接用首页 SMAPI 更新的同一条管线：
    /// CheckSmapiAsync 拿 GitHub 官方安装包地址 → RunSmapiInstallerAsync 静默安装。
    /// </summary>
    private async Task<string?> InstallSmapiFromNexusEntryAsync()
    {
        var cfg = _cfg.Current;
        var task = _center.StartOrRestart("下载并安装 SMAPI - Stardew Modding API", "install", SmapiNexusId,
            out var alreadyRunning);
        if (alreadyRunning) return AlreadyRunning;   // SMAPI 已经在装：别叠第二个 worker

        async Task<string?> RunAsync(CancellationToken ct)
        {
            void Step(string msg, double? pct = null, double? speed = null) =>
                _center.Report(task, msg, pct, speed);

            Interlocked.Increment(ref _busyCount);
            try
            {
                Step(LocService.Tr("正在获取适配当前游戏的 SMAPI…"), 5);
                // v1.1.8：按当前游戏版本取对应 release（1.6+ = latest 4.x；1.4/1.5 等 = 历史 tag）
                var info = await _updater.CheckSmapiForGameAsync(
                    _game.ProbeSmapiVersion(cfg.GamePath),
                    _updater.GetGameVersion(cfg.GamePath), force: true);
                ct.ThrowIfCancellationRequested();
                if (info.InstallerZipUrl is null)
                {
                    var msg = info.Error ?? "没找到 SMAPI 安装包下载地址（GitHub 访问失败？稍后再试）";
                    _center.Finish(task, false, msg);
                    return msg;
                }
                if (info.HasUpdate is false && info.InstalledParsed)
                    Step(LocService.Tr("本地 SMAPI 已是最新，按重装执行…"), 8);

                // v1.3.4：SMAPI 安装含几百 MB 的 Mods 备份与游戏目录写入，全程持安装锁
                await EnterInstallGateAsync(Step, 8, ct);
                string? err;
                try
                {
                    ct.ThrowIfCancellationRequested();
                    // RunSmapiInstallerAsync 的进度（含备份/下载/解压/安装阶段）桥接到任务中心
                    var progress = new Progress<UpdateService.InstallProgress>(
                        p => Step(p.Message, p.Percent, p.SpeedMBps));
                    err = await _updater.RunSmapiInstallerAsync(info, cfg.GamePath, progress, ct);
                }
                finally { ExitInstallGate(); }
                if (ct.IsCancellationRequested
                    && (task.Status == "paused" || IsStaleRun(task, ct)))
                    return "已暂停";
                if (err is not null)
                { _center.Finish(task, false, LocService.Tr("安装失败：") + err); return LocService.Tr("安装失败：") + err; }

                var done = $"安装完成：SMAPI {info.LatestVersion ?? ""}".TrimEnd();
                _center.Finish(task, true, done);
                Notify();
                return null;
            }
            catch (OperationCanceledException ex)
            {
                return FinishIfTimeout(task, ex, ct)
                    ?? (task.Status == "paused" || IsStaleRun(task, ct) ? "已暂停" : "已取消");
            }
            catch (Exception ex)
            {
                _center.Finish(task, false, ex.Message);
                Notify();
                return ex.Message;
            }
            finally
            {
                task.Downloading = false;   // v1.3.37：暂停/取消也要摘掉「下载中」——否则「继续」的准备段会被当成正在下载
                Interlocked.Decrement(ref _busyCount);
                // 失败不摘 worker —— 「重试」要用它，条目在 Remove 时回收
                if (task.Status == "done")
                    _center.UnregisterResume(task);
            }
        }

        _center.RegisterResume(task, ct => Task.Run(() => RunAsync(ct), CancellationToken.None));
        return await Task.Run(() => RunAsync(task.Cts.Token));
    }

    public async Task HandleNxmLinkAsync(string link)
    {
        var parsed = TryParseNxm(link, out var pendingMod, out var pendingFile, out var pendingKey, out var pendingExp);
        // v1.3.44：这条路径以前一句话都不记 —— 于是「同一个 mod 怎么冒出第二行」只能靠猜。
        // 链接里的 key 是一次性凭据，只记 mod/file。
        AppLog.Info("Install", parsed
            ? $"收到 nxm 回流 mod={pendingMod} file={pendingFile}"
            : "收到无法解析的 nxm 链接（跳过）");

        // ── 第一件事：这条 nxm 是不是我们自己那个隐藏窗口撂出来的？ ──
        // N 网文件页必须带 &nmm=1 才会渲染下载面板，而那个面板会顺手触发一次 nxm://；
        // Windows 又把链接转回本进程。旧版不分青红皂白就开一行「下载并安装 X」，
        // 结果同一个 mod 在任务管理里出现「更新 Mod「X」」+「下载并安装 X」两行
        // （2026-11-04 用户反馈）。这里先认领：正在等直链的那个窗口就是它主人，
        // 把解析出来的真直链塞回去即可，不再新建任务。
        if (parsed && NexusWebDownloadService.HasPending(pendingMod, pendingFile))
        {
            NexusDownloadResult? hand = null;
            try
            {
                hand = await _nexus.GetNxmDownloadUrlAsync(pendingMod, pendingFile, pendingKey, pendingExp);
                if (NexusWebDownloadService.TryDeliver(pendingMod, pendingFile, hand.Url, hand.Mirrors))
                {
                    AppLog.Info("Install", $"nxm 回流已并入正在进行的任务 mod={pendingMod} file={pendingFile}");
                    Notify();
                    return;
                }
            }
            catch (Exception ex)
            {
                // 认领失败不能把整条回流堵死 —— 落到下面照旧走独立安装
                AppLog.Warn("Install", "nxm 回流合流失败：" + ex.Message);
            }
            // 2026-11-30：账号不一致 / 凭据失效（HTTP 400/401/403）属于「再点一次也不会好」的错误
            // —— 直接把人话原因交给正在等直链的那条任务。旧逻辑在这里只记一句「合流失败」就把
            // 回流丢掉，等待中的任务要一直挂到隐藏窗口超时，最后报一句笼统的
            // 「没能在 Nexus 页面拿到下载链接」，真正的账号问题反而看不见。超时 / 5xx 不判死：
            // 隐藏窗口可能还会再代按一次，下一张 nxm 还有机会。
            if (hand is { Url: null, Error: not null } && IsNxmAuthRejection(hand.Error)
                && NexusWebDownloadService.TryFailPending(pendingMod, pendingFile, hand.Error))
            {
                AppLog.Warn("Install", $"nxm 凭据解析被拒（{hand.Error}），已把原因交给等待中的任务");
                Notify();
                return;
            }
        }

        // v1.3.44：认领没成功也要先问一句「这个 mod 是不是已经在跑」。
        // 认领只认 (mod,file) 这一对；下载面板撂出来的 nxm 带的 fileId 和任务要的文件
        // 不一定同一个（面板默认最新 MAIN），对不上就落进这里 —— 旧实现于是又 Start 一行，
        // 任务管理里同一个 mod 并排两条。这里连「更新任务正在跑同一个 mod」也挡住。
        if (parsed && _center.AnyLiveFor(pendingMod))
        {
            AppLog.Info("Install",
                $"同一 mod 已有任务在跑，这条 nxm 回流不再开新行 mod={pendingMod} file={pendingFile}");
            return;
        }

        // 带号入场：这个 mod 上一次失败/暂停的那一行就地重开，而不是再排一条
        var task = _center.StartOrRestart("网页一键安装（Nexus）", "install",
            parsed && pendingMod > 0 ? pendingMod : null, out var alreadyRunning);
        if (alreadyRunning)
        {
            // 上面那道 AnyLiveFor 已经挡过一次；这里只是两次检查之间挤进来一跑的兜底
            AppLog.Info("Install",
                $"同一 mod 已有任务在跑，这条 nxm 回流不再开新行 mod={pendingMod} file={pendingFile}（行 {task.Id}）");
            return;
        }

        // v1.1.7：整段可重入 —— 暂停后继续重新挂 worker；半截包续传
        async Task RunAsync(CancellationToken ct)
        {
            string? zipPath = null;   // v1.1.3：取消清理用

            void Step(string msg, double? pct = null, double? speed = null) =>
                _center.Report(task, msg, pct, speed);

            Interlocked.Increment(ref _busyCount);
            try
            {
                Step(LocService.Tr("解析收到的 Nexus 下载链接…"), 2);
                if (!TryParseNxm(link, out var modId, out var fileId, out var key, out var exp))
                {
                    _center.Finish(task, false, LocService.Tr("无法解析链接"));
                    Notify();
                    return;
                }

                var cfg = _cfg.Current;
                if (!NexusService.IsAuthenticated)
                {
                    _center.Finish(task, false, LocService.Tr("还没登录 Nexus —— 先到「Nexus」页登录"));
                    Notify();
                    return;
                }
                if (string.IsNullOrWhiteSpace(cfg.GamePath))
                {
                    _center.Finish(task, false, LocService.Tr("还没设置游戏目录"));
                    Notify();
                    return;
                }

                // 解析出 modId 后把任务标题补上 mod 名称，方便在 /tasks 页识别
                task.NexusId = modId;   // 号先落，再取标题 —— 标题取失败也不该丢掉重发的凭据
                task.Title = LocService.Tr("下载并安装 ") + await ResolveModTitleAsync(modId, null);
                ct.ThrowIfCancellationRequested();

                // v1.3.1：SMAPI（mod 2400）网页回流同样转专属通道 —— Nexus 包是安装器
                // 不是 mod，普通管线必失败。
                // v1.3.2：带上 fileId —— 用户在 Nexus 选的就是他要的版本（如旧文件 4.5.1），
                // 旧版无视选择强拉 GitHub 最新（选 4.5.1 装成 4.5.2）。
                if (modId == SmapiNexusId)
                {
                    await InstallSmapiFromNxmAsync(task, cfg, modId, (int)fileId, key, exp, Step, ct);
                    return;
                }

                var expectedMd5 = await ExpectedMd5Async(modId, fileId, ct);
                var cached = CachedPack(modId, fileId);
                if (cached is not null
                    && await DownloadIntegrity.CheckMd5Async(cached, expectedMd5, ct,
                        progress: (b, _) => Step(LocService.Tf("正在校验缓存包完整性…（{0}）",
                            ResumableDownload.FormatBytes(b)), null, 0)) == DownloadIntegrity.Md5Verdict.Mismatch)
                {
                    AppLog.Warn("Download", $"缓存 MD5 不符，丢弃后重新下载 mod={modId} file={fileId}");
                    try { File.Delete(cached); } catch { }
                    cached = null;
                }
                var zip = cached ?? Path.Combine(StoragePaths.DownloadsDir, $"nxm-{modId}-{fileId}.zip");
                if (cached is null)
                {
                    zipPath = zip; // 只有这次新下载的路径可在取消时作为半截包清理目标
                    Directory.CreateDirectory(Path.GetDirectoryName(zip)!);
                    Step(LocService.Tf("正在获取下载地址（Mod #{0}）…", modId), 8);
                    // download_link.json 必须带认证头（OAuth Bearer）和 NXM 一次性 key/expires。
                    var dl = await _nexus.GetNxmDownloadUrlAsync(modId, fileId, key, exp);
                    if (dl.Url is null)
                    {
                        // 暂停后原 nxm key/expiry 可能已过期。重新走常规取链；免费账号会
                        // 自动用隐藏网页重新取一次新凭证，再从本地半截包的字节偏移续传。
                        var refreshed = await ResolveDownloadUrlAsync(modId, fileId,
                            (msg, pct, spd) => Step(msg, pct, spd), ct, task);
                        if (refreshed.Url is not null) dl = refreshed;
                    }
                    ct.ThrowIfCancellationRequested();
                    if (dl.Url is null)
                    {
                        _center.Finish(task, false, dl.Error ?? LocService.Tr("获取下载地址失败"));
                        Notify();
                        return;
                    }

                    var progress = new Progress<NexusDownloadProgress>(p =>
                        Step(p.Message, p.Percent, p.SpeedMBps));
                    task.Downloading = true;   // v1.3.32：进下载段
                    Step(LocService.Tr("正在下载…"), 12, 0);
                    TrackPartialDownload(task, zip, ct);
                    await _nexus.DownloadFileAsync(dl.Url, zip, progress, ct, dl.Mirrors, expectedMd5,
                        preservePartialOnCancellation: () => !MayDiscardHalfPack(task, ct));
                    TrackPartialDownload(task, null, ct);
                    if (ct.IsCancellationRequested)   // 下完才发现被移除/暂停 → 别装了
                    {
                        if (MayDiscardHalfPack(task, ct))
                        { try { File.Delete(zip); } catch { } }
                        throw new OperationCanceledException(ct);
                    }
                }
                else
                {
                    TrackPartialDownload(task, null, ct);
                    Step(LocService.Tf("正在安装（使用本机已下载文件 {0}）…", Path.GetFileName(cached)), 12);
                }
                ct.ThrowIfCancellationRequested();

                task.ArchivePath = zip;
                task.Downloading = false;   // v1.3.32：下载段结束（包已完整落地）

                // v1.3.4：安装段 —— 写入 Mods 全局串行
                string? nxmErr;
                string? modName = null;
                var nxmNotes = new List<string>();
                // 同直装：等锁 + InstallNew + 后续 Scan 整段不报进度，豁免看门狗
                using var nxmLongRun = _center.BeginLongRunning(task);
                // 令牌/压缩包已准备好；等待写入锁也属于安装阶段，暂停入口在此关闭。
                task.Installing = true;
                await EnterInstallGateAsync(Step, 100, ct);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    // 同直装：下载完成即满格 + 「安装中」
                    Step(LocService.Tr("正在安装到 Mods…"), 100);
                    var nxmTitle = task.Title.StartsWith("下载并安装 ") ? task.Title["下载并安装 ".Length..] : null;
                    // v1.6.5：Portraiture 素材包直接转换成 CP 肖像包（不再装框架）
                    // v1.1.8：同直装路径，InstallNew 丢线程池，避免冻住 UI
                    var (nxmPackReqs, nxmPackDesc) = await PackRequirementsIfManifestlessAsync(zip, modId);
                    nxmErr = await Task.Run(() => _mods.InstallNew(cfg.GamePath, zip, out modName, modId,
                        portraiturePackName: nxmTitle, cfg: _cfg, installNotes: nxmNotes,
                        packRequirements: nxmPackReqs, portraitureDescription: nxmPackDesc,
                        progress: msg => _center.Report(task, msg), ct: ct), ct);
                }
                finally { ExitInstallGate(); }
                if (IsStaleRun(task, ct)) return;   // 行归当前那一跑写
                if (nxmErr is null)
                {
                    _center.Finish(task, true, $"安装完成：{modName ?? "新 Mod"}"
                        + (nxmNotes.Count > 0 ? " · " + string.Join(" · ", nxmNotes) : ""));
                    Notify();
                    // P0-3：nxm 接管安装同样可能带肖像包
                    NotifyPortraits();

                    // 兜底：.nxm 一键安装也必须写下「已拥有这个 fileId」。缺了它，
                    // 作者没 bump manifest.Version 时（实测 mod 1839：包内 1.6.4 / N 网文件 1.6.7、
                    // mod 27100：包内 0.0.1 / N 网文件版本 "1"）ShouldShowUpdate 只能拿两个
                    // 不同命名空间的版本号比大小 → 更新提示永远消不掉。与 InstallFromNexus 同款写法。
                    try
                    {
                        cfg.ModLastDownload[modId.ToString()] = DateTime.Now.ToString("yyyy-MM-dd");
                        cfg.ModFileLastDownload[fileId.ToString()] = DateTime.Now.ToString("yyyy-MM-dd");
                        cfg.ModInstalledFile[modId.ToString()] = fileId.ToString();
                        // 版本号必须一起记：留空 ⇒ 快道（smapi.io 只给版本号、不给 fileId）那条路
                        // 再没有任何判据能认出「这一版我已经装过了」，⇧ 装上就消不掉
                        var nxmVer = (await _nexus.GetFileByIdAsync(modId, fileId, ct: ct))?.Version ?? "";
                        var guess = modName ?? "";
                        var scanned = await Task.Run(() => _mods.Scan(cfg.GamePath), ct);
                        var entry = NexusUpdateTruth.FindInstalledEntry(scanned, modId, guess);
                        if (entry is not null)
                        {
                            entry.NexusModId ??= modId;
                            NexusUpdateTruth.RecordInstall(cfg, entry, modId, fileId, nxmVer);
                        }
                        else
                            NexusUpdateTruth.RecordInstallByModId(cfg,
                                guess.Length > 0 ? guess : modId.ToString(), modId, fileId, nxmVer);
                        _cfg.Save(cfg);
                    }
                    catch (Exception rex) { AppLog.Warn("Install", ".nxm 安装后写下载/安装记录失败: " + rex.Message); }
                }
                else
                {
                    _center.Finish(task, false, LocService.Tr("安装失败：") + nxmErr);
                    Notify();
                }
            }
            catch (OperationCanceledException ex)
            {
                if (!MayDiscardHalfPack(task, ct)) return;   // 包留着：暂停=续传，被取代=新一跑在用
                try { if (zipPath is not null && File.Exists(zipPath)) File.Delete(zipPath); } catch { }
                FinishIfTimeout(task, ex, ct);
            }
            catch (Exception ex)
            {
                _center.Finish(task, false, ex.Message);
                Notify();
            }
            finally
            {
                task.Installing = false;
                task.Downloading = false;   // v1.3.37：暂停/取消也要摘掉「下载中」——否则「继续」的准备段会被当成正在下载
                Interlocked.Decrement(ref _busyCount);
                // 失败不摘 worker —— 「重试」要用它，条目在 Remove 时回收
                if (task.Status == "done")
                    _center.UnregisterResume(task);
            }
        }

        _center.RegisterResume(task, ct => Task.Run(() => RunAsync(ct), CancellationToken.None));
        await Task.Run(() => RunAsync(task.Cts.Token));
    }

    private void Notify() => OnChanged?.Invoke();

    /// <summary>P0-3：磁盘上肖像包/框架变化后让 Mods 页重扫。原来发的是 "portraits"（立绘页已移除，
    /// 没有订阅者）—— 而 Portraiture 肖像子包建在框架目录【里面】，Mods 页的文件监听
    /// 不开 IncludeSubdirectories 看不见，不显式触发就会「装上了但列表里没有」。</summary>
    private void NotifyPortraits()
    {
        try { _pageRefresh.Request("mods"); }
        catch { /* 刷新信号失败不影响安装结果 */ }
    }

    // ------------------------------------------------------------------
    // v1.2.0：一键安装缺失依赖
    // ------------------------------------------------------------------
    // 依赖以 SMAPI UniqueID（manifest Dependencies / ContentPackFor 宿主）声明，
    // Nexus 只认 modId —— 中间靠「官网搜索（免 key GraphQL，按下载数排序）→
    // 下载后校验 zip 内 manifest UniqueID」这道防错闭环打通：搜错候选最多浪费
    // 一次下载，绝不会装错 mod。传递闭包自动跟进：装上的依赖自己又缺什么，接着装。
    // SMAPI 本体是加载器不是普通 mod，单独提示不自动装。
    // Nexus 免费账户没有 API 直下权限（403）→ 命中一次后余下依赖全部转「需手动」
    // 并附 Nexus 页面链接，不再浪费 API 请求额度。
    // ------------------------------------------------------------------

    /// <summary>没有 manifest.json 的包（汉化补丁 / 覆盖型文件包 / Portraiture 肖像包）在 ModService 里
    /// 靠<b>包内路径</b>认宿主；整包只有一个裸 <c>zh.json</c> 时连那层路径都没有（实测 41314），此时
    /// 唯一说得出宿主是谁的地方，是作者在这个包自己页面上登记的那条前置。<b>肖像包还要带上正文</b>
    /// （实机 2026-11-25，55967：要求表整页是空的，只有正文写着「需要前置 Portraiture(999)」）。
    /// <para>所以：只在【整包没有 manifest.json】时才发这一次免 key 请求（Requirements + description
    /// 同一条 GraphQL），正常 mod 一次都不发；"有没有 manifest"交给 ModService.ArchiveHasManifest
    /// 按魔数分派 —— 用 ZipFile 直接 peek 会漏掉"扩展名叫 .zip、内容其实是 RAR"的包
    /// （实测 31795「Grandpa's Farm 中文翻译」）。</para></summary>
    private async Task<(IReadOnlyList<NexusRequirement>? Reqs, string? Description)>
        PackRequirementsIfManifestlessAsync(string zipPath, int? modId)
    {
        if (modId is not > 0) return (null, null);
        if (ModService.ArchiveHasManifest(zipPath)) return (null, null);
        try
        {
            var r = await _nexus.GetPackIntentAsync(modId.Value);
            return r is null ? (null, null) : (r.Value.Reqs, r.Value.Description);
        }
        catch (Exception ex)
        { AppLog.Warn("Install", $"读 #{modId} 页面登记的前置失败：{ex.Message}"); return (null, null); }
    }

    public sealed record DependencyRunItem(string Uid, string Status, string? Name, int? ModId, string? Detail);

    /// <summary>
    /// 一键安装缺失依赖。onlyUids 为 null = 全部缺失依赖；传入具体 UID 列表 =
    /// 只装这批（以及它们装上后新暴露的传递依赖）。preResolved = 确认弹窗已经
    /// 搜索解析过的 UID → modId（零搜索开销直接用，校验照做）。返回 null 表示
    /// 流程跑完（个别依赖可能转手动/失败）。
    /// </summary>
    public async Task<string?> InstallMissingDependenciesAsync(IReadOnlyList<string>? onlyUids = null,
        IReadOnlyDictionary<string, int>? preResolved = null)
    {
        if (Busy) return LocService.Tr("上一个安装还没完成，等它结束再试");
        var cfg = _cfg.Current;
        if (!NexusService.IsAuthenticated)
            return LocService.Tr("还没登录 Nexus —— 先到「Nexus」页登录");
        if (string.IsNullOrWhiteSpace(cfg.GamePath))
            return LocService.Tr("还没设置游戏目录 —— 先到「设置」页选择");

        // 2026-12-02：一条依赖一个任务行。
        // <para>原来整轮只挂一条「一键安装缺失依赖」，两个依赖的行在同一张卡片里滚同一段文案
        // （「正在处理 A…」→「正在获取 B 的文件信息…」），看不出谁装完了、谁还没开始
        // （用户反馈：「合并成一个任务太那啥了」）。现在每个依赖各占一行，有自己的状态。</para>
        // <para>这条 root 只剩两个用途：<b>整轮令牌</b>（暂停/移除 = 停掉整轮，依赖是串行的，
        // 分不出「只停这一条」）和<b>续传挂载点</b>。它不进任务列表（silent），用户看到的
        // 每一行都是某个依赖自己的进度。</para>
        var root = _center.Start(
            onlyUids is null ? "一键安装缺失依赖" : $"安装缺失依赖（{onlyUids.Count} 项）", "install", silent: true);
        TaskItem current = root;   // 当前正在处理的那个依赖任务（Step 报到它）
        async Task<string?> RunAsync(CancellationToken ct)
        {
        var runCt = ct;   // 这一跑的令牌；继续会换新令牌，旧 worker 不得再碰共享文件
        // 当前依赖自己的令牌：点这一行的「暂停/移除」只中断这一条；换下一个依赖时再换令牌。
        // 不能直接用 ct —— 那是 root 的，用户点的是某一行的按钮，得让它真能停下来。
        var ctNow = ct;
        // 从「暂停」点进来的（继续/重试）：上一跑停在暂停态的那一行不该继续赖在列表里。
        // 这一跑会重扫磁盘，同一个依赖会在下面的循环里重新建行接续（已装的不会再出现）。
        if (current.Status == "paused") _center.Remove(current);
        void Step(string msg, double? pct = null, double? speed = null) => _center.Report(current, msg, pct, speed);

        Interlocked.Increment(ref _busyCount);
        var outcomes = new List<DependencyRunItem>();
        // 这一行的终态：从 outcomes 里翻这一条依赖的结论（跳过 / 需手动 / 找不到 / 失败 /
        // 装成功都各记了一笔）。每个出口调一次 —— 漏一处的代价是那一行永远挂在
        // 「运行中」等看门狗回收。取消/暂停时不收尾：交给外层 catch 写「已暂停」。
        void CloseDep(string dep)
        {
            if (ctNow.IsCancellationRequested || current.Status != "running") return;
            var o = outcomes.LastOrDefault(x =>
                string.Equals(x.Uid, dep, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(o?.Name))
                current.Title = LocService.Tf("安装 {0}", o!.Name);
            // 与整轮口径一致：installed / manual / framework 都算走得通，
            // 只有 unresolved（N 网找不到）和 failed（下载/安装失败）是失败。
            var good = o is not null && o.Status is "installed" or "manual" or "framework";
            var finalLine = o?.Detail
                ?? (good ? LocService.Tf("✓ 已安装 {0}", o?.Name ?? dep) : null);
            // 成功不打扰（任务行自己变绿），失败才弹一条红 toast —— 原来整轮只弹
            // 一次，现在每条依赖各自收尾，得把「是哪一条失败了」说出来。
            _center.Finish(current, good, finalLine, announce: !good);
        }
        var toOpen = new List<string>();   // v1.2.2：需手动的依赖页面，结束时批量在浏览器打开
        var processed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // 依赖 UID → 声明它的父包 Nexus 页面号（跨轮累积：传递依赖在第二轮才露头时，
        // 第一轮记下的父包仍然用得上）。
        var parentsByDep = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        // 同一个依赖被几个父包各自要求到哪一版（依赖方 manifest 的 MinimumVersion 原样）。
        // 「这一版在不在某一页」只能靠它判 —— 官网要求表可能整页不存在（见 FindVersionProviderAsync）。
        var needsByDep = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var premiumBlocked = false;
        // 第一条走不通应用内直下的依赖到底为什么走不通（免费账号 403 / 人机验证 / 超时 / 关了内置网页）。
        // 只用来把话说准：整轮后续依赖都会沿用「转手动」这条路，文案里得写清真正的原因。
        string? premiumReason = null;
        string? zipPath = null;
        try
        {
                // onlyUids 只约束首轮（用户指定的那批）；装上的依赖自己又缺的传递依赖照样跟进
                // （两侧都过一遍清洗：清单里的依赖串可能是"UID＋中文译名"的脏串，比较得同口径）
                var allowedFirstRound = onlyUids is null ? null
                    : new HashSet<string>(onlyUids.Select(NormalizeDependencyUid), StringComparer.OrdinalIgnoreCase);
                var firstRound = true;

                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    // 每轮重扫磁盘 —— 上一轮装上的依赖可能自带新的缺失依赖（传递闭包）
                    var mods = _mods.Scan(cfg.GamePath);
                    // 已装 UID → 名字/N网id/版本。版本这一列是给下面的「够不够新」判据用的。
                    // 每轮重扫：本轮刚装上的依赖，下一轮就该在这张表里认得；
                    // 「同包子模块」判定也必须有它（子模块在 Nexus 上没有独立页面可搜）。
                    var installedMap = new Dictionary<string, (string Name, int? NexusId, string Version)>(StringComparer.OrdinalIgnoreCase);
                    foreach (var m in mods)
                        if (!string.IsNullOrWhiteSpace(m.UniqueID))
                            installedMap[m.UniqueID.Trim()] = (string.IsNullOrWhiteSpace(m.Name) ? m.Folder : m.Name,
                                m.NexusModId, m.Version ?? "");

                    var batch = new List<string>();
                    // 已装版本表：判「装着但太旧」用（与 installedMap 同一份数据）
                    var installedVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in installedMap) installedVersions[kv.Key] = kv.Value.Version;
                    foreach (var m in mods)
                    {
                        // 该装/该换的依赖由 DependencyRules 一处判定 —— 必需依赖缺了就装、太旧也换；
                        // 可选依赖只在「装着但太旧」时才算（没装是作者允许的状态）。
                        // 实机 2026-10-29：弹窗按 UI 那份清单列出了 GMCM，而这里只遍历必需依赖，
                        // 任务跑了个空 —— 点了「开始安装」什么也没发生。
                        foreach (var dep0 in DependencyRules.DepsToProcess(m, installedVersions))
                        {
                            // v1.6.0：清单里的依赖串不一定只有 UID —— 实测有
                            // 「aedenthorn。自定义墙壁和地板…」这种把中文译名接在 UID 后面的写法。
                            // 原样拿去搜索必然 0 命中，还会让「已装」比对永远对不上（每轮都当缺的）。
                            var dep = NormalizeDependencyUid(dep0);
                            if (string.IsNullOrWhiteSpace(dep) || processed.Contains(dep)) continue;
                            if (firstRound && allowedFirstRound is not null && !allowedFirstRound.Contains(dep)) continue;
                            // 记下父包要求的那一版（逐字留着，不折成 ≥ 门槛）—— 后面靠它认
                            // 「哪一页的文件表里真有这一版」。
                            if (m.DependencyMinVersions.TryGetValue(dep, out var needVer)
                                && !string.IsNullOrWhiteSpace(needVer))
                            {
                                if (!needsByDep.TryGetValue(dep, out var nl))
                                    needsByDep[dep] = nl = new List<string>();
                                if (!nl.Contains(needVer.Trim(), StringComparer.OrdinalIgnoreCase))
                                    nl.Add(needVer.Trim());
                            }
                            // 记下"这个依赖是谁的前置"：官网的 Requirements 表挂在父包身上，
                            // 拿父包页面号去问它，比按 UID 拆词全站搜索准得多。
                            if (m.NexusModId is > 0)
                            {
                                if (!parentsByDep.TryGetValue(dep, out var par))
                                    parentsByDep[dep] = par = new List<int>();
                                if (!par.Contains(m.NexusModId.Value)) par.Add(m.NexusModId.Value);
                            }
                            if (!batch.Contains(dep, StringComparer.OrdinalIgnoreCase)) batch.Add(dep);
                        }
                    }
                firstRound = false;
                if (batch.Count == 0) break;

                foreach (var dep in batch)
                {
                    ct.ThrowIfCancellationRequested();
                    processed.Add(dep);

                    // ── 这一条依赖自己的任务行 ──
                    // 标题先用 UID，解析到 mod 名之后在 CloseDep 里就地改成名字：UID 虽然长，
                    // 但至少是用户能在 manifest 里对上的那串；写成「依赖 1/2」反而认不出是谁。
                    current = _center.Start(LocService.Tf("安装 {0}", dep), "install");
                    // 点这一行的「继续」= 重跑整轮 —— 流程本来就是重扫磁盘找「还缺什么」，
                    // 已装的不会再出现，所以等价于「接着装剩下的」。
                    _center.RegisterResume(current,
                        token => Task.Run(() => RunAsync(token), CancellationToken.None));
                    // 这一行能停：它自己的 Cts ∪ 整轮令牌（整轮被暂停时一起停）
                    var depCts = CancellationTokenSource.CreateLinkedTokenSource(ct, current.Cts.Token);
                    ctNow = depCts.Token;


                    // 这一行的进度从 0 起算：每条依赖各占一条任务，分母就是它自己。
                    // 以前这里是 idx*90/(total+1) —— 那是「整轮一条任务」时代给第几个
                    // 依赖留的刻度，拆成一行一条之后它变成「刚开始就 45%」（本轮只剩
                    // 1 个依赖时 1*90/2），用户第一眼就以为快装完了（2026-12-02 截图）。
                    Step(LocService.Tf("正在处理 {0}…", dep), 0);


                    // ① 加载器本体不是 mod，自动装不进去
                    if (dep.Equals("SMAPI", StringComparison.OrdinalIgnoreCase))
                    {
                        outcomes.Add(new DependencyRunItem(dep, "framework", "SMAPI", null,
                            "SMAPI 是 mod 加载器本体，无法作为普通 mod 安装 —— 请用 SMAPI 安装器（启动器首页可检查/更新 SMAPI）"));
                        CloseDep(dep);
                        continue;
                    }

                    // ①a 这条依赖串压根不是 UID（汉化包改清单时把中文译名接到了 UID 后面）。
                    // 搜索不可能命中，跟已装列表也永远对不上 —— 与其印「搜索不到匹配的 mod」
                    // 让人以为是自己眼神不好，不如直说这条串本身是坏的，并给一个能搜的入口。
                    if (!LooksLikeUniqueId(dep))
                    {
                        AppLog.Warn("Install", $"依赖串不像 UID，跳过自动解析：{dep}");
                        var ascii = new string(dep.TakeWhile(IsUidChar).ToArray()).Trim('.', '_', '-');
                        toOpen.Add("https://www.nexusmods.com/stardewvalley/search/?gsearch="
                            + Uri.EscapeDataString(ascii.Length >= 3 ? ascii : dep) + "&gsearchtype=mods");
                        outcomes.Add(new DependencyRunItem(dep, "unresolved", null, null,
                            "父包 manifest 里这条依赖写的不是 UID（夹了中文/说明文字），任何搜索都不会命中 —— "
                            + "已打开 N 网搜索页，请人工确认后点 Mod Manager Download"));
                        Step(LocService.Tf("✗ {0}：清单里这条依赖不是 UID，无法自动匹配", dep));
                        CloseDep(dep);
                        continue;
                    }

                    // ①b 同包子模块：它不是独立 mod，Nexus 上没有它的页面（实测 shurmash 名下只有
                    // 2 个 mod，没有 LewdDew_Valley_helper）。发搜索等于白费一次请求，再把人领到
                    // 一个不存在的页面上 —— 该领他去的是宿主 mod 的页面。
                    if (ModService.BundledParentOf(dep, installedMap.Keys) is string parentUid
                        && installedMap.TryGetValue(parentUid, out var parent))
                    {
                        outcomes.Add(new DependencyRunItem(dep, "manual", parent.Name, parent.NexusId,
                            LocService.Tf("「{0}」是「{1}」包内的子模块，Nexus 上没有它的独立页面 —— 重装或更新「{1}」就会带上它。", dep, parent.Name)));
                        if (parent.NexusId is int pid)
                            toOpen.Add($"https://www.nexusmods.com/stardewvalley/mods/{pid}");
                        Step(LocService.Tf("⏭ {0}：「{1}」包内子模块，随宿主一起装", dep, parent.Name));
                        CloseDep(dep);
                        continue;
                    }

                    // ② 候选解析（v1.2.3 惰性化）：已知候选（弹窗预解析 + 配置缓存）零搜索
                    // 直接用，全部校验落空才走官网搜索降级 —— 重复安装/连续装依赖省掉整轮
                    // GraphQL 请求。premiumBlocked 快速通道只需要一个候选 id 生成手动链接。
                    List<NexusModListEntry> cands;
                    parentsByDep.TryGetValue(dep, out var parents);

                    // ── 版本证据闸（实机 2026-10-12）──
                    // 父包对这条依赖写了 MinimumVersion 时，「装哪一版」是有硬证据的：
                    // 只有「文件版本表里含有要求那一版」的页面才算数，一页都没有 ⇒ 不给页面号。
                    // 本机那份来自的页<b>不是</b>答案 —— 它可能就是原作者那页（完美手册要
                    // 0.6.4-unofficial-mushymato.0，focustense 的 28870 整页最高 0.6.1，
                    // 而我们一遍遍把用户领回去，红字永远消不掉）。
                    // 2026-12-03：这条闸原来只在「本机已装」时开。装的人是空的（纯缺失）时，
                    // 先按名字猜一页 → 猜中 28870 → 装 0.6.1 → 红字仍在 → 再走一遍本闸换 43861，
                    // 白扣一次下载、白等一轮安装。既然父包已经给了版本证据，缺失时也该先用它。
                    int? provider = null;
                    string providerName = "";
                    var needs = needsByDep.TryGetValue(dep, out var needList) ? needList : new List<string>();
                    var haveInstalled = installedMap.TryGetValue(dep, out var installedDep);
                    // 要求串读不出版本号（四段式/夹中文）时不启用硬证据：逐字比较可能永不命中，
                    // 据此拦下载等于把"父包版本串写坏了"变成"这个依赖永远装不上"。
                    var needsAreVerifiable = needs.Count > 0 && needs.All(n => VersionUtil.IsParseable(n));
                    if (needs.Count > 0 && (haveInstalled || needsAreVerifiable))
                    {
                        var hit = await FindDependencyProviderAsync(
                            cfg, dep, needs, haveInstalled ? installedDep!.NexusId : null, parents);
                        if (hit is (int hid, string hname)) { provider = hid; providerName = hname; }
                    }
                    // 硬失败闸：本机装着（口径不变），或者没装但版本串读得出来 —— 都不许退回"猜一页"。
                    // 后者原来会装上一个版本不对的包，装完红字还在，用户以为装过了。
                    if (provider is null && needsAreVerifiable)
                    {
                        var needLabel = string.Join("、", needs);
                        var haveVer = haveInstalled ? installedDep!.Version : null;
                        Step(LocService.Tf("✗ {0}：N 网候选页都没有 {1} 这一版", dep, needLabel));
                        outcomes.Add(new DependencyRunItem(dep, "manual", dep, null,
                            haveVer is null
                                ? LocService.Tf("要求 {0}；候选页的文件版本表里没有这一版"
                                    + " —— 这一版可能只在 GitHub 等站外发布，不再指向任何 N 网页面", needLabel)
                                : LocService.Tf("要求 {0}，本机 {1}；候选页的文件版本表里没有这一版"
                                    + " —— 这一版可能只在 GitHub 等站外发布，不再指向任何 N 网页面",
                                    needLabel, haveVer)));
                        CloseDep(dep);
                        continue;
                    }

                    if (premiumBlocked)
                    {
                        if (provider is int provId)
                        {
                            Step(LocService.Tf("⏭ {0}：应用内没能自动下载，已打开有 {1} 那一版的页面",
                                dep, string.Join("、", needs)));
                            outcomes.Add(new DependencyRunItem(dep, "manual", providerName, provId,
                                "已在浏览器打开这一版真正所在的页面 —— 点「Mod Manager Download」，启动器会自动接管下载（应用内通道未取到链接）"));
                            toOpen.Add($"https://www.nexusmods.com/stardewvalley/mods/{provId}");
                            CloseDep(dep);
                            continue;
                        }
                        var face = await FirstCandidateAsync(cfg, dep, preResolved, parents);
                        if (face.Face is not { } hit)
                        {
                            // 搜索"没答上"（断网/限流）不等于"没有" —— 这两种结局对人的意义完全不同：
                            // 前者再点一次就可能装上，后者得自己去找页面。
                            if (face.Answered)
                            {
                                Step(LocService.Tf("✗ {0}：Nexus 搜索不到匹配的 mod，已打开搜索页转人工", dep));
                                AddUnresolvedOutcome(dep, toOpen, outcomes);
                                CloseDep(dep);
                            }
                            else
                            {
                                Step(LocService.Tf("✗ {0}：N 网搜索这次没答上来（网络/限流），已打开搜索页转人工", dep));
                                AddUnresolvedOutcome(dep, toOpen, outcomes, searchUnanswered: true);
                                CloseDep(dep);
                            }
                            CloseDep(dep);
                            continue;
                        }
                        Step(LocService.Tf("⏭ {0}：应用内没能自动下载，已打开网页转手动", dep));
                        outcomes.Add(new DependencyRunItem(dep, "manual", hit.Name, hit.Id,
                            dep.Equals(ModService.PortraitureFrameworkUid, StringComparison.OrdinalIgnoreCase)
                                ? "Portraiture 框架需手动下载 —— 点「Mod Manager Download」后启动器自动接管；装好后肖像包会列在 Mods 页，游戏内按 P 切换"
                                : "已在浏览器打开此页面 —— 点「Mod Manager Download」，启动器会自动接管下载安装（应用内通道未取到链接）"));
                        toOpen.Add($"https://www.nexusmods.com/stardewvalley/mods/{hit.Id}");
                        CloseDep(dep);
                        continue;
                    }

                    cands = await KnownCandidatesAsync(cfg, dep, preResolved,
                        installedMap.TryGetValue(dep, out var ownDep) ? ownDep.NexusId : null, parents);
                    // 有版本证据的那一页排最前；本机那份来自的页只当兜底。
                    if (provider is int firstId)
                        cands = cands.Where(c => c.Id != firstId)
                            .Prepend(new NexusModListEntry(firstId, providerName, "", "", 0, ""))
                            .ToList();
                    var searched = false;
                    // 这一轮搜索有没有真的问出结果：没答上（断网/限流）不能说成"搜不到"
                    var searchAnswered = false;
                    string? lastErr = null;
                    // 名字对得上、包里的 UID 却对不上的那一页（被接手 / 作者改过 UID）。
                    // 它比"下载/安装失败"有用得多：用户看到的红字要能解释"N 网有同名页面为什么装不上"。
                    string? uidConflict = null;
                    string? uidConflictName = null;
                    var uidConflictId = 0;
                    var ok = false;
                    while (true)
                    {
                        // ③ 逐候选：下载 → 校验 UniqueID → 安装（每批最多试 3 个，免费限速下省带宽）
                        foreach (var c in cands.Take(3))
                        {
                            ctNow.ThrowIfCancellationRequested();
                            Step(LocService.Tf("正在获取 {0} 的文件信息…", c.Name));
                            var file = await _nexus.GetLatestMainFileAsync(c.Id, patient: true, ct: ctNow);
                            if (file is null) { lastErr = LocService.Tr("找不到可下载的文件"); continue; }

                            // ── 同页分支闸（实机 2026-11-16）──
                            // 这一页的当前主文件本机已装过、UID 与要求不同：再下也是同一个包
                            // （下完的 UID 校验照样会拒），在下载之前就跳过，别白耗下载额度。
                            // 3010 页现在是 Platonymous 的 Redux，Durin's Rest 要的仍是
                            // aedenthorn 的 UID —— 名字封面全同，用户看着「缺的」就是「装着的」。
                            var fork = SamePageForkEntry(mods, cfg, c.Id, file.FileId, dep);
                            if (fork is not null)
                            {
                                var forkUid = fork.UniqueID.Trim();
                                lastErr = LocService.Tf("页面「{0}」的当前主文件本机已装，UID 是 {1}，不是 {2}",
                                    c.Name, forkUid, dep);
                                uidConflict = LocService.Tf(
                                    "N 网「{0}」的当前主文件本机已装过，它的 UID 是 {1}，不是需要的 {2} —— 重新下载也是同一个包，已跳过下载",
                                    c.Name, forkUid, dep);
                                uidConflictName = c.Name;
                                uidConflictId = c.Id;
                                AppLog.Info("Install", $"[同页分支] {dep} → 页面 {c.Id} 主文件 {file.FileId} 本机已装（{forkUid}），跳过下载");
                                continue;
                            }

                            var cached = CachedPack(c.Id, file.FileId);
                            if (cached is not null
                                && await DownloadIntegrity.CheckMd5Async(cached, file.Md5, ctNow,
                                    progress: (b, _) => Step(LocService.Tf("正在校验缓存包完整性…（{0}）",
                                        ResumableDownload.FormatBytes(b)), null, 0))
                                    == DownloadIntegrity.Md5Verdict.Mismatch)
                            {
                                AppLog.Warn("Download", $"依赖缓存 MD5 不符，丢弃后重新下载 mod={c.Id} file={file.FileId}");
                                try { File.Delete(cached); } catch { }
                                cached = null;
                            }
                            NexusDownloadResult? dl = null;
                            if (cached is null)
                            {
                                // 免费账号先走应用内隐藏窗口；两条路都失败才转手动。
                                dl = await ResolveDownloadUrlAsync(c.Id, file.FileId,
                                    (msg, pct, spd) => Step(msg, pct, spd), ctNow, current);
                                if (dl.NeedsPremium)
                                {
                                    premiumBlocked = true;
                                    // 记下这一路的真实原因：NeedsPremium 只是个"没法在应用内下"的
                                    // 统称 —— 可能是免费账号 403，也可能是这台机器过不去人机验证、
                                    // 取链超时、或者用户在设置里关了内置网页。以前一律印成
                                    // 「Nexus 直下需要 Premium」，把后面几种情况都说错了。
                                    premiumReason ??= string.IsNullOrWhiteSpace(dl.Error) ? null : dl.Error;
                                    lastErr = "premium";
                                    break;
                                }
                                if (dl.Url is null) { lastErr = dl.Error ?? "获取下载地址失败"; continue; }
                            }

                            zipPath = cached ?? Path.Combine(StoragePaths.DownloadsDir, $"dep-{c.Id}-{file.FileId}.zip");
                            Directory.CreateDirectory(Path.GetDirectoryName(zipPath)!);
                            try
                            {
                                if (cached is null)
                                {
                                    var progress = new Progress<NexusDownloadProgress>(p => Step(p.Message, p.Percent, p.SpeedMBps));
                                    Step(LocService.Tf("正在下载 {0}…", c.Name), null, 0);
                                    // v1.3.32：依赖是「下一个装一个」，每一轮各自进出下载段 ——
                                    // 行首在「下载中 / 安装中」之间来回切，比一直挂「准备中」诚实
                                    current.Downloading = true;
                                    TrackPartialDownload(current, zipPath, ctNow);
                                    await _nexus.DownloadFileAsync(dl!.Url!, zipPath, progress,
                                        ctNow, dl.Mirrors, file.Md5,
                                        preservePartialOnCancellation: () => !MayDiscardHalfPack(current, ctNow));
                                    TrackPartialDownload(current, null, ctNow);
                                    current.Downloading = false;
                                }
                                else
                                {
                                    TrackPartialDownload(current, null, ctNow);
                                    Step(LocService.Tf("使用本机已下载的 {0}…", c.Name));
                                }
                                if (ctNow.IsCancellationRequested)
                                    return current.Status == "paused" ? "已暂停" : "已取消";

                                // 下载段已经把百分比推到 100（NexusDownloadProgress 是 0-100
                                // 的原始值），安装段就停在 100 —— 和单包直装同一口径
                                // （见 InstallSingleAsync 的「正在安装到 Mods…」也是 100）。
                                // 以前这里写 idx*95/(total+1)，会在下完之后把进度条拽回去。
                                Step(LocService.Tf("正在安装 {0}…", c.Name), 100);
                                string? modName = null;
                                // 解压 + 肖像校验 + CP 转换，期间不报任何进度 ⇒ 豁免看门狗，
                                // 否则装大包时会被误判成"工人已死"（实测这段可达 50s+）。
                                using var depLongRun = _center.BeginLongRunning(current);
                                current.Installing = true;
                                await EnterInstallGateAsync(Step, 100, ctNow);
                                string? err;
                                try
                                {
                                    ctNow.ThrowIfCancellationRequested();
                                    err = await Task.Run(() => _mods.InstallNew(cfg.GamePath, zipPath, out modName, c.Id,
                                        requireUniqueId: dep, cfg: _cfg), ctNow);
                                }
                                finally
                                {
                                    ExitInstallGate();
                                    current.Installing = false;
                                }
                                if (err is not null && err.StartsWith(ModService.UidMismatchError, StringComparison.Ordinal))
                                {
                                    // 哨兵值后面可能挂着包里真实的 UID（"uniqueid-mismatch|X.Y,Z.W"）
                                    var found = err.Length > ModService.UidMismatchError.Length
                                        ? err[(ModService.UidMismatchError.Length + 1)..] : "";
                                    lastErr = found.Length > 0
                                        ? LocService.Tf("页面「{0}」里装的其实是 {1}，不是 {2}", c.Name, found, dep)
                                        : LocService.Tf("候选「{0}」不含 {1}，换下一个", c.Name, dep);
                                    // 页面名与依赖名字段对得上 ⇒ 大概率是"正主被接手/改了 UID"，
                                    // 这条要留到最后说，不能让它被后面几个明显不相关的候选覆盖掉。
                                    if (found.Length > 0 && NameMatchScore(dep, c.Name) > 0)
                                    {
                                        uidConflict = LocService.Tf(
                                            "N 网「{0}」名字对得上，但包里已经是 {1} —— 这个页面被接手或改过 UID，装上也满足不了 {2}",
                                            c.Name, found, dep);
                                        uidConflictName = c.Name;
                                        uidConflictId = c.Id;
                                    }
                                    continue;
                                }
                                if (err is not null) { lastErr = err; continue; }

                                // 成功：记住解析结果 + 与直装同款的收尾（更新队列/最后下载日期/刷新列表）
                                cfg.DependencyNexusIds[dep] = c.Id;
                                cfg.ModLastDownload[c.Id.ToString()] = DateTime.Now.ToString("yyyy-MM-dd");
                                cfg.ModFileLastDownload[file.FileId.ToString()] = DateTime.Now.ToString("yyyy-MM-dd");
                                cfg.ModInstalledFile[c.Id.ToString()] = file.FileId.ToString();
                                _cfg.Save(cfg);
                                outcomes.Add(new DependencyRunItem(dep, "installed", modName ?? c.Name, c.Id,
                                    dep.Equals(ModService.PortraitureFrameworkUid, StringComparison.OrdinalIgnoreCase)
                                        ? "Portraiture 框架已装 —— 供声明依赖它的 mod 使用；肖像包装进它的 Portraits/ 目录，游戏内按 P 切换"
                                        : null));
                                Step(LocService.Tf("✓ 已安装 {0}（{1}）", modName ?? c.Name, dep));
                                Notify();
                                // P0-3：装上的依赖可能带肖像内容/框架 → Mods 页重扫
                                NotifyPortraits();
                                ok = true;
                                break;
                            }
                            finally
                            {
                                // 成功下载的 dep 包保留给重试复用；仅删除不完整/损坏的缓存。
                                try
                                {
                                    if (cached is null && zipPath is not null && File.Exists(zipPath)
                                        && !ModService.ArchiveReadable(zipPath)) File.Delete(zipPath);
                                }
                                catch { }
                                zipPath = null;
                            }
                        }
                        // 已知候选全落空 → 官网搜索降级（每依赖只搜一轮，搜完仍不行就认命）
                        if (ok || premiumBlocked || searched) break;
                        searched = true;
                        Step(cands.Count > 0
                            ? LocService.Tf("已知候选不匹配，正在搜索 {0}…", dep)
                            : $"正在搜索 {dep}…");
                        var srch = await SearchDependencyCandidatesAsync(dep);
                        cands = srch.Hits;
                        searchAnswered = srch.Answered;
                        if (cands.Count == 0) break;
                    }

                if (ok) { CloseDep(dep); continue; }
                if (premiumBlocked)
                {
                    var face = cands.Count > 0 ? cands[0] : null;
                    outcomes.Add(new DependencyRunItem(dep, "manual", face?.Name, face?.Id,
                        "已在浏览器打开此页面 —— 点「Mod Manager Download」，启动器会自动接管下载安装（应用内通道未取到链接）"));
                    // 把真实原因带上：这句原本恒为「Nexus 直下需要 Premium」，而免费账号能走
                    // 内置网页时根本不缺这一档权限 —— 用户看到的是个错原因，也就没法自救。
                    Step(string.IsNullOrWhiteSpace(premiumReason)
                        ? LocService.Tf("⏭ {0}：应用内没能自动下载，已打开网页转手动", dep)
                        : LocService.Tf("⏭ {0}：应用内没能自动下载（{1}），已打开网页转手动", dep, premiumReason));
                    if (face is not null) toOpen.Add($"https://www.nexusmods.com/stardewvalley/mods/{face.Id}");
                    CloseDep(dep);
                }
                    // UID 变了的那一页：这不是"下载失败"，是"N 网上的正主换了身份"。
                    // 归到「需手动」并带上页面号，用户点进去能看到作者说明；说成"失败"只会让人一直重试。
                    else if (uidConflict is not null)
                    {
                        outcomes.Add(new DependencyRunItem(dep, "manual", uidConflictName, uidConflictId,
                            uidConflict));
                        Step(LocService.Tf("⏭ {0}：{1}", dep, uidConflict));
                        if (uidConflictId > 0)
                            toOpen.Add($"https://www.nexusmods.com/stardewvalley/mods/{uidConflictId}");
                        CloseDep(dep);
                    }
                    else if (searched && cands.Count == 0 && searchAnswered)
                    {
                        Step(LocService.Tf("✗ {0}：Nexus 搜索不到匹配的 mod，已打开搜索页转人工", dep));
                        AddUnresolvedOutcome(dep, toOpen, outcomes);
                        CloseDep(dep);
                    }
                    else if (searched && cands.Count == 0)
                    {
                        // 搜索一发都没答上：这是网络/限流，不是"没有这个 mod"，说法必须分开，
                        // 否则用户会照着"找不到"的结论自己去找一个其实存在的页面。
                        Step(LocService.Tf("✗ {0}：N 网搜索这次没答上来（网络/限流），已打开搜索页转人工", dep));
                        AddUnresolvedOutcome(dep, toOpen, outcomes, searchUnanswered: true);
                        CloseDep(dep);
                    }
                    else
                    {
                        var face = cands.Count > 0 ? cands[0] : null;
                        outcomes.Add(new DependencyRunItem(dep, "failed", face?.Name, face?.Id,
                            lastErr ?? "下载/安装失败"));
                        Step($"✗ {dep}：{lastErr}");
                        CloseDep(dep);
                    }
                }
                if (processed.Count > 200) break;   // 防御：异常清单不至于无限跑
            }

            var done = outcomes.Count(o => o.Status == "installed");
            var manualC = outcomes.Count(o => o.Status is "manual" or "framework");
            var unresolvedC = outcomes.Count(o => o.Status == "unresolved");
            var failedC = outcomes.Count(o => o.Status == "failed");
            var sb = new StringBuilder();
            if (done > 0) sb.Append($"已安装 {done} 个依赖");
            if (manualC > 0) sb.Append(sb.Length > 0 ? $"；{manualC} 个需手动" : $"{manualC} 个需手动");
            if (unresolvedC > 0) sb.Append(sb.Length > 0 ? $"；{unresolvedC} 个未找到" : $"{unresolvedC} 个未找到");
            if (failedC > 0) sb.Append(sb.Length > 0 ? $"；{failedC} 个失败" : $"{failedC} 个失败");
            var summary = sb.Length == 0 ? "没有需要安装的缺失依赖" : sb.ToString();
            // v1.2.3：只有 unresolved/failed 才算任务失败 —— "需手动"（免费账户开网页）
            // 是规划内的正常出路，按成功收尾，末行摘要不显示成红叉。
            // root 是 silent 的，这条只落状态不给人看；每一条依赖自己的结论在 CloseDep 里已经
            // 各自写进了对应的任务行（失败的那几条还会各自弹一条 toast）。
            _center.Finish(root, failedC == 0 && unresolvedC == 0, summary);

            // v1.2.2：免费账户/搜不到的依赖 —— 结束时把页面批量在默认浏览器打开，
            // 用户逐个点「Mod Manager Download」，nxm 接管链路自动下载安装进 Mods
            //（免费下载的一次性 key 只能由网页点击产生，无法在应用里直接替用户完成）。
            // 上限 12 个防标签页风暴。SMAPI 本体不开页面（它有独立安装器）。
            // v1.2.3：不再往任务日志写"已在浏览器打开…"提示行（浏览器弹窗本身就是告知）。
            if (toOpen.Count > 0)
            {
                foreach (var url in toOpen.Take(12))
                {
                    try { UpdateService.OpenUrl(url); } catch { }
                }
            }
            Notify();
            // P0-3：本轮装上过依赖（含 Portraiture）→ Mods 页一次性重扫
            if (outcomes.Any(o => o.Status == "installed"
                    || o.Uid.Equals(ModService.PortraitureFrameworkUid, StringComparison.OrdinalIgnoreCase)))
                NotifyPortraits();
            return null;
        }
        catch (OperationCanceledException ex)
        {
            // 这里的「谁被停了」是当前依赖那一行，不是 root —— 用户点的是那一行的暂停/移除。
            if (MayDiscardHalfPack(current, ct))
                try { if (zipPath is not null && File.Exists(zipPath)) File.Delete(zipPath); } catch { }
            return FinishIfTimeout(current, ex, runCt)
                ?? (current.Status == "paused" ? "已暂停" : "已取消");
        }
        catch (Exception ex)
        {
            _center.Finish(root, false, LocService.Tr("一键装依赖失败：") + ex.Message);
            return ex.Message;
        }
        finally
        {
            root.Installing = false;
            current.Installing = false;
            Interlocked.Decrement(ref _busyCount);
            if (current.Status == "done") _center.UnregisterResume(current);
        }
        }

        _center.RegisterResume(root, token => Task.Run(() => RunAsync(token), CancellationToken.None));
        return await Task.Run(() => RunAsync(root.Cts.Token), CancellationToken.None);
    }

    /// <summary>确认弹窗的展示信息：UID → (mod 名, Nexus modId, 封面)。
    /// 免 key GraphQL 的命中要过 <see cref="SearchHitIdentifies"/>（作者段＋名字段双闸）
    /// 才敢拿出来当"这个依赖是谁"
    /// —— 实际安装仍以下载后的 UniqueID 校验为准，但展示错了会把人直接带去别人的 mod 页。</summary>
    public sealed record DependencyDisplayInfo(string Uid, string? Name, int? ModId, string? CoverUrl);

    /// <summary>unresolved 收尾：结果项 + Nexus 站内搜索页链接（转人工确认，结束时统一开浏览器）。
    /// <para><paramref name="searchUnanswered"/> = 搜索一次都没答上（断网/限流）—— 这时给的是
    /// "再点一次可能就行"，不是"这个 mod 不存在"，文案与详情都得分开写。</para></summary>
    private void AddUnresolvedOutcome(string dep, List<string> toOpen, List<DependencyRunItem> outcomes,
        bool searchUnanswered = false)
    {
        toOpen.Add("https://www.nexusmods.com/stardewvalley/search/?gsearch="
            + Uri.EscapeDataString(UidSearchTerms(dep).FirstOrDefault() ?? dep)
            + "&gsearchtype=mods");
        outcomes.Add(new DependencyRunItem(dep, "unresolved", null, null,
            searchUnanswered
                ? "N 网搜索这次没答上来（网络或限流），已打开搜索页 —— 稍后重试一次，或在页上人工确认后点 Mod Manager Download"
                : "自动搜索不到这个依赖 —— 已打开 Nexus 搜索页，请人工确认后点 Mod Manager Download（启动器会自动接管）"));
    }


    /// <summary>
    /// 解析出可读的 mod 名称用于任务标题（/tasks 页需要显示"在下载哪个 mod"）。
    /// 网络请求拿不到名称时回退到传入的 fallback 或 "Mod #{id}"。
    /// </summary>
    private async Task<string> ResolveModTitleAsync(int modId, string? fallbackName)
    {
        try
        {
            var info = await _nexus.GetModAsync(modId);
            if (!string.IsNullOrWhiteSpace(info?.Name)) return info.Name;
        }
        catch (Exception __ex) { AppLog.Warn("InstallService", __ex.Message); }
        return string.IsNullOrWhiteSpace(fallbackName) ? $"Mod #{modId}" : fallbackName;
    }

    /// <summary>nxm 凭据解析失败里，哪些属于「重试也不会好」的账号 / 凭据问题
    /// （文案见 <see cref="NexusService.GetNxmDownloadUrlAsync"/> 的 HTTP 400/401/403 分支）。</summary>
    private static bool IsNxmAuthRejection(string error)
        => error.Contains("HTTP 400", StringComparison.Ordinal)
           || error.Contains("HTTP 401", StringComparison.Ordinal)
           || error.Contains("HTTP 403", StringComparison.Ordinal);

    /// <summary>nxm://stardewvalley/mods/1234/files/5678?key=…&amp;expires=…</summary>
    private static bool TryParseNxm(
        string link, out int modId, out long fileId, out string key, out string expires)
    {
        modId = 0; fileId = 0; key = ""; expires = "";
        try
        {
            var uri = new Uri(link);
            var seg = uri.AbsolutePath.Trim('/').Split('/');
            var mi = Array.IndexOf(seg, "mods");
            var fi = Array.IndexOf(seg, "files");
            if (mi < 0 || fi < 0 || mi + 1 >= seg.Length || fi + 1 >= seg.Length)
                return false;

            modId = int.Parse(seg[mi + 1]);
            fileId = long.Parse(seg[fi + 1]);

            foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = pair.Split('=', 2);
                if (kv.Length != 2) continue;
                if (kv[0] == "key") key = Uri.UnescapeDataString(kv[1]);
                if (kv[0] == "expires") expires = kv[1];
            }
            return key.Length > 0 && expires.Length > 0;
        }
        catch
        {
            return false;
        }
    }
}
