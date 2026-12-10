using System.Diagnostics;
using XingYuan.Core;
using XingYuan.Core.Overlay;

/// <summary>
/// 2-5 屏幕指引覆盖层的离线断言：世界→屏幕投影、视锥裁剪、投影/反投影互逆、DPI 缩放、覆盖层样式位。
/// 全部是纯数学与纯整数运算，不需要窗口、不需要游戏、不需要 WPF（覆盖层窗口本身在真机上验，见评审“未验证”）。
/// </summary>
public static class ProjectionAssertions
{
    private const int Width = ScreenProjection.ReferenceWidth;
    private const int Height = ScreenProjection.ReferenceHeight;

    public static void Run(Action<bool, string> check)
    {
        // 合成相机：站在原点、朝 +X、水平视场 60 度，也就是游戏里最常见的“平视看前方”。
        var camera = CameraPose.Create(0, 0, 0, 0);

        // 1. 正前方 10 米必须落在屏幕中心附近（水平方向误差 < 1% 视口宽）
        {
            var ahead = ScreenProjection.TryProject(camera, new Vec2(10, 0));
            var error = Math.Abs(ahead.ScreenX - Width / 2.0);
            check(ahead.Visible, $"正前方 10 米可见（screenX={ahead.ScreenX:F2}）");
            check(error < Width * 0.01, $"正前方 10 米落在屏幕中心附近（X 误差 {error:F3}px < {Width * 0.01:F1}px）");
            check(ahead.DistanceMeters > 9.9 && ahead.DistanceMeters < 10.2,
                $"距离读数合理（{ahead.DistanceMeters:F3}m，含 1.6m 眼高）");
            check(!ahead.Behind, "正前方的点不标 Behind");

            // 把俯仰角对到“目标正好压在视线中心”，X/Y 都要进中心 1px：
            // 这一条同时钉住竖直方向的公式（少了眼高就会整体偏到屏幕下半屏）。
            var pitch = -Math.Atan2(CameraPose.DefaultEyeHeightMeters, 10.0) * 180 / Math.PI;
            var centered = ScreenProjection.TryProject(CameraPose.Create(0, 0, 0, pitch), new Vec2(10, 0));
            check(centered.Visible
                  && Math.Abs(centered.ScreenX - Width / 2.0) < 1
                  && Math.Abs(centered.ScreenY - Height / 2.0) < 1,
                $"俯仰对准后目标压在视口正中（{centered.ScreenX:F2},{centered.ScreenY:F2}）");
        }

        // 2. 视场左右边界：±fov/2 的目标分别落在视口左右边缘，误差 < 1px
        {
            const double fov = 60;
            var edgeCamera = CameraPose.Create(0, 0, 0, 0, fov);
            var half = fov / 2 * Math.PI / 180;
            var left = ScreenProjection.TryProject(edgeCamera, new Vec2(10 * Math.Cos(half), 10 * Math.Sin(half)));
            var right = ScreenProjection.TryProject(edgeCamera, new Vec2(10 * Math.Cos(half), -10 * Math.Sin(half)));
            check(left.Visible && Math.Abs(left.ScreenX - 0) < 1,
                $"+fov/2 落在左边缘（screenX={left.ScreenX:F4}）");
            check(right.Visible && Math.Abs(right.ScreenX - Width) < 1,
                $"-fov/2 落在右边缘（screenX={right.ScreenX:F4}）");
        }

        // 3. 相机背后：Visible=false 且 Behind=true；只是超出视锥的点 Behind 必须是 false
        {
            var behind = ScreenProjection.TryProject(camera, new Vec2(-5, 0));
            check(!behind.Visible && behind.Behind, $"背后的点 Visible=false 且 Behind=true（{behind.Behind}）");

            var side = ScreenProjection.TryProject(camera, new Vec2(10 * Math.Cos(Math.PI / 3), 10 * Math.Sin(Math.PI / 3)));
            check(!side.Visible && !side.Behind, $"视锥外（60 度 &gt; fov/2=30）的点 Visible=false、Behind=false（visible={side.Visible} behind={side.Behind}）");

            // 视锥边缘之外一点点：角度 30.5 度，必须已经算“看不见”
            var justOutside = ScreenProjection.TryProject(camera, new Vec2(10 * Math.Cos(30.5 * Math.PI / 180), 10 * Math.Sin(30.5 * Math.PI / 180)));
            check(!justOutside.Visible, $"刚刚越过 fov/2 的点也判不可见（visible={justOutside.Visible}）");
        }

        // 4. 折线裁剪：从前方向背后穿过去的线段必须被切断，不能横跨整屏
        {
            var across = new[] { new Vec2(20, 0), new Vec2(10, 0), new Vec2(4, 0), new Vec2(-10, 0) };
            var clipped = ScreenProjection.ProjectPolyline(camera, across);
            var points = clipped.SelectMany(p => p.Points).ToArray();
            check(clipped.Count == 1, $"跨相机平面的折线只保留身前一段（{clipped.Count} 段）");
            check(points.Length >= 2, $"裁剪后仍有可画的点（{points.Length} 个）");
            check(points.All(p => Inside(p, 1.0) ), "裁剪后所有点都落在视口内");
            var boundary = points[^1];
            check(OnBorder(boundary, 1.0), $"末端贴住视口边界（{boundary.X:F3},{boundary.Y:F3}）");
            check(points.All(p => p.DistanceMeters > 0), "裁剪点的距离为正（不是 NaN/0）");

            // 反例：同一组点如果“不裁剪直接连”，会有一条从 (4,0) 连到 (-10,0) 的假线段；
            // 这里确认它不存在——折线末端的世界点必须在相机前方。
            check(points[^1].Y > Height / 2.0,
                $"远端在视口下半部（贴着底部边界，说明被下方的视锥面裁断，而不是穿到背后）（{points[^1].Y:F1}）");

            // 全部在背后的折线：一段都不该有
            var allBehind = ScreenProjection.ProjectPolyline(camera, new[] { new Vec2(-5, 0), new Vec2(-20, 0) });
            check(allBehind.Count == 0, $"整条都在背后时输出为空（{allBehind.Count} 段）");

            // 全部在身前的折线：应该是一整段，点数与原折线一致
            var ahead = ScreenProjection.ProjectPolyline(camera, new[]
            {
                new Vec2(8, -2), new Vec2(14, 1), new Vec2(20, -3),
            });
            check(ahead.Count == 1 && ahead[0].Points.Count == 3, $"身前折线不被无谓地拆段（{ahead.Count} 段 / {ahead[0].Points.Count} 点）");
        }

        // 5. 投影 → 反投影互逆（固定种子的样本点，误差 < 1e-6）
        {
            var inverseCamera = CameraPose.Create(12.5, -7.25, 17, -25, 70);
            var random = new Random(20240517);
            var worst = 0.0;
            var hits = 0;
            for (var i = 0; i < 24; i++)
            {
                var screenX = 100 + random.NextDouble() * (Width - 200);
                var screenY = Height * 0.55 + random.NextDouble() * (Height * 0.4);
                if (!ScreenProjection.TryUnprojectGround(inverseCamera, screenX, screenY, out var world)) continue;

                var back = ScreenProjection.TryProject(inverseCamera, world);
                if (!back.Visible) continue;
                hits++;
                worst = Math.Max(worst, Math.Max(Math.Abs(back.ScreenX - screenX), Math.Abs(back.ScreenY - screenY)));
            }

            check(hits >= 20, $"反投影样本命中地面（{hits}/24）");
            check(worst < 1e-6, $"投影/反投影互逆，最大误差 {worst:E2}px &lt; 1e-6");

            // 方向向量的基本性质：单位长度，且与相机朝向一致
            var forward = ScreenProjection.UnprojectDirection(CameraPose.Create(0, 0, 0, 0), Width / 2.0, Height / 2.0);
            check(Math.Abs(forward.Length - 1) < 1e-9, $"反投影方向是单位向量（{forward.Length:F12}）");
            check(Math.Abs(forward.Planar.X - 1) < 1e-9 && Math.Abs(forward.Planar.Y) < 1e-9,
                $"视口正中的方向就是相机朝向（{forward.Planar.X:F9},{forward.Planar.Y:F9}）");
        }

        // 6. DPI 缩放：1.0 / 1.25 / 1.5 下投影位置严格成比例
        {
            var target = new Vec2(18, 3.5);
            var basePose = CameraPose.Create(0, 0, -12, -8, 65);
            var at100 = ScreenProjection.TryProject(basePose with { DpiScale = 1.0 }, target);
            var at125 = ScreenProjection.TryProject(basePose with { DpiScale = 1.25 }, target);
            var at150 = ScreenProjection.TryProject(basePose with { DpiScale = 1.5 }, target);
            check(at100.Visible && at125.Visible && at150.Visible, "三种 DPI 下目标都可见");
            check(Math.Abs(at125.ScreenX - at100.ScreenX * 1.25) < 1e-9 && Math.Abs(at125.ScreenY - at100.ScreenY * 1.25) < 1e-9,
                $"125% 位置按 1.25 倍缩放（{at100.ScreenX:F3} → {at125.ScreenX:F3}）");
            check(Math.Abs(at150.ScreenX - at100.ScreenX * 1.5) < 1e-9 && Math.Abs(at150.ScreenY - at100.ScreenY * 1.5) < 1e-9,
                $"150% 位置按 1.5 倍缩放（{at100.ScreenX:F3} → {at150.ScreenX:F3}）");
            check(Math.Abs(at100.DistanceMeters - at150.DistanceMeters) < 1e-9, "DPI 不改变真实距离");

            // 反投影吃的是设备像素，缩放后仍要落到同一个世界点
            var ground100 = ScreenProjection.TryUnprojectGround(basePose with { DpiScale = 1.0 }, at100.ScreenX, at100.ScreenY, out var world100);
            var ground150 = ScreenProjection.TryUnprojectGround(basePose with { DpiScale = 1.5 }, at150.ScreenX, at150.ScreenY, out var world150);
            check(ground100 && ground150 && Vec2.Distance(world100, world150) < 1e-6,
                $"150% 下反投影落到同一个世界点（偏差 {Vec2.Distance(world100, world150):E2}m）");
        }

        // 7. 非法相机参数必须被拒绝，而不是算出乱码坐标
        {
            check(!ScreenProjection.TryValidate(camera with { FovDegrees = 0 }, out var fovError) && fovError == "fov-out-of-range",
                $"视场角为 0 被拒绝（{fovError}）");
            check(!ScreenProjection.TryValidate(camera with { ViewportWidth = 0 }, out var viewportError) && viewportError == "viewport-empty",
                $"空视口被拒绝（{viewportError}）");
            check(!ScreenProjection.ProjectPolyline(camera with { DpiScale = 0 }, new[] { new Vec2(1, 0), new Vec2(2, 0) }).Any(),
                "DPI 非法时折线投影直接返回空");
        }

        // 8. 覆盖层样式纯函数：鼠标穿透 + 采集隐身请求的标志位组合
        {
            var full = OverlayWindowStyles.For(clickThrough: true, noActivate: true);
            check((full & OverlayWindowStyles.WsExTransparent) != 0, $"鼠标穿透位已置（0x{full:X8}）");
            check((full & OverlayWindowStyles.WsExNoActivate) != 0, "不抢焦点位已置");
            check((full & OverlayWindowStyles.WsExLayered) != 0, "分层位已置（采集隐身的前提）");
            check((full & OverlayWindowStyles.WsExToolWindow) != 0, "工具窗口位已置（不进任务栏/Alt+Tab）");
            check(full == (OverlayWindowStyles.WsExLayered | OverlayWindowStyles.WsExToolWindow
                           | OverlayWindowStyles.WsExTransparent | OverlayWindowStyles.WsExNoActivate),
                "四个标志不多不少");

            var plain = OverlayWindowStyles.For(clickThrough: false, noActivate: false);
            check(plain == (OverlayWindowStyles.WsExLayered | OverlayWindowStyles.WsExToolWindow),
                $"两个开关都关时只剩分层 + 工具窗口（0x{plain:X8}）");
            check((OverlayWindowStyles.For(true, false) & OverlayWindowStyles.WsExNoActivate) == 0,
                "clickThrough 单独打开时不会顺手打开 noActivate（各开关互不串台）");

            // 合并而不是覆盖：WPF 自己的位不能被抹掉
            var merged = OverlayWindowStyles.Merge(0x00080000, full);
            check((merged & 0x00080000) != 0 && (merged & OverlayWindowStyles.WsExTransparent) != 0,
                "样式按位或合并，原有位保留");

            check(OverlayWindowStyles.WdaExcludeFromCapture == 0x11, $"WDA_EXCLUDEFROMCAPTURE 常量 = 0x11（0x{OverlayWindowStyles.WdaExcludeFromCapture:X}）");
            check(OverlayWindowStyles.AffinityFor(true) == 0x11 && OverlayWindowStyles.AffinityFor(false) == 0,
                "隐身开关映射到 0x11 / 0");

            var ok = OverlayWindowStyles.ResolveCaptureAffinity(true, true, 0);
            var failed = OverlayWindowStyles.ResolveCaptureAffinity(true, false, 87);
            var noWindow = OverlayWindowStyles.ResolveCaptureAffinity(false, false, 0);
            check(ok.Excluded && !ok.Degraded && ok.Reason == "capture-excluded", $"成功时不算降级（{ok.Reason}）");
            check(!failed.Excluded && failed.Degraded && failed.Reason == "capture-affinity-failed:0x57",
                $"SetWindowDisplayAffinity 失败时降级并留痕（{failed.Reason}）");
            check(!noWindow.Excluded && noWindow.Degraded && noWindow.Reason == "capture-affinity-no-hwnd",
                $"没有窗口句柄时也留痕（{noWindow.Reason}）");
        }

        // 9. 性能：200 点折线投影必须远低于 1ms（覆盖层不能拖帧率）
        {
            var route = new List<Vec2>(200);
            for (var i = 0; i < 200; i++)
            {
                var angle = i * 0.05;
                route.Add(new Vec2(Math.Cos(angle) * 30, Math.Sin(angle) * 30));
            }

            var benchCamera = CameraPose.Create(0, 0, 0, -6, 60);
            for (var i = 0; i < 20; i++) _ = ScreenProjection.ProjectPolyline(benchCamera, route);

            var watch = Stopwatch.StartNew();
            const int rounds = 200;
            for (var i = 0; i < rounds; i++) _ = ScreenProjection.ProjectPolyline(benchCamera, route);
            watch.Stop();
            var perCall = watch.Elapsed.TotalMilliseconds / rounds;
            check(perCall < 1.0, $"200 点折线投影 {perCall:F4}ms &lt; 1ms 预算");
            check(ScreenProjection.ProjectPolyline(benchCamera, route).Count >= 1, "性能样本本身确实投影出了折线（否则计时没有意义）");
        }
    }

    private static bool Inside(ScreenVertex point, double tolerance)
        => point.X >= -tolerance && point.X <= Width + tolerance
           && point.Y >= -tolerance && point.Y <= Height + tolerance;

    /// <summary>端点是否贴住视口四条边之一（裁剪点必须恰好落在边界上）。</summary>
    private static bool OnBorder(ScreenVertex point, double tolerance)
        => Math.Abs(point.X) <= tolerance
           || Math.Abs(point.X - Width) <= tolerance
           || Math.Abs(point.Y) <= tolerance
           || Math.Abs(point.Y - Height) <= tolerance;
}
