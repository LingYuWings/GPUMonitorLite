# GPUMonitorLite

GPUMonitorLite 是面向 Windows 11 x64 的 GPU 桌面监控工具。目标是在同一页查看计算引擎、专用显存和共享内存最近 60 秒的变化，并用 NVIDIA 硬件读数补充温度、频率和功耗。解决方案和程序集沿用 GPUMon 短名。

**状态**　开发准备阶段。当前没有可安装的监控应用。功能范围和验收方式见 [SPEC.md](SPEC.md)。

## 设计

- C# 和 .NET 10 实现采集服务，WinUI 3 / XAML 构建桌面界面，Win2D 绘制实时曲线。
- Windows PDH 提供引擎和内存计数器，DXGI 标识显卡，NVML 提供 NVIDIA 硬件指标。
- 默认每秒采样一次。缺失读数显示为 N/A，保留真实的零值。
- 数据默认仅驻留本机内存。首版不启动网络服务，也不修改显卡参数。

## 开发准备

在 Windows 11 x64 上使用 PowerShell、Git 和 .NET 10 SDK。仅安装 .NET Runtime 无法编译。可用以下命令检查环境。

~~~powershell
git --version
dotnet --list-sdks
Get-Counter -ListSet 'GPU Engine'
nvidia-smi
~~~

性能计数器名称可能随系统语言变化。最后一条仅用于 NVIDIA 显卡的交叉检查。图形界面开发还需要 Windows SDK、Windows App SDK 和 WinUI 构建工具。硬件验证阶段不依赖 CUDA Toolkit。

## 开发顺序

1. 验证本机计数器、设备映射和 NVML 可用性。
2. 实现采集、缓存和自动化测试，验证多卡隔离与进程归属。
3. 实现多 GPU 性能页，同时监控各卡并独立保留 60 秒历史，对照任务管理器验证。
4. 实现进程页和硬件详情。按进程和显卡查看总体利用率、计算引擎占用、专用显存和共享内存，支持筛选与排序。

多卡和进程页均为待开发功能，详见 [开发清单与验收场景](SPEC.md)。

提交问题时请注明 Windows 版本、显卡型号、驱动版本、复现步骤和采样间隔。请先移除日志中的用户名、进程路径和设备标识。

## 运行硬件探针

当前解决方案包含硬件库和只读命令行探针。使用 .NET 10 SDK 在项目根目录执行以下命令。

~~~powershell
dotnet build GPUMon.slnx -c Release
dotnet run --project tools/GPUMon.Probe -c Release --no-build
nvidia-smi --query-gpu=memory.total,memory.reserved,memory.used,temperature.gpu --format=csv
~~~

探针从系统目录加载 nvml.dll，间隔约一秒输出两行 JSON。UsedBytes、ReservedBytes 和 TotalBytes 分别表示 NVML v2 返回的已用、预留和总显存，除以 1048576 可换算为 MiB。旧驱动缺少 v2 接口时显存项为 null。GpuPercent 和 MemoryIoPercent 为 NVIDIA 的忙碌时间比例，不能替代 Windows 每个引擎的利用率。探针尚未接入 PDH 或图形界面。
