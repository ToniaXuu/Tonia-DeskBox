using System.Windows;
using System.Windows.Media;

namespace ToniaDeskBox.Services;

/// <summary>
/// 「盒子设置」与「全局设置」共用的 Atrium Settings 明暗两套笔刷。
/// 笔刷以 S.* 键写入窗口自己的 Resources，窗口内的 DynamicResource / FindResource 都能取到。
/// </summary>
public static class SettingsPalette
{
    public static Color ParseColor(string hex)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex); }
        catch { return Color.FromRgb(0x1F, 0x2A, 0x30); }
    }

    public static Brush MakeBrush(string hex)
    {
        var b = new SolidColorBrush(ParseColor(hex));
        b.Freeze();
        return b;
    }

    public static void Apply(Window window)
    {
        Apply(window.Resources);
    }

    /// <summary>非 Window 宿主（如托盘的 ContextMenu）直接往自己的资源表里注入同一套 S.* 笔刷。</summary>
    public static void Apply(ResourceDictionary resources)
    {
        bool light = ThemeService.LightForIcons;
        void B(string key, string hex)
        {
            var b = new SolidColorBrush(ParseColor(hex));
            b.Freeze();
            resources[key] = b;
        }
        void G(string key, Color top, Color bottom)
        {
            var b = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1),
            };
            b.GradientStops.Add(new GradientStop(top, 0));
            b.GradientStops.Add(new GradientStop(bottom, 1));
            b.Freeze();
            resources[key] = b;
        }

        if (light)
        {
            B("S.Page", "#F5F5F7");
            B("S.Sidebar", "#F0F0F3");
            B("S.Card", "#FFFFFF");
            B("S.CardHover", "#FAFAFC");
            B("S.CardActive", "#F3F7FF");
            B("S.Stroke", "#0F000000");
            B("S.Sep", "#E8E8ED");
            B("S.Ink", "#1D1D1F");
            B("S.Ink2", "#6E6E73");
            B("S.Ink3", "#A1A1A6");
            B("S.Fill", "#E8E8ED");
            B("S.FillHover", "#DDDDE3");
            B("S.FillPressed", "#D2D2D8");
            B("S.Hover", "#0A000000");

            // 托盘菜单：半透明玻璃卡片（顶亮底稳），与主界面盒子的材质语言一致
            G("S.MenuSurface",
                Color.FromArgb(0xF7, 0xFF, 0xFF, 0xFF),
                Color.FromArgb(0xF4, 0xF3, 0xF4, 0xF8));
            G("S.MenuSheen",
                Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF),
                Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF));
            B("S.MenuStroke", "#1A000000");
            B("S.MenuHover", "#130A84FF");
            B("S.MenuHoverDanger", "#16E81123");
            B("S.MenuIconTile", "#140A84FF");
            B("S.Danger", "#D70015");
        }
        else
        {
            B("S.Page", "#1C1C1E");
            B("S.Sidebar", "#232325");
            B("S.Card", "#2C2C2E");
            B("S.CardHover", "#333336");
            B("S.CardActive", "#263247");
            B("S.Stroke", "#14FFFFFF");
            B("S.Sep", "#3A3A3C");
            B("S.Ink", "#F5F5F7");
            B("S.Ink2", "#A1A1A6");
            B("S.Ink3", "#6E6E73");
            B("S.Fill", "#3A3A3C");
            B("S.FillHover", "#48484A");
            B("S.FillPressed", "#545456");
            B("S.Hover", "#0FFFFFFF");

            G("S.MenuSurface",
                Color.FromArgb(0xF2, 0x2E, 0x2E, 0x31),
                Color.FromArgb(0xF2, 0x25, 0x25, 0x28));
            G("S.MenuSheen",
                Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF),
                Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF));
            B("S.MenuStroke", "#26FFFFFF");
            B("S.MenuHover", "#260A84FF");
            B("S.MenuHoverDanger", "#33FF453A");
            B("S.MenuIconTile", "#260A84FF");
            B("S.Danger", "#FF453A");
        }
        B("S.Accent", "#0A84FF");
        B("S.AccentHover", "#2490FF");
        B("S.AccentPressed", "#0072E0");
        B("S.Orange", "#FF9F0A");
        B("S.Green", "#30D158");
    }
}
