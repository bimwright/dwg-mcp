<!-- mcp-name: io.github.bimwright/dwg-mcp -->

<p align="center">
  <img src="https://raw.githubusercontent.com/bimwright/.github/master/assets/logos/dwg-mcp.png" alt="dwg-mcp" width="160" />
</p>

<h1 align="center">dwg-mcp</h1>

<p align="center">
  面向 Autodesk AutoCAD 2022-2027 的本地 Model Context Protocol (MCP) 网关。
</p>

<p align="center">
  <a href="https://github.com/bimwright/dwg-mcp/actions/workflows/build.yml"><img src="https://github.com/bimwright/dwg-mcp/actions/workflows/build.yml/badge.svg" alt="build" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-Apache%202.0-blue.svg" alt="license" /></a>
  <a href="#支持版本"><img src="https://img.shields.io/badge/AutoCAD-2022--2027-186BFF" alt="AutoCAD 2022-2027" /></a>
  <a href="#工具"><img src="https://img.shields.io/badge/MCP-84%20tools-6C47FF" alt="MCP 84 tools" /></a>
  <a href="https://github.com/bimwright/dwg-mcp/releases/latest"><img src="https://img.shields.io/github/v/release/bimwright/dwg-mcp" alt="latest release" /></a>
  <a href="https://bimwright.dev"><img src="https://img.shields.io/badge/website-bimwright.dev-0B5FFF" alt="website: bimwright.dev" /></a>
</p>

<p align="center">
  <a href="README.md">English</a> | <a href="README.vi.md">Tiếng Việt</a> | 简体中文 | <a href="README.ja.md">日本語</a>
</p>

## 概述

`dwg-mcp` 将支持 MCP 的 AI 客户端 (Claude、Antigravity、Codex、Grok Build、Pi、OpenCode、Devin、Kilo、Hermes、OpenClaw 及其他 stdio MCP 客户端) 通过原生 ObjectARX .NET API 直接连接到本地 Autodesk AutoCAD 2022-2027 会话。支持实体、图层与块查询、DWG 几何绘制与编辑、视图截图、DXF 导出、注释更新以及 C# 脚本执行，全部在本地运行，无需云端中转。

| 项目 | 说明 |
|---|---|
| 宿主应用 | Autodesk AutoCAD 2022-2027 (Windows) |
| 架构 | .NET 10 MCP stdio 服务端 + 按年份编译的进程内 AutoCAD 插件 |
| 本地传输 | 本地回环 TCP (2022-2024) 与命名管道 (2025-2027)，带会话令牌认证 |
| 工具规模 | 10 个工具集共 84 个类型化工具 (裸启动默认 60 个)，附带 C# 脚本与 ToolBaker |
| 安全控制 | `--read-only` 模式 (31 个只读工具)、PID 与文档锁定、原子批处理、禁用 LISP |
| MCP 协议 | MCP stdio (工具、提示词、显式权限注解、响应大小预算) |
| 许可证 | Apache-2.0 |

## 核心能力

| 领域 | 支持的操作 |
|---|---|
| 查询与审计 | 大图纸概览分析、密集区域分带 (`cluster_bands`)，按图层、类型或 WCS 包围盒分页查询实体。 |
| 绘图与编辑 | 创建直线、圆、圆弧、多段线、矩形、椭圆、点与光栅图像；移动、旋转、缩放、复制、偏移、删除及 `atomic=true` 事务批处理。 |
| 块、注释与标注 | 列出、插入、分解并读写块属性；创建单行/多行文字、多重引线、表格以及线性、对齐、半径和直径标注。 |
| 图纸与导出 | 列出最近与已打开图纸、打开或切换图纸、读写白名单系统变量、保存、支持 `dry_run` 的清理以及导出 DXF。 |
| 视觉检查 | 全图/窗口/实体缩放；通过 `CapturePreviewImage` 截取原生视口图像、局部放大检查并恢复视角。 |
| 文本与 Unicode 排版 | 空间聚类图纸文本、将 SHX 字体规范为 `Bimwright_Unicode`、适配字高并在单事务内批量更新 DBText/MText。 |
| C# 脚本与 ToolBaker | 运行同步 Roslyn C# 脚本，支持独立 JSON `data` 与 `compile_only` 诊断；将高频流程固化为可复用工具。 |
| 宿主界面与变更历史 | 查看实时活动浮窗 (`MCPTOAST`)、会话历史 (`MCPHISTORY`)、带 `dwg:` 跳转链接的报告窗口 (`MCPREPORTS`) 及按图纸保存的 SQLite 历史。 |

