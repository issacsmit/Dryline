using System.IO;
using System.Windows.Threading;
using Dryline.Core.Abstractions;
using Dryline.Core.Models;
using Dryline.Platform.Input;
using Dryline.Platform.Interop;
using Dryline.Platform.Logging;
using Xunit;

namespace Dryline.Platform.Tests;

public sealed class DesktopInputTests : IDisposable
{
    private readonly DirectoryInfo _data = Directory.CreateTempSubdirectory("dryline-input-");

    [Fact]
    public void ExpandedLineObservesOutsidePressButNotReleasesOrWheel()
    {
        DesktopTestThread.Run(() =>
        {
            var desktop = new TestDesktop();
            using var monitor = desktop.Create(_data.FullName);
            var presses = new List<PixelPoint>();
            monitor.ExpandedPointer += (p, down) => { if (down) presses.Add(p); };
            monitor.Start();
            monitor.NotifyExpanded();
            foreach (ushort flag in new ushort[] { 0, 1, 2, 4, 8, 16, 32, 0x400 })
                monitor.ProcessMouse(new NativeMethods.RAWMOUSE { usButtonFlags = flag });
            Assert.Equal(3, presses.Count);
            Assert.All(presses, p => Assert.Equal(desktop.GetCursorPosition(), p));
            monitor.NotifyRetracted();
            monitor.ProcessMouse(new NativeMethods.RAWMOUSE { usButtonFlags = 1 });
            Assert.Equal(3, presses.Count);
        });
    }

    [Fact]
    public void FallbackDetectsANewOutsidePressWithoutReplayingTheOpeningClick()
    {
        DesktopTestThread.Run(() =>
        {
            var desktop = new TestDesktop { MouseAvailable = false, ButtonDown = true };
            using var monitor = desktop.Create(_data.FullName);
            var samples = 0;
            var presses = 0;
            monitor.ExpandedPointer += (_, pressed) => { samples++; if (pressed) presses++; };
            monitor.Start();
            monitor.NotifyExpanded();
            DesktopTestThread.Until(() => samples >= 2);
            Assert.Equal(0, presses);
            desktop.ButtonDown = false;
            var before = samples;
            DesktopTestThread.Until(() => samples > before);
            desktop.ButtonDown = true;
            DesktopTestThread.Until(() => presses > 0);
            Assert.Equal(1, presses);
        });
    }

    [Fact]
    public void MouseFailureFallsBackToDwellThenRecoversWithoutClaimingAnotherAppsShortcut()
    {
        DesktopTestThread.Run(() =>
        {
            var desktop = new TestDesktop { MouseAvailable = false, CaptureAvailable = false };
            using var monitor = desktop.Create(_data.FullName);
            var changes = 0;
            var captures = 0;
            var reveals = new List<RevealRequestedEventArgs>();
            monitor.InputStatusChanged += (_, _) => changes++;
            monitor.QuickCaptureHotKeyPressed += (_, _) => captures++;
            monitor.RevealRequested += (_, e) => reveals.Add(e);
            monitor.Start();
            Assert.True(monitor.IsUsingDwellFallback);
            Assert.Equal(TopEdgeTriggerMode.ShortDwell, monitor.Config.Mode);
            Assert.False(monitor.QuickCaptureHotKeyRegistered);
            Assert.True(monitor.ToggleHotKeyRegistered && monitor.SearchHotKeyRegistered);
            Post(monitor, NativeMethods.WM_HOTKEY, desktop.CaptureId);
            Assert.Equal(0, captures);
            DesktopTestThread.Until(() => reveals.Count > 0);
            Assert.StartsWith("ShortDwell", reveals[0].Reason);
            desktop.MouseAvailable = desktop.CaptureAvailable = true;
            Post(monitor, NativeMethods.WM_DISPLAYCHANGE, 0);
            Assert.False(monitor.IsUsingDwellFallback);
            Assert.Equal(TopEdgeTriggerMode.EdgePush, monitor.Config.Mode);
            Assert.True(monitor.QuickCaptureHotKeyRegistered);
            Post(monitor, NativeMethods.WM_HOTKEY, desktop.CaptureId);
            Assert.Equal(1, captures);
            Assert.Equal(2, changes);
            Assert.Equal(4, desktop.Registrations);
            Assert.Empty(desktop.ReleasedKeys);
            monitor.Dispose();
            Assert.Equal(3, desktop.ReleasedKeys.Distinct().Count());
            Assert.Equal(1, desktop.MouseRemovals);
        });
    }

