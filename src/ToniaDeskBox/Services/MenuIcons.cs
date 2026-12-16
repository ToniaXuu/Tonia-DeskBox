using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ToniaDeskBox.Services;

/// <summary>
/// 菜单项左侧的线性小图标（16×16 画布、1.5px 描边、圆头圆角），
/// 托盘菜单与盒子右键菜单共用同一套几何，颜色跟随所在 MenuItem 的 Foreground。
/// </summary>
public static class MenuIcons
{
    private static readonly Dictionary<string, string> PathData = new()
    {
        // 新建盒子：圆角方框 + 加号
        ["plus"] = "M 3,2.2 L 13,2.2 Q 13.8,2.2 13.8,3 L 13.8,13 Q 13.8,13.8 13,13.8 L 3,13.8 Q 2.2,13.8 2.2,13 L 2.2,3 Q 2.2,2.2 3,2.2 Z M 8,5.2 L 8,10.8 M 5.2,8 L 10.8,8",
        // 文件夹
        ["folder"] = "M 2,4.6 Q 2,3.6 3,3.6 L 6.1,3.6 L 7.7,5.3 L 13,5.3 Q 14,5.3 14,6.3 L 14,11.9 Q 14,12.9 13,12.9 L 3,12.9 Q 2,12.9 2,11.9 Z",
        // 映射文件夹：文件夹 + 加号
        ["folder-plus"] = "M 2,4.6 Q 2,3.6 3,3.6 L 6.1,3.6 L 7.7,5.3 L 13,5.3 Q 14,5.3 14,6.3 L 14,11.9 Q 14,12.9 13,12.9 L 3,12.9 Q 2,12.9 2,11.9 Z M 8,7.5 L 8,11.1 M 6.2,9.3 L 9.8,9.3",
        // 显示全部：眼睛
        ["eye"] = "M 1.5,8 C 3.4,4.9 5.8,3.4 8,3.4 C 10.2,3.4 12.6,4.9 14.5,8 C 12.6,11.1 10.2,12.6 8,12.6 C 5.8,12.6 3.4,11.1 1.5,8 Z M 8,6 A 2,2 0 1 1 7.99,6 Z",
        // 隐藏全部：斜线眼睛
        ["eye-off"] = "M 2,2 L 14,14 M 4.2,4.8 C 3.2,5.6 2.3,6.7 1.5,8 C 3.4,11.1 5.8,12.6 8,12.6 C 9.1,12.6 10.2,12.2 11.3,11.6 M 6.3,6.3 A 2.4,2.4 0 0 0 9.7,9.7 M 14.5,8 C 13.5,9.6 12.4,10.7 11.2,11.4",
        // 一键整理桌面：四宫格
        ["tidy"] = "M 2.6,2.6 L 7,2.6 L 7,7 L 2.6,7 Z M 9,2.6 L 13.4,2.6 L 13.4,7 L 9,7 Z M 2.6,9 L 7,9 L 7,13.4 L 2.6,13.4 Z M 9,9 L 13.4,9 L 13.4,13.4 L 9,13.4 Z",
        // 一键恢复桌面：历史时钟 + 回退箭头
        ["restore"] = "M 3,3 L 3,6.5 L 6.5,6.5 M 3.3,4.5 A 5.3,5.3 0 1 1 4.4,11.3 M 8,5.3 L 8,8.3 L 10.3,9.6",
        // 外观设置：两条滑杆
        ["settings"] = "M 2.5,4.5 L 5.5,4.5 M 10.5,4.5 L 13.5,4.5 M 8,2.9 A 1.7,1.7 0 1 1 7.99,2.9 Z M 2.5,11.5 L 4.2,11.5 M 9.4,11.5 L 13.5,11.5 M 6.8,9.9 A 1.7,1.7 0 1 1 6.79,9.9 Z",
        // 退出：门框 + 向右箭头
        ["exit"] = "M 6,3 L 3,3 L 3,13 L 6,13 M 7,8 L 13.5,8 M 10.8,5.3 L 13.5,8 L 10.8,10.7",
        // 打开：右上外跳箭头
        ["open"] = "M 5.2,10.8 L 11.4,4.6 M 6.2,4.6 L 11.4,4.6 L 11.4,9.8",
        // 属性 / 信息
        ["info"] = "M 8,2.2 A 5.8,5.8 0 1 1 7.99,2.2 Z M 8,7.2 L 8,11 M 8,4.9 L 8,5.1",
        // 放回桌面：显示器
        ["desktop"] = "M 2.4,3.2 L 13.6,3.2 L 13.6,10.6 L 2.4,10.6 Z M 5.6,13.2 L 10.4,13.2 M 8,10.6 L 8,13.2",
        // 展示方式：叠层
        ["layers"] = "M 8,2.2 L 13.8,5.3 L 8,8.4 L 2.2,5.3 Z M 2.8,8.2 L 8,11.2 L 13.2,8.2 M 2.8,11 L 8,14 L 13.2,11",
        // 删除：垃圾桶
        ["trash"] = "M 3,4.6 L 13,4.6 M 6,4.6 L 6,3.2 Q 6,2.6 6.6,2.6 L 9.4,2.6 Q 10,2.6 10,3.2 L 10,4.6 M 4.3,4.6 L 4.9,12.8 Q 4.95,13.6 5.8,13.6 L 10.2,13.6 Q 11.05,13.6 11.1,12.8 L 11.7,4.6 M 6.7,7.2 L 6.9,11.2 M 9.3,7.2 L 9.1,11.2",
        // 解散收纳盒：打开的盒子
        ["unbox"] = "M 2.6,5.2 L 8,2.4 L 13.4,5.2 L 13.4,12.4 L 2.6,12.4 Z M 2.6,5.2 L 8,8 L 13.4,5.2 M 8,8 L 8,12.4",
        // 按名称排序
        ["sort-name"] = "M 2.4,4 L 7,4 M 2.4,8 L 6,8 M 2.4,12 L 5,12 M 10.8,3.2 L 10.8,12.6 M 8.6,10.4 L 10.8,12.8 L 13,10.4",
        // 按放入时间排序
        ["sort-time"] = "M 8,2.3 A 5.7,5.7 0 1 1 7.99,2.3 Z M 8,5 L 8,8.2 L 10.4,9.6",
        // 更改映射目标：双向交换箭头
        ["swap"] = "M 2.6,5.4 L 13.4,5.4 M 10.8,2.8 L 13.4,5.4 L 10.8,8 M 13.4,10.6 L 2.6,10.6 M 5.2,8 L 2.6,10.6 L 5.2,13.2",
    };

