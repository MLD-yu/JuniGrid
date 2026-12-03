using System.IO;

namespace JuniGrid.Services;

/// <summary>
/// Portraiture 肖像包通道：作者在 N 网页面登记的前置是 Portraiture（或依赖它的 PortraiturePlus），
/// 包里没有 manifest、全是图片 —— 这类包的正确去处是框架自己的 <c>Portraits/&lt;包名&gt;/</c>
/// 子目录（游戏内对话时按 P 切换），不是覆盖、不是 CP 转换、更不是本体覆盖。
/// 判据只认作者自述的登记前置，不靠文件名猜 —— 没登记 Portraiture 的包照旧走原来的通道。
/// <para>启禁不能走点前缀改名：反编译本机 Portraiture.dll（1.12.1）实测，
/// <c>loadAllPortraits()</c> 枚举 Portraits/ 下【全部】直接子目录，不跳过 . 前缀 ——
/// 改名 .X 它照样加载。所以禁用 = 搬进并列的 <c>Portraits.disabled/</c>（SMAPI 与
/// Portraiture 都不会去看那个目录），启用 = 搬回来。</para>
/// </summary>
public sealed partial class ModService
{
    internal const string PortraiturePortraitsDir = "Portraits";
    internal const string PortraitureDisabledDir = "Portraits.disabled";
    private const int PortraiturePageId = 999;
    private const int PortraiturePlusPageId = 24534;

    /// <summary>页面登记的前置里有没有 Portraiture / PortraiturePlus（后者自身依赖前者，
    /// 素材同样放进 Portraiture 的 Portraits/）。只认站内行，场外链接不算。</summary>
    internal static bool DeclaresPortraiture(IReadOnlyList<NexusRequirement>? reqs)
        => (reqs ?? Array.Empty<NexusRequirement>()).Any(r => !r.External
            && (r.ModId == PortraiturePageId || r.ModId == PortraiturePlusPageId
                || r.ModName.Trim().Equals("Portraiture", StringComparison.OrdinalIgnoreCase)
                || r.ModName.Trim().Equals("PortraiturePlus", StringComparison.OrdinalIgnoreCase)));

