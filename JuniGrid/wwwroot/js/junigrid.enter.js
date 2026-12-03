// ============================================================
// v1.3.15：揭幕后「内容缓入」已取消
// ------------------------------------------------------------
// 之前的做法：ui-ready 时把界面内容打成 opacity:0（好让截图是「空骨架」），
// 宿主撤掉启动图层那一刻再整组淡入。
// 问题：那段时间没有内容 —— 展开 560ms + 交接 140ms 全是空窗，之后还要
// 420ms 从 0 淡到 1，用户看到的就是「启动成功了好几个帧都是空白」。
//
// 现在：内容照常渲染，截图里就是完整界面，展开成整窗时立刻可读。
// 下面三个函数保留（宿主 JS 互操作仍在调用它们），行为只剩「让截图是稳定态」。
// ============================================================
(function () {
    window.junigridJs = window.junigridJs || {};

    // ui-ready（截图之前）：让界面停在「稳定态」。
    // 唯一要做的事是摘掉切页入场类 .jg-page-enter —— 它是一组 CSS animation，
    // 优先级高于普通声明；启动时若正播着，截出来的图会停在半透明/位移中的一帧，
    // 真窗接手后就跳一下。
    window.junigridJs.enterArm = function () {
        try {
            var pe = document.querySelectorAll('.jg-page-enter');
            for (var i = 0; i < pe.length; i++) pe[i].classList.remove('jg-page-enter');
        } catch (e) { }
    };

    // 宿主撤掉 splash 的那一帧 —— 现在不需要做任何事：界面已经是最终状态，
    // 截图与真窗像素一致，任何二次动画都会凭空制造一段「空白」。
    window.junigridJs.enterPlay = function () { };

    window.junigridJs.enterFinish = function () { };
})();
