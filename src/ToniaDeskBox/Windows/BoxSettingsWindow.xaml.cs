using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using ToniaDeskBox.Models;
using ToniaDeskBox.Services;

namespace ToniaDeskBox.Windows;

/// <summary>
/// 独立窗口的盒子设置中心（仿 Atrium Settings 架构）：
/// 三栏布局（256 导航 / 工作区 / 320 检查器）＋ 顶栏未保存胶囊。
/// 修改通过草稿（Draft）即时作用于真实盒子实现实时预览；只有点「保存」才写入配置，
/// 「还原」或直接关窗会把盒子恢复成打开/上次保存时的状态。
/// </summary>
public partial class BoxSettingsWindow : Window
{
    private static readonly string[] Palette =
    {
        "#1F2A30", "#2B2B2B", "#3A3A3A", "#1E1E2E",
        "#202A44", "#2D3B2D", "#4A3434", "#5B4A2F",
        "#F2F2F2", "#DCE3E8", "#E8DFF5", "#FFFFFF",
    };

    private sealed record DraftState(
        string Name,
        double Opacity,
        string BackColor,
        BoxDisplayMode DisplayMode,
        double W,
        double H,
        bool Rounded,
        double CornerSize,
        bool Topmost)
    {
        public static DraftState From(BoxConfig box) => new(
            box.Name, box.Opacity, box.BackColor, box.DisplayMode,
            box.W, box.H, box.Rounded, box.CornerSize, box.Topmost);

        public DraftState Copy() => this with { };

        public bool SameAs(DraftState o) =>
            string.Equals(Name, o.Name, StringComparison.Ordinal) &&
            Math.Abs(Opacity - o.Opacity) < 1e-4 &&
            string.Equals(BackColor, o.BackColor, StringComparison.OrdinalIgnoreCase) &&
            DisplayMode == o.DisplayMode &&
            Math.Abs(W - o.W) < 0.01 &&
            Math.Abs(H - o.H) < 0.01 &&
            Rounded == o.Rounded &&
            Math.Abs(CornerSize - o.CornerSize) < 0.01 &&
            Topmost == o.Topmost;
    }

    private readonly BoxConfig _box;
    private readonly AppConfig _config;
    private readonly ConfigStore _store;
    private readonly BoxWindow? _boxWindow;
    private readonly List<(Button Btn, string Hex)> _swatches = new();

    private DraftState _saved;
    private DraftState _draft;
    private string _selectedColor;
    private int _page;
    private bool _loading = true;
    private bool _closed;
    private int _flashId;

    /// <summary>本次打开期间是否成功保存过（兼容旧调用方）。</summary>
    public bool Applied { get; private set; }

    public BoxSettingsWindow(BoxConfig box, AppConfig config, ConfigStore store)
    {
        InitializeComponent();
        _box = box;
        _config = config;
        _store = store;
        _boxWindow = (Application.Current as App)?.BoxWindows
            .FirstOrDefault(w => ReferenceEquals(w.Box, box));
        _saved = DraftState.From(box);
        _draft = _saved.Copy();
        _selectedColor = box.BackColor;

        ApplyPalette();
        BuildSwatches();
        BuildHeroGrid();
        LoadControlsFromDraft();

        // 进入时选中「外观」页（Nav 第 2 项，第 1 项是分组标题）
        Nav.SelectedIndex = 1;
        SelectPage(0);
        Closed += OnSettingsClosed;
    }

    // ============================================================
    // 配色（直接沿用 Atrium Settings 的 DesignColors 明暗两套）
    // ============================================================

    private void ApplyPalette() => SettingsPalette.Apply(this);

    private static Color ParseColor(string hex) => SettingsPalette.ParseColor(hex);

    private static Brush MakeBrush(string hex) => SettingsPalette.MakeBrush(hex);

    // ============================================================
    // 初始化界面
    // ============================================================

