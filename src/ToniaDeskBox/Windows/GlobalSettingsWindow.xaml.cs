using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using ToniaDeskBox.Models;
using ToniaDeskBox.Services;

namespace ToniaDeskBox.Windows;

/// <summary>
/// 全局设置中心（与「盒子设置」同构的 Atrium Settings 架构）：
/// 三栏布局 + 顶栏未保存胶囊。修改通过草稿即时应用到所有盒子实现实时预览，
/// 只有点「保存」才写入配置；「还原」或关窗会把一切恢复成打开时的状态。
/// 存储迁移是唯一例外：它是明确的一次性动作，确认后立即执行。
/// </summary>
public partial class GlobalSettingsWindow : Window
{
    private static readonly string[] Palette =
    {
        "#1F2A30", "#2B2B2B", "#3A3A3A", "#1E1E2E",
        "#202A44", "#2D3B2D", "#4A3434", "#5B4A2F",
        "#F2F2F2", "#DCE3E8", "#E8DFF5", "#FFFFFF",
    };

    private sealed record GlobalDraft(
        ThemeMode Mode,
        double Opacity,
        double MenuOpacity,
        string BackColor,
        bool Rounded,
        double CornerSize,
        double Gap,
        bool Topmost,
        string ShowHotkey,
        string HideHotkey)
    {
        public static GlobalDraft From(AppConfig config)
        {
            var g = config.Settings.Global;
            return new GlobalDraft(
                ThemeService.Mode,
                g?.Opacity ?? 0.85,
                config.Settings.MenuOpacity,
                g?.BackColor ?? "#1F2A30",
                g?.Rounded ?? true,
                g?.CornerSize ?? 8,
                BoxPlacementService.NormalizeGap(config.Settings.BoxGap),
                g?.Topmost ?? false,
                config.Settings.Hotkey,
                config.Settings.HideHotkey);
        }

        public GlobalDraft Copy() => this with { };

        public bool SameAs(GlobalDraft o) =>
            Mode == o.Mode &&
            Math.Abs(Opacity - o.Opacity) < 1e-4 &&
            Math.Abs(MenuOpacity - o.MenuOpacity) < 1e-4 &&
            string.Equals(BackColor, o.BackColor, StringComparison.OrdinalIgnoreCase) &&
            Rounded == o.Rounded &&
            Math.Abs(CornerSize - o.CornerSize) < 0.01 &&
            Math.Abs(Gap - o.Gap) < 0.01 &&
            Topmost == o.Topmost &&
            string.Equals(ShowHotkey, o.ShowHotkey, StringComparison.Ordinal) &&
            string.Equals(HideHotkey, o.HideHotkey, StringComparison.Ordinal);
    }

    private readonly AppConfig _config;
    private readonly ConfigStore _store;
    private readonly List<(Button Btn, string Hex)> _swatches = new();

    private GlobalDraft _saved;
    private GlobalDraft _draft;
    private string _selectedColor;
    // 当前已应用到桌面的间距：预览要靠 ApplyBoxGap(旧值, 新值) 增量重排
    private double _appliedGap;
    private int _page;
    private bool _loading = true;
    private bool _closed;
    private int _flashId;

    public GlobalSettingsWindow(AppConfig config, ConfigStore store)
    {
        InitializeComponent();
        _config = config;
        _store = store;
        SettingsPalette.Apply(this);

        _saved = GlobalDraft.From(config);
        _draft = _saved.Copy();
        _selectedColor = _draft.BackColor;
        _appliedGap = _draft.Gap;

        BuildSwatches();
        LoadControlsFromDraft();
        RefreshStorageInfo();

        Nav.SelectedIndex = 1;   // 第 1 项是分组标题
        SelectPage(0);
        Closed += OnSettingsClosed;
    }

    // ============================================================
    // 初始化界面
    // ============================================================

    private static Brush MakeBrush(string hex) => SettingsPalette.MakeBrush(hex);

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

