using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Dryline.Core.Abstractions;
using Dryline.Core.Models;
using Dryline.Platform.Capture;
using Dryline.Platform.DragDrop;
using Dryline.Platform.Input;
using Dryline.Platform.Monitors;
using Dryline.Platform.Ocr;
using Dryline.Platform.Storage;
using Dryline.Platform.Tray;
using Dryline.Platform.Windowing;

namespace Dryline.App.Diagnostics;

public sealed record PlatformVerificationReport(
    DateTimeOffset TimestampUtc,
    bool AllPassed,
    int MonitorCount,
    IReadOnlyList<MonitorInfo> Monitors,
    bool FullscreenDetectorSucceeded,
    FullscreenDiagnostic? FullscreenDiagnostic,
    bool ScreenCaptureSucceeded,
    int CapturedWidth,
    int CapturedHeight,
    int CapturedPngBytes,
    bool NonActivatingStyleVerified,
    bool OleDragObjectVerified,
    bool CustomTrayIconVerified,
    bool HandCursorsVerified,
    int HandCursorPixelSize,
    IReadOnlyList<string> AvailableOcrLanguages,
    bool OcrSucceeded,
    string OcrLanguageTag,
    long OcrElapsedMs,
    string OcrRecognizedText,
    string? ErrorSummary);

public static class PlatformVerifier
{
    public static Task<int> RunAsync(string reportPath, IAppLogger logger) =>
        RunAsync(reportPath, logger, new GdiScreenCaptureService().CaptureRect);