    private void BuildSwatches()
    {
        foreach (var hex in Palette)
        {
            var btn = new Button
            {
                Tag = hex,
                Background = MakeBrush(hex),
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(1),
                Style = (Style)FindResource("SwatchButtonStyle"),
            };
            btn.Click += (_, _) =>
            {
                if (ThemeService.IsColorLocked) return;
                _selectedColor = (string)btn.Tag;
                PullDraftFromControls();
                ApplyDraftChange();
            };
            _swatches.Add((btn, hex));
            SwatchPanel.Children.Add(btn);
        }
    }

    private void BuildHeroGrid()
    {
        for (int i = 0; i < 12; i++)
        {
            var tile = new Border
            {
                Width = 24,
                Height = 22,
                CornerRadius = new CornerRadius(5),
                Margin = new Thickness(0, 0, 4, 4),
            };
            tile.SetResourceReference(Border.BackgroundProperty, "S.HeroFill");
            HeroContentGrid.Children.Add(tile);
        }
    }

    /// <summary>把草稿灌进控件（不触发脏状态更新）。</summary>
    private void LoadControlsFromDraft()
    {
        _loading = true;
        try
        {
            bool content = _draft.DisplayMode == BoxDisplayMode.Content;
            NameBox.Text = _draft.Name;
            OpacitySlider.Value = Math.Clamp(_draft.Opacity * 100, 11, 100);
            WidthSlider.Minimum = content ? BoxMetrics.ContentMinWidth : 0;
            WidthSlider.Value = Math.Clamp(_draft.W, WidthSlider.Minimum, 560);
            HeightSlider.Value = Math.Clamp(_draft.H, 0, 460);
            RoundedSwitch.IsChecked = _draft.Rounded;
            RadiusSlider.Value = Math.Clamp(_draft.CornerSize, 0, 24);
            TopmostSwitch.IsChecked = _draft.Topmost;
            ModePreviewChip.IsChecked = _draft.DisplayMode == BoxDisplayMode.Preview;
            ModeTitleChip.IsChecked = _draft.DisplayMode == BoxDisplayMode.TitleOnly;
            ModeContentChip.IsChecked = _draft.DisplayMode == BoxDisplayMode.Content;
            _selectedColor = _draft.BackColor;
            _draft = _draft with
            {
                W = WidthSlider.Value,
                CornerSize = RadiusSlider.Value,
                Opacity = OpacitySlider.Value / 100.0,
            };
        }
        finally
        {
            _loading = false;
        }
        SyncNumberBoxes();
        RefreshDerivedUi();
        RefreshHero();
    }

    private void SyncNumberBoxes()
    {
        OpacityBox.Text = $"{Math.Round(OpacitySlider.Value):0}";
        WidthBox.Text = $"{Math.Round(WidthSlider.Value):0}";
        HeightBox.Text = $"{Math.Round(HeightSlider.Value):0}";
        RadiusBox.Text = $"{Math.Round(RadiusSlider.Value):0}";
    }

    /// <summary>从控件读出一份新的草稿（不修改 _saved，不更新保存条）。</summary>
    private void PullDraftFromControls()
    {
        var mode = ModePreviewChip.IsChecked == true ? BoxDisplayMode.Preview
            : ModeTitleChip.IsChecked == true ? BoxDisplayMode.TitleOnly
            : BoxDisplayMode.Content;
        double w = Math.Round(WidthSlider.Value);
        if (mode == BoxDisplayMode.Content) w = Math.Max(w, BoxMetrics.ContentMinWidth);

        _draft = new DraftState(
            NameBox.Text,
            Math.Clamp(OpacitySlider.Value / 100.0, 0.11, 1.0),
            _selectedColor,
            mode,
            w,
            Math.Round(HeightSlider.Value),
            RoundedSwitch.IsChecked == true,
            Math.Round(RadiusSlider.Value),
            TopmostSwitch.IsChecked == true);
    }

