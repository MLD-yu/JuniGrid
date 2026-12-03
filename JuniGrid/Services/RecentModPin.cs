using System.Globalization;
using System.IO;
using System.Text.Json;

namespace JuniGrid.Services;

/// <summary>
/// 刚装完的那一包：安装落盘时登记一次，Mods 页把它<b>连同所属分类段</b>顶到列表最上面。
/// <para>为什么要这个：装完只弹一条「安装完成」的 toast，一秒就没了；用户从下载页切回
/// Mods 时，新 mod 要么落在「未分类」段的中段、要么在某个分类段的十几行之后，看过去就是
/// 「列表跟刚才一样」—— 于是以为没装上又下一遍（2026-11-24 反馈）。</para>
/// <para>记录的是<b>顶层目录名</b>（与分类登记同一口径）：捆绑包整包顶上去，子包跟着走。
/// 状态放静态里而不是组件字段 —— 用户常在 Nexus 页下完才切回 Mods，那时组件是新建的，
/// 字段活不过一次页面切换。</para>
/// <para><b>什么时候取消</b>（2026-12-01 作者要求）：<b>启动一次游戏</b>才取消，不再按时间过期。
/// 原先写的是 30 分钟自动归位，可「下完就去玩了」这条最常见的动线上，置顶往往在用户还没
/// 回到列表时就先自己消失了 —— 该提示的那一眼正好错过。游戏一启动就说明这一包已经进过
/// 这一局，标记的使命到此为止，由 <see cref="NoteGameLaunched"/> 清掉。</para>
/// <para><b>2026-12-02：落一个小文件</b>。清单原先只活在内存里，应用一重启（换版本、白天关机、
/// 更新后自动重开）就没了 —— 用户下完 mod 关掉程序，第二天打开发现「刚下载」的标签和置顶
/// 一起失踪，看到的就是「标记没了，它也不在上面了」（2026-12-02 截图反馈）。取消的时机
/// 只有「启动游戏」这一条，那它就必须比进程活得久；否则重启一次等于偷偷提前取消了。
/// 放在 <c>%APPDATA%/JuniGrid/recent-mod-pin.json</c> 单独一个小文件里，不进主配置：
/// 它随时可以删，删了只是少了这一次提示，不会碰到别的东西。</para>
/// </summary>
public static class RecentModPin
{
    private static readonly object Gate = new();
    private static string _folder = "";
    private static bool _loaded;

    /// <summary>落盘位置。<b>每次现算</b>而不是静态字段：<see cref="ConfigService.ConfigDir"/> 认
    /// <c>JUNIGRID_CONFIG_DIR</c>（测试舱要在进程早期把它指到临时目录），静态字段的初始化时机
    /// 早于测试沙箱就绪的话，测试会读到玩家的真目录。</summary>
    private static string PinPath => Path.Combine(ConfigService.ConfigDir, "recent-mod-pin.json");

    /// <summary>给测试舱造「上一次进程留下的文件」用（过期保险丝那一条没法从公开入口构造）。</summary>
    internal static string PinPathForTests => PinPath;

    /// <summary>兜底保质期。正常路径上这个文件由「启动游戏」擦掉，能躺到 30 天前的只可能是
    /// 用户装完再没开过游戏、且中间改过系统时间 —— 那时候「刚下载」已经名不副实，
    /// 拿它去顶列表第一行只会让人莫名其妙。只当保险丝，不作为正常过期口径。</summary>
    private static readonly TimeSpan StaleAfter = TimeSpan.FromDays(30);

    /// <summary>登记被清掉（游戏启动了）时发一次 —— Mods 页订阅它，好在用户正停在列表上时
    /// 当场把置顶和标签撤掉，而不是等下一次重扫。只在这一刻发，避免每 30 秒的进程轮询刷屏。</summary>
    public static event Action? Cleared;

    /// <summary>刚装好的顶层目录名（捆绑包是整包的顶层目录）。空 = 没有。</summary>
    public static string Folder
    {
        get
        {
            lock (Gate)
            {
                EnsureLoaded();
                return _folder;
            }
        }
    }

    /// <summary>现在还有没有「刚下载」要顶上去。只认「登记过、且之后没启动过游戏」。</summary>
    public static bool IsActive
    {
        get
        {
            lock (Gate)
            {
                EnsureLoaded();
                return _folder.Length > 0;
            }
        }
    }

