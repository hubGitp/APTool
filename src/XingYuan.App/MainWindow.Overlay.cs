using System;
using System.Diagnostics;
using System.IO;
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
            if (_overlay.Toggle(_identity.RegionId))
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

    /// <summary>切换档案时收掉覆盖层：只关不建，避免又把窗口开出来。</summary>
    private void CloseGuidanceOverlay() => _overlay.Close();

    /// <summary>把覆盖层的创建/关闭收在一处，避免主窗口里散落 try/catch 与判空。</summary>
    private sealed class GuidanceOverlayHandle
    {
        private Overlay.GuidanceOverlay? _window;

        /// <summary>色板所在的产品根（与补丁工具、日志同源：%LOCALAPPDATA%\XingYuan）。</summary>
        private static readonly string ProductRoot =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XingYuan");

        public bool Toggle(string regionId)
        {
            if (_window is { IsVisible: true })
            {
                _window.Close();
                _window = null;
                return false;
            }

            if (_window is null)
            {
                _window = new Overlay.GuidanceOverlay();
                _window.Warning += message => Debug.WriteLine($"[overlay] {message}");
                // 3-5：按当前服区取可选色板；缺失/不合法都回落内置令牌色（AdoptPalette 里留具名日志）。
                _window.AdoptPalette(ProductRoot, regionId);
            }

            _window.Show();
            return true;
        }

        /// <summary>当前是否显示（弹层开关与 Ctrl+G 共用同一事实源）。</summary>
        public bool IsShown => _window is { IsVisible: true };
        /// <summary>只关不开：换档案时要确保没有残留的顶层窗口。</summary>
        public void Close()
        {
            if (_window is not { IsVisible: true }) return;
            _window.Close();
            _window = null;
        }
    }
}