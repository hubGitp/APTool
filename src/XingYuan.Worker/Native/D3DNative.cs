using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace XingYuan.Worker.Native;

/// <summary>
/// WinRT / D3D11 的原生入口。只做三件事：
/// 1. 把 HWND 变成 `GraphicsCaptureItem`（需要 `IGraphicsCaptureItemInterop` 这个桌面互操作接口，
///    `RoGetActivationFactory` 才能拿到它，投影里没有现成静态方法）；
/// 2. 把 `ID3D11Device` 包成 WinRT 的 `IDirect3DDevice`（`d3d11.dll` 的
///    `CreateDirect3D11DeviceFromDXGIDevice` 导出，投影里同样没有）；
/// 3. 把 `IDirect3DSurface` 拆回 `ID3D11Texture2D`（`IDirect3DDxgiInterfaceAccess`）。
///
/// 每一步都先判 HRESULT：探针里拿到空 factory 就继续读 vtable，直接 AccessViolation——
/// 这类错在真机上只会表现为“Worker 突然消失”，必须在这里拦住。
/// </summary>
internal static class D3DNative
{
    // ── GUID（已按官方头文件核对，改一个字节就会在运行时失败，不要凭记忆改）──
    internal static readonly Guid IidGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    internal static readonly Guid IidGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    internal static readonly Guid IidDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    internal static readonly Guid IidD3D11Texture2D = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

    private const string CaptureItemClassName = "Windows.Graphics.Capture.GraphicsCaptureItem";

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string source, int length, out nint hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(nint hstring);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(nint activatableClassId, [In] ref Guid iid, out nint factory);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern uint CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);

    private delegate int CreateForWindowDelegate(nint self, nint hwnd, in Guid iid, out nint result);
    private delegate int GetInterfaceDelegate(nint self, in Guid iid, out nint result);

    /// <summary>HWND → GraphicsCaptureItem。失败返回 false 并给出原因（原因要进日志，用户要能判断是不是系统不支持）。</summary>
    internal static bool TryCreateCaptureItem(nint hwnd, out object? item, out string error)
    {
        item = null;
        error = string.Empty;

        var hr = WindowsCreateString(CaptureItemClassName, CaptureItemClassName.Length, out var hstring);
        if (hr < 0)
        {
            error = $"hstring-failed:0x{hr:X8}";
            return false;
        }

        nint factory = 0;
        try
        {
            var iid = new Guid(IidGraphicsCaptureItemInterop.ToByteArray());
            hr = RoGetActivationFactory(hstring, ref iid, out factory);
            if (hr < 0 || factory == 0)
            {
                error = $"activation-factory-failed:0x{hr:X8}";
                return false;
            }
        }
        finally
        {
            WindowsDeleteString(hstring);
        }

        nint itemPtr = 0;
        try
        {
            var vtbl = Marshal.ReadIntPtr(factory, 0);
            var createForWindow = Marshal.GetDelegateForFunctionPointer<CreateForWindowDelegate>(Marshal.ReadIntPtr(vtbl, 3 * nint.Size));
            var iidItem = new Guid(IidGraphicsCaptureItem.ToByteArray());
            hr = createForWindow(factory, hwnd, iidItem, out itemPtr);
            if (hr < 0 || itemPtr == 0)
            {
                error = $"create-for-window-failed:0x{hr:X8}";
                return false;
            }
        }
        finally
        {
            if (factory != 0) Marshal.Release(factory);
        }

        // FromAbi 会自己持有一份引用，所以这里必须把原生指针还回去，否则每次切换采集都漏一个 item。
        item = WinRT.MarshalInterface<global::Windows.Graphics.Capture.GraphicsCaptureItem>.FromAbi(itemPtr);
        Marshal.Release(itemPtr);
        error = "ok";
        return true;
    }

    /// <summary>ID3D11Device（原生指针）→ WinRT IDirect3DDevice。</summary>
    internal static bool TryCreateWinRtDevice(nint d3d11Device, out global::Windows.Graphics.DirectX.Direct3D11.IDirect3DDevice? device, out string error)
    {
        device = null;
        error = string.Empty;

        var iid = new Guid("54EC77FA-1377-44E6-8C32-88FD5F44C84C"); // IDXGIDevice
        var hr = Marshal.QueryInterface(d3d11Device, iid, out var dxgiDevice);
        if (hr < 0 || dxgiDevice == 0)
        {
            error = $"dxgi-device-qi-failed:0x{hr:X8}";
            return false;
        }

        nint inspectable = 0;
        try
        {
            var result = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice, out inspectable);
            if (result != 0 || inspectable == 0)
            {
                error = $"winrt-device-wrap-failed:0x{result:X8}";
                return false;
            }
        }
        finally
        {
            Marshal.Release(dxgiDevice);
        }

        device = WinRT.MarshalInterface<global::Windows.Graphics.DirectX.Direct3D11.IDirect3DDevice>.FromAbi(inspectable);
        Marshal.Release(inspectable);
        error = "ok";
        return true;
    }

    /// <summary>WinRT 的 IDirect3DSurface → 原生 ID3D11Texture2D 指针（调用方用 Vortice 包管生命周期）。</summary>
    internal static bool TryGetTexturePointer(global::Windows.Graphics.DirectX.Direct3D11.IDirect3DSurface surface, out nint texture, out string error)
    {
        texture = 0;
        error = string.Empty;

        var inspectable = WinRT.MarshalInspectable<global::Windows.Graphics.DirectX.Direct3D11.IDirect3DSurface>.FromManaged(surface);
        if (inspectable == 0)
        {
            error = "surface-inspectable-null";
            return false;
        }

        nint access = 0;
        try
        {
            var iidAccess = new Guid(IidDxgiInterfaceAccess.ToByteArray());
            var hr = Marshal.QueryInterface(inspectable, iidAccess, out access);
            if (hr < 0 || access == 0)
            {
                error = $"surface-access-qi-failed:0x{hr:X8}";
                return false;
            }
        }
        finally
        {
            Marshal.Release(inspectable);
        }

        try
        {
            var vtbl = Marshal.ReadIntPtr(access, 0);
            var getInterface = Marshal.GetDelegateForFunctionPointer<GetInterfaceDelegate>(Marshal.ReadIntPtr(vtbl, 3 * nint.Size));
            var iidTexture = new Guid(IidD3D11Texture2D.ToByteArray());
            var hr = getInterface(access, iidTexture, out texture);
            if (hr < 0 || texture == 0)
            {
                error = $"texture-get-interface-failed:0x{hr:X8}";
                return false;
            }
        }
        finally
        {
            Marshal.Release(access);
        }

        error = "ok";
        return true;
    }
}


