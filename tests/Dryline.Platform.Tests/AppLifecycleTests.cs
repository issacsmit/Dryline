using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Dryline.App.Views;
using Dryline.Core.Models;
using Dryline.Platform.Clipboard;
using Dryline.Platform.DragDrop;
using Dryline.Platform.Logging;
using Dryline.Platform.Storage;
using Dryline.ViewModel;
using Xunit;
using DrylineApplication = Dryline.App.App;

namespace Dryline.Platform.Tests;

public sealed partial class AppLifecycleTests
{
    [Theory]
    [InlineData("startup")]
    [InlineData("blocked-logs")]
    [InlineData("missing-drag")]
    [InlineData("damaged-drag")]
    [InlineData("locked-drag")]
    public async Task AppCanStartHandleExpectedFailuresAndExitNormally(string scenario)
    {
        using var data = new ProbeData();
        if (scenario == "blocked-logs")
        {
            File.WriteAllText(Path.Combine(data.Root, "logs"), "a file is blocking the directory");
        }

        using var lockedImage = scenario == "locked-drag"
            ? File.Open(data.ImagePath, FileMode.Open, FileAccess.Read, FileShare.None)
            : null;
        var result = await RunProbeAsync(scenario, data.Root);

        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.Contains("ready:1:321", result.Output);
        Assert.Contains("completed", result.Output);
        if (scenario is "missing-drag" or "damaged-drag" or "locked-drag")
        {
            Assert.Contains("drag returned:1", result.Output);
        }
        if (scenario == "blocked-logs")
        {
            Assert.Equal("a file is blocking the directory", File.ReadAllText(Path.Combine(data.Root, "logs")));
        }
    }

    [Fact]
    public async Task MixedDragOnlyMarksSkippedCardsAndClearsTheHintOnRetry()
    {
        using var data = new ProbeData(2);
        var result = await RunProbeAsync("partial-drag", data.Root);
        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.Contains("completed", result.Output);
        Assert.Equal(data.IndexBeforeStartup, File.ReadAllText(Path.Combine(data.Root, "index.json")));
    }

    [Fact]
    public async Task DragPayloadIncludesAvailableFilesAndBitmapFormatsForASingleImage()
    {
        using var data = new ProbeData();
        var result = await RunProbeAsync("drag-payload", data.Root);

        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.Contains("drag formats verified", result.Output);
    }

    [Theory]
    [InlineData(DragDropEffects.Move, 1, 1, 0)] // An accepting target can report Move without taking the file.
    [InlineData(DragDropEffects.None, 1, 1, 0)]
    [InlineData(DragDropEffects.Copy, 1, 1, 0)]
    [InlineData(DragDropEffects.Move, 1, 1, 1)]
    [InlineData(DragDropEffects.Copy, 2, 2, 0)]
    [InlineData(DragDropEffects.Move, 2, 2, 2)]
    [InlineData(DragDropEffects.Move, 2, 2, 1)]
    [InlineData(DragDropEffects.None, 2, 2, 2)] // The Shell can complete a move without returning Move.
    [InlineData(DragDropEffects.Move, 2, 1, 2)] // A selected path omitted from the payload is not part of the drop.
    public async Task DragKeepsCardsUnlessTheirOfferedFileLeavesTheSource(
        DragDropEffects effect, int imageCount, int offeredCount, int movedCount)
    {
        using var data = new ProbeData(imageCount);
        var result = await RunProbeAsync($"drop:{effect}:{offeredCount}:{movedCount}", data.Root);

        Assert.True(result.ExitCode == 0, result.ToString());
        var original = JsonSerializer.Deserialize<DrylineItem[]>(data.IndexBeforeStartup)!;
        var remaining = original.Skip(Math.Min(offeredCount, movedCount)).Select(item => item.Id).ToArray();
        Assert.Contains($"cards:{string.Join(',', remaining)}{Environment.NewLine}", result.Output);
        var persisted = JsonSerializer.Deserialize<DrylineItem[]>(File.ReadAllText(Path.Combine(data.Root, "index.json")))!;
        Assert.Equal(remaining, persisted.Select(item => item.Id));

        var destination = Path.Combine(data.Root, "drop-target");
        for (var index = 0; index < original.Length; index++)
        {
            var path = original[index].FilePath;
            Assert.Equal(index >= movedCount, File.Exists(path));
            Assert.Equal(index < movedCount || (effect == DragDropEffects.Copy && index < offeredCount),
                File.Exists(Path.Combine(destination, Path.GetFileName(path))));
        }
    }

