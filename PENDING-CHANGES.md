# 待发布改动（自 2.2.0 起）

> 每次改动追加一行：日期 · 类型 · 改了什么 · 为什么 · 影响范围。
> 发版时读完整本账本，汇总进 `CHANGELOG.md` 与 GitHub Release 说明，然后清空本文件。

## 2026-12-29 — 隔离构建并按目标路径交付
- **类型与内容**  修复独立打包残留同名启动程序、结束其他实例及占用时另存旧入口的问题。按哈希交付，独立替换保留可回退副本至校验通过。
- **文件**  tools/Publish-Windows.ps1、HANDOFF.md、README.md。同步记录同仓 PR、规则集保护和截止日期与手动提醒的区别。
- **验证**  应用基线严格构建及 31 项隔离回归通过。新脚本完成独立替换和安装包构建，解包 EXE 与便携版 SHA-256 一致，已复扫源码树。
- **影响**  现有用户数据兼容。独立目标占用时需先正常退出。

## 2026-12-29 — 待办列表、文本便签和工作区性能

- **性能与修复**  任务行复用时更新事件使用的任务与偏移，搜索在调度队列合并输入。归档根据已解析的任务位置分区，定期内容复核绕过文件元数据缓存。便签按可见行比较格式，普通文本跳过 Markdown 解析，跨行编辑保留全量重绘。表格共享有限的文字宽度缓存并随列宽变化复用同行控件。多窗口共享反向链接索引，按优先级逐步返回搜索结果。图片复用冻结缩略图，便签流式读写 JSON，保留原子保存与旧编码兼容。
- **文件**  Tasks.cs、Tasks.Archive.cs、Views/NoteView*.cs、BlockDocument.cs、NoteMarkup.cs、NoteWorkspace.cs、Views/NoteTableView.cs、Views/TextNoteEditor*.cs、Views/TextNoteView.Blocks.cs、Views/TextNoteView.Content.cs、Storage.cs、TextNoteContentCodec.cs、TextNoteStore.cs、HANDOFF.md。
- **验证**  Release 严格构建、105 项隔离回归、安装包解包比对、独立数据目录启动和桌面进程复核通过。三轮合成数据测试取各轮中位数的中位数，250 条待办更新末条约 45.05 → 1.01 ms，180 行四列表格单元格宽度变化约 69.32 → 10.78 ms，1500 行混合 Markdown 单字编辑约 14.25 → 9.68 ms。剪贴板占用使用故障模拟。
- **影响**  沿用现有便签、块标识、文件附件和任务归档格式。含 Markdown 的便签仍需全文解析，首次生成表格和图片需要测宽或解码。
