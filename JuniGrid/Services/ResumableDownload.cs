using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace JuniGrid.Services;

/// <summary>
/// v1.07：统一的断点续传流式下载器。此前 Nexus / SMAPI 两条下载路径都是裸流式，
/// 中途掉连接（Nexus 免费 CDN 很常见）整个任务就失败或从 0 重下 —— 也就是
/// 「下载到 3% 左右突然跳回 0% 重新下载」的根源。现在中途失败自动带
/// Range: bytes=written- 续传，最多重试 MaxAttempts-1 次；服务器不支持
/// Range（返回 200 而非 206）时才真正从 0 开始。
/// 进度回报统一按 0.4s 节流（原先每个 80KB 块都回调一次，大文件会狂刷 UI 线程）。
/// </summary>
public static class ResumableDownload
{
    private const int MaxAttempts = 5;
    // v1.1.8：读流停滞看门狗。HttpClient.Timeout 在 ResponseHeadersRead 之后
    // 并不覆盖 body 流读取；半开 TCP 会让 ReadAsync 永久阻塞，进度永远停在
    // 最后一帧（实测界面卡在「91% · 3.1 M/s」假死）。45 秒收不到任何字节就
    // 掐断本连接，走已有的 Range 续传重试。
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(45);

    /// <summary>2026-11-29：等响应头的独立限时。停滞看门狗（StallTimeout）只覆盖
    /// “响应头到了之后”的 body 读取；连接/TLS/响应头这段此前只有 HttpClient.Timeout
    /// （下载客户端 30 分钟）兜底 —— 国内到 CDN 的连接黑洞（TCP 连上但永远不回话）
    /// 会在这段完全静默地挂死，任务中心的僵尸看门狗 60 秒就把任务判成
    /// 「任务已中断（超过 1 分钟没有任何进度）…请重新触发该操作」，重试还可能再撞。
    /// 45 秒掐断后转成 IOException 走既有的重试/镜像切换，每一步都有进度行。
    /// internal 可写仅供测试收缩（SegmentDownloader.Enabled 同款先例）。</summary>
    internal static TimeSpan HeaderTimeout { get; set; } = TimeSpan.FromSeconds(45);

    public static async Task RunAsync(HttpClient http, string url, string destPath,
        Action<string, double?, double?> report, CancellationToken ct = default,
        IEnumerable<string>? fallbackUrls = null)
    {
        // v1.08：镜像候选 —— 直连失败且尚未写入字节时立刻切换下一候选，
        // 不再在死链上耗尽全部重试（旧逻辑 4 次重试 ≈ 干等 80 秒才轮到镜像）。
        // 已有半截数据时优先在当前主机续传（候选主机字节一致，续传也随时可换）。
        var candidates = new List<string> { url };
        if (fallbackUrls is not null) candidates.AddRange(fallbackUrls);
        // 2026-11-29：只放 http/https 进引擎。其它 scheme（实锤是 nxm://：站点直取通道把
        // nmm=1 页面上的一次性凭据链接当直链递了进来）在 HttpClient 上必抛
        // NotSupportedException —— 那是协议错误，不是网络中断，却被下面的 catch 按
        // 可重试错误从 0 B 重试 5 次（用户反馈原文：「连接中断（不支持"nxm"方案），
        // 从 0 B 处续传」）。坏候选直接剔除；一条能用的都没有就立即判死，消息带原 scheme
        // 便于定位是从哪个通道漏进来的。
        candidates.RemoveAll(c => !IsHttpUrl(c));
        if (candidates.Count == 0)
        {
            var scheme = Uri.TryCreate(url, UriKind.Absolute, out var parsed) ? parsed.Scheme : "(无法解析)";
            throw new PermanentDownloadException($"下载地址不是 http/https 直链（scheme={scheme}），无法下载");
        }
        var candIndex = 0;

        long written = 0, totalBytes = 0;
        // v1.1.7：暂停后继续 —— 目标文件已有半截数据时从断点发起 Range 请求
        if (File.Exists(destPath))
        {
            var existing = new FileInfo(destPath).Length;
            if (existing > 0) written = existing;
        }
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, candidates[candIndex]);
                if (written > 0)
                    req.Headers.Range = new RangeHeaderValue(written, null);
                using var res = await SendWithHeaderTimeoutAsync(http, req, ct);
                // v1.1.7：本地已有完整文件时服务器回 416 —— 视为下载已完成，直接进入安装段
                if (res.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && written > 0)
                {
                    if (IsCompleteAfterRangeRejected(written, res.Content.Headers.ContentRange))
                    {
                        report($"已下载完成（{FormatBytes(written)}）", 100, 0);
                        return;
                    }

                    // A stale/oversized partial file is not a completed download. Restart from
                    // byte zero instead of handing a possibly corrupt archive to installation.
                    written = 0;
                    totalBytes = 0;
                    throw new RestartDownloadFromZeroException("服务器拒绝续传，但本地文件长度与远端文件不一致；从头重新下载");
                }
                // v1.1.2：4xx（除 408 请求超时 / 429 限流）是永久性错误 —— 404 链接失效、403 无权限，
                // 重试满 5 次只是白等 15 秒+，立即把失败交给任务中心
                if (!res.IsSuccessStatusCode && (int)res.StatusCode < 500
                    && (int)res.StatusCode != 408 && (int)res.StatusCode != 429)
                    throw new PermanentDownloadException($"HTTP {(int)res.StatusCode}（链接失效或无权限，已放弃重试）");
                res.EnsureSuccessStatusCode();

