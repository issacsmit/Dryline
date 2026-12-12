using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using Dryline.App.Diagnostics;
using Dryline.App.Views;
using Dryline.Core.Abstractions;
using Dryline.Core.Models;
using Dryline.Platform;
using Dryline.Platform.Capture;
using Dryline.Platform.Clipboard;
using Dryline.Platform.Input;
using Dryline.Platform.Logging;
using Dryline.Platform.Monitors;
using Dryline.Platform.Ocr;
using Dryline.Platform.Startup;
using Dryline.Platform.Storage;
using Dryline.Platform.Tray;
using Dryline.Platform.Windowing;
using Dryline.ViewModel;

namespace Dryline.App;

public partial class App : Application
{
    private readonly List<HoldWindow> _holdWindows = new();
    private readonly string? _isolatedDataRoot;

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _showRequested;
    private RegisteredWaitHandle? _activationWait;
    private FileAppLogger? _logger;
    private IClipboardImageService? _clipboard;
    private LocalItemStorage? _storage;
    private WindowsScreenshotFolderWatcher? _folderWatcher;
    private RawMouseTopEdgeMonitor? _topEdgeMonitor;
    private Win32TrayIcon? _trayIcon;
    private DateTimeOffset _lastStorageWarning;
    private FullScreenAnimationWindow? _effectsWindow;
    private ClotheslineWindow? _clotheslineWindow;
    private ClotheslineViewModel? _viewModel;
    private WindowsMonitorService? _monitorService;
    private GdiScreenCaptureService? _captureService;
    private WindowsWindowSnapProvider? _windowSnapProvider;
    private SettingsWindow? _settingsWindow;
    private IStartupService? _startupService;
    private IFullscreenDetector? _fullscreen;
    private bool _sourceUnavailable;
    private RegionCaptureWindow? _activeCaptureWindow;
    private Window? _trayMenuHost;
    private ContextMenu? _activeTrayMenu;
    private bool _isCapturingRegion;
    private bool _isUninstalling;

    public App() { }

