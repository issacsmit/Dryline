using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Media.Imaging;
using Dryline.Core.Abstractions;
using Dryline.Core.Models;

namespace Dryline.Platform.Storage;

public sealed class JsonSettingsStore : ISettingsStore
{
    private readonly string _settingsPath;
    private readonly IAppLogger? _logger;
    private static readonly object SettingsLock = new();
    private bool _primaryReadFailed;
    public bool HasReliableCapacity { get; private set; }

    public JsonSettingsStore(string? rootDir = null, IAppLogger? logger = null)
    {
        _settingsPath = JsonStoreFile.GetPath(rootDir, "settings.json");
        _logger = logger;
    }

    public AppSettings Load()
    {
        lock (SettingsLock)
        {
            var original = Read(_settingsPath, out _primaryReadFailed);
            var current = Parse(original);
            HasReliableCapacity = false;
            if (current is not null)
            {
                var settings = ReadFields(current, new AppSettings(), out var damaged);
                if (!damaged)
                {
                    HasReliableCapacity = current.ContainsKey(nameof(AppSettings.MaxUnpinnedItems)) &&
                        settings.MaxUnpinnedItems is AppSettings.UnlimitedUnpinnedItems or >= 6 and <= 60 &&
                        settings.SettingsVersion <= AppSettings.CurrentSettingsVersion;
                    JsonStoreFile.EnsureBackup(_settingsPath, original!, _logger);
                    if (settings.SettingsVersion == AppSettings.CurrentSettingsVersion &&
                        current.ContainsKey(nameof(AppSettings.IntakePaused)))
                        return settings;
                    return WithoutConsent(settings);
                }
            }

            var backup = Parse(Read(_settingsPath + ".bak", out _));
            var fallback = backup is null ? new AppSettings() : ReadFields(backup, new AppSettings(), out _);
            // An older backup might precede a pause or revocation.
            return WithoutConsent(current is null ? fallback : ReadFields(current, fallback, out _));
        }
    }

    private static AppSettings WithoutConsent(AppSettings settings) => settings with
    {
        SourcesConfigured = false, WatchScreenshotsFolder = false, WatchClipboard = false,
        IntakePaused = false, ScreenshotsFolder = null
    };

    public void Save(AppSettings settings) => TrySave(settings);

    public bool TrySave(AppSettings settings)
    {
        lock (SettingsLock)
        {
            if (_primaryReadFailed)
            {
                _logger?.Warn("Storage", "Settings changes were not saved because the existing file could not be loaded.");
                return false;
            }

            try
            {
                // A read failure must not replace preferences with values derived from defaults.
                var original = JsonStoreFile.Read(_settingsPath);
                var current = Parse(original);
                var damaged = true;
                var previous = current is null ? new AppSettings() : ReadFields(current, new AppSettings(), out damaged);
                var backupPath = original is null ? null : JsonStoreFile.BackupPath(
                    _settingsPath, complete: !damaged);
                var contents = current ?? new JsonObject();
                var savedVersion = previous.SettingsVersion;
                if (damaged && Parse(Read(_settingsPath + ".bak", out _)) is { } backup)
                {
                    savedVersion = Math.Max(savedVersion, ReadFields(backup, new AppSettings(), out _).SettingsVersion);
                    foreach (var (name, value) in backup)
                    {
                        if (!contents.ContainsKey(name))
                        {
                            contents.Add(name, value?.DeepClone());
                        }
                    }
                }

                var version = Math.Max(settings.SettingsVersion, savedVersion);
                var updates = JsonSerializer.SerializeToNode(settings with { SettingsVersion = version })!.AsObject();
                foreach (var (name, value) in updates)
                {
                    if (contents[name] is JsonObject oldObject && value is JsonObject newObject)
                    {
                        foreach (var (property, updatedValue) in newObject)
                        {
                            oldObject[property] = updatedValue?.DeepClone();
                        }
                    }
                    else
                    {
                        contents[name] = value?.DeepClone();
                    }
                }

                var json = contents.ToJsonString(JsonStoreFile.Options);
                if (json != original)
                {
                    JsonStoreFile.Write(_settingsPath, json, backupPath);
                }
                JsonStoreFile.EnsureBackup(_settingsPath, json, _logger);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                _logger?.Warn("Storage", $"Could not save settings: {ex.Message}");
                return false;
            }
        }
    }

