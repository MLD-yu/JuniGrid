using System.Collections.Concurrent;

namespace JuniGrid.Services;

public sealed partial class InstallService
{
    /// <summary>一次依赖展示解析的结果。<see cref="Unknown"/> 与 <see cref="NotFound"/> 必须分开：
    /// 前者是"没问到"（断网/限流，下次可以再问），后者是"问过了、确实认不出"。
    /// 两者混成一个 null，界面就会在搜索还没回来时印「未找到对应 mod」—— 实机 2026-10-29：
    /// Content Patcher 十几秒后自己就解析出来了（1915），而红字那一刻已经写死了"没找到"。</summary>
    public enum DependencyResolveStatus { Found, NotFound, Unknown }

    public sealed record DependencyResolveResult(DependencyResolveStatus Status, DependencyDisplayInfo? Info);

    /// <summary>父包 Requirements 表的进程内缓存（父 modId → 行）。
    /// <b>只缓存服务端答出来的</b>（含"作者确实一行没填"这个空表）；请求失败不缓存，
    /// 下次还会再问 —— 否则一次网络抖动会把某个父包永久钉成"没有权威答案"。
    /// 空表在下游就是"这条链答过了、没有"，请求失败则是"没答上"（返回 null），两者不能混。</summary>
    private static readonly ConcurrentDictionary<int, List<NexusRequirementEx>> ParentReqCache = new();

    private async Task<List<NexusRequirementEx>?> ParentRequirementsAsync(int parentModId)
    {
        if (ParentReqCache.TryGetValue(parentModId, out var cached)) return cached;
        List<NexusRequirementEx>? got = null;
        try { got = await _nexus.GetModRequirementsWithCoversAsync(parentModId); }
        catch { }
        if (got is null) return null;
        ParentReqCache[parentModId] = got;
        return got;
    }

    /// <summary>这个依赖在<b>所有</b>声明它的父包的 Requirements 里能不能认出唯一一行。
    /// 行取并集而不是"第一个父包说了算"：同一个名字段在不同父包的前置里各自命中一行
    /// （Sharogg 与 DaisyNiko 各有一个 Tilesheets），并起来才看得出谁带作者佐证。
    /// <para><c>Answered</c> = 每个父包都答上了（空表也算答上）。任何一个请求失败，
    /// 并集就是不完整的，不能拿它当"问过了、没有"。</para></summary>
    private async Task<(NexusRequirementEx? Row, bool Answered)> MatchDeclaredRequirement(
        string uid, IReadOnlyList<int>? parentModIds)
    {
        if (parentModIds is null || !parentModIds.Any(p => p > 0)) return (null, false);
        var union = new List<NexusRequirementEx>();
        var seen = new HashSet<int>();
        var answered = true;
        foreach (var pid in parentModIds.Distinct())
        {
            if (pid <= 0) continue;
            var rows = await ParentRequirementsAsync(pid);
            if (rows is null) { answered = false; continue; }
            foreach (var r in rows)
                if (r.ModId > 0 && seen.Add(r.ModId)) union.Add(r);
        }
        return (MatchRequirement(uid, union), answered);
    }


