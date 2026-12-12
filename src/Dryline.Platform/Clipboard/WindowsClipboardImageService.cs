using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Dryline.Core.Abstractions;
using Dryline.Platform.Interop;
using Dryline.Platform.Capture;
using Dryline.Platform.DragDrop;

namespace Dryline.Platform.Clipboard;

public sealed class WindowsClipboardImageService : IClipboardImageService
{
    private readonly IAppLogger _logger;
    private readonly IClipboardAccess _clipboard;
    private readonly DispatcherTimer _clipboardDebounceTimer;

    private HwndSource? _listenerWindow;
    private bool _listening;
    private int _session;
    private uint _lastSelfWriteSeq;
    private uint _lastProcessedSeq;
    private int _retryCount;
    private bool _disposed;

    public WindowsClipboardImageService(IAppLogger logger) : this(logger, new ClipboardAccess()) { }

    internal WindowsClipboardImageService(IAppLogger logger, IClipboardAccess clipboard)
    {
        _logger = logger;
        _clipboard = clipboard;
        _clipboardDebounceTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(45)
        };
        _clipboardDebounceTimer.Tick += OnClipboardDebounceTick;
    }

    public event EventHandler<CapturedImage>? ImageCaptured;
    public bool IsListening => _listening;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_listening)
        {
            return;
        }

        var parameters = new HwndSourceParameters("DrylineClipboardListener")
        {
            ParentWindow = new nint(-3), // HWND_MESSAGE
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };

        _listenerWindow = new HwndSource(parameters);
        _listenerWindow.AddHook(WndProc);
        _listening = _clipboard.AddListener(_listenerWindow.Handle);

        if (!_listening)
        {
            _logger.Warn("Clipboard", $"AddClipboardFormatListener failed with error {Marshal.GetLastWin32Error()}");
            Stop();
        }
        else
        {
            _logger.Info("Clipboard", "Clipboard format listener started.");
        }
    }

    public void Stop()
    {
        _clipboardDebounceTimer.Stop();
        Interlocked.Increment(ref _session);
        if (_listenerWindow is null) return;
        if (_listening) _clipboard.RemoveListener(_listenerWindow.Handle);
        _listening = false;
        _listenerWindow.RemoveHook(WndProc);
        _listenerWindow.Dispose();
        _listenerWindow = null;
    }

    public bool TryCopyImage(string filePath, string contentHash) =>
        TryWrite(() => WindowsOleDragDropHelper.CreateImageDataObject(filePath));

    public bool TryCopyPngBytes(byte[] pngBytes) =>
        pngBytes is { Length: > 0 } && TryWrite(() =>
        {
            var data = new DataObject();
            data.SetData("PNG", new MemoryStream(pngBytes), autoConvert: false);
            data.SetImage(LoadBitmapFromBytes(pngBytes));
            return data;
        });

    public bool TryCopyText(string text) => TryWrite(() =>
    {
        var data = new DataObject();
        data.SetText(text);
        return data;
    });

    private bool TryWrite(Func<DataObject> create)
    {
        if (_disposed) return false;
        try
        {
            var data = create();
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    _clipboard.SetDataObject(data);
                    _lastSelfWriteSeq = _clipboard.SequenceNumber;
                    return true;
                }
                catch (COMException) when (attempt < 4)
                {
                    Thread.Sleep(25 * attempt);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Error("Clipboard", "Failed to copy to clipboard.", ex);
            return false;
        }
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_CLIPBOARDUPDATE) NotifyClipboardChanged();
        return nint.Zero;
    }

    internal void NotifyClipboardChanged()
    {
        if (!_listening) return;
        _retryCount = 0;
        _clipboardDebounceTimer.Stop();
        _clipboardDebounceTimer.Interval = TimeSpan.FromMilliseconds(45);
        _clipboardDebounceTimer.Start();
    }

    private void RetryRead()
    {
        if (_retryCount >= 3) return;
        _clipboardDebounceTimer.Interval = TimeSpan.FromMilliseconds(40 * ++_retryCount);
        _clipboardDebounceTimer.Start();
    }

    private void OnClipboardDebounceTick(object? sender, EventArgs e)
    {
        _clipboardDebounceTimer.Stop();
        if (_disposed || !_listening)
        {
            return;
        }

        HandleClipboardUpdate();
    }

    private void HandleClipboardUpdate()
    {
        var seq = _clipboard.SequenceNumber;
        if (seq == 0 || seq == _lastSelfWriteSeq || seq == _lastProcessedSeq)
        {
            return;
        }

        var allowed = _clipboard.HistoryAllowed;
        if (allowed is null)
        {
            RetryRead();
            return;
        }
        if (!allowed.Value)
        {
            _lastProcessedSeq = seq;
            _logger.Info("Clipboard", "Ignored clipboard update due to privacy exclusion format.");
            return;
        }

        if (!TryExtractRawPayloadOnSta(out var rawPngBytes, out var frozenBitmap, out var transientLock))
        {
            if (transientLock) RetryRead();
            return;
        }

        // An app can replace the data between checking its privacy marker and reading it.
        if (_clipboard.SequenceNumber != seq)
        {
            RetryRead();
            return;
        }
        _lastProcessedSeq = seq;
        if (rawPngBytes is null && frozenBitmap is null)
        {
            return;
        }

        // Offload PNG encoding + SHA-256 hashing off the UI thread so large screenshots never hitch animations.
        var session = _session;
        var deliver = ImageCaptured;
        _ = Task.Run(() =>
        {
            try
            {
                CapturedImage? captured = null;
                if (rawPngBytes is { Length: > 0 })
                {
                    var bmp = LoadBitmapFromBytes(rawPngBytes);
                    captured = new CapturedImage(rawPngBytes, bmp.PixelWidth, bmp.PixelHeight, ComputeSha256(rawPngBytes));
                }
                else if (frozenBitmap is not null)
                {
                    captured = GdiScreenCaptureService.EncodeBitmapSource(frozenBitmap);
                }

                if (captured is null || session != Volatile.Read(ref _session)) return;

                _logger.Info("Clipboard", $"Captured clipboard image {captured.PixelWidth}x{captured.PixelHeight} ({captured.PngBytes.Length} bytes)");
                deliver?.Invoke(this, captured);
            }
            catch (Exception ex)
            {
                _logger.Warn("Clipboard", $"Skipped unreadable clipboard payload: {ex.Message}");
            }
        });
    }

    private bool TryExtractRawPayloadOnSta(out byte[]? pngBytes, out BitmapSource? frozenBitmap, out bool transientLock)
    {
        pngBytes = null;
        frozenBitmap = null;
        transientLock = false;

        try
        {
            var dataObj = _clipboard.GetDataObject();
            if (dataObj is null)
            {
                return true;
            }

            if (dataObj.GetDataPresent("PNG") && dataObj.GetData("PNG") is Stream pngStream)
            {
                using var ms = new MemoryStream();
                if (pngStream.CanSeek) pngStream.Position = 0;
                pngStream.CopyTo(ms);
                var bytes = ms.ToArray();
                if (bytes.Length > 0)
                {
                    pngBytes = bytes;
                    return true;
                }
            }

            if (dataObj.GetData(DataFormats.Bitmap) is BitmapSource image)
            {
                frozenBitmap = image.IsFrozen ? image : (BitmapSource)image.GetAsFrozen();
            }

            return true;
        }
        catch (COMException)
        {
            transientLock = true;
            return false;
        }
        catch (Exception ex)
        {
            _logger.Warn("Clipboard", $"Skipped unreadable clipboard payload: {ex.Message}");
            return true;
        }
    }

    private static BitmapImage LoadBitmapFromBytes(byte[] bytes)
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

    private static string ComputeSha256(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes));

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _clipboardDebounceTimer.Stop();
        _clipboardDebounceTimer.Tick -= OnClipboardDebounceTick;
        Stop();
    }
}
