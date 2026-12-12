using System;
using System.IO;
using Dryline.Core.Models;

namespace Dryline.Platform.Robustness.Tests;

internal sealed class TempDir : IDisposable
{
    public string Path { get; }

    public TempDir()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "dryline-robustness-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(Path);
    }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public string Write(string name, string content)
    {
        var path = File(name);
        System.IO.File.WriteAllText(path, content);
        return path;
    }

    public string WriteBytes(string name, byte[] bytes)
    {
        var path = File(name);
        System.IO.File.WriteAllBytes(path, bytes);
        return path;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
        catch
        {
            // 测试清理失败不应影响结果。
        }
    }
}

internal static class ManifestJson
{
    public static string Item(string id, string filePath, string hash = "H1", bool pinned = false) =>
        $$"""
        {
          "Id": "{{id}}",
          "FilePath": "{{filePath.Replace("\\", "\\\\")}}",
          "ContentHash": "{{hash}}",
          "PixelWidth": 640,
          "PixelHeight": 480,
          "CreatedAtUtc": "2026-12-11T00:00:00+00:00",
          "Source": 1,
          "IsPinned": {{(pinned ? "true" : "false")}},
          "OcrText": null,
          "OcrCompleted": false
        }
        """;

    public static DrylineItem Model(string id, string filePath, string hash = "H1") =>
        new(id, filePath, hash, 640, 480, DateTimeOffset.UtcNow, CaptureSource.Clipboard);
}