    /// <summary>「父包页面前置里<b>剩下的那一行</b>就是它」—— 当 UID 与页面名毫无字面关系时的最后一条权威通道。
    /// <para>为什么需要：N 网 Requirement 只存<b>展示名</b>，manifest 只写 <b>UniqueID</b>，两者之间
    /// 没有公开映射。<c>DH.Kiyuga.Main</c> 对应页面「Downhill Project - Expanded Map for Custom NPCs」
    /// （作者 Kiyugamods，DH = Downhill 组前缀）—— 名字段 "Kiyuga" 与 "Main" 在页面名里一个字都没有，
    /// 作者段 "DH" 也对不上上传者，于是 ①②③ 三条通道全灭，界面只能印「未找到对应 mod」，
    /// 而页面上明明就写着要它（实机 2026-12-02，The Daycare and the Abbey）。</para>
    /// <para>判据是<b>减法</b>，且只在减法干净时敢用：父包那几张 Requirements 表必须全部答上
    /// （任何一张没取到 = 并集残缺，直接放弃），先扣掉<b>本机已装</b>的页、扣掉加载器
    /// （SMAPI 那些不是 mod，永远不会出现在 Mods 文件夹里），再扣掉被同批其它缺失依赖按名字
    /// 认领掉的行 —— <b>只剩一行</b>才认。剩下两行以上一律不猜（宁可继续说"未找到"）。</para>
    /// <para>代价说清楚：减法错了会下错包，但下载后的 manifest UniqueID 校验照样拦得住，
    /// 只会白跑一趟而不是把错的东西装进 Mods。所以这一条可以存在，但不许悄悄用 ——
    /// 命中时写一行 Info 日志，注明"按剩余法"。</para></summary>
    public async Task<DependencyDisplayInfo?> ResolveByParentRemainderAsync(
        string uid, IReadOnlyList<int>? parentModIds,
        IReadOnlyCollection<int>? installedNexusIds = null,
        IReadOnlyCollection<string>? siblingUids = null)
    {
        if (parentModIds is null || !parentModIds.Any(p => p > 0)) return null;
        var parents = parentModIds.Where(p => p > 0).Distinct().ToList();
        var union = new List<NexusRequirementEx>();
        var seen = new HashSet<int>();
        foreach (var pid in parents)
        {
            var rows = await ParentRequirementsAsync(pid);
            if (rows is null) return null;   // 有一段没答上：并集残缺，做减法会算错
            foreach (var r in rows)
                if (r.ModId > 0 && seen.Add(r.ModId)) union.Add(r);
        }
        if (union.Count == 0) return null;

        var sibs = (siblingUids ?? Array.Empty<string>())
            .Where(s => !string.IsNullOrWhiteSpace(s)
                        && !string.Equals(s, uid, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var row = PickRemainderRow(union, parents, installedNexusIds ?? Array.Empty<int>(), sibs);
        if (row is null) return null;
        var info = new DependencyDisplayInfo(uid, row.ModName, row.ModId,
            string.IsNullOrWhiteSpace(row.PictureUrl) ? null : row.PictureUrl);
        var cfg = _cfg.Current;
        DisplayCache[uid] = info;
        SaveDisplay(cfg, uid, info, DependencySourceRemainder, "");
        AppLog.Info("Install", $"[依赖解析] {uid} 与页面名无字面对应 → 父包 "
            + $"{string.Join("/", parents)} 的前置表做减法后只剩"
            + $" {row.ModId}「{row.ModName}」，按剩余法认它（下载后仍按 UniqueID 校验）");
        return info;
    }

    /// <summary>剩余法的<b>全部判断</b>都在这里（纯函数，夹具可测）：从父包前置表的并集里
    /// 扣掉父包自己、场外需求、本机已装的页、加载器，再扣掉同批其它缺失依赖按名字认领掉的行，
    /// <b>只剩一行</b>才返回它；否则 null（不猜）。
    /// <para>扣"同批其它依赖"这一步不能省：一个父包常常同时缺两个前缀，各自的名字都还能在表里
    /// 逐字对上，先让它们认领，剩下的才是这条字面认不出的。</para></summary>
    internal static NexusRequirementEx? PickRemainderRow(
        IReadOnlyList<NexusRequirementEx> rows, IReadOnlyCollection<int> parentIds,
        IReadOnlyCollection<int> installedNexusIds, IReadOnlyCollection<string>? siblingUids)
    {
        if (rows is null || rows.Count == 0) return null;
        var parents = new HashSet<int>(parentIds ?? Array.Empty<int>());
        var installed = new HashSet<int>(installedNexusIds ?? Array.Empty<int>());
        var rest = rows.Where(r => r.ModId > 0 && !r.External
                                   && !parents.Contains(r.ModId)
                                   && !installed.Contains(r.ModId)
                                   && !IsLoaderRequirement(r)).ToList();
        if (rest.Count == 0) return null;
        foreach (var sib in (siblingUids ?? Array.Empty<string>())
                     .Where(s => !string.IsNullOrWhiteSpace(s)))
            if (MatchRequirement(sib, rest) is { } claimed)
                rest.RemoveAll(r => r.ModId == claimed.ModId);
        return rest.Count == 1 ? rest[0] : null;
    }

    /// <summary>加载器那一行不是 mod：SMAPI 装在游戏根目录，永远不在 Mods 里，
    /// 把它算进"还没装的依赖"会让减法永远剩两行、这条通道等于失效。</summary>
    private static bool IsLoaderRequirement(NexusRequirementEx r)
        => r.ModId == 2400
           || (r.ModName ?? "").Contains("SMAPI", StringComparison.OrdinalIgnoreCase)
           || (r.ModName ?? "").Contains("Stardew Modding API", StringComparison.OrdinalIgnoreCase);

    /// <summary>为「装了仍不满足」的依赖找出真正有那一版的那一页。
    /// 逐个候选查文件版本表，<see cref="PageProvidesAnyVersion"/> 命中即返回；
    /// 一个都不命中返回 <c>null</c> —— 调用方必须就此罢手（说"找不到来源"），
    /// <b>不许</b>退回"就用本机这份来自的那一页"：那条退路正是实机 2026-10-12 那个 bug
    /// （完美手册要 <c>0.6.4-unofficial-mushymato.0</c>，我们反复把用户指回 focustense 的
    /// 28870，而那页最高只有 <c>0.6.1</c>）。
    /// <para>查询失败（返回 null）与"查到了但没有"分开处理：前者跳过不定罪，后者才算排除。</para></summary>
    public async Task<int?> FindVersionProviderAsync(string uid, IReadOnlyList<string> requiredVersions,
        IEnumerable<int> candidateModIds)
    {
        var needs = (requiredVersions ?? Array.Empty<string>())
            .Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (needs.Count == 0) return null;
        var label = string.Join("、", needs);
        var checked_ = new List<string>();
        // 两个口径分先后，不能只留一个：
        //  ①「全满足」—— 同一依赖被几个父包各要一版时，只有能一次满足<b>全部</b>要求的那一页才该选。
        //    实机 2026-12-03 09:32：完美手册要 0.6.4-unofficial-mushymato.0、另一个父包只要 0.6.0，
        //    按"任一命中"原作者页 28870（有 0.6.0）先胜出，装成 0.6.1，红字仍在、白扣一次下载。
        //  ②「任一命中」—— 兜底：真没有一页能全满足时（各要求分散在不同的页），退回原口径，
        //    否则这条依赖会从"能装个旧版再换"变成"完全装不上"。
        int? partial = null;
        foreach (var id in candidateModIds.Where(x => x > 0).Distinct())
        {
            var rows = await _nexus.GetModFileVersionsAsync(id);
            if (rows is null) { checked_.Add(id + "=查询失败"); continue; }
            if (PageSatisfiesAllVersions(rows, needs))
            {
                AppLog.Info("Install", $"[依赖溯源] {uid} 要求 {label} → 命中页面 {id}（满足全部）"
                    + $"（此前查过：{(checked_.Count > 0 ? string.Join(" ", checked_) : "无")}）");
                return id;
            }
            if (partial is null && PageProvidesAnyVersion(rows, needs)) partial = id;
            checked_.Add(id + "=" + (rows.Count > 0
                ? "最高 " + rows.Select(r => r.Version)
                    .Aggregate((a, b) => VersionUtil.IsNewer(b, a) ? b : a)
                : "无文件"));
        }
        if (partial is int part)
        {
            AppLog.Info("Install", $"[依赖溯源] {uid} 要求 {label} → 命中页面 {part}（只满足其中一部分）"
                + $"（此前查过：{string.Join(" ", checked_)}）");
            return part;
        }
        AppLog.Warn("Install", $"[依赖溯源] {uid} 要求 {label}：{checked_.Count} 个候选页都没有这一版，"
            + $"不再指向任何页面（查过的页：{string.Join(" ", checked_)}）"
            + " —— 该版本可能只在 GitHub 等站外发布");
        return null;
    }

    /// <summary>「这个依赖要的那一版到底在哪一页」—— 唯一的入口，两条调用方（Mods 页的溯源、
    /// 一键安装依赖）都必须走它，避免一处记得查搜索、另一处忘了。
    /// <para>候选池 = 本机那份来自的页 + 父包要求表里登记的页 + 两个持久缓存 + <b>按依赖名的全站搜索</b>。
    /// 最后一项是唯一的来路：fork 复用上游 UniqueID 时（实机 2026-10-12 mushymato 的
    /// 「StardewUI Continued」43861 沿用 <c>focustense.StardewUI</c>），前三项全都只指向原作者那一页，
    /// 而那一页整页最高 0.6.1、给不出要求的 0.6.4-unofficial-mushymato.0。</para>
    /// <para>返回 null = 没有任何一页<em>逐字</em>含有要求的版本串。调用方必须就此罢手 ——
    /// 不给页面号、不指回本机那份来自的页。</para></summary>
    public async Task<(int Id, string Name)?> FindDependencyProviderAsync(
        JuniGridConfig cfg, string uid, IReadOnlyList<string> requiredVersions,
        int? installedNexusId, IReadOnlyList<int>? parentModIds)
    {
        var needs = (requiredVersions ?? Array.Empty<string>())
            .Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (needs.Count == 0) return null;

        var pool = new List<int>();
        if (installedNexusId is int ins && ins > 0) pool.Add(ins);
        if (parentModIds is not null) pool.AddRange(parentModIds);
        if (cfg.DependencyDisplays.TryGetValue(uid, out var dd) && dd.ModId > 0) pool.Add(dd.ModId);
        if (cfg.DependencyNexusIds.TryGetValue(uid, out var kn) && kn > 0) pool.Add(kn);
        // 整池放行（keepUnidentified）：这条链只认「文件版本表里逐字含有要求串」，
        // 不能过作者/名字双闸 —— 接手版的上传者必然不是原作者（43861 by mushymato）。
        var search = await SearchDependencyCandidatesAsync(uid, keepUnidentified: true);
        foreach (var c in search.Hits)
            if (c.Id > 0) pool.Add(c.Id);

        var found = await FindVersionProviderAsync(uid, needs, pool);
        if (found is not int id) return null;
        var name = (await _nexus.GetModAsync(id))?.Name;
        return (id, string.IsNullOrWhiteSpace(name) ? $"Mod #{id}" : name!.Trim());
    }

    /// <summary>v1.2.3：展示信息进程内缓存 —— 同会话反复打开弹窗不再重搜（mod 名/封面基本不变）。</summary>
    private static readonly ConcurrentDictionary<string, DependencyDisplayInfo> DisplayCache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>解析单个依赖 UID 的展示信息：进程内缓存 → 配置持久缓存 → <b>父包官网登记的
    /// Requirements 表</b> → <b>父包说明里作者亲笔的 N 网链接</b> → 免 key 全站搜索。
    /// Requirements 那条是作者自己填的权威映射，认出来就直接给页面号；作者把这一栏关了
    /// （<c>legacyModRequirementsEnabled=false</c>）时还剩说明里那条链接是作者亲笔的；
    /// 两者都给不出唯一一行时，才降级到搜索 —— 而搜索的命中必须过
    /// <see cref="SearchHitIdentifies"/>（作者段＋名字段双闸）才敢拿出来当"这个依赖是谁"。
    /// <para>认不出就返回 <see cref="DependencyResolveStatus.NotFound"/>（弹窗退回显示裸 UID，
    /// 不再给出可点的错误页面）；<b>一条通道都没答上</b>（断网/限流）返回
    /// <see cref="DependencyResolveStatus.Unknown"/> —— 调用方不能把它说成"未找到"，
    /// 也不能记成"搜过了"，下次还要再试。</para></summary>
    public async Task<DependencyResolveResult> ResolveDependencyDisplayAsync(
        string uid, IReadOnlyList<int>? parentModIds = null)
    {
        if (DisplayCache.TryGetValue(uid, out var cached))
            return new DependencyResolveResult(DependencyResolveStatus.Found, cached);
        // v1.2.4：配置持久缓存 —— 跨会话同步出结果，重启后弹窗首开不再等搜索
        var cfg = _cfg.Current;
        var staleSaved = false;
        if (cfg.DependencyDisplays.TryGetValue(uid, out var saved))
        {
            // 可信闸在读取处重跑一遍（判据收紧前存下的错答案就躺在用户配置里）
            if (SavedDisplayStillTrustworthy(uid, saved))
            {
                var fromSaved = new DependencyDisplayInfo(uid,
                    saved.Name.Length > 0 ? saved.Name : null,
                    saved.ModId > 0 ? saved.ModId : null,
                    saved.CoverUrl.Length > 0 ? saved.CoverUrl : null);
                DisplayCache[uid] = fromSaved;
                return new DependencyResolveResult(DependencyResolveStatus.Found, fromSaved);
            }
            staleSaved = true;   // 缓存里没有上传者、或上传者与 UID 作者段对不上 → 重新解析
        }
        // 至少有一条通道答过"谁/没有"，才敢把结论定成 NotFound
        var answered = false;
        try
        {
            // ① 权威：拿父包登记的 Requirements 认这一行
            var declared = await MatchDeclaredRequirement(uid, parentModIds);
            answered |= declared.Answered;
            if (declared.Row is { } req)
            {
                var byReq = new DependencyDisplayInfo(uid, req.ModName, req.ModId,
                    string.IsNullOrWhiteSpace(req.PictureUrl) ? null : req.PictureUrl);
                DisplayCache[uid] = byReq;
                SaveDisplay(cfg, uid, byReq, DependencySourceRequirements, "");
                return new DependencyResolveResult(DependencyResolveStatus.Found, byReq);
            }
            // ② 父包说明里作者亲笔的 N 网链接（页面级 Requirements 被作者关掉时仅剩的权威源）
            var viaDesc = await MatchDescriptionLinkAsync(uid, parentModIds);
            answered |= viaDesc.Answered;
            if (viaDesc.Info is { } descInfo)
            {
                DisplayCache[uid] = descInfo;
                SaveDisplay(cfg, uid, descInfo, DependencySourceDescription, viaDesc.Uploader);
                return new DependencyResolveResult(DependencyResolveStatus.Found, descInfo);
            }
            // ③ 降级：全站搜索。放行判据是作者段＋名字段双闸（见 SearchHitIdentifies）——
            // 只过作者闸等于让兜底搜索词自己给自己投票。
            var search = await SearchDependencyCandidatesAsync(uid);
            answered |= search.Answered;
            var ranked = RankByAuthor(uid, search.Hits);
            var top = ranked.FirstOrDefault(h => h.Id > 0 && SearchHitIdentifies(uid, h.Name, h.Uploader));
            if (top is null)
            {
                if (staleSaved) DropStaleDisplay(cfg, uid);
                return new DependencyResolveResult(
                    answered ? DependencyResolveStatus.NotFound : DependencyResolveStatus.Unknown, null);
            }
            var info = new DependencyDisplayInfo(uid, top.Name, top.Id,
                string.IsNullOrWhiteSpace(top.ThumbnailUrl) ? top.PictureUrl : top.ThumbnailUrl);
            DisplayCache[uid] = info;
            // 回写持久缓存（连上传者一起存，下次会话能直接判它可不可信），写失败不影响本次展示
            SaveDisplay(cfg, uid, info, "", top.Uploader ?? "");
            return new DependencyResolveResult(DependencyResolveStatus.Found, info);
        }
        catch
        {
            if (staleSaved) DropStaleDisplay(cfg, uid);
            return new DependencyResolveResult(DependencyResolveStatus.Unknown, null);
        }
    }

    private const string DependencySourceRequirements = "requirements";
    private const string DependencySourceDescription = "description";
    /// <summary>父包前置表做减法剩下的那一行。来源仍是作者自己填的表，所以读取处按权威源免检；
    /// 但它是<b>推</b>出来的（不是逐字对上），写入时另记一个来源值，日志/配置里能分辨。</summary>
    private const string DependencySourceRemainder = "requirements-remainder";

    /// <summary>取父包说明里的 N 网链接，逐条查那一页自己的名字与上传者，交给
    /// <see cref="PickDescriptionLink"/> 定唯一赢家；Info 为 null = 这条链给不出答案，调用方继续降级。
    /// <para>链接数封顶 12 条（与搜索候选池同一个上限）：说明里贴几十个链接的页面很常见，
    /// 不封顶就等于为一次展示发几十个请求。</para>
    /// <para><c>Answered</c> = 该看的页面都看成了：父包页面本身没取到、或某个候选页查询失败时，
    /// 这份候选表是残缺的，不能据此说"没有"（返回 false，由别的通道或下一次再试）。</para>
    /// <para>存进配置时带上真上传者，所以读取处的 <see cref="SavedDisplayStillTrustworthy"/>
    /// 会照旧重跑双闸 —— 这一道不享受 requirements 那种"按来源免检"。</para></summary>
    private async Task<(DependencyDisplayInfo? Info, string Uploader, bool Answered)> MatchDescriptionLinkAsync(
        string uid, IReadOnlyList<int>? parentModIds)
    {
        if (parentModIds is null || !parentModIds.Any(p => p > 0)) return (null, "", false);
        var answered = true;
        foreach (var pid in parentModIds.Distinct())
        {
            if (pid <= 0) continue;
            var parent = await _nexus.GetModPageEvidenceAsync(pid);
            if (parent is null) { answered = false; continue; }
            var links = NexusService.DescriptionModLinks(parent.DescriptionBbCode)
                .Where(id => id != pid).Take(12).ToList();
            if (links.Count == 0) continue;
            var evById = new Dictionary<int, NexusService.ModPageEvidence>();
            var cands = new List<(int Id, string Name, string Uploader)>();
            foreach (var id in links)
            {
                var ev = await _nexus.GetModPageEvidenceAsync(id);
                if (ev is null) { answered = false; continue; }   // 查询失败：既不定罪，也不算命中
                evById[id] = ev;
                cands.Add((id, ev.Name, ev.UploadedBy));
            }
            if (PickDescriptionLink(uid, cands) is not int picked) continue;
            var win = evById[picked];
            // 留一行可定位的日志：这一道靠作者亲笔的链接，出问题时得能看出是哪一页、哪条链接
            AppLog.Info("Install", $"[依赖解析] {uid} ← 父包 {pid} 说明里的链接 → 页面 {picked}「{win.Name}」"
                + $"（上传者 {win.UploadedBy}）");
            return (new DependencyDisplayInfo(uid, win.Name, picked,
                string.IsNullOrWhiteSpace(win.PictureUrl) ? null : win.PictureUrl), win.UploadedBy, true);
        }
        return (null, "", answered);
    }

    /// <summary>把一次解析结果写进持久缓存。写失败不影响本次展示。</summary>
    private void SaveDisplay(JuniGridConfig cfg, string uid, DependencyDisplayInfo info,
        string source, string uploader)
    {
        try
        {
            cfg.DependencyDisplays[uid] = new DependencyDisplayEntry
            {
                Name = info.Name ?? "",
                ModId = info.ModId ?? 0,
                CoverUrl = info.CoverUrl ?? "",
                Uploader = uploader,
                Source = source,
            };
            _cfg.Save(cfg);
        }
        catch { }
    }

    /// <summary>清掉一条不可信的持久缓存（旧规则按下载数存进来的错答案，如 ChaseXavier.Miku → 4291）。</summary>
    private void DropStaleDisplay(JuniGridConfig cfg, string uid)
    {
        if (!cfg.DependencyDisplays.Remove(uid)) return;
        try { _cfg.Save(cfg); } catch { }
        AppLog.Info("Install", $"[依赖解析] 丢弃错认的缓存 {uid}（旧规则按下载数取首个命中）");
    }

    /// <summary>已知候选（v1.2.3：弹窗预解析 + 配置缓存）：零搜索开销直接用。只有第一个
    /// 候选解析一次显示名（过程日志可读），其余以 "Mod #id" 兜底；校验仍在下载后执行，
    /// 候选错了也装不进 Mods。</summary>
    private async Task<List<NexusModListEntry>> KnownCandidatesAsync(
        JuniGridConfig cfg, string uid, IReadOnlyDictionary<string, int>? preResolved,
        int? installedNexusId = null, IReadOnlyList<int>? parentModIds = null)
    {
        var ids = new List<int>();
        var seen = new HashSet<int>();
        // 本机就装着这个依赖（「版本过旧」那条路径）：它自己 manifest 的 UpdateKeys 就是权威答案，
        // 拿它当第一候选，既省一次官网搜索，也不会把名字撞上的别家 mod 装进来。
        if (installedNexusId is > 0 && seen.Add(installedNexusId.Value)) ids.Add(installedNexusId.Value);
        // 父包在官网 Requirements 里登记的那一行：作者自己填的映射，比"弹窗预解析/历史缓存"
        // 更新鲜，也远比全站搜索的"疑似"可靠 —— 排在它们前面。
        var declared = await MatchDeclaredRequirement(uid, parentModIds);
        if (declared.Row is { } req && seen.Add(req.ModId)) ids.Add(req.ModId);
        if (preResolved is not null && preResolved.TryGetValue(uid, out var pre) && pre > 0 && seen.Add(pre))
            ids.Add(pre);
        if (cfg.DependencyNexusIds.TryGetValue(uid, out var known) && known > 0 && seen.Add(known))
            ids.Add(known);
        if (ids.Count == 0) return new List<NexusModListEntry>();
        var firstName = "";
        try
        {
            var info = await _nexus.GetModAsync(ids[0]);
            if (!string.IsNullOrWhiteSpace(info?.Name)) firstName = info!.Name;
        }
        catch { }
        return ids.Select(id => new NexusModListEntry(
            id, id == ids[0] && firstName.Length > 0 ? firstName : $"Mod #{id}", "", "", 0, "")).ToList();
    }

    /// <summary>官网搜索候选（v1.2.3：已知候选全落空时的降级通道。免 key GraphQL，
    /// 按下载数排序）。候选只是"疑似"，真正放行靠下载后校验 manifest UniqueID。
    /// <para><c>Answered</c> = 至少有一发搜索真的回了结果（0 条也算回）：全都没发出去时
    /// 返回 false，调用方不能据此说"搜过了、没有"。</para></summary>
    /// <param name="keepUnidentified">
    /// 版本证据链专用：整池放行，不过「作者段＋名字段」双闸。见 <see cref="ShapeSearchHits"/>。
    /// </param>
    private async Task<(List<NexusModListEntry> Hits, bool Answered)> SearchDependencyCandidatesAsync(
        string uid, bool keepUnidentified = false)
    {
        var list = new List<NexusModListEntry>();
        var seen = new HashSet<int>();
        var answered = false;
        async Task<bool> TryTermAsync(string term)
        {
            List<NexusModListEntry>? hits = null;
            try
            {
                // forceIncludeAdult：这是"能不能解析到依赖"，不是"给用户看什么列表"。
                // 带上展示偏好的话，不开「显示成人内容」的人永远装不上成人 mod 的依赖
                // （实测搜 "LewdDew" 带过滤 0 条、不带 12 条）。
                hits = await _nexus.BrowseModsAsync("downloads", 0, 8, "stardewvalley",
                    searchText: term, forceIncludeAdult: true);
            }
            catch { }
            if (hits is null) return false;   // 没答上：不算命中，也不算"搜过"
            answered = true;
            var before = list.Count;
            foreach (var h in hits)
            {
                if (h.Id <= 0 || !seen.Add(h.Id)) continue;
                // 用户没开「显示成人内容」⇒ 成人候选不端出去（解析可以查得到，但不能替他决定看什么）。
                // 落空后调用方走既有的「未找到 → 开搜索页人工确认」，不会把人领到成人页上。
                if (h.Adult && !NexusService.IncludeAdultContent)
                {
                    AppLog.Info("Install", "依赖候选 " + h.Id + " 被标成人内容，按用户设置跳过");
                    continue;
                }
                list.Add(h);
            }
            return list.Count > before;
        }
        foreach (var term in UidSearchTerms(uid))
        {
            await TryTermAsync(term);
            if (list.Count >= 12) break;   // 候选上限，防跑飞
        }
        // v1.6.0：主词一条都没捞到时才继续猜 —— 每多一个词就是一次 GraphQL 请求，
        // 常见依赖不该为这条兜底多付流量（实机 2026-11-15 的两条误判都出在这里）。
        if (list.Count == 0)
            foreach (var term in UidFallbackSearchTerms(uid))
            {
                await TryTermAsync(term);
                if (list.Count >= 12) break;
            }
        // 作者段能对上的候选排前面：下载数高≠就是它（搜 "Miku" 下载第一是别人的皮肤包）
        var ranked = RankByAuthor(uid, list);
        return (ShapeSearchHits(uid, ranked, keepUnidentified), answered);
    }

    /// <summary>搜索池 → 这一次要交给调用方的候选。两条口径，别混：
    /// <list type="bullet">
    /// <item><b>安装/展示</b>（<paramref name="keepUnidentified"/> = false）：先过「作者段＋名字段」双闸，
    /// 一个都过不了才盲试最热一条 —— 选错就等于替用户下错包、白扣一次配额。</item>
    /// <item><b>版本证据</b>（true）：<b>整池放行</b>。这一链下游的判据是「文件版本表里逐字含有要求串」
    /// （<see cref="PageProvidesVersion"/>），比名字/作者相似强得多，双闸在这里只会误杀：</item>
    /// </list>
    /// <para>误杀是实机 2026-12-03 抓到的：完美手册要 <c>focustense.StardewUI</c> ≥
    /// <c>0.6.4-unofficial-mushymato.0</c>，唯一有这一版的是 43861「StardewUI Continued」，
    /// 而它上传者是 <c>mushymato</c> —— 作者闸 0 分；<c>SuccessorPageHoldsName</c> 也救不了它
    /// （名字段 "StardewUI" 只有 9 个字符，被"连写≥10"那条挡在门外）。于是候选池里只剩
    /// 28870/27489/45150/55971，四个页面都到不了 0.6.4，一键装依赖只能报"该版本可能只在站外发布"，
    /// 用户看着红字永远消不掉。<b>接手版的上传者天生不可能是原作者</b>，所以这条链不能靠作者闸。</para>
    /// <para>风险与兜底：整池会放进同名其它语言页（43155「StardewUI (PTBR)」的版本串也是
    /// <c>0.6.4-unofficial-mushymato.0</c>）。靠 <see cref="RankByAuthor"/> 的稳定排序压住 ——
    /// 下载数 32 万 vs 500，正主和接手版永远排在译本前面；命中即返回，不会再往后查。</para></summary>
    internal static List<NexusModListEntry> ShapeSearchHits(
        string uid, IReadOnlyList<NexusModListEntry> ranked, bool keepUnidentified)
    {
        if (keepUnidentified) return ranked.Take(12).ToList();   // 与收集上限同一个数
        var identified = ranked.Where(h => SearchHitIdentifies(uid, h.Name, h.Uploader)).ToList();
        if (identified.Count > 0) return identified;
        // 一个都过不了闸时才盲试最热的一条：页面名与 UID 名字段对不上的<b>真</b>依赖
        //（Nom0ri.RomRas ↔「Romanceable Rasmodia - Female Wizard」）只能靠下载后的 UID 校验认。
        return ranked.Take(1).ToList();
    }

    /// <summary>premiumBlocked 快速通道专用：只找一个候选 id 生成手动链接
    /// （本机已装 → 父包登记的 Requirements → 已知缓存 → 搜索）。
    /// 搜索来的结果过 <see cref="SearchHitIdentifies"/>（作者段＋名字段双闸）；
    /// 一个都不过时宁可返回 null（转"未找到"开搜索页人工确认），
    /// 也不能把人领到同作者另一个 mod 的页面上 —— 那条链接是"人工确认"的入口，
    /// 喂给它一个错页等于让人确认一个错答案。</summary>
    private async Task<(NexusModListEntry? Face, bool Answered)> FirstCandidateAsync(
        JuniGridConfig cfg, string uid, IReadOnlyDictionary<string, int>? preResolved,
        IReadOnlyList<int>? parentModIds = null)
    {
        var known = await KnownCandidatesAsync(cfg, uid, preResolved, parentModIds: parentModIds);
        if (known.Count > 0) return (known[0], true);
        var hits = await SearchDependencyCandidatesAsync(uid);
        // Answered 一并带出去：搜索没答上（断网/限流）和"问过了确实没有"是两件事，
        // 以前的调用方拿到 null 一律印「Nexus 搜索不到匹配的 mod」—— 网络抖一下就替用户判死。
        return (hits.Hits.FirstOrDefault(h => SearchHitIdentifies(uid, h.Name, h.Uploader)), hits.Answered);
    }

    /// <summary>缺失依赖的「同页分支」：它解析到的页面 <paramref name="pageId"/>，本机已装着
    /// 另一个 UID 的 mod，且该页当前主文件（<paramref name="mainFileId"/>）就是装上的那份
    /// （见 <see cref="NexusUpdateTruth.IsCurrentMainInstalled"/>）⇒ 再下载也是同一个包，
    /// 满足不了要求的 UID。返回那条已装条目；认不出就返回 null，不拦。
    /// <para>起因（实机 2026-11-16）：Durin's Rest 装饰包要 <c>aedenthorn.CustomWallsAndFloors</c>，
    /// 而 3010 页已换成 Platonymous 的 Redux（2.1.7 / fileId 24229），本机装的正是它。两代名字
    /// 封面全同，「缺少依赖」那行看起来和已装行一模一样；一键安装反复下同一个包、反复被
    /// UID 校验拒，白耗下载额度。SMAPI 没有别名机制（ContentPackFor 按必需依赖处理，
    /// ModMetadata.HasId 是 OrdinalIgnoreCase 整串相等），装再多遍也解不开。</para>
    /// <para>并列一律不认：同一页有多个不同 UID 的已装条目时，指不出「再下会装到谁」，
    /// 交给下载后的 UID 校验兜底。台账缺失同理。</para></summary>
    internal static ModEntry? SamePageForkEntry(IEnumerable<ModEntry> mods, JuniGridConfig cfg,
        int pageId, long mainFileId, string requiredUid)
    {
        if (pageId <= 0 || mainFileId <= 0) return null;
        ModEntry? hit = null;
        foreach (var m in mods)
        {
            if (m.NexusModId != pageId || string.IsNullOrWhiteSpace(m.UniqueID)) continue;
            if (m.UniqueID.Trim().Equals(requiredUid, StringComparison.OrdinalIgnoreCase)) continue;
            if (hit is not null) return null;   // 并列：不指认
            hit = m;
        }
        return hit is not null && NexusUpdateTruth.IsCurrentMainInstalled(cfg, hit, pageId, mainFileId)
            ? hit : null;
    }
}