## 实测示例

[![通过 dwg-mcp 在 AutoCAD 2025 中原生绘制的 ISO A1 总布置图：平面图、A-A 剖面图、底板与法兰大样、原生 BOM 表及 BIMwright 标题栏](.github/assets/showcase/autocad-engineering-sheet.png)](.github/assets/showcase/autocad-engineering-sheet.png)

*AutoCAD 2025 原生 ISO A1 工程图 (494 个原生实体：属性块、填充、标注、原生 BOM 表格与光栅徽标)，通过 `dwg_send_code`、`dwg_attach_image` 与 `dwg_capture_view_image` 生成。点击查看全分辨率原图 (`3308 x 2337`)。*

已在 AutoCAD 2025 完成 78 个工具基准测试 ([基准报告](docs/benchmarks/2026-11-23-autocad-2025.md)) 并在实际施工图中累计 220 次生产调用。

可直接尝试的示例指令：

- "分析当前 DWG 概览，列出模型空间中实体最多的图层，并生成带 AutoCAD 实体跳转链接的报告。"
- "先评估句柄 `7F5AD` 和 `7F5AE` 的变更影响，将其移动到图层 `A-NOTE` 并回读属性确认。"
- "在 `(1200, 450)` 插入块 `VALVE-CHECK`，将属性标签设为 `V-104`，并截取该区域视图。"
- "在图层 `A-DIM` 沿轴网添加线性标注，使用 `dry_run=true` 预览可清理对象，并将图纸导出为 DXF。"

## 快速开始

### 方式 1：由 AI Agent 自动安装

将以下提示词粘贴到具备本地终端权限的 AI Agent (Claude、Antigravity、Codex、Grok Build、Pi、OpenCode、Devin、Kilo、Hermes、OpenClaw 等)：

```text
Check the current version of AutoCAD in this PC and install the BIMwright dwg-mcp latest release for me
```

### 方式 2：手动安装 (Windows 安装程序或 PowerShell ZIP)

