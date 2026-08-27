# FastTransfer 跨设备文件传输工具

> **About** — FastTransfer 是一款基于 **WinUI 3 (Windows App SDK)** 的现代化跨设备文件传输工具，面向需要在 **Windows、Android（ADB）与移动存储设备（WPD/MTP）** 之间高效传输文件的用户。除了高性能传输，还集成了全局文件搜索、批量重命名与可视化自动化工作流引擎，让日常文件管理一步到位。

![平台](https://img.shields.io/badge/Platform-Windows%2010%201804+-%230078D4)
![框架](https://img.shields.io/badge/WinUI-3%20(Windows%20App%20SDK%201.8)-%230078D4)
![语言](https://img.shields.io/badge/C%23-.NET%208-blue)
![版本](https://img.shields.io/badge/version-v2.0.0-brightgreen)

---

## 📖 目录

- [✨ 功能特性](#-功能特性)
- [🖥️ 界面模块](#️-界面模块)
- [📥 环境依赖与安装](#-环境依赖与安装)
- [🚀 安装使用](#-安装使用)
- [🔧 从源码构建](#-从源码构建)
- [🏗️ 技术架构](#️-技术架构)
- [📂 目录结构](#-目录结构)
- [⚠️ 系统要求与已知限制](#️-系统要求与已知限制)
- [📜 版本历史](#-版本历史)
- [👥 Contributors](#-contributors)
- [📄 许可](#-许可)

---

## ✨ 功能特性

| 模块 | 状态 | 说明 |
|------|------|------|
| 🚀 传输引擎 | ✅ 完成 | 支持 **ADB**（Android，多设备并发 + tar 流式）、**WPD/MTP**（独立 STA 线程防崩溃）、**本地** 三通道；实时进度、可中断、断点续传、看门狗超时处理 |
| 🗂️ 双栏文件管理器 | ✅ 完成 | 多标签页、会话持久化、快速访问/收藏/最近、拖拽调整列宽、右键菜单（复制/剪切/删除/属性）、ZIP 压缩/解压、导出分析、符号链接识别 |
| 🔍 全局搜索 | ✅ 完成 | 多线程 FTS5 全文索引、实时进度条、设备过滤、增量续传、可取消/终止/清除 |
| ✏️ 批量重命名 | ✅ 完成 | 多规则栈、正则替换、扩展名过滤、递归子目录、冲突处理、拖拽排序规则、实时预览 |
| 🤖 自动化工作流 | ✅ 完成 | 可视化画布编排：触发器（手动/定时/文件变化/设备插拔/启动/轮询）+ 动作序列（传输/同步/重命名/整理/校验/通知/报告） |
| ⚙️ 高可靠性 | ✅ 完成 | 统一日志（Serilog 落盘 + 应用内查看器）、SQLite 持久化、全局 try-catch 错误防护 |

### 传输引擎（三通道）

- **ADB 通道**：通过 `adb -s <serial>` 独立进程实现多设备并发，避免 USB 总线争用；大文件夹/大量小文件采用 **tar 流式传输**，避免逐文件往返开销。
- **WPD/MTP 通道**：所有 COM 调用在专用 STA 线程执行，杜绝跨线程内存访问违规；支持开关以规避系统级崩溃。
- **本地通道**：多线程并行复制，支持断点续传与冲突策略选择。

---

## 🖥️ 界面模块

程序启动后通过**左侧导航栏**切换各功能模块：

| 页面 | 功能 |
|------|------|
| **首页** | 概览、最近传输记录、快捷入口 |
| **传输** | 选择源/目标设备与通道，执行文件传输，查看实时进度 |
| **文件管理器** | 双栏浏览本地/设备文件，多标签页，右键操作，ZIP 压缩 |
| **全局搜索** | 建立索引后按文件名/内容全局检索，支持设备过滤与实时进度 |
| **批量重命名** | 按规则栈批量重命名，正则替换，递归子目录，实时预览 |
| **自动化工作流** | 画布式编排触发器与动作序列，实现全自动任务 |
| **设备** | 查看/刷新本地、ADB、WPD 设备列表 |
| **设置** | 应用外观、WPD 开关、减少动效、日志配置 |
| **日志** | 应用内日志查看器，便于排查问题 |

---

## 📥 环境依赖与安装

> 以下环境按需安装。运行程序（最终用户）与从源码构建（开发者）所需环境不同，请对照选择。

### 🖥️ 运行环境（最终用户）

| 组件 | 是否必需 | 说明 | 下载链接 |
|------|---------|------|---------|
| **Windows 10/11** | ✅ 必需 | 64 位系统，需 **Windows 10 1809（1809）及以上** | — |
| **FastTransfer 自包含版** | ✅ 必需 | Releases 的 `FastTransfer_v2.0.0.zip` 已内置 Windows App SDK 运行时，**解压即用，无需单独安装** | [Releases](https://github.com/Yichenlemon/FastTransfer/releases) |
| **Windows App SDK 1.8 运行时** | ⚠️ 按需 | 仅当使用**框架依赖版**（`publish_release` 中 23KB 启动器）时才需安装；自包含版无需 | [下载 Windows App SDK 运行时](https://aka.ms/windowsappsdk/1.8/runtime/win-x64) |
| **Android Platform Tools (ADB)** | ⚠️ 按需 | 仅需向 **Android 设备**传输文件时安装，提供 `adb` 命令 | [下载 Platform Tools](https://developer.android.com/tools/releases/platform-tools) |

### 🛠️ 开发构建环境（开发者 / 从源码编译）

| 组件 | 是否必需 | 说明 | 下载链接 |
|------|---------|------|---------|
| **.NET 8 SDK** | ✅ 必需 | 编译与发布本项目的 .NET 运行时/工具链 | [下载 .NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) |
| **Windows App SDK 1.8** | ✅ 必需 | WinUI 3 应用框架，提供界面控件与运行时 | [Windows App SDK 文档](https://learn.microsoft.com/windows/apps/windows-app-sdk/) |
| **Visual Studio 2022** | ✅ 推荐 | 含「.NET 桌面开发」与「Windows 应用 SDK」工作负载，提供 WinUI 设计器与调试 | [下载 Visual Studio 2022](https://visualstudio.microsoft.com/) |
| **Windows SDK** | ✅ 必需 | 目标平台 `net8.0-windows10.0.19041.0` 所需的 Windows SDK | [下载 Windows SDK](https://developer.microsoft.com/windows/downloads/windows-sdk/) |
| **Git** | ⚠️ 可选 | 克隆仓库、参与协作 | [下载 Git](https://git-scm.com/) |
| **Android Studio / Android SDK** | ⚠️ 可选 | 仅当需要完整 ADB 调试环境时 | [下载 Android Studio](https://developer.android.com/studio) |

> **提示**：安装 Visual Studio 2022 时，在「单个组件」勾选 **Windows 应用 SDK（Windows App SDK）** 与 **.NET 8.0 SDK** 即可满足 WinUI 3 开发需求。

---

## 🚀 安装使用

从 **Releases** 下载 `FastTransfer_v2.0.0.zip`，解压后运行 `FastTransfer.exe` 即可。

**特点：**
- 自包含 Windows App SDK 运行时，**免安装**，解压即用
- 绿色便携，不写入系统注册表服务

**前置依赖（按需）：**
- 传输到 Android 设备需系统已安装 [Android Platform Tools](https://developer.android.com/tools/releases/platform-tools)（`adb` 可用）
- Windows 10 1809+（64 位）

---

## 🔧 从源码构建

```bash
# 前置：安装 .NET 8 SDK + Windows App SDK 工作负载

# 调试构建
dotnet build -c Debug -p:Platform=x64

# 发布（自包含发布目录）
dotnet publish -c Release -p:Platform=x64 -o publish_release
```

> **说明**：受 Windows App SDK 框架限制，无法打包成单一 exe，需以文件夹形式分发（自包含运行时已包含，无需额外安装）。

---

## 🏗️ 技术架构

```
┌─────────────────────────────────────────────┐
│               WinUI 3 界面层                 │
│  MainWindow · FileManager · Search · 等页面  │
└──────────────┬──────────────────────────────┘
               ▼
┌─────────────────────────────────────────────┐
│              服务层 Services                 │
│ TransferEngine · SearchIndex · RenameEngine │
│ WorkflowEngine · DeviceService · Database   │
└──────────────┬──────────────────────────────┘
               ▼
┌─────────────────────────────────────────────┐
│           传输通道 Providers                 │
│   LocalProvider · AdbProvider · WpdProvider │
└─────────────────────────────────────────────┘
```

- **框架**：WinUI 3 / Windows App SDK 1.8
- **语言**：C# / .NET 8（`net8.0-windows10.0.19041.0`）
- **数据库**：SQLite（Microsoft.Data.Sqlite + FTS5 全文索引）
- **日志**：Serilog
- **设备访问**：ADB 命令行 / WPD·MTP（Device.Interop COM）

---

## 📂 目录结构

```
FastTransfer2/
├── App.xaml · MainWindow.xaml     # 应用入口与主框架
├── Program.cs                     # 入口 + 运行时检测
├── Models/                        # 数据模型（Device/FileEntry/Workflow 等）
├── Services/                      # 核心服务（传输/搜索/重命名/工作流/日志/数据库）
├── Providers/                     # 传输通道实现（Local/Adb/Wpd）
├── Views/                         # 页面（文件管理器/搜索/重命名/工作流/设置等）
├── Assets/                        # 图标资源
├── tools/                         # 辅助脚本（图标生成等）
└── docs/                          # 设计文档
```

---

## ⚠️ 系统要求与已知限制

**系统要求**
- Windows 10 1809+（64 位）
- 建议 4GB 以上内存（全局索引大目录时）

**已知限制**
- Windows App SDK 框架限制：无法打包成单个 exe，需以文件夹形式分发
- ADB 传输需系统已安装 Android Platform Tools
- 全局搜索首次建索引较慢（属正常，支持增量续传与终止）

---

## 📜 版本历史

> **Latest** 为 **v2.0.0**（master 分支），v1 作为历史存档标记为 **Pre-release**（预发布）。

| 版本 | 分支 / Tag | Release 状态 | 说明 |
|------|-----------|--------------|------|
| **v2.0.0** | `master` | ✅ Latest（正式版） | 全新重构版：WinUI 3 现代化界面、三通道传输引擎、可视化自动化工作流、FTS5 全局搜索、增强批量重命名 |
| **v1.0.0** | `v1` / `v1.0.0` | 🔄 Pre-release（存档） | 初代版本：基础跨设备传输、MTP/ADB 支持、简单文件管理、自动化服务 |

> v1 源码保留在 [v1 分支](https://github.com/Yichenlemon/FastTransfer/tree/v1)，Release 位于 [v1.0.0](https://github.com/Yichenlemon/FastTransfer/releases/tag/v1.0.0)。

**v1 → v2 主要变化**：三通道传输引擎（ADB 多设备并发 + tar 流式、WPD 独立 STA 线程、断点续传）、双栏多标签文件管理器、多线程 FTS5 全局搜索、增强批量重命名、可视化自动化工作流画布、自包含免安装打包。详细对比见 [Releases 说明](https://github.com/Yichenlemon/FastTransfer/releases/tag/v2.0.0)。

---

## 👥 Contributors

感谢以下贡献者让 FastTransfer 变得更好：

<!-- readme: contributors -start -->

<a href="https://github.com/Yichenlemon">
  <img src="https://avatars.githubusercontent.com/u/Yichenlemon?s=64" width="48" height="48" alt="Yichenlemon" title="Yichenlemon" />
</a>

<!-- readme: contributors -end -->

- **[Yichenlemon](https://github.com/Yichenlemon)** — 项目作者 / 开发维护

欢迎通过 [Issue](https://github.com/Yichenlemon/FastTransfer/issues) 或 [Pull Request](https://github.com/Yichenlemon/FastTransfer/pulls) 参与贡献。

---

## 📄 许可

保留所有权利。© 2026 FastTransfer
