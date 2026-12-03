using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace JuniGrid;

/// <summary>
/// 启动窗口（v1.3.9，Pokopia modal 风）：
/// 开始时桌面上【只有一个 logo】（没有底板、不做淡入）→ 原地轻微呼吸 →
/// 展开时 logo 化成主题色圆角块并长到主窗大小，
/// 真实界面截图作为内嵌卡片淡入，内缩的主题色边框从 14px 收敛到 0，
/// 截图恰好盖住色块时主窗现身、本窗关闭 —— 切换处像素一致。
/// <para>和上一版的区别：**不旋转**。旋转组会让矩形四角甩出主窗矩形，只能靠外扩窗口兜底；
/// 而且宽、高、圆角、旋转四条曲线相位稍差就会抖。这一版只有一条尺寸主曲线，
/// 整体缩放只做 0.6% 的轻微过冲，看起来是弹簧，算起来仍然确定。</para>
/// <para>完成信号沿用老教训：用【独立线程 + 墙钟】的 System.Threading.Timer 发出，
/// 绝不信动画 Completed 事件，也不等 DispatcherTimer 空闲 —— 2026-10-05 实测
/// Dispatcher 被卡住时两者会一起哑火，主窗永远不出来。</para>
/// </summary>
public partial class SplashWindow : Window
{
    /// <summary>按钮进场动画完成时触发（墙钟保证，动画事件迟到也不误事）。</summary>
    public event Action? IntroCompleted;

    private const double ButtonSize = 160;       // 静止期主题色块边长（v1.3.16：104 → 160，logo 变大后要装得下）
    private const double LogoSize = 132;         // 仅作文档：XAML 里 LogoImg 的 Width/Height 要与此一致
                                                 // （v1.3.16：84 → 132，用户反馈「logo 太小太小」）
    private const double SnapInset = 14;         // 静止期色块与内容卡片的差（展开时收敛到 0）
    private const double SnapStart = ButtonSize - SnapInset * 2;   // 76
    private const double StartRadius = ButtonSize / 2;             // 圆
    private const double SnapStartRadius = 18;
    private const double FinalRadius = 20;       // 必须与 base.css / 窗口区域裁剪的 20px 一致
    private const double Bleed = 96;             // 窗口在卡片四周留的透明余量（容纳过冲缩放）
    private const double ExpandMs = 560;         // 展开主时长（原 800：太慢，收短 30%）
    private const double FrameInMs = 90;         // 色块在展开起始处点亮的时长（与 logo 淡出交叉）
    private const double PaperInBeginMs = 56;    // 内页底色先出现
    private const double PaperInMs = 74;
    private const double SnapFadeBeginMs = 104;  // 内容再浮上来
    private const double SnapFadeMs = 156;

    private bool _introDone;
    private bool _handoff;
    private bool _expandDone;
    private Action? _onExpandDone;
    private double _finalW, _finalH;
    private System.Threading.Timer? _introTimer;
    private System.Threading.Timer? _expandTimer;
    private DispatcherTimer? _pulseStarter;

    public SplashWindow()
    {
        InitializeComponent();
        PreloadLogo();
        // 窗口一开始就是工作区大小并摆好：主窗尺寸要等它自己 OnSourceInitialized 才知道，
        // 中途改宽高会让分层窗口重建整块表面，容易出现一帧空白 = 「logo 闪一下」。
        // 这里尺寸固定，靠 Card 的位移去对齐主窗矩形（见 AttachTo）。
        UseWorkArea();
        Loaded += (_, _) => PlayIntro();
        Closed += (_, _) =>
        {
            _introTimer?.Dispose();
            _expandTimer?.Dispose();
            _pulseStarter?.Stop();
        };
    }