                // v1.6.2：镜像节点可能拿 200 状态回 HTML 错误页（实测 ghfast 偶发
                // "Invalid input."）—— 本应用下载的全是二进制资源，收到 text/html
                // 一律视为该候选失效，走重试逻辑立刻换下一个镜像
                var ctype = res.Content.Headers.ContentType?.MediaType ?? "";
                if (ctype.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"候选源返回的是网页而非文件（{ctype}）");

                // 206 = 续传成功接着写；200 = 服务器不给断点（或全新下载）→ 从头写
                if (written > 0 && res.StatusCode == HttpStatusCode.PartialContent
                    && !ResumeRangeMatches(written, res.StatusCode, res.Content.Headers.ContentRange))
                {
                    written = 0;
                    totalBytes = 0;
                    throw new RestartDownloadFromZeroException("服务器返回的续传区间与本地断点不一致；从头重新下载");
                }

                var resumed = written > 0 && res.StatusCode == HttpStatusCode.PartialContent;
                if (!resumed)
                {
                    written = 0;
                    totalBytes = res.Content.Headers.ContentLength ?? 0;
                }
                else if (res.Content.Headers.ContentRange?.Length is long len)
                {
                    totalBytes = len;
                }

                await using var src = await res.Content.ReadAsStreamAsync();
                await using var dst = new FileStream(destPath, resumed ? FileMode.Append : FileMode.Create,
                    FileAccess.Write, FileShare.None, 81920, useAsync: true);