    /// <summary>安装落盘后登记。只由 <see cref="ModService.InstallNew"/> 调用 ——
    /// 直装 / 本地压缩包 / 依赖一键装 / nxm 回流全部汇在那一个函数，
    /// 在这一层记一笔就不会漏入口（覆盖安装不记，见那边的说明）。</summary>
    public static void Record(string? topFolder)
    {
        if (string.IsNullOrWhiteSpace(topFolder)) return;
        var folder = topFolder.Trim().TrimEnd('/', '\\');
        if (folder.Length == 0) return;
        lock (Gate)
        {
            _loaded = true;                 // 刚落盘的这一笔就是最新口径，不必再去读旧文件
            if (string.Equals(_folder, folder, StringComparison.Ordinal)) return;
            _folder = folder;
            PersistLocked(folder);
        }
    }

    /// <summary>游戏启动了 —— 「刚下载」的置顶与标签到此为止。
    /// <para>调用点为<b>每局只报一次</b>的那几处（SMAPI / 本体启动成功、外置启动被轮询接上），
    /// 不是每 30 秒的进程轮询都报：否则玩家在游戏里下载的一包会被下一轮轮询当场撤掉。
    /// 没有登记时是空操作，也不发事件。</para></summary>
    public static void NoteGameLaunched()
    {
        lock (Gate)
        {
            _loaded = true;
            if (_folder.Length == 0) { DeleteFileQuiet(); return; }
            _folder = "";
            DeleteFileQuiet();
        }
        try { Cleared?.Invoke(); }
        catch (Exception ex) { AppLog.Warn("Mods", "刚下载置顶清理通知失败：" + ex.Message); }
    }

    /// <summary>目录 <paramref name="modFolder"/> 在不在这包顶层目录 <paramref name="topFolder"/> 底下
    /// （子包也算：装的是整包）。按「顶层目录 + 分隔符」比对，避免 <c>Foo</c> 把 <c>Foobar</c> 一起认了。</summary>
    public static bool IsUnder(string? modFolder, string? topFolder)
    {
        if (string.IsNullOrWhiteSpace(modFolder) || string.IsNullOrWhiteSpace(topFolder)) return false;
        if (string.Equals(modFolder, topFolder, StringComparison.OrdinalIgnoreCase)) return true;
        return modFolder.Length > topFolder.Length
            && (modFolder[topFolder.Length] == '/' || modFolder[topFolder.Length] == '\\')
            && modFolder.StartsWith(topFolder, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>换测试用：忘掉内存里这一笔、并让下次访问重新读盘，<b>不动</b>磁盘上的文件。
    /// 测试舱要验「重启后还能不能顶上去」，没有这个口子就只能真去重启进程。</summary>
    internal static void ForgetMemoryForTests()
    {
        lock (Gate)
        {
            _folder = "";
            _loaded = false;
        }
    }

    // ── 落盘 ──────────────────────────────────────────────────────────────

    /// <summary>第一次访问时把上一次进程留下的登记读回来。读不动一律当没有：
    /// 这只是「多给一眼提示」，为它抛异常不值得。</summary>
    private static void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            var path = PinPath;
            if (!File.Exists(path)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            var folder = root.TryGetProperty("folder", out var f) && f.ValueKind == JsonValueKind.String
                ? (f.GetString() ?? "") : "";
            folder = folder.Trim().TrimEnd('/', '\\');
            if (folder.Length == 0) { DeleteFileQuiet(); return; }

            var at = root.TryGetProperty("at", out var a) && a.ValueKind == JsonValueKind.String
                && DateTime.TryParse(a.GetString(), CultureInfo.InvariantCulture,
                                     DateTimeStyles.RoundtripKind, out var when)
                ? when : (DateTime?)null;
            if (at is { } stamp)
            {
                var age = DateTime.UtcNow - stamp.ToUniversalTime();
                if (age > StaleAfter)
                {
                    AppLog.Info("Mods", $"「刚下载」登记已过期（{(int)age.TotalDays} 天前装的），忽略：{folder}");
                    DeleteFileQuiet();
                    return;
                }
            }

            _folder = folder;
            AppLog.Info("Mods", "恢复「刚下载」置顶 → " + folder);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Mods", "读「刚下载」登记失败（按没有处理）：" + ex.Message);
        }
    }

    private static void PersistLocked(string folder)
    {
        try
        {
            Directory.CreateDirectory(ConfigService.ConfigDir);
            var json = JsonSerializer.Serialize(new
            {
                folder,
                at = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            });
            AtomicFile.WriteAllText(PinPath, json);
        }
        catch (Exception ex)
        {
            // 写不下去只是「重启后不记得」，不影响这一次的置顶
            AppLog.Warn("Mods", "写「刚下载」登记失败（不影响本次置顶）：" + ex.Message);
        }
    }

    private static void DeleteFileQuiet()
    {
        try
        {
            var path = PinPath;
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Mods", "删「刚下载」登记失败（下次启动可能又冒出来）：" + ex.Message);
        }
    }
}