    [Fact]
    public void SuspendAndMonitorChangeClearGesturesAndResumeUsesNewDpiAndBounds()
    {
        DesktopTestThread.Run(() =>
        {
            var desktop = new TestDesktop();
            using var monitor = desktop.Create(_data.FullName);
            var reveals = new List<RevealRequestedEventArgs>();
            monitor.RevealRequested += (_, e) => reveals.Add(e);
            monitor.Start();
            monitor.EvaluateCurrentCursor(-20);
            Post(monitor, NativeMethods.WM_POWERBROADCAST, 4);
            monitor.EvaluateCurrentCursor(-50);
            Assert.Empty(reveals);
            Post(monitor, NativeMethods.WM_POWERBROADCAST, 0x12);
            monitor.EvaluateCurrentCursor(-10);
            Assert.Empty(reveals);
            monitor.EvaluateCurrentCursor(-20);
            Assert.Equal("primary", Assert.Single(reveals).Monitor.DeviceName);
            desktop.Secondary = true;
            Post(monitor, NativeMethods.WM_DISPLAYCHANGE, 0);
            monitor.EvaluateCurrentCursor(-40);
            Assert.Equal(2, reveals.Count);
            Assert.Equal("secondary", reveals.Last().Monitor.DeviceName);
            Assert.True(desktop.Enumerations >= 3);
        });
    }

    // Messages go only to this test's hidden window. The input backend never registers a system hotkey.
    private static void Post(RawMouseTopEdgeMonitor monitor, uint message, int parameter)
    {
        Assert.True(NativeMethods.PostMessageW(monitor.MessageWindowHandle, message, parameter, 0));
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    }

    private sealed class TestDesktop : IMonitorService, IFullscreenDetector
    {
        private static readonly MonitorInfo Primary = new("primary", new(0, 0, 1920, 1080), new(0, 0, 1920, 1024), 1, 1, true);
        private static readonly MonitorInfo Left = new("secondary", new(-2560, -128, 2560, 1440),
            new(-2560, -128, 2560, 1400), 2, 2, false);

        public bool MouseAvailable = true;
        public bool ButtonDown;
        public bool CaptureAvailable = true;
        public bool Secondary;
        public int MouseRemovals;
        public int Registrations;
        public int CaptureId;
        public int Enumerations;
        public List<int> ReleasedKeys { get; } = [];

        public RawMouseTopEdgeMonitor Create(string directory) => new(this, this, new FileAppLogger(directory),
            new TopEdgeTriggerConfig(Mode: TopEdgeTriggerMode.EdgePush, DwellDelayMs: 50),
            new RawMouseTopEdgeMonitor.InputApi(
                hwnd =>
                {
                    if (hwnd == 0) MouseRemovals++;
                    return MouseAvailable;
                },
                (_, id, _, key) =>
                {
                    Registrations++;
                    if (key != HotKeyBinding.DefaultCapture.VirtualKey) return true;
                    CaptureId = id;
                    return CaptureAvailable;
                },
                (_, id) => { ReleasedKeys.Add(id); return true; },
                () => ButtonDown));

        public IReadOnlyList<MonitorInfo> GetMonitors()
        {
            Enumerations++;
            return Secondary ? [Primary, Left] : [Primary];
        }

        public MonitorInfo? GetMonitorContaining(PixelPoint point) => GetMonitors().FirstOrDefault(m => m.Bounds.Contains(point));
        public MonitorInfo GetPrimaryMonitor() => Primary;
        public PixelPoint GetCursorPosition() => Secondary ? new(-1180, -128) : new(960, 0);
        public bool IsFullscreenActive(MonitorInfo? monitor = null) => false;
    }

    public void Dispose() => _data.Delete(recursive: true);
}