    internal static async Task<int> RunAsync(string reportPath, IAppLogger logger, Func<PixelRect, CapturedImage> capture)
    {
        var errors = new List<string>();
        var monitorService = new WindowsMonitorService();
        var fullscreenDetector = new WindowsFullscreenDetector(monitorService);
        var ocrService = new WindowsMediaOcrService(logger);
        var tempDir = Path.Combine(Path.GetTempPath(), "DrylineVerify", Guid.NewGuid().ToString("N")[..8]);
        using var storage = new LocalItemStorage(tempDir);

        IReadOnlyList<MonitorInfo> monitors = Array.Empty<MonitorInfo>();
        bool fullscreenOk = false;
        FullscreenDiagnostic? fullscreenDiag = null;
        bool captureOk = false;
        int capW = 0, capH = 0, capBytes = 0;
        bool nonActivatingOk = false;
        bool oleDragOk = false;
        bool customTrayIconOk = false;
        bool handCursorsOk = false;
        int handCursorSize = 0;
        IReadOnlyList<string> ocrLangs = Array.Empty<string>();
        OcrResult ocrResult = new(false, string.Empty, string.Empty, 0, "Not run");

        try
        {
            // 1. Monitors & Per-Monitor V2 DPI
            monitors = monitorService.GetMonitors();
            if (monitors.Count == 0)
            {
                errors.Add("No monitors enumerated.");
            }

            // 2. Fullscreen detector
            try
            {
                fullscreenDiag = fullscreenDetector.Inspect(monitors.FirstOrDefault());
                fullscreenOk = true;
            }
            catch (Exception ex)
            {
                errors.Add($"FullscreenDetector failed: {ex.Message}");
            }

            // 3. Screen capture
            var primary = monitorService.GetPrimaryMonitor();
            if (primary is not null)
            {
                try
                {
                    var sampleWidth = Math.Min(400, primary.Bounds.Width);
                    var sampleHeight = Math.Min(240, primary.Bounds.Height);
                    var sampleRect = new PixelRect(primary.Bounds.Left, primary.Bounds.Top, sampleWidth, sampleHeight);
                    var captured = capture(sampleRect);
                    capW = captured.PixelWidth;
                    capH = captured.PixelHeight;
                    capBytes = captured.PngBytes.Length;
                    captureOk = capW == sampleWidth && capH == sampleHeight && capBytes > 100;
                    if (!captureOk)
                    {
                        errors.Add("Screen capture returned unexpected dimensions or empty payload.");
                    }

                    // 4. OLE DragDrop DataObject verification (single + multi-file)
                    var savedPath = storage.SavePng("verify-sample", captured.PngBytes);
                    var savedPath2 = storage.SavePng("verify-sample-2", captured.PngBytes);
                    var dataObj = WindowsOleDragDropHelper.CreateImageDataObject(savedPath);
                    var multiObj = WindowsOleDragDropHelper.CreateMultiImageDataObject(new[] { savedPath, savedPath2 });
                    var droppedFiles = multiObj.GetData(DataFormats.FileDrop) as string[];
                    oleDragOk = dataObj.GetDataPresent(DataFormats.FileDrop)
                                && dataObj.GetDataPresent("PNG")
                                && dataObj.GetDataPresent(DataFormats.Bitmap)
                                && droppedFiles is { Length: 2 };
                    if (!oleDragOk)
                    {
                        errors.Add("OLE DataObject missing expected single or multi-file formats.");
                    }
                }
                catch (Exception ex)
                {
                    errors.Add($"Screen capture / OLE verification failed: {ex.Message}");
                }
            }

            // 5. Non-activating overlay window style verification
            try
            {
                var probeWindow = new Window
                {
                    Width = 10,
                    Height = 10,
                    Left = -10000,
                    Top = -10000,
                    WindowStyle = WindowStyle.None,
                    AllowsTransparency = true,
                    Background = Brushes.Transparent,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    Topmost = true
                };
                var behavior = new NonActivatingWindowBehavior();
                var hwnd = behavior.Apply(probeWindow);
                nonActivatingOk = NonActivatingWindowBehavior.HasNonActivatingStyle(hwnd);
                probeWindow.Close();
                if (!nonActivatingOk)
                {
                    errors.Add("WS_EX_NOACTIVATE / WS_EX_TOOLWINDOW flags were not retained on HWND.");
                }
            }
            catch (Exception ex)
            {
                errors.Add($"Non-activating window verification failed: {ex.Message}");
            }

            // 5b. Adaptive custom tray icon & OpenHand/ClosedHand cursor creation verification
            try
            {
                var darkIcon = DrylineIconFactory.CreateTrayIconHandle(32, forceLightTaskbar: false);
                var lightIcon = DrylineIconFactory.CreateTrayIconHandle(32, forceLightTaskbar: true);
                customTrayIconOk = darkIcon != nint.Zero && lightIcon != nint.Zero;
                DrylineIconFactory.DestroyIconHandle(darkIcon);
                DrylineIconFactory.DestroyIconHandle(lightIcon);
                if (!customTrayIconOk)
                {
                    errors.Add("Custom vector tray icon creation returned zero HICON.");
                }

                handCursorsOk = DrylineCursors.VerifyCursorsCanBeCreated();
                handCursorSize = DrylineCursors.CursorPixelSize;
                if (!handCursorsOk)
                {
                    errors.Add("Custom OpenHand/ClosedHand cursors failed to initialize.");
                }
            }
            catch (Exception ex)
            {
                errors.Add($"Custom tray icon / cursor verification failed: {ex.Message}");
            }

            // 6. Local offline OCR verification using synthetic crisp Chinese + English image
            try
            {
                ocrLangs = ocrService.GetAvailableLanguages();
                var syntheticPng = RenderSyntheticOcrSamplePng("截图工具 2026 OCR Test");
                ocrResult = await ocrService.RecognizePngAsync(syntheticPng);
                var matchedExpected = ocrResult.Succeeded
                                      && ocrResult.Text.Contains("2026", StringComparison.OrdinalIgnoreCase)
                                      && ocrResult.Text.Contains("OCR", StringComparison.OrdinalIgnoreCase)
                                      && (!ocrResult.LanguageTag.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                                          || ocrResult.Text.Contains("截图工具", StringComparison.Ordinal));
                if (!matchedExpected)
                {
                    errors.Add($"OCR verification did not recognize expected text. Succeeded={ocrResult.Succeeded}, Text='{ocrResult.Text}', Err='{ocrResult.ErrorMessage}'");
                }
            }
            catch (Exception ex)
            {
                errors.Add($"OCR verification threw: {ex.Message}");
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch
            {
                // Ignore temp cleanup failure.
            }
        }

        var allPassed = errors.Count == 0
                        && monitors.Count > 0
                        && fullscreenOk
                        && captureOk
                        && nonActivatingOk
                        && oleDragOk
                        && customTrayIconOk
                        && handCursorsOk
                        && ocrResult.Succeeded;

        var report = new PlatformVerificationReport(
            DateTimeOffset.UtcNow,
            allPassed,
            monitors.Count,
            monitors,
            fullscreenOk,
            fullscreenDiag,
            captureOk,
            capW,
            capH,
            capBytes,
            nonActivatingOk,
            oleDragOk,
            customTrayIconOk,
            handCursorsOk,
            handCursorSize,
            ocrLangs,
            ocrResult.Succeeded,
            ocrResult.LanguageTag,
            ocrResult.ElapsedMs,
            ocrResult.Text,
            errors.Count > 0 ? string.Join(" | ", errors) : null);

        var dir = Path.GetDirectoryName(reportPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(reportPath, json);

        logger.Info("VerifyPlatform", $"Completed. AllPassed={allPassed}, Report={reportPath}");
        return allPassed ? 0 : 1;
    }

    private static byte[] RenderSyntheticOcrSamplePng(string text)
    {
        const int width = 720;
        const int height = 160;

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            var formatted = new FormattedText(
                text,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
                44,
                Brushes.Black,
                1.0);
            dc.DrawText(formatted, new Point(40, 48));
        }

        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }
}
