# AGENTS.md — 星原助手 AI 代理工作规则

本文件对本仓库内所有 AI 编码代理生效。目的：避免出现
`Stopped after 3 failed Edit attempts on <path>` / `INVALID_ARGUMENT` 这类
「同一文件连续编辑失败被熔断」的事故。

## 1. 编辑纪律（最重要）

- **同一文件、同一轮对话最多一次写入。** 每次写入成功后必须重新 Read 该文件拿到新锚点
  再改，不得复用上一次 Read 的 tag 或行号。
- **禁止用行号范围做批量删除。** `Themes/*.xaml` 等资源字典文件，改动超过 3 处时一律走
  「Read 全文 → 生成完整新内容 → 整文件重写」，不要连发几十次 `CUT N.=M`。
  原因：行号型编辑每次写入都会让后续行号漂移，漂移累积后提交的范围会指向错误位置或
  超出文件长度，直接被判参数非法（`INVALID_ARGUMENT`）。
- **失败一次就必须换策略。** 任何 Edit 失败后不得原样重发同一载荷；先 Read 实时文件，
  再缩小范围或改为整文件重写。确定性参数错误重试多少次都不会成功。
- **不要顺手重排文件。** 不合并 XML 声明与 `<ResourceDictionary>` 开标签，不删 BOM，
  不批量调整缩进与空白；这类「看起来无害」的整文件替换会让此前所有行号快照同时失效。
- **写入前自检语法**：带正文行的 `PUT N.=M:` 必须带行尾冒号；不要夹带 `-` 上下文行；
  行号上限不得超过实时文件行数。

## 2. 改动后必须验证

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/verify-themes.ps1
```

该脚本检查：XAML 格式良好、`x:Key` 定义与 `StaticResource`/`DynamicResource` 引用零悬空、
同文件重复键、文件头是否被压扁、换行是否统一 LF，以及主题文件相对 HEAD 是否出现疑似批量误删。

改到 `src/XingYuan.App/Themes/` 下任何文件后，必须零 ERROR 才能收工。

## 3. 提交前

- `git status` 确认暂存内容只含本次改动，不要顺手提交他人未完成的改动。
- 主题类改动提交前跑 `dotnet build XingYuan.slnx`，确认 XAML 能编译。
- 大批量改动前先 `git stash` 或提交一个可回滚的基线。

## 4. 页面新增与修改规则

界面是产品脸面。**新增或修改任何页面（`src/XingYuan.App/Pages/*.xaml`、`MainWindow.xaml`）都按下面两条办**，
评审时也按这两条挑刺。

1. **样式必须统一。** 颜色/画刷、字体、图标几何只取 `src/XingYuan.App/Themes/Tokens.xaml` 里的键；
   按钮/卡片/列表/滚动条等控件样式取 `Themes/Controls.xaml`；页面级样式（Hero、角标、图标砖、卡片）
   取 `Themes/Pages.xaml`。页面 XAML 里**不准写裸色值**（`#RRGGBB`）、不准随手给 `FontSize`/`CornerRadius`
   造新值、不准自造一套间距。确实缺样式时，先在 `Themes/Pages.xaml` 增一条具名 `Style`（同族样式放同一处，
   注释写清用途），页面里再用 `{StaticResource ...}` 引用，而不是就地写内联属性。
2. **文字胶囊的形状必须统一。** 这里说的文字胶囊，指带文字的小角标 / 状态标签：顶栏「内部预览版」、
   顶栏「采集方式 --」短标签、导航「待接入」、游戏窗口弹层状态标签、概览页运行状态 / 能力小徽章，
   以及概览页 Hero 眉标与运行态提示条。这一类**一律圆角 6**：
   `CornerRadius="{StaticResource PillCornerRadius}"`（令牌在 `Tokens.xaml`，值 6），不准再用 `999` 椭圆。
   其中「内部预览版」那一档最小角标还要求 `Padding="{StaticResource PillPadding}"`（`6,1`），
   效果基准就是顶栏「采集方式 --」小标签（见 `MainWindow.xaml` 的 `GameWindowButton`）；
   Hero 眉标 / 提示条属整行容器，内边距沿用各自现有值。
  要调形状只改这两个令牌，页面里不准再出现 `Padding="9,2"`、`CornerRadius="999"` 这类裸值。
  现成的胶囊样式都在 `Themes/Pages.xaml`，已吃满两个 Pill 令牌，页面里别再自己拼 Border + 内联圆角：
  `GoldBadge`（顶部「内部预览版」）、`NavBadge`（「待接入」/能力小徽章）、`AccentChip` / `PinkChip`（分类 / 标签小徽章）、
  `PillBorder`（`Themes/Controls.xaml` 的通用胶囊底）、`CanvasHintCard`（地图画布左下操作提示条）。
  不在此列：键帽类小徽章（`F9`/`F10` 键帽用 `KeyCap` + `KeyCapText`）、纯装饰圆点（如未读红点）、
  装饰条与徽标砖（`SpectrumBar`、`IconTile`、`BrandTile`）——这些也都有具名样式，页面里照样不准写裸 `CornerRadius`/`Padding`。
