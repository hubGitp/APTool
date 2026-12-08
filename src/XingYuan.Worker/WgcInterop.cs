using System.Runtime.InteropServices;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;
namespace XingYuan.Worker;
internal static class WgcInterop
{
    internal static GraphicsCaptureItem Item(nint hwnd)
    {
        const string name="Windows.Graphics.Capture.GraphicsCaptureItem";
        Marshal.ThrowExceptionForHR(WindowsCreateString(name,name.Length,out var str));
        nint factory=0,item=0;
        try
        {
            var iid=new Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"); Marshal.ThrowExceptionForHR(RoGetActivationFactory(str,ref iid,out factory));
            var api=(ICaptureInterop)Marshal.GetObjectForIUnknown(factory);
            var itemId=new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760"); Marshal.ThrowExceptionForHR(api.CreateForWindow(hwnd,ref itemId,out item));
            return MarshalInterface<GraphicsCaptureItem>.FromAbi(item);
        }
        finally { if(item!=0) Marshal.Release(item); if(factory!=0) Marshal.Release(factory); WindowsDeleteString(str); }
    }
    internal static IDirect3DDevice Device()
    {
        nint device=0,context=0,dxgi=0,inspectable=0;
        try
        {
            Marshal.ThrowExceptionForHR(D3D11CreateDevice(0,1,0,0x20,0,0,7,out device,out _,out context));
            var iid=new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c"); Marshal.ThrowExceptionForHR(Marshal.QueryInterface(device,in iid,out dxgi));
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi,out inspectable));
            return MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
        }
        finally { foreach(var p in new[]{inspectable,dxgi,context,device}) if(p!=0) Marshal.Release(p); }
    }
    [ComImport,Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICaptureInterop { [PreserveSig] int CreateForWindow(nint hwnd,ref Guid iid,out nint result); [PreserveSig] int CreateForMonitor(nint monitor,ref Guid iid,out nint result); }
    [DllImport("combase.dll")] private static extern int WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string text,int len,out nint value);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(nint value);
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(nint name,ref Guid iid,out nint factory);
    [DllImport("d3d11.dll")] private static extern int D3D11CreateDevice(nint adapter,int type,nint software,uint flags,nint levels,uint count,uint sdk,out nint device,out int level,out nint context);
    [DllImport("d3d11.dll")] private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgi,out nint device);
}
