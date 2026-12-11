using System.Windows.Media;
using XingYuan.Core.Visual;

namespace XingYuan.App.Overlay;

/// <summary>
/// 3-5：把经 <see cref="PaletteCatalog"/> 校验过的可选色板翻成覆盖层画笔。
/// <para>
/// 只覆盖三个「身份色」（强调 / 金 / 粉），可读性用的中性色仍取 Themes/Tokens.xaml：
/// 色板是用户自带素材，不能让一份配色把「目标在背后」那行字变成看不清的颜色。
/// </para>
/// </summary>
internal static class PaletteBrushSource
{
    /// <summary>没有色板、或色板长度不对时返回 null，调用方回落内置资源画笔。</summary>
    public static (Brush Accent, Brush Gold, Brush Pink)? Build(byte[]? palette)
    {
        if (palette is null) return null;
        if (!TryBrush(palette, PaletteCatalog.SlotAccent, out var accent) || accent is null) return null;

        TryBrush(palette, PaletteCatalog.SlotGold, out var gold);
        TryBrush(palette, PaletteCatalog.SlotPink, out var pink);
        return (accent, gold ?? accent, pink ?? accent);
    }

    /// <summary>读一个语义槽并冻成画笔；槽位越界或像素全透明都算「这个槽没填」。</summary>
    private static bool TryBrush(byte[] palette, int slot, out Brush? brush)
    {
        brush = null;
        if (!PaletteCatalog.TryReadSlot(palette, slot, out var r, out var g, out var b, out var a)) return false;

        // 全透明像素画出来是一条看不见的线，比没色板更糟；这里按不透明处理并在预览里能看出来。
        var opacity = a == 0 ? 1.0 : a / 255.0;
        var solid = new SolidColorBrush(Color.FromRgb(r, g, b)) { Opacity = opacity };
        solid.Freeze();
        brush = solid;
        return true;
    }
}
