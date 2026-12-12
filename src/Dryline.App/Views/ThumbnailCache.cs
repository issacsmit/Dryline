using System.IO;
using System.Windows.Media.Imaging;

namespace Dryline.App.Views;

/// <summary>
/// Bounded, thread-safe, frozen thumbnail cache that decodes PNGs off the UI thread
/// with aspect-aware pixel bounds and zero lingering file handles.
/// </summary>
internal static class ThumbnailCache
{
    private const int MaxEntries = 96;
    private const int MaxDecodeWidth = 420;
    private const int MaxDecodeHeight = 240;

    private static readonly object Sync = new();
    private static readonly Dictionary<string, LinkedListNode<CacheEntry>> Map = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<CacheEntry> Lru = new();
    private static readonly SemaphoreSlim DecodeGate = new(2, 2);

    private sealed record CacheEntry(string Key, long LastWriteUtcTicks, BitmapSource Bitmap);

    public static bool TryGetCached(string filePath, out BitmapSource? bitmap)
    {
        bitmap = null;
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        lock (Sync)
        {
            if (Map.TryGetValue(filePath, out var node))
            {
                Lru.Remove(node);
                Lru.AddFirst(node);
                bitmap = node.Value.Bitmap;
                return true;
            }
        }

        return false;
    }

    public static async Task<BitmapSource?> LoadAsync(
        string filePath,
        int pixelWidth,
        int pixelHeight,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(filePath) || cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        if (TryGetCached(filePath, out var cached))
        {
            return cached;
        }

        await DecodeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            if (TryGetCached(filePath, out cached))
            {
                return cached;
            }

            var decoded = DecodeFrozenThumbnail(filePath, pixelWidth, pixelHeight, out var writeTicks);
            if (decoded is null)
            {
                return null;
            }

            lock (Sync)
            {
                if (Map.TryGetValue(filePath, out var existing))
                {
                    Lru.Remove(existing);
                    Map.Remove(filePath);
                }

                var node = new LinkedListNode<CacheEntry>(new CacheEntry(filePath, writeTicks, decoded));
                Lru.AddFirst(node);
                Map[filePath] = node;

                while (Lru.Count > MaxEntries && Lru.Last is { } oldest)
                {
                    Lru.RemoveLast();
                    Map.Remove(oldest.Value.Key);
                }
            }

            return decoded;
        }
        finally
        {
            DecodeGate.Release();
        }
    }

    public static void Invalidate(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        lock (Sync)
        {
            if (Map.TryGetValue(filePath, out var node))
            {
                Lru.Remove(node);
                Map.Remove(filePath);
            }
        }
    }

    public static void Clear()
    {
        lock (Sync)
        {
            Lru.Clear();
            Map.Clear();
        }
    }

    private static BitmapSource? DecodeFrozenThumbnail(
        string path,
        int pixelWidth,
        int pixelHeight,
        out long lastWriteUtcTicks)
    {
        lastWriteUtcTicks = 0;
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            lastWriteUtcTicks = File.GetLastWriteTimeUtc(path).Ticks;

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = fs;

            if (pixelWidth > 0 && pixelHeight > 0)
            {
                var scaleW = (double)MaxDecodeWidth / pixelWidth;
                var scaleH = (double)MaxDecodeHeight / pixelHeight;
                var scale = Math.Min(1.0, Math.Min(scaleW, scaleH));
                if (scale < 1.0)
                {
                    if (scaleW <= scaleH)
                    {
                        bmp.DecodePixelWidth = Math.Max(1, (int)Math.Round(pixelWidth * scale));
                    }
                    else
                    {
                        bmp.DecodePixelHeight = Math.Max(1, (int)Math.Round(pixelHeight * scale));
                    }
                }
            }
            else
            {
                bmp.DecodePixelHeight = MaxDecodeHeight;
            }

            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }
}
