using System.Windows.Media;

namespace XingYuan.App.Pages;

/// <summary>
/// 点位列表里的一行（绑定源）。
/// 显示用的文字与小图都在第一次被排版到（或被绑定读到）时才算：列表虚拟化之后只有
/// 可见的几十行会真的取值，几千个点位不必先拼一遍文字、读一遍图标。
/// </summary>
public sealed class MapPointItem
{
    private readonly Func<ImageSource?> _icon;
    private readonly Func<string> _subtitle;
    private bool _iconLoaded;
    private ImageSource? _iconValue;
    private string? _subtitleValue;

    public MapPointItem(
        string id,
        string title,
        string typeName,
        Func<ImageSource?> icon,
        Func<string> subtitle)
    {
        Id = id;
        Title = title;
        TypeName = typeName;
        _icon = icon;
        _subtitle = subtitle;
    }

    /// <summary>点位 id：列表、画布、详情共用同一个选中口径。</summary>
    public string Id { get; }

    /// <summary>点位名（展示层里有名字就用展示层的）。</summary>
    public string Title { get; }

    /// <summary>行内小标签：传送点 / 点位。</summary>
    public string TypeName { get; }

    /// <summary>分类小图（18 像素摆放）；没有图标集时为空。</summary>
    public ImageSource? Icon
    {
        get
        {
            if (_iconLoaded) return _iconValue;
            _iconValue = _icon();
            _iconLoaded = true;
            return _iconValue;
        }
    }

    /// <summary>没有小图时行内不占位（模板按这个收起图片、补回左边距）。</summary>
    public bool HasIcon => Icon is not null;

    /// <summary>分类 · 坐标 · 高度分层，第一次读到时算一次。</summary>
    public string Subtitle => _subtitleValue ??= _subtitle();
}
