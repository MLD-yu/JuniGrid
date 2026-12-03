namespace JuniGrid.Services;

/// <summary>语义化版本比较工具（自 Mods.razor / ModDetail.razor 的重复私有副本收敛而来）。</summary>
internal static class VersionUtil
{
    /// <summary>v0.71.8：语义化版本逐段数值比较。旧逻辑在 Version.TryParse 失败时退化成
    /// "字符串不等 = 有更新"——带预发布后缀（0.2.8-beta）、四段式（0.2.8.1）、
    /// 或空格/连字符差异都会让"同版本"被误判为可更新（Event Lookup 已是最新却
    /// 显示更新按钮就是这个根因）。现在剥离 v/V 前缀与 -beta 类后缀后逐段比数值，
    /// 段数不齐按 0 补齐；完全相等 → 不更新。</summary>
    public static bool IsNewer(string remote, string local)
    {
        var rp = Parts(remote); var lp = Parts(local);
        var len = Math.Max(rp.Length, lp.Length);
        for (var i = 0; i < len; i++)
        {
            var r = i < rp.Length ? rp[i] : 0;
            var l = i < lp.Length ? lp[i] : 0;
            if (r != l) return r > l;
        }
        return false;   // 数值完全相等 → 不是更新
    }

    /// <summary>两个写法是否是同一个版本号。N 网「文件版本」栏与 smapi.io 索引常是
    /// 同一版的两种写法（实测 mod 30482：文件写 "1.4"、索引写 "1.4.0"），
    /// 用字面相等判「已拥有这一版」就会漏。</summary>
    public static bool Same(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        if (string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        // 带预发布/构建后缀时退回字面比较：1.6.4 不得把 1.6.4-beta.2 吞成已装
        if (HasSuffix(a) || HasSuffix(b)) return false;
        var ap = Parts(a); var bp = Parts(b);
        var len = Math.Max(ap.Length, bp.Length);
        for (var i = 0; i < len; i++)
        {
            var x = i < ap.Length ? ap[i] : 0;
            var y = i < bp.Length ? bp[i] : 0;
            if (x != y) return false;
        }
        return len > 0;
    }

    private static bool HasSuffix(string v)
        => v.Trim().TrimStart('v', 'V').IndexOfAny(new[] { '-', '+', ' ' }) >= 0;

    /// <summary>v1.7.x：a 是否严格低于 b —— 给 manifest 的依赖 MinimumVersion 用。
    /// 与 <see cref="IsNewer"/> 的区别就在预发布标签上：SMAPI 按 SemVer 判依赖，
    /// <c>0.6.4-beta</c> 在它眼里<b>低于</c> <c>0.6.4</c>，而 IsNewer 把后缀整段剥掉，
    /// 那种场合会判成"够用"而跟着 SMAPI 一起沉默（这次 完美手册 被跳过就是沉默的另一种写法）。
    /// 任一侧读不出版本号一律返回 false：判不准就不指控，宁可漏报也不给一条假的「版本过旧」。</summary>
    public static bool IsOlderThan(string? a, string? b)
        => TrySplit(a, out var ap, out var apre) && TrySplit(b, out var bp, out var bpre)
           && Compare(ap, apre, bp, bpre) < 0;

    /// <summary>这个串读不读得出「核心数字段 + 预发布段」。读不出（四段式 <c>1.2.3.4</c>、
    /// 带中文说明的自由文本）时不要拿它当硬证据：逐字比较可能永不命中，据此拦下载等于
    /// 把"父包版本串写坏了"变成"这个依赖永远装不上"。</summary>
    public static bool IsParseable(string? v) => TrySplit(v, out _, out _);

    /// <summary>带预发布段（<c>0.6.4-beta.2</c>）。要求串是这种形态时只认逐字/同族，
    /// 不能按"版本更高就算"放宽 —— 预发布分支之间的先后不可比。</summary>
    public static bool HasPrerelease(string? v)
        => TrySplit(v, out _, out var pre) && pre.Length > 0;

    /// <summary>要求的版本串没被逐字命中时，判断这一页是不是「同一个分支的后继发行」：
    /// 核心数字段完全相同 + 预发布<b>首段</b>（分支标识）完全相同 + 版本不低于要求。
    /// <para>用途（实机 2026-12-03）：接手版把旧的 <c>0.6.4-unofficial-mushymato.0</c> 删了、
    /// 只剩 <c>.1</c>/<c>.2</c>，逐字相等于是落空 —— 而它们本来就满足 SMAPI 的 ≥ 约束。</para>
    /// <para><b>刻意做窄</b>，两条都不能松：
    /// 核心号必须相同 —— <c>1.0.4</c> 不能顶 <c>0.6.4</c>，父包自己的页面（完美手册 45150 停在 1.0.4）
    /// 也在候选池里，一松就会把用户指向父包页；分支首段必须相同 —— 别的 fork 的不同分支不认。</para>
    /// <para>要求是正式版（无预发布段）时不走这条：那种情况 <see cref="Same"/> 与
    /// <see cref="IsOlderThan"/> 已覆盖语义，放宽只会引入"页面版本栏随便填"的风险。</para></summary>
    public static bool SameFamilyAtLeast(string? candidate, string? required)
    {
        if (!TrySplit(candidate, out var cc, out var cp)) return false;
        if (!TrySplit(required, out var rc, out var rp)) return false;
        if (rp.Length == 0 || cp.Length == 0) return false;
        if (cc.Length != rc.Length) return false;
        for (var i = 0; i < rc.Length; i++)
            if (cc[i] != rc[i]) return false;
        if (!string.Equals(cp[0], rp[0], StringComparison.OrdinalIgnoreCase)) return false;
        return Compare(cc, cp, rc, rp) >= 0;
    }

    /// <summary>拆成「核心数字段」+「预发布段」。构建元数据（+ 之后）不参与比较。</summary>
    private static bool TrySplit(string? v, out int[] core, out string[] pre)
    {
        core = Array.Empty<int>(); pre = Array.Empty<string>();
        if (string.IsNullOrWhiteSpace(v)) return false;
        var s = v.Trim();
        var plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];
        var dash = s.IndexOf('-');
        var preRaw = dash > 0 ? s[(dash + 1)..] : "";
        if (dash > 0) s = s[..dash];
        var segs = s.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (segs.Length is 0 or > 3) return false;
        var nums = new int[segs.Length];
        for (var i = 0; i < segs.Length; i++)
            if (!int.TryParse(segs[i], out nums[i])) return false;
        core = nums;
        pre = preRaw.Length == 0 ? Array.Empty<string>() : preRaw.Split('.');
        return true;
    }

