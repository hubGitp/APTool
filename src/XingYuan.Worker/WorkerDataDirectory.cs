namespace XingYuan.Worker;
internal static class WorkerDataDirectory
{
    internal static string? Prepare(string? explicitPath,string? defaultRoot=null)
    {
        var path=Path.GetFullPath(explicitPath ?? Path.Combine(defaultRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"XingYuan","framework-data"));
        try
        {
            Directory.CreateDirectory(path);
            using(var probe=new FileStream(Path.Combine(path,".write-probe-"+Guid.NewGuid()),FileMode.CreateNew,FileAccess.Write,FileShare.None,1,FileOptions.DeleteOnClose)) probe.WriteByte(0);
            return path;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
        {
            // Phase 0 has no persistent state. A failed default probe must not block IPC.
            if(explicitPath!=null) throw;
            Console.Error.WriteLine($"framework_data_unavailable: {ex.Message}");
            return null;
        }
    }
}
