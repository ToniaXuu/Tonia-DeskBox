using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace ToniaDeskBox.Services;

public static class SnapService
{
    private const double Threshold = 12;

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int X, int Y, int cx, int cy, uint uFlags);

    private struct Info
    {
        public PixelRect Wa;
        public double Dpi;
    }

    private static bool GetInfo(Window window, out Info info)
    {
        info = default;
        // 窗口矩形含两侧投影留白，实际可用尺寸必须扣除 ShadowPad*2
        if (window.ActualWidth <= BoxMetrics.ShadowPad * 2 || window.ActualHeight <= BoxMetrics.ShadowPad * 2)
            return false;
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return false;
        info.Wa = ScreenUtil.WorkAreaPx(hwnd);
        info.Dpi = VisualTreeHelper.GetDpi(window).PixelsPerDip;
        return true;
    }

    /// <summary>
    /// 取一个盒子窗口的「可见卡片矩形」：扣掉四边投影留白（ShadowPad）。
    /// 吸附、贴盒、防重叠、夹回工作区全部在这套坐标里算，返回的 left/top 是卡片左上角。
    /// </summary>
    private static bool CardOf(Window window, out double left, out double top, out double width, out double height)
    {
        double pad = BoxMetrics.ShadowPad;
        width = window.ActualWidth - pad * 2;
        height = window.ActualHeight - pad * 2;
        left = window.Left + pad;
        top = window.Top + pad;
        return width > 0 && height > 0 && !double.IsNaN(left) && !double.IsNaN(top);
    }

    // 盒子和盒子吸附时不再边贴边，而是留一条可调的缝：贴合太紧时两张卡的
    // 1px 白边 + 外投影会叠在一起，看着像一整块拼接的板子。值来自全局设置。
    private static double Gap => BoxPlacementService.Gap;

    /// <summary>
    /// 拖动定位（纯几何，不读窗口状态）：从期望位置算完 边缘吸附 → 贴盒 → 碰撞约束，
    /// 返回卡片的合法左上角。
    ///
    /// 与旧实现的区别：边界钳制在约束求解内部完成，贴盒吸附也要先通过"不越界、不撞盒"
    /// 校验才会被采纳 —— 不会出现推出重叠后又被夹回屏幕、重新压到邻盒上的情况。
    /// </summary>
    public static (double X, double Y) ComputeDragPosition(
        double desiredLeft, double desiredTop,
        double prevLeft, double prevTop,
        double w, double h,
        BoxArea workArea,
        IReadOnlyList<BoxArea> obstacles)
    {
        double l = desiredLeft, t = desiredTop;

        SnapEdges(ref l, ref t, w, h, workArea);

        if (obstacles.Count > 0)
        {
            double sl = l, st = t;
            SnapBoxes(ref sl, ref st, w, h, obstacles);
            bool inBounds = sl >= workArea.X - 0.5 && st >= workArea.Y - 0.5
                            && sl + w <= workArea.Right + 0.5 && st + h <= workArea.Bottom + 0.5;
            if (inBounds && !DragConstraintService.Collides(sl, st, w, h, obstacles, Gap))
            {
                l = sl;
                t = st;
            }
        }

        return DragConstraintService.ResolveDrag(l, t, prevLeft, prevTop, w, h, workArea, obstacles, Gap);
    }

    /// <summary>
    /// 用一次 <c>SetWindowPos</c> 把盒子窗口挪到指定卡片位置。
    ///
    /// 旧实现每帧分别写 <c>Window.Left</c> / <c>Window.Top</c>，一帧两次 SetWindowPos 且
    /// 每次都要穿过 WPF 的窗口位置属性管线；拖动时这是最大的单帧开销。
    /// 这里直接走 Win32 单次移动（SWP_NOZORDER 不碰 Z 序、SWP_NOACTIVATE 不抢焦点），
    /// WPF 会随 WM_MOVE 同步回 Left/Top，LocationChanged 仍会正常触发。
    /// </summary>
    public static bool MoveCardWindow(IntPtr hwnd, double cardLeft, double cardTop, double dpi)
    {
        if (hwnd == IntPtr.Zero) return false;
        if (dpi <= 0 || double.IsNaN(dpi) || double.IsInfinity(dpi)) dpi = 1;
        double pad = BoxMetrics.ShadowPad;
        int x = (int)Math.Round((cardLeft - pad) * dpi);
        int y = (int)Math.Round((cardTop - pad) * dpi);
        return SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    // 返回是否真的修正了位置：调用方据此写回配置，同时避免无谓触发 LocationChanged
    public static bool ClampIntoScreen(Window window)
    {
        if (!GetInfo(window, out var info)) return false;
        if (!CardOf(window, out double l, out double t, out double w, out double h)) return false;
        var wa = new BoxArea(info.Wa.X / info.Dpi, info.Wa.Y / info.Dpi,
            info.Wa.Width / info.Dpi, info.Wa.Height / info.Dpi);
        var clamped = DragConstraintService.Clamp(l, t, w, h, wa);
        double pad = BoxMetrics.ShadowPad;
        if (Math.Abs(clamped.X - l) <= 0.1 && Math.Abs(clamped.Y - t) <= 0.1) return false;
        window.Left = clamped.X - pad;
        window.Top = clamped.Y - pad;
        return true;
    }

    // 注意单位：workArea 已换算成 DIP
    private static void SnapEdges(ref double l, ref double t, double w, double h, BoxArea wa)
    {
        double waX = wa.X, waY = wa.Y;
        double waW = wa.W, waH = wa.H;

        if (Math.Abs(l - waX) < Threshold)
            l = waX;
        else if (Math.Abs(l + w - (waX + waW)) < Threshold)
            l = waX + waW - w;

        if (Math.Abs(t - waY) < Threshold)
            t = waY;
        else if (Math.Abs(t + h - (waY + waH)) < Threshold)
            t = waY + waH - h;
    }

    private static void SnapBoxes(ref double l, ref double t, double w, double h, IReadOnlyList<BoxArea> obstacles)
    {
        foreach (var o in obstacles)
        {
            double oL = o.X, oT = o.Y, oActualW = o.W, oActualH = o.H;
            double oR = oL + oActualW, oB = oT + oActualH;
            double R = l + w, B = t + h;

            bool hSnapped = false;
            // 左右相邻：目标位置隔 Gap；贴边平移时也按 R + Gap / l - Gap 对齐。
            // 正好贴着（缝隙 0）时 R + Gap 与 oL 的差就是 Gap，仍落在 Threshold 内，
            // 会被轻轻弹开成有呼吸感的一条缝。
            if (Math.Abs(R + Gap - oL) <= Threshold) { l = oL - Gap - w; hSnapped = true; }
            else if (Math.Abs(l - Gap - oR) <= Threshold) { l = oR + Gap; hSnapped = true; }
            else if (Math.Abs(l - oL) < Threshold) { l = oL; hSnapped = true; }
            else if (Math.Abs(R - oR) < Threshold) { l = oR - w; hSnapped = true; }

            // 横排时水平对齐：水平方向已贴靠或重叠，且顶边足够接近
            double nL = l, nR = nL + w;
            bool hOverlap = nR > oL + 1 && nL < oR - 1;
            if ((hSnapped || hOverlap) && Math.Abs(t - oT) < Threshold)
                t = oT;

            bool vSnapped = false;
            if (Math.Abs(B + Gap - oT) <= Threshold) { t = oT - Gap - h; vSnapped = true; }
            else if (Math.Abs(t - Gap - oB) <= Threshold) { t = oB + Gap; vSnapped = true; }
            else if (Math.Abs(t - oT) < Threshold) { t = oT; vSnapped = true; }
            else if (Math.Abs(B - oB) < Threshold) { t = oB - h; vSnapped = true; }

            // 竖排时垂直对齐：垂直方向已贴靠或重叠，且左边足够接近
            double nT = t, nB = nT + h;
            bool vOverlap = nB > oT + 1 && nT < oB - 1;
            if ((vSnapped || vOverlap) && Math.Abs(l - oL) < Threshold)
                l = oL;
        }
    }
}
