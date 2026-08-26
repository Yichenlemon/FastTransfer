# FastTransfer 核心整改规格

## Why
现有实现被用户指出大量短板：重命名模式不能组合、自动化引擎死板简陋、渐变按钮配色丑、文件列表不支持批量勾选与右键菜单、设备→本机/设备→设备传输不对称、缺少持久化数据库，且存在若干虚假/简化实现与逻辑 bug。

## What Changes
- **重命名工具**：由“单选一种模式”改为“规则栈”（多条规则按序叠加、可调整顺序、条件启用），每条规则作用于文件名流。
- **自动化引擎 RPA 化**：**BREAKING** 推翻 `AutomationService` 的固定枚举步骤，改为可视化节点式工作流（流程控制 + 动作节点 + 条件分支 + 循环 + 变量 + 每节点错误处理 + 试运行/单步执行）。
- **UI 视觉重构**：移除渐变主按钮与渐变图标徽章，改用统一纯色 Accent 的精致 Fluent 风格，替换 `AccentGradientBrush` / `HeroGradientBrush` 相关引用。
- **文件列表交互增强**：双栏文件管理器与传输列表支持复选框批量多选、右键菜单（ContextFlyout），补齐新建文件夹/重命名/删除/属性/打开所在目录等操作。
- **全向传输打通**：队列模式与文件管理器模式均支持 本地↔本机 / 本机↔设备 / 设备→设备 / 设备→本机 全方向，修复 MTP 设备→本机与设备内复制/移动的真实性与稳定性。
- **数据库引入**：**BREAKING** 引入 SQLite（Microsoft.Data.Sqlite）作为持久化存储，覆盖传输历史、自动化运行历史、重命名历史、设备文件索引目录、应用设置（迁移原 JSON）。
- **设置页布局修复**：修复设置页卡片内标签与高控件（RadioButtons / ToggleSwitch / 双列 NumberBox）同格导致的盒子重叠，统一对齐与行距。
- **完整性审计修复**：系统排查并修复“偷工减料/虚假实现”与逻辑缺陷、补齐边界错误处理。

## Impact
- Affected specs: 批量超级重命名工具、AI 自定义自动化（SOP）、文件管理器/传输 UI、设置
- Affected code:
  - `Views/RenameToolPage.xaml(.cs)`（规则栈重构）
  - `Services/AutomationService.cs`、`Views/AutomationPage.xaml(.cs)`（RPA 引擎重构）
  - `App.xaml`、各页面样式（渐变→纯色、右键菜单、复选框）
  - `Views/FileManagerPage.xaml(.cs)`、`Views/TransferPage.xaml(.cs)`（批量勾选、右键菜单、全向传输）
  - `Services/CopyEngine.cs`、`Models/TransferEnums.cs`（方向支持与稳定性）
  - 新增 `Services/DatabaseService.cs` 与 `Models` 数据模型（SQLite）
  - `Services/AppSettings.cs`、`Services/AppLog.cs`（迁移到 DB）

## ADDED Requirements

### Requirement: 重命名规则栈组合
系统 SHALL 提供可叠加的命名规则栈，用户可添加多条规则并按顺序执行。

#### Scenario: 组合规则
- **WHEN** 用户依次添加“清理非法字符”“添加前缀”“替换关键字”“追加拓展字符”
- **THEN** 同一批文件名按规则顺序依次应用全部规则，预览显示最终结果，冲突自动去重
- **WHEN** 用户拖动调整规则顺序或勾选/取消某条规则
- **THEN** 预览即时刷新，仅应用启用且未跳过的规则

### Requirement: RPA 节点式自动化工作流
系统 SHALL 以可视化流程图（节点 + 连线）构建自动化 SOP，支持流程控制、条件分支、循环、动作、变量与逐节点错误处理。

#### Scenario: 条件分支
- **WHEN** 用户添加起始节点 → 判断条件（如文件名含“素材”）→ 真/假分支 → 分别执行归档/复制动作
- **THEN** 逐文件按分支执行，符合者走真分支，否则走假分支

#### Scenario: 循环与变量
- **WHEN** 用户对候选文件列表使用“遍历”节点并行/顺序执行动作，文件名/扩展名/修改日期等通过变量占位（如 `{股票名}`、`{ext}`）
- **THEN** 每个文件以实际值填入变量后执行对应动作