    private string? Read(string path, out bool readFailed)
    {
        readFailed = false;
        try
        {
            return JsonStoreFile.Read(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            readFailed = true;
            _logger?.Warn("Storage", $"Could not read {Path.GetFileName(path)}: {ex.Message}");
            return null;
        }
    }

    private static JsonObject? Parse(string? json)
    {
        try
        {
            if (json is null)
            {
                return null;
            }

            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var result = new JsonObject();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                result[property.Name] = JsonNode.Parse(property.Value.GetRawText());
            }
            return result;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static AppSettings ReadFields(JsonObject source, AppSettings fallback, out bool damaged)
    {
        var invalidField = false;
        var settings = new AppSettings(
            TriggerMode: ReadField(nameof(AppSettings.TriggerMode), fallback.TriggerMode),
            DwellDelayMs: ReadField(nameof(AppSettings.DwellDelayMs), fallback.DwellDelayMs),
            EdgePushThresholdUnits: ReadField(nameof(AppSettings.EdgePushThresholdUnits), fallback.EdgePushThresholdUnits),
            MaxUnpinnedItems: ReadField(nameof(AppSettings.MaxUnpinnedItems), fallback.MaxUnpinnedItems),
            AutoCopyAfterCapture: ReadField(nameof(AppSettings.AutoCopyAfterCapture), fallback.AutoCopyAfterCapture),
            WatchScreenshotsFolder: ReadField(nameof(AppSettings.WatchScreenshotsFolder), fallback.WatchScreenshotsFolder),
            SourcesConfigured: ReadField(nameof(AppSettings.SourcesConfigured), fallback.SourcesConfigured),
            WatchClipboard: ReadField(nameof(AppSettings.WatchClipboard), fallback.WatchClipboard),
            ScreenshotsFolder: ReadField(nameof(AppSettings.ScreenshotsFolder), fallback.ScreenshotsFolder),
            IntakePaused: ReadField(nameof(AppSettings.IntakePaused), fallback.IntakePaused),
            RevealOnCapture: ReadField(nameof(AppSettings.RevealOnCapture), fallback.RevealOnCapture),
            LaunchAtStartup: ReadField(nameof(AppSettings.LaunchAtStartup), fallback.LaunchAtStartup),
            CaptureHotKey: ReadField(nameof(AppSettings.CaptureHotKey), fallback.CaptureHotKey),
            ToggleLineHotKey: ReadField(nameof(AppSettings.ToggleLineHotKey), fallback.ToggleLineHotKey),
            SearchHotKey: ReadField(nameof(AppSettings.SearchHotKey), fallback.SearchHotKey),
            SettingsVersion: ReadField(nameof(AppSettings.SettingsVersion), fallback.SettingsVersion),
            ThemeMode: ReadField(nameof(AppSettings.ThemeMode), fallback.ThemeMode),
            LanguageMode: ReadField(nameof(AppSettings.LanguageMode), fallback.LanguageMode));
        damaged = invalidField;
        return settings;

        T ReadField<T>(string name, T defaultValue)
        {
            if (!source.TryGetPropertyValue(name, out var value))
            {
                return defaultValue;
            }

            try
            {
                return value.Deserialize<T>()!;
            }
            catch (JsonException)
            {
                invalidField = true;
                return defaultValue;
            }
        }
    }
}

public sealed class JsonManifestStore : IManifestStore
{
    private readonly string _manifestPath;
    private readonly string _itemsDirectory;
    private readonly IAppLogger? _logger;
    private readonly object _writeLock = new();
    private bool _loadFailed;
    public bool CanTrimOnLoad { get; private set; }

    public JsonManifestStore(string? rootDir = null, IAppLogger? logger = null)
    {
        _manifestPath = JsonStoreFile.GetPath(rootDir, "index.json");
        _itemsDirectory = Path.Combine(Path.GetDirectoryName(_manifestPath)!, "items");
        _logger = logger;
    }

    public IReadOnlyList<DrylineItem> LoadItems()
    {
        lock (_writeLock)
        {
            CanTrimOnLoad = false;
            _loadFailed = false;
            try
            {
                var original = JsonStoreFile.Read(_manifestPath);
                var (items, complete) = Parse(original);
                var missing = items.RemoveAll(item => !File.Exists(item.FilePath));
                if (complete)
                {
                    CanTrimOnLoad = missing == 0;
                    JsonStoreFile.EnsureBackup(_manifestPath, original!, _logger);
                    return items;
                }

                var (backup, _) = Parse(ReadBackup());
                var paths = items.Select(item => item.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var ids = items.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
                foreach (var item in backup)
                {
                    if (File.Exists(item.FilePath) && !paths.Contains(item.FilePath) && ids.Add(item.Id))
                    {
                        paths.Add(item.FilePath);
                        items.Add(item);
                    }
                }

                RecoverImages(items, paths, ids);
                if (items.Count == 0)
                {
                    return items;
                }

                var recovered = items.OrderBy(item => !item.IsPinned)
                    .ThenBy(item => item.IsPinned ? DateTimeOffset.MinValue : item.CreatedAtUtc).ToArray();
                TrySave(recovered, original is null ? null : JsonStoreFile.BackupPath(_manifestPath, complete: false));
                return recovered;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _loadFailed = true;
                _logger?.Warn("Storage", $"Could not load screenshot history: {ex.Message}");
                return Array.Empty<DrylineItem>();
            }
        }
    }

    private string? ReadBackup()
    {
        try
        {
            return JsonStoreFile.Read(_manifestPath + ".bak");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.Warn("Storage", $"Could not read the screenshot history backup: {ex.Message}");
            return null;
        }
    }

    public void SaveItems(IReadOnlyList<DrylineItem> items) => TrySaveItems(items);

    public bool TrySaveItems(IReadOnlyList<DrylineItem> items)
    {
        lock (_writeLock)
        {
            if (_loadFailed)
            {
                _logger?.Warn("Storage", "History was not overwritten after a failed read.");
                return false;
            }

            try
            {
                var original = JsonStoreFile.Read(_manifestPath);
                var previous = Parse(original);
                var backupPath = original is null ? null : JsonStoreFile.BackupPath(_manifestPath, previous.Complete);
                if (previous.Complete)
                {
                    var paths = items.Select(i => i.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    if (previous.Items.Any(i => !paths.Contains(i.FilePath)))
                    {
                        // File.Replace normally backs up the entire old index, including the
                        // OCR of the card just removed. Commit a filtered backup first.
                        var retained = previous.Items.Where(i => paths.Contains(i.FilePath));
                        JsonStoreFile.Write(_manifestPath + ".bak",
                            JsonSerializer.Serialize(retained, JsonStoreFile.Options), null, overwrite: true);
                        return TrySave(items, null, overwrite: true);
                    }
                }
                return TrySave(items, backupPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger?.Warn("Storage", $"Could not read the existing screenshot history before saving: {ex.Message}");
                return false;
            }
        }
    }

    public bool TryClearAll()
    {
        lock (_writeLock)
        {
            var cleared = true;
            try
            {
                var directory = Path.GetDirectoryName(_manifestPath);
                if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
                {
                    foreach (var corrupt in Directory.EnumerateFiles(directory, $"{Path.GetFileName(_manifestPath)}.corrupt-*"))
                    {
                        try
                        {
                            if (!File.GetAttributes(corrupt).HasFlag(FileAttributes.ReparsePoint))
                            {
                                File.Delete(corrupt);
                            }
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            cleared = false;
                            _logger?.Warn("Storage", $"Could not remove corrupt index backup {Path.GetFileName(corrupt)}: {ex.Message}");
                        }
                    }
                }

                JsonStoreFile.Write(_manifestPath + ".bak", "[]", backupPath: null, overwrite: true);
                JsonStoreFile.Write(_manifestPath, "[]", backupPath: null, overwrite: true);
                _loadFailed = false;
                CanTrimOnLoad = true;
                return cleared;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger?.Warn("Storage", $"Could not clear screenshot history index: {ex.Message}");
                return false;
            }
        }
    }

    private bool TrySave(IReadOnlyList<DrylineItem> items, string? backupPath, bool overwrite = false)
    {
        try
        {
            var json = JsonSerializer.Serialize(items, JsonStoreFile.Options);
            JsonStoreFile.Write(_manifestPath, json, backupPath, overwrite);
            JsonStoreFile.EnsureBackup(_manifestPath, json, _logger);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.Warn("Storage", $"Could not save screenshot history: {ex.Message}");
            return false;
        }
    }

    private static (List<DrylineItem> Items, bool Complete) Parse(string? json)
    {
        var items = new List<DrylineItem>();
        if (json is null)
        {
            return (items, false);
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return (items, false);
            }

            var complete = true;
            foreach (var entry in document.RootElement.EnumerateArray())
            {
                try
                {
                    var item = entry.Deserialize<DrylineItem>();
                    if (item is not null && !string.IsNullOrWhiteSpace(item.Id) &&
                        !string.IsNullOrWhiteSpace(item.FilePath) && !string.IsNullOrWhiteSpace(item.ContentHash))
                    {
                        items.Add(item);
                        continue;
                    }
                }
                catch (JsonException)
                {
                    // Other entries and the image files can still be recovered.
                }
                complete = false;
            }
            return (items, complete);
        }
        catch (JsonException)
        {
            return (items, false);
        }
    }

    private void RecoverImages(List<DrylineItem> items, HashSet<string> paths, HashSet<string> ids)
    {
        if (!Directory.Exists(_itemsDirectory))
        {
            return;
        }

        var hashes = items.Select(item => item.ContentHash).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(_itemsDirectory, "Dryline_*.png").Order(StringComparer.OrdinalIgnoreCase))
        {
            var parts = Path.GetFileNameWithoutExtension(path).Split('_', 4);
            if (paths.Contains(path) || parts.Length != 4 || parts[0] != "Dryline" ||
                parts[3].Length is 0 or > 64 || !parts[3].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
                ids.Contains(parts[3]) ||
                !DateTimeOffset.TryParseExact($"{parts[1]}_{parts[2]}", "yyyyMMdd_HHmmss",
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var created))
            {
                continue;
            }

            try
            {
                using var stream = File.OpenRead(path);
                var frame = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                stream.Position = 0;
                var hash = Convert.ToHexString(SHA256.HashData(stream));
                if (hashes.Add(hash))
                {
                    ids.Add(parts[3]);
                    items.Add(new DrylineItem(parts[3], path, hash, frame.PixelWidth, frame.PixelHeight,
                        created.ToUniversalTime(), CaptureSource.FileDrop));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or FormatException)
            {
                _logger?.Warn("Storage", $"Could not recover {Path.GetFileName(path)}: {ex.Message}");
            }
        }
    }
}

internal static class JsonStoreFile
{
    public static JsonSerializerOptions Options { get; } = new() { WriteIndented = true };

    public static string GetPath(string? rootDir, string name)
    {
        var directory = rootDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Dryline");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, name);
    }

    public static string? Read(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    public static string BackupPath(string path, bool complete) =>
        complete ? path + ".bak" : $"{path}.corrupt-{Guid.NewGuid():N}";

    public static void EnsureBackup(string path, string contents, IAppLogger? logger)
    {
        var backup = path + ".bak";
        if (File.Exists(backup))
        {
            return;
        }

        try
        {
            Write(backup, contents, backupPath: null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.Warn("Storage", $"Could not create {Path.GetFileName(backup)}: {ex.Message}");
        }
    }

    public static void Write(string path, string contents, string? backupPath, bool overwrite = false)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(Encoding.UTF8.GetBytes(contents));
                file.Flush(flushToDisk: true);
            }
            if (backupPath is null)
            {
                File.Move(temp, path, overwrite);
            }
            else
            {
                File.Replace(temp, path, backupPath, ignoreMetadataErrors: true);
            }
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
