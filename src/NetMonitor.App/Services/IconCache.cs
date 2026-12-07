using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NetMonitor.App.Services;

/// <summary>
/// 从 exe 路径提取软件图标。
/// <para>
/// 用 shell32 的 <c>SHGetFileInfo</c>：它走系统图标缓存，比 <c>Icon.ExtractAssociatedIcon</c>
/// 更快，也不需要额外引入 System.Drawing。
/// </para>
/// <para>
/// 结果按路径缓存，并且必须 <c>Freeze()</c>——冻结后的 BitmapSource 才能跨线程/跨绑定安全复用。
/// </para>
/// </summary>
public sealed class IconCache
{
    private const uint ShgfiIcon = 0x00000100;
    private const uint ShgfiLargeIcon = 0x00000000;

    private readonly Dictionary<string, BitmapSource?> _cache = new(StringComparer.OrdinalIgnoreCase);

    public BitmapSource? Get(string? imagePath)
    {
        if (string.IsNullOrEmpty(imagePath))
        {
            return null;
        }

        if (_cache.TryGetValue(imagePath, out BitmapSource? cached))
        {
            return cached;
        }

        BitmapSource? icon = null;

        try
        {
            if (File.Exists(imagePath))
            {
                icon = Extract(imagePath);
            }
        }
        catch (Exception)
        {
            // 权限不足/文件消失都很常见，图标缺失不影响任何功能
            icon = null;
        }

        _cache[imagePath] = icon;
        return icon;
    }

    private static BitmapSource? Extract(string path)
    {
        var info = new ShFileInfo();
        IntPtr result = SHGetFileInfoW(path, 0, ref info, (uint)Marshal.SizeOf<ShFileInfo>(), ShgfiIcon | ShgfiLargeIcon);

        if (result == IntPtr.Zero || info.Icon == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            BitmapSource source = Imaging.CreateBitmapSourceFromHIcon(
                info.Icon,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());

            source.Freeze();
            return source;
        }
        finally
        {
            // 不销毁会泄漏 GDI 句柄，长时间运行会耗尽
            DestroyIcon(info.Icon);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo
    {
        public IntPtr Icon;
        public int IconIndex;
        public uint Attributes;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string DisplayName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string TypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr SHGetFileInfoW(
        string path,
        uint fileAttributes,
        ref ShFileInfo fileInfo,
        uint fileInfoSize,
        uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);
}
