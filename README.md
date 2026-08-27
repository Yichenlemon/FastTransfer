# FastTransfer 跨设备文件传输工具

> **About** — FastTransfer 是一款基于 WinUI 3 的现代化跨设备文件传输工具，面向需要在 Windows、Android（ADB）与移动存储设备（WPD/MTP）之间高效传输文件的用户。除了高速传输，还集成了全局文件搜索、批量重命名与自动化工作流，让日常文件管理一步到位。

基于 **WinUI 3 (Windows App SDK)** 的现代化跨设备文件传输工具，支持 ADB / WPD(MTP) / 本地三大传输通道，并内置批量重命名、全局文件搜索与可视化自动化工作流引擎。

![平台](https://img.shields.io/badge/Platform-Windows%2010%201804+-%230078D4) ![框架](https://img.shields.io/badge/WinUI-3%20(Windows%20App%20SDK%201.8)-%230078D4) ![语言](https://img.shields.io/badge/C%23-.NET%208-blue)

## ✨ 功能特性

| 模块 | 说明 |
|------|------|
| 🚀 传输引擎 | 支持 **ADB**（Android 设备，`adb -s <serial>` 多设备并发、tar 流式传输）、**WPD/MTP**（USB 连接，独立 STA 线程防崩溃）、**本地** 三种通道；实时进度、可中断、断点续传 |
| 🗂️ 双栏文件管理器 | 多标签页、会话持久化、快速访问/收藏/最近、拖拽调整列宽、右键菜单、ZIP 压缩/解压、导出分析 |
| 🔍 全局搜索 | 多线程 FTS5 全文索引、实时进度条、设备过滤、增量续传、可取消 |
| ✏️ 批量重命名 | 多规则栈、正则替换、扩展名过滤、递归子目录、冲突处理、拖拽排序规则、实时预览 |
| 🤖 自动化工作流 | 可视化画布编排：触发器（手动/定时/文件变化/设备插拔/启动/轮询）+ 动作序列（传输/同步/重命名/整理/校验/通知/报告） |
| ⚙️ 高可靠性 | 统一日志（Serilog 落盘 + 应用内查看器）、SQLite 持久化、全局错误防护 |

## 🖥️ 界面

运行后通过左侧导航栏切换各功能模块：文件管理器、传输、全局搜索、批量重命名、自动化工作流、设置与日志。

## 🔧 技术栈

- **框架**：WinUI 3 / Windows App SDK 1.8
- **语言**：C# / .NET 8（`net8.0-windows10.0.19041.0`）
- **数据库**：SQLite (Microsoft.Data.Sqlite + FTS5)
- **日志**：Serilog
- **设备访问**：ADB（`adb` 命令行）、WPD/MTP（Device.Interop COM）

## 🚀 快速开始

### 直接运行

从 **Releases** 下载 `FastTransfer.zip`，解压后运行 `FastTransfer.exe` 即可（自包含 Windows App SDK 运行时，免安装）。

> 需要 Windows 10 1809+ 64 位系统。

### 从源码构建

```bash
# 安装 .NET 8 SDK 与 Windows App SDK 工作负载后
dotnet publish -c Release -p:Platform=x64 -o publish_release
```

## 📂 目录结构

```
FastTransfer2/
├── App.xaml / MainWindow.xaml   # 应用入口与主框架
├── Models/                      # 数据模型
├── Services/                    # 核心服务（传输/搜索/重命名/工作流/数据库）
├── Providers/                   # 传输通道实现（Local/Adb/Wpd）
├── Views/                       # 页面（文件管理器/搜索/重命名/工作流等）
├── Assets/                      # 图标与资源
└── docs/                        # 设计文档
```

## 🐛 已知说明

- Windows App SDK 框架限制：无法打包成单个 exe，需以文件夹形式分发。
- ADB 需系统已安装 Android Platform Tools（`adb` 可用）。

## 📄 许可

保留所有权利。© 2026 FastTransfer

## 👥 Contributors

感谢以下贡献者让 FastTransfer 变得更好：

<!-- readme: contributors -start -->

<a href="https://github.com/Yichenlemon">
  <img src="https://avatars.githubusercontent.com/u/Yichenlemon?s=64" width="48" height="48" alt="Yichenlemon" title="Yichenlemon" />
</a>

<!-- readme: contributors -end -->

- **[Yichenlemon](https://github.com/Yichenlemon)** — 项目作者 / 开发维护

欢迎通过 [Issue](https://github.com/Yichenlemon/FastTransfer/issues) 或 [Pull Request](https://github.com/Yichenlemon/FastTransfer/pulls) 参与贡献。
