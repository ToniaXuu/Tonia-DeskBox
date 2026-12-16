using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ToniaDeskBox.Models;
using ToniaDeskBox.Services;

namespace ToniaDeskBox.Windows;

public partial class BoxWindow : Window
{
    private const double ClickThreshold = 6;
    private const double InlineDragThreshold = 10;

    public BoxConfig Box { get; }

    private readonly AppConfig _config;
    private readonly ConfigStore _store;
    // 全窗口共用的主题笔刷；Update() 会原地改 Color，已引用的笔刷同步刷新
    private readonly AppearanceTheme _theme;
    private bool _dropActive;
    private PanelWindow? _panel;
    private BoxSettingsWindow? _settingsWindow;
    private bool _pressed;          // 左键已按下，等待判定是点击还是拖动
    private bool _dragging;         // 已越过阈值，进入实际拖动
    private bool _resizing;
    private System.Windows.Vector _grabOffset;
    private PixelPoint _dragStartPx;
    private double _dragDpi = 1;
    private BoxArea _dragCard;
    private readonly List<BoxArea> _dragObstacles = new();
    private readonly BoxWatcher _watcher;

    /// <summary>是否正在被拖动：守护 / 自愈 / 间距检查在此期间让路，避免拖动中途重排窗口。</summary>
    internal bool IsDragging => _dragging;

    /// <summary>映射盒看得见的是目标目录，普通盒是自己的数据目录。</summary>
    public bool IsPortal => ConfigStore.IsPortal(Box);
    public string SourceDir => _store.SourceDir(Box);

    // 内嵌网格
    private List<InlineItem> _inlineItems = new();
    private bool _inlinePressed;
    private Point _inlineDragStart;

    // 手柄调整大小
    private double _resizeStartW;
    private double _resizeStartH;
    private PixelPoint _resizeOrigin;   // 开始缩放时的屏幕光标位置
    private bool _resizeHeightFixed;
    private double _resizeDpi = 1;
    private double _resizeLeft;
    private double _resizeTop;

    public event Action<BoxConfig>? BoxDeleted;

    public BoxWindow(BoxConfig box, AppConfig config, ConfigStore store)
    {
        Box = box;
        _config = config;
        _store = store;

        InitializeComponent();
        // XAML 里已声明 AllowsTransparency=True：底色是半透明纯色，不再使用 DWM 亚克力。
        // 主题挂到窗口资源后，所有 Theme.* 动态资源都从这里解析。
        _theme = AppearanceTheme.Attach(this);

        // 窗口比可见卡片大一圈投影留白：配置里的 X/Y 记的是可见卡片左上角
        Left = box.X - BoxMetrics.ShadowPad;
        Top = box.Y - BoxMetrics.ShadowPad;
        ApplyAppearance();
        RefreshBadge();

        // 外部往盒目录里拷文件、或在资源管理器里删掉盒内文件：角标与缩略图必须自己跟上。
        // 否则用户会怀疑"是不是丢文件了"——这是信任问题，不是功能问题。
        _watcher = new BoxWatcher(SourceDir, OnDirectoryChanged);

        MouseEnter += (_, _) => ApplyInteractionBrush(hover: true);
        MouseLeave += (_, _) => ApplyInteractionBrush(hover: false);
        RootBorder.LostMouseCapture += OnBoxLostCapture;
        SizeChanged += (_, _) =>
        {
            UpdateShadowClip();
            // 预览态宽度由内容自适应：宽度变了可能压到同排邻盒，布局稳定后补一次间距检查
            if (IsLoaded && !_resizing) (Application.Current as App)?.QueueRowGapCheck();
        };
        // 面板实时跟随：盒子每次被系统移动都同步面板（定时器只有 16ms 粒度，会有一拍延迟）
        LocationChanged += (_, _) =>
        {
            if (_dragging) _panel?.FollowOwner();
        };
        Closed += (_, _) =>
        {
            // 窗口关闭时若还在拖动，先摘掉帧回调，避免 CompositionTarget 持有一个已关闭窗口的引用
            if (_dragging)
            {
                CompositionTarget.Rendering -= OnDragFrame;
                _dragging = false;
            }
            _panel?.Close();
            _settingsWindow?.Close();
            _watcher.Dispose();
        };
        Loaded += (_, _) =>
        {
            SnapService.ClampIntoScreen(this);
            _watcher.EnsureStarted();
        };
        // SizeToContent 在 Loaded 后才量出真实尺寸，首帧渲染完成后再钳制一次
        ContentRendered += (_, _) => SnapService.ClampIntoScreen(this);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (newDpi.PixelsPerDip > 0) _dragDpi = newDpi.PixelsPerDip;
        // 跨屏 DPI 变化后描边需要重新取 1 物理像素，否则会变粗/变细
        ApplyAppearance();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        // owner = 桌面壳（不进 Alt+Tab / Win+D 不影响），并装上 Z 序闸门：
        // 之后任何"往上抬"的请求都会被压回桌面层，盒子不会再浮到普通应用之上
        DesktopLayer.Attach(this, () => Box.Topmost);
    }

