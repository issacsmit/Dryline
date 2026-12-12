using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Dryline.App;
using Dryline.App.Diagnostics;
using Dryline.App.Views;
using Dryline.Core.Abstractions;
using Dryline.Core.Models;
using Dryline.Platform.Capture;
using Dryline.Platform.Clipboard;
using Dryline.Platform.Interop;
using Dryline.Platform.Logging;
using Dryline.ViewModel;
using Xunit;
using DrylineApplication = Dryline.App.App;

namespace Dryline.Platform.Tests;

public sealed partial class AppLifecycleTests
{
    [Fact]
    public async Task FirstRunChoosesSourcesAndRepeatedPeeksRetract()
    {
        using var data = new ProbeData();
        var root = Directory.CreateDirectory(Path.Combine(data.Root, "first")).FullName;
        var result = await RunProbeAsync("welcome", root);
        Assert.True(result.ExitCode == 0, result.ToString());
        if (Environment.GetEnvironmentVariable("DRYLINE_TEST_NATIVE_HIT") == "1")
        {
            Assert.Contains("native click-through verified", result.Output);
            Assert.Contains("native capture verified", result.Output);
        }
        var saved = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(Path.Combine(root, "settings.json")))!;
        Assert.True(saved.SourcesConfigured);
        Assert.True(saved.WatchClipboard);
        Assert.False(saved.WatchScreenshotsFolder);
        Assert.True(saved.IntakePaused);
    }

    [Fact]
    public async Task ColdStartUsesOnlyTheSandboxAndASecondLaunchExitsWithoutOpeningAnotherWindow()
    {
        using var data = new ProbeData();
        var empty = Directory.CreateDirectory(Path.Combine(data.Root, "empty")).FullName;
        using var process = StartProbe("hold", empty);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            Assert.Equal("ready:0:200", await process.StandardOutput.ReadLineAsync(timeout.Token));
            var second = await RunProbeAsync("startup", empty);
            Assert.True(second.ExitCode == 0, second.ToString());
            Assert.DoesNotContain("ready:", second.Output);
            Assert.False(process.HasExited);
            var logPath = Assert.Single(Directory.GetFiles(Path.Combine(empty, "logs"), "*.log"));
            while (!File.ReadAllText(logPath).Contains("Received a request to show the running instance."))
                await Task.Delay(25, timeout.Token);
            var log = File.ReadAllText(logPath);
            Assert.Contains("Exiting duplicate launch", log);
            Assert.DoesNotContain("[ERROR]", log);
            Assert.Empty(Directory.GetFiles(Path.Combine(empty, "items")));
        }
        finally
        {
            await KillIfRunningAsync(process);
        }
    }

    [Theory]
    [InlineData("region", 5)]
    [InlineData("intake", 17)]
    public async Task ImportedImagesAppearAsCardsAndSurviveRestart(string scenario, int expected)
    {
        using var data = new ProbeData();
        Directory.CreateDirectory(Path.Combine(data.Root, "screenshots"));
        var result = await RunProbeAsync(scenario, data.Root);
        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.Contains($"controls:{expected}", result.Output);
        var persisted = ReadManifest(data.Root);
        Assert.Equal(expected, persisted.Length);
        Assert.Equal(expected, persisted.Select(i => i.Id).Distinct().Count());
        Assert.Equal(expected, persisted.Select(i => i.FilePath).Distinct().Count());
        Assert.Equal(expected, Directory.GetFiles(Path.Combine(data.Root, "items"), "*.png").Length);
        foreach (var entry in persisted)
        {
            Assert.Equal(Path.Combine(data.Root, "items"), Path.GetDirectoryName(entry.FilePath));
            Assert.Equal(entry.ContentHash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(entry.FilePath))));
        }
        if (scenario == "intake")
        {
            Assert.Equal(expected, persisted.Select(i => i.ContentHash).Distinct().Count());
            Assert.Single(persisted, i => i.Source == CaptureSource.Clipboard);
            Assert.Equal(15, persisted.Count(i => i.Source == CaptureSource.ScreenshotFolder));
        }
        else
        {
            var windows = persisted.Where(i => i.Source == CaptureSource.RegionCapture && i.PixelWidth == 150).ToArray();
            Assert.Equal(3, windows.Length);
            Assert.Equal(windows[0].ContentHash, windows[1].ContentHash);
            Assert.NotEqual(windows[1].ContentHash, windows[2].ContentHash);
            var region = Assert.Single(persisted, i => i.Source == CaptureSource.RegionCapture && i.PixelWidth == 240);
            Assert.Equal(240, region.PixelWidth);
            Assert.Equal(120, region.PixelHeight);
        }
        var restart = await RunProbeAsync("startup", data.Root);
        Assert.True(restart.ExitCode == 0, restart.ToString());
        Assert.Contains($"ready:{expected}:321", restart.Output);
        Assert.Contains($"controls:{expected}", restart.Output);
        Assert.Equal(persisted.Select(i => i.Id), ReadManifest(data.Root).Select(i => i.Id));
        Assert.Equal(data.SettingsBeforeStartup, File.ReadAllText(Path.Combine(data.Root, "settings.json")));
    }

    [Fact]
    public async Task DamagedSettingsAndIndexRecoverTogetherAfterRestart()
    {
        using var data = new ProbeData(3);
        var first = await RunProbeAsync("startup", data.Root);
        Assert.True(first.ExitCode == 0, first.ToString());
        File.WriteAllText(Path.Combine(data.Root, "index.json"), "[{");
        File.WriteAllText(Path.Combine(data.Root, "settings.json"), "{");
        var recovered = await RunProbeAsync("startup", data.Root);
        Assert.True(recovered.ExitCode == 0, recovered.ToString());
        Assert.Contains("ready:3:321", recovered.Output);
        Assert.Contains("controls:3", recovered.Output);
        Assert.Equal(JsonSerializer.Deserialize<DrylineItem[]>(data.IndexBeforeStartup), ReadManifest(data.Root));
        Assert.Single(Directory.GetFiles(data.Root, "index.json.corrupt-*"));
        Assert.Equal(data.SettingsBeforeStartup, File.ReadAllText(Path.Combine(data.Root, "settings.json.bak")));
    }

    [Theory]
    [InlineData("clean", 6)]
    [InlineData("damaged", 7)]
    [InlineData("locked", 25)]
    [InlineData("invalid", 25)]
    public async Task StartupTrimsOnlyWithAReliableLimitAndAHealthyIndex(string scenario, int expected)
    {
        using var data = new ProbeData(expected == 25 ? 25 : 7);
        var settingsPath = Path.Combine(data.Root, "settings.json");
        File.WriteAllText(settingsPath, JsonSerializer.Serialize(new AppSettings(
            MaxUnpinnedItems: scenario == "invalid" ? -1 : 6, SettingsVersion: AppSettings.CurrentSettingsVersion)));
        if (scenario == "damaged")
        {
            File.WriteAllText(Path.Combine(data.Root, "index.json"), data.IndexBeforeStartup[..^1] + ",null]");
        }
        using var locked = scenario == "locked"
            ? File.Open(settingsPath, FileMode.Open, FileAccess.Read, FileShare.None)
            : null;
        var result = await RunProbeAsync("startup", data.Root);
        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.Contains($"controls:{expected}", result.Output);
        Assert.Equal(expected, ReadManifest(data.Root).Length);
        Assert.Equal(expected, Directory.GetFiles(Path.Combine(data.Root, "items"), "*.png").Length);
        var recycled = Path.Combine(data.Root, "recycled");
        if (scenario == "clean")
        {
            Assert.Equal(Path.GetFileName(data.ImagePath), Path.GetFileName(Assert.Single(Directory.GetFiles(recycled))));
        }
        else
        {
            Assert.False(Directory.Exists(recycled));
        }
    }

    [Fact]
    public async Task RestoringTwentyFiveImagesSurvivesRestartWithEveryByteAndPositionIntact()
    {
        using var data = new ProbeData(25);
        File.WriteAllText(Path.Combine(data.Root, "settings.json"), JsonSerializer.Serialize(new AppSettings(
            MaxUnpinnedItems: 36, DwellDelayMs: 321, SettingsVersion: AppSettings.CurrentSettingsVersion)));
        var expected = ReadManifest(data.Root);
        var result = await RunProbeAsync("batch-undo", data.Root);
        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.Contains("controls:25", result.Output);
        Assert.Equal(25, Directory.GetFiles(Path.Combine(data.Root, "recycled")).Length);
        Assert.Empty(Directory.GetFiles(Path.Combine(data.Root, "items", ".undo")));
        var restart = await RunProbeAsync("startup", data.Root);
        Assert.True(restart.ExitCode == 0, restart.ToString());
        Assert.Contains("controls:25", restart.Output);
        Assert.Equal(expected, ReadManifest(data.Root));
        foreach (var item in expected)
            Assert.Equal(item.ContentHash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(item.FilePath))));
    }

    [Fact]
    public async Task SettingsDialogCancelsPreviewsAndKeepsTheDraftUntilSavingSucceeds()
    {
        using var data = new ProbeData(13);
        var result = await RunProbeAsync("settings", data.Root);
        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.Contains("saved after retry", result.Output);
        var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(Path.Combine(data.Root, "settings.json")))!;
        Assert.Equal(12, settings.MaxUnpinnedItems);
        Assert.Equal(340, settings.DwellDelayMs);
        Assert.False(settings.AutoCopyAfterCapture);
        Assert.Equal(AppLanguageMode.English, settings.LanguageMode);
        Assert.Equal(12, ReadManifest(data.Root).Length);
        Assert.Single(Directory.GetFiles(Path.Combine(data.Root, "recycled")));
        var restart = await RunProbeAsync("startup", data.Root);
        Assert.True(restart.ExitCode == 0, restart.ToString());
        Assert.Contains("ready:12:340", restart.Output);
    }

    [Theory]
    [InlineData("preview")]
    [InlineData("hold-card")]
    public async Task CardWindowsRejectUnavailableImagesAndReleaseTheFileAfterOpening(string scenario)
    {
        using var data = new ProbeData();
        var result = await RunProbeAsync(scenario, data.Root);
        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.Contains("image window verified", result.Output);
        Assert.Equal(data.ImageHash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(data.ImagePath))));
        Assert.Equal(data.IndexBeforeStartup, File.ReadAllText(Path.Combine(data.Root, "index.json")));
    }

    [Fact]
    public async Task PlatformVerificationUsesSyntheticPixelsInAMemoryDeviceContext()
    {
        using var data = new ProbeData();
        var result = await RunProbeAsync("verify", data.Root);
        var report = JsonSerializer.Deserialize<PlatformVerificationReport>(
            File.ReadAllText(Path.Combine(data.Root, "verify.json")))!;
        Assert.True(report.MonitorCount > 0);
        Assert.True(report.ScreenCaptureSucceeded && report.OleDragObjectVerified && report.NonActivatingStyleVerified);
        Assert.True(report.CustomTrayIconVerified && report.HandCursorsVerified);
        if (report.AvailableOcrLanguages.Count > 0)
        {
            Assert.True(result.ExitCode == 0, result.ToString());
            Assert.True(report.AllPassed, report.ErrorSummary);
            Assert.True(report.OcrSucceeded);
            Assert.Contains("2026", report.OcrRecognizedText);
        }
    }

    [Fact]
    public async Task UninstallDeletesIsolatedDataRootWithoutRecreatingLogs()
    {
        using var data = new ProbeData(2);
        var result = await RunProbeAsync("uninstall", data.Root);
        Assert.True(result.ExitCode == 0, result.ToString());
        Assert.False(Directory.Exists(data.Root));
    }

    private static DrylineItem[] ReadManifest(string root) =>
        JsonSerializer.Deserialize<DrylineItem[]>(File.ReadAllText(Path.Combine(root, "index.json")))!;
}

