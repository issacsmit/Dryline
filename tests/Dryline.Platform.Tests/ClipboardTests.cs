using System.Collections.Concurrent;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Dryline.Core.Abstractions;
using Dryline.Platform.Capture;
using Dryline.Platform.Clipboard;
using Dryline.Platform.Logging;
using Xunit;

namespace Dryline.Platform.Tests;

public sealed class ClipboardTests : IDisposable
{
    private readonly DirectoryInfo _data = Directory.CreateTempSubdirectory("dryline-clipboard-");

    private WindowsClipboardImageService Create(SyntheticClipboard clipboard) =>
        new(new FileAppLogger(_data.FullName), clipboard);

    private static BitmapSource Image() =>
        BitmapSource.Create(2, 1, 96, 96, PixelFormats.Gray8, null, new byte[] { 10, 180 }, 2);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BusyClipboardIsRetriedAndBurstySignalsAreDeduplicated(bool usePng)
    {
        DesktopTestThread.Run(() =>
        {
            var data = new DataObject();
            var original = GdiScreenCaptureService.EncodeBitmapSource(Image());
            if (usePng) data.SetData("PNG", new MemoryStream(original.PngBytes), false);
            else data.SetImage(Image());
            var clipboard = new SyntheticClipboard { BusyReads = 2, Payload = data };
            using var service = Create(clipboard);
            var received = new ConcurrentQueue<CapturedImage>();
            service.ImageCaptured += (_, image) => received.Enqueue(image);
            service.Start();
            for (var i = 0; i < 10; i++) service.NotifyClipboardChanged();
            DesktopTestThread.Until(() => !received.IsEmpty);
            Assert.Equal(3, clipboard.Reads);
            var result = Assert.Single(received);
            Assert.Equal(2, result.PixelWidth);
            Assert.Equal(1, result.PixelHeight);
            if (usePng) Assert.Equal(original.ContentHash, result.ContentHash);
        });
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(null, 4)]
    public void PrivateOrInaccessibleMarkersNeverAllowAnImageRead(bool? allowed, int checks)
    {
        DesktopTestThread.Run(() =>
        {
            var clipboard = new SyntheticClipboard { HistoryAllowed = allowed };
            using var service = Create(clipboard);
            service.Start();
            service.NotifyClipboardChanged();
            DesktopTestThread.Until(() => clipboard.PrivacyChecks >= checks);
            Assert.Equal(0, clipboard.Reads);
        });
    }

    [Fact]
    public void ClipboardReplacedDuringReadMustPassANewPrivacyCheck()
    {
        DesktopTestThread.Run(() =>
        {
            var data = new DataObject();
            data.SetImage(Image());
            var clipboard = new SyntheticClipboard { Payload = data };
            clipboard.OnRead = () =>
            {
                clipboard.SequenceNumber++;
                clipboard.HistoryAllowed = false;
            };
            using var service = Create(clipboard);
            var received = new ConcurrentQueue<CapturedImage>();
            service.ImageCaptured += (_, image) => received.Enqueue(image);
            service.Start();
            service.NotifyClipboardChanged();
            DesktopTestThread.Until(() => clipboard.PrivacyChecks >= 2);
            Assert.Equal(1, clipboard.Reads);
            Assert.Empty(received);
        });
    }

    [Fact]
    public void SelfCopyIsIgnoredButAnExternalCopyOfTheSameImageIsAccepted()
    {
        DesktopTestThread.Run(() =>
        {
            var clipboard = new SyntheticClipboard { BusyWrites = 2 };
            using var service = Create(clipboard);
            var received = new ConcurrentQueue<CapturedImage>();
            service.ImageCaptured += (_, image) => received.Enqueue(image);
            var image = GdiScreenCaptureService.EncodeBitmapSource(Image());
            var path = Path.Combine(_data.FullName, "synthetic.png");
            File.WriteAllBytes(path, image.PngBytes);
            service.Start();
            Assert.True(service.TryCopyImage(path, image.ContentHash));
            Assert.Equal(3, clipboard.Writes);
            Assert.True(clipboard.Payload!.GetDataPresent("PNG"));
            Assert.True(clipboard.Payload.GetDataPresent(DataFormats.FileDrop));
            service.NotifyClipboardChanged();
            var start = Environment.TickCount64;
            DesktopTestThread.Until(() => Environment.TickCount64 - start > 120);
            Assert.Equal(0, clipboard.Reads);
            clipboard.SequenceNumber++;
            service.NotifyClipboardChanged();
            DesktopTestThread.Until(() => !received.IsEmpty);
            Assert.Equal(image.ContentHash, Assert.Single(received).ContentHash);
        });
    }

    [Fact]
    public void PermanentClipboardLockFailsCleanlyAndLaterCopyWorks()
    {
        DesktopTestThread.Run(() =>
        {
            var clipboard = new SyntheticClipboard { BusyWrites = 4 };
            using var service = Create(clipboard);
            Assert.False(service.TryCopyText("locked"));
            Assert.Equal(4, clipboard.Writes);
            Assert.True(service.TryCopyText("available"));
            Assert.Equal("available", clipboard.Payload!.GetData(DataFormats.UnicodeText));
        });
    }

    [Fact]
    public void StartFailureThenStopAndRestartDoesNotLeakOrDuplicateListeners()
    {
        DesktopTestThread.Run(() =>
        {
            var clipboard = new SyntheticClipboard { RegistrationSucceeds = false };
            using var service = Create(clipboard);
            service.Start();
            clipboard.RegistrationSucceeds = true;
            service.Start();
            service.Start();
            service.Stop();
            service.Start();
            service.Dispose();
            Assert.Equal(3, clipboard.Registrations.Count);
            Assert.Equal(clipboard.Registrations.Skip(1), clipboard.Removals);
            Assert.Throws<ObjectDisposedException>(service.Start);
        });
    }

    public void Dispose() => _data.Delete(recursive: true);
}