    /// <summary>explorer 重启后 Progman 换了 HWND：重新挂一次 owner，并压回桌面层。</summary>
    public void EnsureDesktopOwner()
    {
        if (!IsLoaded || Box.Topmost) return;
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            // 换了 owner 就等于换了「组」，原来的叠放位置已经没有意义：强制沉底一次。
            // owner 没变就走核验，位置本来就对的话连一次 SetWindowPos 都不会发。
            if (DesktopLayer.Repin(hwnd)) DesktopLayer.SendToBottom(hwnd);
            else DesktopLayer.Reassert(hwnd, topmost: false);
        }
        catch { }
    }

    /// <summary>
    /// 桌面层守护的一拍（由 App 的守护定时器与激活/面板弹出回调调用）。
    ///
    /// 只在**真的盖住了可见的应用窗口**时才压回桌面层 —— 判定交给 DesktopLayer 去
    /// 实测 Z 序，这里不猜。之所以要这一层，是因为有些重排既不是盒子发起的，
    /// 也不是发给盒子的（Win+D 抬高桌面组、面板激活连 owner 一起抬），闸门看不见。
    /// </summary>
    public void ReassertDesktopLayer()
    {
        if (Box.Topmost || !IsLoaded) return;
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            DesktopLayer.Reassert(hwnd, topmost: false);

            // 面板若也选了桌面层，它得跟着一起守：点面板里的任何东西都会把它激活、
            // 连 owner 一起抬到普通窗口最前，一拍不压回去就又是"盖住应用"。
            if (_panel is { OnDesktopLayer: true } panel) panel.ReassertDesktopLayer();
        }
        catch
        {
            // 叠放顺序不理想不值得打断正在进行的交互
        }
    }

    private void ApplyAppearance()
    {
        // 同一套 Theme.* 笔刷驱动表面、描边、文字、分类色；
        // 底色亮度决定前景是白墨还是深墨，白底不会再出现白字。
        _theme.Update(Box);
        // 透明度只作用在底色笔刷上，窗口本身保持不透明，文字永远清晰
        Opacity = 1.0;

        RootBorder.CornerRadius = Box.Rounded ? new CornerRadius(Box.CornerSize) : new CornerRadius(0);
        ShadowCaster.CornerRadius = RootBorder.CornerRadius;
        CardTint.CornerRadius = RootBorder.CornerRadius;
        SurfaceSheen.CornerRadius = RootBorder.CornerRadius;

        // 描边宽度取「恰好 1 物理像素」：0.5 DIP 在 175% 缩放下是 0.875px，会被抗锯齿
        // 抹成两行灰白；1/dpiScale 才是任务栏那种又细又锐的单像素亮线。
        // 描边 + 内边距总占位保持 13/11（BoxMetrics.PaddingH 依赖这个值），布局不受影响。
        double dpiScale = 1;
        try { dpiScale = VisualTreeHelper.GetDpi(this).DpiScaleX; } catch { }
        if (dpiScale <= 0) dpiScale = 1;
        double hair = 1.0 / dpiScale;
        RootBorder.BorderThickness = new Thickness(hair);
        double padX = 13 - hair, padY = 11 - hair;
        RootBorder.Padding = new Thickness(padX, padY, padX, padY);
        UpdateShadowClip();
        Topmost = Box.Topmost;
        NameText.Text = Box.Name;
        PortalTag.Visibility = IsPortal ? Visibility.Visible : Visibility.Collapsed;
        PortalTag.ToolTip = IsPortal ? $"映射自：{SourceDir}" : null;
        ApplySizeMode();
        ApplyInteractionBrush(IsMouseOver);
    }

    /// <summary>
    /// 投影遮罩 = 「窗口内整块矩形」减去「可见卡片圆角矩形」。
    /// ShadowCaster 用实心黑做投影源，但它的本体只允许出现在卡片之外：
    /// 环形裁剪切掉卡片内部后，半透明表面不会被实心背板堵死，只留下外侧的柔和阴影。
    /// </summary>
    private void UpdateShadowClip()
    {
        double pad = BoxMetrics.ShadowPad;
        double w = ActualWidth - pad * 2, h = ActualHeight - pad * 2;
        if (w <= 0 || h <= 0) return;
        double r = Box.Rounded ? Box.CornerSize : 0;
        var outer = new RectangleGeometry(new Rect(-pad, -pad, w + pad * 2, h + pad * 2));
        var inner = new RectangleGeometry(new Rect(0, 0, w, h), r, r);
        ShadowHost.Clip = new CombinedGeometry(GeometryCombineMode.Exclude, outer, inner);
    }

    private void ApplyInteractionBrush(bool hover)
    {
        string bgKey = _dropActive ? ThemeKeys.SurfaceDrop
            : hover ? ThemeKeys.SurfaceHover : ThemeKeys.Surface;
        string borderKey = _dropActive ? ThemeKeys.BorderDrop
            : hover ? ThemeKeys.BorderHover : ThemeKeys.Border;
        string sheenKey = _dropActive ? ThemeKeys.SheenDrop
            : hover ? ThemeKeys.SheenHover : ThemeKeys.Sheen;
        CardTint.Background = _theme.BrushOf(bgKey);
        RootBorder.BorderBrush = _theme.BrushOf(borderKey);
        SurfaceSheen.Background = _theme.BrushOf(sheenKey);
    }

    private void ApplySizeMode()
    {
        bool content = Box.DisplayMode == BoxDisplayMode.Content;

        GridHost.Visibility = content ? Visibility.Visible : Visibility.Collapsed;
        // 搜索 / 更多只出现在「显示内容」的盒子上；隐藏内容的两档由点开面板去用
        BoxActions.Visibility = content ? Visibility.Visible : Visibility.Collapsed;
        ResizeGrip.Visibility = content ? Visibility.Visible : Visibility.Collapsed;
        // 整卡可拖 + 点击开面板，两者共用同一个位移阈值，所以光标始终保持普通箭头
        RootBorder.Cursor = Cursors.Arrow;

        if (content)
        {
            // 宽度吸附到整列：否则拖动改宽时换行点会在两列之间反复跳，视觉上就是盒子在抖
            double wanted = Math.Max(Box.W, BoxMetrics.ContentMinWidth);
            Box.W = BoxMetrics.Snap(wanted, out _);
            // 窗口尺寸 = 可见卡片 + 两侧投影留白（配置与 BoxMetrics 都只描述卡片）
            double pad2 = BoxMetrics.ShadowPad * 2;
            Width = Box.W + pad2;

            if (Box.H > 0)
            {
                SizeToContent = SizeToContent.Manual;
                Height = Math.Max(Box.H, 80) + pad2;
            }
            else
            {
                SizeToContent = SizeToContent.Height;
            }
        }
        else
        {
            // 折叠态一律自适应；配置里的 W/H 原样留着，切回「显示内容」时直接恢复
            SizeToContent = SizeToContent.WidthAndHeight;
            Width = double.NaN;
            Height = double.NaN;
            InlineItems.ItemsSource = null;
            _inlineItems = new List<InlineItem>();
        }

        if (content) RefreshInlineItems();
        RefreshPreview();
    }

    /// <summary>
    /// 切换展示方式。三档对普通盒与映射盒一视同仁。
    /// </summary>
    private void SetDisplayMode(BoxDisplayMode mode)
    {
        if (Box.DisplayMode == mode) return;
        Box.DisplayMode = mode;

        if (mode == BoxDisplayMode.Content)
        {
            // 从折叠态切过来时给一个刚好放三列的宽度，免得出来一个只有两列余白的盒子
            if (Box.W < BoxMetrics.ContentMinWidth) Box.W = BoxMetrics.ContentMinWidth;
        }
        else
        {
            // 折叠态没有"内容视图"这回事，面板留着会变成一个没入口的孤儿窗口
            _panel?.ClosePanel();
        }

        // 先重排再落盘：ApplySizeMode 会把宽度吸附到整列，保存的应该是吸附后的值
        ApplySizeMode();
        RefreshBadge();
        _store.Save(_config);
    }

    private class InlineItem : INotifyPropertyChanged
    {
        public string FilePath { get; init; } = "";
        public string DisplayName { get; init; } = "";

        private ImageSource? _icon;
        public ImageSource? Icon
        {
            get => _icon;
            set
            {
                if (ReferenceEquals(_icon, value)) return;
                _icon = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Icon)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    public void RefreshInlineItems()
    {
        var dir = SourceDir;
        var names = Directory.Exists(dir)
            ? Directory.EnumerateFileSystemEntries(dir)
                .Select(Path.GetFileName)
                .Where(n => n != null)
                .Cast<string>()
                .ToList()
            : new List<string>();

        var ordered = Box.Order.Where(names.Contains)
            .Concat(names.Where(n => !Box.Order.Contains(n)))
            .ToList();
        var display = DisplayNames.Build(ordered);

        _inlineItems = ordered
            .Select(n =>
            {
                var path = Path.Combine(dir, n);
                return new InlineItem
                {
                    FilePath = path,
                    DisplayName = display[n],
                    Icon = IconService.GetCached(path),
                };
            })
            .ToList();

        InlineItems.ItemsSource = _inlineItems;
        InlineEmptyHint.Text = IsPortal
            ? Directory.Exists(dir) ? "这个文件夹是空的" : "映射的文件夹当前不可用"
            : "把桌面图标拖进来收纳";
        InlineEmptyHint.Visibility = _inlineItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        _ = LoadInlineIconsAsync(_inlineItems);
    }

    private async Task LoadInlineIconsAsync(List<InlineItem> items)
    {
        foreach (var item in items)
        {
            ImageSource? icon;
            try { icon = await IconService.GetAsync(item.FilePath); }
            catch { continue; }
            if (icon != null) item.Icon = icon;
        }
    }

    // ---------- 内嵌图标：单击启动 / 拖出 / 右键 ----------

    private InlineItem? InlineItemFrom(object sender) =>
        (sender as FrameworkElement)?.DataContext as InlineItem;

    private void OnInlineItemDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _inlineDragStart = e.GetPosition(this);
        _inlinePressed = true;
        (sender as FrameworkElement)?.CaptureMouse();
    }

    private void OnInlineItemMove(object sender, MouseEventArgs e)
    {
        if (!_inlinePressed || e.LeftButton != MouseButtonState.Pressed) return;
        var pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _inlineDragStart.X) + Math.Abs(pos.Y - _inlineDragStart.Y) <= InlineDragThreshold)
            return;
        _inlinePressed = false;
        var cell = (FrameworkElement)sender;
        cell.ReleaseMouseCapture();
        StartInlineDragOut(cell);
    }

    private void OnInlineItemUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (!_inlinePressed) return;
        _inlinePressed = false;
        ((FrameworkElement)sender).ReleaseMouseCapture();
        if (InlineItemFrom(sender) is { } item)
            ShortcutService.Open(item.FilePath);
    }

    private void StartInlineDragOut(FrameworkElement cell)
    {
        if (InlineItemFrom(cell) is not { } item) return;

        var data = new DataObject();
        var list = new StringCollection { item.FilePath };
        data.SetFileDropList(list);
        using var ms = new MemoryStream(BitConverter.GetBytes((int)DragDropEffects.Move));
        data.SetData("Preferred DropEffect", ms);
        // 拖出期间由资源管理器真正移除文件，watcher 会收到 DELETED；
        // 这一拍必须压住，否则盒子在拖拽途中重建列表
        using (_watcher.Suspend())
        {
            try
            {
                DragDrop.DoDragDrop(cell, data, DragDropEffects.Move | DragDropEffects.Copy);
            }
            finally
            {
                RefreshBadge();
                _panel?.RefreshItems();
            }
        }
    }

    private void OnInlineItemRightDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (InlineItemFrom(sender) is not { } item) return;

        var menu = new ContextMenu();
        AppearanceTheme.AttachMenu(menu, Box, _config.Settings.MenuOpacity, this);

        var miOpen = new MenuItem { Header = "打开", Icon = MenuIcons.Create("open") };
        miOpen.Click += (_, _) => ShortcutService.Open(item.FilePath);
        menu.Items.Add(miOpen);

        var miLoc = new MenuItem { Header = "打开所在位置", Icon = MenuIcons.Create("folder") };
        miLoc.Click += (_, _) => ShortcutService.OpenContainingFolder(item.FilePath);
        menu.Items.Add(miLoc);

        var miProp = new MenuItem { Header = "属性", Icon = MenuIcons.Create("info") };
        miProp.Click += (_, _) => ShortcutService.ShowProperties(item.FilePath);
        menu.Items.Add(miProp);

        menu.Items.Add(new Separator());

        var miBack = new MenuItem { Header = "放回桌面", Icon = MenuIcons.Create("desktop") };
        miBack.Click += (_, _) => MoveInlineBack(item);
        menu.Items.Add(miBack);

        menu.PlacementTarget = (UIElement)sender;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    private void MoveInlineBack(InlineItem item)
    {
        List<string> skipped;
        using (_watcher.Suspend())
        {
            FileMover.MoveBackToDesktop(new[] { item.FilePath }, out skipped);
        }
        Box.Order.Remove(Path.GetFileName(item.FilePath));
        _store.Save(_config);
        RefreshBadge();
        _panel?.RefreshItems();

        if (skipped.Count > 0)
            MessageBox.Show(this,
                $"桌面已存在同名文件或文件被占用，未能放回：\n{string.Join("\n", skipped)}",
                "Tonia-DeskBox", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    // ---------- 手柄调整大小 ----------

    private void OnResizeStarted(object sender, DragStartedEventArgs e)
    {
        double pad = BoxMetrics.ShadowPad;
        _resizeStartW = Math.Max(0, ActualWidth - pad * 2);
        _resizeStartH = Math.Max(0, ActualHeight - pad * 2);
        _resizeOrigin = ScreenUtil.CursorPosition();
        _resizeHeightFixed = Box.H > 0;
        _resizeLeft = Left + pad;
        _resizeTop = Top + pad;
        try { _resizeDpi = VisualTreeHelper.GetDpi(this).PixelsPerDip; }
        catch { _resizeDpi = 1; }
        if (_resizeDpi <= 0) _resizeDpi = 1;
        _resizing = true;
    }

    private void OnResizeDrag(object sender, DragDeltaEventArgs e)
    {
        if (Box.DisplayMode != BoxDisplayMode.Content) return;

        // 用「光标相对起点的绝对位移」，不用 DragDelta 的增量。
        // 手柄长在窗口右下角，窗口一变宽手柄就跟着右移；鼠标不动时，
        // 相邻两帧算出来的相对位移会一正一负，宽度就在两档之间来回跳。
        // 量绝对距离对这个反馈环免疫。
        var p = ScreenUtil.CursorPosition();
        double dpi = _resizeDpi > 0 ? _resizeDpi : 1;

        double dx = (p.X - _resizeOrigin.X) / dpi;
        double dy = (p.Y - _resizeOrigin.Y) / dpi;

        double pad = BoxMetrics.ShadowPad;
        double pad2 = pad * 2;
        bool fixedHeight = _resizeHeightFixed || dy > 4;
        double currentH = Math.Max(0, ActualHeight - pad2);
        double desiredH = fixedHeight ? Math.Clamp(_resizeStartH + dy, 100, 460) : Math.Max(currentH, 80);

        // 吸附到整列：每跨过一整列才变一次，换行点不会在临界宽度上反复跳
        double snappedW = BoxMetrics.Snap(_resizeStartW + dx, out _);

        // 碰撞约束：左上角固定，宽度/高度不能越过屏幕边界、也不能撞进别的盒子。
        // 旧实现只按屏幕钳制，向右下拖大盒子会直接盖到邻盒上。
        var hwnd = new WindowInteropHelper(this).Handle;
        BoxArea work;
        if (hwnd != IntPtr.Zero)
        {
            var waPx = ScreenUtil.WorkAreaPx(hwnd);
            work = new BoxArea(waPx.X / dpi, waPx.Y / dpi, waPx.Width / dpi, waPx.Height / dpi);
        }
        else
        {
            work = new BoxArea(_resizeLeft, _resizeTop, 100000, 100000);
        }

        _dragObstacles.Clear();
        foreach (var w in OtherBoxWindows())
        {
            if (ReferenceEquals(w, this) || !w.IsLoaded) continue;
            var card = BoxMetrics.CardRect(w);
            if (card.Width > 0.5 && card.Height > 0.5)
                _dragObstacles.Add(new BoxArea(card.Left, card.Top, card.Width, card.Height));
        }

        // 高度可能同时缩小：宽度约束按「当前高度与目标高度的较大者」算，
        // 避免先写 Width 再写 Height 的瞬间用宽×高临时压到邻盒
        var (maxW, maxH) = DragConstraintService.ConstrainResize(
            _resizeLeft, _resizeTop,
            Math.Max(snappedW, BoxMetrics.ContentMinWidth), Math.Max(desiredH, currentH),
            BoxMetrics.ContentMinWidth, fixedHeight ? 100 : 80,
            work, _dragObstacles, BoxPlacementService.Gap);

        // 被边界/邻盒压住时向下取整到整列，避免四舍五入进位又越界
        Box.W = snappedW <= maxW + 0.01
            ? snappedW
            : Math.Max(BoxMetrics.ContentMinWidth, BoxMetrics.SnapFloor(maxW));
        Width = Box.W + pad2;

        // 原本高度自适应时，向下拉才进入固定高度模式
        if (fixedHeight)
        {
            double finalH = Math.Min(Math.Clamp(_resizeStartH + dy, 100, 460), maxH);
            finalH = Math.Max(80, finalH);
            Box.H = Math.Round(finalH);
            SizeToContent = SizeToContent.Manual;
            Height = Box.H + pad2;
        }
        _panel?.FollowOwner();
    }

    private void OnResizeDone(object sender, DragCompletedEventArgs e)
    {
        _resizing = false;
        SnapService.ClampIntoScreen(this);
        Box.X = Left + BoxMetrics.ShadowPad;
        Box.Y = Top + BoxMetrics.ShadowPad;
        ApplySizeMode();
        _store.Save(_config);
        _panel?.FollowOwner();
        (Application.Current as App)?.QueueRowGapCheck();
    }

    // ---------- 拖动 ----------
    // 拖动改为「帧同步 + 单次 SetWindowPos」：
    // - 之前用 16ms 的 DispatcherTimer（默认 Background 优先级）轮询光标，会和渲染抢消息循环，
    //   节拍还和显示器刷新不同步；换成 CompositionTarget.Rendering 后每帧最多移动一次、与刷新对齐。
    // - 之前每帧分别写 Window.Left / Window.Top，一次移动要发两次 SetWindowPos 并穿过 WPF 属性管线；
    //   现在一次 SetWindowPos(SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE) 完成，开销减半。
    // - 越过阈值之前不创建拖动会话，也不挂渲染回调：单击盒子开面板不再触发任何移动/求解。
    // - 每帧只做纯几何求解（DragConstraintService），不再反复取窗口 DPI、装 LINQ 序列。

    private void OnBoxMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var p = ScreenUtil.CursorPosition();
        try
        {
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            _grabOffset = new System.Windows.Vector(
                p.X / dpi - (Left + BoxMetrics.ShadowPad),
                p.Y / dpi - (Top + BoxMetrics.ShadowPad));
        }
        catch { _grabOffset = default; }
        _dragStartPx = p;
        _pressed = true;
        RootBorder.CaptureMouse();
    }

    private void OnBoxMouseMove(object sender, MouseEventArgs e)
    {
        if (!_pressed || _dragging || e.LeftButton != MouseButtonState.Pressed) return;
        var p = ScreenUtil.CursorPosition();
        double dist = Math.Abs(p.X - _dragStartPx.X) + Math.Abs(p.Y - _dragStartPx.Y);
        if (dist <= ClickThreshold) return;
        BeginDrag();
    }

    private void BeginDrag()
    {
        double dpi;
        try { dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip; }
        catch { dpi = 1; }
        if (dpi <= 0) dpi = 1;

        double pad = BoxMetrics.ShadowPad;
        double w = ActualWidth - pad * 2;
        double h = ActualHeight - pad * 2;
        if (w <= 0 || h <= 0) return;

        _dragDpi = dpi;
        double cardLeft = Left + pad, cardTop = Top + pad;
        _dragCard = new BoxArea(cardLeft, cardTop, w, h);
        _dragging = true;
        CompositionTarget.Rendering += OnDragFrame;
        // 立刻吃掉当前光标位置，不等下一帧
        ApplyDragDesired(cardLeft, cardTop);
    }

    private void OnDragFrame(object? sender, EventArgs e)
    {
        if (!_dragging) return;
        var p = ScreenUtil.CursorPosition();
        double dpi = _dragDpi <= 0 ? 1 : _dragDpi;
        ApplyDragDesired(p.X / dpi - _grabOffset.X, p.Y / dpi - _grabOffset.Y);
    }

    /// <summary>当前进程中其它盒子窗口：正式运行走 App.BoxWindows，离屏测试环境走 Application.Windows。</summary>
    private static IEnumerable<BoxWindow> OtherBoxWindows()
    {
        if (Application.Current is App app) return app.BoxWindows;
        return Application.Current?.Windows.OfType<BoxWindow>() ?? Enumerable.Empty<BoxWindow>();
    }

    /// <summary>把卡片移到期望的 DIP 位置（已过吸附 + 碰撞约束），有变化才发一次 SetWindowPos。</summary>
    private void ApplyDragDesired(double desiredLeft, double desiredTop)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        double dpi = _dragDpi <= 0 ? 1 : _dragDpi;

        // 工作区按当前窗口所在显示器实时取：跨屏拖动时自动跟上任务栏/分辨率
        var waPx = ScreenUtil.WorkAreaPx(hwnd);
        var work = new BoxArea(waPx.X / dpi, waPx.Y / dpi, waPx.Width / dpi, waPx.Height / dpi);

        // 其它盒子的卡片矩形实时取（别的盒子可能被 watcher 刷新改了尺寸），复用 List 避免每帧分配
        _dragObstacles.Clear();
        foreach (var w in OtherBoxWindows())
        {
            if (ReferenceEquals(w, this) || !w.IsLoaded) continue;
            var card = BoxMetrics.CardRect(w);
            if (card.Width > 0.5 && card.Height > 0.5)
                _dragObstacles.Add(new BoxArea(card.Left, card.Top, card.Width, card.Height));
        }

        var (nx, ny) = SnapService.ComputeDragPosition(
            desiredLeft, desiredTop,
            _dragCard.X, _dragCard.Y,
            _dragCard.W, _dragCard.H,
            work, _dragObstacles);

        if (Math.Abs(nx - _dragCard.X) < 0.05 && Math.Abs(ny - _dragCard.Y) < 0.05) return;

        _dragCard = new BoxArea(nx, ny, _dragCard.W, _dragCard.H);
        SnapService.MoveCardWindow(hwnd, nx, ny, dpi);
        Box.X = nx;
        Box.Y = ny;
    }

    private void OnBoxMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_pressed && !_dragging) return;

        if (_dragging)
        {
            EndDrag();
            _store.Save(_config);
            return;
        }

        // 没越过阈值：按点击处理（打开/收起面板），盒子一像素都不动
        _pressed = false;
        if (RootBorder.IsMouseCaptured) RootBorder.ReleaseMouseCapture();

        var end = ScreenUtil.CursorPosition();
        double dist = Math.Abs(end.X - _dragStartPx.X) + Math.Abs(end.Y - _dragStartPx.Y);
        if (dist < ClickThreshold) TogglePanel();
    }

    private void OnBoxLostCapture(object? sender, MouseEventArgs e)
    {
        if (_dragging) EndDrag();
        _pressed = false;
    }

    private void EndDrag()
    {
        if (!_dragging)
        {
            _pressed = false;
            if (RootBorder.IsMouseCaptured) RootBorder.ReleaseMouseCapture();
            return;
        }

        // 松手补一帧：最后一帧光标位置可能还没被渲染帧采样到
        var end = ScreenUtil.CursorPosition();
        double dpi = _dragDpi <= 0 ? 1 : _dragDpi;
        ApplyDragDesired(end.X / dpi - _grabOffset.X, end.Y / dpi - _grabOffset.Y);

        CompositionTarget.Rendering -= OnDragFrame;
        _dragging = false;

        // WPF 会随 WM_MOVE 同步 Left/Top；这里只在确有偏差时同步一次，
        // 避免残留位置和配置不一致（例如窗口被系统消息异步更新）。
        double pad = BoxMetrics.ShadowPad;
        double wantLeft = _dragCard.X - pad, wantTop = _dragCard.Y - pad;
        if (Math.Abs(Left - wantLeft) > 0.05 || Math.Abs(Top - wantTop) > 0.05)
        {
            Left = wantLeft;
            Top = wantTop;
        }
        Box.X = _dragCard.X;
        Box.Y = _dragCard.Y;
        _pressed = false;
        if (RootBorder.IsMouseCaptured) RootBorder.ReleaseMouseCapture();
        _panel?.FollowOwner();
        (Application.Current as App)?.QueueRowGapCheck();
    }

    // 测试辅助：让 ScreenshotKit 能驱动真实窗口走同一条拖动求解/移动路径
    internal void TestBeginDrag()
    {
        double dpi;
        try { dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip; }
        catch { dpi = 1; }
        if (dpi <= 0) dpi = 1;
        double pad = BoxMetrics.ShadowPad;
        double w = ActualWidth - pad * 2, h = ActualHeight - pad * 2;
        if (w <= 0 || h <= 0) return;
        _dragDpi = dpi;
        _dragCard = new BoxArea(Left + pad, Top + pad, w, h);
        _dragging = true;
    }

    internal void TestDragTo(double cardLeft, double cardTop)
    {
        if (_dragging) ApplyDragDesired(cardLeft, cardTop);
    }

    internal BoxArea TestDragCard => _dragCard;

    internal void TestEndDrag() => EndDrag();

    private void OnBoxMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var menu = BuildContextMenu();
        menu.PlacementTarget = this;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
        e.Handled = true;
    }

    /// <summary>标题栏上的「⋯」：和右键同一份菜单，只是从按钮下方弹出。</summary>
    private void OnBoxMoreClick(object sender, RoutedEventArgs e)
    {
        var menu = BuildContextMenu();
        menu.PlacementTarget = BoxMoreButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>标题栏上的放大镜：面板没开就开「搜索态面板」，已开就地展开搜索栏。</summary>
    private void OnBoxSearchClick(object sender, RoutedEventArgs e)
    {
        // 正在收起的旧面板已经 Hide 了，不能再拿它 ShowSearchBar —— 那会激活一个不可见窗口
        if (_panel is { IsClosing: false })
        {
            _panel.ShowSearchBar();
            _panel.Activate();
            return;
        }

        OpenPanel(PanelOpenMode.Search);
    }

    /// <summary>离屏截图 / 回归用：构建与右键盒子完全相同的一份菜单（不弹出）。</summary>
    internal ContextMenu BuildContextMenuForTest() => BuildContextMenu();

    private ContextMenu BuildContextMenu()
    {
        var menu = new ContextMenu();
        AppearanceTheme.AttachMenu(menu, Box, _config.Settings.MenuOpacity, this);

        // 设置入口放在最上面：右键盒子第一眼就能进外观设置
        var miSettings = new MenuItem
        {
            Header = "盒子设置…",
            FontWeight = FontWeights.SemiBold,
            Icon = MenuIcons.Create("settings"),
        };
        miSettings.Click += (_, _) => OpenSettings();
        menu.Items.Add(miSettings);
        menu.Items.Add(new Separator());

        // 展示方式：三档单选，换到哪一档都由 ApplySizeMode 统一收敛
        var miMode = new MenuItem { Header = "展示方式", Icon = MenuIcons.Create("layers") };
        miMode.Items.Add(ModeItem("缩略图 + 标题", BoxDisplayMode.Preview, "折叠：标题下面挂 3 个文件缩略图和总数"));
        miMode.Items.Add(ModeItem("仅标题", BoxDisplayMode.TitleOnly, "折叠：只留一行标题，最省地方"));
        miMode.Items.Add(ModeItem("显示内容", BoxDisplayMode.Content, "盒子内嵌图标网格，点空白处打开面板"));
        menu.Items.Add(miMode);

        menu.Items.Add(new Separator());

        if (IsPortal)
        {
            var miOpenPortal = new MenuItem { Header = "打开映射的文件夹", Icon = MenuIcons.Create("folder") };
            miOpenPortal.Click += (_, _) =>
            {
                try { Process.Start("explorer.exe", SourceDir); }
                catch { }
            };
            menu.Items.Add(miOpenPortal);

            var miRetarget = new MenuItem { Header = "更改映射目标…", Icon = MenuIcons.Create("swap") };
            miRetarget.Click += (_, _) => ChangePortalTarget();
            menu.Items.Add(miRetarget);
        }
        else
        {
            var miData = new MenuItem { Header = "打开数据目录", Icon = MenuIcons.Create("folder") };
            miData.Click += (_, _) => Process.Start("explorer.exe", SourceDir);
            menu.Items.Add(miData);
        }

        menu.Items.Add(new Separator());

        var count = _store.CountOf(Box);
        // 映射盒里的文件不归本程序管：删盒子只摘掉这扇"窗"，绝不能删目标目录
        var miDelete = new MenuItem
        {
            Icon = MenuIcons.Create("trash"),
            Header = IsPortal
                ? "移除这个映射盒子"
                : count > 0 ? $"删除盒子（内有 {count} 个文件）" : "删除盒子",
            IsEnabled = IsPortal || count == 0,
            ToolTip = IsPortal
                ? "只移除盒子，不会删除文件夹里的文件"
                : count > 0 ? "盒子内有文件，请先在面板中移出后再删除" : null,
        };
        miDelete.Click += (_, _) => DeleteBox();
        menu.Items.Add(miDelete);

        return menu;
    }

    private MenuItem ModeItem(string header, BoxDisplayMode mode, string tip)
    {
        var item = new MenuItem
        {
            Header = header,
            IsCheckable = true,
            IsChecked = Box.DisplayMode == mode,
            ToolTip = tip,
            Icon = MenuIcons.Create(mode switch
            {
                BoxDisplayMode.Preview => "tidy",
                BoxDisplayMode.TitleOnly => "sort-name",
                _ => "desktop",
            }),
        };
        item.Click += (_, _) => SetDisplayMode(mode);
        return item;
    }

    /// <summary>
    /// 换一个映射目标。目录本身不动，只改指向；因为 watcher 与渲染都绑定在旧目录上，
    /// 改完交给 App 重建窗口最干净（也顺带刷新了面板）。
    /// </summary>
    private void ChangePortalTarget()
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择要映射到桌面的文件夹",
            InitialDirectory = Directory.Exists(SourceDir) ? SourceDir : "",
            Multiselect = false,
        };
        if (dlg.ShowDialog(this) != true) return;

        var next = dlg.FolderName;
        if (string.Equals(Path.GetFullPath(next), Path.GetFullPath(SourceDir),
                StringComparison.OrdinalIgnoreCase))
            return;

        Box.PortalPath = Path.GetFullPath(next);
        Box.Order = new List<string>();
        _store.Save(_config);

        if (Application.Current is App app) app.RecreateBox(Box);
    }

    internal void OpenSettings()
    {
        // 独立窗口（非模态）：不阻塞盒子交互；同一盒子的设置窗只保留一个。
        // 实时预览、未保存态与保存/还原都在设置窗口内部处理，这里不需要等它关闭。
        if (_settingsWindow is { IsLoaded: true })
        {
            if (_settingsWindow.WindowState == WindowState.Minimized)
                _settingsWindow.WindowState = WindowState.Normal;
            _settingsWindow.Activate();
            return;
        }

        var win = new BoxSettingsWindow(Box, _config, _store);
        _settingsWindow = win;
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_settingsWindow, win)) _settingsWindow = null;
        };
        win.Show();
    }

    public void ApplySettings()
    {
        ApplyAppearance();
        RefreshBadge();
        // 设置里把展示方式改回折叠态时，开着的内容面板要跟着收起
        if (Box.DisplayMode != BoxDisplayMode.Content) _panel?.ClosePanel();
        // 面板可能开着：底色/圆角/前景对比色要跟着一起换
        _panel?.RefreshTheme();
        _panel?.RefreshItems();
    }

    public void SetVisible(bool visible)
    {
        Box.Hidden = !visible;
        _store.Save(_config);
        if (visible)
        {
            Show();
        }
        else
        {
            _panel?.Hide();
            Hide();
        }
    }

    private void DeleteBox()
    {
        if (IsPortal)
        {
            // 说清楚代价：删的是"这扇窗"，不是文件夹
            var confirm = MessageBox.Show(this,
                $"移除映射盒子“{Box.Name}”？\n\n只会移除这个盒子，文件夹里的文件一个都不会删：\n{SourceDir}",
                "移除映射盒子", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
            BoxDeleted?.Invoke(Box);
            return;
        }

        var result = MessageBox.Show(this, $"确定删除空盒子“{Box.Name}”？",
            "删除盒子", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes) return;

        var dir = _store.BoxDir(Box);
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }
        catch (IOException) { }

        BoxDeleted?.Invoke(Box);
    }

    public void TogglePanel()
    {
        // 正在收起的旧面板不算"已打开"：它的窗口已经 Hide 掉了，
        // 这时再点盒子应当立刻弹新的，而不是把关闭请求又吞一次（用户视角是"点了没反应"）
        if (_panel is { IsClosing: false })
        {
            // 走面板自己的幂等关闭入口，避免与失焦关闭撞在同一帧
            _panel.ClosePanel();
            return;
        }
        OpenPanel(PanelOpenMode.Browse);
    }

    private void OpenPanel(PanelOpenMode mode)
    {
        // 面板层级只有一条规则：
        //   前台应用**没最大化** → 面板按普通弹层走，允许遮挡应用（用户此刻就在桌面上下文里操作）；
        //   前台应用**最大化了** → 面板退回桌面层，不去打扰全屏干活。
        // 「上一次前台是谁」由守护定时器维护（点盒子的瞬间前台已经是盒子自己了）。
        bool onDesktop = DesktopLayer.PanelStaysOnDesktop(Box.Topmost, DesktopLayer.LastAppMaximized());

        var panel = new PanelWindow(this, Box, _config, _store, mode)
        {
            OnDesktopLayer = onDesktop,
        };
        _panel = panel;
        // 收起过的旧窗口销毁是延后一点的，其间可能已经有新面板顶上来；
        // 无条件把 _panel 置 null 会抹掉新面板的引用（之后点盒子就再也弹不出来了）
        panel.Closed += (_, _) => { if (ReferenceEquals(_panel, panel)) _panel = null; };
        panel.Show();

        // 面板是「被盒子拥有的窗口」：它一激活，窗口管理器会把 owner（盒子）一起抬到
        // 普通窗口最前 —— 这一步不经过盒子的任何消息，闸门拦不住。
        // 面板该浮起来（用户刚唤出它），盒子不该：立刻补一拍，再排一拍兜住激活的余波。
        ReassertDesktopLayer();
        Dispatcher.BeginInvoke(DispatcherPriority.Background,
            new Action(ReassertDesktopLayer));
    }

    public void SnapPanel() => _panel?.FollowOwner();

    public void RefreshBadge()
    {
        int count = _store.CountOf(Box);
        CountText.Text = count.ToString();
        BadgeBorder.Opacity = count == 0 ? 0.45 : 1.0;
        // 映射盒的计数可能因为目标目录被外部改动而变化：watcher 兜底，这里顺手补挂
        _watcher?.EnsureStarted();
        if (GridHost.Visibility == Visibility.Visible) RefreshInlineItems();
        RefreshPreview();
    }

    /// <summary>盒目录被外部改动（拷入/删除/改名）后的统一入口。</summary>
    private void OnDirectoryChanged()
    {
        _watcher.EnsureStarted();
        RefreshBadge();
        _panel?.RefreshItems(animate: false);
    }

    /// <summary>
    /// 抑制目录监听。自身造成的文件变动（拖入/拖出/放回桌面/整理）不该反过来触发刷新，
    /// 否则会打断正在进行的拖拽。调用方用 using 包住操作。
    /// </summary>
    public IDisposable SuppressWatcher() => _watcher.Suspend();

    /// <summary>
    /// 「呼出」用：把盒子放回桌面层最前。
    /// 「桌面层最前」= 普通窗口最底（HWND_BOTTOM），不是 HWND_TOP ——
    /// 后者会把盒子拎到所有应用之上，那正是"盒子浮在应用上面"的来源。
    /// 只有用户显式勾了置顶的盒子才真的抬到最上层。
    /// </summary>
    public void BringToFront()
    {
        if (!IsLoaded) return;
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            if (Box.Topmost) DesktopLayer.SendTopmost(hwnd);
            else DesktopLayer.SendToBottom(hwnd);
        }
        catch
        {
            // 叠放顺序不理想不值得打断热键处理
        }
    }

    // 折叠态内容：缩略图模式下显示最多 3 个文件图标 + 总数；仅标题模式什么都不显示；
    // 空盒与拖拽经过时显示一行提示。
    private void RefreshPreview()
    {
        if (Box.DisplayMode == BoxDisplayMode.Content)
        {
            PreviewHost.Visibility = Visibility.Collapsed;
            PreviewHint.Visibility = Visibility.Collapsed;
            // 内容模式下没有「松开即可收纳」那一行，改成给整块网格盖一层提示，
            // 否则拖入的唯一反馈就是描边变色，很容易被图标淹没
            ContentDropHint.Visibility = _dropActive ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        ContentDropHint.Visibility = Visibility.Collapsed;

        var names = ListEntries();

        // 拖拽经过：不管盒里有没有东西都给一句"松开即可收纳"，比只有边框变色明确
        if (_dropActive)
        {
            PreviewHost.Visibility = Visibility.Collapsed;
            PreviewHint.Text = "松开鼠标即可收纳";
            PreviewHint.Visibility = Visibility.Visible;
            return;
        }

        if (names.Count == 0)
        {
            PreviewHost.Visibility = Visibility.Collapsed;
            PreviewHint.Text = "拖放文件到这里";
            PreviewHint.Visibility = Visibility.Visible;
            return;
        }

        PreviewHint.Visibility = Visibility.Collapsed;

        if (Box.DisplayMode == BoxDisplayMode.TitleOnly)
        {
            PreviewHost.Visibility = Visibility.Collapsed;
            PreviewIcons.ItemsSource = null;
            return;
        }

        // Preview：按 Box.Order 的顺序取前 3 个
        var ordered = Box.Order.Where(names.Contains)
            .Concat(names.Where(n => !Box.Order.Contains(n)))
            .ToList();
        var display = DisplayNames.Build(ordered);
        var items = ordered.Take(3).Select(n =>
        {
            var path = Path.Combine(SourceDir, n);
            return new InlineItem
            {
                FilePath = path,
                DisplayName = display[n],
                Icon = IconService.GetCached(path),
            };
        }).ToList();

        PreviewMore.Text = $"共 {names.Count} 项";
        PreviewIcons.ItemsSource = items;
        PreviewHost.Visibility = Visibility.Visible;
        _ = LoadInlineIconsAsync(items);
    }

    private List<string> ListEntries()
    {
        var dir = SourceDir;
        if (!Directory.Exists(dir)) return new List<string>();
        try
        {
            return Directory.EnumerateFileSystemEntries(dir)
                .Select(Path.GetFileName)
                .Where(n => n != null)
                .Cast<string>()
                .ToList();
        }
        catch
        {
            // 映射到网络盘 / 拔掉的移动硬盘时枚举会抛，界面当作空盒处理
            return new List<string>();
        }
    }

    private void OnDragEnter(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            _dropActive = true;
            ApplyInteractionBrush(IsMouseOver);
            RefreshPreview();
            e.Effects = DragDropEffects.Move;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void OnDragLeave(object sender, DragEventArgs e)
    {
        _dropActive = false;
        ApplyInteractionBrush(IsMouseOver);
        RefreshPreview();
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        _dropActive = false;
        ApplyInteractionBrush(IsMouseOver);
        RefreshPreview();
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } files) return;
        MoveIntoBox(files);
    }

    /// <summary>
    /// 拖入收纳。两条硬约束：
    /// 1) 搬运放后台线程 —— 跨卷移动是「递归复制 + 删除」，几 GB 的目录在 UI 线程上跑必然未响应；
    /// 2) 失败不逐条弹窗 —— 拖 10 个重名文件会被连弹 10 次，改成结束时报一次汇总。
    /// </summary>
    private async void MoveIntoBox(string[] files)
    {
        var dir = SourceDir;

        // 映射盒：文件进的是那个"真实存在的目录"，目录不在就先说清楚，别让人以为搬丢了
        if (IsPortal && !Directory.Exists(dir))
        {
            MessageBox.Show(this,
                $"映射的文件夹当前不可用：\n{dir}\n\n可能被改名、删除，或所在磁盘未连接。\n" +
                "可在盒子右键菜单里「更改映射目标…」。",
                "Tonia-DeskBox", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        Directory.CreateDirectory(dir);

        var moved = new List<string>();
        var skipped = new List<string>();
        var failed = new List<string>();

        // 自己搬自己：watcher 收到的那批事件是本次操作造成的，压住别刷
        using (_watcher.Suspend())
        {
            SetMoveHint($"正在收纳 {files.Length} 项…");
            try
            {
                var outcome = await Task.Run(() =>
                {
                    var ok = new List<string>();
                    var skip = new List<string>();
                    var bad = new List<string>();
                    foreach (var f in files)
                    {
                        if (string.Equals(Path.GetDirectoryName(f), dir, StringComparison.OrdinalIgnoreCase))
                            continue;

                        var name = Path.GetFileName(f);
                        var target = Path.Combine(dir, name);
                        if (FileMover.ExistsConflict(target)) { skip.Add(name); continue; }

                        try { FileMover.MoveTo(f, target); ok.Add(name); }
                        catch (Exception ex) { bad.Add($"{name}（{ex.Message}）"); }
                    }
                    return (ok, skip, bad);
                });

                moved = outcome.ok;
                skipped = outcome.skip;
                failed = outcome.bad;
            }
            finally
            {
                SetMoveHint(null);
            }
        }

        if (moved.Count > 0)
        {
            foreach (var name in moved)
                if (!Box.Order.Contains(name)) Box.Order.Add(name);
            _store.Save(_config);
            RefreshBadge();
            _panel?.RefreshItems();
        }

        if (skipped.Count > 0 || failed.Count > 0) ShowMoveSummary(skipped, failed);
    }

    /// <summary>搬运动作期间在标题下方顶一行提示；传 null 恢复原状。</summary>
    private void SetMoveHint(string? text)
    {
        if (text == null)
        {
            RefreshPreview();
            return;
        }
        PreviewHost.Visibility = Visibility.Collapsed;
        PreviewHint.Text = text;
        PreviewHint.Visibility = Visibility.Visible;
    }

    /// <summary>一次操作一次汇总：说清哪几项没进来、原文件还在原位。</summary>
    private void ShowMoveSummary(List<string> skipped, List<string> failed)
    {
        static string Cap(List<string> items, int max)
        {
            var head = string.Join("\n", items.Take(max));
            return items.Count > max ? $"{head}\n…（共 {items.Count} 项）" : head;
        }

        var parts = new List<string>();
        if (skipped.Count > 0)
            parts.Add($"以下 {skipped.Count} 项因同名已跳过，原文件仍在原位：\n{Cap(skipped, 8)}");
        if (failed.Count > 0)
            parts.Add($"以下 {failed.Count} 项移动失败，原文件仍在原位：\n{Cap(failed, 8)}");

        MessageBox.Show(this, string.Join("\n\n", parts),
            "Tonia-DeskBox", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
}
