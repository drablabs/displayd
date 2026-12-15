using System.Runtime.InteropServices;

namespace Displayd;

/// <summary>
/// Access to Windows 11 virtual desktops.
///
/// Reading which desktop a window is on uses the public, documented API.
/// Moving another app's window and creating desktops is not offered publicly
/// by Windows, so this uses the same undocumented shell interfaces as
/// Ciantic/VirtualDesktopAccessor (MIT), which target Windows 11 24H2+ (build 26100+).
/// If a future Windows update changes them, only this file needs updating.
/// </summary>
internal sealed class VirtualDesktops
{
    #region COM definitions

    private static readonly Guid CLSID_ImmersiveShell = new("C2F03A33-21F5-47FA-B4BB-156362A2F239");
    private static readonly Guid CLSID_VirtualDesktopManagerInternal = new("C5E0CDCA-7B6E-41B2-9FC4-D93975CC467B");
    private static readonly Guid CLSID_VirtualDesktopManager = new("AA509086-5CA9-4C25-8F95-589D3C07B48A");

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProvider10
    {
        [PreserveSig]
        int QueryService(ref Guid guidService, ref Guid riid, out IntPtr ppvObject);
    }

    [ComImport, Guid("92CA9DCD-5622-4BBA-A805-5E9F541BD8C9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IObjectArray
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, ref Guid riid, out IntPtr obj);
    }

