# GPUMonitorLite

[English](README.md) | **简体中文**

一个轻量的 Windows 11 原生桌面 GPU 监控工具，把显卡各引擎曲线、专用显存、共享内存、进程占用和 NVIDIA 硬件读数整合在同一个窗口里。

如果你也经常为了排查“哪张卡在忙、显存有没有溢到共享内存、卡有多热”，不得不一边开着任务管理器一边敲 `nvidia-smi`，这个工具就是为了省去来回切换而做的。它基于 WinUI 3 + Win2D 编写，纯只读、数据只留在内存里，没有后台常驻服务、没有游戏浮层，也不收集任何遥测。

> **当前进度**：硬件采集层、核心自动化测试、多 GPU 性能页、进程页和设置页均已可用；打包发布与 24 小时稳定性测试仍在后续计划中。硬件实测记录见 [docs/M1-validation.md](docs/M1-validation.md)。

---

## 1. 运行与编译前准备

你需要一台 **Windows 11 (x64)** 电脑，以及：

- **.NET 10 SDK**（仅装 Runtime 无法编译）
- **Windows 10/11 SDK**（WinUI 3 / Windows App SDK 编译依赖）
- **NVIDIA 驱动**（可选——仅用于读取温度、功耗、频率和进程 SM 活动；Intel / AMD 核显或独显依然可通过 Windows 性能计数器正常监控）

可以先在 PowerShell 里快速确认环境是否齐备：

```powershell
dotnet --list-sdks
Get-Counter -ListSet 'GPU Engine'
nvidia-smi
```

编译和日常使用都**不需要**安装 CUDA Toolkit。

---

## 2. 编译与启动

在项目根目录编译整个解决方案并直接运行桌面程序：

```powershell
dotnet build GPUMon.slnx -c Release
.\src\GPUMon.App\bin\x64\Release\net10.0-windows10.0.26100.0\win-x64\GPUMonitorLite.exe
```

如果想一打开就停在「进程」页，可以加上 `--processes` 参数：

```powershell
.\src\GPUMon.App\bin\x64\Release\net10.0-windows10.0.26100.0\win-x64\GPUMonitorLite.exe --processes
```

---

## 3. 使用说明

左侧导航栏分为 **性能**、**进程** 和 **设置** 三个页面。整套界面共享同一条后台采集链路，每轮只采一次样，切页不会额外增加系统开销。

### 性能页

布局贴近 Windows 11 任务管理器，上手基本没有学习成本：

- **多卡切换**：窗口较宽时，左侧栏会同时列出所有实体硬件显卡，展示实时 60 秒缩略曲线、当前利用率和专用显存；窗口拉窄时会自动收成顶部的下拉选卡框。切卡只切换右侧详情，没选中的卡依然在后台独立记录 60 秒历史，不会串数据。
- **2 × 2 引擎图**：每个子图顶部都有实时下拉菜单，列出 Windows 在这张卡上真实暴露的引擎。默认优先展示 **计算**、**3D**、**复制**、**视频解码**，如果驱动没暴露其中某类，会自动用其他真实引擎（如视频编码）补位，绝不凭空造一个假的 “CUDA” 标签。
- **内存曲线**：引擎图下方并排展示最近 60 秒的 **专用 GPU 内存** 和 **共享 GPU 内存** 曲线，右上角直接标出纵轴容量上限。
- **硬件与驱动详情**：展开底部的「硬件与驱动详情」可查看 LUID / 物理节点、Windows 计算引擎利用率；若为已通过 LUID + UUID 精确匹配验证的 NVIDIA 显卡，还会显示驱动版本、温度（°C）、功耗（W）、核心/显存频率（MHz）、NVML 核心/显存读写忙碌率以及驱动预留显存。核显或无法唯一匹配 NVML 的显卡会自动隐藏 NVIDIA 区块并说明原因，绝不借用其他卡的数据。
- **刷新速度与暂停**：顶部可随时切换 **高 (0.5 秒)**、**正常 (1 秒)**、**低 (4 秒)**。点击暂停会彻底停止采集；恢复后会重新预热计数器，并在曲线上留出清晰的时间缺口，而不是硬连一条误导人的直线。

### 进程页

用来快速定位究竟是哪个程序在吃算力或占显存：

- **筛选与搜索**：可按 **全部 GPU** 或某一张显卡筛选，也可以按进程名或 PID 实时搜索。
- **排序**：直接点列标题（或用上方排序下拉框）即可按 GPU 利用率、计算、SM、专用显存、共享内存、PID、名称升降序排列。真实零值（`0.0%`、`0 MiB`）永远排在缺失项（`N/A`）前面。
- **展开看明细**：点击行首箭头，或者直接**双击任意一行**，即可展开查看该进程在这张卡上触及的所有 Windows 引擎百分比、进程启动时间、身份校验状态，以及每个 `N/A` 项的具体原因。
- **多卡与仅占显存进程**：同一个 PID 同时使用多张卡时，会在列表里按卡分拆显示，方便分别排查；只占着显存但暂时没在计算的进程同样会保留可见，直到进程真正退出后自动清除。

### 设置页

