# ❄️ FrostCore（冰核）

> **轻量、无捆绑、前后端权限解耦的 Windows 硬件实时监控、CPU/GPU 降压与超频、双通道限功、蓝天 Ring-0 EC 双风扇独立温控与键盘热力灯效控制中心**
>
> Lightweight, bloat-free hardware telemetry, CPU/GPU undervolting & overclocking, dual-channel power/thermal limiting, Clevo Ring-0 EC dual-fan curve, and thermal RGB control center for Windows 10/11.

[![Release](https://img.shields.io/github/v/release/wcfbxw/FrostCore?color=00B4D8&label=Release)](https://github.com/wcfbxw/FrostCore/releases)
[![License](https://img.shields.io/badge/License-GPL--3.0-blue.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%7C%2011%20(x64)-0078D6.svg)](#)
[![Runtime](https://img.shields.io/badge/.NET-8.0%20WPF%20%2B%20WebView2-512BD4.svg)](#)
[![Driver](https://img.shields.io/badge/Kernel%20Driver-PawnIO%20(WHQL%20Signed)-success.svg)](#)

---

## 🎯 为什么要做 FrostCore（冰核）？

在 Windows 平台上，玩家想要给笔记本或准系统降温、调压、超频、控风扇、管键盘灯，往往被迫同时打开四五个割裂甚至极其臃肿的软件：
* **Intel XTU**：体积庞大、强制校验型号白名单（遇到 ES 工程版 / 魔改处理器如 `CPU 0000` 直接拒绝安装），睡眠唤醒经常丢配置，且在部分蓝天准系统上改功耗墙极易误触发 `MMIO/cTDP` 或 SMM 锁死基础频率。
* **ThrottleStop**：底层强大，但界面停留在 20 年前、上手门槛高，且不管显卡、风扇和灯效。
* **MSI Afterburner（微星小飞机）**：只管显卡，遇到锁死功耗滑块的移动版显卡束手无策。
* **品牌官方控制中心（Control Center）或老旧第三方脚本**：动辄占用数百 MB 内存，或者因粗暴轮询 `root\WMI:CLEVO_GET` / 抢占 EC 端口引发 `ACPI Event 15` 报错、风扇忽快忽慢呼吸声乃至 CPU 睿频异常锁死。

**FrostCore（冰核）** 的目标是：**用一个便携包不到 5 MB、双击秒开、前后端权限解耦的原生开源软件，一站式接管硬件监控、CPU/GPU 调校、双风扇静音曲线与键盘灯效。**

---

## ✨ 六大核心功能模块

### 1. 📊 01 概览监测 —— 全景硬件遥测与异常体检
* **CPU 实时遥测**：各核心实时频率、核心电压（VID）、封装功耗（Package Power W）、核心温度、基于 Win32 `GetSystemTimes` 的零开销总占用率，以及过热/功耗墙限频状态标记。
* **GPU 深度遥测与 VBIOS 功率范围自动识别**：
  * 实时显示核心/显存频率、实时功耗、温度、核心占用率、显存占用及运行档位（`P0`～`P8`）。
  * 自动读取显卡 VBIOS 版本号、默认功耗（Default TGP）与 **VBIOS 最大功耗上限（Max TGP）**，客观对齐功耗调节滑块上限。
  * **空载高功耗体检**：自动识别桌面空载（占用 < 5%）却长期驻留 `P0` 高功耗档位的异常状态并给出驱动优化提示。
* **内存（RAM）遥测**：已用/总物理容量、占用率、运行频率（MHz）、通道状态与工作电压。

### 2. ⚡ 02 处理器调校 —— 降压、防冲突功耗墙与 SMM 睿频自愈守护
* **无白名单微架构识别**：按底层 `CPUID`（Family / Model / Stepping）匹配硬件能力，**原生支持正式版、ES 工程测试版（如 `Genuine Intel(R) CPU 0000`）及魔改转接板处理器**。
* **Intel FIVR 原生降压与纯 MSR 功耗墙隔离**：
  * 通过 `MSR 0x150` 调节 Core / Cache 电压偏移（mV）；
  * 调节 `PL1 / PL2` 功耗上限时后台自动执行寄存器防冲突隔离，避免移动平台与准系统误触发低功耗锁死。
* **精准全核频率保持（拒绝自动降频偷懒）**：
  * 内置 Windows ACPI `3101 MHz` 取整误差自动补偿算法，设定目标频率即精准对应目标倍频，同时固定 `PROCTHROTTLEMIN = 100%` 与 `EPP = 0`，做到“设定多少频率就跑多少频率”；
  * **SMM 睿频锁死实时自愈（SpeedShift & Turbo Guardian）**：后台持续巡检 `IA32_MISC_ENABLE (0x1A0)` Bit 38 与 `IA32_HWP_REQUEST (0x774)`，一旦主板 EC / SMM 在后台偷偷关闭 Turbo 位或压低 HWP 倍频上限（如无故掉回 `3.10 GHz` 基频），毫秒级自动解锁并恢复用户设定的满血频率窗口。

### 3. 🎮 03 显卡与曲线 —— 原生 NVAPI 超频、独立生效开关与双通道限功
* **原生硬件级核心 / 显存超频**：
  * 直接对接 `nvapi64.dll`（`NvAPI_GPU_SetPstates20`）写入真实硬件 **核心频率偏移（Core Clock Offset）** 与 **显存频率偏移（VRAM Clock Offset）**，附带实时 V/F 电压-频率曲线预览。
* **双通道功耗与温度墙控制（通吃解锁卡与锁 VBIOS 游戏本）**：
  * **通道 A（原生瓦数直控）**：支持调节 Power Limit 的显卡直接通过 `NVML` 设定目标瓦数；
  * **通道 B（闭环动态锁频限功）**：针对锁死功耗滑块的移动版显卡，通过实时功耗/温度采样与 `nvmlDeviceSetGpuLockedClocks` 动态平滑微调频率上限，并在温度回落后自动满血解锁频率（绝不残留低频锁死）。
* **四项独立勾选生效 & 一键恢复默认**：核心超频、显存超频、最高功耗上限、目标温度墙均配有独立勾选开关与“恢复默认”按钮，未勾选项自动还原硬件默认状态。

### 4. 🌀 04 风道温控 —— 内核 `acpi.sys` 同步双风扇独立曲线与静音防抖算法
* **零杀软拦截 & 零 EC 端口竞争架构（彻底根除 `ACPI Event 15` 与热键误触发）**：
  * CPU 传感器底层升级 `LibreHardwareMonitorLib 0.9.6` + 微软 WHQL 数字签名 **`PawnIO`** 只读 MSR 模块，100% 兼容 **火绒 6.0「漏洞驱动拦截」、Defender 驱动黑名单及 Windows 11 内存完整性 (HVCI)**；
  * 蓝天双风扇转速读取与占空比控制 **100% 走 Windows 内核 `acpi.sys` 原生锁同步的三级直连通道（`advapi32!WmiOpenBlock` 内核 GUID 直连 + `AcpiBridge` DCHU 桥接 + `CLEVO_GET` 兜底，零 `0x62/0x66` 裸端口抢占）**，卸载官方 Control Center 3.0 后照常工作，从根源上杜绝裸写 EC 端口引发的 `ACPI ID=15` 字节错位、自动飞行模式（`_Q54`）或合盖睡眠（`_Q15`）误触发。
* **CPU & GPU 双独立 5 节点可拖拽温控曲线**：
  * 顶部一键切换 **只调 CPU / 只调 GPU** 独立曲线拖拽，搭配 **`-15%` ～ `+15%`** 极简转速偏移胶囊与一键强冷（Max Fan）开关；
  * 顶部全局 **静音 / 冰核 / 极速** 风道预设仅切换散热风量策略，绝不暗中篡改或压低用户的 CPU/GPU 频率设定。
* **防呼吸声稳态控制算法 & 双重硬件安全铁律**：
  * 内置**非对称热容 EMA 滤波 + `[-3%, +2%]` 防猎振死区 + 升速后 `4.5s` 保持窗口 + `±4%/s` 平滑斜率限制**，彻底消除瞬时温度毛刺引发的风扇忽快忽慢噪音，并在待机低温段维持约 `1650 ~ 1780 RPM` 安静气流；
  * **高温强制接管**：`CPU ≥ 90°C` 或 `GPU ≥ 85°C` 立即强制拉满 `100%` 转速；
  * **退出自动归还 EC**：程序退出或守护进程停止时自动将双风扇归还主板 EC 原生自动温控。

### 5. 🌈 05 背光矩阵 —— 三分区 RGB 背光与硬件温度联动
* **免装官方控制中心直控蓝天键盘灯**：原生调用 `root\WMI:CLEVO_GET` 控制左 / 中 / 右三分区独立 RGB 色彩与多级亮度。
* **Thermal RGB 温度实时变色 & 零钩子省电熄灯**：
  * 支持键盘随 CPU/GPU 实时温度在冰蓝 → 暖橙 → 警示红之间平滑渐变；
  * 基于 Win32 `GetLastInputInfo` 实现键鼠闲置超时自动熄灯（无全局键盘钩子，不触发任何游戏反作弊），触碰键鼠瞬间唤醒恢复。

### 6. 🛡️ 06 系统设置 —— 草稿态防误触、免 UAC 自启、崩溃熔断与一键诊断包导出
* **全局“点应用才生效、切页自动回滚”交互**：所有参数页修改后均处于草稿预览态，仅在点击“应用”后才真正下发硬件并持久化；未点击应用直接切换到其他页面会自动回滚为上次已保存配置。
* **免 UAC 双通道开机静默自启**：通过 Windows 任务计划程序分别注册高权限后台守护任务（`FrostCore_Worker_AutoStart`）与用户桌面托盘界面任务（`FrostCore_UI_AutoStart`），开机零弹窗静默驻留系统托盘（单击托盘图标秒开主界面，支持资源管理器重启自动重建图标）。
* **`boot.lock` 60 秒防蓝屏死循环熔断（Anti-Brick Crash Guard）**：开机应用降压/超频前自动写入 `boot.lock` 哨兵文件，稳定运行满 60 秒后自动清除；若参数过激导致启动瞬间蓝屏重启，下次开机自动熔断跳过高风险参数并恢复安全默认值。
* **滚动排障日志与一键脱敏诊断包导出**：内置总上限 `< 3 MB` 的跨进程滚动日志（`%LOCALAPPDATA%\FrostCore\logs\frostcore.log`），在 `06 系统设置` 或托盘右键菜单点击 **「导出诊断日志包」** 即可一键生成包含系统/显卡驱动版本、EC 探测快照与运行日志的 `.zip` 压缩包（自动脱敏隐藏 Windows 用户名与主机名，便于安全提交 Issue 排查）。

---

## 🚀 快速开始

### 方式一：下载免安装便携版（推荐 · 提供双版本按需选择）
1. 前往 **[GitHub Releases](https://github.com/wcfbxw/FrostCore/releases)** 下载对应压缩包并解压到任意目录：
   * 🟢 **`FrostCore-v1.0.7-win-x64-Full.zip`（免环境完整版 · 约 26 MB，首次使用 / 纯净系统强烈推荐）**：已内置裁剪优化版 `.NET 8` 运行时与签名驱动，**无需安装任何 `.NET` 环境**，解压直接打开；
   * ⚡ **`FrostCore-v1.0.7-win-x64-Lite.zip`（轻量更新版 · 约 5.5 MB，老用户升级推荐）**：需系统已安装 [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)。
2. 双击运行 **`启动冰核 FrostCore.cmd`** 或 **`FrostCore.exe`**（首次连接底层硬件守护进程时会请求一次管理员权限授权；开启“开机自启”后日常开机全程免 UAC 弹窗）。

### 方式二：从源码编译
环境要求：**Windows 10/11 (x64)** + **[.NET 8.0 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)**

```powershell
git clone https://github.com/wcfbxw/FrostCore.git
cd FrostCore

# 编译整个解决方案
dotnet build FrostCore.sln -c Release

# 发布免安装便携目录到 ./publish
dotnet publish src/FrostCore.App/FrostCore.App.csproj -c Release -r win-x64 --self-contained false -o publish
```

---

## 🗂️ 仓库目录结构

```text
FrostCore/
├── docs/
│   └── ARCHITECTURE.md          # 技术架构、进程解耦通信与底层硬件寄存器设计文档
├── src/
│   ├── FrostCore.Shared/        # 跨进程数据模型、配置契约与多客户端 Named Pipe IPC 协议
│   ├── FrostCore.Hardware/      # CPU/GPU/内存遥测、MSR 降压与功耗墙、SMM 睿频守护、NVML+NVAPI 显卡控制
│   ├── FrostCore.FanControl/    # 蓝天 Ring-0 EC 礼貌仲裁双风扇读写、非对称滤波防抖温控引擎与高温保护
│   ├── FrostCore.Lighting/      # 蓝天三分区 RGB 键盘灯控、Thermal RGB 温度渐变与闲置自动熄灯引擎
│   └── FrostCore.App/           # 零 WPF 纯轻量无边框暗黑桌面端、托盘自动休眠 WebView2 宿主、免 UAC 任务计划自启与 --worker 守护入口
├── FrostCore.sln                # Visual Studio 2022 / .NET 8 解决方案
├── 启动冰核 FrostCore.cmd        # 便携一键启动脚本
├── LICENSE                      # GNU GPL v3.0 开源许可证
└── README.md
```

---

## 🗺️ 开发路线图（Roadmap）

- [x] **v1.0.0（正式开源首发版）**
  - [x] `.NET 8 WPF + WebView2` 极客暗黑桌面界面、单实例唤醒、单击系统托盘恢复与 `TaskbarCreated` 重建支持
  - [x] 普通权限 UI 与高权限 `--worker` 守护进程解耦架构（`FrostCore_HardwareWorker_v5` 命名管道）+ 任务计划双通道免 UAC 开机自启
  - [x] CPU / GPU / 内存全景实时监控、显卡 VBIOS 最大功耗识别与空载 `P0` 高功耗体检
  - [x] Intel `MSR 0x150` FIVR 降压、`MSR 0x610` 功耗墙、无自动降频满血频率保持与 `0x1A0 / 0x774` SMM 睿频锁死自动修复守护
  - [x] NVIDIA `NVAPI Pstates20` 原生核心/显存超频、四项独立生效勾选与 `NVML` 原生/闭环锁频双通道限功
  - [x] 蓝天 Ring-0 EC 零冲突双风扇转速读取、CPU/GPU 双独立温控曲线、防忽快忽慢平滑滤波与 `90°C/85°C` 强冷保护
  - [x] 蓝天三分区 RGB 键盘背光、随温度变色（Thermal RGB）、闲置自动熄灯与 `boot.lock` 60 秒崩溃自动熔断
  - [x] 全局“点应用才生效、未保存切页自动回滚”安全草稿交互与单包便携发行
- [ ] **v1.1+（社区多平台扩展计划）**
  - [ ] 扩展华硕（ASUS）、联想拯救者（Legion）、微星（MSI）及 `NBFC` 社区笔记本风扇配置库导入
  - [ ] 深度接入 AMD Ryzen `SMU` Curve Optimizer 与 Radeon `ADLX` 显卡调校
  - [ ] 外接键鼠 `OpenRGB SDK` / Windows 11 `Dynamic Lighting` 灯光同步与中英双语界面切换

---

## ⚠️ 免责声明

处理器降压、功耗墙调整、显卡超频及 EC 风扇调速均属于底层硬件参数调校操作。尽管 FrostCore 内置了 `boot.lock` 60 秒启动熔断、高温 `100%` 强制满转与退出自动归还 EC 控制权等多重安全保护，不同体质硬件的稳定边界仍存在差异，建议每次以小步幅调整并充分测试稳定性。

---

## 📜 开源协议与致谢

本项目采用 **[GNU General Public License v3.0 (GPL-3.0)](LICENSE)** 协议开源——自由使用、自由修改、欢迎提交 Issue 与 PR 适配更多机型。

致谢以下优秀开源项目与技术社区：
* [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) (MPL-2.0)
* [PawnIO](https://pawnio.eu/) (Microsoft WHQL-Signed Modular Hardware Access Driver by namazso)
* [Microsoft Edge WebView2](https://developer.microsoft.com/en-us/microsoft-edge/webview2/)
* [NBFC-Revive / nbfc-linux](https://github.com/nbfc-linux/nbfc-linux)
