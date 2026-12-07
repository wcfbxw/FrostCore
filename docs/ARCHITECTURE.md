# FrostCore（冰核）详细技术架构与工程实现规划书

本文档定义了 **FrostCore（冰核）** 编码前的模块边界、底层硬件寄存器/SDK 映射表、跨进程权限隔离模型、防蓝屏安全状态机以及界面布局规范，作为后续分阶段编码的工程基准。

---

## 1. 核心架构原则

1. **前后端权限解耦（UI 与 Ring 0 守护服务分离）**：
   * **`FrostCore.Guardian`（Windows Service，`NT AUTHORITY\SYSTEM`）**：唯一持有管理员/内核驱动句柄的轻量常驻服务（目标内存 < 15 MB）。负责开机静默应用参数、监听睡眠唤醒/快速启动事件、执行 `boot.lock` 崩溃熔断、以及执行 90°C 高温风扇紧急拉满与退出归还 EC。
   * **`FrostCore.App`（桌面 UI 与系统托盘，普通用户态或按需连接）**：通过带 ACL 访问控制的本地命名管道（Named Pipe：`\\.\pipe\FrostCore.IPC`）与守护服务通信。**关掉主界面窗口时完全释放 UI 内存，不影响后台降压、风扇温控与灯效运行**。
2. **驱动合规性优先（Win10 / Win11 HVCI 兼容）**：
   * 弃用已被微软列入黑名单的 `WinRing0.sys`；
   * 硬件寄存器访问（MSR / PCI Config /LPC-EC）统一封装在 `IRing0Provider` 接口后，默认实现对接微软 WHQL 数字签名的开源驱动 **`PawnIO`**；
   * 当检测到系统开启了 VBS / Hyper-V 拦截了电压 MSR 写入（写后读回校验为 `0`）或主板 BIOS 开启了 `Undervolt Protection` 时，UI 自动降级隐藏无效电压滑块，并无缝切换至无需内核驱动的 **Windows SpeedShift 精准频率区间锁 + GPU/系统级控温方案**。
3. **无型号白名单（CPUID 微架构驱动）**：
   * 绝不通过 `Win32_Processor.Name` 字符串做准入拦截，确保正式版、ES 工程版（`Genuine Intel(R) CPU 0000`）、魔改转接板处理器均按真实 `Family / Model / Stepping` 正常启用全部硬件特性。

---

## 2. 底层硬件寄存器与官方 API 映射表

### 2.1 CPU 监控与调校层（`FrostCore.Hardware.Cpu`）

