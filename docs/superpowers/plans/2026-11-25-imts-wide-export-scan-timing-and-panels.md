# IMTS V1.1.0 Implementation Plan

> **For agentic workers:** Use superpowers:executing-plans inline. Steps use checkbox syntax.

**Goal:** 总 CSV、自动扫描周期、带上方折叠变量菜单的自定义分图。

**Architecture:** 解码器先生成与周期无关的计数证据；图形目录决定周期后再定段。宽表导出使用同一目录的有效段及源文件校验。分图由可编辑图组和现有共用趋势画布组合，不复制采样。

**Tech Stack:** Python 3.12、Tk/ttk、标准库 CSV、Windows GUI launcher。

- [x] 编写周期与宽表的先失败测试；实现有效数据投票、目录周期、无证据的采样刻度、动态画布/导出/标尺步长。实测 Log1125 断点与跨卷。
- [x] 实现流式总 CSV 和总览/趋势的导出操作，测试单段、连续、旧导出、文件变化及不覆盖。
- [x] 写自定义分图 Tk 测试；实现上方折叠分类树、添加、选色、显示勾选、拖标题、单页数量和垂直滚动，验证共享时间轴及交互。
- [x] 运行全量回归，归档 V1.0.3 源码、构建并独立试运行 V1.1.0，更新说明及校验值。
