////最后的效果虽然非常实时，但是也很接近声码器。。暂停鼓捣中。。//

# OpenUtauLive

把 OpenUTAU 的歌声合成引擎做成 **DAW 实时插件**：按下 MIDI 键即时出声，四个音色参数（张力/气声/发声/性别）由 MIDI CC 与 DAW 自动化实时驱动，歌词通过歌词表文件 + 面板点选 / 键床 / CC 三种方式控制。

**架构核心：宿主进程隔离。** DAW 里只有一个纯 C++ 薄插件；全部合成发生在独立 .NET 引擎进程，经共享内存环交换事件与音频。任何崩溃、卡死、GC 抖动都止步于引擎进程，插件侧静默看门狗重启。

- **CLAP + VST3 双发行态**：同一个插件核，一份 `.clap`（FL / REAPER / Bitwig 等原生）+ 一份 `.vst3`（Ableton / Studio One 等经官方 clap-wrapper 包装），GUI 共用。
- **经典链可回退**：`OULIVE_SYNTHK=classic` 切回逐位对齐 OpenUTAU 参考输出的合成链。

---

## 功能总览

### 音色四参数（实时）

| 参数 | 默认 CC | 说明 |
|---|---|---|
| Tension 张力 | CC1 | 声门紧绷感（高频谐振加重，全幅 ×3.0 定案） |
| Breathiness 气声 | CC11 | 连续噪声成分（特征层 ap 驱动） |
| Voicing 发声 | CC2 | 清音化缩放 |
| Gender 性别 | CC4 | 频轴重采样（保持共振峰时序） |

三个入口完全等价（字节级对拍）：拖面板滑条、硬件 MIDI 控制器、DAW 参数自动化（FL 的 Last tweaked / Link to controller 直达）。同一 CC 号的三种来源互相跟随，面板滑条实时回显。

### 独立合成引擎

- 按键 → 出声：无 DAW 时引擎自身按键路径 best ~1.8 ms 量级（详见验证数值），插件侧共享内存直读、音频线程零分配零锁。
- **实时连音**：相连音符自动 morph（80ms 窗），长释出交接（160ms 尾缓冲）——T12-160 定案；重触发/ steal / CC123 等场景安全降级为断音。
- **崩坏保护**：引擎进程死亡 → 插件静音不崩宿主 → 看门狗自动重启引擎；面板状态行可见 `engine: live/idle/off` 变化。
- **延迟上报**：v1 PDC = 提交前瞻 + 引擎自报延迟，宿主可正确对轨。
- 采样率 44.1k / 48k 原生跟随宿主（分析缓存按采样率分离）；单声道（和弦需多实例）。

### 歌词与音素系统

**表文件 `lyrics.txt`**（UTF-8，与插件同目录；也可用 `OULIVE_LYRICS` 环境变量直给序列）：

```text
#!oulive-table 1
# '#' 开头是注释

[meta]
voicebank = 重音テト単独音        ; 信息性记录，不参与运行时

[bind]
# 歌词选择 CC：env OULIVE_CC_LYRIC 显式 > [bind] cc > 缺省 20
cc      = 20
cc-mode = linear                  ; linear(缺省) | direct
# 选词模式：sequence = 初版顺位录词（点选/CC 生效一次，之后顺位继续）；select = 常驻粘滞
word-mode = sequence
# 音色旋钮 CC 换绑（缺省 1,11,2,4 = tension,breathiness,voicing,gender）
knobs   = 1,11,2,4
# 键床选音素（可选）：区间线性铺到全表；note-sound=1 选择即唱
# note = 48..59
# note-mode = region
# note-sound = 1

[table]
a                                 ; 第一列=歌词文本（| 或 TAB 分列，余列为元数据）
ka
s
…
```

- **兼容**：无 `#!oulive-table 1` 头 = 旧版裸列表格式（逐字节兼容）；格式错误报 1 基行号、**不降级解析**（宁报错不误唱）。
- **选音素的方式**（可并用）：
  1. **顺位消耗**——每个音符依次取下一表项（初版语义，缺省）；
  2. **CC 选择**——拨 `[bind] cc` 号选表项；`word-mode=sequence` 下生效一次、之后顺位继续，`select` 下常驻粘滞；
  3. **键床区间**——`[bind] note=48..59`：按哪个键唱哪个音素（select-and-sing，可静默模式）；
  4. **面板点选**——加载后面板列出全部表项，**点哪行下一个音唱哪行**，之后顺位继续；
  5. **keyswitch 复位**——默认单键复位顺位指针（ tabel 可配）。

### 嵌入式 UI（原生 Win32，零第三方库）