    private static readonly Dictionary<string, Geometry> GeometryCache = new();

    /// <summary>
    /// 生成一个 16×16 线性图标。颜色走资源键而不是写死：
    /// 盒子右键菜单用 Theme.Icon（随盒子浅/深色自动反色），托盘菜单用 S.Ink。
    /// 必须用 DynamicResource：子菜单在独立的 Popup 里，视觉树祖先链断开，
    /// 不能用 FindAncestor 绑定 MenuItem.Foreground（否则二级菜单图标不显示）。
    /// </summary>
    public static FrameworkElement Create(string name, string brushKey = ThemeKeys.Icon, double opacity = 0.82)
    {
        if (!PathData.TryGetValue(name, out var data))
            data = PathData["info"];

        if (!GeometryCache.TryGetValue(name, out var geometry))
        {
            geometry = Geometry.Parse(data);
            geometry.Freeze();
            GeometryCache[name] = geometry;
        }

        var path = new Path
        {
            Data = geometry,
            StrokeThickness = 1.5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Width = 16,
            Height = 16,
            Stretch = Stretch.Uniform,
            Opacity = opacity,
            SnapsToDevicePixels = false,
            UseLayoutRounding = false,
        };
        path.SetResourceReference(Shape.StrokeProperty, brushKey);
        return path;
    }

    /// <summary>「从其它盒子复制外观」菜单里的颜色圆点。</summary>
    public static FrameworkElement CreateSwatch(string backHex)
    {
        var color = AppearanceTheme.ParseColor(backHex);
        return new Border
        {
            Width = 12,
            Height = 12,
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(color),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, 0, 0, 0)),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }
}