    [Fact]
    public async Task UnexpectedDispatcherFailureExitsWithAnErrorAndAllowsRestart()
    {
        using var data = new ProbeData();
        var failure = await RunProbeAsync("unexpected-ui", data.Root);

        Assert.True(failure.ExitCode == 1, failure.ToString());
        Assert.Contains("ready:1:321", failure.Output);
        Assert.DoesNotContain("completed", failure.Output);
        var log = File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(data.Root, "logs"), "*.log")));
        Assert.Contains("probe dispatcher failure", log);
        Assert.Contains("Exiting Dryline with code 1", log);

        var restart = await RunProbeAsync("startup", data.Root);
        Assert.True(restart.ExitCode == 0, restart.ToString());
        Assert.Contains("ready:1:321", restart.Output);
    }

    [Fact]
    public async Task ForcedTerminationPreservesImagesAndSettingsOnRestart()
    {
        using var data = new ProbeData();
        using var process = StartProbe("hold", data.Root);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            Assert.Equal("ready:1:321", await process.StandardOutput.ReadLineAsync(timeout.Token));
            process.Kill();
            await process.WaitForExitAsync(timeout.Token);
            Assert.NotEqual(0, process.ExitCode);
        }
        finally
        {
            await KillIfRunningAsync(process);
        }

        var restart = await RunProbeAsync("startup", data.Root);
        Assert.True(restart.ExitCode == 0, restart.ToString());
        Assert.Contains("ready:1:321", restart.Output);
        Assert.Equal(data.SettingsBeforeStartup, File.ReadAllText(Path.Combine(data.Root, "settings.json")));
        Assert.Equal(data.IndexBeforeStartup, File.ReadAllText(Path.Combine(data.Root, "index.json")));
        Assert.Equal(data.ImageHash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(data.ImagePath))));
    }

    [Fact]
    public async Task TerminatingAnActiveSettingsWriterLeavesACompleteRevisionOnRestart()
    {
        using var data = new ProbeData();
        using var process = StartProbe("writing", data.Root);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            Assert.Equal("ready:1:321", await process.StandardOutput.ReadLineAsync(timeout.Token));
            Assert.Equal("controls:1", await process.StandardOutput.ReadLineAsync(timeout.Token));
            Assert.Equal("writing", await process.StandardOutput.ReadLineAsync(timeout.Token));
            process.Kill();
            await process.WaitForExitAsync(timeout.Token);
            Assert.NotEqual(0, process.ExitCode);
        }
        finally
        {
            await KillIfRunningAsync(process);
        }

        var path = Path.Combine(data.Root, "settings.json");
        var saved = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path));
        Assert.NotNull(saved);
        Assert.Contains(saved, new[] { AppLifecycleProbe.Revision(0), AppLifecycleProbe.Revision(1) });
        var restart = await RunProbeAsync("startup", data.Root);
        Assert.True(restart.ExitCode == 0, restart.ToString());
        Assert.Contains($"ready:1:{saved.DwellDelayMs}", restart.Output);
        Assert.Equal(data.ImageHash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(data.ImagePath))));
        Assert.Equal(data.IndexBeforeStartup, File.ReadAllText(Path.Combine(data.Root, "index.json")));
    }

    private static async Task<ProbeResult> RunProbeAsync(string scenario, string root)
    {
        using var process = StartProbe(scenario, root);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            var logDirectory = Path.Combine(root, "logs");
            var log = process.ExitCode != 0 && Directory.Exists(logDirectory)
                ? string.Join(Environment.NewLine, Directory.GetFiles(logDirectory, "*.log").Select(File.ReadAllText))
                : string.Empty;
            return new ProbeResult(process.ExitCode, await output, await error, log);
        }
        finally
        {
            await KillIfRunningAsync(process);
        }
    }

    private static Process StartProbe(string scenario, string root)
    {
        var launch = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        launch.ArgumentList.Add(typeof(AppLifecycleTests).Assembly.Location);
        launch.ArgumentList.Add(scenario);
        launch.ArgumentList.Add(root);
        return Process.Start(launch)!;
    }

    private static async Task KillIfRunningAsync(Process process)
    {
        if (!process.HasExited)
        {
            process.Kill();
            await process.WaitForExitAsync();
        }
    }

    private sealed record ProbeResult(int ExitCode, string Output, string Error, string Log);

    private sealed class ProbeData : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("dryline-lifecycle-");

        public ProbeData(int imageCount = 1)
        {
            var images = Directory.CreateDirectory(Path.Combine(Root, "items"));
            var entries = new List<DrylineItem>(imageCount);
            for (var index = 0; index < imageCount; index++)
            {
                var id = $"probe{index}";
                var path = Path.Combine(images.FullName, $"Dryline_20261211_103000_{id}.png");
                var encoder = new PngBitmapEncoder();
                var pixels = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Gray8, null, new[] { (byte)(127 + index) }, 1);
                encoder.Frames.Add(BitmapFrame.Create(pixels));
                using var stream = new MemoryStream();
                encoder.Save(stream);
                var png = stream.ToArray();
                File.WriteAllBytes(path, png);
                entries.Add(new DrylineItem(id, path, Convert.ToHexString(SHA256.HashData(png)), 1, 1,
                    DateTimeOffset.UtcNow, CaptureSource.FileDrop, OcrCompleted: true));
            }
            ImagePath = entries[0].FilePath;
            ImageHash = entries[0].ContentHash;
            IndexBeforeStartup = JsonSerializer.Serialize(entries);
            SettingsBeforeStartup = JsonSerializer.Serialize(new AppSettings(DwellDelayMs: 321,
                SourcesConfigured: true, WatchClipboard: true, WatchScreenshotsFolder: true,
                ScreenshotsFolder: Path.Combine(Root, "screenshots"),
                SettingsVersion: AppSettings.CurrentSettingsVersion));
            File.WriteAllText(Path.Combine(Root, "index.json"), IndexBeforeStartup);
            File.WriteAllText(Path.Combine(Root, "settings.json"), SettingsBeforeStartup);
        }

        public string Root => _directory.FullName;
        public string ImagePath { get; }
        public string ImageHash { get; }
        public string IndexBeforeStartup { get; }
        public string SettingsBeforeStartup { get; }

        public void Dispose()
        {
            if (_directory.Exists) _directory.Delete(recursive: true);
        }
    }
}