    /// <summary>更新所有派生界面（说明文字、启用状态、主题锁定、色板选中、信息卡）。</summary>
    private void RefreshDerivedUi()
    {
        bool content = _draft.DisplayMode == BoxDisplayMode.Content;
        ModeHint.Text = _draft.DisplayMode switch
        {
            BoxDisplayMode.Preview => "标题 + 最多 3 个缩略图和总数。点盒子不会打开面板，搜索与「更多」直接挂在盒子上。",
            BoxDisplayMode.TitleOnly => "只留一行标题，最省地方。同样不打开面板。",
            _ => "盒子内嵌图标网格，点空白处打开面板（原有行为）。宽高尺寸只在这一档生效。",
        };
        WidthSlider.IsEnabled = WidthBox.IsEnabled = content;
        HeightSlider.IsEnabled = HeightBox.IsEnabled = content;
        WidthAutoText.Text = content
            ? (WidthSlider.Value <= 0.01 ? "0 = 自适应" : $"固定宽度 · 当前 {WidthSlider.Value:0} px")
            : "缩略图 / 仅标题模式宽度自适应";
        HeightAutoText.Text = content
            ? (HeightSlider.Value <= 0.01 ? "0 = 自适应" : $"固定高度 · 当前 {HeightSlider.Value:0} px")
            : "高度随内容自适应";

        RadiusSlider.IsEnabled = _draft.Rounded;
        RadiusBox.IsEnabled = _draft.Rounded;

        bool locked = ThemeService.IsColorLocked;
        SwatchPanel.IsEnabled = !locked;
        WallpaperBtn.IsEnabled = !locked;
        CopyFromBtn.IsEnabled = true;
        ThemeLockHint.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;

        foreach (var (btn, hex) in _swatches)
        {
            bool on = string.Equals(hex, _selectedColor, StringComparison.OrdinalIgnoreCase);
            btn.BorderBrush = on ? (Brush)Resources["S.Accent"] : (Brush)Resources["S.Stroke"];
            btn.BorderThickness = new Thickness(on ? 2.2 : 1);
        }

        string modeText = _draft.DisplayMode switch
        {
            BoxDisplayMode.Preview => "缩略图 + 标题",
            BoxDisplayMode.TitleOnly => "仅标题",
            _ => "显示内容",
        };
        string roundedText = _draft.Rounded ? $"圆角 {_draft.CornerSize:0} px" : "直角";
        InfoTypeText.Text = ConfigStore.IsPortal(_box)
            ? $"映射盒（普通盒 · {modeText}）"
            : $"普通盒 · {modeText}";
        InfoAppearanceText.Text =
            $"不透明度 {Math.Round(_draft.Opacity * 100):0}% · {roundedText} · 底色 {ThemeService.ResolveColor(_draft.BackColor)}";
        InfoPathText.Text = _store.SourceDir(_box);

        if (ConfigStore.IsPortal(_box))
        {
            NameBox.ToolTip = "映射盒改名只改显示名，不会移动任何文件";
            AppearanceNote.Text =
                $"映射盒：显示的是 {_store.SourceDir(_box)} 里的内容，文件始终在原位置。" +
                "改名只改显示名，不会移动、重命名或删除那个文件夹。";
        }
    }

    // ============================================================
    // 实时预览（真实盒子 + 舞台预览）
    // ============================================================

    private void ApplyDraftChange()
    {
        _draft = NormalizeForMode(_draft);
        ApplyLivePreview();
        SyncNumberBoxes();
        RefreshDerivedUi();
        RefreshHero();
        UpdateSaveBar(!_draft.SameAs(_saved));
    }

    private static DraftState NormalizeForMode(DraftState d)
    {
        if (d.DisplayMode == BoxDisplayMode.Content && d.W < BoxMetrics.ContentMinWidth)
            d = d with { W = BoxMetrics.ContentMinWidth };
        return d;
    }

    /// <summary>把草稿的外观/形状字段即时写到真实盒子（名称除外：改名涉及目录，只在保存时做）。</summary>
    private void ApplyLivePreview()
    {
        _box.Opacity = _draft.Opacity;
        _box.BackColor = _draft.BackColor;
        _box.Rounded = _draft.Rounded;
        _box.CornerSize = _draft.CornerSize;
        _box.Topmost = _draft.Topmost;
        _box.DisplayMode = _draft.DisplayMode;
        _box.W = _draft.W;
        _box.H = _draft.H;
        try { _boxWindow?.ApplySettings(); }
        catch { /* 盒子窗口正在关闭时忽略 */ }
    }

