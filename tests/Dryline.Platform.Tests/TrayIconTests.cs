using System.Windows.Interop;
using System.Windows.Threading;
using Dryline.Platform.Interop;
using Dryline.Platform.Tray;
using Xunit;

namespace Dryline.Platform.Tests;

public sealed class TrayIconTests
{
    [Fact]
    public void RestartReusesTheHandleAndLatestTooltipAndStopsListeningOnDispose()
    {
        WithHiddenOwner(owner =>
        {
            var shell = new TestShell();
            using var icon = shell.CreateIcon();
            icon.Show(owner.Handle, "old");
            icon.UpdateTooltip("new");
            SendTaskbarCreated(owner);

            Assert.Equal(2, shell.Registrations.Count);
            Assert.Equal("new", shell.Registrations[1].szTip);
            Assert.Equal(owner.Handle, shell.Registrations[1].hWnd);
            Assert.Equal(NativeMethods.WM_TRAYICON, (int)shell.Registrations[1].uCallbackMessage);
            Assert.Equal(1, shell.Created);
            Assert.Empty(shell.Destroyed);

            icon.Dispose();
            SendTaskbarCreated(owner);
            Assert.Equal(2, shell.Registrations.Count);
            Assert.Equal(1, shell.Deletes);
            Assert.Equal((nint)1, Assert.Single(shell.Destroyed));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedAddsAndThemeChangesDoNotLeakOrDiscardTheLiveHandle(bool eventuallyAdded)
    {
        WithHiddenOwner(owner =>
        {
            var shell = new TestShell { Available = false };
            using var icon = shell.CreateIcon();
            for (var attempt = 0; attempt < 20; attempt++)
            {
                icon.Show(owner.Handle, "retry");
            }
            Assert.Equal(1, shell.Created);
            Assert.Equal(20, shell.Registrations.Count);
            Assert.All(shell.Registrations, data => Assert.Equal((nint)1, data.hIcon));
            if (eventuallyAdded)
            {
                shell.Available = true;
                SendTaskbarCreated(owner);
                Assert.Equal(21, shell.Registrations.Count);
                shell.Available = false;
                icon.RefreshThemeIcon();
                Assert.Equal((nint)2, Assert.Single(shell.Destroyed));
                shell.Available = true;
                SendTaskbarCreated(owner);
                Assert.Equal((nint)1, shell.Registrations[^1].hIcon);
                icon.RefreshThemeIcon();
                Assert.Equal((nint)1, shell.Destroyed[^1]);
            }

            icon.Dispose();
            icon.Dispose();
            Assert.Equal(eventuallyAdded ? 1 : 0, shell.Deletes);
            Assert.Equal(Enumerable.Range(1, shell.Created).Select(n => (nint)n), shell.Destroyed.Order());
        });
    }

    private static void SendTaskbarCreated(HwndSource owner)
    {
        var message = NativeMethods.RegisterWindowMessageW("TaskbarCreated");
        Assert.NotEqual(0, message);
        // Only our own hidden test window receives this message. No Explorer restart or broadcast.
        Assert.True(NativeMethods.PostMessageW(owner.Handle, (uint)message, 0, 0));
        owner.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    }

    private static void WithHiddenOwner(Action<HwndSource> test) =>
        DesktopTestThread.Run(() =>
        {
            using var owner = new HwndSource(new HwndSourceParameters("DrylineTrayTest")
            {
                WindowStyle = 0, Width = 0, Height = 0
            });
            test(owner);
        });

    private sealed class TestShell
    {
        internal List<NativeMethods.NOTIFYICONDATA> Registrations { get; } = [];
        internal List<nint> Destroyed { get; } = [];
        internal int Created { get; private set; }
        internal int Deletes { get; private set; }
        internal bool Available { get; set; } = true;

        internal Win32TrayIcon CreateIcon() => new(Notify, () => ++Created, Destroyed.Add);

        private bool Notify(uint message, ref NativeMethods.NOTIFYICONDATA data)
        {
            if (message == NativeMethods.NIM_ADD) Registrations.Add(data);
            if (message == NativeMethods.NIM_DELETE) Deletes++;
            return Available;
        }
    }
}