    /// <summary>判据 B：作者没填要求表，但<b>正文亲口</b>点名 Portraiture —— 认两种写法：
    /// 站内链到 mods/999（或 24534），或正文出现独立单词 "Portraiture"。
    /// 与要求表同一权威级（都是作者自述）；实机 55967 就是要求表空着、正文写着
    /// 「需要前置：SMAPI+ Portraiture(N网码：999)」。</summary>
    internal static bool DescriptionSaysPortraiture(string? description)
    {
        if (string.IsNullOrWhiteSpace(description)) return false;
        var links = NexusService.DescriptionModLinks(description);
        if (links.Contains(PortraiturePageId) || links.Contains(PortraiturePlusPageId)) return true;
        return System.Text.RegularExpressions.Regex.IsMatch(
            description, @"\bPortraiture\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    /// <summary>判据 C：包里的图片<b>词干</b>（第一个 '_' 之前，Portraiture 的季节/地图后缀都切在
    /// 它后面）≥60% 撞中原版 <c>Content/Portraits/</c> 的角色名 —— 与
    /// <see cref="MapPackFilesOntoHost"/> 同一多数判据。UI 包的 Cursors/daybg/menu 词干
    /// 一个都不在角色名表里，挡得住；<b>只对纯 PNG 开放</b>：带 XNB 的旧肖像包
    /// （实测 Villagers Anime Portrait 的 xnb/ 目录）本来就是画来替换原版文件的，
    /// 那条通道排在它后面照常走，不许被这里抢走。</summary>
    internal static bool PortraitStemsMatch(string gamePath, string dir)
    {
        var names = VanillaPortraitStems(gamePath);
        if (names.Count == 0) return false;
        var images = 0;
        var hits = 0;
        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            var ext = Path.GetExtension(f);
            var isPng = ext.Equals(".png", StringComparison.OrdinalIgnoreCase);
            if (!isPng && !ext.Equals(".xnb", StringComparison.OrdinalIgnoreCase)) continue;
            if (!isPng) return false;                       // 混着 XNB ⇒ 不是这条道的形状
            images++;
            var stem = Path.GetFileNameWithoutExtension(f).Split('_')[0].Trim();
            if (stem.Length > 0 && names.Contains(stem)) hits++;
        }
        return images > 0 && hits * 100 >= images * 60;
    }

    /// <summary>原版立绘角色名表：Content/Portraits/*.xnb 取第一段（Haley_Beach → Haley）。
    /// 目录读不到（换版本/迁移中）给空集 —— 空集时判据 C 弃权，绝不拿半截名单认人。</summary>
    private static HashSet<string> VanillaPortraitStems(string gamePath)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var f in Directory.EnumerateFiles(
                         Path.Combine(gamePath, "Content", "Portraits"), "*.xnb"))
                set.Add(Path.GetFileNameWithoutExtension(f).Split('_')[0]);
        }
        catch { return new HashSet<string>(StringComparer.OrdinalIgnoreCase); }
        return set;
    }

    /// <summary>肖像通道的总闸：整包纯图片（无 manifest 由调用分支保证），且 A/B/C 任一成立。
    /// <para>互斥闸（实机 30539「Alternative Portraits and Sprites for Childhood Sweetheart
    /// Caroline」）：它整包也是纯 PNG、正文也提 Portraiture，可它的 Requirements 表点名的是
    /// 本机装着的 CS Caroline —— 作者自述的身份是那一家，B/C 不许越过去把整包（含行走图）
    /// 塞进 Portraiture。表格认出<b>别的</b>已装宿主时只有 A 还能走（表里亲笔写了 Portraiture，
    /// 那是自述本体，不是越权）。没有这条闸，30539 会半装半丢 —— 正是"只装一半"的拒装形状。</para>
    /// <para>C 额外要求框架已装 —— 没有家的兜底不许把包判进这条道（只会撞出「先装 Portraiture」
    /// 的误报）；A/B 没这要求：作者说了要 Portraiture，没装就该收到那句提示。</para></summary>
    internal bool PortraitureIntent(string gamePath, string tempDir,
        IReadOnlyList<NexusRequirement>? reqs, string? description)
    {
        if (!PortraiturePackShape(tempDir)) return false;
        if (DeclaresPortraiture(reqs)) return true;
        if (IsRivalHostClaimed(gamePath, reqs)) return false;
        if (DescriptionSaysPortraiture(description)) return true;
        return FindPortraitureHostFolder(gamePath) is not null && PortraitStemsMatch(gamePath, tempDir);
    }

    /// <summary>Requirements 表把身份点名给了<b>另一家本机已装的 mod</b>（不是 Portraiture 两家）。</summary>
    private bool IsRivalHostClaimed(string gamePath, IReadOnlyList<NexusRequirement>? reqs)
    {
        var host = FindInstalledRequirementHost(gamePath, reqs);
        if (host is null) return false;
        var n = host.TrimStart('.');
        return !(n.Equals("Portraiture", StringComparison.OrdinalIgnoreCase)
                 || n.Equals("PortraiturePlus", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>本机 Portraiture 框架装在 Mods 下的哪个目录（按 manifest UID 认，目录改名也认得）。
    /// 没装 → null。</summary>
    private string? FindPortraitureHostFolder(string gamePath)
    {
        foreach (var e in ScanRaw(gamePath))
            if (e.UniqueID.Equals(PortraitureFrameworkUid, StringComparison.OrdinalIgnoreCase))
                return e.Folder;
        return null;
    }

    /// <summary>整包是不是「纯图片 + 说明文本」的形状（Portraiture 只收 png/xnb）。
    /// 有 dll/json/其它文件就不是这条通道的包，交回原判据。</summary>
    internal static bool PortraiturePackShape(string dir)
    {
        var any = false;
        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            var ext = Path.GetExtension(f);
            if (ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".xnb", StringComparison.OrdinalIgnoreCase)) { any = true; continue; }
            if (ext.Equals(".txt", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".md", StringComparison.OrdinalIgnoreCase)) continue;
            return false;
        }
        return any;
    }

    /// <summary>路径形状是不是「宿主/Portraits(或禁用库)/包名」。UI 侧（收敛/缓存迁移）用；
    /// 真正动磁盘前 ModService 还会核对宿主的 manifest UID（见 IsPortraitureHostDir）。</summary>
    internal static bool IsPortraiturePackPath(string folder)
    {
        var parts = folder.Replace('\\', '/').Split('/');
        return parts.Length >= 3 && IsPortraitsSegment(parts[1]);
    }

    internal static bool IsPortraitsSegment(string seg)
        => seg.Equals(PortraiturePortraitsDir, StringComparison.OrdinalIgnoreCase)
           || seg.Equals(PortraitureDisabledDir, StringComparison.OrdinalIgnoreCase);

    private static string TwinPortraitsSegment(string seg)
        => seg.Equals(PortraiturePortraitsDir, StringComparison.OrdinalIgnoreCase)
            ? PortraitureDisabledDir : PortraiturePortraitsDir;

    /// <summary>顶层目录是不是 Portraiture 框架本体（按 manifest 自述 UID，目录改名也认得）。</summary>
    private static bool IsPortraitureHostDir(string modsDir, string topFolder)
    {
        try
        {
            var mf = Path.Combine(modsDir, topFolder, "manifest.json");
            if (!File.Exists(mf)) return false;
            var root = Newtonsoft.Json.Linq.JObject.Parse(ReadManifestText(mf));
            var uid = root.GetValue("UniqueID", StringComparison.OrdinalIgnoreCase)?.Type
                == Newtonsoft.Json.Linq.JTokenType.String
                ? (string)root.GetValue("UniqueID", StringComparison.OrdinalIgnoreCase)! : "";
            return uid.Equals(PortraitureFrameworkUid, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>把纯图片肖像包按作者意图装进 <c>Mods/&lt;Portraiture&gt;/Portraits/&lt;包名&gt;/</c>。
    /// 外层包装目录剥掉：Portraiture 只认 Portraits/ 的直接子目录、只读目录顶层的 png/xnb
    /// （反编译实测 TopDirectoryOnly），所以取「含图的最浅目录」整个搬进去。
    /// 一个 zip 里有几个并列的含图目录就装几个包（每个都是游戏里独立切换的一档）。
    /// 返回 null = 成功；返回文案 = 失败，已建的目录清掉。</summary>
    internal string? InstallPortraiturePack(string gamePath, string srcDir, string packName,
        int? nexusModId, out string? modName, List<string>? installNotes)
    {
        modName = null;
        var hostFolder = FindPortraitureHostFolder(gamePath);
        if (hostFolder is null)
            return LocService.Tr("这个包是 Portraiture 的肖像包，但你还没装 Portraiture（N 网 #999）。先装它，再装这个包。");

        var modsDir = Path.Combine(gamePath, "Mods");
        var made = new List<string>();
        try
        {
            var files = Directory.EnumerateFiles(srcDir, "*", SearchOption.AllDirectories).ToList();
            bool IsImage(string f)
            {
                var ext = Path.GetExtension(f);
                return ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
                       || ext.Equals(".xnb", StringComparison.OrdinalIgnoreCase);
            }
            var imageDirs = files.Where(IsImage)
                .Select(f => Path.GetDirectoryName(f)!)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            // 含图目录里互为祖先的只留最浅那个（子目录的图随整棵搬，不另立一包）
            var roots = imageDirs.Where(d => !imageDirs.Any(o =>
                !string.Equals(o, d, StringComparison.OrdinalIgnoreCase)
                && d.StartsWith(o + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))).ToList();
            if (roots.Count == 0)
                return LocService.Tr("这个包里没有找到任何图片（PNG/XNB），不是可安装的肖像包，已放弃安装。");

            var names = new List<string>();
            foreach (var root in roots)
            {
                var name = string.Equals(root, srcDir, StringComparison.OrdinalIgnoreCase)
                    ? SanitizeFolderName(packName)
                    : SanitizeFolderName(Path.GetFileName(root));
                if (name.Length == 0) name = SanitizeFolderName(packName);
                if (name.Length == 0) name = "PortraitPack";

                // 同名旧包（含手动解压放进来的那份）先整目录进回收站，可找回
                foreach (var seg in new[] { PortraiturePortraitsDir, PortraitureDisabledDir })
                {
                    var rel = hostFolder + "/" + seg + "/" + name;
                    if (Directory.Exists(Path.Combine(modsDir, rel.Replace('/', Path.DirectorySeparatorChar))))
                        StageSubpackageToTrash(gamePath, rel);
                }

                var dest = Path.Combine(modsDir, hostFolder, PortraiturePortraitsDir, name);
                Directory.CreateDirectory(dest);
                made.Add(dest);
                foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(root, f);
                    if (rel.Split(Path.DirectorySeparatorChar).Any(s => s == ".." || s.Length == 0)) continue;
                    var to = Path.Combine(dest, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    File.Copy(f, to, overwrite: true);
                }
                if (nexusModId is not null) WriteNexusIdSidecar(dest, nexusModId.Value);
                names.Add(name);
                installNotes?.Add(LocService.Tf("已装进 {0}/Portraits/{1} —— 游戏内对话时按 P 切换肖像包", hostFolder, name));
            }
            modName = string.Join("、", names);
            AppLog.Warn("Portraits", $"[Portraiture肖像包] {packName} → {hostFolder}/Portraits/{modName}");
            return null;
        }
        catch (Exception ex)
        {
            foreach (var d in made) try { if (Directory.Exists(d)) Directory.Delete(d, true); } catch { }
            if (ex is IOException or UnauthorizedAccessException)
                return LocService.Tr("肖像包写入失败（可能被占用）：") + ex.Message;
            return ex.Message;
        }
    }

    /// <summary>扫描侧：Portraiture 框架条目之外，把它 Portraits/ 与 Portraits.disabled/ 下的
    /// 每个子目录各出一条（无 manifest，靠边车认 N 网来源）。禁用态只看它自己在哪个目录 ——
    /// 框架本体被禁用是框架那一行的事，不混进子包的状态。</summary>
    internal void AddPortraiturePackEntries(string modsDir, string hostDir, List<ModEntry> results)
    {
        foreach (var (seg, disabled) in new[]
                 { (PortraiturePortraitsDir, false), (PortraitureDisabledDir, true) })
        {
            var root = Path.Combine(hostDir, seg);
            if (!Directory.Exists(root)) continue;
            foreach (var sub in Directory.EnumerateDirectories(root))
            {
                var name = Path.GetFileName(sub);
                if (name.Length == 0) continue;
                results.Add(new ModEntry
                {
                    Folder = Path.GetRelativePath(modsDir, sub).Replace('\\', '/'),
                    LastWrite = Directory.GetLastWriteTime(sub),
                    Disabled = disabled,
                    Name = name,
                    Version = "",
                    Description = LocService.Tr("Portraiture 肖像包 —— 游戏内对话时按 P 切换"),
                    HasManifest = false,
                    IsPortraiturePack = true,
                    NexusModId = ReadNexusIdSidecar(sub, modsDir),
                });
            }
        }
    }

    /// <summary>肖像子包的启禁：在 Portraits/ ↔ Portraits.disabled/ 之间搬目录。
    /// 点前缀对 Portraiture 无效（它不跳过 . 目录），所以不能用通用那条改名路。
    /// 启用时顺带解开被禁用的框架祖先（与子包通用语义一致）。</summary>
    internal string? SetPortraiturePackDisabled(string gamePath, string[] parts, bool disabled)
    {
        try
        {
            var modsDir = Path.Combine(gamePath, "Mods");
            if (!disabled && parts[0].StartsWith('.'))
            {
                var ancSrc = Path.Combine(modsDir, parts[0]);
                var ancDest = Path.Combine(modsDir, parts[0].TrimStart('.'));
                if (Directory.Exists(ancSrc))
                {
                    if (Directory.Exists(ancDest))
                    {
                        var trash = EnsureTrashReady(gamePath);
                        var grave = Path.Combine(trash,
                            parts[0].TrimStart('.') + "-" + DateTime.Now.ToString("yyyyMMdd_HHmmss"));
                        Directory.Move(ancDest, grave);
                    }
                    Directory.Move(ancSrc, ancDest);
                    parts[0] = parts[0].TrimStart('.');
                }
            }

            var name = parts[^1];
            var toSeg = disabled ? PortraitureDisabledDir : PortraiturePortraitsDir;
            string? src = null;
            var fromSeg = parts[1];
            foreach (var seg in new[] { parts[1], TwinPortraitsSegment(parts[1]) })
            {
                foreach (var n in new[] { name, "." + name.TrimStart('.') })
                {
                    var p = Path.Combine(modsDir, parts[0], seg, n);
                    if (Directory.Exists(p)) { src = p; fromSeg = seg; name = n; break; }
                }
                if (src is not null) break;
            }
            if (src is null) return LocService.Tr("找不到 Mod 文件夹");

            var cleanName = name.TrimStart('.');
            if (fromSeg.Equals(toSeg, StringComparison.OrdinalIgnoreCase) && name == cleanName)
                return null;   // 已经在目标状态

            var destParent = Path.Combine(modsDir, parts[0], toSeg);
            Directory.CreateDirectory(destParent);
            var dest = Path.Combine(destParent, cleanName);
            if (Directory.Exists(dest))
                StageSubpackageToTrash(gamePath, parts[0] + "/" + toSeg + "/" + cleanName);

            for (var attempt = 1; ; attempt++)
            {
                try { Directory.Move(src, dest); return null; }
                catch (IOException) when (attempt < 4) { Thread.Sleep(150 * attempt); }
                catch (UnauthorizedAccessException) when (attempt < 4) { Thread.Sleep(150 * attempt); }
            }
        }
        catch (Exception ex)
        {
            if (ex is IOException or UnauthorizedAccessException)
                return $"「{string.Join('/', parts)}」正被占用，请先退出相关程序再{(disabled ? "禁用" : "启用")}";
            return ex.Message;
        }
    }
}