| 功能项 | Intel 实现方式 | AMD Ryzen 实现方式 | 备注与避坑要点 |
| :--- | :--- | :--- | :--- |
| **硬件锁探测** | 读取 `MSR 0x194` (`FLEX_RATIO` bit 20 `OC_LOCK`) + 校验 `MSR 0x1AD` 可写性与 `MSR 0x150` | SMU 响应码与 PBO/OC 能力位校验 | 启动首检，自动识别“可超倍频 / 可降压 / 锁死需走 SpeedShift 锁频”三档能力 |
| **CPU 倍频 / PBO 超频** | • `MSR 0x1AD` (`MSR_TURBO_RATIO_LIMIT`：1~8+ 核倍频拉升)<br>• `MSR 0x620` (`MSR_RING_RATIO_LIMIT`：缓存超频)<br>• `MSR 0x150` `IccMax` 电流墙拉升与正向电压补偿 | `SMU Mailbox`：<br>• PBO `Boost Override` (`+50 ~ +200 MHz`)<br>• 手动全核倍频与 VID 定频定压 | 仅对未锁倍频型号开放向上拉升；不开放高风险外频 `BCLK` 调节以防 NVMe 掉盘损坏数据 |
| **核心/缓存降压** | `MSR 0x150` (`OC_MAILBOX`)：<br>• Plane `0` = Core<br>• Plane `1` = iGPU<br>• Plane `2` = Cache/Ring<br>(S11.10 定点数编码 mV) | `SMU Mailbox`（复用 `ZenStates-Core`）：<br>• 全核 / 逐核 `Curve Optimizer` 负压阶数 (`-30` ~ `0`) | Intel 修改 Core 时默认支持“同步修改 Cache Offset”开关以保证稳态 |
| **功耗墙限制 (TDP)** | **后台全自动防冲突策略**（前端仅展示纯净的 PL1/PL2 瓦数滑块，不暴露任何 MSR/MMIO 开关）：引擎内部自动写 `MSR 0x610` 并静默隔离 `MCHBAR + 0x59A0` (`MMIO`) 冲突位 | `SMU Mailbox`：<br>• 桌面端：`PPT` (W) / `TDC` (A) / `EDC` (A)<br>• 移动端：`STAPM` / `Fast` / `Slow` Limit | **关键改进**：后台自动处理寄存器隔离，既保持界面极简，又彻底解决蓝天 + 9 代 ES 等平台调整功耗后误触发 31W 锁频的 Bug |
| **精准最高/最低锁频** | 调用 `powrprof.dll`：<br>• 最高频率：`PROCFREQMAX` (`75b0ae3f-bce0-45a7-8c89-c9611c25e100`)<br>• 最低状态：`PROCTHROTTLEMIN` (`893dee8e-2bef-41e0-89c6-b55d0929964c`)<br>• 能效偏好：`PERFEPP` (`36687f9e-e3a5-4dbf-b1dc-15eb381c6863`) | 同左（全系 Windows 10/11 原生通用，无视倍频锁） | **自动取整补偿**：Intel 开启 Turbo 时 ACPI `_PSS` P0 为 `BaseMHz + 1`（如 `3101 MHz`），软件内部自动填入 `TargetRatio * 100 + 50`（如目标 `4.10 GHz` 自动写入 `4150`），避免被内核向下取整少 100MHz；最低频率按 `TargetGHz / MaxTurboGHz` 自动换算 SpeedShift 百分比 |
| **过热/限功状态监控** | `MSR 0x19C` (`IA32_THERM_STATUS`：Thermal / Power Limit / PROCHOT 标志位) + `MSR 0x611` (`PKG_ENERGY_STATUS` 差分算实时瓦数) | SMU / SVI2 TFN 传感器 + RAPL `MSR 0xC001029B` | 采样周期默认 `1000 ms`（可在 `500 ~ 3000 ms` 调节以降低后台唤醒率） |

---

### 2.2 GPU 监控、VBIOS 鉴定与双通道限功层（`FrostCore.Hardware.Gpu`）

| 功能项 | NVIDIA (`nvml.dll` + `nvapi64.dll`) | AMD (`ADLX SDK`) | Intel (`IGCL`) |
| :--- | :--- | :--- | :--- |
| **实时遥测** | 核心/显存频率、核心温度、实时功耗 (`nvmlDeviceGetPowerUsage`)、占用率、显存、运行档位 (`P0`~`P8`) | `IADLXGPUMetrics`（频率/功耗/热点温度/显存/风扇） | `ctlPowerTelemetryGet` |
| **VBIOS 功耗上限读取** | • `nvmlDeviceGetVbiosVersion`<br>• `nvmlDeviceGetPowerManagementDefaultLimit`<br>• `nvmlDeviceGetPowerManagementLimitConstraints` (`minLimit`, `maxLimit`)<br>（界面仅客观展示 VBIOS 最大瓦数如 `135 W` 并动态对齐滑块上限，不展示娱乐化的“满血认证”标签） | `IADLXManualPowerTuning::GetPowerLimitRange` | `ctlPowerGetLimits` |
| **空载 P0 异常体检** | 连续 30 秒满足：`GPU 占用 < 5%` 且 `无全屏 3D 进程` 且 `P-State == P0` 且 `功耗 > 25W` → 提示检查 NVIDIA 电源管理模式是否为“最高性能优先” | 检测显存空载不降频状态 | - |
| **双通道功耗限制** | 1. **通道 A（原生）**：`nvmlDeviceSetPowerManagementLimit(mW)`<br>2. **通道 B（锁死 VBIOS 笔记本兜底）**：若通道 A 返回 `NVML_ERROR_NOT_SUPPORTED`，自动启用 PID 闭环控制器调用 `nvmlDeviceSetGpuLockedClocks(minClk, dynamicMaxClk)`，按 1s 周期微调频率上限使实测瓦数收敛至目标瓦数 | `IADLXManualPowerTuning::SetPowerLimit` + 最高频率上限联动 | `ctlPowerSetLimits` |
| **显卡超频 & 降压曲线** | • **核心超频**：`NVAPI` Core Clock Offset (`+MHz`)<br>• **显存超频**：`NVAPI` Memory Clock Offset (`+MHz`)<br>• **功率/温度解锁**：向上拉至 VBIOS `maxLimit`<br>• **V/F 曲线**：一键甜点降压超频（如 `900mV @ 1860MHz`） | `IADLXManualGFXTuning` & `IADLXManualVRAMTuning`（核心/显存超频、电压点、功耗 `+15%`） | `IGCL` `ctlOverclock*`（核心频率偏移、电压偏移、功耗上限拉升） |

