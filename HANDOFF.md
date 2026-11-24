# HanLin-ToDo 交接文档

> 接手本项目时先读这一份。它记录项目定位、当前状态、GitHub 配置、开发约定与待办。
> 维护规则见第九节：每次改动后必须同步更新，保持「实时」。

## 一、项目定位

HanLin-ToDo 是嵌在 Windows 桌面上的 Markdown 待办清单，核心诉求是「不打断当前工作」。

- 便签顶部可连续输入待办，并用输入栏旁的日历选截止日期和时间。按 Enter 创建后，输入框清空并保留焦点。
- 便签常驻桌面，按 Win + D 或点击「显示桌面」后依然可见，任务可直接勾选。
- 便签隐藏任务栏按钮。
- 勾选/取消勾选即时写回本地 Markdown，重启后恢复。
- 默认按截止日期排列未完成任务。拖动任务前的三点可设置并保存手动顺序，置顶任务排在普通任务上面。
- 待办统一显示在「全部」视图，可按置顶、日期或提醒、逾期和完成状态筛选。任务详情可设置步骤、备注、标签、附件、提醒和重复，也可搜索或批量移入回收站。
- 通过右键菜单置顶任务，或在便签内编辑任务与截止时间。解锁后可从标题栏移动便签，锁图标同时固定位置和尺寸。
- 首次启动默认开启登录自启，可在设置中关闭。程序恢复上次位置、锁定状态、外观和任务。
- 工作目录默认是 EXE 同级的 `data` 文件夹，也可在便签设置中指定存放 `todo.md` 的目录。
- 默认尺寸 236 × 411，界面比例 100%，使用暖白底、珊瑚红主色和 8 的圆角。标题默认使用本机悦黑常规体，正文默认微软雅黑 14，行间留白 6。
- 任务栏通知区域与 EXE 使用同一款「办」字图标，珊瑚红外框搭配造字工房悦黑常规体。

任务文件仍用 Markdown 复选框表示，本地附加数据存在 HTML 注释中。

```markdown
- [ ] 提交实验报告 📅 2026-11-25
- [x] 整理实验数据 📅 2026-11-24 17:00
```

## 二、当前状态（2026-11-24）

| 维度 | 状态 |
| --- | --- |
| 代码 | Windows 桌面版使用 WPF 与 .NET 10，便签支持连续录入、筛选和任务详情 |
| 版本 | 1.0.0 已发布（2026-11-24），tag v1.0.0 |
| 仓库 | 公开：https://github.com/TangSong777/HanLin-ToDo |
| 默认分支 | main |
| 分支 | main（稳定发布）、snapshot（日常开发） |
| 规则集 | Stable releases from snapshot，已激活 |
| Actions | Stable release 工作流已注册，state=active |
| 本地 | D:\WorkSpace\HanLin-ToDo，日常开发在 snapshot |
| 打包 | Windows x64 自包含单文件使用 `tools/Publish-Windows.ps1` 发布到 `D:\桌面\HanLin-ToDo` |
| 桌面层级与输入 | 独立顶层工具窗口承载 WPF 输入，Z 序位于桌面图标之上和普通窗口之下 |
| 登录自启 | 首次启动启用当前用户的登录启动项，已有配置沿用当前启动设置 |
| 位置操作 | 解锁后仅标题栏可拖动便签，锁图标固定位置、尺寸和界面比例，任务三点手柄用于排序 |
| 尺寸和字体 | 默认尺寸 236 × 411。解锁后可拖拽边缘或右下角调整宽高，也可在设置里手动调宽、高和界面比例 |
| 截止日期 | 快捷录入、便签内编辑和右键日期默认按天。需要时可加具体时刻，旧版日期时间仍可读取 |
| 键盘新建 | `Ctrl+Alt+T` 打开与便签配色一致的自绘录入窗口，标题栏可拖动。从任务名称按 `Tab` 进入日历，方向键选天，`Enter` 保存 |
| 弹层和输入 | 日期与时间弹层使用不透明面板。悬停直接更新命中格，任务反馈只改变装饰层的透明度，输入框保留稳定的光标区域 |
| 托盘菜单 | 右键使用与便签配色一致的紧凑自绘菜单，图标与快捷键提示按屏幕 DPI 排版 |
| 任务管理 | 通过自绘右键菜单编辑、置顶、复制或删除任务，支持手动拖动排序、搜索、批量删除、回收站及 Markdown 导出 |
| 撤销删除 | 左下角显示小字圆角提示，底色随主题变化，5 秒后自动收起 |
| 拖动排序 | 三点手柄使用手形光标。拖动时整条任务的半透明预览跟随鼠标，插入线贴合目标行，拖到清单边缘可滚动 |
| 本地数据 | `todo.md` 默认位于 EXE 同级 `data`，支持切换工作目录。任务详情、回收站和旧清单元数据随 Markdown 保存 |
| 本次验证 | 核对锁定入口和默认配置，验证锁定尺寸的保存逻辑和旧配置读取，完成 .NET 10 Release 打包与 EXE 校验，桌面交互由用户验证 |