    // Exercise the WPF lifecycle in tests without registering desktop hooks or using the user's data.
    internal App(string isolatedDataRoot, IClipboardImageService clipboard, LocalItemStorage storage)
    {
        _isolatedDataRoot = Path.GetFullPath(isolatedDataRoot);
        ArgumentNullException.ThrowIfNull(storage);
        if (!string.Equals(storage.RootDirectory, Path.Combine(_isolatedDataRoot, "items"), StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Isolated image storage must belong to the test data root.", nameof(storage));
        }
        _clipboard = clipboard ?? throw new ArgumentNullException(nameof(clipboard));
        _storage = storage;
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        RegisterGlobalExceptionHandlers();
        _logger = new FileAppLogger(_isolatedDataRoot is null ? null : Path.Combine(_isolatedDataRoot, "logs"));
        base.OnStartup(e);
        _logger.Info("App", "Starting Dryline.");

        var verifyIndex = Array.FindIndex(e.Args, a => string.Equals(a, "--verify-platform", StringComparison.OrdinalIgnoreCase));
        if (verifyIndex >= 0 && _isolatedDataRoot is null)
        {
            var reportPath = verifyIndex + 1 < e.Args.Length
                ? e.Args[verifyIndex + 1]
                : System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dryline-verify-platform.json");

            var code = await PlatformVerifier.RunAsync(reportPath, _logger);
            Shutdown(code);
            return;
        }

        var mutexName = @"Local\Dryline_SingleInstance_Mutex";
        if (_isolatedDataRoot is not null)
        {
            mutexName += "_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_isolatedDataRoot)));
        }
        _showRequested = new EventWaitHandle(false, EventResetMode.AutoReset, mutexName + "_Show");
        _singleInstanceMutex = new Mutex(initiallyOwned: true, name: mutexName, out var createdNew);
        if (!createdNew)
        {
            _showRequested.Set();
            _logger.Warn("App", "Another Dryline instance is already running. Exiting duplicate launch.");
            Shutdown(0);
            return;
        }

        StartInteractiveShell();
        _activationWait = ThreadPool.RegisterWaitForSingleObject(_showRequested,
            (_, _) => Dispatcher.InvokeAsync(Reactivate), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    private void Reactivate()
    {
        _logger?.Info("App", "Received a request to show the running instance.");
        if (_isolatedDataRoot is not null || _viewModel is null || _isCapturingRegion) return;
        if (_settingsWindow is { IsVisible: true })
        {
            if (_settingsWindow.WindowState == WindowState.Minimized) _settingsWindow.WindowState = WindowState.Normal;
            _settingsWindow.Activate();
        }
        else if (!_viewModel.Settings.SourcesConfigured) OpenSettingsWindow(welcome: true);
        else if (GetCursorMonitor() is { } screen) _clotheslineWindow?.Expand(screen);
    }

    private void StartInteractiveShell()
    {
        if (_logger is null)
        {
            return;
        }

        _monitorService = new WindowsMonitorService();
        _fullscreen = new WindowsFullscreenDetector(_monitorService);
        _captureService = new GdiScreenCaptureService();
        _windowSnapProvider = new WindowsWindowSnapProvider();
        var ocrService = new WindowsMediaOcrService(_logger);
        _storage ??= new LocalItemStorage(logger: _logger);
        var settingsStore = new JsonSettingsStore(_isolatedDataRoot, _logger);
        var manifestStore = new JsonManifestStore(_isolatedDataRoot, _logger);
        _startupService = _isolatedDataRoot is null && !WindowsDistribution.IsPackaged
            ? new WindowsStartupService(_logger) : null;
        _clipboard ??= new WindowsClipboardImageService(_logger);
        _folderWatcher = new WindowsScreenshotFolderWatcher(_logger);

        _viewModel = new ClotheslineViewModel(
            _storage,
            _clipboard,
            _captureService,
            _monitorService,
            ocrService,
            _logger,
            settingsStore: settingsStore,
            manifestStore: manifestStore,
            folderWatcher: _folderWatcher,
            startupService: _startupService);

        ThemeManager.Apply(_viewModel.Settings.ThemeMode);
        LocalizationManager.Apply(_viewModel.Settings.LanguageMode);

        _topEdgeMonitor = new RawMouseTopEdgeMonitor(
            _monitorService,
            _fullscreen,
            _logger,
            _viewModel.TriggerConfig);

        _effectsWindow = new FullScreenAnimationWindow();
        _clotheslineWindow = new ClotheslineWindow(_viewModel, _effectsWindow, _logger);

        _viewModel.TriggerConfigChanged += (_, cfg) => _topEdgeMonitor.UpdateConfig(cfg);
        _viewModel.SettingsApplied += (_, settings) => ApplyRuntimeSettings(settings);
        _viewModel.StorageFailed += (_, _) => WarnAboutStorage("StrStorageFailed");
        _viewModel.AutoCopyFailed += (_, _) => WarnAboutStorage("StrAutoCopyFailed");
        _viewModel.LocalHistoryCleared += (_, _) => OnLocalHistoryCleared();
        _storage.RecyclingDeferred += (_, _) =>
            Dispatcher.InvokeAsync(() => WarnAboutStorage("StrRecyclingDeferred"));
        _viewModel.ItemAdded += (_, _) =>
        {
            if (_isolatedDataRoot is null && _viewModel.Settings.RevealOnCapture && !_isCapturingRegion)
                ShowArrival();
        };
        _topEdgeMonitor.ExpandedPointer += (point, pressed) =>
        {
            // A tray toggle arrives on button-up. Let that callback own this
            // click so a down outside the line cannot immediately reopen it.
            if (pressed && _trayIcon?.ContainsPoint(point.X, point.Y) == true) return;
            _clotheslineWindow.ObservePointer(point, pressed);
        };

        _clotheslineWindow.Expanded += (_, _) => _topEdgeMonitor.NotifyExpanded();
        _clotheslineWindow.Retracted += (_, _) => _topEdgeMonitor.NotifyRetracted();
        _clotheslineWindow.PreviewRequested += (_, item) => OpenCardWindow(item, hold: false);
        _clotheslineWindow.HoldRequested += (_, item) => OpenCardWindow(item, hold: true);
        _clotheslineWindow.SaveRequested += (_, item) => SaveImageAs(item);
        _clotheslineWindow.UndoBlocked += (_, _) => WarnAboutStorage("StrUndoBlocked");

        _topEdgeMonitor.CanRevealPredicate = () => !_isCapturingRegion && _viewModel.ShouldRevealOnTopEdge;
        _topEdgeMonitor.RevealRequested += (_, args) =>
        {
            if (!_isCapturingRegion && _viewModel.ShouldRevealOnTopEdge)
            {
                _clotheslineWindow.Expand(args.Monitor);
            }
        };
        _topEdgeMonitor.ToggleHotKeyPressed += (_, _) =>
        {
            if (_isCapturingRegion) return;
            var monitor = GetCursorMonitor();
            if (monitor is not null)
            {
                _clotheslineWindow.Toggle(monitor);
            }
        };
        _topEdgeMonitor.QuickCaptureHotKeyPressed += (_, _) => BeginRegionCapture();
        _topEdgeMonitor.SearchHotKeyPressed += (_, _) =>
        {
            if (_isCapturingRegion) return;
            var monitor = GetCursorMonitor();
            if (monitor is not null)
            {
                _clotheslineWindow.Expand(monitor, focusSearch: true);
            }
        };
        _topEdgeMonitor.TrayLeftClicked += (_, _) =>
        {
            var monitor = GetCursorMonitor();
            if (monitor is not null)
            {
                _clotheslineWindow.Toggle(monitor);
            }
        };
        _topEdgeMonitor.TrayRightClicked += (_, _) => ShowTrayContextMenu();
        _topEdgeMonitor.SystemThemeChanged += (_, _) =>
        {
            _trayIcon?.RefreshThemeIcon();
            ThemeManager.RefreshIfFollowingSystem();
        };

        _viewModel.LoadPersistedItems();
        ApplySources(_viewModel.Settings);
        if (_isolatedDataRoot is null)
        {
            _topEdgeMonitor.ApplyHotKeys(
                _viewModel.Settings.EffectiveToggleLineHotKey,
                _viewModel.Settings.EffectiveCaptureHotKey,
                _viewModel.Settings.EffectiveSearchHotKey);
            _topEdgeMonitor.Start();

            _trayIcon = new Win32TrayIcon();
            _trayIcon.Show(_topEdgeMonitor.MessageWindowHandle, BuildTrayTooltip(_viewModel.Settings));

            _topEdgeMonitor.InputStatusChanged += (_, _) =>
                _trayIcon.UpdateTooltip(BuildTrayTooltip(_viewModel.Settings));

            if (!_viewModel.Settings.SourcesConfigured) OpenSettingsWindow(welcome: true);
            else if (_viewModel.HasItems) ShowArrival();
        }

        _logger.Info("App", $"Dryline ready. Mode={_viewModel.TriggerMode}, PersistedItems={_viewModel.Items.Count}");
    }

    private void ShowArrival()
    {
        if (GetCursorMonitor() is { } screen && _fullscreen?.IsFullscreenActive(screen) != true)
            _clotheslineWindow?.Peek(screen, durationMs: 2200);
    }

    private void ApplySources(AppSettings settings)
    {
        if (_clipboard is null || _folderWatcher is null || _storage is null) return;
        var listen = settings.SourcesConfigured && !settings.IntakePaused;
        var folder = listen && settings.WatchScreenshotsFolder;
        var path = settings.ScreenshotsFolder;
        // Tests may only monitor their own sandbox, even with imported preferences.
        if (_isolatedDataRoot is not null) path = Path.Combine(_isolatedDataRoot, "screenshots");
        _folderWatcher.WatchOnly(folder && WindowsScreenshotFolderWatcher.IsAllowedFolder(path, _storage.RootDirectory)
            ? path : null);
        if (listen && settings.WatchClipboard) _clipboard.Start();
        else _clipboard.Stop();
        _sourceUnavailable = folder && !_folderWatcher.IsWatching ||
            listen && settings.WatchClipboard && _clipboard is WindowsClipboardImageService { IsListening: false };
    }

    private void ApplyRuntimeSettings(AppSettings settings)
    {
        ThemeManager.Apply(settings.ThemeMode);
        LocalizationManager.Apply(settings.LanguageMode);

        ApplySources(settings);

        if (_isolatedDataRoot is not null)
        {
            return;
        }

        var hotKeyResult = _topEdgeMonitor?.ApplyHotKeys(
            settings.EffectiveToggleLineHotKey,
            settings.EffectiveCaptureHotKey,
            settings.EffectiveSearchHotKey);
        _trayIcon?.UpdateTooltip(BuildTrayTooltip(settings));

        if (hotKeyResult is { } status)
        {
            var unavailable = new List<string>(3);
            if (!status.CaptureOk && !settings.EffectiveCaptureHotKey.IsUnset)
                unavailable.Add(LocalizationManager.Get("StrHotKeyCapture"));
            if (!status.ToggleOk && !settings.EffectiveToggleLineHotKey.IsUnset)
                unavailable.Add(LocalizationManager.Get("StrHotKeyToggle"));
            if (!status.SearchOk && !settings.EffectiveSearchHotKey.IsUnset)
                unavailable.Add(LocalizationManager.Get("StrHotKeySearch"));
            if (unavailable.Count > 0)
            {
                _trayIcon?.ShowWarning(LocalizationManager.Format("StrHotKeyConflictNotice", string.Join(" / ", unavailable)));
            }
        }
    }

    private void OnLocalHistoryCleared()
    {
        foreach (var hold in _holdWindows.ToArray())
        {
            hold.Close();
        }
        ThumbnailCache.Clear();
    }

    internal bool BeginUninstall()
    {
        if (_isUninstalling) return false;
        _isUninstalling = true;

        try { _startupService?.SetEnabled(false); } catch { }

        _activationWait?.Unregister(null);
        _activationWait = null;
        _showRequested?.Dispose();
        _showRequested = null;
        _activeCaptureWindow?.Close();
        _trayMenuHost?.Close();
        _effectsWindow?.Close();
        _settingsWindow?.Close();
        OnLocalHistoryCleared();

        _trayIcon?.Dispose();
        _trayIcon = null;
        _folderWatcher?.Dispose();
        _folderWatcher = null;
        _topEdgeMonitor?.Dispose();
        _topEdgeMonitor = null;
        _clipboard?.Dispose();
        _clipboard = null;
        _viewModel?.ClearLocalHistory(out _);
        _storage?.Dispose();
        _storage = null;
        _logger?.Disable();

        var dataRoot = _isolatedDataRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Dryline");
        var removed = LocalItemStorage.TryDeleteAppDataRoot(dataRoot);

        if (_isolatedDataRoot is null && Environment.ProcessPath is { Length: > 0 } exePath && File.Exists(exePath))
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{exePath}\"",
                    UseShellExecute = true
                });
            }
            catch
            {
                // Ignore shell launch errors during uninstall.
            }
        }

