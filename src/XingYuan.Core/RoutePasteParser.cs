using System;
using System.Collections.Generic;
using System.Linq;

namespace MapApp;

public enum RoutePasteKind
{
    Empty,
    ShareCode,
    Susu,
    Unknown,
}

/// <summary>粘贴框解析结果：Kind + 规范化后的正文 + 给用户看的说明（Unknown/Empty 时有值）。</summary>
public readonly record struct RoutePasteInput(RoutePasteKind Kind, string Text, string Message)
{
    public bool Ok => Kind is RoutePasteKind.ShareCode or RoutePasteKind.Susu;
}

/// <summary>
/// 纯函数：判断粘贴进来的是分享码还是素素路线串。不碰磁盘、不碰 UI，测试可直接断言。
/// </summary>
public static class RoutePasteParser
{
    public const string UnknownMessage = "没认出这段内容：请粘贴 APBR1: 开头的分享码，或以 # 开头、用 | 分隔的素素路线串";
    public const string EmptyMessage = "还没粘贴内容";

    /// <summary>整段识别。分享码允许被换行/空格折断（粘贴自聊天框），素素串按原样保留。</summary>
    public static RoutePasteInput Classify(string? raw)
    {
        var text = (raw ?? "").Trim().TrimStart('\uFEFF').Trim();
        if (text.Length == 0) return new RoutePasteInput(RoutePasteKind.Empty, "", EmptyMessage);
        if (text.StartsWith("APBR1:", StringComparison.Ordinal) && LooksLikeShareCode(text))
            return new RoutePasteInput(RoutePasteKind.ShareCode, text, "");
        if (text.StartsWith('#') && text.Contains('|'))
            return new RoutePasteInput(RoutePasteKind.Susu, text, "");
        return new RoutePasteInput(RoutePasteKind.Unknown, text, UnknownMessage);
    }

    /// <summary>
    /// 多行输入里可能混着好几段：先整段试，失败再按空行切块逐块识别，
    /// 返回能认出来的条目 + 认不出来的行数（进预览提示）。
    /// </summary>
    public static List<RoutePasteInput> Split(string? raw, out int rejected)
    {
        rejected = 0;
        var whole = Classify(raw);
        var list = new List<RoutePasteInput>();
        if (whole.Ok) { list.Add(whole); return list; }
        if (whole.Kind == RoutePasteKind.Empty) return list;

        foreach (var block in (raw ?? "").Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
                     .SelectMany(b => b.Split("\r\n\r\n", StringSplitOptions.RemoveEmptyEntries)))
        {
            var one = Classify(block);
            if (one.Ok) list.Add(one);
            else if (one.Kind == RoutePasteKind.Unknown) rejected++;
        }
        return list;
    }

    /// <summary>分享码形态：APBR1: + base64url 字符（允许中间夹空白/换行）。</summary>
    public static bool LooksLikeShareCode(string text)
    {
        if (!text.StartsWith("APBR1:", StringComparison.Ordinal)) return false;
        var payload = text["APBR1:".Length..];
        bool any = false;
        foreach (var ch in payload)
        {
            if (char.IsWhiteSpace(ch)) continue;
            if (!(char.IsAsciiLetterOrDigit(ch) || ch == '-' || ch == '_')) return false;
            any = true;
        }
        return any;
    }
}