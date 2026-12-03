using System.IO;
using System.Text.Json;

namespace JuniGrid.Services;

/// <summary>
/// smapi.io 兼容性预查结果的<b>磁盘快照</b>。
///
/// <para>为什么要有它：兼容性判定（「维护存疑」那枚徽标、那个筛选的计数）以前只活在
/// 进程内的会话缓存里，冷启动必须先连上 smapi.io 才有数 —— 网慢就整列空着，
/// 断网就整列空着，用户看到的是「这功能没生效」。而它本来就是一份"社区清单说这个 mod
/// 在当前版本上有问题"的慢变事实，隔几小时再用完全成立。</para>
///
/// <para>所以每次预查成功就落一份盘：下次进页<b>同步读回来</b>（一个几十到几百 KB 的 JSON，
/// 一毫秒级），徽标与计数第一帧就在；网络那一轮照旧在后台跑，跑完覆盖并重新落盘。
/// 快照过期（默认 7 天）不再使用 —— 太旧的清单会把已经修好的 mod 继续标成「已失效」，
/// 那正是这个功能最招人烦的错法。</para>
/// </summary>
internal static class SmapiCompatSnapshot
{
    /// <summary>结构版本。字段一旦改名就抬它，老文件直接当不存在（快照可再生，不值得写迁移）。
    /// <para>2：加了替代版身份（<see cref="Entry.AltId"/> / <see cref="Entry.AltName"/> /
    /// <see cref="Entry.AltVer"/>）—— 冷启动首屏要能独立判出「你已经在跑社区接手版」，
    /// 不能只靠 summary 里那几个字，否则会先挂一次警告徽标、网络回来才变中性。</para></summary>
    private const int SchemaVersion = 2;

    /// <summary>过期天数。清单是按游戏版本给的，一次游戏大更新就会整体换血；7 天足够覆盖
    /// 「周末玩两把」的节奏，又不至于拿一个月前的判定指控今天这一版。</summary>
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    internal sealed class Entry
    {
        public string? Url { get; set; }
        public string? Status { get; set; }
        public string? Summary { get; set; }
        public string? MainVer { get; set; }
        /// <summary>上游点名的「替代版」在 N 网上的页号（0 = 没查到）。判据②③要它：
        /// 「那一页就是你自己」和「那一页当前版本==你装的」都靠页号说话。</summary>
        public int AltId { get; set; }
        /// <summary>那一页的名字（只用于展示，页号才是判据）。</summary>
        public string? AltName { get; set; }
        /// <summary>那一页**当前**的版本号。与 <see cref="AltId"/> 成对存 ——
        /// 只存一半会让判据②失效，徽标就会在冷启动时误挂出来。</summary>
        public string? AltVer { get; set; }
        /// <summary>这条判定取回的时刻（UTC）。</summary>
        public DateTime At { get; set; }
    }

    internal sealed class FileModel
    {
        public int Version { get; set; }
        public string? GameVersion { get; set; }
        public string? ApiVersion { get; set; }
        public DateTime SavedAt { get; set; }
        public Dictionary<string, Entry> Entries { get; set; } = new();
    }

    private static string FilePath => StoragePaths.InCache("smapi-compat.json");

    private static readonly object Gate = new();
    private static FileModel? _loaded;
    private static bool _loadTried;

    /// <summary>读快照（进程内只解析一次）。读不到、版本不符、内容为空一律当没有。</summary>
    public static FileModel Load()
    {
        lock (Gate)
        {
            if (_loadTried) return _loaded ?? new FileModel { Version = SchemaVersion };
            _loadTried = true;
            try
            {
                if (!File.Exists(FilePath)) return _loaded = new FileModel { Version = SchemaVersion };
                var data = JsonSerializer.Deserialize<FileModel>(File.ReadAllText(FilePath));
                if (data is null || data.Version != SchemaVersion || data.Entries.Count == 0)
                    return _loaded = new FileModel { Version = SchemaVersion };

                // 过期的整条丢掉；顺手把字典换成不区分大小写 —— 老文件里存的键大小写
                // 可能与 manifest 现在写的不完全一致，UID 比对不该被这个坑到。
                var cutoff = DateTime.UtcNow - MaxAge;
                var kept = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in data.Entries)
                    if (kv.Value is { At: var at } && at >= cutoff) kept[kv.Key] = kv.Value;
                data.Entries = kept;
                return _loaded = data;
            }
            catch (Exception ex)
            {
                AppLog.Warn("SmapiCompat", "读兼容性快照失败（当作没有）: " + ex.Message);
                return _loaded = new FileModel { Version = SchemaVersion };
            }
        }
    }

    /// <summary>给界面读的那一份：<b>整份拷贝</b>。
    /// <para>直接遍历 <see cref="Load"/> 返回的字典不行 —— 预查那一轮跑在别的线程上，
    /// 正往同一个字典里写，遍历中途会撞 "Collection was modified"。拷贝在锁里做，
    /// 一次几十到几百条，代价可以忽略。</para></summary>
    public static FileModel LoadForRead()
    {
        lock (Gate)
        {
            var m = Load();
            return new FileModel
            {
                Version = m.Version,
                GameVersion = m.GameVersion,
                ApiVersion = m.ApiVersion,
                SavedAt = m.SavedAt,
                Entries = new Dictionary<string, Entry>(m.Entries, StringComparer.OrdinalIgnoreCase),
            };
        }
    }

    /// <summary>把这一轮的判定并进快照并落盘。只覆盖传进来的键，别家的旧条目留着 ——
    /// 这一轮没查到的（比如某个 mod 被临时禁用）不该被顺手清掉。</summary>
    public static void Remember(
        IEnumerable<KeyValuePair<string, Entry>> items,
        string? gameVersion, string? apiVersion)
    {
        lock (Gate)
        {
            var model = _loaded ??= new FileModel { Version = SchemaVersion };
            var added = 0;
            foreach (var kv in items)
            {
                if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                model.Entries[kv.Key] = kv.Value;
                added++;
            }
            if (added == 0) return;
            model.Version = SchemaVersion;
            model.GameVersion = gameVersion;
            model.ApiVersion = apiVersion;
            model.SavedAt = DateTime.UtcNow;

            try
            {
                // 快照会把内存里的字典换成不区分大小写的版本，序列化时照原样写出即可。
                var json = JsonSerializer.Serialize(model);
                AtomicFile.WriteAllText(FilePath, json);
            }
            catch (Exception ex)
            {
                AppLog.Warn("SmapiCompat", "写兼容性快照失败: " + ex.Message);
            }
        }
    }
}
