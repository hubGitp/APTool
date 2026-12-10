using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using XingYuan.Core.Maps;

namespace XingYuan.Worker;

/// <summary>
/// 诊断包里的"库校验"段：把 App 正在用的地图产物目录按清单核一遍哈希，再列出里面有哪些图。
/// 参考产品的包里给的是"路线库校验结论"，我们真正要排的是"点位读出来对不对"，
/// 所以核的是随包地图（等价于命令行 <c>--map-verify</c> 的结论），不是别的库。
/// </summary>
internal static class DiagnosticsLibrary
{
    public static JsonObject Build(string? mapRoot)
    {
        if (string.IsNullOrWhiteSpace(mapRoot))
        {
            return new JsonObject
            {
                ["kind"] = "map-packages",
                ["checked"] = false,
                ["reason"] = "本次没有带地图目录，跳过库校验",
            };
        }

        var node = new JsonObject { ["kind"] = "map-packages", ["root"] = mapRoot };
        if (!Directory.Exists(mapRoot))
        {
            node["checked"] = false;
            node["reason"] = "地图目录不存在";
            return node;
        }

        // 先列清单里的包（文件大小 + 写入时间）。点位数不在这儿读：解析整包要几百毫秒，
        // 诊断包是"出问题时顺手导的"，不能因为校验把界面卡住。
        var packages = new JsonArray();
        foreach (var file in Directory.EnumerateFiles(mapRoot, "*.json")
                     .Where(f => !string.Equals(
                         Path.GetFileName(f), MapImporter.ManifestFileName, StringComparison.OrdinalIgnoreCase))
                     .OrderBy(f => f, StringComparer.Ordinal))
        {
            var info = new FileInfo(file);
            packages.Add(new JsonObject
            {
                ["id"] = Path.GetFileNameWithoutExtension(file),
                ["bytes"] = info.Length,
                ["writtenAtUtc"] = info.LastWriteTimeUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            });
        }

        node["packages"] = packages;
        node["packageCount"] = packages.Count;

        try
        {
            var issues = MapImporter.Verify(mapRoot);
            var array = new JsonArray();
            foreach (var issue in issues)
            {
                array.Add(new JsonObject
                {
                    ["code"] = issue.Code,
                    ["target"] = issue.Target,
                    ["message"] = issue.Message,
                    ["fatal"] = issue.Fatal,
                });
            }

            node["checked"] = true;
            node["issueCount"] = issues.Count;
            node["issues"] = array;
            node["summary"] = issues.Count == 0
                ? $"清单与 {packages.Count} 个产物一致，没有缺失或改动"
                : $"发现 {issues.Count} 个问题，第一条：{issues[0].Message}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 清单坏了也照样出包：拿不到结论就写清原因，比整个诊断包失败有用。
            node["checked"] = false;
            node["reason"] = "清单读不了：" + ex.Message;
        }

        return node;
    }
}
