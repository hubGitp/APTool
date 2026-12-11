namespace XingYuan.Core.Gacha;

/// <summary>
/// 截图识别适配（3-4「2D OCR 适配」）：先由 <see cref="GachaImageProbe"/> 把图片本身查干净，
/// 再把文件交给隔离子进程里的识别引擎（<see cref="OcrHostRunner"/>）。
///
/// <para>
/// 输入只认 PNG / JPEG，按文件头魔数判、不看扩展名：把 .jpg 改名成 .png 不该改变处置结果。
/// 图片限额用 <see cref="GachaLimits"/> 的常量（20 MiB / 2000 万像素），超了整体拒绝，不静默缩图——
/// 缩小后的截图会让识别率掉到无法解释的程度。
/// </para>
///
/// <para>
/// 识别结果一律是「候选文本」：计划 3-4 要求所有 OCR 批次先人工复核再入库，
/// 这里不做任何字段猜测，也不把置信度低的行悄悄丢掉。
/// </para>
///
/// <para>
/// 具名原因：<c>ocr-image-*</c>（见 <see cref="GachaImageProbe"/>）/ <c>ocr-unavailable</c>（找不到引擎）/
/// <c>ocr-model-missing</c>（tessdata 缺 chi_sim、eng）/ <c>ocr-timeout</c> / <c>ocr-cancelled</c> /
/// <c>ocr-failed:&lt;exit&gt;</c> / <c>ocr-empty</c>（识别出空白）。
/// </para>
/// </summary>
public static class GachaOcr
{
    /// <summary>单张上限 20 秒。</summary>
    public static readonly TimeSpan RecognizeTimeout = OcrHostRunner.DefaultTimeout;

    /// <summary>识别语言：简中 + 英（与 <c>data/ocr/manifest.json</c> 记的模型一致）。</summary>
    public const string Languages = "chi_sim+eng";

    /// <summary>引擎跑通但输出为空。</summary>
    public const string ReasonEmpty = "ocr-empty";

    /// <summary>
    /// 识别一张截图。<paramref name="dataRoot"/> 是数据根（找 <c>ocr/tesseract</c> 与 <c>ocr/tessdata</c>）。
    /// 成功返回 <c>true</c> 并给出去尾空白的文本；失败返回 <c>false</c> 并给具名原因，绝不抛异常。
    /// </summary>
    public static bool TryRecognize(
        string imagePath, string dataRoot, out string text, out string? reason, CancellationToken cancellationToken = default)
        => TryRecognize(imagePath, dataRoot, pathOverride: null, out text, out reason, cancellationToken);

    /// <summary>
    /// 同上，但可以钉死引擎搜索路径：<paramref name="pathOverride"/> 非 <c>null</c> 时只按它找
    /// （空串＝强制当作「机器上没装 tesseract」，测试与诊断用）。
    /// </summary>
    public static bool TryRecognize(
        string imagePath,
        string dataRoot,
        string? pathOverride,
        out string text,
        out string? reason,
        CancellationToken cancellationToken = default)
    {
        text = string.Empty;
        reason = null;

        // 先查图片再看引擎：超限/格式不对与「本机没装识别引擎」是两件事，原因要能给对人。
        if (!GachaImageProbe.TryReadInfo(imagePath, out _, out _, out reason)) return false;

        var binary = OcrHostRunner.Locate(dataRoot, pathOverride);
        if (binary is null)
        {
            reason = OcrHostRunner.ReasonUnavailable;
            return false;
        }

        string? tessdata = null;
        if (OcrHostRunner.IsBundled(binary, dataRoot))
        {
            // 只有用随包二进制时才要求随包模型：用本机 PATH 上的 tesseract 时，模型是它自己那份。
            if (OcrHostRunner.MissingModel(dataRoot) is not null)
            {
                reason = OcrHostRunner.ReasonModelMissing;
                return false;
            }

            tessdata = OcrHostRunner.TessdataDirectory(dataRoot);
        }

        var arguments = new List<string>(8) { imagePath, "stdout", "-l", Languages };
        if (tessdata is not null)
        {
            arguments.Add("--tessdata-dir");
            arguments.Add(tessdata);
        }

        var run = OcrHostRunner.Run(binary, arguments, RecognizeTimeout, cancellationToken);
        if (!run.Ok)
        {
            reason = run.Reason ?? "ocr-failed";
            return false;
        }

        var recognized = run.Output.Trim();
        if (recognized.Length == 0)
        {
            reason = ReasonEmpty;
            return false;
        }

        text = recognized;
        return true;
    }
}
