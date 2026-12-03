using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace JuniGrid.Services;

public sealed partial class NexusService
{
    /// <summary>拉取官网 Requirements（要求/依赖表格）。失败返回 null，由 UI 给"到官网查看"兜底。</summary>
    public async Task<List<NexusRequirement>?> GetModRequirementsAsync(int modId, string gameDomain = "stardewvalley")
    {
        if (await EnsureGameIdAsync(gameDomain) is not { } gameId) return null;

        var d = await GraphQlAsync(
            "{ mod(gameId:\"" + gameId + "\", modId:\"" + modId + "\") { modRequirements { nexusRequirements { nodes { modName notes url modId externalRequirement } } } } }");
        if (d is null) return null;
        var root = d.Value;
        if (!root.TryGetProperty("mod", out var mod) || mod.ValueKind != JsonValueKind.Object ||
            !mod.TryGetProperty("modRequirements", out var mreq) || mreq.ValueKind != JsonValueKind.Object ||
            !mreq.TryGetProperty("nexusRequirements", out var nreq) || nreq.ValueKind != JsonValueKind.Object ||
            !nreq.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array)
            return null;

        return ParseRequirementNodes(nodes);
    }

    /// <summary>无 manifest 包在页面上的<b>两处作者自述</b>，一次免 key GraphQL 取回：
    /// Requirements 表（可能整页为空）+ 正文原始 BBCode。
    /// <para>为什么要带上正文（实机 2026-11-25，55967「Haley JP Anime Pixel Portraits」）：
    /// 它的要求表 nodes 是空的 —— 作者根本没填那张表；可他正文写着
    /// 「需要前置：SMAPI+ Portraiture(N网码：999)＋PortraiturePlus（N网码24534）」，
    /// 还写了「把 JP Anime…文件夹放到 Portraiture/Portraits」。只读要求表会把这个包判成
    /// 「没说宿主」（与 45150 的 legacyModRequirementsEnabled=false 同一类墙）。</para></summary>
    public async Task<(List<NexusRequirement>? Reqs, string Description)?>
        GetPackIntentAsync(int modId, string gameDomain = "stardewvalley")
    {
        if (await EnsureGameIdAsync(gameDomain) is not { } gameId) return null;
        var d = await GraphQlAsync(
            "{ mod(gameId:\"" + gameId + "\", modId:\"" + modId + "\") { description modRequirements { nexusRequirements { nodes { modName notes url modId externalRequirement } } } } }");
        if (d is null) return null;
        var root = d.Value;
        if (!root.TryGetProperty("mod", out var mod) || mod.ValueKind != JsonValueKind.Object) return null;
        List<NexusRequirement>? reqs = null;
        if (mod.TryGetProperty("modRequirements", out var mreq) && mreq.ValueKind == JsonValueKind.Object
            && mreq.TryGetProperty("nexusRequirements", out var nreq) && nreq.ValueKind == JsonValueKind.Object
            && nreq.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array)
            reqs = ParseRequirementNodes(nodes);
        return (reqs, GetStr(mod, "description"));
    }

    /// <summary>Requirements 的 nodes 数组 → 行。服务端把 <c>modId</c> 当<b>字符串</b>发
    /// （实测 2026-10-08：43657 的 5 行全是 <c>"20537"</c> 这种），所以走 <see cref="GetStr"/>
    /// 再 <c>TryParse</c>，不能按数字取。拆出来是为了让测试舱能拿真实返回喂真解析器。</summary>
    internal static List<NexusRequirement> ParseRequirementNodes(JsonElement nodes)
    {
        var list = new List<NexusRequirement>();
        foreach (var n in nodes.EnumerateArray())
            list.Add(new NexusRequirement(
                GetStr(n, "modName"), GetStr(n, "notes"), GetStr(n, "url"),
                int.TryParse(GetStr(n, "modId"), out var rid) ? rid : 0,
                n.TryGetProperty("externalRequirement", out var ex) && ex.ValueKind == JsonValueKind.True));
        return list;
    }

