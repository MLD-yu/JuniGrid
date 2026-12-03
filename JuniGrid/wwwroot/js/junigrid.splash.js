// ============================================================
// 启动动画：前端只负责「藏住 shell 直到首帧稳定，再通知 WPF」。
// 展开动画（logo → 界面）全部在 WPF SplashWindow 里做（v1.3.8）：
// 宿主在 ui-ready 后用 CapturePreviewAsync 给真实界面截图，透明 splash 窗口把截图
// 从 logo 位置弹簧展开到窗口尺寸，再显示主窗 —— 背景透明、展开的就是界面本身。
// ============================================================
(function () {
    window.junigridJs = window.junigridJs || {};

    // 兜底：gsap 没加载 / 找不到元素时，直接放行 UI（绝不卡死应用）
    window.junigridJs.splashInit = function () {
        // v0.19.0：前端 splash 已退化为空壳（display:none），logo 由 WPF SplashWindow 显示。
        // 这里只负责在 Blazor 挂载完成前把 shell 藏起，避免闪出主界面。
        document.body.classList.add('jg-booting');
    };

    // v0.20.0：等 Blazor 首帧真正稳定（两帧 rAF + 100ms）再通知 WPF。
    // 这样避免主窗淡入时看到深色兜底 (#app 背景色) 而不是浅色主题。
    window.junigridJs.splashUiReadyWhenStable = function () {
        function stable() {
            requestAnimationFrame(function () {
                requestAnimationFrame(function () {
                    setTimeout(function () { window.junigridJs.splashUiReady(); }, 100);
                });
            });
        }
        // 再等 shell DOM 出现（Blazor 挂载完但布局可能还没算完）
        if (document.querySelector('#app .jg-shell')) stable();
        else setTimeout(function () { window.junigridJs.splashUiReadyWhenStable(); }, 30);
    };

    window.junigridJs.splashUiReady = function () {
        // 1) 立即解除 jg-booting，放行 .jg-shell —— 宿主随后要给界面截图，shell 必须已可见
        //    （主窗此刻还挂在屏外，解除也不会闪）。否则若动画路径缺元素提前退出、
        //    never 清理 jg-booting，整个主界面会一直 opacity:0，表现为“主界面黑屏”。
        document.body.classList.remove('jg-booting');
        // 1.5) v1.3.15：不再把内容藏起来。宿主马上要给界面截图，这张图就是
        //      展开过程中屏幕上看到的东西 —— 图里有内容，界面才在揭幕那一刻
        //      就是「加载完成」的样子；藏起来再淡入，必然先空好几帧。
        //      enterArm 现在只剩一件事：摘掉 .jg-page-enter，让截图是稳定态。
        try { if (window.junigridJs.enterArm) window.junigridJs.enterArm(); } catch (e) { }
        // 2) 把 ui-ready 通知给 WPF 宿主（App），由它截图 → 展开 → 显示主窗
        try {
            if (window.chrome && window.chrome.webview && window.chrome.webview.postMessage) {
                window.chrome.webview.postMessage('ui-ready');
            }
        } catch (e) { /* ignore */ }
    };
})();
