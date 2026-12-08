using System.Security.Cryptography;

namespace XingYuan.Core.Ipc;

/// <summary>
/// 管道名里的随机令牌。目的不是加密，而是让“同机的其它用户/进程”猜不到管道名：
/// NamedPipeServerStream 默认安全描述符允许任意本机用户连接，靠 ACL 需要额外 API，
/// 令牌 + 用户级目录（%LocalAppData%）先把风险降到“知道令牌才连得上”。
/// 令牌文件保存在用户目录，进程间靠它对齐名字。
/// </summary>
public static class PipeToken
{
    private const string FileName = "pipe.token";
    private const int TokenBytes = 16;

    public static string LoadOrCreate(string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, FileName);

        if (File.Exists(path))
        {
            var existing = File.ReadAllText(path).Trim();
            if (existing.Length is >= 16 and <= 64 && existing.All(Uri.IsHexDigit)) return existing;
        }

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(TokenBytes)).ToLowerInvariant();
        // 原子写：先写临时文件再替换，避免两个进程同时创建出半截内容
        var temp = path + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(temp, token);
        try
        {
            File.Move(temp, path, overwrite: true);
        }
        catch (IOException)
        {
            // 另一个进程刚写入，读它的
            try
            {
                return File.ReadAllText(path).Trim();
            }
            catch
            {
                return token;
            }
        }

        return token;
    }

    public static string Read(string directory)
    {
        var path = Path.Combine(directory, FileName);
        return File.Exists(path) ? File.ReadAllText(path).Trim() : string.Empty;
    }
}
