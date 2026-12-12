# llama.cpp 更新器

在 Windows 上一键获取 [ggml-org/llama.cpp](https://github.com/ggml-org/llama.cpp) 官方 CUDA 构建的图形化更新工具。液态玻璃 / Windows 11 云母两种主题，跟随系统深浅色。

![截图](screenshot.png)

## 功能

- **版本列表**：读取 GitHub 官方 Releases（含稳定版 `v*` 与构建版 `b*`），支持筛选、按标签查找、加载更早的版本。
- **N 卡优化标注**：自动识别涉及 CUDA / NVIDIA 后端、MoE、Qwen 推理性能改进的版本，可一键只看这些版本。
- **更新日志**：完整渲染 GitHub Markdown（标题、列表、表格、代码块、链接、#PR、@用户），可切换为 Google 翻译的中文版并保持排版。
- **高速下载**：HTTP 分段并行下载，实时显示速度曲线与剩余时间，下载后校验 SHA-256。
- **CUDA 运行库复用**：本地 DLL 与官方运行库逐文件一致时自动跳过下载。
- **事务式安装**：替换过程中断可自动回滚，不再保留冗余备份。
- **本地诊断**：显卡、驱动、CUDA DLL、运行记录一览，可导出报告。
- **自我更新**：启动时检查本项目的新版本（不消耗 GitHub API 限额），一键下载、校验、替换并自动重启。
- **省 API**：条件请求 + 本地缓存，限额用尽时自动显示缓存列表。
- **设置**：主题风格与颜色模式、动画完整度、渲染方式与帧率、自动更新方式、网络代理（直连 / 系统 / 自定义 HTTP·SOCKS5）、下载线程数、是否保留安装包。

## 使用

1. 从 [Releases](https://github.com/Sylvan24/Llama.cpp-Updater/releases) 下载 `LlamaUpdater.exe`（单文件，无需安装 .NET）。
2. 放到 llama.cpp 所在目录运行（或在程序内“更改”安装目录）。
3. 选择版本 → 安装 / 更新。

> 可选：设置环境变量 `GITHUB_TOKEN` 以提高 GitHub API 调用限额。

## 构建

需要 .NET 8 SDK：

```powershell
dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish
```

## 依赖

- [WPF UI](https://github.com/lepoco/wpfui) — Fluent 控件库
