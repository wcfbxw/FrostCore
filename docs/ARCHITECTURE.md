# FrostCore（冰核）技术架构与底层工程实现说明

本文档说明 **FrostCore（冰核）v1.0.7** 的进程权限隔离架构、零 WPF 低内存托盘休眠宿主、底层硬件寄存器与驱动 API 映射、内核 `acpi.sys` 同步三级 EC 通信机制以及 `boot.lock` 防蓝屏安全状态机设计。

---

## 1. 核心架构原则

1. **前后端权限解耦与微软 WHQL 签名驱动合规（彻底淘汰 `WinRing0`）**：
   * **`FrostCore.exe --worker`（高权限无界面硬件守护引擎）**：唯一持有 `PawnIO` WHQL 签名驱动句柄、安全 EC/MSR 模块与 NVML/NVAPI 控制上下文的后台常驻进程。首次启动通过 `PawnIoBootstrapper` 自动校验签名并静默部署 `PawnIO.sys`，**全程零 `WinRing0`（`FrostCore.sys`）释放**，100% 兼容火绒 6.0「漏洞驱动拦截」、Microsoft Defender 易受攻击驱动黑名单及 Windows 11 内核隔离（HVCI）。
   * **`FrostCore.exe`（零 WPF 纯轻量原生窗口 + 按需休眠 WebView2，普通用户桌面会话）**：直接以原生 Win32/WinForms 无边框暗黑窗口（支持 Win11 DWM 原生圆角与八方向缩放）承载 `WebView2`，彻底剔除整套 `WPF` 冗余引擎；开机静默自启（`--autostart`）不拉起浏览器进程（`0 MB` 渲染内存），日常关闭到系统托盘满 `12 秒` 自动卸载释放全部 `msedgewebview2.exe` 子进程（省去约 `410 MB` 内存并清零后台 GPU 与磁盘读写），通过 `Local\FrostCore_UI_ShowWindow_v6` 事件保证单实例唤醒与托盘秒开。
   * **免 UAC 双通道开机自启（`AutoStartManager`）**：通过 Windows 任务计划程序分别注册 `Highest` 权限后台守护任务（`FrostCore_Worker_AutoStart`）与当前桌面交互用户任务（`FrostCore_UI_AutoStart`），既避免开机弹出 UAC 提示框，又确保托盘图标稳定显示在用户交互桌面（`WinSta0\Default`）。
2. **草稿态安全交互（Draft-until-Apply）**：
   * 前端 `02 处理器调校`、`03 显卡与曲线`、`04 风道温控`、`05 背光矩阵`、`06 系统设置` 五大配置页全部维护已提交基线快照（Committed Baseline）。用户拖动滑块或曲线节点仅改变草稿预览，必须显式点击“应用”才通过 IPC 下发至 `--worker` 并落盘；未点击应用切换标签页将自动丢弃草稿并回滚原配置。
3. **无型号白名单（CPUID 微架构直驱）**：
   * 不依赖 `Win32_Processor.Name` 字符串白名单，确保正式版、ES 工程测试版（如 `Genuine Intel(R) CPU 0000`）及魔改平台均按真实微架构正常启用全部调校特性。

---

## 2. 底层硬件寄存器与驱动 API 映射

### 2.1 CPU 遥测、降压与 SMM 睿频自愈守护（`FrostCore.Hardware`）

| 功能项 | 底层实现方式 | 关键工程细节与避坑设计 |
| :--- | :--- | :--- |
| **实时遥测与零开销占用率** | `LibreHardwareMonitorLib` 传感器 + Win32 `GetSystemTimes` 差分采样 | 摒弃启动慢且易损坏计数器的 `PerformanceCounter`，实现毫秒级零句柄泄漏 CPU 占用率采样 |
| **核心/缓存降压 (FIVR)** | Intel `MSR 0x150` (`OC_MAILBOX`)：Plane `0` (Core) / Plane `2` (Cache)，S11.10 定点数编码 | 启动与落盘均受 `boot.lock` 60 秒崩溃熔断器保护 |
| **功耗墙控制 (PL1 / PL2)** | 写入 `MSR 0x610` (`MSR_PKG_POWER_LIMIT`)，前端仅展示直观瓦数滑块 | 后台静默隔离寄存器冲突，不向用户界面暴露复杂的底层寄存器模式开关 |
| **无自动降频频率保持** | `powrprof.dll`：`PROCFREQMAX`（含 `+50 MHz` ACPI `3101 MHz` 取整误差补偿）、`PROCTHROTTLEMIN = 100%`、`PERFEPP = 0%`（AC/DC 同步） | 顶部“静音 / 冰核 / 极速”风道预设与 CPU 频率完全解耦，彻底杜绝待机或切档后被强制降频 |
| **SMM 睿频锁死自愈守护** | `EnforceUserCpuFrequencyGuard` 周期性校验 `IA32_MISC_ENABLE (0x1A0)` Bit 38 (`Turbo Mode Disable`) 与 `IA32_HWP_REQUEST (0x774)` `[Min..Max]` 倍频窗口 | 针对部分蓝天准系统 EC/SMM 在运行中偷偷置位 `0x1A0` Bit 38 或将 `0x774` 压回 `31x (3.10 GHz)` 基频的问题，在 `< 88°C` 安全温度下自动清除锁定位并重刷用户目标倍频 |

---

### 2.2 GPU 遥测、原生超频与双通道限功（`NvmlGpuService`）