    private void RefreshHero()
    {
        var color = ParseColor(ThemeService.ResolveColor(_draft.BackColor));
        double opacity = Math.Max(_draft.Opacity, 0.11);
        bool lightCard = AppearanceTheme.RelativeLuminance(color) >= 0.62;

        HeroTint.Background = new SolidColorBrush(color);
        HeroTint.Opacity = Math.Clamp(opacity, 0.11, 1.0);

        var ink = lightCard ? Color.FromRgb(0x18, 0x20, 0x2C) : Colors.White;
        Brush InkBrush(byte a) { var b = new SolidColorBrush(Color.FromArgb(a, ink.R, ink.G, ink.B)); b.Freeze(); return b; }
        Brush FillBrush(byte a)
        {
            var b = new SolidColorBrush(lightCard
                ? Color.FromArgb(a, 0, 0, 0)
                : Color.FromArgb(a, 0xFF, 0xFF, 0xFF));
            b.Freeze();
            return b;
        }
        Resources["S.HeroInk"] = InkBrush(0xFF);
        Resources["S.HeroInk2"] = InkBrush(0xC0);
        Resources["S.HeroFill"] = FillBrush(0x24);
        Resources["S.HeroBadge"] = FillBrush(0x1F);

        double radius = _draft.Rounded ? _draft.CornerSize : 0;
        var cr = new CornerRadius(radius);
        HeroTint.CornerRadius = cr;
        HeroSheen.CornerRadius = cr;
        HeroRim.CornerRadius = cr;

        bool content = _draft.DisplayMode == BoxDisplayMode.Content;
        double cardW, cardH;
        if (content)
        {
            cardW = Math.Clamp(Math.Max(_draft.W, BoxMetrics.ContentMinWidth), 220, 480);
            cardH = _draft.H > 0 ? Math.Clamp(_draft.H, 96, 260) : 148;
        }
        else if (_draft.DisplayMode == BoxDisplayMode.TitleOnly)
        {
            cardW = 340; cardH = 62;
        }
        else
        {
            cardW = 340; cardH = 120;
        }
        HeroCard.Width = cardW;
        HeroCard.Height = cardH;

        HeroPreviewRow.Visibility = _draft.DisplayMode == BoxDisplayMode.Preview ? Visibility.Visible : Visibility.Collapsed;
        HeroContentGrid.Visibility = content ? Visibility.Visible : Visibility.Collapsed;
        HeroName.Text = string.IsNullOrWhiteSpace(_draft.Name) ? "未命名" : _draft.Name;
        HeroSizeTag.Text = content && _draft.W > 0 ? $"{cardW:0} × {cardH:0}" : "自适应";
    }

    // ============================================================
    // 事件：控件 → 草稿
    // ============================================================

    private void OnDraftEdited(object sender, RoutedEventArgs e)
    {
        if (_loading || _closed) return;
        // 防止滑杆在极小范围抖动时反复写配置；草稿相等时 UpdateSaveBar 会自己收回去
        PullDraftFromControls();
        ApplyDraftChange();
    }

    private void OnModeClick(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var mode = ReferenceEquals(sender, ModePreviewChip) ? BoxDisplayMode.Preview
            : ReferenceEquals(sender, ModeTitleChip) ? BoxDisplayMode.TitleOnly
            : BoxDisplayMode.Content;

        _loading = true;
        try
        {
            ModePreviewChip.IsChecked = mode == BoxDisplayMode.Preview;
            ModeTitleChip.IsChecked = mode == BoxDisplayMode.TitleOnly;
            ModeContentChip.IsChecked = mode == BoxDisplayMode.Content;
            double min = mode == BoxDisplayMode.Content ? BoxMetrics.ContentMinWidth : 0;
            WidthSlider.Minimum = min;
            if (mode == BoxDisplayMode.Content && WidthSlider.Value < min)
                WidthSlider.Value = min;
        }
        finally { _loading = false; }

        PullDraftFromControls();
        ApplyDraftChange();
    }

