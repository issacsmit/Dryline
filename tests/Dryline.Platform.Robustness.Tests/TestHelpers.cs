using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Dryline.Core.Abstractions;

namespace Dryline.Platform.Robustness.Tests;

internal sealed class CollectingLogger : IAppLogger
{
    public List<string> Infos { get; } = [];
    public List<string> Warns { get; } = [];
    public List<string> Errors { get; } = [];

    public string LogFilePath { get; } = "(in-memory test logger)";

    public void Info(string category, string message)
    {
        lock (Infos) Infos.Add($"[{category}] {message}");
    }

    public void Warn(string category, string message)
    {
        lock (Warns) Warns.Add($"[{category}] {message}");
    }

    public void Error(string category, string message, Exception? exception = null)
    {
        lock (Errors) Errors.Add($"[{category}] {message}{(exception is null ? string.Empty : " :: " + exception.Message)}");
    }
}

internal static class StaRunner
{
    /// <summary>
    /// 在专用 STA 线程上执行 WPF / OLE 相关操作，并把异常原样带回调用线程。
    /// </summary>
    public static void Run(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join();

        if (captured is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        }
    }

    public static T Run<T>(Func<T> func)
    {
        var result = default(T)!;
        Action body = () => result = func();
        Run(body);
        return result;
    }
}

internal static class TestImages
{
    /// <summary>生成一张白底黑字的 PNG，用于 OCR / 解码类测试。</summary>
    public static byte[] CreatePng(int width, int height, string text = "DRYLINE")
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            var fontSize = Math.Max(12.0, height / 8.0);
            var formatted = new FormattedText(
                text,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface("Arial"),
                fontSize,
                Brushes.Black,
                1.0);
            dc.DrawText(formatted, new Point(width / 10.0, height / 3.0));
        }

        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    /// <summary>生成一张 JPEG（用于验证"非 PNG 字节被冒充为 PNG 格式"）。</summary>
    public static byte[] CreateJpeg(int width, int height)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.CornflowerBlue, null, new Rect(0, 0, width, height));
        }

        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();

        var encoder = new JpegBitmapEncoder { QualityLevel = 90 };
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    public static bool HasPngSignature(byte[] bytes) =>
        bytes.Length >= 8 &&
        bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;
}