- 暗色面板（贴 FL/宿主深色主题）：四滑条 + 数值、**歌词表列表（点选）**、状态行（引擎三态 / 歌词数 / 绑定 CC / 欠载计数）。
- FL 中嵌入插件面板（set_parent）；支持浮动宿主（set_transient）。
- **UI 只读原则**：不写任何文件；歌词表编辑走文本文件 + 外部工具（开放接口不锁死）。

### 配套工具

| 工具 | 用途 |
|---|---|
| `templates/lyrics-template.txt` | 表格式全格式模板（带注释教学） |
| `scripts/check-lyrics.ps1` | 表文件校验器（退出码 0/1，逐行诊断，三方语义与引擎/插件一致） |
| `scripts/new-lyrics.ps1` | 旧 `OULIVE_LYRICS` 环境变量 → 新格式表迁移器 |

---

## 安装（二进制部署）

前置：本机已安装 **OpenUTAU** 并装有 UTAU 音源（引擎直接引用 OpenUTAU 安装与本机音源，工程只存音源标识；**不附带、不分发任何 UTAU 音源**）。

```powershell
# CLAP（FL / REAPER / Bitwig …）
Copy-Item "<部署包>\*" "C:\Program Files\Common Files\CLAP\" -Recurse -Force
# VST3（Ableton / Studio One / Cubase …）
Copy-Item "<部署包>\ou_live_clap.vst3" "C:\Program Files\Common Files\VST3\" -Recurse -Force
```

- VST3 为 **thin 形态**：运行时查找同名 `.clap`——**两个文件必须成对安装**；缺 `.clap` 时宿主显示无工厂（失效安全，不伪装）。
- FL 里出现双实例属 wrapper 特性：链路用同一引擎（可关桥接份）。
- 回退：删除新文件即回到安装前状态（插件不写文件、无注册表项）。

常用环境变量：

| 变量 | 作用 |
|---|---|
| `OULIVE_SYNTHK` | `classic` = 经典合成链（逐位对齐 OpenUTAU 参考输出） |
| `OULIVE_LYRICS` | 逗号/顿号分隔的歌词序列（表文件的旧式等价物） |
| `OULIVE_CC_LYRIC` | 歌词选择 CC 号覆盖（显式 > 表内 [bind]） |
| `OULIVE_LOOKAHEAD_MS` | 提交前瞻覆盖（默认随宿主块自适应） |
| `OULIVE_LOG_PATH` | 引擎/插件日志重定向（诊断隔离用） |

---

## 架构速览

```
┌──────────────────────── DAW 宿主进程 ────────────────────────┐
│  OpenUtauLive .clap / .vst3   (C++20, 薄插件, 音频线程零分配零锁)  │
│    MIDI/自动化/transport ─┐                                      │
│                          │ + 嵌入式 UI (原生 HWND, 主线程)        │
│   看门狗(心跳/重启)        │                                      │
│   PDC 上报                │        读音频环  输出                  │
└────────────────────────────┼────────┼──────────────────────────┘
                             │        │
                     共享内存协议 (ou_live_protocol.h, static_assert 布局)
                       · 事件环: plugin → engine (定长记录, SPSC)
                       · 音频环: engine → plugin (绝对采样位置索引)
                       · 参数快照(双缓冲) · 心跳/统计
                             │  + TCP loopback (JSON 控制面)
             ┌───────────────┴──────────────────────────────┐
             │  OuLive.Engine.exe  (.NET 10, 独立进程)         │
             │   音源/oto 加载 · 分析缓存(预热+落盘)             │
             │   逐音分块合成 · 参数曲线求值 · 特征域映射         │
             │   崩溃 = 只死自己；插件静音 + 看门狗自动重启        │
             └───────────────────────────────────────────────┘
```

**为什么用绝对采样位置而不是 FIFO**：DAW 会跳转、停止、循环。以绝对采样位置为索引，引擎按位置写、插件按位置读，天然一致，不需要时钟同步。
**为什么进程隔离**：插件侧是纯 C++ 音频回调（零分配、无 GC）；引擎是普通 .NET 进程（可 JIT、可重启、可随意分配）。GC 抖动与 AOT 不可卸载两大风险在架构层被消除。

---

## 从源码构建与自检

前置：Windows、.NET 10 SDK、PowerShell **5.1**（本项目脚本全部 UTF-8 **with BOM**，勿用无 BOM 工具重存）、MSVC（C++ 侧）。

