using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Dryline.Core.Abstractions;
using Dryline.Core.Text;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;
using CoreOcrResult = Dryline.Core.Abstractions.OcrResult;

namespace Dryline.Platform.Ocr;

public sealed class WindowsMediaOcrService : IOcrService
{
    private readonly IAppLogger _logger;

    public WindowsMediaOcrService(IAppLogger logger)
    {
        _logger = logger;
    }

    public IReadOnlyList<string> GetAvailableLanguages()
    {
        try
        {
            return OcrEngine.AvailableRecognizerLanguages
                .Select(l => l.LanguageTag)
                .ToArray();
        }
        catch (Exception ex)
        {
            _logger.Warn("OCR", $"Unable to enumerate OCR languages: {ex.Message}");
            return Array.Empty<string>();
        }
    }

    public async Task<CoreOcrResult> RecognizePngAsync(byte[] pngBytes, CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var engine = SelectEngine();
            if (engine is null)
            {
                return new CoreOcrResult(false, string.Empty, string.Empty, sw.ElapsedMilliseconds, "No Windows OCR language pack installed.");
            }

            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(pngBytes.AsBuffer()).AsTask(cancellationToken);
            stream.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellationToken);
            var transform = new BitmapTransform();
            var longestSide = Math.Max(decoder.PixelWidth, decoder.PixelHeight);
            var limit = OcrEngine.MaxImageDimension;
            if (longestSide > limit)
            {
                // Scale while decoding so the OCR copy need never exceed the engine's limit.
                var scale = (double)limit / longestSide;
                transform.ScaledWidth = Math.Max(1u, (uint)Math.Round(decoder.PixelWidth * scale));
                transform.ScaledHeight = Math.Max(1u, (uint)Math.Round(decoder.PixelHeight * scale));
            }
            using var softwareBitmap = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.ColorManageToSRgb).AsTask(cancellationToken);

            var ocrResult = await engine.RecognizeAsync(softwareBitmap).AsTask(cancellationToken);
            var text = string.Join(
                Environment.NewLine,
                ocrResult.Lines
                    .Select(line => OcrTextNormalizer.Normalize(line.Text))
                    .Where(t => t.Length > 0));

            sw.Stop();
            return new CoreOcrResult(true, text, engine.RecognizerLanguage.LanguageTag, sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.Error("OCR", "Windows.Media.Ocr recognition failed.", ex);
            return new CoreOcrResult(false, string.Empty, string.Empty, sw.ElapsedMilliseconds, ex.Message);
        }
    }

    private static OcrEngine? SelectEngine()
    {
        var available = OcrEngine.AvailableRecognizerLanguages;
        if (available.Count == 0)
        {
            return null;
        }

        // Respect the user's Windows profile language order first (e.g., zh-Hans-CN on Chinese Windows,
        // en-US on English Windows, ja on Japanese Windows).
        var profileEngine = OcrEngine.TryCreateFromUserProfileLanguages();
        if (profileEngine is not null)
        {
            return profileEngine;
        }

        var zhLang = available.FirstOrDefault(l =>
            l.LanguageTag.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase) ||
            l.LanguageTag.Equals("zh-CN", StringComparison.OrdinalIgnoreCase));
        if (zhLang is not null)
        {
            var zhEngine = OcrEngine.TryCreateFromLanguage(zhLang);
            if (zhEngine is not null)
            {
                return zhEngine;
            }
        }

        var enLang = available.FirstOrDefault(l => l.LanguageTag.StartsWith("en", StringComparison.OrdinalIgnoreCase));
        if (enLang is not null)
        {
            return OcrEngine.TryCreateFromLanguage(enLang);
        }

        return OcrEngine.TryCreateFromLanguage(new Language(available[0].LanguageTag));
    }
}