| 功能项 | 底层实现 (`nvml.dll` + `nvapi64.dll`) | 关键工程细节 |
| :--- | :--- | :--- |
| **VBIOS 与实时遥测** | `nvmlDeviceGetVbiosVersion`、`nvmlDeviceGetPowerManagementDefaultLimit`、`nvmlDeviceGetPowerManagementLimitConstraints`、`nvmlDeviceGetPowerUsage`、`nvmlDeviceGetPerformanceState` | 客观读取显卡默认功耗与 VBIOS 最大功耗上限（如 `135 W`）并对齐 UI 滑块，不展示营销化徽章 |
| **空载 P0 高功耗体检** | 检测低负载（`< 5%`）下长期驻留 `P0` 且高空载功耗的驱动异常状态 | 引导用户在 NVIDIA 控制面板恢复“正常/自适应”电源管理模式 |
| **原生核心与显存超频** | 动态解析 `nvapi64.dll` `nvapi_QueryInterface` 调用 `NvAPI_GPU_SetPstates20`（`ver=2` 结构体偏移写入 Core / Memory Clock Delta kHz） | 支持正向超频与负向降频偏移；取消勾选或点击“恢复默认”时自动下发 `0 kHz` 偏移归零 |
| **双通道功耗与温度墙闭环** | 1. **原生瓦数通道**：`nvmlDeviceSetPowerManagementLimit(mW)`<br>2. **闭环锁频通道**：`nvmlDeviceSetGpuLockedClocks(minClk, dynamicMaxClk)` | 针对锁死 VBIOS 功耗条的游戏本，超温/超功时平滑下调频率上限；当温度回落至目标温度墙以下时**确保逐级解锁直至完全调用 `nvmlDeviceResetGpuLockedClocks`**，杜绝游戏激战后频率卡死在 `~1000 MHz` |

---

### 2.3 蓝天内核 `acpi.sys` 同步双风扇温控引擎（`FanControlEngine`）

1. **100% 内核 `acpi.sys` 锁同步的 `CLEVO_GET` 通信（彻底禁绝 `0x62 / 0x66` 裸端口竞争）**：
   * 任何绕过 `acpi.sys` 直接读写 `0x62/0x66` 的驱动（哪怕等待 `IBF/OBF=0`）都无法持有 Windows `acpi.sys` 内部的 `ACPIEC` 自旋锁，在长时间运行中仍可能与 `acpi.sys` 的 `0x84` SCI 中断查询（`_Qxx`）发生微秒级字节错位，导致风扇占空比字节（如 `0x54 = 33%`）被误认为 `_Q54`（飞行模式）或 `_Q15`（睡眠）；
   * FrostCore v1.0.6 完全移除对 `0x62/0x66` 端口的直接访问，通过 `ClevoKernelWmiClient` 提供三级内核同步通道（Tier 1: `advapi32!WmiOpenBlock` 直连 `wmiacpi.sys` GUID `{ABBC0F6D-8EA1-11D1-00A0-C90629100000}`，彻底摆脱对官方控制中心 `CLEVO_GET` MOF 类名的依赖；Tier 2: 动态桥接系统已装 64 位 `InsydeDCHU.dll -> AcpiBridge.sys -> \_SB.DCHU._DSM`；Tier 3: `root\WMI:CLEVO_GET` 兜底），同时支持 `GetFan12RPM (0x70)` 与 `Package 12 (0x0C)` 256 字节实时遥测帧及 eSPI/LPC 自适应双路径控速，统一收敛至进程内单一互斥锁 `EcBusSync.Gate`，全部交由 Windows `acpi.sys` AML 解释器在内核 `EmbeddedControl` 锁保护下串行执行。
2. **CPU & GPU 双独立 5 节点前馈曲线与防猎振滤波**：
   * 默认静音优化拐点：CPU `[≤55, 65, 74, 82, 90]°C -> [22, 34, 54, 76, 100]%`，GPU `[≤52, 62, 70, 78, 85]°C -> [22, 35, 56, 78, 100]%`（兼容蓝天 EC `26%` 硬件起转下限，待机转速稳定在 `~1650 - 1785 RPM`）；
   * **非对称热容 EMA 滤波 + `[-3%, +2%]` 死区 + 升速后 `4.5s` 保持期 + `±4%/s` 斜率限制**，消除短时突发负载导致的风扇呼吸声。
3. **硬件级安全底线**：
   * `CPU >= 90°C` 或 `GPU >= 85°C` 无条件接管拉满 `100%` 转速；
   * 守护进程退出或异常终止时强制归还主板 EC 原生自动温控。

---

### 2.4 键盘背光与温度联动（`FrostCore.Lighting`）

* **蓝天三分区 RGB 直控**：通过 `root\WMI:CLEVO_GET` `SetKBLED` 接口独立控制左、中、右三区色彩与亮度，无需安装庞大臃肿的原厂控制中心。
* **Thermal RGB 与无钩子自动熄灯**：支持随 `max(CPU_Temp, GPU_Temp)` 平滑色彩插值，并通过 Win32 `GetLastInputInfo` 检测键鼠空闲超时自动熄灯、按键即亮。

---

## 3. 防蓝屏安全状态机（`boot.lock` Anti-Brick Crash Guard）

```text
[守护进程 --worker 启动准备应用持久化硬件调校配置]
       │
       ▼
检查 %LOCALAPPDATA%\FrostCore\ 下是否存在上次未清除的 "boot.lock"？
       ├── 【存在！】说明上次应用降压/超频后 60 秒内发生了蓝屏、死机或断电重启！
       │       └── 立即触发安全熔断：
       │           1. 跳过自动应用高风险电压/超频偏移，删除残留 boot.lock
       │           2. 保持硬件默认安全电压与频率进入系统，记录熔断警告供前端提示用户
       │
       └── 【不存在】正常启动流程：
               1. 立即创建并刷盘写入 "boot.lock" 哨兵文件
               2. 下发 CPU / GPU / 风扇 / 背光配置参数
               3. 后台稳定运行满 60 秒无崩溃 -> 自动清除 "boot.lock"
```
