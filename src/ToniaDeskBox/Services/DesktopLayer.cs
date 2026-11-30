using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace ToniaDeskBox.Services;

/// <summary>
/// 桌面层：壁纸之上、所有普通窗口之下的那一条 Z 序带。
///
/// 只把 owner 设成 Progman（桌面壳窗口）是不够的 —— 那只决定窗口「出生」时待在
/// 桌面组里。之后只要有人请求改 Z 序，窗口就会离开这条带，而且再也回不来：
/// <list type="bullet">
///   <item>点盒子、或面板关闭把激活交还 owner —— 激活会把窗口抬到普通窗口最前；</item>
///   <item>WPF 的 <c>Topmost = false</c> 走 HWND_NOTOPMOST，效果同样是「抬到最前」；</item>
///   <item>「呼出」热键若用 HWND_TOP，等于把盒子拎到所有应用上面；</item>
///   <item>Win+D / 「显示桌面」把桌面这一组窗口整体抬高，盒子作为被拥有的窗口跟着上去；</item>
///   <item>面板（被盒子拥有的窗口）激活时，窗口管理器会连 owner 一起抬。</item>
/// </list>
///
/// 前三条是盒子自己发起的重排，可以用 <c>WM_WINDOWPOSCHANGING</c> 原地改写拦下来；
/// 后两条**不经过盒子的消息**，闸门根本看不见。所以这里有两道防线：
/// <list type="number">
///   <item>闸门（<see cref="Attach"/>）：把盒子发起的「往上抬」改写成 <c>HWND_BOTTOM</c>，
///         在窗口管理器落 Z 序之前改写，不会闪一帧；</item>
///   <item>守护（<see cref="Reassert"/>）：不猜，直接**量**真实 Z 序 ——
///         沿 <c>GW_HWNDNEXT</c> 往下走到桌面壳，中途撞见别的应用的可见窗口就说明越级了，
///         这时才压回去。谁抬的都一样，量得出来就纠正得掉。</item>
/// </list>
/// </summary>
internal static class DesktopLayer
{
    private const int GWL_HWNDPARENT = -8;
    private const int WM_ACTIVATE = 0x0006;
    private const int WM_WINDOWPOSCHANGING = 0x0046;

    /// <summary>Z 序向下走一格（比当前窗口更靠底）。</summary>
    private const uint GW_HWNDNEXT = 0x0002;

    /// <summary>向下探测的上限：真机顶层窗口几百个，走到这里还没结论就按「没越级」处理。</summary>
    private const int MaxWalk = 400;

    /// <summary>Z 序最底 —— 因为 owner 是桌面，落底后仍显示在壁纸之上。</summary>
    internal static readonly IntPtr HwndBottom = new(1);
    private static readonly IntPtr HwndTopmost = new(-1);

