using System.Diagnostics;
using System.Windows;

namespace XingYuan.App;

/// <summary>
/// 2-5 屏幕指引覆盖层的窗口侧入口：Ctrl+G 开关。
/// 覆盖层是独立顶层窗口，不走主窗口的可视树；这里只负责创建/关闭，投影与绘制在 Overlay 里。
/// </summary>
public partial class MainWindow
{
    private GuidanceOverlayHandle _overlay = new();

    /// <summary>开关覆盖层。任何失败都只留痕，绝不能因为覆盖层把主窗口带崩。</summary>
    private void ToggleGuidanceOverlay()
    {
        try
        {
            if (_overlay.Toggle())
            {
                Debug.WriteLine("[overlay] 指引覆盖层已显示");
            }
            else
            {
                Debug.WriteLine("[overlay] 指引覆盖层已关闭");
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[overlay] 覆盖层打开失败，忽略：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>把覆盖层的创建/关闭收在一处，避免主窗口里散落 try/catch 与判空。</summary>
    private sealed class GuidanceOverlayHandle
    {
        private Overlay.GuidanceOverlay? _window;

        public bool Toggle()
        {
            if (_window is { IsVisible: true })
            {
                _window.Close();
                _window = null;
                return false;
            }

            _window ??= new Overlay.GuidanceOverlay();
            _window.Warning += message => Debug.WriteLine($"[overlay] {message}");
            _window.Show();
            return true;
        }
    }
}