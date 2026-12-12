using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Dryline.Core.Models;
using Dryline.Platform;
using Dryline.Platform.Capture;
using Dryline.Platform.Windowing;
using Microsoft.Win32;
using Windows.ApplicationModel;
using Windows.System;

namespace Dryline.App.Views;

public partial class SettingsWindow : Window
{
    private enum RecordingSlot
    {
        None,
        Capture,
        Toggle,
        Search
    }

    private readonly Func<AppSettings, bool> _onSave;
    private readonly AppThemeMode _initialThemeMode;
    private readonly AppLanguageMode _initialLanguageMode;
    private readonly HotKeyBinding _initialCaptureHotKey;
    private readonly HotKeyBinding _initialToggleHotKey;
    private readonly HotKeyBinding _initialSearchHotKey;
    private readonly bool _captureKeyAvailable;
    private readonly bool _toggleKeyAvailable;
    private readonly bool _searchKeyAvailable;
    private readonly Func<(bool Succeeded, int RemainingLockedFiles)>? _onClearHistory;
    private readonly Action? _onUninstall;
    private AppSettings _draft;
    private RecordingSlot _recordingSlot = RecordingSlot.None;
    private bool _initializing = true;
    private bool _saved;
    private bool _historyCleared;
    private readonly bool _welcome;
    private readonly string _imageRoot;
    private string? _folder;
    private readonly WindowsDistribution _distribution;
    private bool _installerUpdateAvailable;

    public event EventHandler? CaptureRequested;
    public event EventHandler? WelcomeCompleted;

    public SettingsWindow(
        AppSettings currentSettings,
        Func<AppSettings, bool> onSave,
        bool welcome = false,
        string? imageRoot = null,
        bool captureKeyAvailable = true,
        bool toggleKeyAvailable = true,
        bool searchKeyAvailable = true,
        Func<(bool Succeeded, int RemainingLockedFiles)>? onClearHistory = null,
        Action? onUninstall = null)
    {
        InitializeComponent();
        MaxHeight = Math.Min(830, SystemParameters.WorkArea.Height - 24);
        _welcome = welcome;
        _imageRoot = imageRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Dryline", "items");
        _draft = currentSettings.Sanitize();
        _initialCaptureHotKey = _draft.EffectiveCaptureHotKey;
        _initialToggleHotKey = _draft.EffectiveToggleLineHotKey;
        _initialSearchHotKey = _draft.EffectiveSearchHotKey;
        _captureKeyAvailable = captureKeyAvailable;
        _toggleKeyAvailable = toggleKeyAvailable;
        _searchKeyAvailable = searchKeyAvailable;
        _onClearHistory = onClearHistory;
        _onUninstall = onUninstall;
        _folder = _draft.ScreenshotsFolder ?? WindowsScreenshotFolderWatcher.SuggestedFolder();
        VersionLabel.Text = $"Dryline {typeof(App).Assembly.GetName().Version?.ToString(3)}";
        _distribution = WindowsDistribution.Detect();
        if (_distribution.Channel != UpdateChannel.GitHub)
        {
            CheckStartup.Visibility = Visibility.Collapsed;
            ManageStartup.Visibility = Visibility.Visible;
            UninstallButton.SetResourceReference(ContentProperty, "StrUninstallPackaged");
            UninstallButton.SetResourceReference(ForegroundProperty, "AccentLinkBrush");
        }
        if (_distribution.Channel == UpdateChannel.Unmanaged)
            UpdateAction.Visibility = Visibility.Collapsed;
        else
            UpdateAction.SetResourceReference(ContentProperty, _distribution.Channel switch
            {
                UpdateChannel.AppInstaller => "StrCheckUpdate",
                UpdateChannel.Store => "StrStoreUpdates",
                _ => "StrGitHubReleases"
            });
        if (welcome)
        {
            Title = "Dryline";
            Welcome.Visibility = Visibility.Visible;
            Preferences.Visibility = VersionArea.Visibility = Visibility.Collapsed;
            SaveButton.SetResourceReference(ContentProperty, "StrCaptureNow");
            CancelButton.SetResourceReference(ContentProperty, "StrDone");
            WelcomeHint.Text = captureKeyAvailable && !_draft.EffectiveCaptureHotKey.IsUnset
                ? LocalizationManager.Format("StrWelcomeHint", _draft.EffectiveCaptureHotKey.ToDisplayString(""))
                : LocalizationManager.Get("StrWelcomeNoKey");
            SourceNotice.Text = LocalizationManager.Get("StrLocalHistory");
            SourceNotice.Visibility = Visibility.Visible;
        }
        else if (_draft.IntakePaused)
        {
            SourceNotice.Text = LocalizationManager.Get("StrPausedHint");
            SourceNotice.Visibility = Visibility.Visible;
        }
        _initialThemeMode = _draft.ThemeMode;
        _initialLanguageMode = _draft.LanguageMode;
        _onSave = onSave;

        SourceInitialized += (_, _) =>
        {
            NonActivatingWindowBehavior.ApplyFluentRoundedFrame(this, ThemeManager.IsDarkActive);
        };
        ThemeManager.ThemeApplied += OnGlobalThemeApplied;
        LocalizationManager.LanguageApplied += OnGlobalLanguageApplied;
        Closed += (_, _) =>
        {
            ThemeManager.ThemeApplied -= OnGlobalThemeApplied;
            LocalizationManager.LanguageApplied -= OnGlobalLanguageApplied;
            if (!_saved)
            {
                // Revert live theme & language previews if the user closed without saving.
                ThemeManager.Apply(_initialThemeMode);
                LocalizationManager.Apply(_initialLanguageMode);
            }
        };

        LoadControlsFromDraft();
        _initializing = false;
    }