    /// <summary>把草稿灌进控件（不触发脏状态更新）。</summary>
    private void LoadControlsFromDraft()
    {
        _loading = true;
        try
        {
            OpacitySlider.Value = Math.Clamp(_draft.Opacity * 100, 11, 100);
            MenuOpacitySlider.Value = Math.Clamp(_draft.MenuOpacity * 100, 60, 100);
            RoundedSwitch.IsChecked = _draft.Rounded;
            RadiusSlider.Value = Math.Clamp(_draft.CornerSize, 0, 24);
            GapSlider.Value = Math.Clamp(_draft.Gap, 0, 32);
            TopmostSwitch.IsChecked = _draft.Topmost;
            ThemeSystemChip.IsChecked = _draft.Mode == ThemeMode.System;
            ThemeLightChip.IsChecked = _draft.Mode == ThemeMode.Light;
            ThemeDarkChip.IsChecked = _draft.Mode == ThemeMode.Dark;
            ThemeCustomChip.IsChecked = _draft.Mode == ThemeMode.Custom;
            _selectedColor = _draft.BackColor;
            _showHotkey = _draft.ShowHotkey;
            _hideHotkey = _draft.HideHotkey;
        }
        finally
        {
            _loading = false;
        }
        SyncValueBoxes();
        SyncHotkeyBoxes();
        RefreshDerivedUi();
        RefreshHero();
    }

    private void SyncValueBoxes()
    {
        if (!IsInitialized) return;
        OpacityBox.Text = $"{Math.Round(OpacitySlider.Value):0}";
        MenuOpacityBox.Text = $"{Math.Round(MenuOpacitySlider.Value):0}";
        RadiusBox.Text = $"{Math.Round(RadiusSlider.Value):0}";
        GapBox.Text = $"{Math.Round(GapSlider.Value):0}";
    }

    /// <summary>从控件读出一份新的草稿（不修改 _saved，不更新保存条）。</summary>
    private void PullDraftFromControls()
    {
        _draft = new GlobalDraft(
            ThemeSystemChip.IsChecked == true ? ThemeMode.System
                : ThemeLightChip.IsChecked == true ? ThemeMode.Light
                : ThemeDarkChip.IsChecked == true ? ThemeMode.Dark
                : ThemeMode.Custom,
            Math.Clamp(OpacitySlider.Value / 100.0, 0.11, 1.0),
            Math.Clamp(MenuOpacitySlider.Value / 100.0, 0.6, 1.0),
            _selectedColor,
            RoundedSwitch.IsChecked == true,
            Math.Round(RadiusSlider.Value),
            Math.Round(GapSlider.Value),
            TopmostSwitch.IsChecked == true,
            _showHotkey,
            _hideHotkey);
    }

    /// <summary>更新所有派生界面（说明文字、锁定状态、色板选中、检查器）。</summary>
    private void RefreshDerivedUi()
    {
        bool locked = ThemeService.IsColorLocked;
        SwatchPanel.IsEnabled = !locked;
        WallpaperBtn.IsEnabled = !locked;
        ThemeLockHint.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
        ThemeHint.Text = locked
            ? "底色由主题统一决定；各盒子原来的配色会保留，切回「自定义」即可恢复。"
            : "各盒子使用自己的配色，这里改的是默认值，也能单独在盒子设置里改。";

        foreach (var (btn, hex) in _swatches)
        {
            bool on = string.Equals(hex, _selectedColor, StringComparison.OrdinalIgnoreCase);
            btn.BorderBrush = on ? (Brush)Resources["S.Accent"] : (Brush)Resources["S.Stroke"];
            btn.BorderThickness = new Thickness(on ? 2.2 : 1);
        }

        string modeText = _draft.Mode switch
        {
            ThemeMode.System => "跟随系统",
            ThemeMode.Light => "浅色",
            ThemeMode.Dark => "深色",
            _ => "自定义",
        };
        InspModeText.Text = modeText;
        string resolved = ThemeService.ResolveColor(_draft.BackColor);
        InspColorBrush.Background = MakeBrush(resolved);
        InspColorText.Text = resolved;
        InspOpacityText.Text = $"{Math.Round(_draft.Opacity * 100):0}% · 菜单 {Math.Round(_draft.MenuOpacity * 100):0}%";

        InspRadiusText.Text = _draft.Rounded ? $"启用 · {_draft.CornerSize:0} px" : "直角";
        InspGapText.Text = $"{_draft.Gap:0} px";
        InspTopmostText.Text = _draft.Topmost ? "保持在最前" : "守在桌面层";
        SyncGeneralPage();
    }

