namespace XingYuan.Core.Tasks;

/// <summary>
/// 选项选择口径：**只按位置，不猜语义**（没有 OCR 就不假装懂文本）。
/// <c>first</c> 取最靠上的一行，<c>nth:N</c> 取第 N 个存在的行（1 基）。
/// </summary>
public readonly record struct DialogChoice(bool UseNth, int Index)
{
    public static readonly DialogChoice First = new(false, 0);

    public string Text => UseNth ? $"nth:{Index}" : "first";

    public static bool TryParse(string? text, out DialogChoice choice)
    {
        choice = First;
        if (string.IsNullOrWhiteSpace(text)) return true;

        var value = text.Trim();
        if (string.Equals(value, "first", StringComparison.OrdinalIgnoreCase)) return true;

        const string Prefix = "nth:";
        if (!value.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) return false;
        if (!int.TryParse(value[Prefix.Length..], out var index) || index < 1 || index > 40) return false;

        choice = new DialogChoice(true, index);
        return true;
    }
}

/// <summary>
/// 剧情跳过的确定性参数。每一项都是「上限/闸门」，没有「猜多久」的余量：
/// 点太快会刷爆输入（也可能连点两个选项），点太慢会错过剧情页，所以全部写死默认值并做钳制。
/// </summary>
public sealed record DialogLimits(
    int MaxClicks = 200,
    int DelayMs = 400,
    int RetryMs = 3000,
    int MaxRetries = 2,
    int IdleFinishMs = 6000,
    int MaxDurationMs = 900000,
    int ConfirmTimeoutMs = 12000)
{
    /// <summary>全局点击冷却下限：一次决策到下一次点击之间至少 400ms（不变式 19）。</summary>
    public const int MinDelayMs = 400;

    /// <summary>同页补点最小间隔：点一下没生效时，隔 3s 再补，最多补 2 次。</summary>
    public const int MinRetryMs = 1000;

    public const int MaxClicksCap = 2000;

    public DialogLimits Normalized()
    {
        var retryMs = Math.Max(RetryMs, MinRetryMs);
        var retries = Math.Clamp(MaxRetries, 0, 5);
        return this with
        {
            MaxClicks = Math.Clamp(MaxClicks, 0, MaxClicksCap),
            DelayMs = Math.Max(DelayMs, MinDelayMs),
            RetryMs = retryMs,
            MaxRetries = retries,
            IdleFinishMs = Math.Max(IdleFinishMs, 500),
            MaxDurationMs = Math.Max(MaxDurationMs, 1000),
            // 补点窗口（首次点击 + 全部补点）再留 1s 余量：比它短会把“还在补点”的页面提前判死。
            ConfirmTimeoutMs = Math.Max(ConfirmTimeoutMs, retryMs * (retries + 1) + 1000),
        };
    }
}
