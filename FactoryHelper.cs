using Microsoft.Windows.Widgets.Feeds.Providers;
using System.Runtime.InteropServices;
using WinRT;

namespace Greenroom.COM;

internal static class Guids
{
    public const string IClassFactory = "00000001-0000-0000-C000-000000000046";
    public const string IUnknown = "00000000-0000-0000-C000-000000000046";
}

[ComImport]
[ComVisible(false)]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid(Guids.IClassFactory)]
internal interface IClassFactory
{
    [PreserveSig]
    int CreateInstance(IntPtr pUnkOuter, ref Guid riid, out IntPtr ppvObject);

    [PreserveSig]
    int LockServer(bool fLock);
}

/// <summary>
/// Generic COM class factory that instantiates a WinRT interface implementation
/// (<typeparamref name="TInterface"/>) for out-of-process activation by the Windows Widgets Board.
/// </summary>
[ComVisible(true)]
internal sealed class ComClassFactory<TInterface, TImpl> : IClassFactory
    where TImpl : TInterface, new()
{
    private const int CLASS_E_NOAGGREGATION = unchecked((int)0x80040110);

    public int CreateInstance(IntPtr pUnkOuter, ref Guid riid, out IntPtr ppvObject)
    {
        ppvObject = IntPtr.Zero;

        if (pUnkOuter != IntPtr.Zero)
        {
            return CLASS_E_NOAGGREGATION;
        }

        IntPtr instance = IntPtr.Zero;
        try
        {
            instance = MarshalInspectable<object>.FromManaged(new TImpl());
            return Marshal.QueryInterface(instance, in riid, out ppvObject);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error creating COM instance of {typeof(TImpl).Name}: {ex}");
            return Marshal.GetHRForException(ex);
        }
        finally
        {
            if (instance != IntPtr.Zero)
            {
                Marshal.Release(instance);
            }
        }
    }

    int IClassFactory.LockServer(bool fLock) => 0;
}