    // ============================================================
    // 实时预览（真实盒子 + 舞台预览）
    // ============================================================

    private void ApplyDraftChange()
    {
        ApplyLivePreview();
        SyncValueBoxes();
        RefreshDerivedUi();
        RefreshHero();
        UpdateSaveBar(!_draft.SameAs(_saved));
    }

    /// <summary>把草稿即时写到真实桌面：主题、全部盒子外观、间距、菜单透明度（不写配置文件）。</summary>
    private void ApplyLivePreview()
    {
        // 主题切换会广播 Changed，App 会刷新全部盒子并持久化 ThemeMode
        //（主题是「点一下就地生效」的既有语义，还原时会切回打开时的模式）
        ThemeService.SetMode(_draft.Mode);

        var g = new GlobalBoxSettings
        {
            Opacity = _draft.Opacity,
            BackColor = _draft.BackColor,
            Rounded = _draft.Rounded,
            CornerSize = _draft.CornerSize,
            Topmost = _draft.Topmost,
        };
        if (Application.Current is App app)
        {
            try { app.ApplyGlobalToAllBoxes(g, save: false); } catch { /* 窗口正在关闭时忽略 */ }
            try
            {
                double newGap = BoxPlacementService.NormalizeGap(_draft.Gap);
                app.ApplyBoxGap(_appliedGap, newGap);
                _appliedGap = newGap;
            }
            catch { }
        }
        _config.Settings.MenuOpacity = _draft.MenuOpacity;
    }

    private void RefreshHero()
    {
        var color = SettingsPalette.ParseColor(ThemeService.ResolveColor(_draft.BackColor));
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
        var miniCr = new CornerRadius(Math.Min(radius, 10));
        HeroGapCard1.CornerRadius = miniCr;
        HeroGapCard2.CornerRadius = miniCr;
        HeroGapSlot.Width = Math.Clamp(_draft.Gap, 0, 32);

        HeroGapRow.Visibility = _page == 1 ? Visibility.Visible : Visibility.Collapsed;
        HeroSizeTag.Text = $"{Math.Round(_draft.Opacity * 100):0}% · {(_draft.Rounded ? $"圆角 {radius:0}" : "直角")}";
    }

    // ============================================================
    // 事件：控件 → 草稿
    // ============================================================

    private void OnDraftEdited(object sender, RoutedEventArgs e)
    {
        if (_loading || _closed) return;
        PullDraftFromControls();
        ApplyDraftChange();
    }