**Windows 安装程序（.exe，自 v2.6.1 起）：** 从 [GitHub Releases](https://github.com/bimwright/dwg-mcp/releases/latest) 下载 `DwgMcp.Setup-<tag>-win-x64.exe`，关闭 AutoCAD 后运行，然后选择 AutoCAD 版本和要连接的 AI 应用。无需管理员权限。该文件尚未进行代码签名，如果 Windows 在运行前提示确认，请先与 `.sha256` 文件核对。如需卸载，请打开 **Windows 设置 -> 应用 -> 安装的应用 -> dwg-mcp**。

**PowerShell Setup ZIP：**

1. **下载最新版本：** 打开 [GitHub Releases](https://github.com/bimwright/dwg-mcp/releases/latest)，下载 `DwgMcp.Setup-<tag>-win-x64.zip` 并解压。
2. **运行安装脚本：** 关闭 AutoCAD，在解压目录打开 PowerShell，先用 `-WhatIf` 预览再执行安装：

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1 -WhatIf
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

3. **或从源码安装：** 克隆仓库、编译并按本地 AutoCAD 年份运行安装脚本：

```powershell
git clone https://github.com/bimwright/dwg-mcp.git
cd dwg-mcp
dotnet build src/Bimwright.Dwg.sln
powershell -ExecutionPolicy Bypass -File .\scripts\install.ps1 -Years 2024
```

**验证安装：** 重启 AI 客户端，在 AutoCAD 中打开任意 DWG，让 Agent 调用 `dwg_get_drawing_info`。

完整说明 (升级、卸载、NuGet、Claude Desktop MCPB 及各客户端配置)：[docs/install.md](docs/install.md) | [docs/mcp-client-wiring.md](docs/mcp-client-wiring.md)。

## 架构

```text
AI 客户端 (Claude / Antigravity / Codex / Grok Build / Pi / OpenCode / ...)
  |  MCP over stdio
  v
Bimwright.Dwg.Server (.NET 10 控制台网关)
  |  本地回环 TCP (2022-2024) 或命名管道 (2025-2027) + 会话令牌
  v
Bimwright.Dwg.Plugin (AutoCAD 2022-2027 插件壳)
  |  Application.Idle 调度 + Document.LockDocument()
  v
Autodesk AutoCAD .NET API (ObjectARX 2022-2027)
```

- 双本地进程：服务端不引用 AutoCAD SDK，未安装 AutoCAD 也可编译与测试。
- 主线程安全：`DwgApiExecutor` 与 `MainThreadExecutor` 在锁定当前文档前通过 `Application.Idle` 串行调度请求。
- 线程模型、目标发现、Roslyn 隔离与协议细节见 [ARCHITECTURE.md](ARCHITECTURE.md)。

## 支持版本

| 版本 | ObjectARX | 插件目标框架 | 传输方式 | 说明 |
|---|---|---|---|---|
| AutoCAD 2022-2024 | 24.1-24.3 | `net48` | 回环 TCP | 共享源码按年份编译 |
| AutoCAD 2025-2026 | 25.0-25.1 | `net8.0-windows` | 命名管道 | 避免 Windows 回环防火墙弹窗 |
| AutoCAD 2027 | 26.0 | `net10.0-windows` | 命名管道 | 原生 .NET 10 宿主目标 |

发布的 Setup ZIP 已预打包全部 6 个 AutoCAD 年份插件 (`2022-2027`)，可在 `manifest.json` 中核验。

## 工具

| 工具集 | 默认启用 | 只读数 | 总数 | 示例 |
|---|---:|---:|---:|---|
| `query` | 是 | 12 | 12 | `dwg_health`, `dwg_get_drawing_profile`, `dwg_query_entities`, `dwg_cluster_bands`, `dwg_inspect_lisp` |
| `modify` | 是 | 0 | 21 | `dwg_create_layer`, `dwg_create_line`, `dwg_create_polyline`, `dwg_move_entities`, `dwg_erase_entities` |
| `meta` (`code`) | 是 | 10 | 21 | `dwg_switch_target`, `dwg_open_drawing`, `dwg_survey_change_impact`, `dwg_batch_execute`, `dwg_send_code` |
| `view` | 是 | 3 | 6 | `dwg_zoom_extents`, `dwg_zoom_to_entity`, `dwg_capture_view_image`, `dwg_inspect_view_region`, `dwg_restore_view` |
| `toolbaker` | 可选 | 3 | 6 | `dwg_list_baked_tools`, `dwg_run_baked_tool`, `dwg_list_bake_suggestions`, `dwg_accept_bake_suggestion` |
| `annotation` | 可选 | 0 | 4 | `dwg_create_text`, `dwg_create_mtext`, `dwg_create_leader`, `dwg_create_table` |
| `block` | 可选 | 2 | 5 | `dwg_list_blocks`, `dwg_get_block_attributes`, `dwg_insert_block`, `dwg_set_block_attributes`, `dwg_explode_block` |
| `dimension` | 可选 | 0 | 4 | `dwg_create_linear_dimension`, `dwg_create_aligned_dimension`, `dwg_create_radial_dimension`, `dwg_create_diameter_dimension` |
| `export` | 可选 | 0 | 1 | `dwg_export_dxf` |
| `drawing` | 可选 | 1 | 4 | `dwg_get_variables`, `dwg_set_system_variable`, `dwg_save_drawing`, `dwg_purge_drawing` |

裸启动默认启用 60 个工具 (只读模式 25 个)。`install.ps1` 会写入 `"toolsets": ["all"]` 启用全部 84 个工具 (`--read-only` 下为 31 个只读工具)。
完整工具目录：[docs/tools.md](docs/tools.md)。基准测试：[docs/benchmarks/2026-11-23-autocad-2025.md](docs/benchmarks/2026-11-23-autocad-2025.md)。

## 安全与权限

- 仅限本地回环通信，每次启动生成 32 字节 CSPRNG 会话令牌校验请求。
- 写入前必须通过 `dwg_switch_target` 显式确认 PID 与当前活动文档。
- `--read-only` 在工具注册阶段彻底移除全部写入与代码执行工具。
- 第三方与历史遗留 AutoLISP 脚本长期存在未审计副作用与安全风险，因此 `dwg_run_lisp` 始终完全禁用。请使用 `dwg_inspect_lisp` 静态分析旧 `.lsp` 逻辑而不执行，由 AI Agent 使用类型化工具或受控同步 C# (`dwg_send_code`，支持 `--disable-send-code` 与 `MCPDISABLECODE`) 有意识地重写所需流程。
- 请勿放行宽泛通配符 `mcp__dwg-mcp__*`，请使用 [docs/safety.md](docs/safety.md) 中经过测试校验的 31 个只读白名单。
- 详细安全策略、自动模式、响应预算与可选日志：[docs/safety.md](docs/safety.md) | [docs/configuration.md](docs/configuration.md)。

## 文档索引

| 文档 | 主题 |
|---|---|
| [ARCHITECTURE.md](ARCHITECTURE.md) | 进程模型、线程调度、实例发现、Roslyn 脚本与协议 |
| [AGENTS.md](AGENTS.md) | 面向 AI Agent 的安装与操作指南 |
| [docs/install.md](docs/install.md) | Setup ZIP、升级、卸载、NuGet、Claude Desktop MCPB 与源码编译 |
| [docs/mcp-client-wiring.md](docs/mcp-client-wiring.md) | Claude、Antigravity、Codex、Grok Build、Pi、OpenCode、Devin、Kilo、Hermes、OpenClaw 配置 |
| [docs/tools.md](docs/tools.md) | 全部 84 个 MCP 工具参考、空间分页与输出路径策略 |
| [docs/configuration.md](docs/configuration.md) | CLI 参数、环境变量、响应预算、输出工件与调用日志 |
| [docs/safety.md](docs/safety.md) | 目标锁定、只读白名单、权限策略、C# 脚本、LISP 限制与健康检查 |
| [PRIVACY.md](PRIVACY.md) | 无遥测说明、关闭 GitHub 更新检查、本地数据清单与 AI 客户端边界 |
| [docs/host-ui.md](docs/host-ui.md) | 活动浮窗、会话历史、报告窗口与按图纸变更历史 |
| [docs/workflows.md](docs/workflows.md) | 大图纸审计、安全编辑、Unicode 文本规范与冒烟检查清单 |
| [docs/benchmarks/2026-11-23-autocad-2025.md](docs/benchmarks/2026-11-23-autocad-2025.md) | AutoCAD 2025 全部 78 个工具公开基准 |
| [CHANGELOG.md](CHANGELOG.md) | 版本历史与发布说明 |

问题或反馈：<https://bimwright.dev/feedback>

## bimwright 家族

| 仓库 | 定位 | 许可证 |
|---|---|---|
| [rvt-mcp](https://github.com/bimwright/rvt-mcp) | Autodesk Revit 2022-2027 MCP 网关 | Apache-2.0 |
| [dwg-mcp](https://github.com/bimwright/dwg-mcp) | Autodesk AutoCAD 2022-2027 MCP 网关 (本仓库) | Apache-2.0 |
| [nwd-mcp](https://github.com/bimwright/nwd-mcp) | Autodesk Navisworks Manage 2022-2027 MCP 网关 | Apache-2.0 |
| [ipt-mcp](https://github.com/bimwright/ipt-mcp) | Autodesk Inventor 2022-2027 MCP 网关 | Apache-2.0 |
| [bim-wiki](https://github.com/bimwright/bim-wiki) | 双语 BIM 知识库 (ISO 19650 与越南 BIM 法规) | CC-BY-SA 4.0 |

## 许可证

[Apache License 2.0](LICENSE)。第三方声明：[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。Autodesk、AutoCAD 与 DWG 为 Autodesk, Inc. 的商标；bimwright 是独立的开源项目。