    private void OnGlobalThemeApplied(object? sender, bool isDark)
    {
        NonActivatingWindowBehavior.ApplyFluentRoundedFrame(this, isDark);
        RefreshHotKeyButtons();
    }

    private void OnGlobalLanguageApplied(object? sender, bool isChinese)
    {
        RefreshHotKeyButtons();
        RefreshFolder();
        if (_draft.IntakePaused) SourceNotice.Text = LocalizationManager.Get("StrPausedHint");
        if (_historyCleared) DataStatusText.Text = LocalizationManager.Get("StrClearHistoryDone");
    }

    private void LoadControlsFromDraft()
    {
        RadioThemeSystem.IsChecked = _draft.ThemeMode == AppThemeMode.System;
        RadioThemeLight.IsChecked = _draft.ThemeMode == AppThemeMode.Light;
        RadioThemeDark.IsChecked = _draft.ThemeMode == AppThemeMode.Dark;

        RadioLanguageSystem.IsChecked = _draft.LanguageMode == AppLanguageMode.System;
        RadioLanguageChinese.IsChecked = _draft.LanguageMode == AppLanguageMode.Chinese;
        RadioLanguageEnglish.IsChecked = _draft.LanguageMode == AppLanguageMode.English;

        RadioShortDwell.IsChecked = _draft.TriggerMode == TopEdgeTriggerMode.ShortDwell;
        RadioEdgePush.IsChecked = _draft.TriggerMode == TopEdgeTriggerMode.EdgePush;
        SliderDwellMs.Value = _draft.DwellDelayMs;
        TextDwellMs.Text = $"{_draft.DwellDelayMs}ms";
        var dwellEnabled = _draft.TriggerMode == TopEdgeTriggerMode.ShortDwell;
        DwellRow.IsEnabled = dwellEnabled;
        DwellRow.Opacity = dwellEnabled ? 1.0 : 0.42;

        SelectCapacityPill(_draft.MaxUnpinnedItems);

        CheckStartup.IsChecked = _draft.LaunchAtStartup;
        CheckAutoCopy.IsChecked = _draft.AutoCopyAfterCapture;
        CheckWatchFolder.IsChecked = _draft.WatchScreenshotsFolder;
        CheckClipboard.IsChecked = _draft.WatchClipboard;
        CheckReveal.IsChecked = _draft.RevealOnCapture;
        RefreshFolder();

        RefreshHotKeyButtons();
    }

    private void RefreshFolder()
    {
        FolderPath.Text = _folder ?? LocalizationManager.Get("StrNoFolder");
        FolderPath.ToolTip = _folder;
        if (CheckWatchFolder.IsChecked == true && !WindowsScreenshotFolderWatcher.IsAllowedFolder(_folder, _imageRoot))
            FolderPath.Text = LocalizationManager.Get("StrSourceUnavailable") + " · " + _folder;
    }

    private void OnFolderToggled(object sender, RoutedEventArgs e)
    {
        if (CheckWatchFolder.IsChecked == true && !WindowsScreenshotFolderWatcher.IsAllowedFolder(_folder, _imageRoot))
        {
            CheckWatchFolder.IsChecked = false;
            OnChooseFolder(sender, e);
        }
        RefreshFolder();
    }