internal static partial class AppLifecycleProbe
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length != 2)
        {
            return 2;
        }

        var root = args[1];
        var logger = new FileAppLogger(Path.Combine(root, "logs"));
        var clipboard = new SyntheticClipboard();
        using var service = new WindowsClipboardImageService(logger, clipboard);
        using var storage = new LocalItemStorage(Path.Combine(root, "items"), logger, paths =>
        {
            var recycled = Directory.CreateDirectory(Path.Combine(root, "recycled"));
            foreach (var path in paths) File.Move(path, Path.Combine(recycled.FullName, Path.GetFileName(path)));
        });
        var app = new DrylineApplication(root, service, storage);
        app.InitializeComponent();
        app.Startup += (_, _) => app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,
            new Action(() => ExerciseApp(app, args[0], root, service, clipboard)));
        return app.Run();
    }

    internal static AppSettings Revision(int i) => new(DwellDelayMs: 310 + i % 2,
        MaxUnpinnedItems: 30 + i % 2, SettingsVersion: AppSettings.CurrentSettingsVersion);

    private static void ExerciseApp(DrylineApplication app, string scenario, string root,
        WindowsClipboardImageService service, SyntheticClipboard clipboard)
    {
        var window = app.Windows.OfType<ClotheslineWindow>().Single();
        var viewModel = (ClotheslineViewModel)window.DataContext;
        Console.WriteLine($"ready:{viewModel.Items.Count}:{viewModel.Settings.DwellDelayMs}");
        if (scenario is "welcome" or "intake" or "region" or "verify" or "settings" or "preview" or "hold-card" or "batch-undo" or "uninstall")
        {
            ExerciseDesktopAsync(app, scenario, root, window, viewModel, service, clipboard);
            return;
        }
        var canvas = (Canvas)window.FindName("LineCanvas");
        Console.WriteLine($"controls:{canvas.Children.OfType<PeggedCardControl>().Count()}");
        if (scenario == "hold")
        {
            return;
        }

        if (scenario == "writing")
        {
            var store = new JsonSettingsStore(root);
            var time = Stopwatch.StartNew();
            for (var i = 0; time.Elapsed < TimeSpan.FromSeconds(15); i++)
            {
                Assert.True(store.TrySave(Revision(i)));
                if (i == 5) Console.WriteLine("writing");
            }
            throw new TimeoutException("The parent did not interrupt the write loop.");
        }

        if (scenario == "unexpected-ui")
        {
            throw new InvalidOperationException("probe dispatcher failure");
        }

        if (scenario is "missing-drag" or "damaged-drag" or "locked-drag")
        {
            var card = viewModel.Items.Single();
            if (scenario == "missing-drag")
            {
                File.Delete(card.FilePath);
            }
            else if (scenario == "damaged-drag")
            {
                File.WriteAllText(card.FilePath, "not an image");
            }
            window.OnCardDragRequested(new Border(), card);
            Assert.NotNull(canvas.Children.OfType<PeggedCardControl>().Single().ToolTip);
            Console.WriteLine($"drag returned:{viewModel.Items.Count}");
        }
        else if (scenario == "partial-drag")
        {
            var controls = canvas.Children.OfType<PeggedCardControl>().ToArray();
            foreach (var control in controls)
                viewModel.ToggleSelection(control.Item.Id, ctrlPressed: true, shiftPressed: false);
            var missing = controls[1].Item.FilePath;
            File.Move(missing, missing + ".held");
            static DragDropEffects Offer(DependencyObject _, IReadOnlyList<string> paths, out string[] offered)
            {
                var data = WindowsOleDragDropHelper.CreateMultiImageDataObject(paths);
                offered = (string[])data.GetData(DataFormats.FileDrop)!;
                return DragDropEffects.Copy;
            }
            window.OnCardDragRequested(controls[0], controls[0].Item, Offer);
            Assert.Null(controls[0].ToolTip);
            Assert.NotNull(controls[1].ToolTip);
            File.Move(missing + ".held", missing);
            window.OnCardDragRequested(controls[0], controls[0].Item, Offer);
            Assert.All(controls, control => Assert.Null(control.ToolTip));
            Assert.Equal(2, viewModel.Items.Count);
        }
        else if (scenario == "drag-payload")
        {
            var image = viewModel.Items.Single().FilePath;
            var missing = Path.Combine(Path.GetDirectoryName(image)!, "missing.png");
            var payload = WindowsOleDragDropHelper.CreateMultiImageDataObject([missing, image]);
            if (payload.GetData(DataFormats.FileDrop) is not string[] { Length: 1 } files ||
                files[0] != image || !payload.GetDataPresent("PNG") || !payload.GetDataPresent(DataFormats.Bitmap))
            {
                throw new InvalidOperationException("The drag payload did not contain the available image and bitmap formats.");
            }
            Console.WriteLine("drag formats verified");
        }
        else if (scenario.StartsWith("drop:", StringComparison.Ordinal))
        {
            var parameters = scenario.Split(':');
            var effect = Enum.Parse<DragDropEffects>(parameters[1]);
            var offeredCount = int.Parse(parameters[2], System.Globalization.CultureInfo.InvariantCulture);
            var movedCount = int.Parse(parameters[3], System.Globalization.CultureInfo.InvariantCulture);
            foreach (var selected in viewModel.Items)
            {
                viewModel.ToggleSelection(selected.Id, ctrlPressed: true, shiftPressed: false);
            }

            var destination = Directory.CreateDirectory(Path.Combine(root, "drop-target")).FullName;
            var card = viewModel.Items[0];
            window.OnCardDragRequested(new Border(), card, (DependencyObject _, IReadOnlyList<string> paths, out string[] offered) =>
            {
                offered = paths.Take(offeredCount).ToArray();
                if (effect == DragDropEffects.Copy)
                {
                    foreach (var path in offered)
                    {
                        File.Copy(path, Path.Combine(destination, Path.GetFileName(path)));
                    }
                }
                foreach (var path in paths.Take(movedCount))
                {
                    File.Move(path, Path.Combine(destination, Path.GetFileName(path)));
                }
                return effect;
            });
            Console.WriteLine($"cards:{string.Join(',', viewModel.Items.Select(remaining => remaining.Id))}");
        }

        Console.WriteLine("completed");
        app.Shutdown();
    }
}