---

### 2.3 内存监控层（`FrostCore.Hardware.Memory`）

* **容量与实时占用**：Win32 `GlobalMemoryStatusEx`（零开销毫秒级读取已用 GB / 总 GB / 百分比）。
* **硬件规格与实时频率**：
  * 启动时通过 SMBIOS (`Win32_PhysicalMemory` / Raw SMBIOS Type 17) 读取各插槽品牌、料号（PartNumber，如 `CT8G4SFS824A`）、单条容量、额定频率、当前运行频率（`ConfiguredClockSpeed`）、工作电压（`1.20V` / `1.35V`）与双通道对称状态；
  * 通过内存控制器（IMC 寄存器 / `LibreHardwareMonitor`）读取主时序（`CL-tRCD-tRP-tRAS`）及 DDR4/DDR5 SPD 温度传感器（若条子带温感）。

---

### 2.4 双端风扇温控层（`FrostCore.FanControl`）

采用统一的 `IFanController` 插件接口：
1. **`DesktopSuperIoFanProvider`**：复用 `LibreHardwareMonitor` Super I/O 芯片组控制主板 4-Pin PWM 风扇，配合 `NVAPI / ADLX` 控制显卡自带风扇。
2. **`ClevoEcFanProvider`（首发原生内置，适配蓝天全系准系统）**：
   * 通过 `root\WMI\CLEVO_GET` 及 EC 数据端口读取 CPU 风扇 / GPU 风扇实时转速与占空比（Duty `0~255`），支持自定义多节点平滑温控曲线（带迟滞温度区间 `Hysteresis = 3°C`，防止风扇忽快忽慢呼吸噪音）及一键强冷（Max Fan）。
3. **`AsusAcpiFanProvider` / `LegionWmiFanProvider` / `NbfcXmlFanProvider`**：
   * 原生解析 `profiles/fans/*.xml`（100% 兼容 NBFC 社区配置文件格式），匹配 `Win32_BaseBoard.Product` 自动加载。
4. **安全守护硬逻辑（写死在 `Guardian` 服务层，不可被 UI 绕过）**：
   * 实时温度 `CPU >= 90°C` 或 `GPU >= 85°C` → 强制覆盖为 `100%` 满速，直到温度回落至 `82°C / 78°C` 以下；
   * `Service.OnStop` / `OnShutdown` / `UnhandledException` finally 块 → 强制执行 `RestoreAutoControl()` 将风扇交还主板 EC。

---

### 2.5 键盘灯控与温度联动层（`FrostCore.Lighting`）