        Shutdown(0);
        return removed;
    }

    private void WarnAboutStorage(string key)
    {
        if (_trayIcon is null || DateTimeOffset.UtcNow - _lastStorageWarning < TimeSpan.FromSeconds(30)) return;
        _lastStorageWarning = DateTimeOffset.UtcNow;
        _trayIcon.ShowWarning(LocalizationManager.Get(key));
    }

    private string BuildTrayTooltip(AppSettings s)
    {
        var tooltip = LocalizationManager.Format(
            "StrTrayTooltipFormat",
            DescribeHotKey(s.EffectiveCaptureHotKey, _topEdgeMonitor?.QuickCaptureHotKeyRegistered),
            DescribeHotKey(s.EffectiveToggleLineHotKey, _topEdgeMonitor?.ToggleHotKeyRegistered),
            DescribeHotKey(s.EffectiveSearchHotKey, _topEdgeMonitor?.SearchHotKeyRegistered));
        if (s.IntakePaused || _sourceUnavailable)
            tooltip = LocalizationManager.Get(s.IntakePaused ? "StrPaused" : "StrSourceUnavailable") + " · " + tooltip;
        return _topEdgeMonitor?.IsUsingDwellFallback == true
            ? tooltip + " · " + LocalizationManager.Get("StrDwellFallback")
            : tooltip;
    }

    private static string DescribeHotKey(HotKeyBinding binding, bool? registered) =>
        binding.IsUnset
            ? LocalizationManager.Get("StrHotKeyUnset")
            : registered == false
                ? LocalizationManager.Get("StrHotKeyUnavailable")
                : binding.ToDisplayString(LocalizationManager.Get("StrHotKeyUnset"));

    private void BeginRegionCapture()
    {
        if (_monitorService is null || _captureService is null ||
            _windowSnapProvider is null || _viewModel is null || _clotheslineWindow is null)
        {
            return;
        }

        if (_isCapturingRegion)
        {
            _activeCaptureWindow?.Activate();
            return;
        }

        _isCapturingRegion = true;
        try
        {
            _clotheslineWindow.SuspendForCapture();
            var virtualBounds = _monitorService.GetVirtualScreenBounds();
            var initialCursor = _monitorService.GetCursorPosition();
            var frozen = _captureService.CaptureRectBitmap(virtualBounds);
            var primary = _monitorService.GetPrimaryMonitor();
            var snapTargets = _windowSnapProvider.GetVisibleWindows();

            var captureWindow = new RegionCaptureWindow(
                frozen,
                virtualBounds,
                snapTargets,
                primary?.DpiScaleX ?? 1.0,
                primary?.DpiScaleY ?? 1.0,
                initialCursor,
                _logger);

            TrackCapture(captureWindow);
            captureWindow.Show();
            captureWindow.Activate();
        }
        catch (Exception ex)
        {
            _activeCaptureWindow = null;
            _isCapturingRegion = false;
            _clotheslineWindow.ResumeAfterCapture();
            _logger?.Error("RegionCapture", "Region capture failed.", ex);
        }
    }

    internal void TrackCapture(RegionCaptureWindow captureWindow)
    {
        _activeCaptureWindow = captureWindow;
        captureWindow.Closed += (_, _) =>
        {
            _activeCaptureWindow = null;
            _isCapturingRegion = false;
            _clotheslineWindow?.ResumeAfterCapture();

            if (!string.IsNullOrEmpty(captureWindow.CopiedColorHex))
            {
                _viewModel?.CopyText(captureWindow.CopiedColorHex);
                _logger?.Info("RegionCapture", $"Copied pixel color {captureWindow.CopiedColorHex}");
            }
            else if (captureWindow.CapturedResult is { } captured)
            {
                _viewModel?.IngestCapturedImage(captured, CaptureSource.RegionCapture);
            }
        };
    }

    private async void SaveImageAs(DrylineItemViewModel item)
    {
        if (_storage is not { } storage) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = Path.GetFileName(item.FilePath),
            Filter = "PNG (*.png)|*.png",
            DefaultExt = ".png",
            OverwritePrompt = true,
            AddExtension = true
        };
        try
        {
            if (dialog.ShowDialog() != true) return;
            var path = dialog.FileName;
            await Task.Run(() => storage.ExportPng(item.FilePath, path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                   or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            _logger?.Warn("Storage", $"Export failed ({ex.GetType().Name}).");
            _trayIcon?.ShowWarning(LocalizationManager.Get("StrExportFailed"));
        }
    }

    private void OpenCardWindow(DrylineItemViewModel item, bool hold)
    {
        if (GetCursorMonitor() is { } monitor)
        {
            CreateCardWindow(item, monitor, hold)?.Show();
        }
    }

    internal Window? CreateCardWindow(DrylineItemViewModel item, MonitorInfo monitor, bool hold)
    {
        if (_viewModel is null) return null;

        var filePath = item.FilePath;
        var image = FilePathToFrozenImageConverter.TryLoad(filePath);
        if (image is null)
        {
            _logger?.Warn("Image", $"Could not open the backing image for card {item.Id}.");
            return null;
        }
        void CopyCardImage()
        {
            if (_viewModel.CopyItem(item.Id)) return;
            var encoded = GdiScreenCaptureService.EncodeBitmapSource(image);
            _clipboard?.TryCopyPngBytes(encoded.PngBytes);
        }

        if (!hold)
        {
            return new PreviewWindow(image, monitor, CopyCardImage);
        }

        var floating = new HoldWindow(
            image,
            monitor,
            onCopy: CopyCardImage,
            onRehang: (w, h) =>
            {
                if (File.Exists(filePath))
                {
                    _viewModel.RehangFromFile(filePath, w, h);
                }
                else
                {
                    var encoded = GdiScreenCaptureService.EncodeBitmapSource(image);
                    _viewModel.IngestCapturedImage(encoded, CaptureSource.FileDrop);
                }
                var m = GetCursorMonitor();
                if (m is not null)
                {
                    _clotheslineWindow?.Peek(m, durationMs: 2000);
                }
            },
            cascadeIndex: _holdWindows.Count);

        floating.Closed += (_, _) => _holdWindows.Remove(floating);
        _holdWindows.Add(floating);
        return floating;
    }

    private void OpenSettingsWindow(bool welcome = false)
    {
        if (_viewModel is null)
        {
            return;
        }

        if (_settingsWindow is not null && _settingsWindow.IsVisible)
        {
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(
            _viewModel.Settings,
            _viewModel.ApplySettings,
            welcome,
            _storage!.RootDirectory,
            captureKeyAvailable: _topEdgeMonitor?.QuickCaptureHotKeyRegistered != false,
            toggleKeyAvailable: _topEdgeMonitor?.ToggleHotKeyRegistered != false,
            searchKeyAvailable: _topEdgeMonitor?.SearchHotKeyRegistered != false,
            onClearHistory: () =>
            {
                var ok = _viewModel.ClearLocalHistory(out var remaining);
                return (ok, remaining);
            },
            onUninstall: () => BeginUninstall());
        _settingsWindow.CaptureRequested += async (_, _) =>
        {
            // Give the compositor time to remove the welcome window from the captured desktop.
            await Task.Delay(150);
            if (!Dispatcher.HasShutdownStarted) BeginRegionCapture();
        };
        _settingsWindow.WelcomeCompleted += (_, _) =>
        {
            if (_viewModel.HasItems) ShowArrival();
        };
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private MonitorInfo? GetCursorMonitor()
    {
        if (_monitorService is null)
        {
            return null;
        }

        var pt = _monitorService.GetCursorPosition();
        return _monitorService.GetMonitorContaining(pt) ?? _monitorService.GetPrimaryMonitor();
    }

    private void ShowTrayContextMenu()
    {
        if (_viewModel is null || _clotheslineWindow is null)
        {
            return;
        }

        if (_activeTrayMenu is { IsOpen: true })
        {
            _activeTrayMenu.IsOpen = false;
            return;
        }

        _trayMenuHost ??= CreateTrayMenuHostWindow();

        var s = _viewModel.Settings;
        var menu = new ContextMenu
        {
            StaysOpen = false,
            Placement = PlacementMode.MousePoint,
            PlacementTarget = _trayMenuHost
        };

        var toggleItem = new MenuItem
        {
            Header = _clotheslineWindow.IsLineExpanded
                ? LocalizationManager.Get("StrTrayHideLine")
                : LocalizationManager.Get("StrTrayShowLine"),
            InputGestureText = DescribeHotKey(s.EffectiveToggleLineHotKey, _topEdgeMonitor?.ToggleHotKeyRegistered)
        };
        toggleItem.Click += (_, _) =>
        {
            var monitor = GetCursorMonitor();
            if (monitor is not null)
            {
                _clotheslineWindow.Toggle(monitor);
            }
        };

        var captureItem = new MenuItem
        {
            Header = LocalizationManager.Get("StrTrayCapture"),
            InputGestureText = DescribeHotKey(s.EffectiveCaptureHotKey, _topEdgeMonitor?.QuickCaptureHotKeyRegistered)
        };
        captureItem.Click += (_, _) => BeginRegionCapture();

        var searchItem = new MenuItem
        {
            Header = LocalizationManager.Get("StrTraySearch"),
            InputGestureText = DescribeHotKey(s.EffectiveSearchHotKey, _topEdgeMonitor?.SearchHotKeyRegistered)
        };
        searchItem.Click += (_, _) =>
        {
            var monitor = GetCursorMonitor();
            if (monitor is not null)
            {
                _clotheslineWindow.Expand(monitor, focusSearch: true);
            }
        };

        var settingsItem = new MenuItem { Header = LocalizationManager.Get("StrTraySettings") };
        settingsItem.Click += (_, _) => OpenSettingsWindow();

        var exitItem = new MenuItem { Header = LocalizationManager.Get("StrTrayExit") };
        exitItem.Click += (_, _) => Shutdown(0);

        menu.Items.Add(toggleItem);
        menu.Items.Add(captureItem);
        menu.Items.Add(searchItem);
        menu.Items.Add(new Separator());
        if (s.WatchClipboard || s.WatchScreenshotsFolder)
        {
            var pause = new MenuItem
            {
                Header = LocalizationManager.Get(s.IntakePaused ? "StrResume" : "StrPause"),
                IsEnabled = _settingsWindow is null
            };
            pause.Click += (_, _) =>
            {
                var current = _viewModel.Settings;
                if (!_viewModel.ApplySettings(current with { IntakePaused = !current.IntakePaused }))
                    MessageBox.Show(LocalizationManager.Get("StrSettingsWriteFailed"), "Dryline", MessageBoxButton.OK, MessageBoxImage.Warning);
            };
            menu.Items.Add(pause);
        }
        menu.Items.Add(settingsItem);

        if (_viewModel.CanUndo)
        {
            menu.Items.Add(new Separator());
            var undoItem = new MenuItem { Header = LocalizationManager.Get("StrTrayUndo"), InputGestureText = "Ctrl+Z" };
            undoItem.Click += (_, _) =>
            {
                if (!_viewModel.UndoRemove() && _viewModel.CanUndo)
                {
                    WarnAboutStorage("StrUndoBlocked");
                }
            };
            menu.Items.Add(undoItem);
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(exitItem);

        menu.Closed += (_, _) =>
        {
            _activeTrayMenu = null;
            _trayMenuHost?.Hide();
        };

        _activeTrayMenu = menu;
        _trayMenuHost.Show();
        var hostHwnd = new WindowInteropHelper(_trayMenuHost).Handle;
        NonActivatingWindowBehavior.FocusForPopupMenu(hostHwnd);
        _trayMenuHost.Activate();
        menu.IsOpen = true;
    }

    private Window CreateTrayMenuHostWindow()
    {
        var host = new Window
        {
            Width = 1,
            Height = 1,
            Left = -32000,
            Top = -32000,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ShowInTaskbar = false,
            Topmost = true,
            ResizeMode = ResizeMode.NoResize
        };

        // Clicking anywhere outside the tray menu deactivates this host and dismisses the menu immediately.
        host.Deactivated += (_, _) =>
        {
            if (_activeTrayMenu is { IsOpen: true })
            {
                _activeTrayMenu.IsOpen = false;
            }
        };

        return host;
    }

    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            _logger?.Error("UnhandledUI", "DispatcherUnhandledException", args.Exception);
            args.Handled = true;
            Shutdown(1);
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            _logger?.Error("UnhandledDomain", "AppDomain UnhandledException", args.ExceptionObject as Exception);
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            _logger?.Error("UnhandledTask", "UnobservedTaskException", args.Exception);
            args.SetObserved();
        };
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _activationWait?.Unregister(null);
        _showRequested?.Dispose();
        _activeCaptureWindow?.Close();
        _trayMenuHost?.Close();
        _effectsWindow?.Close();
        _settingsWindow?.Close();
        foreach (var hold in _holdWindows.ToArray())
        {
            hold.Close();
        }
        _trayIcon?.Dispose();
        _folderWatcher?.Dispose();
        _topEdgeMonitor?.Dispose();
        _clipboard?.Dispose();
        _viewModel?.ReleaseUndoSnapshots();
        _storage?.Dispose();
        _singleInstanceMutex?.Dispose();
        if (!_isUninstalling)
        {
            _logger?.Info("App", $"Exiting Dryline with code {e.ApplicationExitCode}");
        }
        base.OnExit(e);
    }
}