    private static int Compare(int[] ac, string[] ap, int[] bc, string[] bp)
    {
        for (var i = 0; i < Math.Max(ac.Length, bc.Length); i++)
        {
            var x = i < ac.Length ? ac[i] : 0;
            var y = i < bc.Length ? bc[i] : 0;
            if (x != y) return x.CompareTo(y);
        }
        if (ap.Length == 0) return bp.Length == 0 ? 0 : 1;      // 同号：正式版 > 预发布版
        if (bp.Length == 0) return -1;
        for (var i = 0; i < Math.Min(ap.Length, bp.Length); i++)
        {
            var an = int.TryParse(ap[i], out var na);
            var bn = int.TryParse(bp[i], out var nb);
            if (an && bn) { var c = na.CompareTo(nb); if (c != 0) return c; }
            else if (an) return -1;                              // 数字段 < 字母段
            else if (bn) return 1;
            else { var c = string.CompareOrdinal(ap[i], bp[i]); if (c != 0) return c; }
        }
        return ap.Length.CompareTo(bp.Length);                   // 前缀全等：段少的更低
    }

    private static int[] Parts(string v)
    {
        var s = v.Trim().TrimStart('v', 'V');
        var dash = s.IndexOfAny(new[] { '-', '+', ' ' });   // 剥离预发布/构建元数据
        if (dash >= 0) s = s[..dash];
        var segs = s.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var nums = new int[segs.Length];
        for (var i = 0; i < segs.Length; i++)
        {
            var digits = new string(segs[i].TakeWhile(char.IsDigit).ToArray());
            nums[i] = int.TryParse(digits, out var n) ? n : 0;
        }
        return nums;
    }
}
