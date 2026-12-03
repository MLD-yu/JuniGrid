using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using JuniGrid.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;

namespace JuniGrid;

public partial class App : Application
{
    private static readonly string LogPath = Path.Combine(StoragePaths.AppDataDir, "crash.log");

    // ---- 单实例 + nxm:// 转发 ----
    // 用户在 Nexus 网页点「Mod Manager Download」时，Windows 会用
    // nxm:// 链接拉起 JuniGrid.exe。如果已有实例在跑，第二实例通过
    // 命名管道把链接递给主实例，然后自己退出。
    private const string MutexName = "JuniGrid.SingleInstance";
    private const string PipeName = "JuniGrid.NxmPipe";
    /// <summary>二次启动经管道发给主实例的激活指令。</summary>
    private const string ActivateCommand = "jg:activate";
    private static Mutex? _mutex;

    /// <summary>DI container, set by MainWindow right after BuildServiceProvider.</summary>
    public static IServiceProvider? Services { get; set; }

    /// <summary>An nxm:// link that arrived before the DI container was ready.</summary>
    public static string? PendingNxmLink { get; set; }

    private static bool _uninstallMode;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 卸载后的收尾模式（JuniGrid.exe --purge-install-dir <dir>）：
        // 卸载向导退出前拉起一个自己的极短实例，只做「删两个 exe + 删空目录 + 退出」。
        // 必须在一切之前分流 —— 不进 WPF 消息循环、不建 DI、不碰单实例闸。
        // 为什么不是 cmd.exe 自删、也不是 MoveFileEx：见 UninstallWindow.ScheduleSelfDelete 的注释。
        if (TryRunPurgeInstallDir(e.Args))
        {
            Shutdown();
            return;
        }

        // 从带 HTTP(S)_PROXY 的终端（WorkBuddy / CI / 开发脚本）里被拉起来时，那些变量会被继承，
        // 而 .NET 的 DefaultProxy 是「环境变量优先于系统代理」。父进程一关，端口就死了 ——
        // 全进程每个 HttpClient 都报「目标计算机积极拒绝 (127.0.0.1:xxxxx)」，界面却是好的，
        // 极容易被误判成「N 网挂了」。必须在这里清，因为 DefaultProxy 只解析一次并缓存，
        // 晚于第一个 HttpClient 就没救了。
        try
        {
            AppLog.Info("Proxy", ProxyEnvironmentGuard.Sanitize());
        }
        catch (Exception ex)
        {
            AppLog.Warn("Proxy", "环境代理解析失败（忽略，按原样继续）: " + ex.Message);
        }

