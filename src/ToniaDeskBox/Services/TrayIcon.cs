using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;

namespace ToniaDeskBox.Services;

/// <summary>
/// 原生托盘图标（Shell_NotifyIcon），替掉原来的 <c>System.Windows.Forms.NotifyIcon</c>。
///
/// 为什么要自己写：整个 WinForms 程序集的唯一用途就是这一个托盘图标，
/// 却把 UseWindowsForms 打开、把另一套 UI 框架链路（含 System.Drawing）拖进进程，
/// 同时抬高安装体积与内存基线。这里只保留必要的一点点 P/Invoke：
/// 一个消息窗口接收托盘回调 + ICO 字节直接转 HICON。
///
/// 三个曾经踩过的坑，改这里之前先看清楚：
/// <list type="number">
///   <item>
///     <b>宿主窗口必须是隐藏的顶层窗口，不能是 HWND_MESSAGE 消息专用窗口。</b>
///     <c>TaskbarCreated</c> 走 <c>HWND_BROADCAST</c>，而广播只发给顶层窗口 ——
///     消息专用窗口按 Win32 定义就不接收广播。用消息专用窗口的后果是 explorer 一重启，
///     图标永久消失（旧的「靠广播自动重挂」其实从未生效过）。
///   </item>
///   <item>
///     <b>NIM_ADD / NIM_MODIFY 的返回值必须看。</b>shell 侧已经不认这个 uID 时
///     Modify 会失败；失败却不把状态位打回「未挂载」，之后每次刷新都在往空气上 Modify，
///     图标就再也回不来了。
///   </item>
///   <item>
///     <b>旧 HICON 只能在新图被 shell 收下之后再销毁。</b>反过来的话，托盘会有一瞬间
///     画在一个已释放的句柄上 —— 那就是「切深浅色时图标闪一下变空白」的由来。
///   </item>
/// </list>
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const int WM_APP = 0x8000;
    private const int CallbackMessage = WM_APP + 1;   // 自用消息号，只在本进程内有效
    private const uint TrayIconId = 1;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_CONTEXTMENU = 0x007B;
    private const int WM_SETTINGCHANGE = 0x001A;
    private const int WM_DPICHANGED = 0x02E0;

    private const int LR_DEFAULTCOLOR = 0x0000;

    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    private const int SM_CXSMICON = 49;

    /// <summary>右键托盘图标（含键盘唤出的上下文菜单）。</summary>
    public event Action? ContextMenuRequested;
    /// <summary>左键双击托盘图标。</summary>
    public event Action? DoubleClicked;

    /// <summary>
    /// 图标字节来源。DPI / 任务栏尺寸变化时用它重新挑一张合适尺寸的图；
    /// 为空则只重挂现有句柄、不重建位图。
    /// </summary>
    public Func<byte[]?>? IconProvider { get; set; }

    /// <summary>诊断日志出口（由 <see cref="TrayService"/> 接到 Store.Log）。只在状态跃迁时写。</summary>
    public Action<string>? Logger { get; set; }

    private readonly HwndSource _source;
    private readonly IntPtr _hwnd;
    private readonly uint _taskbarCreatedMessage;
    private readonly string _tooltip;

    private IntPtr _hIcon;          // 我们自己持有、准备交给 shell 的那一张
    private bool _hIconOwned;       // true = CreateIconFromResourceEx 造的，需要我们自己销毁
    private IntPtr _shellIcon;      // shell 已经确认收下的那一张（替换成功后才更新）
    private bool _shellIconOwned;

    private bool _added;            // shell 是否确认挂上了（Shell_NotifyIcon 的返回值）
    private int _iconSize = 16;
    private int _failures;
    private int _lastError;         // 紧跟在 Shell_NotifyIcon 之后取的 last error，只用于日志
    private DateTime _retryAfter;
    private bool _disposed;

    /// <summary>图标当前是否真的挂在任务栏上（最后一次 Shell_NotifyIcon 的结果）。</summary>
    public bool IsAttached => _added;

    /// <summary>是否已经持有可用的图标句柄（避免每拍都重建位图）。</summary>
    public bool HasIcon => _hIcon != IntPtr.Zero;

    public TrayIcon(string tooltip)
    {
        _tooltip = Trim(tooltip);

        // 隐藏的**顶层**窗口：ParentWindow 留 0（不是 HWND_MESSAGE），
        // 用 WS_POPUP + WS_EX_TOOLWINDOW 既保证是顶层（能收到 TaskbarCreated 广播），
        // 又不会出现在任务栏 / Alt+Tab 里。窗口自己不 Show，天然不可见。
        var parameters = new HwndSourceParameters("ToniaDeskBox.TrayHost")
        {
            WindowStyle = WS_POPUP,
            ExtendedWindowStyle = WS_EX_TOOLWINDOW,
            Width = 0,
            Height = 0,
            PositionX = -32000,
            PositionY = -32000,
        };
        _source = new HwndSource(parameters);
        _hwnd = _source.Handle;
        _source.AddHook(WndProc);
        _iconSize = SystemSmallIconSize();

        // explorer 重启后托盘图标会被清空，需要等它广播 TaskbarCreated 再重新挂。
        // 注意这条广播只有在宿主是顶层窗口时才收得到（见类注释第 1 条）。
        _taskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");
    }

    /// <summary>装入 ICO 字节并显示图标。传 null 时退回系统默认应用图标。</summary>
    public bool SetIcon(byte[]? ico)
    {
        var size = SystemSmallIconSize();
        var next = ico != null ? CreateHIcon(ico, size) : IntPtr.Zero;
        var owned = next != IntPtr.Zero;
        if (!owned)
        {
            // 图标资源缺失 / 解析失败：退回系统默认图标，至少别让托盘空着
            next = LoadIcon(IntPtr.Zero, IDI_APPLICATION);
            if (next == IntPtr.Zero)
            {
                Log("图标资源不可用，保留当前托盘图标");
                return false;
            }
            Log("ICO 解析失败，退回系统默认应用图标");
        }

        _iconSize = size;
        return Swap(next, owned);
    }

    /// <summary>
    /// 自愈节拍用：不重建位图，只确认「图标还挂在 shell 上」，掉了就重挂。
    /// 内部带退避，反复失败也不会每拍都去戳 explorer。
    /// </summary>
    public bool EnsureVisible()
    {
        if (_hIcon == IntPtr.Zero) return false;
        if (DateTime.UtcNow < _retryAfter) return false;

        if (Apply())
        {
            _failures = 0;
            _retryAfter = default;
            return true;
        }

        _failures++;
        // 4s → 8s → 16s → 32s → 60s：首启早于 shell 就绪时靠它兜住，又不至于刷屏
        _retryAfter = DateTime.UtcNow.AddSeconds(Math.Min(4 << Math.Min(_failures - 1, 4), 60));
        return false;
    }

    /// <summary>把新句柄交给 shell；只有 shell 收下了才释放旧句柄。</summary>
    private bool Swap(IntPtr next, bool owned)
    {
        var prev = _hIcon;
        var prevOwned = _hIconOwned;
        _hIcon = next;
        _hIconOwned = owned;

        if (!Apply())
        {
            // 没交上去：状态回滚，这张新图由我们自己销毁，旧图继续留着给下一拍用
            _hIcon = prev;
            _hIconOwned = prevOwned;
            if (owned) DestroyIcon(next);
            _failures++;
            return false;
        }

        _failures = 0;
        _retryAfter = default;

        var shellPrev = _shellIcon;
        var shellPrevOwned = _shellIconOwned;
        _shellIcon = next;
        _shellIconOwned = owned;

        // 新图已被 shell 接住，现在才能释放旧的
        if (prevOwned && prev != IntPtr.Zero && prev != next) DestroyIcon(prev);
        if (shellPrevOwned && shellPrev != IntPtr.Zero && shellPrev != next && shellPrev != prev)
            DestroyIcon(shellPrev);

        return true;
    }

    /// <summary>挂载或更新；Modify 失败时自动降级为 Add（这是「丢了回不来」的关键修复点）。</summary>
    private bool Apply()
    {
        if (_added)
        {
            if (TryModify()) return true;

            // shell 已经不认这个 uID 了（explorer 内部重建 / 图标被丢弃）。
            // 旧实现把返回值直接丢掉、_added 一直为 true，于是后续每次刷新都在
            // 往不存在的图标上 Modify —— 图标永久消失。
            _added = false;
            Log($"NIM_MODIFY 失败（Win32 错误码 {_lastError}），降级为 NIM_ADD 重挂");
        }

        if (TryAdd())
        {
            Log("托盘图标已挂载");
            return true;
        }

        // Add 也可能栽在「同名 uID 其实还在」上（比如我们误判了 explorer 重启）。
        // 用 Modify 当存在性探针：能过就说明图标本来就位，把状态捞回来，别白白重试到天荒地老。
        if (TryModify())
        {
            _added = true;
            Log($"NIM_ADD 返回失败（Win32 错误码 {_lastError}），但 NIM_MODIFY 通过：图标仍在位");
            return true;
        }

        Log($"NIM_ADD 失败（Win32 错误码 {_lastError}），等待下一拍重试");
        return false;
    }

    private bool TryAdd()
    {
        var data = NewData();
        data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        data.uCallbackMessage = CallbackMessage;
        data.hIcon = _hIcon;
        _added = Shell_NotifyIcon(NIM_ADD, ref data);
        _lastError = Marshal.GetLastWin32Error();
        return _added;
    }

    private bool TryModify()
    {
        var data = NewData();
        data.uFlags = NIF_ICON | NIF_TIP;
        data.hIcon = _hIcon;
        var ok = Shell_NotifyIcon(NIM_MODIFY, ref data);
        _lastError = Marshal.GetLastWin32Error();
        return ok;
    }

    private NOTIFYICONDATA NewData() => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _hwnd,
        uID = TrayIconId,
        szTip = _tooltip,
        szInfo = "",
        szInfoTitle = "",
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == CallbackMessage)
        {
            switch (lParam.ToInt64() & 0xFFFF)
            {
                case WM_RBUTTONUP:
                case WM_CONTEXTMENU:
                    ContextMenuRequested?.Invoke();
                    handled = true;
                    break;
                case WM_LBUTTONDBLCLK:
                    DoubleClicked?.Invoke();
                    handled = true;
                    break;
            }
        }
        else if (_taskbarCreatedMessage != 0 && msg == (int)_taskbarCreatedMessage)
        {
            // 新任务栏已经把旧图标丢了：状态打回未挂载，重新挂一次。
            // 这里必须**延后**执行 —— 此刻我们正处在 explorer 的广播回调里（SendMessageTimeout），
            // 直接在回调里反向调 Shell_NotifyIcon 有互相等待的风险。
            _added = false;
            _failures = 0;
            _retryAfter = default;
            Log("收到 TaskbarCreated，重新挂载托盘图标");
            Post(() => EnsureVisible());
        }
        else if (msg == WM_SETTINGCHANGE || msg == WM_DPICHANGED)
        {
            // 任务栏尺寸 / DPI 变了：小图标该换另一档尺寸（16/20/24…）。
            // 同样延后执行，避开广播回调栈。
            Post(RefreshIconSize);
        }
        return IntPtr.Zero;
    }

    /// <summary>延后到本轮消息处理完再执行，避免在 explorer 的广播回调里反向调用 shell。</summary>
    private void Post(Action action)
    {
        if (_disposed) return;
        try
        {
            _source.Dispatcher.BeginInvoke(DispatcherPriority.Background, action);
        }
        catch (InvalidOperationException)
        {
            // Dispatcher 已关：进程正在退出，不必再折腾图标
        }
    }

    /// <summary>尺寸档位真的变了才重建图标，避免每次 WM_SETTINGCHANGE 都换一张位图。</summary>
    private void RefreshIconSize()
    {
        if (_disposed) return;
        var size = SystemSmallIconSize();
        if (size == _iconSize) return;

        var bytes = IconProvider?.Invoke();
        if (bytes == null)
        {
            // 拿不到字节就只重挂现有句柄，尺寸将就一下
            _iconSize = size;
            EnsureVisible();
            return;
        }
        SetIcon(bytes);
    }

    /// <summary>任务栏小图标当前应该用的像素尺寸（跟随 DPI）。</summary>
    private int SystemSmallIconSize()
    {
        const int fallback = 16;
        try
        {
            var dpi = _hwnd != IntPtr.Zero ? GetDpiForWindow(_hwnd) : 0;
            if (dpi == 0) dpi = 96;
            var size = GetSystemMetricsForDpi(SM_CXSMICON, dpi);
            return size > 0 ? size : fallback;
        }
        catch (EntryPointNotFoundException)
        {
            // Win10 1607 之前没有这个 API
            var size = GetSystemMetrics(SM_CXSMICON);
            return size > 0 ? size : fallback;
        }
        catch (DllNotFoundException)
        {
            return fallback;
        }
    }

    private void Log(string message) => Logger?.Invoke(message);

    private static string Trim(string text)
    {
        // szTip 只有 128 个字符（含结尾 \0），超长会让 Shell_NotifyIcon 直接失败
        const int max = 127;
        if (string.IsNullOrEmpty(text)) return "Tonia-DeskBox";
        return text.Length <= max ? text : text[..max];
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_added)
        {
            var data = NewData();
            if (!Shell_NotifyIcon(NIM_DELETE, ref data))
                Log($"NIM_DELETE 失败（Win32 错误码 {Marshal.GetLastWin32Error()}）");
            _added = false;
        }

        if (_hIconOwned && _hIcon != IntPtr.Zero) DestroyIcon(_hIcon);
        if (_shellIconOwned && _shellIcon != IntPtr.Zero && _shellIcon != _hIcon)
            DestroyIcon(_shellIcon);
        _hIcon = IntPtr.Zero;
        _shellIcon = IntPtr.Zero;

        _source.RemoveHook(WndProc);
        _source.Dispose();
    }

    // ---------- ICO → HICON ----------

    /// <summary>
    /// 从 .ico 文件字节里挑一张最接近目标尺寸的图，转成 HICON。
    /// 走 CreateIconFromResourceEx 而不是先写临时文件，避免在系统盘留垃圾。
    /// </summary>
    private static IntPtr CreateHIcon(byte[] ico, int size)
    {
        try
        {
            if (ico.Length < 6) return IntPtr.Zero;
            int count = BitConverter.ToUInt16(ico, 4);
            if (count <= 0) return IntPtr.Zero;

            int bestOffset = -1, bestLength = 0, bestScore = int.MaxValue;
            for (int i = 0; i < count; i++)
            {
                int entry = 6 + i * 16;
                if (entry + 16 > ico.Length) break;

                int w = ico[entry] == 0 ? 256 : ico[entry];   // 0 表示 256
                int length = (int)BitConverter.ToUInt32(ico, entry + 8);
                int offset = (int)BitConverter.ToUInt32(ico, entry + 12);
                if (length <= 0 || offset < 0 || offset + length > ico.Length) continue;

                // 优先精确命中，其次比目标略大的（缩小比放大清楚），最后才是更大的图
                int score = w == size ? 0 : w > size ? w - size : 1000 + (size - w);
                if (score < bestScore)
                {
                    bestScore = score;
                    bestOffset = offset;
                    bestLength = length;
                }
            }

            if (bestOffset < 0) return IntPtr.Zero;

            var bits = new byte[bestLength];
            Buffer.BlockCopy(ico, bestOffset, bits, 0, bestLength);
            return CreateIconFromResourceEx(bits, (uint)bits.Length, true, 0x00030000,
                size, size, LR_DEFAULTCOLOR);
        }
        catch
        {
            // 图标解析失败不该影响托盘可用性：调用方会退回系统默认图标
            return IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    private static readonly IntPtr IDI_APPLICATION = new(32512);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconFromResourceEx(
        byte[] presbits, uint dwResSize, bool fIcon, uint dwVer,
        int cxDesired, int cyDesired, uint flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIcon(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);
}
