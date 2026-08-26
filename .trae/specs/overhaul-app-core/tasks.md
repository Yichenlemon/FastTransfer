# Tasks

> 说明：本整改在原 FastTransfer 工程内进行，全部以 C#/WinUI 3/.NET 8 实现，最终需 `dotnet build -c Debug -p:Platform=x64` 通过（0 警告 0 错误）。任务 5 依赖 4；其余相互独立，可并行。

- [x] Task 1: 视觉风格重构（移除渐变）
  - [x] Subtask 1.1: 在 `App.xaml` 新增单一纯色 Accent 画刷（如 `ControlFillColorDefault` + 主题 Accent），删除/替换 `AccentGradientBrush`、`HeroGradientBrush` 在被 `AccentButtonStyle`、`IconBadge` 中的引用
  - [x] Subtask 1.2: 重做 `AccentButtonStyle` ControlTemplate 为纯色 Fluent（含 Normal/PointerOver/Pressed/Disabled 的圆角与色阶过渡）
  - [x] Subtask 1.3: 全局检索并替换所有 `{StaticResource AccentGradientBrush}` / `HeroGradientBrush` 使用点
  - [x] Subtask 1.4: 修复 `SettingsPage` 布局重叠：核对各卡片 Grid 行定义与实际占行一致，为多行 RadioButtons / 双列 NumberBox 行的左列标签加 `VerticalAlignment="Top"`，统一行距、说明文本换行与宽度约束
  - [x] 验证：构建通过；界面主按钮/徽章不再呈现三色渐变；设置页在宽/窄窗口与浅/深主题下均无盒子重叠
- [x] Task 2: 重命名规则栈（多模式组合）
  - [x] Subtask 2.1: 新增 `RenameRule` 模型与 `RenameEngine`：支持将多条规则（清理/查找替换/前后缀/定位插入/编号/扩展名/大小写/Unicode 字符）按序作用于文件名流，含冲突去重与净化（复用 `PathCompat`）
  - [x] Subtask 2.2: 重构 `RenameToolPage.xaml(.cs)`：规则列表（可增删/排序/启停/拖拽）替换单选 `ModeBox`；实时预览列（原文件名 → 新文件名）即时刷新
  - [x] Subtask 2.3: 保留 Unicode 字符面板与冲突去重；应用时按规则栈顺序真实更名并统计成功/失败
  - [x] 验证：组合多条规则，预览与应用结果与手算一致；构建通过
- [ ] Task 3: RPA 节点式自动化引擎
  - [ ] Subtask 3.1: 新增数据模型：`WfNode`（Start / Action / Condition / Loop / End / Split）、`WfEdge`、节点参数、变量表达式求值器（支持 `{文件名}`, `{ext}`, `{日期}`, `{计数器}` 等）
  - [ ] Subtask 3.2: 新增 `RpaEngine`：按有向无环图从 Start 执行，逐文件遍历（Loop）并做条件分支（Condition → 真/假出口），每个动作节点支持 重试/跳过/中止 与节点级错误收集；提供试运行（干跑，不落盘）与单步执行
  - [ ] Subtask 3.3: 动作库：文件系统（复制/移动/重命名/删除/新建文件夹/清理空目录）、命名（规则栈复用 Task 2 的 `RenameEngine`）、统计/生成清单(CSV/Manifest)、按扩展名/日期归档
  - [ ] Subtask 3.4: 重构 `AutomationPage.xaml(.cs)` 为流程图编辑器：节点面板拖拽、连线、参数编辑、SOP 名称/保存/加载/删除、试运行与正式执行、运行报告展示（含失败明细）
  - [ ] 验证：构建通过；构造“收集→条件→归档/复制”示例在试运行与正式执行下符合预期；运行报告正确
- [x] Task 4: 持久化数据库（SQLite）
  - [x] Subtask 4.1: 引入 `Microsoft.Data.Sqlite` 依赖，新增 `Services/DatabaseService.cs`（单例、自动建库建表、线程安全）
  - [x] Subtask 4.2: 建表：`transfers`、`history_items`、`automation_runs`、`rename_history`、`device_catalog`、`app_settings`；提供增删查接口
  - [x] Subtask 4.3: 迁移：启动时检测旧 JSON 设置与自动化，迁移到 DB 并标记完成；`AppSettings` 读写切到 `app_settings`
  - [x] Subtask 4.4: 接入落库：传输完成后写 `transfers`/`history_items`；SOP 运行后写 `automation_runs`；重命名完成后写 `rename_history`；设备扫描可写 `device_catalog`
  - [x] 验证：构建通过；完成一次传输/自动化/重命名后在 SQLite 文件可见记录；首次启动旧数据不丢失
- [ ] Task 5: 全向传输打通 + 文件列表批量/右键交互（依赖 Task 4）
  - [ ] Subtask 5.1: 传输列表与文件管理器列表启用 `SelectionMode="Multiple"` 复选与 `IsMultiSelectCheckBoxEnabled`；新增 `ContextFlyout`（打开、打开所在文件夹、重命名内联、删除、复制、剪切、粘贴、新建文件夹、属性、刷新、发送到/自设备）
  - [ ] Subtask 5.2: 审查并修复 `CopyEngine` 的 `MtpToLocal`、`MtpToMtp` 路径，确保 设备→本机、设备内复制/移动 真实执行、进度/结果/错误准确（消除虚假成功）
  - [ ] Subtask 5.3: 队列模式 `TransferPage` 增加“方向选择”，支持 本地↔本机 / 本机↔设备 / 设备→设备 / 设备→本机；来源可为设备或本机
  - [ ] Subtask 5.4: 批量选中项可整体 复制/移动/删除/发送；右键与顶栏操作一致；操作结果写入 `history_items`
  - [ ] 验证：构建通过；勾选批量传输、右键各操作可用；MTP 设备→本机传输成功后文件存在且大小一致
- [ ] Task 6: 完整性审计修复
  - [ ] Subtask 6.1: 走查 `CopyEngine`、`MtpSession`、`DeviceService`、重命名/自动化执行路径，修复虚假实现、静默吞错、进度/统计不实、边界未处理
  - [ ] Subtask 6.2: 补齐关键路径错误提示（InfoBar/弹窗）与日志（`AppLog`/DB）
  - [ ] 验证：构建通过；针对可疑场景（大文件、海量小文件、断线、权限拒绝、空设备）回归无明显错误

# Task Dependencies
- Task 5 depends on Task 4（历史落库复用 DatabaseService）
- Task 3 Subtask 3.3 复用 Task 2 的 `RenameEngine`
- Task 1、2、4 相互独立，可并行实施
- Task 6 在以上任务完成后统一做整体回归