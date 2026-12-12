using System.Runtime.InteropServices;
using System.Windows;
using Dryline.Platform.Clipboard;

namespace Dryline.Platform.Tests;

internal sealed class SyntheticClipboard : IClipboardAccess
{
    public uint SequenceNumber { get; set; } = 1;
    public IDataObject? Payload { get; set; }
    public bool? HistoryAllowed { get; set; } = true;
    public int BusyReads { get; set; }
    public int BusyWrites { get; set; }
    public int Reads { get; private set; }
    public int Writes { get; private set; }
    public int PrivacyChecks { get; private set; }
    public List<nint> Registrations { get; } = [];
    public List<nint> Removals { get; } = [];
    public bool RegistrationSucceeds { get; set; } = true;
    public Action? OnRead { get; set; }

    bool? IClipboardAccess.HistoryAllowed
    {
        get
        {
            PrivacyChecks++;
            return HistoryAllowed;
        }
    }

    public bool AddListener(nint window)
    {
        Registrations.Add(window);
        return RegistrationSucceeds;
    }

    public void RemoveListener(nint window) => Removals.Add(window);

    public IDataObject? GetDataObject()
    {
        Reads++;
        if (Reads <= BusyReads) throw new COMException("Clipboard busy");
        OnRead?.Invoke();
        return Payload;
    }

    public void SetDataObject(DataObject data)
    {
        Writes++;
        if (Writes <= BusyWrites) throw new COMException("Clipboard busy");
        Payload = data;
        SequenceNumber++;
    }
}
