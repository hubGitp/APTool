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
