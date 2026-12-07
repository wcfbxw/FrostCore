# ❄️ FrostCore（冰核）

> **轻量、无捆绑、全平台的硬件实时监控、CPU/GPU 降压与超频、功耗限制、风扇温控与键盘灯效联动控制中心**
>
> Lightweight, bloat-free, all-in-one hardware telemetry, CPU/GPU undervolting & overclocking, power/frequency capping, fan curve & thermal RGB controller for Windows 10/11.

![License](https://img.shields.io/badge/License-GPL--3.0-blue.svg)
![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%7C%2011%20(x64)-0078D6.svg)
![Runtime](https://img.shields.io/badge/.NET-8.0%20WPF--UI-512BD4.svg)
![Driver](https://img.shields.io/badge/Kernel%20Driver-PawnIO%20(WHQL%20Signed)-success.svg)

---

## 🎯 为什么要做 FrostCore（冰核）？

在 Windows 平台上，玩家想要给电脑降温、调压、控风扇、管键盘灯，往往被迫同时打开四五个割裂甚至极其臃肿的软件：
* **Intel XTU**：体积庞大、强制校验型号白名单（遇到 ES 工程版 / 魔改处理器如 `CPU 0000` 直接拒绝安装）、遇到 Windows 快速启动或睡眠唤醒经常丢失降压配置，且在部分笔记本上改功耗墙会误触发 `MMIO/cTDP` 低功耗锁死。
* **ThrottleStop**：底层强大，但界面停留在 20 年前、上手门槛高，且不管显卡、风扇和灯效。
* **MSI Afterburner（微星小飞机）**：只管显卡，遇到锁死功耗滑块的移动版显卡束手无策。
* **品牌官方控制中心（Control Center / 奥创 / 管家）**：动辄占用 500MB～1GB 内存、后台十几个常驻进程，很多玩家仅仅为了调一下风扇和键盘背光才被迫保留它。

**FrostCore（冰核）** 的目标是：**用一个安装包不到 15MB、后台常驻内存 < 40MB、双击秒开的原生开源软件，彻底替代上面整套后台全家桶。**

---

## ✨ 五大核心功能模块

### 1. 📊 全景硬件监控 & 智能硬件体检
* **CPU 实时遥测**：各核心频率、核心电压（VID / Vcore）、封装功耗（Package Power W）、核心温度、总占用率及过热/功耗墙降频标记。
* **GPU 深度遥测与 VBIOS 功耗上限自动读取**：
  * 实时显示核心/显存频率、电压、实时功耗、温度、占用率、显存占用及运行状态档位（`P0`～`P8`）。
  * **VBIOS 最高功耗自动检测**：自动读取显卡 VBIOS 版本号、默认功耗（Default TGP）、最低可调功耗与 **VBIOS 最高功耗上限（Max TGP）**，客观呈现硬件功率范围并自动对齐功耗调节滑块刻度。
  * **空载高功耗异常体检**：自动识别桌面空载（占用 < 5%）却因驱动设置卡死在 `P0` 满频白耗三四十瓦废热的情况，并提供一键优化引导。
* **内存（RAM）遥测**：总容量/已用容量、占用率、实时运行频率（MHz）、通道模式、主时序与内存电压。

### 2. ⚡ 全系 CPU 降压、超频、精准锁频与防冲突限功
* **无白名单架构识别**：直接按底层 `CPUID`（Family / Model / Stepping）匹配微架构寄存器，**原生友好支持正式版、ES 工程测试版（`CPU 0000`）、魔改转接板处理器及老平台神 U**。
* **未锁频 CPU 原生超频（Overclocking）**：
  * **Intel 未锁频系（K / KF / KS / HK / HX / 不锁频 ES）**：支持 `MSR 0x1AD` 单核～全核睿频倍频拉升、`MSR 0x620` Cache/Ring 缓存倍频超频、`IccMax` 电流墙解锁、AVX Offset 及正向加压/静态电压调节。
  * **AMD 锐龙系（桌面版 & HX）**：支持 **PBO 加速频率拉升（Boost Override `+50 ~ +200 MHz`）**、解锁功耗电流墙以及手动全核定频定压；对锁倍频型号则提供一键解锁长时满血睿频 + `EPP=0` 满血释放。
* **双阵营原生降压（Undervolting）**：
  * **Intel**：通过 `MSR 0x150`（FIVR / OC Mailbox）调节 Core / Cache / iGPU 电压偏移（mV）。
  * **AMD Ryzen**：通过 `SMU Mailbox` 调节 Curve Optimizer（CO 全核/单核曲线负压）。
* **硬件锁自动探测与“无损锁频控温”无缝兜底**：
  * 启动自动探测主板 BIOS 是否锁死了 `CFG Lock` / `Undervolt Protection (UVP)`。
  * 针对被厂商硬件锁死无法改电压的 11～14 代/酷睿 Ultra 移动版处理器，自动引导切换为无需内核驱动的 **SpeedShift 精准最低/最高频率区间锁**（内置 Windows ACPI `3101 MHz` 向下取整误差自动补偿算法，设 `4.10 GHz` 即精准锁定 `41x` 倍频，支持插电/电池独立策略）。
* **防冲突 CPU 功耗墙限制（后台全自动隔离）**：
  * Intel 支持 PL1（长时功耗）、PL2（短时功耗）调节，后台引擎**自动采用防冲突寄存器策略（自动隔离老旧 MMIO/cTDP 干扰，不在前端暴露复杂的 MSR 开关）**，彻底杜绝笔记本/魔改平台调功耗后异常卡死 31W/35W 的顽疾。
  * AMD 支持桌面端 `PPT / TDC / EDC` 与移动端 `STAPM / Fast / Slow` 功耗限制。

### 3. 🎮 GPU 核心/显存超频、双通道限功 & 曲线降压
* **显卡核心与显存超频（GPU Overclocking）**：
  * 通过官方底层 `NVAPI`（NVIDIA）、`ADLX`（AMD）、`IGCL`（Intel Arc）直接调节 **核心频率偏移（Core Clock Offset，如 `+100 ~ +200 MHz`）** 与 **显存频率偏移（Memory Clock Offset，如 `+300 ~ +800 MHz`）**；
  * 支持 **V/F 电压-频率曲线超频/降压超频**，以及在 VBIOS 允许范围内**向上拉满最大解锁功耗墙（如 `+15% ~ +20%`）与温度墙上限**；同样接入 `boot.lock` 防黑屏死循环熔断保护。
* **双通道限功（通吃台式机与锁死功耗条的游戏本）**：
  * **原生瓦数直控**：未锁 VBIOS 功耗调节的显卡，通过 `NVML / ADLX / IGCL` 直接设定目标瓦数（W），滑块上限自动对齐 VBIOS 最高功耗。
  * **闭环动态锁频限功（笔记本黑科技）**：针对厂商锁死功耗条（Power Limit 灰掉）的移动版显卡，通过后台实时采样功耗 + `SetGpuLockedClocks` 动态微调最高 Boost 频率上限，让锁死 VBIOS 的笔记本显卡也能精准限制在目标瓦数以内。
* **CPU + GPU 联合散热分配 & 目标温度墙**：
  * 内置 **静音办公** / **电竞网游（保 CPU）** / **3A 大作（限 CPU 保显卡满血）** 一键场景预设；
  * 支持 **“按目标温度自动控功耗”**（例如设定 CPU ≤ 82°C、GPU ≤ 75°C，临近阈值自动平滑收窄功耗上限）。

### 4. 🌀 台式机 + 笔记本双端风扇温控引擎
* **台式机模式**：支持主板 `Super I/O`（CPU / 机箱 PWM 风扇）与台式机独立显卡风扇自定义温控曲线。
* **笔记本模式**：
  * 原生内置 **蓝天（Clevo）**、**华硕（ASUS ROG/天选）**、**联想（拯救者 Legion）**、**微星（MSI）** 四大阵营风扇控制协议与一键强冷开关；
  * 原生兼容解析 **`NBFC`（NoteBook FanControl）开源社区数百款笔记本 XML 寄存器配置库**，社区玩家只需提交一个配置文件即可扩展新机型。
* **双重硬件级安全铁律**：
  1. **高温强制接管**：无论自定义曲线设得多低，一旦 CPU ≥ `90°C` 或 GPU ≥ `85°C`，立即强制拉满 `100%` 转速；
  2. **退出归还控制权**：软件关闭、重启或异常崩溃时，自动将风扇控制权归还给主板 EC 原生自动温控，绝不卡死低转速。

### 5. 🌈 键盘灯控与硬件温度联动（Thermal RGB）
* **笔记本自带背光直控（免装官方控制中心）**：原生支持蓝天 `CLEVO_GET`（左/中/右三分区 RGB、多级亮度、呼吸/渐变灯效）、华硕 Aura HID、拯救者四分区/白光背光。
* **外接机械键盘与主机灯光桥接**：支持对接 **`OpenRGB SDK`**（覆盖 1800+ 款外设）与 Windows 11 原生 **`Dynamic Lighting`（LampArray）** 标准接口。
* **三大极客联动玩法**：
  * **硬件温度实时变色灯（Thermal RGB）**：键盘随 CPU/GPU 温度平滑渐变（`<60°C` 冰蓝 → `60~80°C` 暖橙 → `≥85°C` 警示红闪烁），全屏游戏无需开悬浮窗也能余光知冷暖；
  * **性能档位灯效跟随**：切静音档自动变微亮白光/关灯，切游戏档自动亮起电竞配色；
  * **智能省电熄灯**：拔掉电源用电池自动关灯；夜间键鼠闲置超时自动灭灯，碰任意键毫秒级唤醒亮起。

---

## 🛡️ 防蓝屏安全守护架构（Anti-Brick Crash Guard）

降压软件最怕“参数拉太猛当场蓝屏，开机自启又自动刷入崩溃参数，导致无限蓝屏死循环”。FrostCore 从底层设计了三道保险：

1. **“当次试用”与“开机自启”严格分离**：新调的负压参数点击“应用”只写入当前寄存器，必须通过内置测试或稳定运行后才允许设为开机自启。
2. **`boot.lock` 启动崩溃自动熔断器**：后台守护服务每次开机刷入降压参数前先写入 `boot.lock` 哨兵文件，系统稳定运行满 60 秒后才自动清除；若刷入瞬间触发蓝屏/断电重启，下次开机检测到残留 `boot.lock` 将**自动熔断跳过降压并恢复默认安全电压**，同时弹窗提醒用户。
3. **高低载脉冲稳定性快测**：内置 2 分钟“满载 ↔ 空载高速交替脉冲测试”，专门揪出传统满载烤机测不出来的“切回桌面低电压瞬间死机”暗病。
4. **快速启动 & 睡眠唤醒全覆盖**：守护服务原生监听 Windows 内核启动与电源唤醒事件（`PBT_APMRESUMEAUTOMATIC`），彻底解决“关机再开机（快速启动）”或“合盖睡眠唤醒”后降压失效的问题。

---

## 🗂️ 仓库目录结构

```text
FrostCore/
├── docs/
│   └── ARCHITECTURE.md          # 详细技术架构、寄存器映射表与安全状态机设计文档
├── profiles/
│   ├── fans/                    # 开放的笔记本 EC 风扇配置库（原生 JSON + 兼容 NBFC XML）
│   └── keyboards/               # 笔记本键盘灯控设备映射定义
├── src/
│   ├── FrostCore.Shared/        # 跨进程数据模型、配置结构与 IPC 通信契约
│   ├── FrostCore.Hardware/      # CPU / GPU / 内存遥测、VBIOS 鉴定、MSR/SMU 降压、双通道限功与精准锁频
│   ├── FrostCore.FanControl/    # 台式机 SuperIO/GPU 风扇 + 笔记本 EC 风扇温控引擎与高温保护
│   ├── FrostCore.Lighting/      # 笔记本 WMI/HID 键盘灯控、OpenRGB 桥接与温度联动变色引擎
│   ├── FrostCore.Guardian/      # SYSTEM 权限开机静默守护服务、睡眠唤醒重刷与 boot.lock 崩溃熔断
│   └── FrostCore.App/           # 基于 .NET 8 + WPF-UI 的 Fluent 暗黑桌面主程序与系统托盘常驻面板
├── LICENSE                      # GNU GPL v3.0 开源许可证
└── README.md
```

---

## 🗺️ 开发路线图（Roadmap）

- [ ] **v0.1（MVP 基础监控与无驱动控温版）**：完成 `WPF-UI` 暗黑主界面与系统托盘；打通 CPU / GPU / 内存全指标实时监控、显卡 VBIOS 最高功耗与满血识别、P0 空载高功耗体检、Windows SpeedShift 精准最低/最高频率区间锁、蓝天 WMI 键盘三分区灯控。
- [ ] **v0.2（降压限功核心与防砖守护版）**：集成 `PawnIO` 合规 WHQL 签名驱动；打通 Intel `MSR 0x150` 降压与纯 MSR 功耗墙、AMD Ryzen `SMU` 负压与 PPT/STAPM 限功、NVIDIA 原生/闭环锁频双通道限功；上线 `FrostCore.Guardian` 开机守护服务与 `boot.lock` 蓝屏熔断保护。
- [ ] **v0.3（双端风扇曲线与温度联动版）**：打通台式机 Super I/O & 显卡风扇曲线、蓝天/华硕/拯救者原生笔记本风扇控制与 `NBFC` 配置库导入；上线 Thermal RGB 键盘随温度变色与闲置自动熄灯。
- [ ] **v0.4（智能情景与自动寻优版）**：上线“高低载脉冲稳定性快测”、游戏进程检测自动切档（静音 / 网游 / 3A 保显卡）、按目标温度自动收放功耗与 GPU V/F 曲线降压。
- [ ] **v1.0（正式开源发布版）**：完善多语言（简中 / English）、社区机型配置校验工具、单文件免安装便携包与安装包自动构建流水线（GitHub Actions）。

---

## 📜 开源协议与致谢

本项目采用 **[GNU General Public License v3.0 (GPL-3.0)](LICENSE)** 协议开源——自由使用、自由修改、欢迎提交 PR 适配更多机型，拒绝闭源套壳收费。

架构设计致敬并计划集成以下优秀开源项目的生态成果：
* [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) (MPL-2.0)
* [PawnIO](https://pawnio.eu/) (Signed Modular Hardware Access Driver)
* [ZenStates-Core](https://github.com/irusanov/ZenStates-Core) (AMD SMU Library)
* [NBFC-Revive / nbfc-linux](https://github.com/nbfc-linux/nbfc-linux) (Notebook EC Fan Profiles)
* [OpenRGB](https://gitlab.com/CalcProgrammer1/OpenRGB) (GPL-2.0 RGB SDK)
* [WPF-UI](https://github.com/lepoco/wpfui) (MIT Fluent Design UI)