    /// <summary>把 logo 解码好再挂上去：pack URI 懒加载时，窗口第一帧可能是空的，
    /// 接着 logo「啪」地出现 —— 同样是一次闪烁。</summary>
    private void PreloadLogo()
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri("pack://application:,,,/Assets/junigrid-logo-256.png");
            bmp.CacheOption = BitmapCacheOption.OnLoad;   // 立即解码，不等渲染
            bmp.EndInit();
            if (bmp.CanFreeze) bmp.Freeze();
            LogoImg.Source = bmp;
        }
        catch { /* 保留 XAML 里的 pack URI */ }
    }

    /// <summary>铺满主屏工作区（DIP），卡片居中 —— 主窗默认也在同一工作区居中，两者同心。</summary>
    private void UseWorkArea()
    {
        var wa = SystemParameters.WorkArea;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = wa.Left;
        Top = wa.Top;
        Width = Math.Max(wa.Width, ButtonSize + Bleed * 2);
        Height = Math.Max(wa.Height, ButtonSize + Bleed * 2);
        _finalW = Width;
        _finalH = Height;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // 铺满整个工作区的透明窗口会吃掉全屏点击 —— 启动这一秒多里用户可能还要点别处。
        // WS_EX_TRANSPARENT 让命中测试穿透，窗口只负责画。
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var ex = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_TRANSPARENT);
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    // ─── 主题色 ─────────────────────────────────────────────────────────
    // 初值来自启动早期对配置文件的一次轻读（浅色变体）；展开前会用页面解析出的真实
    // --jg-accent（含深色变体 / system 模式）再校准一次 —— 详见 App.TryReveal。
    // 用「提亮 → 本色」的对角渐变，避免大面积纯色显得平；深色主题下也能看出层次。
    public void SetAccentColor(string hex)
    {
        try
        {
            var c = (Color)ColorConverter.ConvertFromString(hex);
            Frame.Fill = MakeAccentBrush(c);
        }
        catch { /* 脏值保持原色 */ }
    }

    private static Brush MakeAccentBrush(Color c)
    {
        static byte Lift(byte v, double f) => (byte)Math.Min(255, v + (255 - v) * f);
        var light = Color.FromArgb(c.A, Lift(c.R, 0.18), Lift(c.G, 0.18), Lift(c.B, 0.18));
        var brush = new LinearGradientBrush(light, c, new Point(0, 0), new Point(1, 1));
        if (brush.CanFreeze) brush.Freeze();
        return brush;
    }

    /// <summary>主窗创建后调用：把卡片的目标矩形告诉本窗。
    /// <para>窗口本身【不改尺寸、不挪位置】（见 ctor 的 UseWorkArea）：主窗默认与窗口在同一
    /// 工作区居中，两者同心，位移为 0；万一主窗不在正中（多屏 / 非居中启动），用 Card 的
    /// TranslateTransform 平移过去 —— 平移不会重建窗口表面，不会出现空白帧。</para>
    /// <para>兜底：目标矩形大到窗口装不下（例如落在另一块屏上），退回旧做法直接改窗口几何。</para>
    /// </summary>
    public void AttachTo(double left, double top, double width, double height)
    {
        _finalW = width;
        _finalH = height;

        var winCx = Left + Width / 2;
        var winCy = Top + Height / 2;
        var dstCx = left + width / 2;
        var dstCy = top + height / 2;

        var fits = left >= Left - 0.5 && top >= Top - 0.5
                   && left + width <= Left + Width + 0.5
                   && top + height <= Top + Height + 0.5;

        if (!fits)
        {
            // 装不下（跨屏等少见情形）：把窗口挪到目标矩形上，位移归零
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = left;
            Top = top;
            Width = width;
            Height = height;
            CardShift.X = 0;
            CardShift.Y = 0;
            return;
        }

        CardShift.X = dstCx - winCx;
        CardShift.Y = dstCy - winCy;
    }

    /// <summary>宿主截好的真实界面（主窗视口）。初始：132px（ButtonSize 160 − 内缩 14×2）、与色块同心、先不可见。</summary>
    public void SetSnapshot(BitmapSource bitmap)
    {
        if (_handoff) return;   // 展开已开始：别把正在动画的尺寸/裁剪重置回去
        if (bitmap.CanFreeze) bitmap.Freeze();
        Paper.Fill = SamplePaperBrush(bitmap);
        Paper.Opacity = 0;
        SnapImg.Source = bitmap;
        SnapImg.Width = SnapStart;
        SnapImg.Height = SnapStart;
        SnapImg.Opacity = 0;
        SnapClip.Rect = new Rect(0, 0, SnapStart, SnapStart);
        SnapClip.RadiusX = SnapStartRadius;
        SnapClip.RadiusY = SnapStartRadius;
    }

    public bool HasSnapshot => SnapImg.Source is not null;

    private void PlayIntro()
    {
        // 静止期桌面上的视觉主体【只有 logo】：不铺主题色底板，也不画描边。
        // 色块留到 PlayExpand 的第一帧才点亮 —— 于是展开的观感是「logo 溶成一块色板」，
        // 而不是「一个小方块长大后里面冒出一片界面」。
        Frame.Opacity = 0;
        FrameEdge.Opacity = 0;

        // 进场【不做任何动画】，logo 在窗口的第一帧就是它的最终样子。
        //   为什么连缩放弹入也要去掉（v1.3.17）：splash.Show() 之后 90ms，主窗在主线程上
        //   开始构造（XAML 解析 + WebView2 初始化 + Show），实测阻塞 300ms 左右 ——
        //   而这段正好压在原来那条 260ms 的弹入曲线上，动画被截成「动两下 → 冻住 → 跳到终点」，
        //   肉眼就是「logo 的动画掉帧」。
        //   更关键的是：这段时间本来就不可能画出中间帧，任何进场曲线都注定被切断，
        //   所以正确的做法不是调曲线，而是别在这段时间里做动画。
        //   呼吸（1.8% 缩放）留到主窗构造完之后才启动，那时线程已空，能稳定出帧。
        Frame.Opacity = 0;
        FrameEdge.Opacity = 0;
        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        CardScale.ScaleX = 1;
        CardScale.ScaleY = 1;
        LogoScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        LogoScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        LogoScale.ScaleX = 1;
        LogoScale.ScaleY = 1;

        // 进场结束 → 开始呼吸（只缩 1.8%，只是让等待期看起来「活着」）
        _pulseStarter = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(340) };
        _pulseStarter.Tick += (_, _) =>
        {
            _pulseStarter?.Stop();
            if (_handoff) return;
            CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            CardScale.ScaleX = 1;
            CardScale.ScaleY = 1;
            StartPulse();
        };
        _pulseStarter.Start();

        // 墙钟 0.40s 放行 IntroCompleted（线程池计时器，不等 Dispatcher）
        _introTimer = new System.Threading.Timer(
            _ => Dispatcher.Invoke(FinishIntro),
            null,
            TimeSpan.FromMilliseconds(400),
            System.Threading.Timeout.InfiniteTimeSpan);
    }

    /// <summary>等待期的呼吸：Card 整体 1→1.018 往返。展开前会被钉回 1。</summary>
    private void StartPulse()
    {
        var x = new DoubleAnimation(1, 1.018, TimeSpan.FromMilliseconds(1500))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        var y = new DoubleAnimation(1, 1.018, TimeSpan.FromMilliseconds(1500))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, x);
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, y);
    }

    /// <summary>
    /// 揭幕：色块在起点点亮（0→1，0.12s）同时 logo 0.11s 淡出 —— logo 化作色块；
    /// 主题色块从 160px 圆长到主窗尺寸（圆角 80→20）；
    /// 截图从 132px 同步长到主窗尺寸（内缩 14→0，即主题色边框收敛），
    /// 内页底色 0.06s 起实心出现、内容 0.10s 起淡入；整体缩放在 0.36s 轻微过冲 0.6%，0.56s 回正。
    /// 完成后（墙钟保证）调一次 <paramref name="onDone"/>。
    /// 没有 <see cref="SetSnapshot"/> 过截图或还没 <see cref="AttachTo"/> 时直接完成。
    /// </summary>
    public void PlayExpand(Action onDone)
    {
        if (_handoff) return;
        _handoff = true;
        _onExpandDone = onDone;

        if (!HasSnapshot || _finalW <= 1 || _finalH <= 1) { FinishExpand(); return; }

        _pulseStarter?.Stop();

        // 呼吸可能停在 1.018 —— 从当前值接着做弹簧，避免展开第一帧「咔」一下
        double scaleNow = 1;
        try { scaleNow = (double)CardScale.GetValue(ScaleTransform.ScaleXProperty); } catch { }
        if (double.IsNaN(scaleNow) || scaleNow < 0.9 || scaleNow > 1.04) scaleNow = 1;

        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        CardScale.ScaleX = 1;
        CardScale.ScaleY = 1;

        LogoScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        LogoScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        LogoScale.ScaleX = 1;
        LogoScale.ScaleY = 1;

        // 进场动画可能还挂着 HoldEnd，先钉回 1，再开始淡出
        LogoImg.BeginAnimation(OpacityProperty, null);
        LogoImg.Opacity = 1;
        Paper.BeginAnimation(OpacityProperty, null);
        Paper.Opacity = 0;

        // 色块在展开的第一帧才点亮（静止期它是透明的）：0.12s 从 0 到 1，
        // 与 logo 的 0.11s 淡出交叉 —— 观感是 logo 本身化成了这块主题色，而不是「多出一个方块」
        Frame.BeginAnimation(OpacityProperty, null);
        Frame.Opacity = 0;
        FrameEdge.BeginAnimation(OpacityProperty, null);
        FrameEdge.Opacity = 0;
        Frame.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(FrameInMs))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        });
        FrameEdge.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(FrameInMs))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        });

        var logoFade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(78))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        LogoImg.BeginAnimation(OpacityProperty, logoFade);

        var logoShrinkX = new DoubleAnimation(1, 0.88, TimeSpan.FromMilliseconds(110))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var logoShrinkY = new DoubleAnimation(1, 0.88, TimeSpan.FromMilliseconds(110))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        LogoScale.BeginAnimation(ScaleTransform.ScaleXProperty, logoShrinkX);
        LogoScale.BeginAnimation(ScaleTransform.ScaleYProperty, logoShrinkY);

        // 一条主曲线：色块、描边、截图全部同起同止、同 ease，边框必然线性收敛到 0
        // 用二次曲线而不是三次：三次在前 1/3 就冲完 80%，看起来「啪」地一下没了；
        // 二次更均匀，边框收薄的过程能被看清
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(ExpandMs);

        Anim(Frame, WidthProperty, ButtonSize, _finalW, dur, ease);
        Anim(Frame, HeightProperty, ButtonSize, _finalH, dur, ease);
        Anim(Frame, Rectangle.RadiusXProperty, StartRadius, FinalRadius, dur, ease);
        Anim(Frame, Rectangle.RadiusYProperty, StartRadius, FinalRadius, dur, ease);

        Anim(FrameEdge, WidthProperty, ButtonSize, _finalW, dur, ease);
        Anim(FrameEdge, HeightProperty, ButtonSize, _finalH, dur, ease);
        Anim(FrameEdge, Rectangle.RadiusXProperty, StartRadius, FinalRadius, dur, ease);
        Anim(FrameEdge, Rectangle.RadiusYProperty, StartRadius, FinalRadius, dur, ease);

        Anim(Paper, WidthProperty, SnapStart, _finalW, dur, ease);
        Anim(Paper, HeightProperty, SnapStart, _finalH, dur, ease);
        Anim(Paper, Rectangle.RadiusXProperty, SnapStartRadius, FinalRadius, dur, ease);
        Anim(Paper, Rectangle.RadiusYProperty, SnapStartRadius, FinalRadius, dur, ease);

        Anim(SnapImg, WidthProperty, SnapStart, _finalW, dur, ease);
        Anim(SnapImg, HeightProperty, SnapStart, _finalH, dur, ease);
        Anim(SnapClip, RectangleGeometry.RadiusXProperty, SnapStartRadius, FinalRadius, dur, ease);
        Anim(SnapClip, RectangleGeometry.RadiusYProperty, SnapStartRadius, FinalRadius, dur, ease);

        var rect = new RectAnimation(
            new Rect(0, 0, SnapStart, SnapStart),
            new Rect(0, 0, _finalW, _finalH),
            dur) { EasingFunction = ease };
        SnapClip.BeginAnimation(RectangleGeometry.RectProperty, rect);

        // 内页底色先实心出现（颜色取自截图，深色主题也不会闪白），内容随后浮上来
        var paperIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(PaperInMs))
        {
            BeginTime = TimeSpan.FromMilliseconds(PaperInBeginMs),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        Paper.BeginAnimation(OpacityProperty, paperIn);

        var snapIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(SnapFadeMs))
        {
            BeginTime = TimeSpan.FromMilliseconds(SnapFadeBeginMs),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        SnapImg.BeginAnimation(OpacityProperty, snapIn);

        // 描边收尾淡出：1px 描边有一半画在矩形外侧，终态会留一根发丝线；最后 0.12s 抹掉
        var edgeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(90))
        {
            BeginTime = TimeSpan.FromMilliseconds(ExpandMs - 90),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseInOut }
        };
        FrameEdge.BeginAnimation(OpacityProperty, edgeOut);

        // 整体 0.6% 过冲再回正 —— 尺寸曲线本身不过冲，避免超出台面/露出接缝
        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, SpringScale(scaleNow));
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, SpringScale(scaleNow));

        // 完成信号走墙钟（线程池），不等动画 Completed
        _expandTimer = new System.Threading.Timer(
            _ => Dispatcher.Invoke(FinishExpand),
            null,
            TimeSpan.FromMilliseconds(ExpandMs + 70),
            System.Threading.Timeout.InfiniteTimeSpan);
    }

    /// <summary>从截图顶部中央取 1px，作为内页底色：浅色主题是米白，深色主题是深灰，
    /// 这样「白卡」出现时不会在深色主题下闪一下白。</summary>
    private static Brush SamplePaperBrush(BitmapSource bmp)
    {
        try
        {
            BitmapSource src = bmp.Format == PixelFormats.Bgra32
                ? bmp
                : new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
            int x = src.PixelWidth / 2;
            int y = Math.Min(6, src.PixelHeight - 1);
            var crop = new CroppedBitmap(src, new Int32Rect(x, y, 1, 1));
            var px = new byte[4];
            crop.CopyPixels(px, 4, 0);
            var c = px[3] < 8
                ? Color.FromRgb(0xF7, 0xF3, 0xEC)
                : Color.FromArgb(255, px[2], px[1], px[0]);
            var brush = new SolidColorBrush(c);
            if (brush.CanFreeze) brush.Freeze();
            return brush;
        }
        catch
        {
            return new SolidColorBrush(Color.FromRgb(0xF7, 0xF3, 0xEC));
        }
    }

    private static DoubleAnimationUsingKeyFrames SpringScale(double from)
    {
        var a = new DoubleAnimationUsingKeyFrames();
        a.KeyFrames.Add(new EasingDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        a.KeyFrames.Add(new EasingDoubleKeyFrame(
            1.006,
            KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(360)),
            new CubicEase { EasingMode = EasingMode.EaseOut }));
        a.KeyFrames.Add(new EasingDoubleKeyFrame(
            1.0,
            KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ExpandMs)),
            new QuadraticEase { EasingMode = EasingMode.EaseInOut }));
        return a;
    }

    private static void Anim(IAnimatable target, DependencyProperty dp,
        double from, double to, TimeSpan dur, EasingFunctionBase ease)
    {
        var a = new DoubleAnimation(from, to, dur) { EasingFunction = ease };
        target.BeginAnimation(dp, a);
    }

    private void FinishExpand()
    {
        if (_expandDone) return;
        _expandDone = true;
        _onExpandDone?.Invoke();
        _onExpandDone = null;
    }

    /// <summary>宿主已显示主窗：立即关闭本窗（下方就是像素一致的真界面，不需要淡出）。</summary>
    public void CloseNow()
    {
        try { Close(); } catch { }
    }

    private void FinishIntro()
    {
        if (_introDone) return;
        _introDone = true;
        IntroCompleted?.Invoke();
    }
}
