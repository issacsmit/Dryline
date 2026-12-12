using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using Dryline.Platform.DragDrop;
using Dryline.Platform.Input;
using Dryline.Platform.Logging;
using Dryline.Platform.Ocr;
using Dryline.Platform.Tray;
using Windows.Media.Ocr;
using Xunit;
using Xunit.Abstractions;

namespace Dryline.Platform.Robustness.Tests;

/// <summary>
/// 平台互操作、日志、OCR、拖放格式的健壮性测试。
/// </summary>
public sealed class PlatformInteropRobustnessTests
{
    private readonly ITestOutputHelper _output;

    public PlatformInteropRobustnessTests(ITestOutputHelper output) => _output = output;

    // ================= 日志 =================

    [Fact]
    public void FileAppLogger_WritesEntriesToDatedFile()
    {
        using var dir = new TempDir();
        var logger = new FileAppLogger(dir.Path);

        logger.Info("Test", "hello");
        logger.Warn("Test", "careful");
        logger.Error("Test", "boom", new InvalidOperationException("bad"));

        var text = File.ReadAllText(logger.LogFilePath, Encoding.UTF8);
        Assert.Contains("[INFO] [Test] hello", text, StringComparison.Ordinal);
        Assert.Contains("[WARN] [Test] careful", text, StringComparison.Ordinal);
        Assert.Contains("[ERROR] [Test] boom", text, StringComparison.Ordinal);
        Assert.Contains("InvalidOperationException", text, StringComparison.Ordinal);
    }

    [Fact]
    public void FileAppLogger_CanWriteAgainAfterTheLogPathBecomesAvailable()
    {
        using var dir = new TempDir();
        var blocker = dir.Write("not-a-directory", "x");

        var logger = new FileAppLogger(blocker);
        logger.Info("test", "blocked");
        Assert.True(File.Exists(blocker));

        File.Delete(blocker);
        logger.Info("test", "available again");
        Assert.Contains("available again", File.ReadAllText(logger.LogFilePath));
    }

    [Fact]
    public void FileAppLogger_RotatesAndBoundsDailyLogsEvenForLargeUnicodeMessages()
    {
        using var dir = new TempDir();
        var logger = new FileAppLogger(dir.Path);
        var payload = new string('字', 1000);

        for (var i = 0; i < 2000; i++)
        {
            logger.Info("Stress", payload);
        }

        logger.Warn("Stress", new string('文', 1_100_000));
        logger.Info("Stress", "still logging");
        var files = Directory.GetFiles(dir.Path);
        Assert.Equal(3, files.Length);
        Assert.All(files, file => Assert.InRange(new FileInfo(file).Length, 1, 1024 * 1024));
        Assert.Contains("still logging", File.ReadAllText(logger.LogFilePath));
    }

    [Fact]
    public void FileAppLogger_PrunesOnlyExpiredDrylineLogNames()
    {
        using var dir = new TempDir();
        var oldLog = dir.Write("dryline-20001231.log", "old");
        var oldBackup = dir.Write("dryline-20001231.1.log", "old");
        var otherLog = dir.Write("dryline-20001231.private.log", "unrelated");
        var otherData = dir.Write("dryline-20001231.txt", "unrelated");
        var recentName = DateTime.Now.AddDays(-1).ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
        var recentLog = dir.Write($"dryline-{recentName}.log", "recent");
        new FileAppLogger(dir.Path).Info("Stress", "start");
        Assert.False(File.Exists(oldLog));
        Assert.False(File.Exists(oldBackup));
        Assert.True(File.Exists(otherLog));
        Assert.True(File.Exists(otherData));
        Assert.True(File.Exists(recentLog));
    }

    [Fact]
    public void FileAppLogger_ConcurrentWrites_ProduceIntactLines()
    {
        using var dir = new TempDir();
        var logger = new FileAppLogger(dir.Path);
        const int threads = 8;
        const int perThread = 200;

        Parallel.For(0, threads, t =>
        {
            for (var i = 0; i < perThread; i++)
            {
                logger.Info("Conc", $"T{t}-L{i}");
            }
        });

        var lines = File.ReadAllLines(logger.LogFilePath, Encoding.UTF8)
            .Where(l => l.Length > 0)
            .ToArray();

        Assert.Equal(threads * perThread, lines.Length);
        Assert.All(lines, l => Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} [+-]\d{2}:\d{2} \[INFO\] \[Conc\] T\d+-L\d+$", l));
    }

    [Fact]
    public void FileAppLogger_SwallowsWriteFailure_WhenFileLocked()
    {
        using var dir = new TempDir();
        var logger = new FileAppLogger(dir.Path);
        logger.Info("Test", "before");

        using (File.Open(logger.LogFilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var ex = Record.Exception(() => logger.Info("Test", "while-locked"));
            Assert.Null(ex); // 设计如此：日志写入不得使应用崩溃。
        }
    }

    // ================= 托盘图标 / GDI 互操作 =================

    [DllImport("user32.dll")]
    private static extern bool GetIconInfo(nint hIcon, out ICONINFO piconinfo);

    [DllImport("gdi32.dll")]
    private static extern int GetObject(nint hObject, int cbBuffer, nint lpvObject);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public nint hbmMask;
        public nint hbmColor;
    }