    private void OnChooseFolder(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = LocalizationManager.Get("StrBehaviorWatchFolder") };
        if (Directory.Exists(_folder)) picker.InitialDirectory = _folder;
        if (picker.ShowDialog(this) != true) return;
        if (!WindowsScreenshotFolderWatcher.IsAllowedFolder(picker.FolderName, _imageRoot))
        {
            MessageBox.Show(this, LocalizationManager.Get("StrInvalidFolder"), Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _folder = picker.FolderName;
        CheckWatchFolder.IsChecked = true;
        RefreshFolder();
    }

    private void SelectCapacityPill(int maxUnpinnedItems)
    {
        if (maxUnpinnedItems <= AppSettings.UnlimitedUnpinnedItems)
        {
            RadioCapUnlimited.IsChecked = true;
            return;
        }

        // Map to exact preset or nearest preset cleanly for legacy custom values.
        var target = maxUnpinnedItems switch
        {
            <= 18 => RadioCap12,
            <= 30 => RadioCap24,
            <= 42 => RadioCap36,
            _ => RadioCap48
        };
        target.IsChecked = true;
    }

    private void RefreshHotKeyButtons()
    {
        UpdateHotKeyButton(BtnCaptureHotKey, RecordingSlot.Capture, _draft.EffectiveCaptureHotKey);
        UpdateHotKeyButton(BtnToggleHotKey, RecordingSlot.Toggle, _draft.EffectiveToggleLineHotKey);
        UpdateHotKeyButton(BtnSearchHotKey, RecordingSlot.Search, _draft.EffectiveSearchHotKey);
        RefreshHotKeyNotice();
    }

    internal bool HasDuplicateHotKeys()
    {
        var active = new[]
        {
            _draft.EffectiveCaptureHotKey,
            _draft.EffectiveToggleLineHotKey,
            _draft.EffectiveSearchHotKey
        }.Where(b => !b.IsUnset).ToArray();
        return active.Distinct().Count() != active.Length;
    }

    private void RefreshHotKeyNotice()
    {
        if (_recordingSlot != RecordingSlot.None)
        {
            HotKeyNotice.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            HotKeyNotice.Text = LocalizationManager.Get("StrHotKeyRecordingHint");
            HotKeyNotice.Visibility = Visibility.Visible;
            return;
        }

        if (HasDuplicateHotKeys())
        {
            HotKeyNotice.SetResourceReference(TextBlock.ForegroundProperty, "WarningTextBrush");
            HotKeyNotice.Text = LocalizationManager.Get("StrHotKeyDuplicate");
            HotKeyNotice.Visibility = Visibility.Visible;
            return;
        }

        var conflicts = new List<string>(3);
        if (!_captureKeyAvailable && !_draft.EffectiveCaptureHotKey.IsUnset && _draft.EffectiveCaptureHotKey == _initialCaptureHotKey)
            conflicts.Add(LocalizationManager.Get("StrHotKeyCapture"));
        if (!_toggleKeyAvailable && !_draft.EffectiveToggleLineHotKey.IsUnset && _draft.EffectiveToggleLineHotKey == _initialToggleHotKey)
            conflicts.Add(LocalizationManager.Get("StrHotKeyToggle"));
        if (!_searchKeyAvailable && !_draft.EffectiveSearchHotKey.IsUnset && _draft.EffectiveSearchHotKey == _initialSearchHotKey)
            conflicts.Add(LocalizationManager.Get("StrHotKeySearch"));

        if (conflicts.Count > 0)
        {
            HotKeyNotice.SetResourceReference(TextBlock.ForegroundProperty, "WarningTextBrush");
            HotKeyNotice.Text = LocalizationManager.Format("StrHotKeyConflictNotice", string.Join(" / ", conflicts));
            HotKeyNotice.Visibility = Visibility.Visible;
            return;
        }

        HotKeyNotice.Visibility = Visibility.Collapsed;
    }

    private void UpdateHotKeyButton(Button btn, RecordingSlot slot, HotKeyBinding binding)
    {
        if (_recordingSlot == slot)
        {
            btn.Content = LocalizationManager.Get("StrHotKeyPressKeys");
            btn.SetResourceReference(BorderBrushProperty, "AccentBlueBrush");
        }
        else
        {
            btn.Content = binding.ToDisplayString(LocalizationManager.Get("StrHotKeyUnset"));
            btn.SetResourceReference(BorderBrushProperty, "SurfaceControlBorderBrush");
        }
    }

    private void OnSurfaceMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        // Allow dragging the window from any non-interactive blank area, header, or label.
        if (IsInteractiveSource(e.OriginalSource as DependencyObject))
        {
            return;
        }

        try { DragMove(); } catch { }
    }

