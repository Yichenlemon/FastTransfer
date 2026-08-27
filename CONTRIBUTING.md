# 贡献指南

感谢你愿意为 **FastTransfer** 贡献力量！请遵循以下规范，让协作更顺畅。

## 📌 提交 Issue

- 先搜索是否已有相同 Issue，避免重复。
- **Bug 报告**：使用 [Bug 模板](.github/ISSUE_TEMPLATE/bug_report.md)，包含复现步骤、期望行为、实际行为、运行环境。
- **功能建议**：使用 [Feature 模板](.github/ISSUE_TEMPLATE/feature_request.md)，说明使用场景与期望能力。

## 🍴 贡献流程

1. **Fork** 本仓库，并克隆到本地。
2. 创建功能分支（命名规范见下）：
   ```bash
   git checkout -b feature/your-feature
   # 或 fix/bug-description · docs/topic · ci/improvement
   ```
3. 进行修改并**本地验证**（编译通过、无警告）：
   ```bash
   dotnet build -c Debug -p:Platform=x64
   ```
4. 提交（遵循约定式提交信息）：
   ```bash
   git add .
   git commit -m "feat: 添加 XXX 功能"
   ```
5. 推送到你的分支并提交 **Pull Request** 到 `master`。
6. 在 PR 描述中说明改动内容，并**关联相关 Issue**（如 `Closes #1`）。

## 🧑‍💻 代码规范

- 语言：C# / .NET 8，目标框架 `net8.0-windows10.0.19041.0`。
- 页面构造函数与加载事件必须包含 try-catch 保护，并用 InfoBar 展示错误。
- 遵循现有目录结构：`Models / Services / Providers / Views`。
- 不引入 `NotImplementedException` / TODO 占位实现。

## ✅ 提交信息规范

使用 [Conventional Commits](https://www.conventionalcommits.org/)：

| 类型 | 用途 |
|------|------|
| `feat:` | 新功能 |
| `fix:` | 修复缺陷 |
| `docs:` | 文档 |
| `refactor:` | 重构 |
| `ci:` | CI/构建 |
| `test:` | 测试 |

## 🤝 行为准则

保持友善、建设性的交流。欢迎提出任何改进建议。
