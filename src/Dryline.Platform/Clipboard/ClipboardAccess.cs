using System.Runtime.InteropServices;
using System.Windows;
using Dryline.Platform.Interop;

namespace Dryline.Platform.Clipboard;

internal interface IClipboardAccess
{
    bool AddListener(nint window);
    void RemoveListener(nint window);
    uint SequenceNumber { get; }
    bool? HistoryAllowed { get; }
    IDataObject? GetDataObject();
    void SetDataObject(DataObject data);
}

internal sealed class ClipboardAccess : IClipboardAccess
{
    private uint _excludeMonitor;
    private uint _canIncludeInHistory;

    public bool AddListener(nint window) => NativeMethods.AddClipboardFormatListener(window);
    public void RemoveListener(nint window) => NativeMethods.RemoveClipboardFormatListener(window);
    public uint SequenceNumber => NativeMethods.GetClipboardSequenceNumber();
    public IDataObject? GetDataObject() => System.Windows.Clipboard.GetDataObject();
    public void SetDataObject(DataObject data) => System.Windows.Clipboard.SetDataObject(data, copy: true);

    // null means permission is unknown. Never treat an unreadable privacy marker as consent.
    public bool? HistoryAllowed
    {
        get
        {
            if (_excludeMonitor == 0)
                _excludeMonitor = NativeMethods.RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing");
            if (_canIncludeInHistory == 0)
                _canIncludeInHistory = NativeMethods.RegisterClipboardFormatW("CanIncludeInClipboardHistory");
            if (_excludeMonitor == 0 || _canIncludeInHistory == 0 || !NativeMethods.OpenClipboard(nint.Zero))
            {
                return null;
            }

            try
            {
                if (NativeMethods.IsClipboardFormatAvailable(_excludeMonitor)) return false;
                if (!NativeMethods.IsClipboardFormatAvailable(_canIncludeInHistory)) return true;

                var handle = NativeMethods.GetClipboardData(_canIncludeInHistory);
                if (handle == nint.Zero || NativeMethods.GlobalSize(handle) < sizeof(int)) return null;
                var pointer = NativeMethods.GlobalLock(handle);
                if (pointer == nint.Zero) return null;
                try
                {
                    return Marshal.ReadInt32(pointer) == 1;
                }
                finally
                {
                    NativeMethods.GlobalUnlock(handle);
                }
            }
            finally
            {
                NativeMethods.CloseClipboard();
            }
        }
    }
}
