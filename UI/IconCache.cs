using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Drawing = System.Drawing;

namespace NetSentry.UI;

/// <summary>按 exe 路径提取并缓存进程图标（16x16）。</summary>
public static class IconCache
{
    private static readonly Dictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static ImageSource? Get(string? exePath)
    {
        if (string.IsNullOrEmpty(exePath)) return null;
        if (Cache.TryGetValue(exePath, out var cached)) return cached;

        ImageSource? img = null;
        try
        {
            using var icon = Drawing.Icon.ExtractAssociatedIcon(exePath);
            if (icon != null)
            {
                img = Imaging.CreateBitmapSourceFromHIcon(
                    icon.Handle, Int32Rect.Empty,
                    BitmapSizeOptions.FromWidthAndHeight(16, 16));
                img.Freeze();
            }
        }
        catch { /* 图标提取失败就不显示 */ }

        Cache[exePath] = img;
        return img;
    }
}