    private static bool IsInteractiveSource(DependencyObject? source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is ButtonBase or Slider or Thumb or TextBoxBase or ScrollBar)
            {
                return true;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private void OnThemeModeChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;

        var mode = RadioThemeLight.IsChecked == true
            ? AppThemeMode.Light
            : (RadioThemeDark.IsChecked == true ? AppThemeMode.Dark : AppThemeMode.System);

        _draft = _draft with { ThemeMode = mode };
        ThemeManager.Preview(mode);
    }

    private void OnLanguageModeChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;

        var mode = RadioLanguageChinese.IsChecked == true
            ? AppLanguageMode.Chinese
            : (RadioLanguageEnglish.IsChecked == true ? AppLanguageMode.English : AppLanguageMode.System);

        _draft = _draft with { LanguageMode = mode };
        LocalizationManager.Preview(mode);
    }

    private void OnTriggerModeChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        var mode = RadioEdgePush.IsChecked == true ? TopEdgeTriggerMode.EdgePush : TopEdgeTriggerMode.ShortDwell;
        _draft = _draft with { TriggerMode = mode };
        var dwellEnabled = mode == TopEdgeTriggerMode.ShortDwell;
        DwellRow.IsEnabled = dwellEnabled;
        DwellRow.Opacity = dwellEnabled ? 1.0 : 0.42;
    }

    private void OnDwellChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializing) return;
        var ms = (int)Math.Round(e.NewValue);
        _draft = _draft with { DwellDelayMs = ms };
        TextDwellMs.Text = $"{ms}ms";
    }

    private void OnCapacityOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        if (sender is RadioButton rb && rb.Tag is string raw && int.TryParse(raw, out var cap))
        {
            _draft = _draft with { MaxUnpinnedItems = cap };
        }
    }

    private void OnRecordCaptureHotKeyClick(object sender, RoutedEventArgs e) => BeginRecording(RecordingSlot.Capture);
    private void OnRecordToggleHotKeyClick(object sender, RoutedEventArgs e) => BeginRecording(RecordingSlot.Toggle);
    private void OnRecordSearchHotKeyClick(object sender, RoutedEventArgs e) => BeginRecording(RecordingSlot.Search);

    private void BeginRecording(RecordingSlot slot)
    {
        _recordingSlot = _recordingSlot == slot ? RecordingSlot.None : slot;
        RefreshHotKeyButtons();
    }

    private void OnResetHotKeysClick(object sender, RoutedEventArgs e)
    {
        _recordingSlot = RecordingSlot.None;
        _draft = _draft with
        {
            CaptureHotKey = HotKeyBinding.DefaultCapture,
            ToggleLineHotKey = HotKeyBinding.DefaultToggleLine,
            SearchHotKey = HotKeyBinding.DefaultSearch
        };
        RefreshHotKeyButtons();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_recordingSlot == RecordingSlot.None)
        {
            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
            return;
        }

        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape)
        {
            _recordingSlot = RecordingSlot.None;
            RefreshHotKeyButtons();
            return;
        }

        if ((key == Key.Back || key == Key.Delete) && Keyboard.Modifiers == ModifierKeys.None)
        {
            _draft = _recordingSlot switch
            {
                RecordingSlot.Capture => _draft with { CaptureHotKey = HotKeyBinding.Unset },
                RecordingSlot.Toggle => _draft with { ToggleLineHotKey = HotKeyBinding.Unset },
                RecordingSlot.Search => _draft with { SearchHotKey = HotKeyBinding.Unset },
                _ => _draft
            };
            _recordingSlot = RecordingSlot.None;
            RefreshHotKeyButtons();
            return;
        }

        if (IsModifierKey(key))
        {
            return;
        }

        var mods = HotKeyModifiers.None;
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) mods |= HotKeyModifiers.Control;
        if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0) mods |= HotKeyModifiers.Alt;
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) mods |= HotKeyModifiers.Shift;
        if ((Keyboard.Modifiers & ModifierKeys.Windows) != 0) mods |= HotKeyModifiers.Win;

        var vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        var binding = new HotKeyBinding(mods, vk);
        if (!binding.IsValid)
        {
            return;
        }

        _draft = _recordingSlot switch
        {
            RecordingSlot.Capture => _draft with { CaptureHotKey = binding },
            RecordingSlot.Toggle => _draft with { ToggleLineHotKey = binding },
            RecordingSlot.Search => _draft with { SearchHotKey = binding },
            _ => _draft
        };

        _recordingSlot = RecordingSlot.None;
        RefreshHotKeyButtons();
    }

    private static bool IsModifierKey(Key key) => key is
        Key.LeftCtrl or Key.RightCtrl or
        Key.LeftAlt or Key.RightAlt or
        Key.LeftShift or Key.RightShift or
        Key.LWin or Key.RWin;

    private async void OnManageStartup(object sender, RoutedEventArgs e) =>
        await OpenLinkAsync(new Uri("ms-settings:startupapps"), ManageStartup);

    private async Task OpenLinkAsync(Uri uri, Button button)
    {
        try
        {
            if (await Launcher.LaunchUriAsync(uri)) return;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException
                                   or UnauthorizedAccessException) { }
        button.SetResourceReference(ContentProperty, "StrLinkFailed");
    }

    private async void OnUpdate(object sender, RoutedEventArgs e)
    {
        if (_distribution.UpdateTarget is not { } target) return;
        if (_distribution.Channel != UpdateChannel.AppInstaller || _installerUpdateAvailable)
        {
            await OpenLinkAsync(target, UpdateAction);
            return;
        }
        UpdateAction.IsEnabled = false;
        UpdateAction.SetResourceReference(ContentProperty, "StrCheckingUpdate");
        try
        {
            var result = await _distribution.CheckInstallerAsync().WaitAsync(TimeSpan.FromSeconds(12));
            _installerUpdateAvailable = result is PackageUpdateAvailability.Available or PackageUpdateAvailability.Required;
            UpdateAction.SetResourceReference(ContentProperty, _installerUpdateAvailable
                ? "StrOpenUpdate" : result == PackageUpdateAvailability.NoUpdates ? "StrUpToDate" : "StrUpdateFailed");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UpdateAction.SetResourceReference(ContentProperty, "StrUpdateFailed");
        }
        finally
        {
            UpdateAction.IsEnabled = true;
        }
    }

    private void OnClearHistoryClick(object sender, RoutedEventArgs e)
    {
        if (_onClearHistory is null) return;
        var confirm = MessageBox.Show(
            this,
            LocalizationManager.Get("StrClearHistoryConfirm"),
            Title,
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;

        var (succeeded, remaining) = _onClearHistory();
        if (succeeded)
        {
            _historyCleared = true;
            DataStatusText.Text = LocalizationManager.Get("StrClearHistoryDone");
            DataStatusText.Visibility = Visibility.Visible;
        }
        else
        {
            MessageBox.Show(
                this,
                LocalizationManager.Format("StrClearHistoryPartial", Math.Max(1, remaining)),
                Title,
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private async void OnUninstallClick(object sender, RoutedEventArgs e)
    {
        if (_distribution.Channel != UpdateChannel.GitHub)
        {
            await OpenLinkAsync(new Uri("ms-settings:appsfeatures"), UninstallButton);
            return;
        }

        if (_onUninstall is null) return;
        var confirm = MessageBox.Show(
            this,
            LocalizationManager.Get("StrUninstallConfirm"),
            Title,
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;

        _saved = true;
        Close();
        _onUninstall();
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (_recordingSlot != RecordingSlot.None) return;
        if (!_welcome && HasDuplicateHotKeys())
        {
            RefreshHotKeyNotice();
            return;
        }
        if (CheckWatchFolder.IsChecked == true && !WindowsScreenshotFolderWatcher.IsAllowedFolder(_folder, _imageRoot)
            && (!_draft.WatchScreenshotsFolder || _folder != _draft.ScreenshotsFolder))
        {
            MessageBox.Show(this, LocalizationManager.Get("StrInvalidFolder"), Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!TrySaveDraft())
        {
            MessageBox.Show(this, LocalizationManager.Get("StrSettingsWriteFailed"), Title,
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else if (_welcome && sender == SaveButton)
        {
            CaptureRequested?.Invoke(this, EventArgs.Empty);
        }
        else if (_welcome) WelcomeCompleted?.Invoke(this, EventArgs.Empty);
    }

    internal bool TrySaveDraft()
    {
        if (!_welcome && HasDuplicateHotKeys())
        {
            RefreshHotKeyNotice();
            return false;
        }

        var finalSettings = _draft with
        {
            LaunchAtStartup = CheckStartup.IsChecked == true,
            AutoCopyAfterCapture = CheckAutoCopy.IsChecked == true,
            SourcesConfigured = true,
            WatchScreenshotsFolder = CheckWatchFolder.IsChecked == true,
            ScreenshotsFolder = _folder,
            WatchClipboard = CheckClipboard.IsChecked == true,
            IntakePaused = _draft.IntakePaused && (CheckClipboard.IsChecked == true || CheckWatchFolder.IsChecked == true),
            RevealOnCapture = CheckReveal.IsChecked == true
        };

        if (!_onSave(finalSettings.Sanitize()))
        {
            return false;
        }
        _saved = true;
        Close();
        return true;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        if (_welcome && sender == CancelButton) OnSaveClick(sender, e);
        else Close();
    }
}
