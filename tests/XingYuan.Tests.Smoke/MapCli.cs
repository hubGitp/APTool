using System.Text.Json;
using XingYuan.Core.Maps;

/// <summary>
/// 地图数据管线的命令行入口（2-1 / C1）。放在测试工程里，跟已有的 --eval-scenes / --bench-scenes 一致，
/// 不额外加一个 csproj。用法：
///   dotnet run --project tests/XingYuan.Tests.Smoke -c Release -- --map-import [--map-raw data/map/raw] [--map-out data/map] [--corrections data/map/corrections]
///   dotnet run --project tests/XingYuan.Tests.Smoke -c Release -- --map-convert [--src D:\星原地图助手\maps] [--out data/map/import] [--only 100,101] [--no-tiles]
///   dotnet run --project tests/XingYuan.Tests.Smoke -c Release -- --map-verify [--map-out data/map]
/// </summary>
internal static class MapCli
{
    public static int? TryRun(string[] args)
    {
        if (args.Contains("--map-import")) return Import(args);
        if (args.Contains("--map-convert")) return Convert(args);
        if (args.Contains("--map-verify")) return Verify(args);
        return null;
    }

    private static int Import(string[] args)
    {
        var rawRoot = Value(args, "--map-raw") ?? Path.Combine("data", "map", "raw");
        var outRoot = Value(args, "--map-out") ?? Path.Combine("data", "map");
        var corrections = Value(args, "--corrections") ?? Path.Combine(outRoot, "corrections");

        try
        {
            var results = MapImporter.Import(new MapImportRequest(rawRoot, outRoot, corrections));
            foreach (var result in results)
            {
                Console.WriteLine($"{result.Summary} → {result.OutputPath}（{result.Bytes} 字节，sha256 {result.Sha256[..12]}）");
                foreach (var warning in result.Warnings) Console.WriteLine($"  warn {warning}");
            }

            Console.WriteLine($"清单已写：{Path.Combine(outRoot, MapImporter.ManifestFileName)}");
            return MapImporter.Verify(outRoot).Count == 0 ? 0 : 1;
        }
        catch (MapSourceException ex)
        {
            Console.Error.WriteLine($"error:{ex.Code}: {ex.Origin}: {ex.Detail}");
            return 1;
        }
        catch (MapImportException ex)
        {
            Console.Error.WriteLine($"error:{ex.MapId} 校验未通过（{ex.Issues.Count} 条）");
            foreach (var issue in ex.Issues) Console.Error.WriteLine($"  {issue}");
            return 1;
        }
        catch (JsonException ex)
        {
            Console.Error.WriteLine($"error:bad-json: {ex.Message}");
            return 1;
        }
    }

    /// <summary>
    /// C1：把外部地图数据（meta/分类树/点位/瓦片）转成本程序的「地图包 + 展示层」双产物。
    /// 只读源目录，产物全部落在 --out 下（默认 data/map/import，已被 .gitignore 挡住）。
    /// </summary>
    private static int Convert(string[] args)
    {
        var source = Value(args, "--src");
        if (source is null)
        {
            Console.Error.WriteLine("error:missing-arg: --src: 缺少外部地图目录（--src <目录>）");
            return 2;
        }

        var outRoot = Value(args, "--out") ?? Path.Combine("data", "map", "import");
        var only = Value(args, "--only");
        var copyTiles = !args.Contains("--no-tiles");

        try
        {
            var result = MapConvert.Run(MapConvertRequest.Create(source, outRoot, only, copyTiles));
            foreach (var map in result.Maps)
            {
                Console.WriteLine(map.Summary);
                Console.WriteLine($"  展示层 → {map.DisplayPath}（{map.DisplayBytes} 字节）");
            }

            foreach (var imported in result.Imported)
            {
                Console.WriteLine($"{imported.Summary} → {imported.OutputPath}（{imported.Bytes} 字节，sha256 {imported.Sha256[..12]}）");
                foreach (var warning in imported.Warnings) Console.WriteLine($"  warn {warning}");
            }

            Console.WriteLine($"物料根目录：{result.RawRoot}");
            Console.WriteLine($"清单已写：{result.ManifestPath}");
            Console.WriteLine(result.IconSummary);
            var issues = MapImporter.Verify(outRoot);
            foreach (var issue in issues) Console.Error.WriteLine(issue.ToString());
            return issues.Count == 0 ? 0 : 1;
        }
        catch (MapSourceException ex)
        {
            Console.Error.WriteLine($"error:{ex.Code}: {ex.Origin}: {ex.Detail}");
            return 1;
        }
        catch (MapImportException ex)
        {
            Console.Error.WriteLine($"error:{ex.MapId} 校验未通过（{ex.Issues.Count} 条）");
            foreach (var issue in ex.Issues) Console.Error.WriteLine($"  {issue}");
            return 1;
        }
        catch (JsonException ex)
        {
            Console.Error.WriteLine($"error:bad-json: {ex.Message}");
            return 1;
        }
    }

    private static int Verify(string[] args)
    {
        var outRoot = Value(args, "--map-out") ?? Path.Combine("data", "map");
        var issues = MapImporter.Verify(outRoot);
        if (issues.Count == 0)
        {
            Console.WriteLine($"清单自检通过：{outRoot}");
            return 0;
        }

        foreach (var issue in issues) Console.Error.WriteLine(issue.ToString());
        return 1;
    }

    private static string? Value(string[] args, string name)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], name, StringComparison.Ordinal) && i + 1 < args.Length) return args[i + 1];
            if (args[i].StartsWith(name + "=", StringComparison.Ordinal)) return args[i][(name.Length + 1)..];
        }

        return null;
    }
}