#### Scenario: 试运行与单步
- **WHEN** 用户点击“试运行/单步执行”
- **THEN** 逐节点高亮、显示将执行的动作与影响文件清单，不实际写入，确认后再正式执行

#### Scenario: 每节点错误处理
- **WHEN** 某个节点执行失败（如文件占用/权限）
- **THEN** 用户可配置 重试/跳过/中止，节点级记录错误并汇入运行报告

### Requirement: 文件列表批量勾选与右键菜单
双栏文件管理器与传输列表 SHALL 支持复选框批量多选与右键上下文菜单，菜单项覆盖常用文件操作。

#### Scenario: 批量勾选
- **WHEN** 用户在列表勾选多个文件/文件夹
- **THEN** 可对所选批量执行 复制/移动/删除/重命名/发送到目标 等操作

#### Scenario: 右键菜单
- **WHEN** 用户右键单击文件/文件夹或空白处
- **THEN** 弹出上下文菜单，提供 打开、打开所在文件夹、重命名（内联）、删除、复制、剪切、粘贴、新建文件夹、属性、刷新 等项

### Requirement: 全向传输能力
系统 SHALL 在所有 UI 形态下支持完整四个传输方向，并让 设备→本机、设备→设备 真实可用且稳定。

#### Scenario: 设备传到本机（队列模式）
- **WHEN** 在队列传输页以设备为源、本机为目标发起传输
- **THEN** 正确列出设备内文件，按方向生成任务并完成拷贝/移动到本机

#### Scenario: 设备内复制/移动
- **WHEN** 在文件管理器或队列页对 MTP 设备内部执行复制/移动
- **THEN** 走 MTP 会话在设备内完成操作，无虚假成功，进度与结果准确上报

### Requirement: 持久化数据库
系统 SHALL 使用 SQLite 持久化关键数据，替代 JSON 文本存储。

#### Scenario: 传输历史
- **WHEN** 一次传输完成/中断/失败
- **THEN** 在 `transfers` / `history_items` 表记录方向、设备、起止时间、成败/跳过、字节、峰值速度、逐文件明细与错误，可在界面查询

#### Scenario: 自动化运行历史与设备索引
- **WHEN** 运行一次 SOP 或扫描设备
- **THEN** 将运行报告持久化到 `automation_runs`；设备文件清单可索引入 `device_catalog` 以支持快速预览与搜索

#### Scenario: 设置迁移
- **WHEN** 应用首次启动并检测到旧 JSON 设置/自动化
- **THEN** 自动迁移到数据库并标记迁移完成，历史数据不丢失

### Requirement: 设置页布局无重叠
设置页 SHALL 在任意窗口宽度下卡片内标签与控件互不重叠，行距与对齐统一。

#### Scenario: 各宽度下无盒子重叠
- **WHEN** 用户打开设置页并改变窗口宽度 / 切换主题
- **THEN** 每个卡片标题、左列标签与右列控件（RadioButtons 多行、ToggleSwitch 长文案、双列 NumberBox）纵向对齐、互不遮挡，说明文字正确换行不裁切、可滚动浏览

## MODIFIED Requirements

### Requirement: 视觉风格统一
原渐变主按钮（`AccentGradientBrush`）与渐变图标徽章 SHALL 改为单一纯色 Accent 的精致 Fluent 风格。

#### Scenario: 替换渐变
- **WHEN** 任意页面渲染主按钮或图标徽章
- **THEN** 使用统一纯色 Acrylic/固态 Accent 配色，无三色渐变观感，hover/pressed 过渡顺滑

### Requirement: 重命名既有能力保留
原有的查找替换、清理、前后缀、定位插入、自动编号、扩展名、大小写、Unicode 插入、实时预览、冲突去重能力 SHALL 保留并纳入规则栈。

## REMOVED Requirements
### Requirement: 固定枚举式自动化步骤
**Reason**：无法表达条件分支、循环、变量与错误处理，过于死板，用户明确要求推翻重做。
**Migration**：以 RPA 节点式工作流引擎取代；导出/兼容旧 JSON SOP 的读取纳入迁移（可选保留为一次性导入）。

### Requirement: JSON 文本持久化（设置/自动化）
**Reason**：用户要求引入数据库。
**Migration**：通过 `DatabaseService` 一次性迁移到 SQLite 表。