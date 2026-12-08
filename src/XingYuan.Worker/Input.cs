using System.Runtime.InteropServices;
using XingYuan.Core.Framework;
namespace XingYuan.Worker;
public readonly record struct ScanKey(ushort Code,bool Extended=false);
public sealed class SendInputBackend : IInputBackend
{
    private readonly object sync=new();
    private readonly HashSet<ScanKey> keys=[];
    private bool mouse;
    public SendInputBackend() { }
    internal SendInputBackend(Action<Input> sender) { this.sender=sender; }
    private readonly Action<Input>? sender;
    public void KeyPress(ushort scanCode) => KeyPress(new ScanKey(scanCode));
    public void KeyPress(ushort scanCode, bool extended) => KeyPress(new ScanKey(scanCode,extended));
    public void KeyPress(ScanKey key)
    {
        lock(sync)
        {
            try { keys.Add(key); Send(new Input { Type=1, Data=new Union { Key=new Keyboard { Scan=key.Code,Flags=8u | (key.Extended?1u:0u) } } }); }
            finally { ReleaseAll(); }
        }
    }
    public void Click(int screenX,int screenY)
    {
        lock(sync)
        {
            int x=GetSystemMetrics(76),y=GetSystemMetrics(77),w=GetSystemMetrics(78),h=GetSystemMetrics(79);
            if(w<=1||h<=1||screenX<x||screenY<y||screenX>=x+w||screenY>=y+h) throw new ArgumentOutOfRangeException(nameof(screenX));
            try
            {
                Send(new Input { Data=new Union { Mouse=new Mouse { X=(screenX-x)*65535/(w-1),Y=(screenY-y)*65535/(h-1),Flags=0xC001 } } });
                mouse=true; Send(new Input { Data=new Union { Mouse=new Mouse { Flags=2 } } });
            }
            finally { ReleaseAll(); }
        }
    }
    public void ReleaseAll()
    {
        lock(sync)
        {
            List<Exception> errors=[];
            foreach(var key in keys.ToArray())
            { try { Send(new Input {Type=1,Data=new Union { Key=new Keyboard {Scan=key.Code,Flags=10u | (key.Extended?1u:0u)} }}); keys.Remove(key); } catch(Exception e) { errors.Add(e); } }
            if(mouse) { try { Send(new Input {Data=new Union {Mouse=new Mouse {Flags=4}}}); mouse=false; } catch(Exception e) { errors.Add(e); } }
            if(errors.Count>0) throw new AggregateException("input_release_failed",errors);
        }
    }
    public void Dispose()=>ReleaseAll();
    private void Send(Input input) { if(sender!=null) { sender(input); return; } if(SendInput(1,[input],Marshal.SizeOf<Input>())!=1) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(),"SendInput failed (including UIPI)"); }
    [StructLayout(LayoutKind.Sequential)] internal struct Input { public uint Type; public Union Data; }
    [StructLayout(LayoutKind.Explicit)] internal struct Union { [FieldOffset(0)] public Mouse Mouse; [FieldOffset(0)] public Keyboard Key; }
    [StructLayout(LayoutKind.Sequential)] internal struct Mouse { public int X,Y; public uint Data,Flags,Time; public nuint Extra; }
    [StructLayout(LayoutKind.Sequential)] internal struct Keyboard { public ushort Vk,Scan; public uint Flags,Time; public nuint Extra; }
    [DllImport("user32.dll",SetLastError=true)] private static extern uint SendInput(uint n,Input[] input,int size);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
}
public sealed class EmergencyHotkey : IDisposable
{
    private readonly Thread thread;
    private readonly ManualResetEventSlim ready=new();
    private Exception? error;
    private uint threadId;
    public EmergencyHotkey(Action stop)
    {
        thread=new Thread(()=>Run(stop)) {IsBackground=true,Name="F9 emergency stop"}; thread.Start(); ready.Wait();
        if(error!=null) { thread.Join(); throw error; }
    }
    private void Run(Action stop)
    {
        threadId=GetCurrentThreadId();
        if(!RegisterHotKey(0,9,0x4000,0x78)) { error=new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(),"F9 registration failed"); ready.Set(); return; }
        ready.Set();
        try { while(GetMessage(out var m,0,0,0)>0) if(m.Id==0x0312) stop(); }
        finally { UnregisterHotKey(0,9); }
    }
    public void Dispose() { PostThreadMessage(threadId,0x12,0,0); thread.Join(); ready.Dispose(); }
    [StructLayout(LayoutKind.Sequential)] internal struct Msg { public nint Hwnd; public uint Id; public nuint W; public nint L; public uint Time; public int X,Y; public uint Private; }
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll",SetLastError=true)] private static extern bool RegisterHotKey(nint h,int id,uint mods,uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint h,int id);
    [DllImport("user32.dll")] private static extern int GetMessage(out Msg m,nint h,uint min,uint max);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread,uint msg,nuint w,nint l);
}