    [Theory]
    [InlineData(16)]
    [InlineData(32)]
    [InlineData(48)]
    [InlineData(64)]
    public void TrayIcon_CreatedHandle_HasExpectedBitmapSize(int sizePx)
    {
        var handle = nint.Zero;
        try
        {
            handle = StaRunner.Run(() => DrylineIconFactory.CreateTrayIconHandle(sizePx));
            Assert.NotEqual(nint.Zero, handle);

            // 运行时验证 BITMAPV5HEADER 的托管布局与 Win32 ABI 是否一致：
            // 若结构体大小/字段错位，CreateDIBSection 会失败或产生错误尺寸的位图。
            Assert.True(GetIconInfo(handle, out var info));
            try
            {
                Assert.NotEqual(nint.Zero, info.hbmColor);

                var buffer = Marshal.AllocHGlobal(64);
                try
                {
                    var written = GetObject(info.hbmColor, 64, buffer);
                    Assert.True(written > 0);

                    var bmType = Marshal.ReadInt32(buffer, 0);
                    var bmWidth = Marshal.ReadInt32(buffer, 4);
                    var bmHeight = Marshal.ReadInt32(buffer, 8);
                    var bmBitsPixel = Marshal.ReadInt16(buffer, 18);

                    _output.WriteLine($"size={sizePx} -> BITMAP type={bmType} {bmWidth}x{bmHeight} bpp={bmBitsPixel}");
                    Assert.Equal(sizePx, bmWidth);
                    Assert.Equal(sizePx, Math.Abs(bmHeight));
                    Assert.Equal(32, bmBitsPixel);
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            finally
            {
                if (info.hbmColor != nint.Zero) DeleteObject(info.hbmColor);
                if (info.hbmMask != nint.Zero) DeleteObject(info.hbmMask);
            }
        }
        finally
        {
            if (handle != nint.Zero)
            {
                DrylineIconFactory.DestroyIconHandle(handle);
            }
        }
    }

    [Fact]
    public void VerifyCursorsCanBeCreated_ReportsWhetherBothCustomCursorsAreAvailable()
    {
        var result = StaRunner.Run(() => DrylineCursors.VerifyCursorsCanBeCreated());
        var size = DrylineCursors.CursorPixelSize;

        _output.WriteLine($"CursorPixelSize={size}, VerifyCursorsCanBeCreated={result}");

        Assert.Equal(!ReferenceEquals(DrylineCursors.OpenHand, System.Windows.Input.Cursors.Hand)
            && !ReferenceEquals(DrylineCursors.ClosedHand, System.Windows.Input.Cursors.SizeAll), result);
        Assert.InRange(size, 32, 128);
    }

    [Fact]
    public void Cursors_AreSynthesizedRatherThanFallingBackToSystemCursors()
    {
        // 若合成失败，Lazy 会回退到 Cursors.Hand / Cursors.SizeAll（共享静态实例）。
        var open = StaRunner.Run(() => DrylineCursors.OpenHand);
        var closed = StaRunner.Run(() => DrylineCursors.ClosedHand);

        Assert.False(ReferenceEquals(open, System.Windows.Input.Cursors.Hand),
            "OpenHand 光标合成失败，已回退到系统 Cursors.Hand");
        Assert.False(ReferenceEquals(closed, System.Windows.Input.Cursors.SizeAll),
            "ClosedHand 光标合成失败，已回退到系统 Cursors.SizeAll");
    }

    // ================= OCR =================

    [Fact]
    public async Task Ocr_RecognizePng_NeverThrows()
    {
        var logger = new CollectingLogger();
        var service = new WindowsMediaOcrService(logger);
        var png = TestImages.CreatePng(800, 200, "DRYLINE OCR");

        var result = await service.RecognizePngAsync(png);

        _output.WriteLine($"success={result.Succeeded} lang={result.LanguageTag} elapsed={result.ElapsedMs}ms error={result.ErrorMessage}");
        _output.WriteLine($"text=<{result.Text}>");

        Assert.NotNull(result);
        if (!result.Succeeded)
        {
            // 环境缺少 OCR 语言包属于已知限制，记录而非判失败。
            _output.WriteLine("当前环境未安装 Windows OCR 语言包，识别结果不可用。");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ocr_OversizedImage_IsDownscaledBeforeRecognition(bool tall)
    {
        var max = (int)OcrEngine.MaxImageDimension;
        _output.WriteLine($"OcrEngine.MaxImageDimension = {max}");

        var width = tall ? 200 : max + 64;
        var height = tall ? max + 64 : 200;
        var png = TestImages.CreatePng(width, height, tall ? string.Empty : "BIG");

        var logger = new CollectingLogger();
        var service = new WindowsMediaOcrService(logger);
        var result = await service.RecognizePngAsync(png);

        _output.WriteLine($"输入 {width}x{height} -> success={result.Succeeded} error={result.ErrorMessage}");

        if (OcrEngine.AvailableRecognizerLanguages.Count == 0)
        {
            Assert.False(result.Succeeded);
            Assert.Contains("language pack", result.ErrorMessage);
            return;
        }
        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Empty(logger.Errors);
    }

    [Fact]
    public async Task Ocr_InvalidPngBytes_ReturnsFailureResultWithoutThrowing()
    {
        var logger = new CollectingLogger();
        var service = new WindowsMediaOcrService(logger);

        var result = await service.RecognizePngAsync([1, 2, 3, 4, 5]);

        Assert.False(result.Succeeded);
        Assert.NotEmpty(logger.Errors);
    }

    [Fact]
    public async Task Ocr_EmptyBytes_ReturnsFailureResultWithoutThrowing()
    {
        var logger = new CollectingLogger();
        var service = new WindowsMediaOcrService(logger);

        var result = await service.RecognizePngAsync(Array.Empty<byte>());

        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task Ocr_CancelledToken_PropagatesOperationCanceled()
    {
        var service = new WindowsMediaOcrService(new CollectingLogger());
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.RecognizePngAsync(TestImages.CreatePng(64, 64), cts.Token));
    }

    // ================= 拖放数据格式 =================

    [Fact]
    public void DragDrop_JpegFile_ProvidesRealPngDataWithoutChangingTheSource()
    {
        using var dir = new TempDir();
        var original = TestImages.CreateJpeg(64, 64);
        var jpeg = dir.WriteBytes("photo.png", original);

        var bytes = StaRunner.Run(() =>
        {
            var dataObject = WindowsOleDragDropHelper.CreateImageDataObject(jpeg);
            var stream = dataObject.GetData("PNG") as MemoryStream;
            Assert.NotNull(stream);
            Assert.Equal(0, stream.Position);
            var decoded = new PngBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            Assert.Equal(64, decoded.Frames[0].PixelWidth);
            Assert.Equal(jpeg, Assert.Single((string[])dataObject.GetData(DataFormats.FileDrop)!));
            return stream!.ToArray();
        });

        _output.WriteLine($"PNG 格式前 4 字节: {string.Join(' ', bytes.Take(4).Select(b => b.ToString("X2")))}");

        Assert.True(TestImages.HasPngSignature(bytes));
        Assert.Equal(original, File.ReadAllBytes(jpeg));
    }

    [Fact]
    public void DragDrop_PngFile_ExposesValidPngBytesAndFileDrop()
    {
        using var dir = new TempDir();
        var png = dir.WriteBytes("shot.png", TestImages.CreatePng(64, 64, "X"));

        StaRunner.Run(() =>
        {
            var dataObject = WindowsOleDragDropHelper.CreateImageDataObject(png);

            var files = dataObject.GetData(DataFormats.FileDrop) as string[];
            Assert.NotNull(files);
            Assert.Single(files!);
            Assert.Equal(png, files![0]);

            var stream = dataObject.GetData("PNG") as MemoryStream;
            Assert.NotNull(stream);
            Assert.Equal(File.ReadAllBytes(png), stream!.ToArray());
        });
    }

    [Fact]
    public void DragDrop_AllFilesMissing_RejectsThePayloadBeforeStartingOle()
    {
        using var dir = new TempDir();
        var missing = dir.File("gone.png");

        // The WPF handler handles this exception and keeps the card, covered by AppLifecycleTests.
        Assert.Throws<FileNotFoundException>(() =>
            StaRunner.Run(() => WindowsOleDragDropHelper.CreateImageDataObject(missing)));
    }

    [Fact]
    public void DragDrop_CorruptImageFile_RejectsThePayloadBeforeStartingOle()
    {
        using var dir = new TempDir();
        var corrupt = dir.WriteBytes("corrupt.png", [0x89, 0x50, 0x4E, 0x47, 0x00, 0x01, 0x02]);

        var ex = Record.Exception(() =>
            StaRunner.Run(() => WindowsOleDragDropHelper.CreateImageDataObject(corrupt)));

        _output.WriteLine($"损坏图片拖放 -> {ex?.GetType().Name}: {ex?.Message}");
        Assert.True(ex is IOException or NotSupportedException or FormatException or COMException, ex?.ToString());
    }

    [Fact]
    public void DragDrop_MixedPaths_OffersOnlyTheAvailableFiles()
    {
        using var dir = new TempDir();
        var good = dir.WriteBytes("a.png", TestImages.CreatePng(32, 32, "A"));
        var bad = dir.File("missing.png");

        StaRunner.Run(() =>
        {
            var dataObject = WindowsOleDragDropHelper.CreateMultiImageDataObject(new[] { good, bad });
            var files = dataObject.GetData(DataFormats.FileDrop) as string[];
            Assert.NotNull(files);
            Assert.Single(files!);
            Assert.Equal(good, files![0]);
        });
    }
}
