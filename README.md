# GPUMonitorLite

GPUMonitorLite 是面向 Windows 11 x64 的原生 GPU 桌面监控工具。目标是在一个轻量窗口内直观查看多张显卡的引擎利用率、专用显存与共享内存最近 60 秒的变化，按进程与显卡追踪 GPU 资源归属，并用 NVIDIA NVML 读数补充温度、功耗、核心/显存频率与驱动信息。解决方案与程序集沿用 `GPUMon` 短名。

**状态**　已完成 M1（硬件探针与数据归属验证）、M2（采集核心与 26 项自动化测试）、M3（WinUI 3 + Win2D 多 GPU 性能页）与 M4（进程页、设置页与资源清理）。发布打包与 24 小时稳定性验收（M5）待完成。参见 [M1 验证报告](docs/M1-validation.md) 与 [需求规格](SPEC.md)。

## 功能与设计

- **技术栈**：C# / .NET 10 实现采集核心与硬件接口，WinUI 3 / XAML + `CommunityToolkit.Mvvm` 构建桌面界面，Win2D 绘制实时折线与渐变填充曲线。
- **数据来源**：Windows PDH 提供引擎与适配器/进程内存计数器，DXGI + D3DKMT 识别与过滤实体硬件适配器，CUDA Driver API + UUID 校验与 NVML 的一对一设备关联（禁止按枚举序号猜测）。
- **性能页（多 GPU）**：采用 Windows 11 任务管理器布局，宽屏展示多卡侧栏缩略曲线、窄屏自动切换紧凑下拉选卡；2×2 引擎图优先展示计算、3D、复制、视频解码（按实机枚举动态补位，绝不虚构 CUDA 标签），下方展示专用显存与共享 GPU 内存 60 秒曲线及硬件/驱动详情；支持 0.5 秒 / 1 秒 / 4 秒更新速度、暂停与恢复留出时间缺口。
- **进程页**：支持全部 GPU / 单卡筛选、按进程名或 PID 搜索、点击列头排序（`N/A` 始终排在真实零值之后）、双击或点击箭头展开查看各 Windows 引擎利用率明细与缺失原因说明；严格处理进程退出、PID 复用与受限访问。
- **设置与边界**：支持跟随系统 / 浅色 / 深色主题切换（同步标题栏与 Win2D 图表）、窗口置顶、拓扑刷新与实时诊断状态查看。数据默认仅驻留本机内存，不落盘、不发送遥测、不开放端口，也不修改任何显卡频率、风扇或功耗参数。

## 项目结构

- `src/GPUMon.Hardware`：纯 P/Invoke 硬件采集层（DXGI/D3DKMT、Windows PDH、NVML 会话与进程元数据读取）。
- `src/GPUMon.Core`：不可变快照模型、多卡拓扑与离线/重枚举追踪、进程身份与 PID 复用追踪、60 秒单调时间窗口缓存、防重入后台采集服务及表现辅助逻辑。
- `src/GPUMon.App`：WinUI 3 + Win2D 桌面应用（性能页、进程页、设置页、共享采集会话与异常退出清理）。
- `tests/GPUMon.Core.Tests`：离线可重放核心自动化测试（覆盖多卡隔离、引擎聚合、空值与零值、PID 复用、单调窗口淘汰、暂停/恢复与防重入）。
- `tools/GPUMon.Probe`：只读命令行硬件探针、终端实时看板（`--live`）、离线映射检查（`--check-mapping`）与 M1 CUDA 验证负载（`--cuda-workload`）。
- `scripts/`：M1 实机负载验证（`verify-m1.ps1` / `summarize-m1.ps1`）与应用开销测量脚本（`measure-app.ps1`）。

## 开发准备

在 Windows 11 x64 上需要 Git、.NET 10 SDK（仅安装 Runtime 无法编译）以及 Windows 10/11 SDK（用于构建 WinUI 3 应用）。可用以下命令检查本机环境：

~~~powershell
git --version
dotnet --list-sdks
Get-Counter -ListSet 'GPU Engine'
nvidia-smi
~~~

性能计数器名称可能随系统语言变化；本程序通过英文计数器路径（`PdhAddEnglishCounterW`）读取。最后一条仅用于 NVIDIA 显卡交叉核验。硬件验证阶段不依赖 CUDA Toolkit。

## 构建与运行桌面应用

在项目根目录使用 .NET 10 SDK 构建全方案并启动 WinUI 3 桌面应用：

~~~powershell
dotnet build GPUMon.slnx -c Release
.\src\GPUMon.App\bin\x64\Release\net10.0-windows10.0.26100.0\win-x64\GPUMonitorLite.exe
~~~

启动时追加 `--processes` 可直接进入进程页。

- **快捷键**：`Alt+1 / Alt+2 / Alt+3` 切换性能、进程与设置页；`Ctrl+P` 暂停/继续采样；`Ctrl+Tab` / `Ctrl+Shift+Tab` 切换显卡；`Ctrl+F` 聚焦进程搜索框；`F5` 重新枚举显示适配器；双击进程行展开/收起引擎明细。

## 运行测试与命令行探针

~~~powershell
# 运行 M2–M4 核心自动化测试（26 项）
dotnet run --project tests/GPUMon.Core.Tests -c Release --no-build

# 运行 M1 离线映射检查（10 项）
dotnet run --project tools/GPUMon.Probe -c Release --no-build -- --check-mapping

# 终端实时看板（按 M 切换排序，←/→ 翻页，Tab 切卡，Q/Esc 退出）
dotnet run --project tools/GPUMon.Probe -c Release --no-build -- --live

# 默认 NVML 采样（间隔约 1 秒输出两行 JSON）
dotnet run --project tools/GPUMon.Probe -c Release --no-build

# Windows PDH + NVML 联合采样 5 轮（可在次数后追加指定 PID）
dotnet run --project tools/GPUMon.Probe -c Release --no-build -- --windows 5
~~~

- NVML 输出中 `UsedBytes`、`ReservedBytes` 与 `TotalBytes` 来自 `nvmlDeviceGetMemoryInfo_v2`（除以 `1048576` 换算为 MiB），旧驱动缺少 v2 接口时返回 `null`。`GpuPercent` 与 `MemoryIoPercent` 为 NVIDIA 忙碌时间比例，不能替代 Windows 各引擎利用率。
- 实机 M1 验证可使用 PowerShell 7 运行 `./scripts/verify-m1.ps1`（需支持 `sm_75` PTX 的 NVIDIA 显卡与驱动），结果写入被 `.gitignore` 忽略的 `artifacts/` 目录。

## 测量应用开销

打开 Release 版桌面应用，保持目标页面可见且采样间隔为 1 秒，使用 PowerShell 7 运行：

~~~powershell
.\scripts\measure-app.ps1 -WarmupSeconds 60 -Samples 300
~~~

多个实例同时运行时追加 `-ProcessId <PID>`。CPU 百分比按逻辑处理器总数归一化，GPU 百分比取本进程每轮最忙引擎平均值，内存以 MiB 显示工作集与私有提交量。

## 反馈问题

提交问题时请注明 Windows 版本、显卡型号、驱动版本、复现步骤与采样间隔，并请先移除日志中的用户名、进程路径和设备标识。
