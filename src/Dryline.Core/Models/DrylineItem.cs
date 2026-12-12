using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dryline.Core.Models;

public enum CaptureSource
{
    RegionCapture,
    Clipboard,
    ScreenshotFolder,
    FileDrop
}

public sealed record DrylineItem(
    string Id,
    string FilePath,
    string ContentHash,
    int PixelWidth,
    int PixelHeight,
    DateTimeOffset CreatedAtUtc,
    CaptureSource Source,
    bool IsPinned = false,
    string? OcrText = null,
    bool OcrCompleted = false)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalFields { get; init; }
}
