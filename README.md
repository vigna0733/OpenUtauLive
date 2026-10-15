# OpenUtauLive

把 OpenUTAU 的歌声合成引擎做成 **DAW 插件**：按下 MIDI 键即时出声，参数曲线（张力/气声/发声/性别）可由 MIDI CC 与 DAW 自动化驱动，歌词用键位/热键推进。

**v1 的首要目标不是音质，而是"崩溃不连带 DAW"。** 因此架构上先把渲染器放进**独立进程**：DAW 进程里只有一个纯 C++ 的薄插件，任何崩溃、卡死、内存爆炸都止步于引擎进程。

---

## 当前状态

| 里程碑         | 内容                                            | 状态                                             |
| ----------- | --------------------------------------------- | ---------------------------------------------- |
| **M0 尖峰**   | 用 `worldline.dll` 验证"分析缓存 + 分块合成"的热路径延迟       | 🟢 **已验证**（按键→首样本 p95 **3.39 ms**）             |
| **M1 引擎进程** | 独立进程 + 共享内存 IPC + 控制面 + 看门狗 + 离线渲染            | 🟡 **主链路已跑通**（跨语言端到端验证通过），剩余：崩溃重启、落盘缓存、48k 全链路 |
| M2 插件壳      | CLAP 插件（→ VST3 via clap-wrapper）、MIDI/自动化/PDC | ⚪ 骨架已建，未编译验证                                   |
| M3 可用性      | 歌词表与 key switch、CC 映射矩阵、连音、压测                 | ⚪ 未开始                                          |
| M4 产品化      | 安装/签名、macOS、许可文书、上游对齐                         | ⚪ 未开始                                          |

**已实测（i7-14650HX / .NET 10 / worldline v0.1.574.1 / Release）**

| 指标 | 数值 |
|---|---|
| 分析（可完全缓存） | 13–15× 实时；预热 2.7 s 源音频 = 78 ms |
| **按键路径分配（M0-9）** | **56 B**（改前 542 KB/音） |
| **按键 → 首样本（引擎热路径）** | **best 1.79 / p95 3.6 ms** |
| **块边界质量（M0-10）** | 朴素直拼 5.02x → **0.88x**；能量中位差 3.5% |
| **块长自适应（M0-11）** | 64…2048 采样块**全部 0 欠载**；首块余量 ≥11x |
| 引擎端到端首音延迟 | 22.5 ms（128 块）/ 默认块长 3 帧 |
| 流式渲染 CPU | 20.7% 单核/路（f0=440 Hz，`--chunk 3`）；`--chunk 6` → 11.7%，`--chunk 10` → 10.5% |

块长是现场最重要的旋钮：**`--chunk` 越小延迟越低、CPU 越高**（详见 [docs/02-roadmap.md](docs/02-roadmap.md) 的取舍表）。
完整验证方法与负面发现见 [docs/04-verification.md](docs/04-verification.md)。

---

## 架构速览

```
┌──────────────────────── DAW 宿主进程 ────────────────────────┐
│  OuLive.clap  (C++20, 薄插件, 音频线程零分配/零锁)            │
│    MIDI/自动化/transport ──┐         ┌── 读音频环 → 输出       │
│    看门狗(心跳/重启)       │         │   PDC 上报              │
└────────────────────────────┼─────────┼────────────────────────┘
                             │         │
        ┌────────────────────┴─────────┴────────────────────┐
        │  共享内存 (ou_live_protocol.h)                     │
        │   · 事件环  plugin → engine  (定长记录, SPSC)      │
        │   · 音频环  engine → plugin  (绝对采样位置索引)    │
        │   · 参数快照(双缓冲) · 心跳/统计                    │
        └────────────────────┬──────────────────────────────┘
                             │  + TCP loopback (JSON 控制面)
        ┌────────────────────┴──────────────────────────────┐
        │  OuLive.Engine.exe  (.NET 10, 独立进程)            │
        │   · 音源/oto 加载 · 分析缓存(预热+落盘)            │
        │   · 逐音分块 WORLD 合成 · 参数曲线求值             │
        │   · 崩溃 = 只死自己；插件静音 + 重启               │
        └───────────────────────────────────────────────────┘
```

**为什么"位置索引环"而不是 FIFO**：DAW 会跳转、停止、循环。以**绝对采样位置**为索引，引擎按位置写、插件按位置读，天然一致，不需要时钟同步。

**为什么进程隔离先行，反而更省事**：插件侧是纯 C++ 音频回调（零分配、无 GC），引擎是普通 .NET 进程（可 JIT、可重启、可随意分配）。可行性分析里两个最高风险 —— **GC 抖动**与 **NativeAOT 不可卸载** —— 在 v1 架构下同时被降级/消除。

---

## 目录