- **外观与窗口**：支持跟随系统、浅色、深色三档主题，切换后窗口标题栏与 Win2D 曲线会同步变色；同时提供「窗口置顶」开关，方便边跑游戏或训练边盯状态。
- **采集控制与诊断**：同步控制更新速度与暂停/继续，支持手动重新枚举显示适配器，并集中展示当前的 PDH / NVML 诊断告警。

### 常用快捷键

| 快捷键 | 说明 |
| --- | --- |
| `Alt + 1` / `Alt + 2` / `Alt + 3` | 切换性能页、进程页与设置页 |
| `Ctrl + P` | 暂停或继续采集 |
| `Ctrl + Tab` / `Ctrl + Shift + Tab` | 切换下一张 / 上一张显卡 |
| `Ctrl + F` | 聚焦进程搜索框 |
| `F5` | 重新枚举显示适配器 |
| 双击进程行 | 展开或收起各引擎明细 |

---

## 4. 读数口径说明

Windows 的 GPU 计数器有几个容易让人困惑的地方，这里提前说清楚：

- **`N/A` 和 `0` 不是一回事**：`0` 表示读到了真实的空闲零值；`N/A` 表示驱动不支持、权限受限或该轮无有效读数。程序不会把缺失值悄悄显示成 `0`。
- **为什么 NVIDIA 显卡的「计算」列有时显示 `N/A`**：在部分较新的 NVIDIA 驱动下，CUDA 内核工作会被归入 Windows 的 **3D** 引擎，驱动并不向 PDH 暴露独立的 `Compute` 或 `CUDA` 引擎（已在 RTX 4070 Ti SUPER 实测确认，详见 [docs/M1-validation.md](docs/M1-validation.md)）。本工具不会拿 3D 利用率冒充计算列，而是如实将 Windows 计算列显示为 `N/A`，并把 NVIDIA 提供的进程级 **SM** 活动单独列出一列（注意 SM 同时包含图形和计算活动）。
- **为什么把进程显存加起来不等于整卡显存**：共享 GPU 内存可能被多个进程同时引用。整卡显存直接读取 Windows 适配器级计数器，不用进程明细简单相加。
- **权限受限的系统进程**：普通用户权限下，部分系统进程或提权进程无法读取名称和启动时间。列表会保留可核实的 PID 与 GPU 读数，名称记为 `N/A` 并提示受限原因。

---

## 5. 测试、命令行探针与开销测量

如果你想不启动界面直接看数据，或者改完代码跑一遍回归测试：

```powershell
# 运行核心自动化测试（26 项：多卡隔离、PID 复用、时间缺口、排序等）
dotnet run --project tests/GPUMon.Core.Tests -c Release --no-build

# 运行 M1 离线映射检查（10 项）
dotnet run --project tools/GPUMon.Probe -c Release --no-build -- --check-mapping

# 终端实时看板（M 切换排序，←/→ 翻页，Tab 切卡，Q/Esc 退出）
dotnet run --project tools/GPUMon.Probe -c Release --no-build -- --live

# 默认 NVML 采样（间隔约 1 秒输出两行 JSON）
dotnet run --project tools/GPUMon.Probe -c Release --no-build

# Windows PDH + NVML 联合采样 5 轮（可在次数后追加指定 PID）
dotnet run --project tools/GPUMon.Probe -c Release --no-build -- --windows 5
```

如果想测一下桌面应用自身在 Release 模式下的 CPU、GPU 与内存开销（PowerShell 7）：

```powershell
.\scripts\measure-app.ps1 -WarmupSeconds 60 -Samples 300
```

项目还附带了一个可选的 CUDA 实机负载验证脚本（`./scripts/verify-m1.ps1`，需要支持 `sm_75` 及以上 PTX 的 NVIDIA 显卡），会临时分配 256 MiB 显存与 64 MiB 锁页内存并执行约 5.5 秒计算，日志输出到被忽略的 `artifacts/` 目录。常规启动绝对不会触发任何测试负载。

---

## 6. 目录结构

- `src/GPUMon.Hardware` — 纯 P/Invoke 封装的 DXGI、D3DKMT、Windows PDH、NVML 会话与进程信息读取。
- `src/GPUMon.Core` — 不可变快照、多卡与 PID 复用追踪、60 秒单调时间窗口、防重入采集服务以及格式化/排序逻辑。
- `src/GPUMon.App` — WinUI 3 + Win2D 桌面界面（性能页、进程页、设置页），共用单一 `MonitorSession`。
- `tests/GPUMon.Core.Tests` — 基于虚拟时钟与可重放样本的离线自动化测试。
- `tools/GPUMon.Probe` — 只读命令行探针、终端看板、离线映射验证与 M1 负载程序。
- `scripts/` — M1 验证脚本与应用开销测量脚本。

---

## 7. 隐私与安全边界

- **严格只读**：只调用本机系统与驱动监控接口，不修改任何频率、电压、风扇曲线或功耗墙。
- **仅驻留内存**：默认不写磁盘日志、不监听网络端口、不向外部上传任何数据。

---

## 8. 问题反馈

如果遇到异常，提 Issue 时请顺手附上 Windows 版本、显卡型号、驱动版本、采样间隔和复现步骤；贴日志前记得先去掉其中的用户名、本机路径和设备标识。