    /// <summary>某一页的<b>文件版本表</b>（免 key GraphQL）。回答的是"这一版到底在不在这一页"——
    /// 这是唯一机器可读的依据：官网要求表是作者手填的、可以整页不存在（实机 2026-10-12：
    /// 完美手册 45150 的 <c>legacyModRequirementsEnabled=false</c>，那张表永远不会有内容，
    /// 而它正文里那句 "Download and install StardewUI Continued." 连链接都没有），
    /// 但作者 manifest 里那个 <c>MinimumVersion</c> 串，是他从某一页的"文件版本"栏抄下来的。</summary>
    /// <param name="includeOld">默认带上 OLD_VERSION / ARCHIVED。认"这一版在不在这一页"时它们同样算数
    /// —— 要求的那一版常常正是被顶下去的那一条（实测 43861：<c>0.6.4-unofficial-mushymato.0</c> 在
    /// OLD_VERSION，MAIN 已经是 <c>.1</c>）。只要"当前可下载的那一版"时传 false。</param>
    public async Task<List<(string Version, string Category)>?> GetModFileVersionsAsync(
        int modId, string gameDomain = "stardewvalley", bool includeOld = true)
    {
        if (modId <= 0) return null;
        if (await EnsureGameIdAsync(gameDomain) is not { } gameId) return null;
        var d = await GraphQlAsync("{ modFiles(modId:" + modId + ", gameId:\"" + gameId
            + "\") { uid version category } }");
        if (d is null) return null;
        // modFiles 直接返回 ModFile[]，没有 nodes 包装（实测 2026-10-12）
        if (!d.Value.TryGetProperty("modFiles", out var mf) || mf.ValueKind != JsonValueKind.Array)
            return null;
        var rows = ParseFileRows(mf);
        return includeOld ? rows
            : rows.Where(r => r.Category.Equals("MAIN", StringComparison.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>文件表数组 → (版本串, 分类)。版本栏空的行丢掉（作者没填，拿它比版本只会误判）。</summary>
    internal static List<(string Version, string Category)> ParseFileRows(JsonElement arr)
    {
        var list = new List<(string Version, string Category)>();
        foreach (var n in arr.EnumerateArray())
        {
            var v = GetStr(n, "version").Trim();
            if (v.Length == 0) continue;
            list.Add((v, GetStr(n, "category")));
        }
        return list;
    }

    /// <summary>v0.69.7：Requirements + 封面（先取需求，再按 modId 批量补 pictureUrl）。</summary>
    public async Task<List<NexusRequirementEx>?> GetModRequirementsWithCoversAsync(int modId, string gameDomain = "stardewvalley")
    {
        var base_ = await GetModRequirementsAsync(modId, gameDomain);
        if (base_ is null) return null;
        var withId = base_.Where(r => r.ModId > 0 && !r.External).ToList();
        var covers = new Dictionary<int, string?>();
        if (withId.Count > 0)
        {
            try
            {
                var ids = string.Join(",", withId.Select(r =>
                    "{gameDomain:\"" + gameDomain + "\", modId:" + r.ModId + "}"));
                var d = await GraphQlAsync("{ legacyModsByDomain(ids:[" + ids + "]) { nodes { modId pictureUrl } } }");
                if (d is not null && d.Value.TryGetProperty("legacyModsByDomain", out var lm)
                    && lm.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array)
                    foreach (var n in nodes.EnumerateArray())
                    {
                        var mid = n.TryGetProperty("modId", out var m1) && m1.ValueKind == JsonValueKind.Number ? m1.GetInt32()
                                : int.TryParse(GetStr(n, "modId"), out var p) ? p : 0;
                        var pic = GetStr(n, "pictureUrl");
                        if (mid > 0) covers[mid] = string.IsNullOrWhiteSpace(pic) ? null : pic;
                    }
            }
            catch { /* 封面缺失不阻塞 */ }
        }
        return base_.Select(r => new NexusRequirementEx(
            r.ModName, r.Notes, r.Url, r.ModId, r.External,
            covers.TryGetValue(r.ModId, out var pu) ? pu : null)).ToList();
    }

    /// <summary>按名字在 N 网搜 mod（免 Key 的 GraphQL WILDCARD 通配），返回最像的那条且排除本体。
    /// 用在 SMAPI 兼容性表只给了替代版**名字**、链接位是 <c>(#)</c> 占位的场合
    /// （实测 "⚠ use [Friends Forever (1.6)](#) instead." → N 网 20702 是独立的一个 mod，
    /// 而本体是 1738 —— 只开本体页面会让人以为"替代版跟现在这个一模一样"）。
    /// <para>清洗规则与 <see cref="GetModTranslationsAsync"/> 相反：那边削掉括号点号无所谓，
    /// 这里**必须保留** —— 实测 "Friends Forever (1.6)" 命中 1 条，削成 "Friends Forever 16" 命中 0 条。
    /// 所以只剥会破坏 GraphQL 字符串字面量的字符。</para></summary>
    public async Task<(int ModId, string Name)?> FindModByNameAsync(
        string name, int excludeModId = 0, string gameDomain = "stardewvalley")
    {
        try
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            if (await EnsureGameIdAsync(gameDomain) is not { } gameId) return null;
            var safe = new string(name.Where(c => !new[] { '"', '\\', '\r', '\n', '{', '}' }.Contains(c)).ToArray()).Trim();
            if (safe.Length == 0) return null;
            // adultContent 必须是 name 的**兄弟**条件；塞进 name 那个对象里 GraphQL 直接不认
            var adult = IncludeAdultContent ? "" : ", adultContent:{value:false, op:EQUALS}";
            var q = "{ mods(filter:{gameId:{value:\"" + gameId + "\"}, name:{value:\"" + safe
                + "\", op:WILDCARD}" + adult + "}, count:20) { nodes { modId name } } }";
            var d = await GraphQlAsync(q);
            if (d is null || !d.Value.TryGetProperty("mods", out var mods)
                || mods.ValueKind != JsonValueKind.Object
                || !mods.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array)
                return null;
            (int ModId, string Name)? first = null, exact = null;
            var norm = NormalizeForNameMatch(safe);
            foreach (var n in nodes.EnumerateArray())
            {
                var mid = n.TryGetProperty("modId", out var m1) && m1.ValueKind == JsonValueKind.Number
                    ? m1.GetInt32() : 0;
                var nm = GetStr(n, "name");
                if (mid <= 0 || mid == excludeModId || string.IsNullOrWhiteSpace(nm)) continue;
                first ??= (mid, nm);
                if (NormalizeForNameMatch(nm) == norm) { exact = (mid, nm); break; }
            }
            return exact ?? first;
        }
        catch (Exception ex)
        {
            AppLog.Warn("Nexus", "按名字搜 mod 失败(" + name + "): " + ex.Message);
            return null;
        }
    }

    /// <summary>名字比对用的归一化：只留小写字母数字，括号/点/空格全抹掉
    /// （"Friends Forever (1.6)" 与 "Friends Forever 1.6" 视为同一个名字）。</summary>
    private static string NormalizeForNameMatch(string s) =>
        new string(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    /// <summary>译本候选是不是【别的 mod】的翻译。名字通配搜只保证"含有主名"，而分支版的名字
    /// 恰好以主名开头 —— 实机 2026-11-19：原版 UI Info Suite 2 (#7098) 详情页的 18 条译本里
    /// 12 条是 Alternative / Redux 分支版的（「UI Info Suite 2 Alternative-Chinese…」），
    /// 用户照着装，又被覆盖链正确地拒了（298 键只有 95 键属于原版）。
    /// <para>判据只看【第一个翻译关键词之前】那段：剥掉前导标签/页号与尾部版本号后，
    /// 若它是"主名 + 多出来的英文单词"（Alternative / Redux…），那就是另一个产品的名字。
    /// 关键词在名字最前（"[汉化] X"）、或前缀不是主名开头的，都不据此排除 —— 只拦量得准的那一类。
    /// internal 只为测试舱能拿真实搜索结果喂它。</para></summary>
    internal static bool TranslatesAnotherMod(string name, string low, string[] keywords, string hostKey)
    {
        if (hostKey.Length == 0) return false;
        var idx = -1;
        foreach (var k in keywords)
        {
            var i = low.IndexOf(k, StringComparison.Ordinal);
            if (i >= 0 && (idx < 0 || i < idx)) idx = i;
        }
        if (idx <= 0) return false;
        var prefix = name[..idx];
        prefix = System.Text.RegularExpressions.Regex.Replace(prefix, @"^(\s*(\[[^\]]*\]|\([^\)]*\)|【[^】]*】))+\s*", "");
        prefix = System.Text.RegularExpressions.Regex.Replace(prefix, @"^\d+[\s\-_.]+", "");
        prefix = System.Text.RegularExpressions.Regex.Replace(prefix, @"[\s\-_.]*[vV]?\d+(\.\d+)*[\s\-_.]*$", "");
        var key = NormalizeForNameMatch(prefix);
        if (key.Length == 0 || !key.StartsWith(hostKey, StringComparison.Ordinal)) return false;
        return key[hostKey.Length..].Any(c => c is >= 'a' and <= 'z');
    }

    /// <summary>译本名字里的语言/翻译语义词。官网那张译本表是作者手工登记的、接口不开放
    /// （Mod 类型没有 translations 字段，HTML 抓取又违反 ToS），只能靠名字认 ——
    /// 语言词漏一个就整条译本隐身：实机 2026-11-19 原版 UI Info Suite 2 官网 12 条译本，
    /// 旧表只认出 6 条，漏的全是本地拼写（Bahasa / Vietnamese / PTBR / Turkce）。
    /// 不收录 "spolszczenie" 这类【常摆在名字最前】的词：关键词在句首时归属闸没有前缀可量，
    /// 「Spolszczenie X Alternative」这种分支版翻译会漏进来。internal 供测试舱共用同一份表。</summary>
    internal static readonly string[] TranslationKeywords =
    {
        "translation", "chinese", "japanese", "korean", "francais", "french",
        "german", "deutsch", "spanish", "espanol", "portuguese", "russian", "italian", "polish",
        "czech", "turkish", "mandarin", "kor", "中文", "翻译", "汉化", "简体", "繁体",
        "bahasa", "indonesia", "vietnamese", "ptbr", "pt-br", "turkce", "türkçe",
        "ukrain", "thai", "magyar", "hungarian", "bulgarian",
    };

    /// <summary>v0.69.7：译本 —— 用 mods 搜索按主 mod 名匹配翻译版本（官网 HTML 抓取被 403 反爬挡死）。</summary>
    public async Task<List<NexusTranslationItem>?> GetModTranslationsAsync(int modId, string modName, string gameDomain = "stardewvalley")
    {
        try
        {
            if (await EnsureGameIdAsync(gameDomain) is not { } gameId) return null;
            // 主名做通配搜索；结果里排除本体，只留带翻译语义的
            var safeName = new string((modName ?? "")
                .Where(c => char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_').ToArray()).Trim();
            if (string.IsNullOrEmpty(safeName)) return new List<NexusTranslationItem>();
            // v1.2.6：这条名字通配搜以前不带成人条件 —— 详情页的「译本」卡片因此能把成人 mod
            // 列给关着开关的用户看（Nexus 一审正是点名这条）。与 FindModByNameAsync 同款处理。
            var adultCond = IncludeAdultContent ? "" : ", adultContent:{value:false, op:EQUALS}";
            // count:50 = GraphQL 单批上限。30 时实机漏过整页尾部 4 条真译本（2026-11-19，totalCount 34）。
            var q = "{ mods(filter:{gameId:{value:\"" + gameId + "\"}, name:{value:\"" + safeName
                + "\", op:WILDCARD}" + adultCond + "}, count:50) { nodes { modId name } } }";
            var d = await GraphQlAsync(q);
            if (d is null) return null;
            // v0.81.0：捕获 totalCount（调试功能：前端展示"服务端总数 vs 已加载数"）
            try
            {
                var rv0 = d.Value;
                if (rv0.ValueKind == JsonValueKind.Object
                    && rv0.TryGetProperty("mods", out var mv0) && mv0.ValueKind == JsonValueKind.Object
                    && mv0.TryGetProperty("totalCount", out var tv0) && tv0.ValueKind == JsonValueKind.Number)
                    LastBrowseTotalCount = tv0.GetInt32();
            }
            catch { }
            var root = d.Value;
            if (!root.TryGetProperty("mods", out var mods) || mods.ValueKind != JsonValueKind.Object ||
                !mods.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array)
                return null;
            var keywords = TranslationKeywords;
            var list = new List<NexusTranslationItem>();
            var hostKey = NormalizeForNameMatch(modName ?? "");
            foreach (var n in nodes.EnumerateArray())
            {
                var mid = n.TryGetProperty("modId", out var m1) && m1.ValueKind == JsonValueKind.Number ? m1.GetInt32()
                        : int.TryParse(GetStr(n, "modId"), out var p) ? p : 0;
                var nm = GetStr(n, "name");
                if (mid <= 0 || mid == modId || string.IsNullOrWhiteSpace(nm)) continue;
                var low = nm.ToLowerInvariant();
                if (keywords.Any(k => low.Contains(k.ToLowerInvariant()))
                    && !TranslatesAnotherMod(nm, low, keywords, hostKey))
                    list.Add(new NexusTranslationItem(nm, mid, null));
            }

            // v0.69.9：批量补封面（同 Requirements 逻辑）
            if (list.Count > 0)
            {
                try
                {
                    var ids = string.Join(",", list.Select(t =>
                        "{gameDomain:\"" + gameDomain + "\", modId:" + t.ModId + "}"));
                    var dc = await GraphQlAsync("{ legacyModsByDomain(ids:[" + ids + "]) { nodes { modId pictureUrl } } }");
                    if (dc is not null && dc.Value.TryGetProperty("legacyModsByDomain", out var lm)
                        && lm.TryGetProperty("nodes", out var cnodes) && cnodes.ValueKind == JsonValueKind.Array)
                    {
                        var picMap = new Dictionary<int, string>();
                        foreach (var n in cnodes.EnumerateArray())
                        {
                            var mid2 = n.TryGetProperty("modId", out var m2) && m2.ValueKind == JsonValueKind.Number ? m2.GetInt32()
                                     : int.TryParse(GetStr(n, "modId"), out var p2) ? p2 : 0;
                            var pic = GetStr(n, "pictureUrl");
                            if (mid2 > 0 && !string.IsNullOrWhiteSpace(pic)) picMap[mid2] = pic;
                        }
                        list = list.Select(t => picMap.TryGetValue(t.ModId, out var pu)
                            ? new NexusTranslationItem(t.Name, t.ModId, pu) : t).ToList();
                    }
                }
                catch { /* 封面缺失不阻塞 */ }
            }
            return list;
        }
        catch { return null; }
    }

    // 原 GetModPageExtrasAsync（v0.69.2）及其 HTML 区块解析（ExtractRegion / ExtractModLinks）已移除：
    // 它们抓取 www.nexusmods.com 页面并正则解析「译本 / 合集 / 许可致谢」区块，
    // 违反 Nexus ToS 对自动化站点抓取的禁令 —— 详情页改为直接给出官网页面链接。

    /// <summary>
    /// v0.69.0：用户下载历史（modId → 最后下载日期 yyyy-MM-dd）。
    /// 这是 v1 遗留端点、官方随时可能下线 —— 任何失败一律返回 null，调用方静默兜底，
    /// 绝不因为这个端点影响详情页打开。
    /// </summary>
    public async Task<Dictionary<int, string>?> GetDownloadHistoryAsync()
    {
        try
        {
            using var res = await SendApiAsync(SlowHttp,
                "https://api.nexusmods.com/v1/user/download_history.json");
            if (!res.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var map = new Dictionary<int, string>();
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return map;
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                // 防御式解析：mod_id 可能平铺也可能嵌在 "mod" 对象里
                var mid = e.TryGetProperty("mod_id", out var m1) && m1.ValueKind == JsonValueKind.Number ? m1.GetInt32()
                        : e.TryGetProperty("mod", out var mo) && mo.ValueKind == JsonValueKind.Object
                            && mo.TryGetProperty("mod_id", out var m2) && m2.ValueKind == JsonValueKind.Number ? m2.GetInt32() : 0;
                if (mid <= 0) continue;
                // 日期字段名历代不一：date / downloaded_at / time，ISO 字符串或 unix 秒都兜
                string? iso = null;
                foreach (var key in new[] { "date", "downloaded_at", "time" })
                {
                    if (!e.TryGetProperty(key, out var dv)) continue;
                    if (dv.ValueKind == JsonValueKind.String
                        && DateTime.TryParse(dv.GetString(), out var dt)) { iso = dt.ToString("yyyy-MM-dd"); break; }
                    if (dv.ValueKind == JsonValueKind.Number && dv.TryGetInt64(out var unix) && unix > 0)
                    { iso = DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime().ToString("yyyy-MM-dd"); break; }
                }
                if (iso is null) continue;
                if (!map.TryGetValue(mid, out var cur) || string.Compare(iso, cur, StringComparison.Ordinal) > 0)
                    map[mid] = iso;
            }
            return map;
        }
        catch { return null; }
    }

    /// <summary>CDN download URL for a file. NeedsPremium=true on free accounts (HTTP 403).</summary>
    public async Task<NexusDownloadResult> GetDownloadUrlAsync(int modId, long fileId,
        CancellationToken ct = default, bool patient = false)
        => await GetDownloadUrlsAsync(modId, fileId, ct, patient);

    /// <summary>v1.3.13：一次把这个文件的<b>全部</b> CDN 候选都取回来。
    /// <para>N 网 <c>download_link.json</c> 本来就返回一组服务器（不同区域各一条 URI），
    /// 旧代码 <c>foreach ... return 第一个</c> 把其余全扔了 —— 第一个节点抽风/超时，
    /// 整条下载就得从头重试，而旁边明明还有两条能用的。现在首选放 <c>Url</c>，
    /// 其余进 <c>Mirrors</c>，交给下载器"一个字节都没下到就立刻换下一个"。</para></summary>
    public async Task<NexusDownloadResult> GetDownloadUrlsAsync(int modId, long fileId,
        CancellationToken ct = default, bool patient = false)
    {
        // v1.09.0：安装流程传 patient=true 走 SlowHttp(45s)。download_link 是玩家点了
        // "安装"之后立刻要的那一下，15s 快速失败通道在 Nexus 边缘抖动（实测 TTFB
        // 5.8s、历史 1.2–26.5s）下会把"值得等"的请求误杀成失败 —— 而它后面紧跟着
        // 几十 MB 的下载，失败在这一步代价最大。批量/后台轮询仍走 15s 快速失败。
        using var res = await SendApiAsync(patient ? SlowHttp : Http,
            $"{Base}/mods/{modId}/files/{fileId}/download_link.json", ct: ct);
        if ((int)res.StatusCode == 403) return NexusDownloadResult.PremiumRequired;
        if (!res.IsSuccessStatusCode) return NexusDownloadResult.Fail($"HTTP {(int)res.StatusCode}");

        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var urls = new List<string>();
        foreach (var server in doc.RootElement.EnumerateArray())
            if (server.TryGetProperty("URI", out var u) && u.GetString() is { Length: > 0 } uri
                && !urls.Contains(uri, StringComparer.Ordinal))
                urls.Add(uri);
        if (urls.Count == 0) return NexusDownloadResult.Fail(LocService.Tr("响应里没有下载地址"));
        return NexusDownloadResult.Ok(urls[0], urls.Skip(1).ToList());
    }

    // 大文件下载用单独的长超时客户端（免费账户限速约 1MB/s，
    // 30 秒超时的 API 客户端会把几百 MB 的合集包下载掐断）。
    private static readonly HttpClient DownloadHttp = CreateDownloadClient();

    private static HttpClient CreateDownloadClient()
    {
        // v1.3.13：分片下载要真的开出多条 TCP。HTTP/1.1 默认就允许多连接；
        // HTTP/2 默认**只复用一条**（多路复用），4 条车道会挤在一根管子里，
        // 等于没加速 —— 这个开关让 H2 也按车道数开独立连接。
        var handler = new SocketsHttpHandler
        {
            EnableMultipleHttp2Connections = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };
        var h = new HttpClient(handler);
        h.DefaultRequestHeaders.UserAgent.ParseAdd($"JuniGrid/{AppInfo.Version}");
        // AUP 那两个头也带上：它打的是 CDN 不是 api.nexusmods.com，但少一个"这客户端是谁、什么版本"
        // 的自报家门就多一轮问答（审核方上次就盯着版本头问过）。
        h.DefaultRequestHeaders.TryAddWithoutValidation("Application-Name", "JuniGrid");
        h.DefaultRequestHeaders.TryAddWithoutValidation("Application-Version", AppInfo.Version);
        h.Timeout = TimeSpan.FromMinutes(30);
        return h;
    }

    /// <summary>
    /// 带实时进度回调的流式下载，供任务中心展示下载百分比和速度。
    /// progress 为 null 时退化为普通下载。
    /// v1.07：断点续传/自动重试统一走 ResumableDownload（掉连接不再从 0 重下）。
    /// <para>v1.3.13：两个新口子 —— <paramref name="mirrors"/> 是同一文件的其余 CDN 地址，
    /// 直连一个字节都没下到时会立刻换下一个；分片加速开着且服务器支持 Range 时，
    /// 先试多连接分片，不成就回落单连接（见 <see cref="SegmentDownloader"/>）。</para>
    /// </summary>
    public async Task DownloadFileAsync(string url, string destPath,
        IProgress<NexusDownloadProgress>? progress, CancellationToken ct = default,
        IReadOnlyList<string>? mirrors = null, string? expectedMd5 = null,
        Func<bool>? preservePartialOnCancellation = null)
    {
        // 2026-11-29：进引擎前先验 scheme。站点直取通道在 nmm=1 页面上拿到过 nxm:// 凭据链接
        // 并把它当直链递进来（用户反馈：「连接中断（不支持"nxm"方案），从 0 B 处续传」重试
        // 5 次）——协议错误不是网络中断，不重试；也不能先交给 SegmentDownloader 空跑一轮
        // 探测，直接在这里判死并把人话错误交给任务中心。镜像列表同样只留 http(s)。
        if (!IsHttpUrl(url))
        {
            var scheme = Uri.TryCreate(url, UriKind.Absolute, out var parsed) ? parsed.Scheme : "(无法解析)";
            throw new ResumableDownload.PermanentDownloadException(
                LocService.Tf("下载地址不是 http/https 直链（{0}），无法下载", scheme));
        }
        if (mirrors is { Count: > 0 })
            mirrors = mirrors.Where(IsHttpUrl).ToList();

        void Report(string msg, double? pct, double? spd)
            => progress?.Report(new NexusDownloadProgress(msg, pct ?? 0, spd));

        async Task DownloadCoreAsync()
        {
            if (SegmentDownloader.Enabled)
            {
                // 分片只在全新文件上做（目标已存在 = 续传场景，洞补不了）。
                // TryRunAsync 内部把"不支持/太小/某片失败"一律收敛成 false，这里不额外判断。
                if (await SegmentDownloader.TryRunAsync(DownloadHttp, url, destPath,
                        SegmentDownloader.Lanes, Report, ct, expectedMd5,
                        preservePartialOnCancellation, mirrors).ConfigureAwait(false))
                    return;
            }

            await ResumableDownload.RunAsync(DownloadHttp, url, destPath, Report,
                ct: ct, fallbackUrls: mirrors).ConfigureAwait(false);
        }

        await DownloadCoreAsync().ConfigureAwait(false);

        // 一个文件的 MD5 统一在下载器边界校验，避免直装、nxm、依赖、更新等调用点漏接。
        // 首次不符只重下一次；第二次仍不符只警告，兼容 Nexus 官方重打包但未更新 MD5 的文件。
        // 2026-11-29：哈希心跳 —— 大包慢盘的整文件校验可能超过一分钟且一行进度都不报，
        // 会被任务中心的僵尸看门狗误杀（「任务已中断（超过 1 分钟没有任何进度）」）。
        void VerifyProgress(long hashed, long total)
            => Report(LocService.Tf("正在校验文件完整性…（{0}）", ResumableDownload.FormatBytes(hashed)), 100, 0);
        if (await DownloadIntegrity.CheckMd5Async(destPath, expectedMd5, ct, progress: VerifyProgress).ConfigureAwait(false)
            != DownloadIntegrity.Md5Verdict.Mismatch)
            return;

        Report("文件校验值不符，重新下载一次…", 0, 0);
        try { File.Delete(destPath); } catch { }
        await DownloadCoreAsync().ConfigureAwait(false);
        if (await DownloadIntegrity.CheckMd5Async(destPath, expectedMd5, ct, progress: VerifyProgress).ConfigureAwait(false)
            == DownloadIntegrity.Md5Verdict.Mismatch)
            Report("注意：文件与 Nexus 记录的 MD5 不一致（可能官方重打包过），继续使用", 100, 0);
    }

    // v1.1.6：私有 FormatBytes 副本已删（无任何调用者）—— 统一用 ResumableDownload.FormatBytes。

    /// <summary>2026-11-29：下载只接受 http/https 直链（见 DownloadFileAsync 入口的说明）。</summary>
    private static bool IsHttpUrl(string? u)
        => u is not null
           && (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
               || u.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

    // ------------------------------------------------------------------
    // nxm:// one-time links (free accounts OK — the key+expires come from
    // the user clicking "Mod Manager Download" on the website)
    // ------------------------------------------------------------------
    public async Task<NexusDownloadResult> GetNxmDownloadUrlAsync(
        int modId, long fileId, string key, string expires)
    {
        var url = $"{Base}/mods/{modId}/files/{fileId}/download_link.json"
                + $"?key={Uri.EscapeDataString(key)}&expires={Uri.EscapeDataString(expires)}";
        // 2026-11-30：这一下是用户刚点完「Mod Manager Download」之后立刻要的那一下，和付费直链的
        // patient 路径同样「值得等」（Nexus 边缘 TTFB 实测 5.8s、尾端 26.5s，15s 快速失败通道会把
        // 值得等的请求误杀）；而 nxm 凭据有效期很短，解析一失败用户就得回网页重点一次。
        // 改走 SlowHttp(45s)，瞬时错误（网络异常 / 超时 / 5xx / 408 / 429）再补试一次；
        // 400/401/403 是「应用账号与网页账号不一致」或凭据过期，重试无意义，人话错误原样交回。
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var res = await SendApiAsync(SlowHttp, url);
                if (res.IsSuccessStatusCode)
                    return await ParseDownloadLinksAsync(res);
                var code = (int)res.StatusCode;
                var transient = code >= 500 || code is 408 or 429;
                if (!transient || attempt >= 2)
                    return NexusDownloadResult.Fail(code is 400 or 401 or 403
                        ? LocService.Tf("HTTP {0}（下载凭证与当前登录的 Nexus 账号不一致，或链接已过期——请确认应用和网页登录的是同一个账号，然后回网页重新点一次 Mod Manager Download）", code)
                        : $"HTTP {code}（链接可能已过期，回网页重新点一次下载）");
                AppLog.Warn("Download", $"nxm 凭据解析收到 HTTP {code}，2s 后补试一次");
            }
            catch (Exception ex) when (attempt < 2 && ex is HttpRequestException or TaskCanceledException or IOException)
            {
                // 本方法没有外部 ct，这里的 TaskCanceledException 只能是 HttpClient 超时
                AppLog.Warn("Download", $"nxm 凭据解析抛 {ex.GetType().Name}（{ex.Message}），2s 后补试一次");
            }
            await Task.Delay(TimeSpan.FromSeconds(2));
        }
    }

    /// <summary>解析 download_link.json 响应：全部 CDN 候选都带回去（首选 + 镜像）。</summary>
    private static async Task<NexusDownloadResult> ParseDownloadLinksAsync(HttpResponseMessage res)
    {
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var urls = new List<string>();
        foreach (var server in doc.RootElement.EnumerateArray())
            if (server.TryGetProperty("URI", out var u) && u.GetString() is { Length: > 0 } uri
                && !urls.Contains(uri, StringComparer.Ordinal))
                urls.Add(uri);
        if (urls.Count == 0) return NexusDownloadResult.Fail(LocService.Tr("响应里没有下载地址"));
        // v1.3.13：同样把其余服务器带回去（nxm 一次性链接也有多个 CDN 节点）
        return NexusDownloadResult.Ok(urls[0], urls.Skip(1).ToList());
    }
}