## 三、分支模型

| 分支 | 用途 | 更新方式 |
| --- | --- | --- |
| snapshot | 日常开发与快照 | 开工 `git pull --ff-only`，每组可提交改动后推送 |
| main | 稳定版发布 | 验证通过后发 snapshot → main 的 PR，以合并提交发布 |

「提交不等于发布」：日常提交只进 snapshot；发布点是一次 PR 合并提交。发布后保留 snapshot，继续日常开发。

## 四、GitHub 配置清单

- 可见性：PUBLIC
- 默认分支：main
- 规则集 `Stable releases from snapshot`（id 27952820，enforcement=active）
  - `deletion`：禁止删除 main
  - `non_fast_forward`：禁止强推
  - `pull_request`：必须走 PR，仅允许 merge（禁用 squash / rebase）
  - `required_status_checks`：必须通过 `snapshot-release-source`
  - `bypass_actors` 为空：管理员也不能绕过
- Actions：enabled，allowed_actions=all
- 工作流 `.github/workflows/release-source.yml`：校验 PR head 必须是本仓库的 snapshot 分支，否则失败

## 五、本地环境

- Windows + MSYS Bash / PowerShell 5.1+
- .NET 10 SDK 与 WPF。打包产物为 Windows x64 自包含 EXE。
- git 2.56.0.windows.4.niugit
- gh 2.102.0，登录账号 TangSong777（scopes：repo、workflow、gist、read:org）
- git 提交身份：TangSong777 / 148695831+TangSong777@users.noreply.github.com

## 六、常用命令

```powershell
# 日常
git switch snapshot
git pull --ff-only
git add -A
git commit -m "..."
git push origin snapshot

# 本地发布 EXE
.\tools\Publish-Windows.ps1

# 发布
gh pr create --base main --head snapshot --title "..." --body "..."
# 等 snapshot-release-source 变绿后合并

# 查看配置
gh repo view TangSong777/HanLin-ToDo --json visibility,defaultBranchRef
gh api repos/TangSong777/HanLin-ToDo/rulesets
gh api repos/TangSong777/HanLin-ToDo/rules/branches/main
```

## 七、发布流程

发布遵循 snapshot → main 的固定顺序，提交不等于发布。

1. 读 `PENDING-CHANGES.md` 全部条目，汇总进 `CHANGELOG.md` 与 GitHub Release 说明。
2. 按改动类型确定版本号（MAJOR / MINOR / PATCH），更新 `src/HanLin.ToDo/HanLin.ToDo.csproj` 的 `Version`。
3. 清空 `PENDING-CHANGES.md`，标题改为「自 <新版本> 起」。
4. 提交并推送 `snapshot`。
5. 运行 `tools/Publish-Windows.ps1` 打包，记录 EXE 的 SHA256。
6. 合并到 `main`：`git switch main && git merge --ff-only snapshot`。`main` 的规则集要求 PR，发布前需临时禁用规则集，推送后立即恢复。
7. 打 tag：`git tag -a v<版本> -m "..."`，推送 tag。
8. `gh release create v<版本> --repo TangSong777/HanLin-ToDo --title "..." --notes-file ... --latest`。
9. 切回 `snapshot`，核验 release 与 tag。

## 八、开发约定

- `todo.md` 保存在所选工作目录。默认在 EXE 同级 `data`，已有旧版任务会在首次使用时复制到缺少任务文件的目标。`%LOCALAPPDATA%\HanLin-ToDo\settings.json` 保存工作目录选择、位置、锁定和外观等设置。开发验证可用 `--data-dir <目录>` 固定独立的任务和设置目录。
- 每次交付本地新版时使用 `tools/Publish-Windows.ps1`，将最新 EXE 保存到 `D:\桌面\HanLin-ToDo`。
- `DesktopSurface` 使用独立顶层工具窗口承载便签。桌面窗口句柄用于定位 Z 序，窗口的位置和尺寸使用屏幕坐标，移到不同 DPI 的显示器后按新 DPI 校正。
- 图标生成器是 `tools/New-TaskbarIcon.py`。应用构建使用已生成的 ICO。字体仅用于本地生成。
- 提交信息用英文祈使句（现有提交：`Initialize stable release rules`、`Record project goals and development workflow`）。
- snapshot 上日常开发，main 在首发 PR 合并后包含稳定版。
- 不直接推 main；规则集会拒绝。

## 九、待办