采用统一的 `ILightingProvider` 接口：
1. **`ClevoWmiLightingProvider`（首发原生内置）**：
   * 直接调用 `root\WMI:CLEVO_GET` 的 `SetKBLED(uint32 code)` 方法（无需任何额外内核驱动！）：
     * 支持左 / 中 / 右三分区独立 RGB 选色；
     * 支持亮度 0%～100% 无级/分档调节与一键开关；
     * 支持硬件原生灯效（呼吸、循环、波浪、闪烁等）。
2. **`AsusHidLightingProvider` / `LegionLightingProvider`** + **`OpenRgbBridgeProvider` / `Win11LampArrayProvider`**：
   * 本地 TCP `127.0.0.1:6742` 对接 `OpenRGB SDK Server`（可选开启），同步控制外接 RGB 机械键盘与鼠标。
3. **联动控制引擎（`LightingAutomationEngine`）**：
   * **Thermal RGB 模式**：以 `max(CPU_Temp, GPU_Temp)` 在 `[45°C: #00D4FF 冰蓝] -> [70°C: #FFA500 暖橙] -> [85°C: #FF2020 警示红]` 之间做 HSV 色彩空间平滑插值（每 1.5 秒平滑过渡，不闪眼）；
   * **闲置熄灯与电池省电**：调用 Win32 `GetLastInputInfo`（零键盘钩子、绝不触发游戏反作弊！），无输入超过设定秒数自动将背光渐暗至关闭，检测到输入立即恢复原亮度；切换到直流电池（DC）时可选自动关灯。

---

## 3. 防蓝屏安全状态机（`boot.lock` Crash Guard）

```text
[用户调整降压值 -75mV 并点击“立即试用”]
       │
       ▼
仅写入当前寄存器（不写入开机持久化配置），开启“2分钟高低载脉冲快测”按钮
       │
       ▼ (用户确认稳定，勾选“设为开机自动应用”)
保存至加密/校验配置文件 config.json (AutoApply = true)
       │
       ▼
================ 下次开机 / 重启 / 唤醒 ================
       │
Guardian 服务启动 -> 检查是否存在残留的 "boot.lock" 文件？
       ├── 【存在！】说明上次刷入电压后 60 秒内发生了蓝屏/死机强行重启！
       │       └── 触发熔断：
       │           1. 立即将 config.json 中 AutoApply 设为 false，删除 boot.lock
       │           2. 不写入任何负压，保持主板默认安全电压进系统
       │           3. 用户登录后托盘弹出提示：“检测到上次降压参数导致启动异常，冰核已自动为您恢复默认安全电压”
       │
       └── 【不存在】正常启动流程：
               1. 创建并刷盘写入 "boot.lock"（记录时间戳与拟应用参数）
               2. 调用 HAL 层写入 CPU 降压 / 功耗墙 / 锁频参数
               3. 启动 60 秒后台计时器 -> 60 秒内系统正常运行无崩溃 -> 自动删除 "boot.lock"
```

---

## 4. 桌面端界面布局规划（`WPF-UI` Fluent Dark 极客暗黑风）

主窗口保持紧凑清爽（默认 `980 × 640`，支持缩放，关闭按钮默认最小化至托盘释放界面资源）：

* **顶部快捷状态栏（全局常驻）**：
  * 左侧：硬件型号摘要（如 `Intel Coffee Lake 8C/16T` · `GTX 1070 8G [满血 135W]`）
  * 右侧：**三大情景一键切换胶囊按钮**（`🍃 静音省电` ｜ `⚖️ 均衡日常` ｜ `🔥 满血降压`）+ **一键强冷开关**
