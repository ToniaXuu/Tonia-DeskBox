using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using ToniaDeskBox.Models;

namespace ToniaDeskBox.Services;

/// <summary>
/// 托盘图标 + 右键菜单。
///
/// 图标走原生 <see cref="TrayIcon"/>（Shell_NotifyIcon），不再依赖 WinForms；
/// 菜单仍是 WPF ContextMenu，与盒子 / 面板 / 设置窗口共用同一套 Theme.* 笔刷
/// （WinForms ContextMenuStrip 无法套用应用主题）。
/// </summary>
public class TrayService : IDisposable
{
    private readonly TrayIcon _trayIcon;
    private readonly AppConfig _config;
    // 数据根可在设置里迁移，所以取实时值而不是构造时快照
    private readonly Func<string> _dataRoot;
    private readonly Action<string>? _log;
    private byte[]? _appIcon;
    private int _beats;
    private ContextMenu? _openMenu;
    // 托盘菜单没有父窗口：给 Popup 一个不可见的宿主席位，否则菜单会立刻自行关闭
    private Window? _menuHost;
    private IntPtr _prevForeground;

    public event Action? NewBoxRequested;
    public event Action? MapFolderRequested;
    public event Action? ShowAllRequested;
    public event Action? HideAllRequested;
    public event Action? TidyRequested;
    public event Action? RestoreRequested;
    public event Action? AutoSortRequested;
    public event Action<bool>? AutoStartToggled;
    public event Action? GlobalSettingsRequested;
    public event Action? ExportRequested;
    public event Action? UpdateRequested;
    public event Action? ImportRequested;
    public event Action? ExitRequested;

    public TrayService(AppConfig config, Func<string> dataRoot, Action<string>? log = null)
    {
        _config = config;
        _dataRoot = dataRoot;
        _log = log;

        _trayIcon = new TrayIcon("Tonia-DeskBox")
        {
            // DPI / 任务栏尺寸变化时，TrayIcon 需要重新取一份 ICO 字节挑合适尺寸
            IconProvider = AppIconService.LoadTrayIconBytes,
            Logger = message => _log?.Invoke($"[托盘] {message}"),
        };
        _trayIcon.ContextMenuRequested += ShowMenu;
        // 双击托盘直接呼出全部盒子：和全局热键是同一套动作
        _trayIcon.DoubleClicked += () => ShowAllRequested?.Invoke();
        SetIcon();

        // 系统深浅色切换时同步托盘图标（窗口标题栏图标由 DynamicResource 自动刷新）
        AppIconService.ThemeChanged += OnThemeChanged;
    }

    /// <summary>图标是否真的挂在任务栏上（供自愈节拍判断，也方便排查）。</summary>
    public bool IsIconAttached => _trayIcon.IsAttached;

    private void SetIcon()
    {
        _appIcon = AppIconService.LoadTrayIconBytes();
        if (_appIcon == null) _log?.Invoke("[托盘] 取不到 ICO 字节，退回系统默认图标");
        if (!_trayIcon.SetIcon(_appIcon)) _log?.Invoke("[托盘] 图标挂载失败，交给自愈节拍重试");
    }

    /// <summary>
    /// 托盘的自愈入口，由 App 的自愈定时器（3s）调用。
    ///
    /// 两层节奏：句柄没了（首启时资源没读到 / 被销毁）就整份重建；
    /// 句柄还在就只做挂载探针 —— 已挂载时每 10 拍（约 30s）探一次，未挂载时每拍都试
    /// （<see cref="TrayIcon.EnsureVisible"/> 内部有 4s→60s 退避，不会打爆 explorer）。
    /// 探针本身是 NIM_MODIFY，图标在位时对用户完全无感。
    /// </summary>
    public void EnsureIconAttached()
    {
        if (!_trayIcon.HasIcon)
        {
            SetIcon();
            return;
        }

        if (_trayIcon.IsAttached && ++_beats % 10 != 0) return;
        _trayIcon.EnsureVisible();
    }

    // ---------- 托盘菜单（WPF，与其它窗口同一套外观） ----------