        // 卸载模式（JuniGrid.exe --uninstall 或安装目录里的独立 Uninstall.exe）：
        // 跳过单实例/管道/splash，只显示卸载向导。
        // 必须在 mutex 之前分流——主实例在跑时控制面板也要能拉起卸载器。
        var exeName = Path.GetFileName(Environment.ProcessPath) ?? "";
        _uninstallMode = e.Args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase))
                         || exeName.Equals("Uninstall.exe", StringComparison.OrdinalIgnoreCase);
        if (_uninstallMode)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            base.OnStartup(e);
            return;
        }

        // v1.3.51 诊断：托管解压库（SharpCompress）能不能加载。
        // 安装第 2 步会去体检下载缓存（ModService.ArchiveLooksComplete），那个方法里 rar/7z
        // 分支引用着 SharpCompress 的类型 —— JIT 它的时候就得加载程序集，所以一旦缺库，
        // 玩家看到的是「正在获取文件信息…」这一步直接失败：「无法加载文件或汇编 SharpCompress」。
        // 这里开机先摸一次：成功记版本与路径，失败连完整异常一起落盘，别再靠猜。
        try
        {
            var archAsm = typeof(SharpCompress.Archives.Zip.ZipArchive).Assembly;
            AppLog.Info("Startup", $"[解压库] SharpCompress 就绪：{archAsm.FullName} @ {archAsm.Location}");
        }
        catch (Exception ex)
        {
            AppLog.Error("Startup", "[解压库] SharpCompress 载入失败: " + ex);
        }

        var nxmArg = e.Args.FirstOrDefault(
            a => a.StartsWith("nxm://", StringComparison.OrdinalIgnoreCase));

        _mutex = new Mutex(true, MutexName, out var createdNew);
        if (!createdNew)
        {
            if (nxmArg is not null)
            {
                try
                {
                    using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
                    client.Connect(2000);
                    using var w = new StreamWriter(client) { AutoFlush = true };
                    w.WriteLine(nxmArg);
                }
                catch { /* main instance unreachable — just exit */ }
                Shutdown();
                return;
            }

            // 不带 nxm 链接的二次启动 = 用户又点了一次快捷方式。标准做法是把
            // 已有实例的窗口激活置前（任务栏高亮、可立即操作），本实例直接退出。
            // 只有联系不上主实例（如升级装完后旧实例占锁、管道无响应）才走旧的
            // 「结束其它实例后接管」兜底，避免「点了没反应、开出来的还是旧版」。
            if (TryActivateExistingInstance())
            {
                Shutdown();
                return;
            }
            if (!TryTakeOverSingleInstance())
            {
                Shutdown();
                return;
            }
        }

        // Catch EVERYTHING — UI thread, background threads, unobserved tasks.
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        StartPipeServer();
        // 活下来的那个实例负责处理 nxm:// 注册项：「一键安装」开着就从 Vortex/NMM 手里抢过来，
        // 关了才只在「没人能接」时修回自己（见方法注释）
        EnsureNxmHandlerPointsAtSelf(ReadOneClickInstallFlag());
        PendingNxmLink = nxmArg;

        // 崩溃留下的 .tmp 只有 AtomicFile 认得自己的命名格式（判据见 SweepStale）。
        // 放在单实例分流之后 = 同一时刻最多一个进程在扫；年龄闸门再挡一道"另一个实例正在写"。
        try
        {
            var swept = AtomicFile.SweepStale(new[] { StoragePaths.AppDataDir, ConfigService.ConfigDir });
            if (swept > 0) AppLog.Warn("Storage", $"[启动清理] 丢掉 {swept} 个残留临时文件");
        }
        catch (Exception ex) { AppLog.Warn("Storage", "[启动清理] 失败：" + ex.Message); }

        base.OnStartup(e);
    }

    /// <summary>OnStartup 早于 DI，读不了 ConfigService.Current，这里只瞄一眼配置文件里的「强调色」。
    /// 读不到按默认蓝处理。浅色变体做初值（深色变体由 GetPageAccentAsync 在展开前校准）。
    /// 值表与 base.css 的 :root[data-accent="*"] 保持一致。</summary>
    private static string EarlyAccentHex()
    {
        try
        {
            var p = ConfigService.ConfigFilePath;
            if (File.Exists(p))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(p));
                if (doc.RootElement.TryGetProperty("accent", out var v)
                    && v.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    return v.GetString() switch
                    {
                        "forest" => "#2f9e5c",
                        "mint" => "#12a0a0",
                        "honey" => "#e0a512",
                        "parchment" => "#b07b45",
                        "sky" => "#2f80d8",
                        "rose" => "#dd4a72",
                        "violet" => "#7c3aed",
                        "system" => GetSystemAccentHex() ?? "#7AA2FF",
                        _ => "#7AA2FF",
                    };
                }
            }
        }
        catch { }
        return "#7AA2FF";
    }

    /// <summary>读不到按该属性的默认值 true 处理 —— 配置文件缺失＝首启，损坏时 ConfigService 也会回落到同一默认。</summary>
    private static bool ReadOneClickInstallFlag()
    {
        try
        {
            var p = ConfigService.ConfigFilePath;
            if (!File.Exists(p)) return true;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(p));
            return !doc.RootElement.TryGetProperty("enableOneClickInstall", out var v)
                   || v.ValueKind != System.Text.Json.JsonValueKind.False;
        }
        catch { return true; }
    }

    /// <summary>设置页开关调用：立刻把 nxm:// 注册项指向当前实例。</summary>
    public static void ClaimNxmHandlerNow() => EnsureNxmHandlerPointsAtSelf(true);

    /// <summary>2026-11-30：下载流程把用户交给系统浏览器前调用 —— 「一键安装」开着就重新把
    /// nxm:// 处理器指向当前实例。处理器是「谁最后启动谁接管」：本应用启动之后用户再开过
    /// 别的管理器（Vortex / NMM / XDyno），浏览器里点「Mod Manager Download」就会拉起别人，
    /// 本任务干等到超时。指回自己，浏览器里的点击才会回流到本进程。</summary>
    public static void ClaimNxmHandlerIfEnabled()
    {
        if (ReadOneClickInstallFlag()) EnsureNxmHandlerPointsAtSelf(true);
    }

    // 抢注前那条命令的原值（Vortex / NMM 写下的）存在我们自己的键下：
    // nxm 那棵树是我们建的、释放时要动它，不能把要还原的东西寄存在会被动掉的地方。
    private const string NxmBackupKey = @"Software\JuniGrid";
    private const string NxmBackupValue = "NxmDisplacedCommand";
    private const string NxmRootKey = @"Software\Classes\nxm";
    private const string NxmCmdKey = NxmRootKey + @"\shell\open\command";

    /// <summary>从注册表那条命令里取出 exe 路径（值形如 "C:\...\Vortex.exe" "%1"）。</summary>
    private static string? ExeOf(string? cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return null;
        var m = Regex.Match(cmd, "\"?(.+?\\.exe)\"?", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : cmd;
    }

    /// <summary>抢注 nxm 前问一句：这条"上一个处理器"的值值不值得记进备份（关开关时照它交还）。
    /// 不记的三种：没有值、指向已经不存在的 exe、以及<b>另一份 JuniGrid 自己</b>。
    /// 最后一种是关键 —— 自己人一旦进了备份，"关闭开关"就只是把链接从一份 JuniGrid 交给
    /// 另一份，用户等于关不掉；那份再被删掉，交还目标就成了死路径，谁都收不到下载。
    /// 所以备份里只允许留下真正的下家（Vortex / NMM），它不会被后来的副本冲掉。</summary>
    private static bool IsOurHandlerExe(string? exe) =>
        !string.IsNullOrEmpty(exe)
        && Path.GetFileName(exe).Equals("JuniGrid.exe", StringComparison.OrdinalIgnoreCase);

    internal static bool ShouldRecordNxmBackup(string? currentCmd)
    {
        if (string.IsNullOrWhiteSpace(currentCmd)) return false;
        var exe = ExeOf(currentCmd);
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return false;
        return !IsOurHandlerExe(exe);
    }

    /// <summary>设置页开关关闭时调用：把我们压掉的那条原命令交还给上一个管理器。
    /// 只删键是不够的 —— 删掉的正是别家写进去的那个值，删完谁都没有；对方会不会自己再写回来
    /// 取决于它自己的时机，我们控制不了。抢注时已把原值备份，所以这里能确定性地还原。
    /// 没有备份（或备份里的 exe 已不存在）才退回删除。
    /// <para><paramref name="ownExe"/>：哪一份 exe 算"我们自己"。默认是当前进程；
    /// 卸载向导要传<b>安装目录里的 JuniGrid.exe</b> —— 那时当前进程叫 Uninstall.exe，
    /// 拿它去比永远对不上，nxm 登记就会被当成"别人的"而原样留着（卸载后变成死路径）。</para></summary>
    public static void ReleaseNxmHandler(string? ownExe = null)
    {
        var mine = string.IsNullOrEmpty(ownExe) ? Environment.ProcessPath : ownExe;
        try
        {
            string? saved = null;
            using (var k = Registry.CurrentUser.OpenSubKey(NxmBackupKey))
                saved = k?.GetValue(NxmBackupValue) as string;
            var back = ExeOf(saved);

            // 备份里如果是我们自己人（修复之前留下的旧值），也不能交还 —— 那等于"关了开关，
            // 链接还是进 JuniGrid"。这种备份视同没有，走下面"清掉我们自己的登记"那条。
            if (back is { Length: > 0 } && File.Exists(back) && !IsOurHandlerExe(back))
            {
                // 原样写回，一个字都不能改：这条值本身就是完整命令行（自带引号和参数）。
                // 早先这里误传给 WriteSelf，于是整条又被包一层引号、再追加一个 "%1"，
                // 变成 ""E:\...\Vortex.exe" "%1"" "%1" —— Vortex 解析不出 -d，只置顶不下载。
                WriteNxmCommand(saved!);
                try
                {
                    using var k = Registry.CurrentUser.OpenSubKey(NxmBackupKey, true);
                    if (k?.GetValue(NxmBackupValue) is not null) k.DeleteValue(NxmBackupValue);
                }
                catch { }
                AppLog.Info("Startup", "nxm:// 处理器已交还原管理器: " + back);
                return;
            }

            // 没有可交还的备份时，也只有「这条登记确实是我们自己的（或我们留下的残骸）」才删。
            // 别的管理器后来自己登记回来了，删树等于把人家整棵 nxm 键端掉（连 URL Protocol 一起没），
            // 症状就是"关了开关反而谁都收不到下载"。
            string? cur = null;
            using (var k = Registry.CurrentUser.OpenSubKey(NxmCmdKey))
                cur = k?.GetValue(null) as string;
            var holder = ExeOf(cur);
            var isOurs = holder is { Length: > 0 }
                && string.Equals(holder, mine, StringComparison.OrdinalIgnoreCase);
            var isOurGhost = holder is { Length: > 0 } && !File.Exists(holder)
                && string.Equals(Path.GetFileName(holder), "JuniGrid.exe", StringComparison.OrdinalIgnoreCase);
            if (!isOurs && !isOurGhost)
            {
                AppLog.Info("Startup", "nxm:// 登记已不属于我们（" + (holder ?? "空") + "），交还时不动它");
                return;
            }

            if (Registry.CurrentUser.OpenSubKey(NxmRootKey) is not null)
                Registry.CurrentUser.DeleteSubKeyTree(NxmRootKey);
            AppLog.Info("Startup", back is { Length: > 0 }
                ? $"已删除 nxm:// 处理器（备份里的 {back} 已不存在，交还无意义）"
                : "已删除 nxm:// 处理器（我们没抢过别人，没有可交还的对象）");
        }
        catch (Exception ex)
        {
            AppLog.Warn("Startup", "释放 nxm:// 处理器失败: " + ex.Message);
        }
    }

    private static void WriteSelf(string exe) => WriteNxmCommand($"\"{exe}\" \"%1\"");

    /// <summary>补上 URL Protocol 这个空值 —— Windows 认不认 nxm:// 是协议，看的是它，
    /// 不是 command 键。缺了的症状：点网页上的「下载」按钮，浏览器什么都不做。
    /// 只在缺失时写。</summary>
    private static void EnsureUrlProtocolMarker()
    {
        try
        {
            using var root = Registry.CurrentUser.CreateSubKey(NxmRootKey);
            if (root is null || root.GetValue("URL Protocol") is not null) return;
            root.SetValue(null, "URL:nxm");
            root.SetValue("URL Protocol", "");
            AppLog.Info("Startup", "nxm:// 缺 URL Protocol 标记（点下载会毫无反应），已补上");
        }
        catch (Exception ex) { AppLog.Warn("Startup", "补 URL Protocol 失败: " + ex.Message); }
    }

    /// <summary>写 nxm 处理器。参数是**整条命令行**，原样落盘不再加工 ——
    /// 交还别的管理器时必须走这里，不能走 WriteSelf（那条会给参数再套一层引号并追加 "%1"）。</summary>
    private static void WriteNxmCommand(string commandLine)
    {
        using (var root = Registry.CurrentUser.CreateSubKey(NxmRootKey))
        {
            root?.SetValue(null, "URL:nxm");
            root?.SetValue("URL Protocol", "");
        }
        using var cmd = Registry.CurrentUser.CreateSubKey(NxmCmdKey);
        cmd?.SetValue(null, commandLine);
    }

    /// <summary>nxm:// 处理器自检（HKCU，不需要管理员）。
    /// 开（=「一键安装」开着）：无条件抢过来，但先把压掉的那条原命令备份下来，好在关闭时交还。
    /// 关：退出竞争，一律不写自己 —— 唯一例外是这条注册是我们自己留下的死路径（旧版本把命令写进了
    /// 仓库 bin\Debug，那份 exe 一删点「Mod Manager Download」就静默失败，看起来像"我们不接下载"），
    /// 这种残局要收拾。注意"键不存在"不算残局：那正是我们把位置让出去了。</summary>
    private static void EnsureNxmHandlerPointsAtSelf(bool claim)
    {
        try
        {
            var exe = Environment.ProcessPath ?? "";
            if (exe.Length == 0 || !File.Exists(exe)) return;
            string? cur;
            using (var rk = Registry.CurrentUser.OpenSubKey(NxmCmdKey))
                cur = rk?.GetValue(null) as string;
            var path = ExeOf(cur);

            // 已经指着自己 ⇒ 两种模式都不用动，也不能动（动了会把备份覆盖成我们自己）。
            // 但"命令在、URL Protocol 缺"这种半残状态必须补 —— 那个空值才是 Windows 把 nxm://
            // 当成协议交给浏览器的凭据，缺了的症状是点「下载」按钮毫无反应（2026-09-30 实测）。
            if (path is not null && path.Equals(exe, StringComparison.OrdinalIgnoreCase))
            {
                EnsureUrlProtocolMarker();
                return;
            }

            if (!claim)
            {
                var oursDead = path is { Length: > 0 }
                               && !File.Exists(path)
                               && Path.GetFileName(path).Equals("JuniGrid.exe", StringComparison.OrdinalIgnoreCase);
                if (!oursDead) return;
            }

            // 只有确实压掉了一个【还能用的、而且不是我们自己另一份】的管理器才记备份。
            // 自己人不能当"上一个管理器"：机器上留着两份 JuniGrid 时，每次启动都会把备份
            // 顶成另一份自己，于是用户关掉开关只是把链接从一份 JuniGrid 交给另一份（等于关不掉），
            // 那份再被删掉的话交还目标成了死路径 —— 谁都收不到下载。2026-10-03 实测：
            // 备份值 = "C:\Users\...\Programs\JuniGrid\JuniGrid.exe" "%1"，Vortex 的名字早就没了。
            if (ShouldRecordNxmBackup(cur))
                try
                {
                    using var bk = Registry.CurrentUser.CreateSubKey(NxmBackupKey);
                    bk?.SetValue(NxmBackupValue, cur);
                }
                catch { }

            WriteSelf(exe);
            // 记原值必须记整条命令，不能记剥掉参数后的 exe 路径：
            // Vortex 登记的是 "<exe>" -d "%1"，少了 -d 它 commander 解析不出 --download，
            // 就只会把窗口置顶然后直接 return（表现为"弹到前台但不下载"）。
            AppLog.Info("Startup",
                $"nxm:// 处理器已{(claim ? "接管" : "修回")}当前实例: {exe}" +
                (string.IsNullOrEmpty(cur) ? "" : "（原: " + cur + "）"));
        }
        catch (Exception ex)
        {
            AppLog.Warn("Startup", "nxm:// 处理器自检失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 卸载收尾模式：<c>JuniGrid.exe --purge-install-dir &lt;dir&gt;</c>。
    /// 卸载向导在窗口关闭时拉起它，本进程退出后由它收拾目录里剩下的两个 exe。
    ///
    /// <para><b>能力边界（与旧 cmd 自删等价的部分）</b>：只删
    /// <c>JuniGrid.exe</c> / <c>Uninstall.exe</c> 两个固定文件名，然后<b>只在目录已空时</b>
    /// 删目录 —— 目录里只要还剩一个认不清的文件就原样留着。绝不整树删：
    /// 缓存目录现在可以合法地住在安装目录里（换目录安装要搬的就是它），
    /// 整树删等于把 886 MB 版本缓存和登录态一起端走。</para>
    ///
    /// <para><b>为什么需要重试</b>：父进程（卸载向导）刚退出时，WebView2 子进程可能还
    /// 攥着 exe 的文件锁，删除会失败。旧实现靠 <c>ping -n</c> 当 sleep 硬等 3/4/8 秒；
    /// 这里改成「每 250ms 试一次，最多 20 秒」。</para>
    ///
    /// <para>返回值只影响本进程要不要继续走正常启动流程：true = 这是收尾实例，做完就退。</para>
    /// <para>internal 是给白盒测试舱的（InternalsVisibleTo 已开）：四场景实测过但没钉进测试，
    /// 钉上才算防线。</para>
    /// </summary>
    internal static bool TryRunPurgeInstallDir(string[] args)
    {
        var i = Array.FindIndex(args, a => a.Equals("--purge-install-dir", StringComparison.OrdinalIgnoreCase));
        if (i < 0) return false;
        if (i + 1 >= args.Length) return true;   // 参数缺失：什么都不做，直接退

        var dir = args[i + 1];
        try
        {
            if (!Directory.Exists(dir)) return true;

            var targets = new[] { "JuniGrid.exe", "Uninstall.exe" }
                .Select(n => Path.Combine(dir, n))
                .Where(File.Exists)
                .ToList();

            var deadline = Environment.TickCount64 + 20_000;
            while (targets.Count > 0 && Environment.TickCount64 < deadline)
            {
                targets.RemoveAll(p =>
                {
                    try { File.Delete(p); return !File.Exists(p); }
                    catch { return false; }
                });
                if (targets.Count == 0) break;
                Thread.Sleep(250);
            }

            // 目录必须真的空了才删 —— 不带递归，留着用户的东西。
            if (targets.Count == 0)
            {
                try
                {
                    if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                        Directory.Delete(dir);
                }
                catch { }
            }
        }
        catch { /* 收尾失败不影响用户：目录留着，下次装同一位置会被覆盖 */ }

        return true;
    }

    /// <summary>单实例锁被占时（无 nxm 转发场景）：结束其它 JuniGrid 实例并等锁释放。
    /// 注意只按进程名 "JuniGrid" 匹配 —— 安装器是 JuniGridSetup、卸载向导是
    /// Uninstall.exe，进程名都不同，不会误伤。返回 false = 5 秒内仍拿不到锁
    /// （如旧实例提权运行无法终止），调用方放弃启动。</summary>
    private static bool TryTakeOverSingleInstance()
    {
        try
        {
            var self = Environment.ProcessId;
            foreach (var p in Process.GetProcessesByName("JuniGrid"))
            {
                if (p.Id == self) { p.Dispose(); continue; }
                try { p.Kill(entireProcessTree: true); } catch { }
                p.Dispose();
            }
        }
        catch { }

        // 持有者被杀后锁被废弃，WaitOne 抛 AbandonedMutexException 时其实已拿到所有权
        for (var i = 0; i < 20; i++)
        {
            try
            {
                if (_mutex!.WaitOne(TimeSpan.FromMilliseconds(250))) return true;
            }
            catch (AbandonedMutexException)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// v1.1.8：用安装包自带的 WebView2 Evergreen 引导补装运行时。
    /// 返回 true = 引导已跑完且退出码成功（0 / 已装更高版本）。
    /// </summary>
    private static bool TryInstallBundledWebView2()
    {
        try
        {
            var setup = Path.Combine(AppContext.BaseDirectory, "tools", "WebView2", "MicrosoftEdgeWebView2Setup.exe");
            if (!File.Exists(setup)) return false;
            LogInfo("正在用内置引导安装 WebView2 运行时…");
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = setup,
                // /silent /install：静默装 Evergreen（约 1–2 分钟，按网络情况）
                Arguments = "/silent /install",
                UseShellExecute = true,
            });
            if (p is null) return false;
            if (!p.WaitForExit(5 * 60 * 1000)) return false;
            return p.ExitCode is 0 or 3010 or 1638;
        }
        catch (Exception ex)
        {
            LogInfo("WebView2 内置引导失败: " + ex.Message);
            return false;
        }
    }

    /// <summary>Startup 事件占位 —— 真正的 splash → main 编排放在这里。</summary>
    private void OnAppStartup(object sender, StartupEventArgs e)
    {
        // v1.1.2：WebView2 运行时前置检测 —— 正常 Win10/11 预装，但 Windows 沙盒、
        // LTSC/精简系统可能没有。缺失时裸异常是一屏英文堆栈（界面永远出不来）。
        // v1.1.8：安装包自带 tools\WebView2\MicrosoftEdgeWebView2Setup.exe，缺运行时
        // 自动补装（新机免手动装依赖）；引导也不在时才退回提示用户去官网装。
        try
        {
            _ = Microsoft.Web.WebView2.Core.CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
        catch (Exception ex)
        {
            LogInfo("WebView2 运行时缺失: " + ex.Message);
            if (TryInstallBundledWebView2())
            {
                // 引导装完后本进程的浏览器环境句柄已失效，提示用户重启（或直接拉起自己）
                LogInfo("WebView2 运行库已通过内置引导安装完成");
                var relaunch = System.Windows.MessageBox.Show(
                    "缺少的 Microsoft WebView2 运行时已安装完成。\n\n是否立即重新启动 JuniGrid？",
                    "JuniGrid",
                    System.Windows.MessageBoxButton.YesNo,
                    System.Windows.MessageBoxImage.Information);
                if (relaunch == System.Windows.MessageBoxResult.Yes)
                {
                    try
                    {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = Environment.ProcessPath ?? "JuniGrid.exe",
                            UseShellExecute = true,
                        });
                    }
                    catch { }
                }
                Shutdown();
                return;
            }
            System.Windows.MessageBox.Show(
                "检测到系统缺少 Microsoft WebView2 运行时，JuniGrid 的界面依赖它。\n\n" +
                "请下载并安装一次（装完重新启动本程序）：\n" +
                "https://go.microsoft.com/fwlink/p/?LinkId=2124703\n\n" +
                "提示：Windows 沙盒是一次性系统，每次新开沙盒都需要重新安装。\n" +
                $"技术信息：{ex.Message}",
                "JuniGrid 无法启动：缺少 WebView2 运行时",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            Shutdown();
            return;
        }

        if (_uninstallMode)
        {
            new UninstallWindow().Show();
            return;
        }

        // 1) 先弹启动窗口：居中 logo 坐在主题色圆角块上，进场约 0.47s 后触发 IntroCompleted，之后原地呼吸等主窗
        var splash = new SplashWindow();
        splash.SetAccentColor(EarlyAccentHex());   // 静止期圆的颜色（展开前还会用页面真实 --jg-accent 校准一次）
        splash.Show();

        // 2) 后台构造 MainWindow（屏外挂载；现身位置由 MainWindow 按所在显示器居中）
        MainWindow? main = null;
        bool uiReady = false;
        bool introDone = false;
        bool revealed = false;
        bool snapshotTried = false;   // 截图只尝试一次（成功失败都算）
        bool snapshotBusy = false;    // 截图进行中：看门狗轮询别在此期间抢跑进展开分支
        bool forced = false;          // 6s 看门狗：不等了，直接现身

        // v1.3.9：揭幕 = Pokopia modal 式「主题色块展开成整个界面」，全程只有一个视觉主体，不旋转。
        // 顺序（与旧版完全不同，别改回去）：
        //   ① splash：居中 logo 按钮进场（≈0.47s）→ IntroCompleted → 原地呼吸等主窗；
        //   ② 主窗创建后立即把 splash（透明分层窗口）扩成主窗矩形（AttachTo，看不出变化）；
        //   ③ 页面 ui-ready（已在屏外解除 jg-booting）→ 等 350ms 让首帧画完 → CapturePreview
        //      给真实视口截一张图交给 splash；
        //   ④ splash.PlayExpand：logo 150ms 淡出，主题色块从 104px 长到整窗（圆角 52→16），
        //      截图从 76px 同步长大并淡入（内缩的 14px 边框收敛到 0）；0.56s 完成 →
        //      RevealMain：真正的主窗现身、splash 立即关闭。
        //      截图与真窗像素一致，切换不可见；卡片之外始终是桌面（透明），没有空窗口。
        // 为什么在 WPF 层做：主窗是 WebView2 子 HWND（DirectComposition 直写屏幕），做不了
        // 透明，所以「卡片之外是桌面」只能在透明的 splash 窗口里实现；展开的是界面截图。
        // 兑底：截图失败（WebView 未就绪 / 屏外不出帧）→ 无动画直接揭幕；6s 看门狗强制现身。
        void RevealMain()
        {
            if (revealed) return;
            revealed = true;
            LogInfo("RevealMain: 显示主窗口（揭幕 = 从 logo 展开）");
            // v1.1.5：启动默认【窗口化】—— 现身即窗口化居中，不再强制最大化。
            // 最大化交给用户自己点标题栏按钮。
            // v1.1.8：居中交给 MainWindow.RevealAtStartupPosition —— 它用与
            // OnSourceInitialized 尺寸计算同一块显示器、同一套 DPI 换算得出的坐标现身，
            // 尺寸与位置永远同屏匹配。
            var m = main!;
            m.RevealAtStartupPosition();
            // v1.2.11：ShowActivated=false 只是「屏外挂载时别抢焦点」的手段，现身之后
            // 它已经没有意义，恢复默认 —— 否则以后任何 Hide/Show 又会静默挂到后台。
            m.ShowActivated = true;
            // 不能再用裸 Activate()：见 ForceForeground 的注释（前台锁）。
            ForceForeground(m);
            // 兜底一次：系统偶尔会把刚拿到的前台顶掉。用 ApplicationIdle 让这一轮
            // 排在本帧的布局/渲染之后 —— 那时"顶掉"已经发生过。
            m.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (m.IsActive) return;
                var h = new System.Windows.Interop.WindowInteropHelper(m).Handle;
                if (h != IntPtr.Zero && GetForegroundWindow() == h) return;
                LogInfo("RevealMain: 前台被顶掉，补一次置前");
                ForceForeground(m);
            }), DispatcherPriority.ApplicationIdle);

            // 展开完成后 splash 自己关闭（CloseNow，由 PlayExpand 的调用方安排）：
            // 下方就是像素一致的真界面，不需要淡出。
        }

        /// <summary>
        /// 现身 + 交接：先显示真窗，再让 splash 多留一会儿才关。
        /// <para>为什么不能立刻关：主窗是挂在屏外 (-32000) 创建的，现身那一刻才挪进屏内，
        /// WebView2 要重新合成一帧；在那之前窗口只画自己的底色（#F3F6FB 近白），
        /// 于是「启动成功后界面闪一下」。splash 此刻和真窗像素一致、且是最上层，
        /// 多盖 140ms 就把这一帧藏掉了（用户看不到任何延迟）。</para>
        /// <para>v1.3.15：交接前不再有任何「内容缓入」—— 截图里就是完整界面，真窗第一帧
        /// 与截图逐像素一致，所以撤掉 splash 就是终态，不会先空几百毫秒再淡出来。</para>
        /// </summary>
        void RevealAndHandoff()
        {
            RevealMain();
            // v1.3.14：回到 140ms —— 唯一的用途是盖住 WebView2 挪进屏内后重新合成的那一帧
            //（那帧只有 #F3F6FB 底色，露出来就是「闪一下白」）。这一段不是动画，别再动它。
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
            t.Tick += (_, _) =>
            {
                t.Stop();
                splash.CloseNow();
                // 仅作为「揭幕完成」的信号保留（网页侧现在是空实现）。以前这里要开播
                // 内容缓入，那正是「启动成功还空白好几帧」的来源，v1.3.15 已取消。
                try { main?.PlayShellEnter(); } catch (Exception ex) { LogInfo("PlayShellEnter 失败: " + ex.Message); }
            };
            t.Start();
        }

        async void TryReveal()
        {
            LogInfo($"TryReveal: introDone={introDone} uiReady={uiReady} snapshot={snapshotTried} forced={forced} revealed={revealed}");
            if (revealed || main is null) return;
            if (!forced && !(introDone && uiReady)) return;

            if (forced)
            {
                // 看门狗：不管动画了，主窗立刻现身，splash 稍后关掉
                RevealAndHandoff();
                return;
            }

            if (!snapshotTried)
            {
                snapshotTried = true;
                snapshotBusy = true;
                // 页面解除 jg-booting 后给它 350ms 把首帧画完（骨架、字体、封面都在这一帧里）
                await Task.Delay(350);
                try
                {
                    var png = await main.CaptureUiSnapshotAsync();
                    if (png is not null)
                    {
                        var bmp = new System.Windows.Media.Imaging.BitmapImage();
                        using (var ms = new MemoryStream(png))
                        {
                            bmp.BeginInit();
                            bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                            bmp.StreamSource = ms;
                            bmp.EndInit();
                        }
                        splash.SetSnapshot(bmp);
                        // 用页面解析出的真实强调色校准背景圆/边框（含深色变体与 system 模式；
                        // 与 EarlyAccentHex 的浅色初值不一致时，展开正在起步，换色被运动掩住）
                        try
                        {
                            var pageAccent = await main.GetPageAccentAsync();
                            if (pageAccent is not null) splash.SetAccentColor(pageAccent);
                        }
                        catch { }
                        LogInfo($"TryReveal: 截图就绪 {bmp.PixelWidth}x{bmp.PixelHeight}");
                    }
                }
                catch (Exception ex) { LogInfo("TryReveal: 截图失败（无动画揭幕）: " + ex.Message); }
                snapshotBusy = false;
                TryReveal();   // 重新进入：此时 snapshotTried=true、截图已就位
                return;
            }

            if (snapshotBusy && !forced) return;   // 截图还在进行：等它完成后的那次 TryReveal

            // 正常路径：splash 播展开，完成后显示主窗、稍后关掉 splash
            splash.PlayExpand(() => Dispatcher.Invoke(RevealAndHandoff));
        }

        splash.IntroCompleted += () =>
        {
            LogInfo("Splash.IntroCompleted fired");
            introDone = true;
            Dispatcher.Invoke(TryReveal);
        };

        // 用 Loaded → BlazorWebView 首次 UI Ready 作为 uiReady 信号：
        // MainLayout.OnAfterRenderAsync 会通过 JS interop 调 App.NotifyUiReady()。
        UiReadyCallback = () =>
        {
            LogInfo("UiReadyCallback fired");
            uiReady = true;
            Dispatcher.Invoke(TryReveal);
        };
        // 创建主窗口：延迟 90ms 再动手 —— 让 splash 的【第一帧真正上屏】。
        // 主窗构造会占住 UI 线程半秒以上（WebView2 初始化、拖放注册），紧接着执行的话
        // 窗口可能还没被合成出来就被卡住，恢复后 logo 一次跳到位 = 「出现时闪一下」。
        var launchMain = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        launchMain.Tick += (_, _) =>
        {
            launchMain.Stop();
            Dispatcher.BeginInvoke(new Action(() =>
            {
            main = new MainWindow();
            MainWindow = main;
            // v1.1.8：不再提前预算居中位置 —— 此刻窗口还是 XAML 兜底尺寸(1600×1000)，
            // 响应式尺寸要等 Show 触发 OnSourceInitialized 才确定，提前算的位置必然过期。
            // 现身坐标由 OnSourceInitialized 按所在显示器算好、RevealAtStartupPosition 应用。
            main.WindowStartupLocation = WindowStartupLocation.Manual;
            // v0.23.0：屏外挂载 —— WebView2 是独立子 HWND，DirectComposition 直写屏幕，
            // 父窗口任何透明手段（Opacity/layered）都拦不住它的黑底。
            // DWM 不合成屏外窗口，放 (-32000,-32000) 启动，动画播完再挪回滑入。
            main.ShowActivated = false;
            main.Left = -32000;
            main.Top = -32000;
            main.Show();

            // v1.3.9：OnSourceInitialized 已在 Show 里算好现身矩形 —— 把透明 splash 扩成同一矩形，
            // 展开时截图卡片正好长到主窗的位置（透明窗口扩尺寸看不出变化，logo 落在矩形中心）
            try
            {
                var r = main.StartupRectDIP;
                splash.AttachTo(r.X, r.Y, r.Width, r.Height);
                LogInfo($"Splash.AttachTo: ({r.X:0},{r.Y:0}) {r.Width:0}x{r.Height:0}");
            }
            catch (Exception ex) { LogInfo("Splash.AttachTo failed: " + ex.Message); }

            // 竞态兜底：无论前端「ui-ready」握手、Splash.IntroCompleted 还是截图有没有按时
            // 到位，主窗口都必须在有限时间内现身，绝不出现"桌面只剩个 logo、进程还活着"。
            // 每 300ms 复查一次；主窗一旦现身就停。正常路径 logo 进场 0.47s + 页面就绪 +
            // 0.35s 稳定 + 截图 + 0.56s 展开，远早于 6s；超时则 forced=true 跳过动画直接揭幕。
            //
            // 关键：用 Stopwatch 记【真实墙钟】，不用"每次 Tick 累加 300ms"当计时器。
            // DispatcherTimer 的 Tick 要等 Dispatcher 空闲，而本兜底存在的唯一理由
            // 就是 Dispatcher 忙/卡（前端握手迟到、动画事件丢失）—— 那样累加的
            // elapsedMs 永远不涨，兜底在它唯一该生效的场景里恰好失效。
            // 2026-10-05 14:05:11 实测白屏：uiReady 迟到 8s，兜底也没救回来。
            // 换成墙钟后，Tick 哪怕迟到几秒才跑，判据仍是真实经过的时间。
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            timer.Tick += (_, _) =>
            {
                if (revealed) { timer.Stop(); return; }
                if (sw.ElapsedMilliseconds >= 6000) { forced = true; }
                TryReveal();
            };
                timer.Start();
            }), System.Windows.Threading.DispatcherPriority.Background);
        };
        launchMain.Start();
    }

    /// <summary>由 MainLayout.OnAfterRenderAsync → JS → C# 触发。</summary>
    public static Action? UiReadyCallback { get; set; }

    public static void NotifyUiReady()
    {
        UiReadyCallback?.Invoke();
        // v0.2.1：UI 就绪数秒后把启动峰值的工作集换出 —— 只换页不 GC（无暂停感），
        // GC 才几 MB，工作集大头是运行时/框架映像；系统要内存时会自动换回。
        _ = Task.Delay(5000).ContinueWith(_ =>
        {
            try { JuniGrid.Services.MemoryService.TrimWorkingSet(); } catch { }
        });
    }

    /// <summary>启动阶段隐形挂载标志：MainWindow.OnSourceInitialized 检查它决定是否 alpha=0。</summary>

    private static void LogInfo(string line)
    {
        try { File.AppendAllText(LogPath, $"[{DateTime.Now:HH:mm:ss.fff}] {line}\n"); } catch { }
    }

    private void StartPipeServer()
    {
        Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    using var server = new NamedPipeServerStream(PipeName, PipeDirection.In);
                    await server.WaitForConnectionAsync();
                    using var r = new StreamReader(server);
                    var link = await r.ReadLineAsync();
                    if (!string.IsNullOrWhiteSpace(link))
                    {
                        if (link == ActivateCommand)
                            await Dispatcher.InvokeAsync(ActivateExistingWindow);
                        else
                            await Dispatcher.InvokeAsync(() => DispatchNxm(link));
                    }
                }
                catch
                {
                    await Task.Delay(500);
                }
            }
        });
    }

    internal static void DispatchNxm(string link)
    {
        var installer = Services?.GetService<InstallService>();
        if (installer is not null)
            _ = installer.HandleNxmLinkAsync(link);
        else
            PendingNxmLink = link;
    }

    /// <summary>二次启动时通知主实例激活窗口。管道连不上（主实例不存在/假死）返回 false，
    /// 调用方再走接管兜底。</summary>
    private static bool TryActivateExistingInstance()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(1500);
            using var w = new StreamWriter(client) { AutoFlush = true };
            w.WriteLine(ActivateCommand);
            return true;
        }
        catch { return false; }
    }

    /// <summary>把主窗口还原/置前并交给用户操作（= 用户说的「选中状态」：任务栏高亮、
    /// 窗口获得前台焦点）。后台进程无权直接抢焦点，需借 Win32 allow foreground 链路。</summary>
    private static void ActivateExistingWindow()
    {
        try
        {
            var w = Current.MainWindow;
            if (w is null) return;
            // v1.2.11：原来这里是裸 SetForegroundWindow —— 主实例早已不是前台进程，
            // 这个调用会被前台锁静默丢掉，症状是「再点图标只有任务栏闪一下，窗口纹丝不动」。
            // 统一走 ForceForeground 的 AttachThreadInput 链。
            ForceForeground(w);
        }
        catch (Exception ex) { LogInfo("ActivateExistingWindow: " + ex.Message); }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    /// <summary>把主窗口拉到所有应用最前并抢前台焦点（登录、下载完成时调用）。</summary>
    public static void BringMainWindowToFront() => ForceForeground(Current?.MainWindow);

    /// <summary>
    /// 统一的「置前 + 抢焦点」。<b>所有</b>需要把窗口抬到最前的路径都走这里，别再各写一遍。
    ///
    /// <para>为什么裸 <c>Activate()</c> 不够：Windows 有前台锁，只有「当前前台进程 / 被前台进程
    /// 拉起的进程 / 刚收到输入事件的进程」才能调 SetForegroundWindow，其它进程的调用会被
    /// <b>静默丢弃且不抛异常</b>（只有任务栏按钮闪一下）。这正是启动时「窗口出来了却压在别人
    /// 后面、键盘焦点还在原来那个应用」的根因 —— 我们唯一的错是抢的时机太晚。</para>
    ///
    /// <para>两条腿：① 抬 Z 序 —— 短暂置 Topmost 再撤销。前台锁拒绝的是<b>焦点</b>，拦不住
    /// Z 序，所以哪怕焦点抢不到，视觉上也已经压到最前；② 抢焦点 —— AttachThreadInput 把本线程
    /// 输入队列临时挂到当前前台窗口线程上，冒充前台进程调 SetForegroundWindow，做完立刻断开
    /// （不断开会把两个线程的输入绑死）。最后用 GetForegroundWindow 校验并写日志：这类
    /// 「失败了也不报错」的调用不留痕，是最难查的一类问题。</para>
    /// </summary>
    internal static void ForceForeground(Window? w)
    {
        if (w is null) return;
        var app = Current;
        if (app is not null && !app.Dispatcher.CheckAccess())
        {
            app.Dispatcher.Invoke(() => ForceForeground(w));
            return;
        }
        try
        {
            if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
            if (!w.IsVisible) w.Show();
            var hwnd = new System.Windows.Interop.WindowInteropHelper(w).Handle;
            if (hwnd == IntPtr.Zero) { w.Activate(); return; }

            // ① 抬 Z 序
            w.Topmost = true;
            w.Topmost = false;
            // 只有最小化时才用 SW_RESTORE —— 对<b>已最大化</b>的窗口它是「还原成普通大小」
            // （MSDN 原文：minimized or maximized → restores it to its original size and
            // position）。旧代码无条件调它，于是登录/下载完成这类置前顺带把最大化窗口缩了。
            ShowWindow(hwnd, w.WindowState == WindowState.Maximized ? SW_SHOW : SW_RESTORE);
            BringWindowToTop(hwnd);

            // ② 抢焦点
            var fore = GetForegroundWindow();
            if (fore != hwnd)
            {
                var foreTid = GetWindowThreadProcessId(fore, IntPtr.Zero);
                var curTid = GetCurrentThreadId();
                bool attached = foreTid != 0 && foreTid != curTid
                                && AttachThreadInput(curTid, foreTid, true);
                try { SetForegroundWindow(hwnd); }
                finally { if (attached) AttachThreadInput(curTid, foreTid, false); }
            }
            w.Activate();

            // ③ 提权窗口兜底：对面是管理员进程时 AttachThreadInput 会被 UIPI 直接拒掉
            // （实测：前台是「玩家动力」(管理员) 时 SetForegroundWindow 全链路失败，
            // 前台是普通进程时同一套代码成功）。SwitchToThisWindow 走的是任务栏切换那条
            // 路径，对提权窗口仍然有效 —— 它不是 SetForegroundWindow 的别名，规则更宽松。
            if (GetForegroundWindow() != hwnd)
            {
                SwitchToThisWindow(hwnd, true);
                w.Activate();
            }

            var now = GetForegroundWindow();
            if (now != hwnd)
                LogInfo($"ForceForeground: 焦点未抢到，前台仍是 {DescribeWindow(now)}（本窗已抬到 Z 序顶）");
        }
        catch (Exception ex) { LogInfo("ForceForeground: " + ex.Message); }
    }

    /// <summary>日志用：把 HWND 描述成「进程名(pid) "标题" [类名]」，失败就退回十六进制句柄。</summary>
    private static string DescribeWindow(IntPtr h)
    {
        if (h == IntPtr.Zero) return "（无前台窗口）";
        try
        {
            var title = new System.Text.StringBuilder(256);
            GetWindowText(h, title, title.Capacity);
            var cls = new System.Text.StringBuilder(128);
            GetClassName(h, cls, cls.Capacity);
            GetWindowThreadProcessId(h, out var pid);
            var name = "?";
            try { using var p = Process.GetProcessById((int)pid); name = p.ProcessName; } catch { }
            return $"{name}({pid}) \"{title}\" [{cls}]";
        }
        catch { return "0x" + h.ToString("X"); }
    }

    private const int SW_RESTORE = 9;
    private const int SW_SHOW = 5;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr ProcessId);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    // 任务栏切换路径，比 SetForegroundWindow 宽松（见 ForceForeground 第三步）
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern void SwitchToThisWindow(IntPtr hWnd, bool fAltTab);

    // DescribeWindow 用：与上面那个 GetWindowThreadProcessId(IntPtr, IntPtr) 同一个导出，
    // 只是换个托管签名把 pid 取出来（DllImport 允许同名导出配多个签名）。
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder text, int maxCount);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder name, int maxCount);

    /// <summary>读 Windows 系统强调色（HKCU\...\DWM\AccentColor，0x00BBGGRR）→ "#RRGGBB"。
    /// 读不到返回 null（前端回落到默认蓝）。用于「成功」类 toast 跟随系统配色。</summary>
    public static string? GetSystemAccentHex()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM");
            var v = k?.GetValue("AccentColor") as int?;
            if (v is not int a) return null;
            int r = a & 0xFF, g = (a >> 8) & 0xFF, b = (a >> 16) & 0xFF;
            return $"#{r:X2}{g:X2}{b:X2}";
        }
        catch { return null; }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // v0.60.0：吞掉 "no browser renderer with ID" —— WebView2 在页面切换/最小化恢复时，
        // 残留的 JS 调用打到已销毁的 renderer 会从这里抛到 UI 线程，之前只吞了 TaskScheduler
        // 那条路，WpfDispatcher 这条路漏了导致反复炸日志。
        if (e.Exception?.ToString().Contains("no browser renderer") == true)
        {
            e.Handled = true;
            return;
        }
        Log("UI", e.Exception);
        MessageBox.Show($"JuniGrid 启动失败\n\n{e.Exception?.Message}\n\n完整日志已写入：\n{LogPath}",
                        "启动错误", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
        Shutdown(1);
    }

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex) Log("FATAL", ex);
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        Log("TASK", e.Exception);
        e.SetObserved();
    }

    private static void Log(string tag, Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{tag}] {ex}\n\n");
        }
        catch { /* ignore logging failure */ }
    }
}