* **左侧简洁导航栏（5 个核心页 + 设置页）**：
  1. **仪表盘（Dashboard）**：CPU / GPU / 内存实时数据与刻度环 + 60 秒双轴温度曲线 + 硬件状态提示条（客观显示 `VBIOS MAX: 135 W`，不展示营销感“满血认证”徽章）。
  2. **处理器（CPU 调压与锁频）**：
     * 上半区：最高/最低频率双滑块区间锁（直观显示 `3.50 GHz ~ 4.10 GHz`）+ 核心电压偏移双向游标尺；
     * 下半区：简洁的 **PL1 / PL2 功耗上限滑块**（所有 MSR/MMIO 寄存器防冲突隔离与 `3101 MHz` 取整校准全部由后台自动静默完成，不在界面展示晦涩的寄存器名称或开关）+ **“2 分钟高低载脉冲快测”** 按钮。
  3. **显卡（GPU 限功与曲线）**：
     * VBIOS 鉴定徽章（默认 TGP / 最大 TGP / 当前 P-State）；
     * 目标功耗上限滑块（自动识别走原生瓦数还是闭环锁频限功）+ 目标温度墙滑块 + 一键甜点降压超频预设。
  4. **风扇散热（Fan Control）**：
     * CPU / GPU 实时转速仪表 + 可拖拽折线温控曲线编辑器（预设：静音 / 均衡 / 狂暴 / 自定义）+ 90°C 强制满转安全线标识。
  5. **键盘灯效（Lighting）**：
     * 三分区虚拟键盘选色盘 / 单色亮度条 + 模式切换（常亮 / 呼吸 / **🌡️ 随硬件温度变色**）+ 闲置自动熄灯时间与电池自动关灯开关 + OpenRGB 外设同步开关。
  6. **守护与设置（Guardian & Settings）**：
     * 开机静默自启开关、启动界面最小化、Crash Guard 熔断状态与历史日志、采样间隔调节（1s / 2s / 5s）。

---

## 5. 分阶段编码实施计划（Milestones）

### 第一阶段：`v0.1` 原型基座（立即可在本机编译实测）
1. 安装配置 `.NET 8 SDK`，在 `D:\FrostCore` 建立标准 Solution 与 6 个子工程骨架。
2. 接入 `LibreHardwareMonitorLib` + `NVML` + `PowrProf` + `Win32 Memory`，跑通 **仪表盘页面**：
   * 实时显示 CPU（频率/电压/功率/温度/占用）、GPU（频率/功率/温度/占用/P0~P8 档位 + **VBIOS 最高功耗满血鉴定** + **P0 空载异常体检**）、内存（容量/占用/频率/电压）。
3. 跑通 **CPU 精准最低/最高频率区间锁** 可视化双滑块（含 `3101 MHz` 取整自动补偿，实时读写当前系统电源策略）。
4. 跑通 **蓝天键盘灯控页面**（对接 `root\WMI\CLEVO_GET`，实现三分区调色、开关灯、亮度、**随 CPU/GPU 温度实时变色灯** 和 `GetLastInputInfo` 闲置自动熄灯）。
5. 实现右下角 **系统托盘图标与右键快捷切档菜单**。

### 第二阶段：`v0.2` 降压限功核心与防砖守护服务
1. 接入 `PawnIO` 签名驱动接口层。
2. 实现 Intel `MSR 0x150` 降压 + 纯 MSR `0x610` PL1/PL2 功耗墙，以及 AMD `ZenStates-Core` Curve Optimizer 与 PPT/STAPM 功耗墙。
3. 实现 GPU 原生瓦数限制 + 锁 VBIOS 笔记本闭环锁频限功 + 按目标温度自动控功。
4. 实现 `FrostCore.Guardian` 系统服务（开机/快速启动/睡眠唤醒自动重刷 + `boot.lock` 60 秒崩溃自动熔断 + 2 分钟高低载脉冲稳定性快测）。

### 第三阶段：`v0.3 ~ v1.0` 双端风扇温控、多品牌扩展与开源发布
1. 实现蓝天 EC 原生风扇转速读取、温控折线图与一键强冷（直接替代老旧的“AI蓝天风扇策略”），加入 90°C 强制满转与退出归还 EC 保护。
2. 加入台式机 Super I/O & 显卡风扇调速，以及华硕/拯救者接口与 `NBFC` XML 配置导入器。
3. 加入游戏进程自动切档、OpenRGB 外设桥接、中英双语切换与 GitHub Actions 自动打包发布。