```powershell
# .NET 侧（协议 / 渲染 / OpenUTAU 适配 / 引擎 / 仪器）
powershell -NoProfile -File scripts\build.ps1

# 协议布局一致性（C ↔ C# 25 项断言）
powershell -NoProfile -File scripts\verify-abi.ps1

# 引擎自检（无 DAW；classic/new 两态；含欠载检查）
dotnet run --project engine\OuLive.Engine -c Release --no-build -- --selftest

# 跨语言端到端（C++ 探针 → 共享内存 → .NET 引擎）
powershell -NoProfile -File scripts\cross-lang-check.ps1

# 插件构建（CMake；含 CLAP 与 VST3 两目标 + 迷你宿主检查器 ou_live_clap_check）
cmake -S plugin -B plugin\build -A x64
cmake --build plugin\build --config Release

# 长时浸泡（可选）
powershell -NoProfile -File scripts\soak.ps1 -State new -Hours 24
```

**回归/验收套件**（防倒退的仪器，任一批次改动后必跑）：ABI 25 项、双态自检、跨语言端到端、连音场景 8 例逐位、四参数方向/中性恒等锚、立体声转换逐位、classic 参考锚 SHA compare、宿主块尺寸扫锚（512/2048/4096 音头无丢失硬门）、CLAP 壳检查器。完整测量史见 `docs/04-verification.md`。

---

## 硬约束（改代码前必读）

1. **插件音频回调内禁止**：分配、锁、文件/网络 IO、日志、异常、`std::function` 间接调用带来的分配。
2. **渲染线程与音频线程解耦**：引擎只往共享内存写，插件只读；无同步等待；诊断日志一律走无锁环由主线程/后台线程落盘。
3. **延迟必须上报**：PDC = 提交前瞻 + 引擎自报延迟；不上报会让整轨错位。
4. **单声道**：引擎一条声部一条曲线集；和弦需要多实例。
5. **音源不打包**：插件只加载用户本机已安装的音源；工程只保存音源标识。
6. **验收声明必须可指 raw**：凡"通过/欠载 0/逐位相等"结论，必须可指到落盘原始产物路径（不接受无落盘的口述）。
7. **历史文件追加式**：验证日志与偏差表只追加、不原地改写（历史勘误以追加更正件承载）。

---

## 目录

| 路径 | 内容 |
|---|---|
| `docs/00-architecture.md` | ADR-0001：进程隔离架构、时序、非目标 |
| `docs/01-ipc-protocol.md` | 共享内存布局 + 事件记录 + 控制通道消息表（**接口契约**） |
| `docs/02-roadmap.md` | 里程与新特性排期 |
| `docs/03-risk-register.md` | 风险登记册（含音源授权） |
| `docs/04-verification.md` | **测量日志**：V1–V13x 每项断言的数字、方法与原始产物指针 |
| `docs/07-已知良好配置.md` | 部署/使用/故障排查的一手手册（§8.10 表格式、§十一 UI、§十二 VST3） |
| `docs/10-新合成核设计.md` | 双态合成核设计契约 |
| `docs/11-新引擎协作流程.md` | 仪器先行/验收/复审的协作纪律 |
| `docs/12-引擎原理通俗版.md` | 面向使用者的原理说明 |
| `shared/` | 协议（C 权威 + C# 镜像、环读写） |
| `engine/OuLive.Engine/` | 引擎进程宿主（控制面、取词、渲染调度、提交线程、心跳） |
| `engine/OuLive.Synth/` | 特征域映射（FeatureShaper 四旋钮） |
| `engine/OuLive.Render/` | 合成核心（逐音分块、oto、分析缓存） |
| `plugin/src/` | C++ 插件：CLAP 壳、engine_link、UI（`gui/`）、VST3 wrapper 配置 |
| `tools/OuLive.SynthSpike/` | 仪器套件（延迟/质量/场景矩阵/块扫） |
| `scripts/` | build / verify-abi / cross-lang-check / soak / check-lyrics / new-lyrics |
| `templates/` | lyrics-template.txt |

---

## 许可

- **本项目自身：MPL-2.0**（全文见 `LICENSE`；与官方参考插件 `openutau-vst-bridge` 一致，便于复用其骨架）。
- 依赖：OpenUTAU / worldline.dll（MIT，保留版权声明）、CLAP（MIT）、clap-wrapper（MIT）、VST3 SDK 3.8+（MIT）。全部第三方声明逐条见 `THIRD-PARTY-NOTICES.md`；合规审查记录见 `docs/03-risk-register.md` 附录 C。
- **不包含**任何 UTAU 音源，也不捆绑第三方 resampler（moresampler / fresamp / wavtool 系列许可不可查；macres / RUCE 为 GPL-3.0）。

## 平台

- Windows 10/11 x64（当前支持范围）。macOS（AU/VST3）与 upstream OpenUTAU 集成在排期中（见 `docs/02-roadmap.md`）。
