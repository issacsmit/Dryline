using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;

namespace Dryline.Platform.DragDrop;

public static class WindowsOleDragDropHelper
{
    public static DataObject CreateImageDataObject(string filePath) =>
        CreateMultiImageDataObject(new[] { filePath });

    public static DataObject CreateMultiImageDataObject(IReadOnlyList<string> filePaths)
    {
        var existing = filePaths.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (existing.Length == 0)
        {
            throw new FileNotFoundException("No valid backing image files exist for drag-drop.");
        }

        var dataObject = new DataObject();
        dataObject.SetData(DataFormats.FileDrop, existing);

        // When dragging a single image, also attach raw PNG + DIB so chat apps and editors accept it directly.
        if (existing.Length == 1)
        {
            var bytes = File.ReadAllBytes(existing[0]);
            var bitmap = LoadFrozenBitmap(bytes);
            dataObject.SetData("PNG", CreatePngStream(bytes, bitmap), autoConvert: false);
            dataObject.SetImage(bitmap);
        }

        return dataObject;
    }

    public static DragDropEffects BeginImageDrag(DependencyObject dragSource, string filePath) =>
        BeginMultiImageDrag(dragSource, new[] { filePath });

    public static DragDropEffects BeginMultiImageDrag(DependencyObject dragSource, IReadOnlyList<string> filePaths) =>
        BeginMultiImageDrag(dragSource, filePaths, out _);

    public static DragDropEffects BeginMultiImageDrag(
        DependencyObject dragSource, IReadOnlyList<string> filePaths, out string[] offeredPaths)
    {
        var dataObject = CreateMultiImageDataObject(filePaths);
        offeredPaths = (string[])dataObject.GetData(DataFormats.FileDrop)!;
        return System.Windows.DragDrop.DoDragDrop(
            dragSource,
            dataObject,
            DragDropEffects.Copy | DragDropEffects.Move);
    }

    private static MemoryStream CreatePngStream(byte[] bytes, BitmapSource bitmap)
    {
        if (bytes is [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, ..])
        {
            return new MemoryStream(bytes);
        }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var stream = new MemoryStream();
        encoder.Save(stream);
        stream.Position = 0;
        return stream;
    }

    private static BitmapImage LoadFrozenBitmap(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }
}