    private void ShowMenu()
    {
        // 托盘图标连续点两次时先收掉旧菜单，避免叠两层
        if (_openMenu != null)
        {
            _openMenu.IsOpen = false;
            _openMenu = null;
        }

        var menu = new ContextMenu
        {
            PlacementTarget = GetMenuHost(),
            Placement = PlacementMode.MousePoint,
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = 13,
        };

        // 托盘菜单没有「所属盒子」，跟随全局默认外观；没配过就取第一个盒子的外观
        // 主题模式下底色由主题接管，所以还要过一层 ResolveColor
        var (back, opacity) = ResolveAppearance();
        AppearanceTheme.Attach(menu).Update(
            ThemeService.ResolveColor(back), opacity, "托盘菜单",
            // 不再夹 0.96：那个下限让滑杆 0~96 整段无效，和「菜单最低」的语义直接冲突
            minAlpha: _config.Settings.MenuOpacity);

        AddItem(menu, "新建盒子", () => NewBoxRequested?.Invoke());
        AddItem(menu, "映射文件夹…", () => MapFolderRequested?.Invoke());
        menu.Items.Add(new Separator());
        AddItem(menu, "显示全部", () => ShowAllRequested?.Invoke());
        AddItem(menu, "隐藏全部", () => HideAllRequested?.Invoke());
        menu.Items.Add(new Separator());
        AddItem(menu, "一键整理桌面…", () => TidyRequested?.Invoke());
        AddItem(menu, "一键恢复桌面…", () => RestoreRequested?.Invoke());
        AddItem(menu, "整理盒子", () => AutoSortRequested?.Invoke());
        menu.Items.Add(new Separator());
        AddItem(menu, "全局盒子设置…", () => GlobalSettingsRequested?.Invoke());

        // 勾选状态以**注册表**为准，不用本对象里的状态位：
        // 菜单是每次点开重建的，而"开机自启"的真实状态只有一处权威来源（Run 键）。
        // 以前这里吃的是构造时抓的 bool 快照，于是点开 → 勾上 → 再点开又是空的。
        var miAuto = AddItem(menu, "开机自启", null);
        miAuto.IsCheckable = true;
        miAuto.IsChecked = AutoStartService.IsEnabled();
        miAuto.Click += (_, _) =>
        {
            // 勾选已经被 WPF 翻转成「用户想要的那个值」，交给 App 去写注册表
            AutoStartToggled?.Invoke(miAuto.IsChecked);
            // 写完回读：写失败（组策略 / 安全软件拦截）时，界面上的勾不能替系统说谎
            miAuto.IsChecked = AutoStartService.IsEnabled();
        };

        AddItem(menu, "打开数据目录", () =>
        {
            var dir = _dataRoot();
            try
            {
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                Process.Start("explorer.exe", dir);
            }
            catch
            {
                // 外置盘被拔掉等情况：不弹窗打断，用户可在设置里看到实际路径
            }
        });
        AddItem(menu, "导出备份（Zip）…", () => ExportRequested?.Invoke());
        AddItem(menu, "导入备份（Zip）…", () => ImportRequested?.Invoke());
        menu.Items.Add(new Separator());
        AddItem(menu, "检查更新…", () => UpdateRequested?.Invoke());
        menu.Items.Add(new Separator());
        AddItem(menu, "退出", () => ExitRequested?.Invoke());

        _openMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_openMenu, menu)) _openMenu = null;
            RestoreForeground();
        };
        // 先在「菜单还没弹出」时把宿主窗口激活为前台：之后点别处 / Esc 才会交给本线程处理。
        // 反过来（弹完再抢前台）会让 Popup 失去捕获、菜单立刻消失。
        _prevForeground = GetForegroundWindow();
        _menuHost?.Activate();
        menu.IsOpen = true;
    }

    // 1×1 全透明宿主：不出现在任务栏/Alt+Tab，只作为菜单的 PlacementTarget 与宿主窗口
    private Window GetMenuHost()
    {
        if (_menuHost is { IsLoaded: true }) return _menuHost;

        _menuHost = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            ShowActivated = true,
            ResizeMode = ResizeMode.NoResize,
            Width = 1,
            Height = 1,
            Left = SystemParameters.WorkArea.Right - 1,
            Top = SystemParameters.WorkArea.Bottom - 1,
        };
        _menuHost.Show();
        return _menuHost;
    }

    private static MenuItem AddItem(ContextMenu menu, string header, Action? action)
    {
        var mi = new MenuItem { Header = header };
        if (action != null) mi.Click += (_, _) => action();
        menu.Items.Add(mi);
        return mi;
    }

    private (string BackColor, double Opacity) ResolveAppearance()
    {
        if (_config.Settings.Global is { } g) return (g.BackColor, g.Opacity);
        if (_config.Boxes.FirstOrDefault() is { } b) return (b.BackColor, b.Opacity);
        return (AppearanceTheme.DefaultBackColor, AppearanceTheme.DefaultOpacity);
    }

    // 菜单收起后把前台还给调用前的窗口，避免焦点停在这个 1×1 透明宿主上
    private void RestoreForeground()
    {
        if (_prevForeground == IntPtr.Zero) return;
        var prev = _prevForeground;
        _prevForeground = IntPtr.Zero;
        try { SetForegroundWindow(prev); }
        catch { }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    // ---------- 图标主题 ----------

    private void OnThemeChanged() => SetIcon();

    public void Dispose()
    {
        AppIconService.ThemeChanged -= OnThemeChanged;
        if (_openMenu != null)
        {
            _openMenu.IsOpen = false;
            _openMenu = null;
        }
        _menuHost?.Close();
        _menuHost = null;
        _trayIcon.Dispose();
        _appIcon = null;
    }
}