internal static partial class AppLifecycleProbe
{
    private static async void ExerciseDesktopAsync(DrylineApplication app, string scenario, string root,
        ClotheslineWindow window, ClotheslineViewModel viewModel, WindowsClipboardImageService service,
        SyntheticClipboard clipboard)
    {
        try
        {
            if (scenario == "welcome")
            {
                Assert.Empty(clipboard.Registrations);
                Assert.False(viewModel.ShouldRevealOnTopEdge);
                var first = new SettingsWindow(viewModel.Settings, viewModel.ApplySettings, welcome: true);
                Assert.Equal(Visibility.Visible, first.Welcome.Visibility);
                Assert.False(first.CheckClipboard.IsChecked);
                Assert.False(first.CheckWatchFolder.IsChecked);
                first.CheckClipboard.IsChecked = true;
                Assert.True(first.TrySaveDraft());
                Assert.Single(clipboard.Registrations);
                Assert.True(viewModel.ApplySettings(viewModel.Settings with { IntakePaused = true }));
                Assert.Single(clipboard.Removals);
                var rect = new PixelRect(-30000, -30000, 1280, 900);
                var screen = new MonitorInfo("TEST", rect, rect, 1, 1, true);
                window.Peek(screen, 200);
                window.Peek(screen, 250);
                Assert.Null(window.FindName("EmptyActions"));
                window.SuspendForCapture();
                await Task.Delay(350);
                Assert.True(window.IsLineExpanded);
                window.ResumeAfterCapture();
                await UntilAsync(() => !window.IsLineExpanded);
                window.SuspendForCapture();
                Assert.False(window.IsVisible);
                window.ResumeAfterCapture();
                window.Expand(screen);
                window.Peek(screen, 80);
                await Task.Delay(250);
                Assert.True(window.IsLineExpanded);
                window.SuspendForCapture();
                Assert.True(window.IsVisible);
                window.ObservePointer(new PixelPoint(10, 10), pressed: true);
                Assert.True(window.IsLineExpanded);
                var cancel = new RegionCaptureWindow(BitmapSource.Create(8, 8, 96, 96, PixelFormats.Bgra32,
                    null, new byte[256], 32), new PixelRect(0, 0, 8, 8), [], 1, 1);
                app.TrackCapture(cancel);
                cancel.CancelCapture("Escape");
                Assert.Empty(viewModel.Items);
                Assert.True(window.IsLineExpanded);
                window.ObservePointer(new PixelPoint(10, 10), pressed: true);
                Assert.False(window.IsLineExpanded); // click outside before ever crossing the line
                window.Toggle(screen);
                var image = viewModel.IngestCapturedImage(ScreenshotFolderTests.Image(19), CaptureSource.RegionCapture)!;
                await CheckPointerSurface(window, screen);
                Assert.True(viewModel.RemoveItem(image.Id));
                await UntilAsync(() => window.RopeGrip.Visibility == Visibility.Collapsed);
                Assert.Empty(window.LineContainer.Children.OfType<StackPanel>());
                Assert.True(viewModel.UndoRemove());
                Assert.Equal(image.Id, Assert.Single(viewModel.Items).Id);
                app.Shutdown();
                return;
            }
            if (scenario is "preview" or "hold-card")
            {
                CheckImageWindow(app, viewModel, scenario == "hold-card");
                Console.WriteLine("image window verified");
                app.Shutdown();
                return;
            }
            if (scenario == "uninstall")
            {
                Assert.True(app.BeginUninstall());
                return;
            }
            if (scenario == "settings")
            {
                CheckSettingsDialog(root, viewModel);
                Console.WriteLine("saved after retry");
                app.Shutdown();
                return;
            }
            if (scenario == "verify")
            {
                var report = Path.Combine(root, "verify.json");
                var code = await PlatformVerifier.RunAsync(report, new FileAppLogger(Path.Combine(root, "logs")),
                    CaptureFromMemory);
                if (code != 0) Console.Error.WriteLine(File.ReadAllText(report));
                app.Shutdown(code);
                return;
            }

            if (scenario == "batch-undo")
            {
                var ids = viewModel.Items.Select(item => item.Id).ToArray();
                Assert.Equal(25, viewModel.RemoveItems(ids));
                Assert.Empty(viewModel.Items);
                Assert.Empty(Directory.GetFiles(Path.Combine(root, "items"), "*.png"));
                Assert.True(viewModel.UndoRemove());
                Assert.Equal(ids, viewModel.Items.Select(item => item.Id));
            }
            else if (scenario == "intake")
            {
                var inbox = Path.Combine(root, "screenshots");
                var images = Enumerable.Range(1, 15)
                    .Select(i => ScreenshotFolderTests.Image((byte)i, 1600, 900)).ToArray();
                var path = Path.Combine(inbox, "partial.png");
                File.WriteAllBytes(path, images[0].PngBytes[..^12]);
                await Task.Delay(250);
                Assert.Single(viewModel.Items);
                File.WriteAllBytes(path, images[0].PngBytes);
                for (var i = 1; i < images.Length; i++)
                    File.WriteAllBytes(Path.Combine(inbox, $"{i}.png"), images[i].PngBytes);
                await UntilAsync(() => viewModel.Items.Count == 16);
                Assert.True(images.All(image => viewModel.Items.Any(card => card.ContentHash == image.ContentHash)));
                var events = 0;
                viewModel.ItemAdded += (_, _) => events++;
                File.WriteAllBytes(Path.Combine(inbox, "duplicate.png"), images[0].PngBytes);
                await UntilAsync(() => events >= 1);
                Assert.Equal(16, viewModel.Items.Count);
                var external = ScreenshotFolderTests.Image(155);
                var payload = new DataObject();
                payload.SetData("PNG", new MemoryStream(external.PngBytes), false);
                clipboard.Payload = payload;
                clipboard.SequenceNumber++;
                service.NotifyClipboardChanged();
                await UntilAsync(() => viewModel.Items.Any(i => i.ContentHash == external.ContentHash));
                Assert.Equal(0, clipboard.Writes);
            }
            else
            {
                CheckRegionSelection(app);
                Assert.Equal(4, clipboard.Writes);
                Assert.True(clipboard.Payload!.GetDataPresent("PNG"));
                service.NotifyClipboardChanged();
                await Task.Delay(150);
                Assert.Equal(0, clipboard.Reads);
            }

            await app.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var canvas = (Canvas)window.FindName("LineCanvas");
            var cards = canvas.Children.OfType<PeggedCardControl>().ToArray();
            Assert.Equal(viewModel.Items.Select(i => i.Id).Order(), cards.Select(c => c.Item.Id).Order());
            Console.WriteLine($"controls:{cards.Length}");
            app.Shutdown();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            app.Shutdown(1);
        }
    }

