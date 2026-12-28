# M1 验证报告 · Windows GPU 数据归属

2026-12-28 · Windows 11 x64 · GeForce RTX 4070 Ti SUPER · 驱动 621.47

**结论**　可以按进程和设备读取 Windows 引擎利用率、专用显存及共享 GPU 内存。此驱动把测试 CUDA 内核的工作记在 3D 引擎。进程级 NVIDIA SM 读数可用，但无法仅凭这些指标把任意进程的 CUDA 和图形工作拆开。双实体卡尚待实机验证。

## 1. 实际负载

测试进程先建立 CUDA 上下文，再分配 256 MiB 设备内存和 64 MiB 锁页主机内存，执行约 5.5 秒间歇浮点计算、停止计算但保留内存、释放内存，最后退出。两轮均回读首个线程的结果 4096.9995，通过数值范围检查。每轮预热后采 24 点，PDH 查询及计数器数组读取均未报错。

| 阶段 | 进程最忙引擎 | 进程专用 MiB | 进程共享 MiB |
| --- | ---: | ---: | ---: |
| CUDA 上下文就绪 | 0% | 183.340 | 76 |
| 分配后静置 | 0% | 439.465 | 140 |
| 第 2 轮稳定计算 | 31.97–38.37% | 439.465 | 140 |
| 停算后静置 | 0% | 439.465 | 140 |
| 释放后 | 0% | 183.340 | 76 |
| 退出后 | 无进程行 | — | — |

两轮专用用量均上升 256.125 MiB，共享用量上升 64 MiB。测得的专用增量比请求量多 0.125 MiB，未单独归因。测试进程退出后两轮各有 5 个采样点无该 PID。分配与停算边界的采样窗口可能跨阶段，不能把刚停算的第一个读数解释成持续负载。

| 测试轮次 | CUDA 内核启动次数 | 进程 3D 引擎均值 | 进程 NVIDIA SM 均值 |
| --- | ---: | ---: | ---: |
| 第一轮 | 28,365 | 45.76% | 20.2% |
| 第二轮 | 25,184 | 36.18% | 19.0% |

每轮取计算阶段末尾五个采集点，各点取同一 PID 最新的不同 NVML 样本。两来源的时间窗口独立。无 NVML 进程样本时保留空值。SM 包含图形与计算活动，不能当作 CUDA 专属利用率或理论算力达成率。测试中知道工作性质，是因为测试进程的负载由本项目生成。[NVIDIA 进程样本字段](https://docs.nvidia.com/deploy/nvml-api/620/api/structnvmlProcessUtilizationSample__t.html)

## 2. 任务管理器实机对照

第二轮查看任务管理器「性能 → GPU 0」。只显示一张 RTX 4070 Ti SUPER，四张图为 3D、Copy、Video Encode、Video Decode。专用容量 16.0 GB，共享上限 47.9 GB。PCI 位置为总线 11、设备 0、功能 0，与 nvidia-smi 的 0B:00.0 相符。

容量也需区分来源。DXGI 专用容量为 15.685 GiB，NVML 总量为 15.992 GiB，差额恰为驱动报告的 315 MiB 预留量。本机要对齐任务管理器的 16.0 GB，可使用已验证设备的 NVML 总量作为容量，Windows 用量仍读取 PDH。DXGI 共享上限为 47.907 GiB。这个差额只在本机验证，不能对其他显卡硬编码。

下表为同一轮的界面读数与最近的探针采样。时间为 UTC，省略日期与小时 01。两者非同步刷新。探针列取整卡最忙引擎，进程列仅取负载 PID。

| 界面分秒 | 界面 GPU | 探针分秒 | 探针 GPU | 测试进程 GPU | 界面专用 / 共享 GB | 探针专用 / 共享 GiB |
| --- | ---: | --- | ---: | ---: | --- | --- |
| 37:15.542 | 18% | 37:16.001 | 18.75% | 0% | 2.1 / 0.2 | 2.08 / 0.20 |
| 37:19.063 | 18% | 37:19.070 | 20.06% | 0% | 2.3 / 0.3 | 2.32 / 0.26 |
| 37:21.923 | 55% | 37:22.153 | 55.03% | 37.41% | 2.3 / 0.3 | 2.32 / 0.26 |
| 37:25.441 | 57% | 37:25.222 | 55.80% | 38.37% | 2.3 / 0.3 | 2.32 / 0.26 |
| 37:29.716 | 29% | 37:29.348 | 29.29% | 0% | 2.3 / 0.3 | 2.32 / 0.26 |

五个观察点整卡差值最大 2.06 个百分点。第二轮整卡温度 40–49 °C，界面计算期间观察到 48–50 °C。该对照不替代 M3 的 60 秒分类负载验收。任务管理器进程页当时未显示 GPU 列，未完成进程行的直接界面对照。另用 PowerShell Get-Counter 复核 Taskmgr.exe 自身，专用 14,778,368 字节、共享 1,777,664 字节，与探针一致。该复核使用相同的 Windows 计数器来源。

## 3. 接口与计算口径

- [微软对任务管理器的说明](https://devblogs.microsoft.com/directx/gpus-in-the-task-manager/)指出数据来自 WDDM 的 VidSch 调度器和 VidMm 显存管理器。整卡显示该卡最忙引擎，进程摘要则取该进程跨所有卡最忙的引擎。任务管理器内部具体调用链未验证。
- 本项目通过 [PDH 数组查询](https://learn.microsoft.com/en-us/windows/win32/api/pdh/nf-pdh-pdhgetformattedcounterarrayw) 读取 GPU Engine、GPU Process Memory、GPU Adapter Memory。先保留 PID、LUID、物理节点、引擎编号明细，按同一物理引擎累加进程贡献，再取整卡最大值。整卡显存直接读适配器计数器，避免共享分配的重复计算。[微软记录的进程显存计数器局限](https://learn.microsoft.com/en-us/troubleshoot/windows-client/performance/gpu-process-memory-counters-report-wrong-value)
- 实卡暴露 15 个引擎，没有 Compute 或 CUDA 标签。Windows 计算引擎字段应为空，另列 NVML 的进程 SM（3D/计算）。任务管理器的总体 GPU 列继续按 Windows 口径计算。
- DXGI 枚举到两个同名 NVIDIA 条目。用 [D3DKMT 适配器类型](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/d3dkmthk/ns-d3dkmthk-_d3dkmt_adaptertype) 确认其中一个仅用于间接显示且不支持渲染。另一个 Microsoft Basic Render Driver 是软件设备。两者均排除在硬件统计之外。
- 用 [CUDA 设备接口](https://docs.nvidia.com/cuda/cuda-driver-api/group__CUDA__DEVICE.html) 的 LUID 和节点掩码关联 Windows，UUID 关联 NVML。无法唯一匹配时保留 Windows 数据，禁止按型号或枚举序号猜测。

## 4. 覆盖范围

10 项可重放检查通过，包含同 PID 多卡、LUID 高位不同、物理节点隔离、引擎聚合、跨卡摘要、无计算来源与零值、仅占内存进程、同名间接显示设备、反序枚举、歧义和设备缺失。此机只有一张可验证的实体卡。多实体卡并发、热插拔、PID 复用与持续 60 秒的历史隔离仍需后续验证。M1 探针启动时枚举设备，运行期间不刷新拓扑。

复测方式见 [README](../README.md)。测试输出位于忽略目录 artifacts，包含本机 PID 和临时设备标识，不随代码提交。