                var buffer = new byte[81920];
                var lastReport = DateTime.UtcNow;
                var lastWritten = written;
                // 每次成功读到字节就重置；超时抛 OCE 且外层 ct 未取消 → 当作连接停滞
                using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                while (true)
                {
                    stallCts.CancelAfter(StallTimeout);
                    int read;
                    try
                    {
                        read = await src.ReadAsync(buffer, stallCts.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new IOException($"下载连接停滞（{StallTimeout.TotalSeconds:0} 秒无数据）");
                    }
                    if (read == 0) break;
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                    written += read;

                    // v1.08.2：节流必须包住 report 本身 —— 旧代码只对 speed 计算设了
                    // 1s 门限，report 仍然每 80KB 块回调一次，一个 12MB 安装包就是
                    // 150+ 次 InvokeAsync 刷爆 UI 线程（下载期间整个界面冻结的根源），
                    // 且每条都进任务日志，>200 条会把开头的备份/解压日志全顶出去。
                    var done = totalBytes > 0 && written >= totalBytes;
                    if (done || DateTime.UtcNow - lastReport > TimeSpan.FromSeconds(1.0))
                    {
                        var percent = totalBytes <= 0 ? 0.0 : Math.Min(100.0, written * 100.0 / totalBytes);
                        var speed = (written - lastWritten)
                                    / Math.Max((DateTime.UtcNow - lastReport).TotalSeconds, 0.001)
                                    / 1024.0 / 1024.0;
                        lastReport = DateTime.UtcNow;
                        lastWritten = written;
                        report($"正在下载… {FormatBytes(written)} / {FormatBytes(totalBytes)}", percent, speed);
                    }
                }
                // 流读到 0 不等于下完了：镜像提前关流时这里同样是 0，旧代码就此 return，
                // 把半截文件当成功交给上层（自更新那条路还会给它写 .done，下次点击直接拿
                // 一个残缺的 setup.exe 去启动）。长度已知就对一下，短了当中断处理。
                EnsureComplete(written, totalBytes);
                return;
            }
            catch (Exception ex) when (ex is RestartDownloadFromZeroException
                || (ex is not OperationCanceledException
                    && (candIndex < candidates.Count - 1
                        || (attempt < MaxAttempts && ex is not PermanentDownloadException))))
            {
                if (ex is RestartDownloadFromZeroException)
                {
                    report(ex.Message, 0, 0);
                    continue;
                }
                var pct = totalBytes > 0 ? Math.Min(99.0, written * 100.0 / totalBytes) : 0.0;
                if (candIndex < candidates.Count - 1)
                {
                    // 当前 CDN 失败就切下一个；已有字节时带着 Range 在新节点接着下。
                    // 4xx 也走这里（只要还有候选），避免某个坏节点让其它可用节点没机会。
                    candIndex++;
                    attempt = 0; // 每个候选源独立享有重试额度
                    report(written == 0
                        ? $"直连失败，切换镜像下载（{candIndex}/{candidates.Count - 1}）…"
                        : $"当前 CDN 中断，切换镜像并从 {FormatBytes(written)} 处续传…", pct, 0);
                    await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
                }
                else
                {
                    report($"连接中断（{ex.Message}），从 {FormatBytes(written)} 处续传（重试 {attempt}/{MaxAttempts - 1}）…", pct, 0);
                    await Task.Delay(TimeSpan.FromSeconds(attempt), ct);
                }
            }
        }
    }

    /// <summary>SendAsync + 响应头独立限时（见 HeaderTimeout 的说明）。
    /// 超时转成 IOException —— 既有 catch 把它当网络中断处理：报进度行并重试/换镜像。
    /// 外层 ct 被取消时原样抛 OCE，保持暂停/取消语义不变。</summary>
    private static async Task<HttpResponseMessage> SendWithHeaderTimeoutAsync(
        HttpClient http, HttpRequestMessage req, CancellationToken ct)
    {
        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerCts.CancelAfter(HeaderTimeout);
        try
        {
            return await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException($"连接无响应（{HeaderTimeout.TotalSeconds:0} 秒没等到响应头），换路重试");
        }
        // SendAsync 已完成，撤销限时：body 读取交给停滞看门狗，45 秒 timer 不再有意义
        finally { headerCts.CancelAfter(Timeout.InfiniteTimeSpan); }
    }

    /// <summary>流读到 EOF 之后必须过这一关才算"下完了"。
    /// 服务器/镜像提前关流时 <c>ReadAsync</c> 同样返回 0，只看 EOF 就会把半截文件当成功。
    /// 拿不到 Content-Length（<paramref name="totalBytes"/> 为 0）时无从判断，交给上层的
    /// 哈希校验兜底。</summary>
    internal static void EnsureComplete(long written, long totalBytes)
    {
        if (totalBytes > 0 && written < totalBytes)
            throw new IOException($"下载不完整（{written}/{totalBytes} 字节）");
    }

    internal static bool ResumeRangeMatches(long requestedOffset, HttpStatusCode status,
        ContentRangeHeaderValue? range)
        => requestedOffset >= 0 && status == HttpStatusCode.PartialContent
           && string.Equals(range?.Unit, "bytes", StringComparison.OrdinalIgnoreCase)
           && range?.From == requestedOffset;

    internal static bool IsCompleteAfterRangeRejected(long existingBytes, ContentRangeHeaderValue? range)
        => existingBytes > 0 && range?.Unit == "bytes" && range.Length == existingBytes;

    /// <summary>v1.1.2：4xx 等永久性下载错误 —— 重试没有意义，立即失败（由任务中心显示原因）</summary>
    public sealed class PermanentDownloadException(string message) : Exception(message);

    /// <summary>2026-11-29：下载引擎只接受 http/https（见 RunAsync 入口的 scheme 闸）。</summary>
    private static bool IsHttpUrl(string? u)
        => u is not null
           && (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
               || u.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

    private sealed class RestartDownloadFromZeroException(string message) : IOException(message);

    public static string FormatBytes(long bytes)
    {
        double value = bytes;
        string[] units = { "B", "KB", "MB", "GB" };
        int i = 0;
        while (value >= 1024 && i < units.Length - 1)
        {
            value /= 1024;
            i++;
        }
        return value.ToString(i == 0 ? "F0" : "F1") + " " + units[i];
    }
}