    private static void CheckImageWindow(DrylineApplication app, ClotheslineViewModel viewModel, bool hold)
    {
        var monitor = new MonitorInfo("test", new(0, 0, 1920, 1080), new(0, 0, 1920, 1040), 1, 1, true);
        var item = Assert.Single(viewModel.Items);
        var path = item.FilePath;
        var original = File.ReadAllBytes(path);
        Window? Create() => app.CreateCardWindow(item, monitor, hold);
        File.Delete(path);
        Assert.Null(Create());
        File.WriteAllText(path, "unreadable bitmap");
        Assert.Null(Create());
        File.WriteAllBytes(path, original);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Null(Create());

        var opened = Create();
        Assert.NotNull(opened);
        var image = Assert.IsType<Image>(opened.FindName(hold ? "PinnedImage" : "FullImage"));
        var source = Assert.IsAssignableFrom<BitmapSource>(image.Source);
        Assert.True(source.IsFrozen);
        Assert.Equal(item.PixelWidth, source.PixelWidth);
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Single(viewModel.Items);
        opened.Close();
    }

    private static void CheckSettingsDialog(string root, ClotheslineViewModel viewModel)
    {
        var path = Path.Combine(root, "settings.json");
        var original = File.ReadAllText(path);
        var dark = ThemeManager.IsDarkActive;
        var chinese = LocalizationManager.IsChineseActive;
        var cancel = new SettingsWindow(viewModel.Settings, viewModel.ApplySettings);
        (dark ? cancel.RadioThemeLight : cancel.RadioThemeDark).IsChecked = true;
        (chinese ? cancel.RadioLanguageEnglish : cancel.RadioLanguageChinese).IsChecked = true;
        Assert.NotEqual(dark, ThemeManager.IsDarkActive);
        Assert.NotEqual(chinese, LocalizationManager.IsChineseActive);
        cancel.Close();
        Assert.Equal(dark, ThemeManager.IsDarkActive);
        Assert.Equal(chinese, LocalizationManager.IsChineseActive);
        Assert.Equal(original, File.ReadAllText(path));

        var window = new SettingsWindow(viewModel.Settings, viewModel.ApplySettings);
        var closed = false;
        window.Closed += (_, _) => closed = true;
        window.RadioLanguageEnglish.IsChecked = true;
        window.RadioCap12.IsChecked = true;
        window.RadioEdgePush.IsChecked = true;
        Assert.False(window.DwellRow.IsEnabled);
        window.RadioShortDwell.IsChecked = true;
        Assert.True(window.DwellRow.IsEnabled);
        window.SliderDwellMs.Value = 340;
        window.CheckAutoCopy.IsChecked = false;
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.False(window.TrySaveDraft());
        Assert.False(closed);
        Assert.Equal(original, File.ReadAllText(path));
        Assert.Equal(13, viewModel.Items.Count);
        Assert.Equal(13, Directory.GetFiles(Path.Combine(root, "items"), "*.png").Length);
        Assert.Equal(24, viewModel.Settings.MaxUnpinnedItems);
        Assert.True(window.TrySaveDraft());
        Assert.True(closed);
        Assert.Equal(12, viewModel.Items.Count);
    }