    private void OnThemeChipClick(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var mode = ReferenceEquals(sender, ThemeSystemChip) ? ThemeMode.System
            : ReferenceEquals(sender, ThemeLightChip) ? ThemeMode.Light
            : ReferenceEquals(sender, ThemeDarkChip) ? ThemeMode.Dark
            : ThemeMode.Custom;

        _loading = true;
        try
        {
            ThemeSystemChip.IsChecked = mode == ThemeMode.System;
            ThemeLightChip.IsChecked = mode == ThemeMode.Light;
            ThemeDarkChip.IsChecked = mode == ThemeMode.Dark;
            ThemeCustomChip.IsChecked = mode == ThemeMode.Custom;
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
            : box == MenuOpacityBox ? MenuOpacitySlider
            : box == GapBox ? GapSlider
            : box == RadiusBox ? RadiusSlider
            : null;
        if (slider == null) return;
        if (!double.TryParse(box.Text.Trim(), out var v))
        {
            SyncValueBoxes();
            return;
        }
        v = Math.Clamp(Math.Round(v), slider.Minimum, slider.Maximum);
        if (Math.Abs(slider.Value - v) < 0.01)
        {
            SyncValueBoxes();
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

    // ============================================================
    // 分组恢复默认
    // ============================================================

    private void OnResetAppearanceDefault(object sender, RoutedEventArgs e)
    {
        if (ThemeService.IsColorLocked) return;
        _selectedColor = AppearanceTheme.DefaultBackColor;
        _draft = _draft with
        {
            Opacity = AppearanceTheme.DefaultOpacity,
            BackColor = AppearanceTheme.DefaultBackColor,
            Mode = ThemeMode.Custom,
        };
        LoadControlsFromDraft();
        ApplyDraftChange();
    }

    private void OnResetLayoutDefault(object sender, RoutedEventArgs e)
    {
        _draft = _draft with { Rounded = true, CornerSize = 8, Gap = 12, Topmost = false };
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
            if (!_draft.SameAs(_saved)) UpdateSaveBar(true);
            else ShowSaveBar(false);
        }
    }

    private void OnSave(object sender, RoutedEventArgs e) => SaveDraft();

    private void SaveDraft()
    {
        if (_closed) return;
        PullDraftFromControls();

        var g = _config.Settings.Global ??= new GlobalBoxSettings();
        g.Opacity = _draft.Opacity;
        g.BackColor = _draft.BackColor;
        g.Rounded = _draft.Rounded;
        g.CornerSize = _draft.CornerSize;
        g.Topmost = _draft.Topmost;
        _config.Settings.MenuOpacity = _draft.MenuOpacity;
        double oldGap = _appliedGap;
        _config.Settings.BoxGap = BoxPlacementService.NormalizeGap(_draft.Gap);
        _config.Settings.Hotkey = _draft.ShowHotkey;
        _config.Settings.HideHotkey = _draft.HideHotkey;
        _store.Save(_config);

        if (Application.Current is App app)
        {
            app.ApplyGlobalToAllBoxes(g);
            app.ApplyBoxGap(oldGap, _config.Settings.BoxGap);
            _appliedGap = _config.Settings.BoxGap;

            // 热键注册失败最常见的原因是键位被占用：就地提示并留在窗口里，
            // 让用户直接换一个，而不是关掉窗口后才发现热键不生效
            var error = app.ApplyHotkeys(reportToUser: false);
            if (error.Length > 0)
            {
                MessageBox.Show(this,
                    $"{error}\n\n可以点输入框重新录制一个组合键，或点「清除」暂时不用热键。",
                    "全局热键", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        _saved = _draft.Copy();
        FlashSaved();
    }

    private void OnRevert(object sender, RoutedEventArgs e)
    {
        if (_closed || _draft.SameAs(_saved)) return;
        _draft = _saved.Copy();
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
            // 未保存的实时预览不能留在真实盒子上：关闭时静默还原到打开时的状态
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
        "外观 主题 跟随系统 浅色 深色 自定义 透明度 不透明度 菜单 背景色 色板 壁纸 material appearance theme opacity color",
        "布局 圆角 半径 间距 缝隙 置顶 最前 整理盒子 自动排列 layout radius gap topmost sort",
        "热键 快捷键 呼出 收起 组合键 hotkey shortcut",
        "存储 位置 迁移 磁盘 文件 目录 备份 导出 导入 zip storage migrate disk folder backup",
        "通用 新建盒子 映射文件夹 开机自启 启动 整理桌面 恢复桌面 检查更新 版本 关于 update version autostart general",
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

        PageTitle.Text = page switch { 0 => "外观", 1 => "布局", 2 => "热键", 3 => "存储", _ => "通用" };
        PageSubtitle.Text = page switch
        {
            0 => "统一所有盒子的主题、透明度与底色。改动会立即反映到桌面上所有盒子。",
            1 => "圆角、间距与置顶，这是所有盒子共用的默认值。",
            2 => "全局呼出与收起组合键。保存后立即生效。",
            3 => "盒子文件的存放位置与备份。迁移会自动搬移现有文件。",
            _ => "盒子创建、开机自启、桌面整理与版本更新。",
        };

        HeroBlock.Visibility = page is 0 or 1 ? Visibility.Visible : Visibility.Collapsed;
        AppearanceMain.Visibility = page == 0 ? Visibility.Visible : Visibility.Collapsed;
        LayoutMain.Visibility = page == 1 ? Visibility.Visible : Visibility.Collapsed;
        HotkeyMain.Visibility = page == 2 ? Visibility.Visible : Visibility.Collapsed;
        StorageMain.Visibility = page == 3 ? Visibility.Visible : Visibility.Collapsed;
        GeneralMain.Visibility = page == 4 ? Visibility.Visible : Visibility.Collapsed;
        InspectorAppearance.Visibility = page == 0 ? Visibility.Visible : Visibility.Collapsed;
        InspectorLayout.Visibility = page == 1 ? Visibility.Visible : Visibility.Collapsed;
        InspectorHotkey.Visibility = page == 2 ? Visibility.Visible : Visibility.Collapsed;
        InspectorStorage.Visibility = page == 3 ? Visibility.Visible : Visibility.Collapsed;
        InspectorGeneral.Visibility = page == 4 ? Visibility.Visible : Visibility.Collapsed;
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

    // ============================================================
    // 全局热键
    // ============================================================

    // "" = 用默认值；"-" = 明确关闭；其余是录制下来的组合键
    private string _showHotkey = "";
    private string _hideHotkey = "";

    private void SyncHotkeyBoxes()
    {
        ShowHotkeyBox.Text = _showHotkey switch
        {
            HotkeyService.Disabled => "未启用",
            "" => HotkeyService.DefaultShow,
            _ => _showHotkey,
        };
        HideHotkeyBox.Text = string.IsNullOrWhiteSpace(_hideHotkey) ? "未设置" : _hideHotkey;
        HotkeyHintText.Text =
            $"默认 {HotkeyService.DefaultShow}。点进输入框后直接按下组合键即可录制（必须含 Ctrl / Alt / Shift / Win 之一）；" +
            "键位被其他程序占用时会有提示，换一个即可。";
    }

    private void OnHotkeyBoxFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // 把光标放到末尾：录制时按键不会替换掉已有文字，整串会由录制结果覆盖
        if (sender is TextBox tb) tb.CaretIndex = tb.Text.Length;
    }

    private void OnShowHotkeyKeyDown(object sender, KeyEventArgs e)
    {
        e.Handled = true;
        if (e.Key is Key.Back or Key.Delete)
        {
            _showHotkey = HotkeyService.Disabled;
            SyncHotkeyBoxes();
            OnDraftEdited(sender, e);
            return;
        }
        CaptureHotkey(e, h => _showHotkey = h);
    }

    private void OnHideHotkeyKeyDown(object sender, KeyEventArgs e)
    {
        e.Handled = true;
        if (e.Key is Key.Back or Key.Delete)
        {
            _hideHotkey = "";
            SyncHotkeyBoxes();
            OnDraftEdited(sender, e);
            return;
        }
        CaptureHotkey(e, h => _hideHotkey = h);
    }

    private void CaptureHotkey(KeyEventArgs e, Action<string> apply)
    {
        // Alt 组合在 WPF 里以 Key.System 到达，真正的键在 SystemKey 上
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var combo = HotkeyService.FromKeyEvent(key, Keyboard.Modifiers);
        if (combo == null)
        {
            HotkeyHintText.Text = "需要一个「修饰键 + 主键」的组合，例如 Ctrl+Alt+D。";
            return;
        }
        apply(combo);
        SyncHotkeyBoxes();
        MarkDirtyFromControl();
    }

    private void OnClearShowHotkey(object sender, RoutedEventArgs e)
    {
        _showHotkey = HotkeyService.Disabled;
        SyncHotkeyBoxes();
        HotkeyHintText.Text = "已清除：保存后不再注册呼出热键。想恢复默认就重新录制一个组合键。";
        MarkDirtyFromControl();
    }

    private void OnClearHideHotkey(object sender, RoutedEventArgs e)
    {
        _hideHotkey = "";
        SyncHotkeyBoxes();
        MarkDirtyFromControl();
    }

    private void MarkDirtyFromControl()
    {
        if (_loading || _closed) return;
        PullDraftFromControls();
        ApplyDraftChange();
    }

    // ============================================================
    // 通用页：盒子创建 / 开机自启 / 桌面整理 / 关于
    // 这些是从托盘菜单移入的「一次性动作 + 系统级状态」，不走草稿、点了立即生效，
    // 实现直接复用 App 里的同一批方法（与托盘菜单/热键是同一个入口，不存在两份逻辑）。
    // ============================================================

    private App? AppSvc => Application.Current as App;

    private void SyncGeneralPage()
    {
        if (!IsInitialized) return;
        bool auto = AutoStartService.IsEnabled();
        // 状态以注册表为唯一权威来源：安全软件拦截写入时，界面不能替系统说谎
        AutoStartSwitch.IsChecked = auto;
        InspAutoStartText.Text = auto ? "已开启" : "关闭";
        InspVersionText.Text = $"v{UpdateService.CurrentVersion}";
        VersionText.Text = $"Tonia DeskBox v{UpdateService.CurrentVersion}";
    }

    private void OnNewBox(object sender, RoutedEventArgs e) => AppSvc?.CreateBox();

    private void OnMapFolder(object sender, RoutedEventArgs e) => AppSvc?.MapFolder();

    private void OnTidyDesktop(object sender, RoutedEventArgs e) => AppSvc?.TidyDesktop();

    private void OnRestoreDesktop(object sender, RoutedEventArgs e) => AppSvc?.RestoreDesktop();

    private void OnAutoSortBoxes(object sender, RoutedEventArgs e) => AppSvc?.AutoSortBoxes();

    private void OnCheckUpdate(object sender, RoutedEventArgs e) => AppSvc?.OpenUpdate();

    private void OnAutoStartToggle(object sender, RoutedEventArgs e)
    {
        AppSvc?.OnAutoStartToggled(AutoStartSwitch.IsChecked == true);
        SyncGeneralPage();
    }

    private void OnOpenDataDir(object sender, RoutedEventArgs e)
    {
        var dir = _store.DataRoot;
        try
        {
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start("explorer.exe", dir);
        }
        catch
        {
            // 外置盘被拔掉等情况：不弹窗打断，用户可在本页看到实际路径
        }
    }

    private void OnExportBackup(object sender, RoutedEventArgs e) => AppSvc?.ExportBackup();

    private void OnImportBackup(object sender, RoutedEventArgs e) => AppSvc?.ImportBackup();

    // ============================================================
    // 存储位置（一次性动作，不走草稿）
    // ============================================================

    private CancellationTokenSource? _migrationCts;

    private void RefreshStorageInfo()
    {
        var root = _store.DataRoot;
        StoragePathText.Text = root;
        StoragePathText.ToolTip = root;

        var plan = StorageMigration.Scan(root);
        var free = StorageMigration.FreeSpaceOf(root);
        var parts = new List<string>
        {
            $"{_config.Boxes.Count} 个盒子",
            $"占用 {StorageMigration.Format(plan.TotalBytes)}",
        };
        if (free.HasValue) parts.Add($"该盘可用 {StorageMigration.Format(free.Value)}");
        if (_store.UsedFallbackRoot) parts.Add("注意：配置的位置本次不可用，已临时回退");
        StorageStatsText.Text = string.Join(" · ", parts);

        ResetStorageBtn.IsEnabled = !_store.IsUsingDefaultRoot;
    }

    private async void OnChangeStorage(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择盒子的存储位置",
            InitialDirectory = _store.DataRoot,
            Multiselect = false,
        };
        if (dlg.ShowDialog(this) != true) return;
        await MigrateToAsync(dlg.FolderName);
    }

    private async void OnResetStorage(object sender, RoutedEventArgs e) =>
        await MigrateToAsync(_store.DefaultDataRoot);

    /// <summary>
    /// 迁移期间锁住整块内容。遮罩只挡鼠标，Enter / Esc 还会走快捷键，
    /// 所以内容整体 IsEnabled=false 才能同时挡住鼠标、Tab 与这两个键。
    /// </summary>
    private void SetBusy(bool busy) => ContentRoot.IsEnabled = !busy;

    private void OnCancelMigration(object sender, RoutedEventArgs e)
    {
        _migrationCts?.Cancel();
        BusyCancelBtn.IsEnabled = false;
        BusyTitle.Text = "正在取消…";
    }

    private async Task MigrateToAsync(string target)
    {
        if (Application.Current is not App app) return;

        var current = _store.DataRoot;

        if (!StorageMigration.ValidateTarget(target, current, _store.ConfigDir, out var invalid))
        {
            MessageBox.Show(this, invalid, "存储位置",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var plan = StorageMigration.Scan(current);
        var free = StorageMigration.FreeSpaceOf(target);

        var confirm = $"将把 {_config.Boxes.Count} 个盒子的 {plan.FileCount} 个文件" +
                      $"（{StorageMigration.Format(plan.TotalBytes)}）迁移到：\n{target}\n\n" +
                      $"原位置：{current}\n";
        if (free.HasValue)
            confirm += $"目标位置可用空间：{StorageMigration.Format(free.Value)}\n";
        confirm += "\n迁移期间盒子会暂时隐藏，完成后自动恢复。是否继续？";

        if (MessageBox.Show(this, confirm, "迁移存储位置",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        app.StorageBusy = true;
        var hidden = app.BoxWindows.Where(w => w.IsVisible).ToList();
        foreach (var w in hidden) w.Hide();

        BusyOverlay.Visibility = Visibility.Visible;
        SetBusy(true);
        BusyTitle.Text = "正在迁移盒子文件…";
        BusyBar.IsIndeterminate = true;
        BusyBar.Value = 0;
        BusyDetail.Text = "准备中…";
        BusyCancelBtn.IsEnabled = true;
        _migrationCts = new CancellationTokenSource();
        var token = _migrationCts.Token;

        var progress = new Progress<MigrationProgress>(p =>
        {
            if (BusyBar.IsIndeterminate) BusyBar.IsIndeterminate = false;
            BusyBar.Value = p.Percent;
            BusyDetail.Text =
                $"{p.DoneFiles}/{p.TotalFiles} 个文件 · " +
                $"{StorageMigration.Format(p.DoneBytes)} / {StorageMigration.Format(p.TotalBytes)}";
            if (!string.IsNullOrEmpty(p.Current)) BusyDetail.ToolTip = p.Current;
        });

        MigrationResult result;
        try
        {
            // 只复制+校验，不在这里删源：等配置真的切过去了再删
            result = await Task.Run(
                () => StorageMigration.Migrate(current, target, progress, token, purgeSource: false),
                token);
        }
        catch (OperationCanceledException)
        {
            result = new MigrationResult { Success = false, Canceled = true, Error = "已取消。" };
        }
        catch (Exception ex)
        {
            result = new MigrationResult { Success = false, Error = ex.Message };
        }
        finally
        {
            BusyOverlay.Visibility = Visibility.Collapsed;
            SetBusy(false);
            _migrationCts?.Dispose();
            _migrationCts = null;
        }

        if (!result.Success)
        {
            app.StorageBusy = false;
            foreach (var w in hidden) w.Show();
            RefreshStorageInfo();
            if (!result.Canceled)
            {
                MessageBox.Show(this, result.Error ?? "迁移失败，原位置未改动。",
                    "迁移存储位置", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return;
        }

        if (!_store.TrySetDataRoot(target, out var setError))
        {
            // 副本已经复制好了，但切不过去：保持原位不动，源仍然完整
            app.StorageBusy = false;
            foreach (var w in hidden) w.Show();
            RefreshStorageInfo();
            MessageBox.Show(this,
                $"文件已复制到新位置，但无法切换过去：{setError}\n\n" +
                $"当前存储位置保持不变，原文件完好。\n新位置的副本可手动删除：\n{target}",
                "迁移存储位置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _config.Settings.DataRoot = _store.IsUsingDefaultRoot ? null : _store.DataRoot;
        _store.Save(_config);
        _store.Log($"存储位置迁移：{current} -> {target}；" +
                   $"{result.MovedFiles} 个文件 / {StorageMigration.Format(result.MovedBytes)}。");

        // 配置已经指向新根，这才清空原位置；删不掉只提示，不影响使用
        var cleanupErrors = await Task.Run(() => StorageMigration.PurgeSource(current));
        if (cleanupErrors.Count > 0)
            _store.Log("原位置清理未完成：" + string.Join("；", cleanupErrors));

        app.OnDataRootChanged();
        app.StorageBusy = false;
        RefreshStorageInfo();

        var done = $"已迁移 {result.MovedFiles} 个文件（{StorageMigration.Format(result.MovedBytes)}）。\n\n" +
                   $"新位置：{target}";
        if (cleanupErrors.Count > 0)
            done += $"\n\n{StorageMigration.BuildCleanupWarning(cleanupErrors)}";

        MessageBox.Show(this, done, "迁移完成",
            MessageBoxButton.OK, MessageBoxImage.Information);
    }
}