| 路径 | 内容 |
|---|---|
| `docs/00-architecture.md` | ADR-0001：进程隔离架构、时序、升级路径、非目标 |
| `docs/01-ipc-protocol.md` | 共享内存布局 + 事件记录 + 控制通道消息表（**接口契约**） |
| `docs/02-roadmap.md` | M0–M4 任务分解与验收标准 |
| `docs/03-risk-register.md` | 风险登记册（含音源授权） |
| `shared/include/ou_live_protocol.h` | 协议权威定义（C，编译期 static_assert 校验布局） |
| `shared/OuLive.Protocol/` | C# 侧镜像 + 布局断言 + 环读写实现 |
| `engine/OuLive.Render/` | 实时渲染核心：`worldline` P/Invoke、oto 解析、分析缓存、分块合成、测试音源生成器 |
| `engine/OuLive.OpenUtau/` | 引用已安装 `OpenUtau.Core.dll`（程序集/原生库探测解析 + 启动自检） |
| `engine/OuLive.Engine/` | 引擎进程宿主（控制面、事件消费、渲染调度、心跳） |
| `plugin/` | C++ 侧：`engine_link`（共享内存客户端）、`shm_probe`（探针）、CLAP 骨架（M2） |
| `tools/OuLive.Spike/` | **M0 度量工具**：延迟、分块质量、CPU |
| `docs/04-verification.md` | **验证手册**：每一项断言怎么复现、哪些还没验证 |

---

## 快速开始

> 本机只装了 Windows PowerShell 5.1（没有 `pwsh`），所以脚本用 `powershell -File` 调用。
> **脚本必须是 UTF-8 带 BOM**：5.1 会按 GBK 解码无 BOM 的 UTF-8 文件，中文注释会导致解析错误。

```powershell
cd D:\openUTAULive

# 1) 构建 .NET 侧（协议 / 渲染核心 / OpenUTAU 适配 / 引擎 / 尖峰工具）
powershell -NoProfile -File scripts\build.ps1

# 2) 协议布局一致性（C ↔ C#，25 项）
powershell -NoProfile -File scripts\verify-abi.ps1

# 3) M0 尖峰：分析缓存预热 + 热路径延迟 + 分块质量
dotnet run --project tools\OuLive.Spike -c Release --no-build

# 4) 引擎端到端自检（无 DAW）：事件 → 渲染 → 音频环 → wav
dotnet run --project engine\OuLive.Engine -c Release --no-build -- --selftest artifacts\selftest.wav

# 4b) 实时节拍扫描：64…2048 采样块各跑一遍，检查是否跟得上 + 首音延迟
dotnet run --project engine\OuLive.Engine -c Release --no-build -- --sweep --chunk 3

# 5) 跨语言端到端：C++ 探针 ↔ 共享内存 ↔ C# 引擎
powershell -NoProfile -File scripts\cross-lang-check.ps1
```

C++ 侧（可选，需要 MSVC）：

```powershell
& "C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools\VC\Auxiliary\Build\vcvars64.bat"
cl /nologo /utf-8 /std:c++20 /EHsc /I shared\include /I plugin\src `
   plugin\src\engine_link.cpp plugin\src\shm_probe.cpp /Fe:artifacts\ou_live_shm_probe.exe /Fo:artifacts\
artifacts\ou_live_shm_probe.exe --self-test
```

尖峰输出示例（真实数字见 [docs/04-verification.md](docs/04-verification.md)）：

```
[3/6] 分析缓存预热
  预热            : 6 个文件 / 源音频 2.70 s, 用时 78.0 ms
  等价实时率      : 34.8x（越大越好，这是可缓存的证据）
[4/6] 热路径延迟（300 次；音符 300 ms，f0=440.0 Hz，首块 2 帧 = 20 ms）
  >>> 按键 → 首样本: best 1.837 / p50 2.123 / p95 3.391 ms
  持续演唱 CPU    : 6.26% 单核（按 best）
[5/6] 分块等价性
  分块 vs 整段  : 最大波形偏差 4.225E-001 → 波形不等价，属预期（激励相位按调用起点重置）
  帧能量包络差  : 最大相对差 3.8 %  → 包络一致 OK
  边界突跳比    : 2.02x 局部正常跳变  → M1 加交叉淡化
```

---

## 硬约束（改代码前必读）

1. **插件音频回调内禁止**：分配、锁、文件/网络 IO、异常、日志、`std::function` 间接调用带来的分配。
2. **渲染线程与音频线程解耦**：引擎只往共享内存写，插件只读；不存在同步等待。
3. **延迟必须上报**：v1 的 PDC = 1 个缓冲 + 引擎自报延迟；不上报会让整轨错位。
4. **采样率**：引擎原生支持 44.1 k / 48 k（分析缓存按采样率分离）。默认跟随宿主；`--force-44100` 仅用于与 OpenUTAU 导出做逐样本比对。
5. **单声部**：WORLD 引擎一条声部一条曲线集。和弦需要多实例。
6. **音源不分发**：插件只加载用户本机已安装的音源；预置/工程只保存音源标识。详见 `docs/03-risk-register.md`。
7. **环境变量残留**：请检查并清除 `OULIVE_SYNTH` 环境变量残留（V66 老账，已无害但会打警告）。

---

## 许可

本项目自身：**MPL-2.0**（与官方参考插件 `openutau-vst-bridge` 一致，便于复用其骨架）。

依赖：OpenUTAU / `worldline.dll`（MIT，二进制可再分发，保留版权声明）、CLAP（MIT）、clap-wrapper（MIT）、VST3 SDK 3.8+（MIT）。
**不包含**任何 UTAU 音源，也不捆绑第三方 resampler（moresampler / fresamp / wavtool 系列许可不可查，macres / RUCE 为 GPL-3.0）。
