using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Data;
using System.Windows.Media.Imaging;

namespace Dryline.App.Views;

/// <summary>
/// Loads local PNG files with BitmapCacheOption.OnLoad so WPF never holds file locks on disk.
/// </summary>
public sealed class FilePathToFrozenImageConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string path ? TryLoad(path, 260) : null;

    internal static BitmapImage? TryLoad(string path, int decodePixelHeight = 0)
    {
        try
        {
            using var file = File.OpenRead(path);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = file;
            bmp.DecodePixelHeight = decodePixelHeight;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
            or FormatException or ArgumentException or InvalidOperationException or COMException)
        {
            return null;
        }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
