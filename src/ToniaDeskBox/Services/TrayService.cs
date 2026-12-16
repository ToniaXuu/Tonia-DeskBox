using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace ToniaDeskBox.Services;

/// <summary>
/// 托盘图标 + 右键菜单。
///
/// 图标走原生 <see cref="TrayIcon"/>（Shell_NotifyIcon），不再依赖 WinForms；
/// 菜单是 WPF ContextMenu，与设置窗口共用同一套 Atrium 样式（SettingsStyles.xaml + S.* 笔刷），
/// 深浅色跟随系统；盒子的半透明 Theme.* 外观不再用于托盘菜单。
/// </summary>
public class TrayService : IDisposable
{
    private readonly TrayIcon _trayIcon;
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
    public event Action? GlobalSettingsRequested;
    public event Action? ExitRequested;

    public TrayService(Action<string>? log = null)
    {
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

        var menu = BuildMenu();
        menu.PlacementTarget = GetMenuHost();
        menu.Placement = PlacementMode.MousePoint;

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

    /// <summary>离屏截图 / 回归用：构建与托盘右键完全相同的一份菜单（不弹出）。</summary>
    internal ContextMenu BuildMenuForTest() => BuildMenu();

    private ContextMenu BuildMenu()
    {
        var menu = new ContextMenu();

        // 托盘菜单与设置窗口同一套 Atrium 外观：S.* 笔刷 + 圆角玻璃卡片 + 强调色悬停。
        // 深浅色跟随系统（ThemeService.LightForIcons），不再跟随盒子的半透明底色。
        menu.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/ToniaDeskBox;component/Windows/SettingsStyles.xaml"),
        });
        SettingsPalette.Apply(menu.Resources);
        menu.Style = (Style)menu.Resources["AtriumContextMenuStyle"];

        // 顶部品牌头：图标底托 + 应用名 + 右侧版本号，只展示不可命中
        menu.Items.Add(BuildHeader(menu));
        AddSeparator(menu);

        // 托盘只保留「高频动作 + 设置入口 + 退出」；低频管理项（开机自启、数据目录、
        // 备份、更新）与「整理盒子」统一收纳进外观设置，见外观设置的对应页面。
        AddItem(menu, "新建盒子", "plus", () => NewBoxRequested?.Invoke());
        AddItem(menu, "映射文件夹…", "folder-plus", () => MapFolderRequested?.Invoke());
        AddSeparator(menu);
        AddItem(menu, "显示全部", "eye", () => ShowAllRequested?.Invoke());
        AddItem(menu, "隐藏全部", "eye-off", () => HideAllRequested?.Invoke());
        AddSeparator(menu);
        AddItem(menu, "一键整理桌面…", "tidy", () => TidyRequested?.Invoke());
        AddItem(menu, "一键恢复桌面…", "restore", () => RestoreRequested?.Invoke());
        AddSeparator(menu);
        AddItem(menu, "外观设置…", "settings", () => GlobalSettingsRequested?.Invoke());
        AddSeparator(menu);
        AddItem(menu, "退出", "exit", () => ExitRequested?.Invoke(), danger: true);

        return menu;
    }

    private static FrameworkElement BuildHeader(ContextMenu menu)
    {
        var grid = new Grid
        {
            Margin = new Thickness(7, 6, 7, 5),
            IsHitTestVisible = false,
        };
        // 不用 Star 列：垂直 StackPanel 里 Star 会吃满可用宽度，把菜单整体撑宽。
        // 三列都按内容自动宽度，右侧版本号与标题之间留固定呼吸距。
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var tile = new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(9),
            Background = (Brush)menu.Resources["S.MenuIconTile"],
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (menu.TryFindResource("AppIcon") is ImageSource icon)
        {
            var image = new Image
            {
                Source = icon,
                Width = 18,
                Height = 18,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            tile.Child = image;
        }
        grid.Children.Add(tile);

        var title = new TextBlock
        {
            Text = "Tonia DeskBox",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)menu.Resources["S.Ink"],
            Margin = new Thickness(10, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(title, 1);
        grid.Children.Add(title);

        var version = new TextBlock
        {
            Text = $"v{UpdateService.CurrentVersion}",
            FontSize = 10.5,
            Foreground = (Brush)menu.Resources["S.Ink3"],
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(14, 0, 1, 2),
        };
        Grid.SetColumn(version, 2);
        grid.Children.Add(version);

        return grid;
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

    private MenuItem AddItem(ContextMenu menu, string header, string icon, Action? action, bool danger = false)
    {
        var mi = new MenuItem
        {
            Header = header,
            Icon = MenuIcons.Create(icon, "S.Ink"),
            Style = (Style)menu.Resources["AtriumMenuItemStyle"],
        };
        if (danger) mi.Tag = "danger";
        if (action != null) mi.Click += (_, _) => action();
        menu.Items.Add(mi);
        return mi;
    }

    private void AddSeparator(ContextMenu menu) =>
        menu.Items.Add(new Separator { Style = (Style)menu.Resources["AtriumMenuSeparatorStyle"] });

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