- [x] 实现全局快捷键、桌面便签、Markdown 读写、排序与逾期标记
- [x] 实现便签内编辑、位置锁定、可选登录自启、恢复与主题设置
- [x] 制作并接入珊瑚红细框与悦黑「办」字图标
- [x] 补充构建、运行和打包说明
- [x] 增加便签内回车添加、清单和智能视图、搜索、任务详情、提醒与循环任务
- [x] 支持批量整理、回收站恢复和当前任务导出
- [x] 增加尺寸方案与悦黑标题，支持按天保存截止日期
- [x] 增加三点拖动排序、置顶、输入栏日历和自绘菜单，调整文字渲染和控件动效
- [x] 将移动便签的拖动区域限制为解锁时的标题栏
- [x] 支持自选 Markdown 工作目录，并将本地 EXE 发布到固定目录
- [x] 稳定日历悬停、控件命中和输入焦点，简化装饰动效
- [x] 用紧凑自绘样式绘制托盘右键菜单
- [x] 用手形光标、整行拖动预览和插入线更新待办排序交互
- [x] 分离桌面便签的键盘焦点、层级和几何定位，支持键盘选择截止日期并保存
- [x] 将撤销删除提示移到左下角并改为 5 秒的带底色小字提示
- [x] 精简任务行、右键菜单及筛选入口，移除今日计划和分组清单操作
- [x] 自绘新建待办窗口、任务详情折叠控件和固定操作栏
- [x] 锁定位置及尺寸，从单套默认尺寸开始手动调整，标题左移
- [ ] 首次 snapshot → main 的 PR 演练，验证规则集与检查确实生效
- [ ] 视需要补充 LICENSE、CONTRIBUTING

## 十、文档维护（实时更新）

本文件必须随项目实时更新，规则：

1. 每次改动后更新第二节「当前状态」表格。
2. 完成或新增待办时更新第八节。
3. 在文末「变更记录」追加一行，写清日期、改了什么、为什么。
4. 涉及 GitHub 配置（可见性、规则集、Actions）的改动，同步更新第四节。

## 变更记录

| 日期 | 变更 | 说明 |
| --- | --- | --- |
| 2026-11-24 | 创建交接文档 | 仓库初始化完成，可见性改为公开 |
| 2026-11-24 | 实现并验证 Windows 首版 | 补齐桌面便签的日常功能、柔和圆角主题与通知区域图标 |
| 2026-11-24 | 修正便签拖动 | 首次启动可直接拖动，扩大拖动区域，并按鼠标所在屏幕限制位置 |
| 2026-11-24 | 调整便签布局和截止输入 | 支持自由调宽高、独立界面比例、内部滚动，以及日历选日期和清除截止 |
| 2026-11-24 | 增加便签内录入和本地任务整理 | 输入后按回车连续添加，加入分组清单、文字便笺、智能视图、任务详情及批量管理 |
| 2026-11-24 | 调整尺寸、标题和截止日期 | 新增三档尺寸和悦黑标题，松开鼠标即结束尺寸调整，日历选择默认按天保存 |
| 2026-11-24 | 优化便签交互与文字渲染 | 任务可拖动和置顶，输入栏可选截止日期，统一自绘菜单和日历，阴影与文字分层 |
| 2026-11-24 | 限制便签的移动区域 | 解锁后只从标题栏拖动，避免操作内容区时误移动便签 |
| 2026-11-24 | 增加工作目录与固定发布位置 | 默认 EXE 同级 data，支持选择目录和复制旧清单，新 EXE 统一发布到 D:\桌面\HanLin-ToDo |
| 2026-11-24 | 调整弹层绘制与光标行为 | 日历改为不透明绘制，悬停只变更局部高亮，保留输入光标位置，动效限定在装饰层 |
| 2026-11-24 | 自绘托盘右键菜单 | 沿用便签主题色和线条图标，菜单按内容紧凑排版 |
| 2026-11-24 | 调整待办拖动排序 | 三点手柄使用手形光标，拖动时显示整行预览和插入线，松手后直接插入 |
| 2026-11-24 | 修正桌面输入并支持键盘选日期 | 便签改为独立顶层工具窗口，桌面层级单独维护，录入框可用 Tab 和方向键选日并按 Enter 保存 |
| 2026-11-24 | 调整撤销删除提示 | 左下角显示跟随主题的圆角小字提示，5 秒后自动收起 |
| 2026-11-24 | 精简任务行及菜单 | 置顶和编辑集中到右键菜单，移除今日计划和分组清单入口，原有任务在统一视图显示 |
| 2026-11-24 | 建立发布纪律 | 新增 PENDING-CHANGES.md、CHANGELOG.md 与 csproj 版本号，发布流程写入 README 与交接文档 |
| 2026-11-24 | 发布 1.0.0 | 首个正式版本，tag v1.0.0，GitHub Release 附带 EXE |
| 2026-11-24 | 自绘新建待办窗口 | 统一便签与录入窗口的配色和圆角，任务详情滚动时保存栏保持可见 |
| 2026-11-24 | 调整锁定和默认外观 | 锁定同时固定尺寸和界面比例，移除尺寸预设，使用 236 × 411 的默认尺寸并左移标题 |
