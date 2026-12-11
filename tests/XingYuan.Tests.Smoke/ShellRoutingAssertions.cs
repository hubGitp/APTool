using XingYuan.Core.Hosting;

/// <summary>
/// 壳层 WndProc 钩子的消息派发断言：钩子收到的 lParam 只有在 WM_GETMINMAXINFO 上才是 MINMAXINFO 指针。
/// 2026-12-11 的启动即崩溃就是漏了这条判据（把任意消息的 lParam 都当结构体解引用），
/// 这里直接穷举断言生产用的 <see cref="ShellWindowMessages.Classify"/> / <see cref="ShellWindowMessages.MarksHandled"/>：
/// 除 0x0024 外任何消息都不得进「改 MINMAXINFO」分支，旁路消息也绝不能把 handled 置真（置真会让 WPF 吞掉绘制与输入）。
/// 断言与钩子共用同一份实现，钩子退化时这里会红。
/// </summary>
internal static class ShellRoutingAssertions
{
    public static void Run(Action<bool, string> check)
    {
        const int First = 0x0000;
        const int Last = 0x0400;

        check(ShellWindowMessages.WmGetMinMaxInfo == 0x0024 && ShellWindowMessages.WmHotkey == 0x0312,
            $"消息常量与 Win32 一致（WM_GETMINMAXINFO=0x{ShellWindowMessages.WmGetMinMaxInfo:X4}，WM_HOTKEY=0x{ShellWindowMessages.WmHotkey:X4}）");

        check(ShellWindowMessages.Classify(0x0024) == ShellWindowRoute.MaximizeInfo
              && ShellWindowMessages.Classify(0x0312) == ShellWindowRoute.Hotkey,
            "两条已知消息各自派发到最大化约束分支与热键分支");

        // 穷举：0x0000–0x0400 里进「改 MINMAXINFO」分支的只有 0x0024 一条。
        var maxInfoHits = new List<int>();
        var hotkeyHits = new List<int>();
        var noneHits = new List<int>();
        for (var msg = First; msg <= Last; msg++)
        {
            switch (ShellWindowMessages.Classify(msg))
            {
                case ShellWindowRoute.MaximizeInfo: maxInfoHits.Add(msg); break;
                case ShellWindowRoute.Hotkey: hotkeyHits.Add(msg); break;
                default: noneHits.Add(msg); break;
            }
        }

        check(maxInfoHits.Count == 1 && maxInfoHits[0] == 0x0024,
            $"只有 WM_GETMINMAXINFO 会写 MINMAXINFO（命中 {maxInfoHits.Count} 条：{Describe(maxInfoHits)}）");

        check(hotkeyHits.Count == 1 && hotkeyHits[0] == 0x0312,
            $"只有 WM_HOTKEY 会触发启动游戏（命中 {hotkeyHits.Count} 条：{Describe(hotkeyHits)}）");

        check(noneHits.Count == Last - First + 1 - 2,
            $"其余 {Last - First + 1 - 2} 条消息全部旁路（实际 {noneHits.Count} 条）");

        // 启动期首批消息：lParam 是 0 或别的含义，一条都不许进结构体解引用，也不许吃掉消息。
        int[] startup =
        [
            0x0000, // WM_NULL
            0x0005, // WM_SIZE
            0x0006, // WM_ACTIVATE
            0x0007, // WM_SETFOCUS
            0x000F, // WM_PAINT
            0x0047, // WM_WINDOWPOSCHANGED
            0x0081, // WM_NCCREATE
            0x0083, // WM_NCCALCSIZE
        ];
        var leaked = new List<string>();
        foreach (var msg in startup)
        {
            var route = ShellWindowMessages.Classify(msg);
            if (route != ShellWindowRoute.None || ShellWindowMessages.MarksHandled(route))
            {
                leaked.Add($"0x{msg:X4}→{route}");
            }
        }

        check(leaked.Count == 0,
            $"启动期消息一律旁路且不吃消息（越界 {leaked.Count} 条：{(leaked.Count == 0 ? "无" : string.Join(",", leaked))}）");

        // 旁路必须不置 handled：置真会让 WPF 吞掉全部绘制与输入，进程活着但窗口不出内容。
        var wronglyHandled = new List<string>();
        for (var msg = First; msg <= Last; msg++)
        {
            var route = ShellWindowMessages.Classify(msg);
            if (ShellWindowMessages.MarksHandled(route) != (route != ShellWindowRoute.None))
            {
                wronglyHandled.Add($"0x{msg:X4}");
            }
        }

        check(wronglyHandled.Count == 0,
            $"handled 只在两个已知分支置真（错置 {wronglyHandled.Count} 条：{(wronglyHandled.Count == 0 ? "无" : string.Join(",", wronglyHandled))}）");

        check(ShellWindowMessages.MarksHandled(ShellWindowRoute.Hotkey) && ShellWindowMessages.MarksHandled(ShellWindowRoute.MaximizeInfo),
            "热键与最大化约束两条分支都会吃掉消息（热键不被别的处理抢、最大化仍由我们写回）");

        check(!ShellWindowMessages.MarksHandled(ShellWindowRoute.None),
            "旁路分支不吃消息");

        // 邻号：0x0023 / 0x0025 / 0x0311 / 0x0313 都不许命中。
        int[] neighbors = [0x0023, 0x0025, 0x0311, 0x0313];
        var neighborHits = new List<int>();
        foreach (var msg in neighbors)
        {
            if (ShellWindowMessages.Classify(msg) != ShellWindowRoute.None) neighborHits.Add(msg);
        }

        check(neighborHits.Count == 0,
            $"WM_GETMINMAXINFO 与 WM_HOTKEY 的邻号都旁路（命中 {Describe(neighborHits)}）");

        check(ShellWindowMessages.IsMaximizeInfo(0x0024) && !ShellWindowMessages.IsMaximizeInfo(0x0312)
              && ShellWindowMessages.IsHotkey(0x0312) && !ShellWindowMessages.IsHotkey(0x0024),
            "便捷谓词与派发裁决同源（IsMaximizeInfo / IsHotkey 不各判一套）");
    }

    private static string Describe(List<int> messages)
    {
        if (messages.Count == 0) return "无";
        var shown = string.Join(",", messages.GetRange(0, Math.Min(8, messages.Count)).ConvertAll(m => "0x" + m.ToString("X4")));
        return messages.Count > 8 ? $"{shown}…（共 {messages.Count} 条）" : shown;
    }
}
