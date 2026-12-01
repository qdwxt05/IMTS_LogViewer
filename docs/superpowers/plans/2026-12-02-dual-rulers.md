# C# 双标尺实施计划

1. 在 Checks 增加独立位置、切换、图窗外保留和单标尺兼容测试；在 TrendWindow 实现可选双标尺。
2. 在 DesktopChecks 增加表头、两个原始读数和未显示曲线的回归；将 MainWindow 双列选择和读数接到 TrendWindow，并在 TrendPlot 区分实线与虚线。继续使用现有鼠标、键盘和跳变入口。
3. 运行核心和 WPF 回归，检查差异；构建 V1.0.14，按现有目录发布并附累计日志。
