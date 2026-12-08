using System.Security.Principal;
using XingYuan.Core.Framework;
namespace XingYuan.Worker;
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        try
        {
            string? Value(string key) { int i=Array.IndexOf(args,key); if(i<0)return null; if(i+1>=args.Length)throw new ArgumentException(key+" requires value"); return args[i+1]; }
            if(args.Contains("--selftest")) return await SelfTest();
            if(Value("--smoke-hwnd") is { } handle)
            {
                using var source=new WgcFrameSource((nint)long.Parse(handle)); var frame=await source.GetFrameAsync(); frame.Validate();
                Console.WriteLine($"WGC frame {frame.Sequence}: {frame.Width}x{frame.Height}"); frame.Return(); return 0;
            }
            if(Value("--smoke-bitblt") is { } bitbltHandle)
            {
                using var source=new BitBltFrameSource((nint)long.Parse(bitbltHandle)); var frame=await source.GetFrameAsync(); frame.Validate();
                Console.WriteLine($"BitBlt frame {frame.Sequence}: {frame.Width}x{frame.Height}"); frame.Return(); return 0;
            }
            string? data=WorkerDataDirectory.Prepare(Value("--data-dir"));
            string pipe=Value("--pipe")??$"XingYuan.Worker.{WindowsIdentity.GetCurrent().User!.Value}";
            using var shutdown=new CancellationTokenSource(); Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;shutdown.Cancel();};
            var failure=Value("--fake-failure");
            if(failure!=null && (!args.Contains("--fake") || failure is not ("task" or "capture"))) throw new ArgumentException("fake-failure requires --fake and task/capture");
            return await WorkerHost.RunAsync(pipe,args.Contains("--fake"),shutdown.Token,failure,data);
        }
        catch(CaptureException ex) { Console.Error.WriteLine(ex); return 3; }
        catch(Exception ex) { Console.Error.WriteLine(ex); return 5; }
    }
    private static async Task<int> SelfTest()
    {
        string pipe="XingYuan.Selftest."+Guid.NewGuid(); using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var server=WorkerHost.RunAsync(pipe,true,timeout.Token);
        await using var client=new WorkerClient(); await client.ConnectAsync(pipe,timeout.Token);
        if((await client.RequestAsync("StartTask",ct:timeout.Token)).Error!="") return 2;
        await foreach(var e in client.Events(timeout.Token)) if(e.Method=="task.progress")break;
        await client.RequestAsync("Stop",ct:timeout.Token); await client.RequestAsync("Shutdown",ct:timeout.Token);
        int result=await server; Console.WriteLine($"selftest: fake capture/input + IPC; exit={result}"); return result;
    }
}