    private static async Task UntilAsync(Func<bool> ready)
    {
        var timer = Stopwatch.StartNew();
        while (!ready() && timer.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(25);
        Assert.True(ready(), "Timed out waiting for the image to appear on the line.");
    }

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(NativeMethods.POINT point);

    private static async Task CheckPointerSurface(ClotheslineWindow window, MonitorInfo screen)
    {
        await UntilAsync(() => window.LineCanvas.Children.OfType<PeggedCardControl>().Any() &&
                               Math.Abs(window.LineTranslate.Y) < 0.5);
        window.UpdateLayout();
        var card = window.LineCanvas.Children.OfType<PeggedCardControl>().Single();
        var width = window.LineContainer.ActualWidth;
        var gap = new Point(80, 135);
        var rope = new Point(80, Dryline.Core.Physics.CatenaryCurve.EvaluateY(80, width));
        Assert.Null(window.LineContainer.InputHitTest(gap));
        Assert.Same(window.RopeGrip, window.LineContainer.InputHitTest(rope));
        // Win32 click-through for a per-pixel layered window requires actual zero alpha.
        var bitmap = new RenderTargetBitmap((int)width, 286, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window.LineContainer);
        var pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect(80, 135, 1, 1), pixel, 4, 0);
        Assert.Equal(0, pixel[3]);
        bitmap.CopyPixels(new Int32Rect(80, (int)rope.Y + 5, 1, 1), pixel, 4, 0);
        Assert.True(pixel[3] > 0);

        PixelPoint Physical(FrameworkElement element, Point p)
        {
            var point = element.PointToScreen(p);
            return new PixelPoint((int)Math.Round(point.X), (int)Math.Round(point.Y));
        }
        // WindowFromPoint cannot hit off-screen coordinates. Opt in only on
        // an interactive desktop, without moving the mouse or injecting clicks.
        if (Environment.GetEnvironmentVariable("DRYLINE_TEST_NATIVE_HIT") == "1")
        {
            var desktop = new Dryline.Platform.Monitors.WindowsMonitorService();
            var primary = desktop.GetPrimaryMonitor()!;
            var area = primary.WorkArea;
            var w = (int)(600 * primary.DpiScaleX);
            var h = (int)(286 * primary.DpiScaleY);
            var x = desktop.GetCursorPosition().X < area.Left + area.Width / 2 ? area.Right - w : area.Left;
            var bounds = new PixelRect(x, area.Bottom - h, w, h);
            var behind = new Window
            {
                ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None,
                Background = Brushes.Magenta,
                Left = screen.DipLeft, Top = screen.DipTop, Width = 600, Height = 286
            };
            behind.Show();
            try
            {
                nint NativeHit(PixelPoint p) => WindowFromPoint(new NativeMethods.POINT { X = p.X, Y = p.Y });
                var target = new System.Windows.Interop.WindowInteropHelper(behind).Handle;
                var line = new System.Windows.Interop.WindowInteropHelper(window).Handle;
                Dryline.Platform.Windowing.NonActivatingWindowBehavior.SetPhysicalBoundsTopmost(target, x, bounds.Top, w, h);
                window.PositionOnMonitor(primary with { Bounds = bounds }, showWindow: true);
                await Task.Delay(250);
                var grip = new Point(80, Dryline.Core.Physics.CatenaryCurve.EvaluateY(80, window.LineContainer.ActualWidth));
                Assert.Equal(target, NativeHit(Physical(window.LineContainer, gap)));
                Assert.Equal(line, NativeHit(Physical(window.LineContainer, grip)));
                Assert.Equal(line, NativeHit(Physical(card, new Point(card.Width / 2, 50))));
                Console.WriteLine("native click-through verified");

                // Sample only the synthetic card and its solid backing window.
                // Exercise the same desktop copy, crop and PNG path as Alt+A.
                var point = Physical(card, new Point(card.Width / 2, 50));
                var sample = new PixelRect(point.X - 12, point.Y - 12, 24, 24);
                var capture = new GdiScreenCaptureService();
                byte[] CaptureCenter()
                {
                    var frame = capture.CaptureRectBitmap(sample);
                    var selection = new RegionCaptureWindow(frame, sample, [], 1, 1);
                    var size = new Size(sample.Width, sample.Height);
                    var grid = (Grid)selection.Content;
                    grid.Measure(size);
                    grid.Arrange(new Rect(size));
                    selection.BeginSelection(new Point(4, 4));
                    selection.FinishSelection(new Point(20, 20));
                    Assert.NotNull(selection.CapturedResult);
                    using var stream = new MemoryStream(selection.CapturedResult.PngBytes);
                    var crop = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat,
                        BitmapCacheOption.OnLoad).Frames[0];
                    var rgb = new byte[3];
                    new FormatConvertedBitmap(crop, PixelFormats.Bgr24, null, 0)
                        .CopyPixels(new Int32Rect(8, 8, 1, 1), rgb, 3, 0);
                    return rgb;
                }
                window.SuspendForCapture();
                Assert.Equal(line, NativeHit(point));
                var visible = CaptureCenter();
                window.ResumeAfterCapture();
                window.Retract();
                window.SuspendForCapture();
                Assert.Equal(target, NativeHit(point));
                var hidden = CaptureCenter();
                Assert.True(hidden[0] > 220 && hidden[1] < 35 && hidden[2] > 220);
                Assert.NotEqual(hidden, visible);
                window.ResumeAfterCapture();
                Console.WriteLine("native capture verified");
            }
            finally
            {
                window.ResumeAfterCapture();
                window.Expand(screen);
                behind.Close();
            }
            await UntilAsync(() => Math.Abs(window.LineTranslate.Y) < 0.5);
        }
        window.ObservePointer(Physical(card, new Point(card.Width / 2, 50)), true);
        Assert.True(window.IsLineExpanded);
        window.ObservePointer(Physical(window.LineContainer, rope), true);
        Assert.True(window.IsLineExpanded);
        window.ObservePointer(Physical(window.LineContainer, gap), false);
        await Task.Delay(300);
        Assert.True(window.IsLineExpanded);
        window.ObservePointer(Physical(window.LineContainer, gap), true);
        Assert.False(window.IsLineExpanded);
        window.Toggle(screen);
        window.ObservePointer(new PixelPoint(screen.Bounds.Left + 90, screen.Bounds.Top + 80), false);
        window.ObservePointer(new PixelPoint(screen.Bounds.Left + 90, screen.Bounds.Top + 500), false);
        await UntilAsync(() => !window.IsLineExpanded);
    }

    private static void CheckRegionSelection(DrylineApplication app)
    {
        var bounds = new PixelRect(-300, -60, 600, 360);
        var pixels = new byte[bounds.Width * bounds.Height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = (byte)(i / 4 % bounds.Width);
            pixels[i + 1] = (byte)(i / 4 / bounds.Width);
            pixels[i + 3] = 255;
        }
        var screen = BitmapSource.Create(bounds.Width, bounds.Height, 96, 96, PixelFormats.Bgra32,
            null, pixels, bounds.Width * 4);
        screen.Freeze();
        RegionCaptureWindow CreateOverlay(double scale)
        {
            var overlay = new RegionCaptureWindow(screen, bounds,
                [new WindowSnapTarget(1, "synthetic", new PixelRect(-350, -100, 200, 140))],
                scale, scale);
            var grid = (Grid)overlay.Content;
            var size = new Size(bounds.Width / scale, bounds.Height / scale);
            grid.Measure(size);
            grid.Arrange(new Rect(size));
            return overlay;
        }

        var cancelled = CreateOverlay(1);
        app.TrackCapture(cancelled);
        cancelled.BeginSelection(new Point(10, 10));
        cancelled.MoveSelection(new Point(120, 100));
        cancelled.CancelCapture("Escape");
        Assert.Null(cancelled.CapturedResult);

        for (var n = 0; n < 3; n++)
        {
            if (n == 2)
            {
                pixels[0] ^= 1;
                screen = BitmapSource.Create(bounds.Width, bounds.Height, 96, 96, PixelFormats.Bgra32,
                    null, pixels, bounds.Width * 4);
                screen.Freeze();
            }
            var snapped = CreateOverlay(2);
            app.TrackCapture(snapped);
            snapped.ToggleCaptureMode();
            snapped.BeginSelection(new Point(20, 20));
            Assert.Equal(150, snapped.CapturedResult!.PixelWidth);
            Assert.Equal(100, snapped.CapturedResult.PixelHeight);
        }

        foreach (var scale in new[] { 1.0, 1.5, 2.0 })
        {
            var overlay = CreateOverlay(scale);
            if (scale == 1.5) app.TrackCapture(overlay);
            overlay.BeginSelection(new Point(2, 2));
            overlay.FinishSelection(new Point(2, 2));
            Assert.Null(overlay.CapturedResult);
            overlay.BeginSelection(new Point(360 / scale, 180 / scale));
            if (scale != 2) overlay.MoveSelection(new Point(250 / scale, 100 / scale));
            overlay.FinishSelection(new Point(120 / scale, 60 / scale));
            var crop = overlay.CapturedResult;
            Assert.NotNull(crop);
            Assert.Equal(240, crop.PixelWidth);
            Assert.Equal(120, crop.PixelHeight);
            using var stream = new MemoryStream(crop.PngBytes);
            var frame = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            var firstPixel = new byte[4];
            frame.CopyPixels(new Int32Rect(0, 0, 1, 1), firstPixel, 4, 0);
            Assert.Equal(new byte[] { 120, 60, 0, 255 }, firstPixel);
        }
    }

    // A memory DC holds a generated gradient. No pixels from the desktop or other applications are read.
    private static CapturedImage CaptureFromMemory(PixelRect rect)
    {
        var pixels = new int[rect.Width * rect.Height];
        for (var i = 0; i < pixels.Length; i++) pixels[i] = unchecked((int)0xff000000) | (i & 0x00ffffff);
        var dc = NativeMethods.CreateCompatibleDC(0);
        Assert.NotEqual(0, dc);
        var bitmap = CreateBitmap(rect.Width, rect.Height, 1, 32, pixels);
        var previous = NativeMethods.SelectObject(dc, bitmap);
        try
        {
            Assert.NotEqual(0, bitmap);
            Assert.NotEqual(0, previous);
            var captured = GdiScreenCaptureService.CopyPixels(dc, rect with { Left = 0, Top = 0 });
            return GdiScreenCaptureService.EncodeBitmapSource(captured);
        }
        finally
        {
            if (previous != 0) NativeMethods.SelectObject(dc, previous);
            if (bitmap != 0) NativeMethods.DeleteObject(bitmap);
            NativeMethods.DeleteDC(dc);
        }
    }

    [DllImport("gdi32.dll")]
    private static extern nint CreateBitmap(int width, int height, uint planes, uint bitsPerPixel, int[] pixels);
}