    // Public API
    [ComImport, Guid("A5CD92FF-29BE-454C-8D04-D82879FB3F1B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVirtualDesktopManager
    {
        [PreserveSig] int IsWindowOnCurrentVirtualDesktop(IntPtr topLevelWindow, out int onCurrentDesktop);
        [PreserveSig] int GetWindowDesktopId(IntPtr topLevelWindow, out Guid desktopId);
        [PreserveSig] int MoveWindowToDesktop(IntPtr topLevelWindow, ref Guid desktopId);
    }

    [ComImport, Guid("3F07F4BE-B107-441A-AF0F-39D82529072C"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVirtualDesktop
    {
        [PreserveSig] int IsViewVisible(IntPtr view, out int visible);
        [PreserveSig] int GetId(out Guid id);
    }

    [ComImport, Guid("1841C6D7-4F9D-42C0-AF41-8747538F10E5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationViewCollection
    {
        [PreserveSig] int GetViews(out IntPtr views);
        [PreserveSig] int GetViewsByZOrder(out IntPtr views);
        [PreserveSig] int GetViewsByAppUserModelId(IntPtr id, out IntPtr views);
        [PreserveSig] int GetViewForHwnd(IntPtr hwnd, out IntPtr view);
    }

    [ComImport, Guid("53F5CA0B-158F-4124-900C-057158060B27"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVirtualDesktopManagerInternal
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int MoveViewToDesktop(IntPtr view, IntPtr desktop);
        [PreserveSig] int CanViewMoveDesktops(IntPtr view, out int canMove);
        [PreserveSig] int GetCurrentDesktop(out IntPtr desktop);
        [PreserveSig] int GetDesktops(out IntPtr desktops);
        [PreserveSig] int GetAdjacentDesktop(IntPtr from, int direction, out IntPtr desktop);
        [PreserveSig] int SwitchDesktop(IntPtr desktop);
        [PreserveSig] int SwitchDesktopAndMoveForegroundView(IntPtr desktop);
        [PreserveSig] int CreateDesktop(out IntPtr desktop);
    }

    private static readonly Guid IID_IVirtualDesktop = typeof(IVirtualDesktop).GUID;

    #endregion

    private IVirtualDesktopManager? _manager;
    private IVirtualDesktopManagerInternal? _internal;
    private IApplicationViewCollection? _views;

    public string? LastError { get; private set; }

    private void Connect()
    {
        if (_manager != null && _internal != null && _views != null) return;

        var shellType = Type.GetTypeFromCLSID(CLSID_ImmersiveShell)!;
        var shell = Activator.CreateInstance(shellType)!;
        var provider = (IServiceProvider10)shell;

        _manager = (IVirtualDesktopManager)Activator.CreateInstance(Type.GetTypeFromCLSID(CLSID_VirtualDesktopManager)!)!;
        _internal = Query<IVirtualDesktopManagerInternal>(provider, CLSID_VirtualDesktopManagerInternal);
        var viewsIid = typeof(IApplicationViewCollection).GUID;
        _views = Query<IApplicationViewCollection>(provider, viewsIid);
    }

    private static T Query<T>(IServiceProvider10 provider, Guid service) where T : class
    {
        var iid = typeof(T).GUID;
        int hr = provider.QueryService(ref service, ref iid, out IntPtr ptr);
        Marshal.ThrowExceptionForHR(hr);
        try { return (T)Marshal.GetObjectForIUnknown(ptr); }
        finally { Marshal.Release(ptr); }
    }

    private void Reset()
    {
        _manager = null; _internal = null; _views = null;
    }

    /// <summary>Runs a call, reconnecting once if Explorer restarted or the shell went away.</summary>
    private T Run<T>(Func<T> f, T fallback)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                Connect();
                var result = f();
                LastError = null;
                return result;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                Reset();
            }
        }
        return fallback;
    }

    /// <summary>Returns desktop ids in order (index 0 = Desktop 1).</summary>
    public List<Guid> GetDesktopIds() => Run(() =>
    {
        var list = new List<Guid>();
        Marshal.ThrowExceptionForHR(_internal!.GetDesktops(out IntPtr arrPtr));
        try
        {
            var arr = (IObjectArray)Marshal.GetObjectForIUnknown(arrPtr);
            Marshal.ThrowExceptionForHR(arr.GetCount(out uint count));
            var iid = IID_IVirtualDesktop;
            for (uint i = 0; i < count; i++)
            {
                Marshal.ThrowExceptionForHR(arr.GetAt(i, ref iid, out IntPtr dPtr));
                try
                {
                    var d = (IVirtualDesktop)Marshal.GetObjectForIUnknown(dPtr);
                    Marshal.ThrowExceptionForHR(d.GetId(out Guid id));
                    list.Add(id);
                }
                finally { Marshal.Release(dPtr); }
            }
        }
        finally { Marshal.Release(arrPtr); }
        return list;
    }, new List<Guid>());

    public int GetDesktopCount() => Run(() =>
    {
        Marshal.ThrowExceptionForHR(_internal!.GetCount(out uint c));
        return (int)c;
    }, -1);

    /// <summary>0-based number of the desktop currently shown, or -1.</summary>
    public int GetCurrentDesktopNumber()
    {
        var ids = GetDesktopIds();
        return Run(() =>
        {
            Marshal.ThrowExceptionForHR(_internal!.GetCurrentDesktop(out IntPtr dPtr));
            try
            {
                var d = (IVirtualDesktop)Marshal.GetObjectForIUnknown(dPtr);
                Marshal.ThrowExceptionForHR(d.GetId(out Guid id));
                return ids.IndexOf(id);
            }
            finally { Marshal.Release(dPtr); }
        }, -1);
    }

    /// <summary>0-based desktop number of a window, or -1 if unknown.</summary>
    public int GetWindowDesktopNumber(IntPtr hwnd, List<Guid>? desktopIds = null)
    {
        desktopIds ??= GetDesktopIds();
        return Run(() =>
        {
            int hr = _manager!.GetWindowDesktopId(hwnd, out Guid id);
            if (hr != 0) return -1;
            return desktopIds.IndexOf(id);
        }, -1);
    }

    /// <summary>Creates desktops until at least <paramref name="count"/> exist.</summary>
    public bool EnsureDesktopCount(int count) => Run(() =>
    {
        Marshal.ThrowExceptionForHR(_internal!.GetCount(out uint c));
        while (c < count)
        {
            Marshal.ThrowExceptionForHR(_internal.CreateDesktop(out IntPtr d));
            Marshal.Release(d);
            c++;
        }
        return true;
    }, false);

    /// <summary>Moves any top-level window (including other apps') to desktop number (0-based).</summary>
    public bool MoveWindowToDesktop(IntPtr hwnd, int desktopNumber) => Run(() =>
    {
        Marshal.ThrowExceptionForHR(_internal!.GetDesktops(out IntPtr arrPtr));
        IntPtr desktopPtr;
        try
        {
            var arr = (IObjectArray)Marshal.GetObjectForIUnknown(arrPtr);
            Marshal.ThrowExceptionForHR(arr.GetCount(out uint count));
            if (desktopNumber < 0 || desktopNumber >= count) return false;
            var iid = IID_IVirtualDesktop;
            Marshal.ThrowExceptionForHR(arr.GetAt((uint)desktopNumber, ref iid, out desktopPtr));
        }
        finally { Marshal.Release(arrPtr); }

        try
        {
            Marshal.ThrowExceptionForHR(_views!.GetViewForHwnd(hwnd, out IntPtr view));
            try
            {
                Marshal.ThrowExceptionForHR(_internal.MoveViewToDesktop(view, desktopPtr));
            }
            finally { Marshal.Release(view); }
        }
        finally { Marshal.Release(desktopPtr); }
        return true;
    }, false);

    /// <summary>A quick self-test, used by "Diagnostics" in the tray menu.</summary>
    public string Diagnose()
    {
        var ids = GetDesktopIds();
        var err = LastError;
        return ids.Count > 0
            ? $"Virtual desktops OK — {ids.Count} desktop(s) found."
            : $"Virtual desktops NOT working on this Windows build ({Environment.OSVersion.Version}). Error: {err ?? "none"}";
    }
}