    /// <summary>上一次前台的宿主应用（由 <see cref="RememberForeground"/> 维护）。</summary>
    private static IntPtr _lastAppForeground;

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPos
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }
    /// <summary>
    /// 窗口现在待在哪个「带」里 —— <see cref="NeedsReassert"/> 的唯一输入。
    /// </summary>
    internal enum ZBand
    {
        /// <summary>下面直接是桌面壳（或已经到底）：待在桌面层，符合预期。</summary>
        OnDesktop = 0,
        /// <summary>下面压着别的应用的可见窗口：越级了，盖住应用了。</summary>
        AboveOrdinary = 1,
        /// <summary>
        /// 一路走到 Z 序末尾都没遇见桌面壳 —— 窗口跑到壁纸下面去了。
        /// 这种状态用户看到的是「盒子凭空消失」，同样得压回桌面层（HWND_BOTTOM 会把它抬回壳之上）。
        /// </summary>
        BelowShell = 2,
    }

    /// <summary>
    /// 把窗口挂到桌面壳窗口名下。owner = 桌面 ⇒ 永远在桌面之上，且不进任务栏 / Alt+Tab。
    /// explorer 重启后 Progman 换了 HWND，需要重新挂一次。
    /// </summary>
    /// <returns>
    /// 这次是否**真的重新挂载**了（owner 变了 / 原来是别人）。
    /// 已经挂在桌面上返回 false —— 调用方据此决定要不要强制沉底：
    /// 换了 owner 就等于换了组，原来的叠放位置已经没有意义。
    /// </returns>
    public static bool Repin(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        var desktop = DesktopShell();
        if (desktop == IntPtr.Zero) return false;
        if (GetWindowLongPtr(hwnd, GWL_HWNDPARENT) == desktop) return false;
        SetWindowLongPtr(hwnd, GWL_HWNDPARENT, desktop);
        return GetWindowLongPtr(hwnd, GWL_HWNDPARENT) == desktop;
    }

    /// <summary>
    /// 挂 owner + 装 Z 序闸门。<paramref name="isTopmost"/> 每次实时取：
    /// 用户在盒子里勾了「置顶」就放行，那种盒子本来就该在应用之上。
    /// </summary>
    public static void Attach(Window window, Func<bool> isTopmost)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        Repin(hwnd);

        if (HwndSource.FromHwnd(hwnd) is not { } source) return;
        source.AddHook((IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            switch (msg)
            {
                case WM_WINDOWPOSCHANGING:
                    HoldDown(lParam, isTopmost());
                    break;

                case WM_ACTIVATE when (int)wParam != 0 && !isTopmost():
                    // 激活本身也会重排 Z 序，那一拍不走上面的闸门。
                    // 连排两拍：Normal 那一拍紧随激活流程（用户看不到中间态），
                    // Background 那一拍兜住「激活之后又被组抬高」（面板抢激活、shell 抬高桌面组）。
                    // 两拍都走 Reassert —— 先量后压，已经待在桌面层就不动它。
                    window.Dispatcher.BeginInvoke(DispatcherPriority.Normal,
                        new Action(() => Reassert(hwnd, isTopmost())));
                    window.Dispatcher.BeginInvoke(DispatcherPriority.Background,
                        new Action(() => Reassert(hwnd, isTopmost())));
                    break;
            }
            return IntPtr.Zero;
        });
    }

    /// <summary>把窗口压回桌面层最前（= 普通窗口最底）。</summary>
    public static void SendToBottom(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        SetWindowPos(hwnd, HwndBottom, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    /// <summary>置顶盒子「呼出」：抬到所有窗口之上（含其它置顶窗口）。</summary>
    public static void SendTopmost(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    /// <summary>
    /// 核验并纠正：盒子此刻是不是已经盖在别的应用窗口之上？
    ///
    /// 这是「顶层窗口判断」的落点 —— 不是问「谁发的请求」，而是问「现在到底谁在谁下面」。
    /// 只有真的越级才下发 <c>HWND_BOTTOM</c>，所以可以按固定节拍反复调：
    /// 位置对的时候它连一次 <c>SetWindowPos</c> 都不发。
    /// </summary>
    /// <returns>是否真的压回了桌面层。</returns>
    public static bool Reassert(IntPtr hwnd, bool topmost)
    {
        if (hwnd == IntPtr.Zero) return false;

        bool visible = IsWindowVisible(hwnd);
        // 置顶盒子 / 隐藏盒子这一拍不参与判定，也就不必去走 Z 序链表
        var band = topmost || !visible ? ZBand.OnDesktop : MeasureBand(hwnd);
        if (!NeedsReassert(topmost, visible, band)) return false;

        SendToBottom(hwnd);
        return true;
    }

    /// <summary>
    /// 守护判定：这一拍要不要把窗口压回桌面层。
    /// 拆成纯函数是为了能单测 —— 判错一次，用户要么看到盒子盖住应用，
    /// 要么看到盒子每 300ms 被无谓地重排一次（拖动会因此发涩）。
    /// </summary>
    /// <param name="topmost">这个盒子是否被用户显式勾了「置顶」。</param>
    /// <param name="visible">窗口此刻可见（隐藏的盒子不参与叠放，压它没意义）。</param>
    /// <param name="band">实测出来的 Z 序位置。</param>
    internal static bool NeedsReassert(bool topmost, bool visible, ZBand band)
        => !topmost && visible && band != ZBand.OnDesktop;

    /// <summary>
    /// 面板的层级策略（纯函数，便于回归）：
    ///
    /// **应用没最大化 → 面板按普通弹层走，允许遮挡应用**（用户此刻在桌面上下文里操作，
    /// 弹层挡住应用是预期行为）；**应用最大化了 → 面板退回桌面层**，不打扰全屏干活。
    /// 只有「置顶盒子」不受这条约束 —— 那种盒子的一切本来就该在最前。
    /// </summary>
    /// <param name="topmost">盒子是否被用户显式勾了「置顶」。</param>
    /// <param name="appMaximized">盒子点开时，前台那个应用是否处于最大化。</param>
    internal static bool PanelStaysOnDesktop(bool topmost, bool appMaximized)
        => !topmost && appMaximized;

    /// <summary>
    /// 记下「上一次前台是哪个应用窗口」。
    ///
    /// 点盒子的瞬间前台已经变成盒子自己了（激活先于鼠标点击到达），
    /// 那一刻再去问 GetForegroundWindow 只会问到自己 —— 所以由守护定时器每拍顺手记一次，
    /// 点开面板时用这份记录判断「应用是不是最大化」。
    /// </summary>
    public static void RememberForeground()
    {
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return;
        if (IsDesktopChrome(fg))
        {
            _lastAppForeground = IntPtr.Zero;   // 桌面 / 任务栏在前：没有「正在用的应用」
            return;
        }
        GetWindowThreadProcessId(fg, out uint pid);
        if (pid == GetCurrentProcessId()) return;   // 自己的盒子 / 面板在前：留着上一次的记录
        _lastAppForeground = fg;
    }

    /// <summary>上一次前台的宿主应用是否最大化（拿不到就按「没最大化」处理，面板照常弹在最前）。</summary>
    public static bool LastAppMaximized()
    {
        var h = _lastAppForeground;
        if (h == IntPtr.Zero || !IsWindow(h)) return false;
        return IsZoomed(h);
    }

    /// <summary>壁纸层 / 图标层：Z 序里最有资格当「底」的窗口。</summary>
    private static bool IsShellWallpaper(IntPtr hwnd) => ClassNameOf(hwnd) is "Progman" or "WorkerW";

    /// <summary>桌面外壳（壁纸层 + 任务栏）：命中这里不算「某个应用在用」。</summary>
    private static bool IsDesktopChrome(IntPtr hwnd) =>
        IsShellWallpaper(hwnd) || ClassNameOf(hwnd) is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";

    /// <summary>
    /// 沿 Z 序往下走，判断窗口现在待在哪个带里。
    /// 走到桌面壳就是「在桌面层」；中途遇到普通应用窗口是「越级」；
    /// 一路走到底都没见着壳，说明被压到壁纸下面去了。
    /// </summary>
    private static ZBand MeasureBand(IntPtr hwnd)
    {
        var shell = DesktopShell();
        uint self = GetCurrentProcessId();
        var cur = hwnd;

        for (int i = 0; i < MaxWalk; i++)
        {
            cur = GetWindow(cur, GW_HWNDNEXT);
            if (cur == IntPtr.Zero) return ZBand.BelowShell;   // 走到头都没有壳：跑到壁纸下面了
            if (cur == shell) return ZBand.OnDesktop;          // 到桌面壳了，位置正确
            if (IsShellWallpaper(cur)) return ZBand.OnDesktop;  // WorkerW / Progman 的变体
            if (IsOrdinaryWindow(cur, self)) return ZBand.AboveOrdinary;
        }

        // 走了 MaxWalk 格都没下结论：宁可不动作，也不要把盒子乱挪
        return ZBand.OnDesktop;
    }

    /// <summary>
    /// 「普通应用窗口」= 用户能在上面办公的那种窗口：可见、没最小化、有实际面积、不属于本程序。
    ///
    /// 必须排掉这几类，否则判定会失真：
    /// <list type="bullet">
    ///   <item>输入法 / 托盘宿主 / 各种 helper 的隐藏窗口 —— 它们散落在 Z 序各处；</item>
    ///   <item>最小化窗口 —— 它们仍带 WS_VISIBLE，但此刻并不占用屏幕；</item>
    ///   <item>本程序自己的面板、菜单宿主 —— 面板本来就该浮在盒子上面。</item>
    /// </list>
    /// </summary>
    private static bool IsOrdinaryWindow(IntPtr hwnd, uint self)
    {
        if (!IsWindowVisible(hwnd)) return false;
        if (IsIconic(hwnd)) return false;
        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == self) return false;
        if (!GetWindowRect(hwnd, out var r)) return false;
        return r.Width > 0 && r.Height > 0;
    }

    private static string ClassNameOf(IntPtr hwnd)
    {
        var buf = new System.Text.StringBuilder(64);
        return GetClassName(hwnd, buf, buf.Capacity) > 0 ? buf.ToString() : "";
    }

    /// <summary>
    /// 闸门判定：这次 Z 序请求要不要改写成「沉底」。
    /// 拆成纯函数是为了能单测 —— 它决定的是"盒子会不会爬到应用上面"，值得有回归。
    /// </summary>
    /// <param name="topmost">这个盒子是否被用户显式勾了「置顶」。</param>
    /// <param name="changesZOrder">这次请求是否真的会动 Z 序（否则只是移动 / 改尺寸）。</param>
    /// <param name="insertAfter">请求落位的目标窗口。</param>
    internal static bool ShouldHoldDown(bool topmost, bool changesZOrder, long insertAfter)
    {
        if (topmost) return false;                    // 用户显式置顶：放行
        if (!changesZOrder) return false;             // 只是移动 / 改尺寸，Z 序没变
        return insertAfter != HwndBottom.ToInt64();   // 已经到底了就不重复下发
    }

    private static void HoldDown(IntPtr lParam, bool topmost)
    {
        if (topmost) return;
        var pos = Marshal.PtrToStructure<WindowPos>(lParam);
        bool changesZOrder = (pos.flags & SWP_NOZORDER) == 0;
        if (!ShouldHoldDown(topmost, changesZOrder, pos.hwndInsertAfter.ToInt64())) return;

        // 原地改写 lParam：窗口管理器按改过的结构落 Z 序，不存在"先抬后压"的闪烁
        pos.hwndInsertAfter = HwndBottom;
        Marshal.StructureToPtr(pos, lParam, false);
    }

    private static IntPtr DesktopShell()
    {
        // GetShellWindow 返回的就是 Progman；explorer 闹脾气时退回到按类名找
        var hwnd = GetShellWindow();
        return hwnd != IntPtr.Zero ? hwnd : FindWindow("Progman", null);
    }

    private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex) =>
        IntPtr.Size == 8
            ? GetWindowLongPtr64(hWnd, nIndex)
            : new IntPtr(GetWindowLong32(hWnd, nIndex));

    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr value) =>
        IntPtr.Size == 8
            ? SetWindowLongPtr64(hWnd, nIndex, value)
            : new IntPtr(SetWindowLong32(hWnd, nIndex, value.ToInt32()));

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string lpClassName, string? lpWindowName);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int value);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr value);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect lpRect);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentProcessId();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);
}
