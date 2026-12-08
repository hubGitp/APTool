using System.Globalization;
using System.Text.Json.Nodes;
using XingYuan.Core.Frames;

namespace XingYuan.Core.Capture;

/// <summary>
/// `SetConfig` 的解析与校验：把 JSON 补丁叠加到当前配置上，非法值一律拒绝而不是静默取默认。
/// 之前的实现只写一行日志 “config update accepted”，配置根本没生效（评审遗留 0-2 缺口）。
/// 允许的键：targetFps(1–120)、captureMode("BitBlt"/"Wgc")、region({x,y,w,h}|null)。
/// </summary>
public static class CaptureConfig
{
    public static bool TryApply(JsonNode? patch, CaptureOptions current, out CaptureOptions next, out string error)
    {
        next = current;
        error = string.Empty;
        if (patch is not JsonObject obj)
        {
            error = "config-not-object";
            return false;
        }

        if (obj.TryGetPropertyValue("targetFps", out var fpsNode) && fpsNode is not null)
        {
            if (!int.TryParse(fpsNode.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var fps)
                || fps is < 1 or > 120)
            {
                error = "targetFps-out-of-range";
                return false;
            }

            next = next with { TargetFps = fps };
        }

        if (obj.TryGetPropertyValue("captureMode", out var modeNode) && modeNode is not null)
        {
            var mode = modeNode.ToString();
            if (!Enum.TryParse<CaptureMode>(mode, ignoreCase: true, out var parsed)
                || parsed == CaptureMode.Replay) // 回放不是“采集模式”，只能由 replay 命令进入
            {
                error = $"captureMode-invalid:{mode}";
                return false;
            }

            next = next with { Mode = parsed };
        }

        if (obj.ContainsKey("region"))
        {
            var regionNode = obj["region"];
            if (regionNode is null)
            {
                next = next with { Region = null };
            }
            else
            {
                if (!TryReadRect(regionNode, out var rect))
                {
                    error = "region-invalid";
                    return false;
                }

                next = next with { Region = rect };
            }
        }

        if (obj.ContainsKey("outputFormat"))
        {
            var formatNode = obj["outputFormat"];
            var format = formatNode?.ToString();
            if (format is null || !Enum.TryParse<PixelFormat>(format, ignoreCase: true, out var parsedFormat)
                || parsedFormat == PixelFormat.Gray8)
            {
                error = $"outputFormat-invalid:{format}";
                return false;
            }

            next = next with { OutputFormat = parsedFormat };
        }

        if (obj.TryGetPropertyValue("framePoolSize", out var poolNode) && poolNode is not null)
        {
            if (!int.TryParse(poolNode.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pool)
                || pool is < 2 or > 4)
            {
                error = "framePoolSize-out-of-range";
                return false;
            }

            next = next with { FramePoolSize = pool };
        }

        // TargetFps / Region / 输出格式 / 帧池之外没识别的键：明确报错，避免“以为改了其实没改”。
        foreach (var pair in obj)
        {
            if (pair.Key is "targetFps" or "captureMode" or "region" or "outputFormat" or "framePoolSize") continue;
            error = $"unknown-key:{pair.Key}";
            return false;
        }

        return true;
    }

    private static bool TryReadRect(JsonNode node, out RectI rect)
    {
        rect = RectI.Empty;
        if (node is not JsonObject o) return false;

        if (!TryInt(o, "x", out var x) || !TryInt(o, "y", out var y)
            || !TryInt(o, "w", out var w) || !TryInt(o, "h", out var h)) return false;
        if (w <= 0 || h <= 0) return false;

        rect = new RectI(x, y, w, h);
        return true;
    }

    private static bool TryInt(JsonNode obj, string key, out int value)
    {
        value = 0;
        var node = obj[key];
        return node is not null
               && int.TryParse(node.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }
}