    private void OnValueBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        CommitValueBox((TextBox)sender);
        e.Handled = true;
    }

    private void OnValueBoxLostFocus(object sender, RoutedEventArgs e) =>
        CommitValueBox((TextBox)sender);

    private void CommitValueBox(TextBox box)
    {
        var slider = box == OpacityBox ? OpacitySlider
            : box == WidthBox ? WidthSlider
            : box == HeightBox ? HeightSlider
            : box == RadiusBox ? RadiusSlider
            : null;
        if (slider == null) return;
        if (!double.TryParse(box.Text.Trim(), out var v))
        {
            SyncNumberBoxes();
            return;
        }
        v = Math.Clamp(Math.Round(v), slider.Minimum, slider.Maximum);
        if (Math.Abs(slider.Value - v) < 0.01)
        {
            SyncNumberBoxes();
            return;
        }
        slider.Value = v;   // ValueChanged → OnDraftEdited
    }

    private void OnPickWallpaper(object sender, RoutedEventArgs e)
    {
        if (ThemeService.IsColorLocked) return;
        var hex = WallpaperColorService.GetAverageColorHex();
        if (hex == null)
        {
            MessageBox.Show(this, "无法读取桌面壁纸，请手动选择颜色。", "ToniaDeskBox",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _selectedColor = hex;
        PullDraftFromControls();
        ApplyDraftChange();
    }

    private void OnCopyFromBox(object sender, RoutedEventArgs e)
    {
        var others = _config.Boxes.Where(b => !ReferenceEquals(b, _box)).ToList();
        if (others.Count == 0)
        {
            MessageBox.Show(this, "当前没有其他盒子。", "ToniaDeskBox",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var menu = new ContextMenu();
        AppearanceTheme.AttachMenu(menu, _box, _config.Settings.MenuOpacity, this);
        foreach (var src in others)
        {
            var mi = new MenuItem { Header = src.Name, Icon = MenuIcons.CreateSwatch(src.BackColor) };
            mi.Click += (_, _) => CopyFrom(src);
            menu.Items.Add(mi);
        }
        menu.PlacementTarget = (UIElement)sender;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void CopyFrom(BoxConfig src)
    {
        _selectedColor = src.BackColor;
        _draft = _draft with
        {
            Opacity = Math.Clamp(src.Opacity, 0.11, 1.0),
            BackColor = src.BackColor,
            Rounded = src.Rounded,
            CornerSize = src.CornerSize,
            Topmost = src.Topmost,
            W = src.W,
            H = src.H,
        };
        _draft = NormalizeForMode(_draft);
        LoadControlsFromDraft();
        ApplyDraftChange();
    }

    // ============================================================
    // 分组恢复默认
    // ============================================================

    private void OnResetOpacity(object sender, RoutedEventArgs e)
    {
        _draft = _draft with { Opacity = AppearanceTheme.DefaultOpacity };
        LoadControlsFromDraft();
        ApplyDraftChange();
    }

    private void OnResetAppearanceDefault(object sender, RoutedEventArgs e)
    {
        _draft = _draft with
        {
            Opacity = AppearanceTheme.DefaultOpacity,
            BackColor = AppearanceTheme.DefaultBackColor,
        };
        LoadControlsFromDraft();
        ApplyDraftChange();
    }

    private void OnResetSize(object sender, RoutedEventArgs e)
    {
        double minW = _draft.DisplayMode == BoxDisplayMode.Content ? BoxMetrics.ContentMinWidth : 0;
        _draft = _draft with { W = minW, H = 0 };
        LoadControlsFromDraft();
        ApplyDraftChange();
    }

    private void OnResetRadius(object sender, RoutedEventArgs e)
    {
        _draft = _draft with { Rounded = true, CornerSize = 8 };
        LoadControlsFromDraft();
        ApplyDraftChange();
    }

    private void OnResetShapeDefault(object sender, RoutedEventArgs e)
    {
        double minW = _draft.DisplayMode == BoxDisplayMode.Content ? BoxMetrics.ContentMinWidth : 0;
        _draft = _draft with { Rounded = true, CornerSize = 8, W = minW, H = 0 };
        LoadControlsFromDraft();
        ApplyDraftChange();
    }

    // ============================================================
    // 顶栏：未保存胶囊 / 保存 / 还原 / 关窗
    // ============================================================

    private void UpdateSaveBar(bool dirty)
    {
        _flashId++;
        DirtyText.Text = "未保存";
        DirtyDot.Fill = (Brush)Resources["S.Orange"];
        RevertButton.Visibility = SaveButton.Visibility = Visibility.Visible;
        RevertButton.IsEnabled = dirty;
        SaveButton.IsEnabled = dirty;
        ShowSaveBar(dirty);
    }

    private void ShowSaveBar(bool on)
    {
        var anim = new DoubleAnimation(on ? 1 : 0, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        SaveBar.BeginAnimation(OpacityProperty, anim);
        SaveBar.IsHitTestVisible = on;
    }

    private async void FlashSaved()
    {
        int id = ++_flashId;
        DirtyText.Text = "已保存";
        DirtyDot.Fill = (Brush)Resources["S.Green"];
        RevertButton.Visibility = SaveButton.Visibility = Visibility.Collapsed;
        SaveBar.IsHitTestVisible = false;
        ShowSaveBar(true);
        try { await Task.Delay(1600); } catch { }
        if (!_closed && id == _flashId)
        {
            // 1.6 秒内如果又改动过，_flashId 已经变了，由 UpdateSaveBar 接管
            if (!_draft.SameAs(_saved)) UpdateSaveBar(true);
            else ShowSaveBar(false);
        }
    }

    private void OnSave(object sender, RoutedEventArgs e) => SaveDraft();

    private void SaveDraft()
    {
        if (_closed) return;
        PullDraftFromControls();
        string name = _draft.Name.Trim();
        if (name.Length == 0)
        {
            MessageBox.Show(this, "盒子名称不能为空。", "ToniaDeskBox");
            return;
        }
        if (!ConfigStore.IsSafeSegment(name))
        {
            MessageBox.Show(this,
                "名称不能是 . 或 ..，不能包含 \\ / : * ? \" < > | 等字符，也不能使用系统保留名（CON、PRN、NUL、COM1…）。",
                "ToniaDeskBox");
            return;
        }

        // 改名：目录重命名只在真正保存时发生（实时预览期间改的是名字草稿，不碰目录）
        if (!string.Equals(name, _box.Name, StringComparison.Ordinal))
        {
            if (_config.Boxes.Any(b => !ReferenceEquals(b, _box) && string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show(this, $"已有名为“{name}”的盒子。", "ToniaDeskBox");
                return;
            }

            if (ConfigStore.IsPortal(_box))
            {
                _box.Name = name;
            }
            else
            {
                var oldName = _box.Name;
                var oldDir = _store.BoxDir(_box);
                _box.Name = name;
                var newDir = _store.BoxDir(_box);

                if (Directory.Exists(oldDir) && !string.Equals(oldDir, newDir, StringComparison.OrdinalIgnoreCase))
                {
                    if (FileMover.ExistsConflict(newDir))
                    {
                        _box.Name = oldName;
                        MessageBox.Show(this, $"数据目录中已存在文件夹“{name}”，无法重命名。", "ToniaDeskBox");
                        return;
                    }
                    try
                    {
                        FileMover.MoveTo(oldDir, newDir);
                    }
                    catch (Exception ex)
                    {
                        _box.Name = oldName;
                        MessageBox.Show(this, $"重命名失败：{ex.Message}", "ToniaDeskBox");
                        return;
                    }
                }
            }
        }

        _box.Name = name;
        _box.Opacity = _draft.Opacity;
        _box.BackColor = _draft.BackColor;
        _box.Rounded = _draft.Rounded;
        _box.CornerSize = _draft.CornerSize;
        _box.Topmost = _draft.Topmost;
        _box.DisplayMode = _draft.DisplayMode;
        _box.W = _draft.DisplayMode == BoxDisplayMode.Content
            ? Math.Max(_draft.W, BoxMetrics.ContentMinWidth)
            : _draft.W;
        _box.H = _draft.H;

        Applied = true;
        _saved = _draft with { Name = name };
        _draft = _saved.Copy();
        if (!string.Equals(NameBox.Text, name, StringComparison.Ordinal))
        {
            _loading = true;
            NameBox.Text = name;
            _loading = false;
        }

        _store.Save(_config);
        try { _boxWindow?.ApplySettings(); } catch { }
        FlashSaved();
    }

    private void OnRevert(object sender, RoutedEventArgs e)
    {
        if (_closed || _draft.SameAs(_saved)) return;
        _draft = _saved.Copy();
        _selectedColor = _saved.BackColor;
        LoadControlsFromDraft();
        ApplyLivePreview();
        UpdateSaveBar(false);
    }

    private void OnSettingsClosed(object? sender, EventArgs e)
    {
        if (_closed) return;
        _closed = true;
        if (!_draft.SameAs(_saved))
        {
            // 未保存的实时预览不能留在真实盒子上：关闭时静默还原到上次保存状态
            _draft = _saved.Copy();
            try { ApplyLivePreview(); } catch { }
        }
    }

    // ============================================================
    // 顶栏拖动 / 窗口按钮 / 快捷键
    // ============================================================

    private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }
        try { DragMove(); } catch (InvalidOperationException) { }
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximize(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseWindow(object sender, RoutedEventArgs e) => Close();

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (!_draft.SameAs(_saved)) SaveDraft();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && SearchBox.IsKeyboardFocused)
        {
            SearchBox.Clear();
            e.Handled = true;
        }
    }

    // ============================================================
    // 导航与搜索
    // ============================================================

    private static readonly string[] PageKeywords =
    {
        "外观 颜色 背景色 透明度 不透明度 主题 色板 壁纸 material appearance color opacity",
        "形状 圆角 尺寸 宽 高 展示 显示内容 缩略图 标题 shape radius size display mode",
        "盒子 名称 置顶 信息 通用 目录 路径 name topmost general info",
    };

    private void OnNavSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Nav.SelectedItem is not ListBoxItem { Tag: string tag }) return;
        if (!int.TryParse(tag, out int page)) return;
        SelectPage(page);
    }

    private void SelectPage(int page)
    {
        _page = page;
        foreach (ListBoxItem item in Nav.Items)
        {
            if (item.Tag is string t && int.TryParse(t, out int p) && p == page)
            {
                if (!ReferenceEquals(Nav.SelectedItem, item))
                {
                    Nav.SelectedItem = item;
                }
                break;
            }
        }

        PageTitle.Text = page switch { 0 => "外观", 1 => "形状", _ => "盒子" };
        PageSubtitle.Text = page switch
        {
            0 => "调整盒子的通透、着色与表面质感。改动会立即反映到桌面上的盒子。",
            1 => "设置盒子的圆角、尺寸与展示方式。宽高只在「显示内容」模式下生效。",
            _ => "盒子的名称、置顶行为与当前信息。改名只会在点「保存」后发生。",
        };

        HeroBlock.Visibility = page == 2 ? Visibility.Collapsed : Visibility.Visible;
        MaterialMain.Visibility = page == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShapeMain.Visibility = page == 1 ? Visibility.Visible : Visibility.Collapsed;
        GeneralMain.Visibility = page == 2 ? Visibility.Visible : Visibility.Collapsed;
        InspectorMaterial.Visibility = page == 0 ? Visibility.Visible : Visibility.Collapsed;
        InspectorShape.Visibility = page == 1 ? Visibility.Visible : Visibility.Collapsed;
        InspectorGeneral.Visibility = page == 2 ? Visibility.Visible : Visibility.Collapsed;
        RefreshDerivedUi();
        RefreshHero();
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        string q = SearchBox.Text.Trim();
        SearchPlaceholder.Visibility = q.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (q.Length == 0)
        {
            foreach (ListBoxItem item in Nav.Items) item.Visibility = Visibility.Visible;
            return;
        }

        foreach (ListBoxItem item in Nav.Items)
        {
            if (item.Tag is not string tag) { item.Visibility = Visibility.Collapsed; continue; }
            if (tag == "header") { item.Visibility = Visibility.Collapsed; continue; }
            if (!int.TryParse(tag, out int page)) { item.Visibility = Visibility.Collapsed; continue; }
            bool hit = PageKeywords[page].Contains(q, StringComparison.OrdinalIgnoreCase);
            item.Visibility = hit ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
