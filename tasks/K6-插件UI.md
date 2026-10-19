# K6-插件 UI（需求设计轮 → S1 可见性尖峰 → 实现轮）

状态：**已发布（设计轮阶段）**
依据：**所有者需求（2026-10-16）**："插件需要UI"。
前置全关：K0–K4a + K5（基线 commit `b2b8182`）。

---

## 1. 需求转译（发布方起草，供设计轮对照盘点）

| 需求点 | 转译 |
|---|---|
| 插件需要 UI | 当前插件是 **headless CLAP**（plugin.cpp 无 clap_gui 扩展）——FL 里只有一个"无界面"占位。要一个** !***可见窗口 !*** |
| 之前说过"不写 UI，别许诺" | 那是 K5-F3 的**编辑工具**边界（防止 F3 变成 UI 工程）；**所有者现在明确翻案**——UI 正式立项 K6 |
| 开放式接口的第四表面 | 文件（lyrics.txt）+ MIDI（CC/Note）仍是**真值来源**；UI 是第三个控制表面 + 呈现层，**不锁死外部编辑** |
| **"最好能兼容各个 daw"（2026-10-16 追加）** | UI 与分发形态按**跨宿主**设计：① CLAP GUI win32 嵌入（REAPER/Bitwig 等通用）② FL 特例（其 CLAP 路线待盘点）③ **D 方案新增**：官方 `free-audio/clap-wrapper` 把现有插件核包成 **VST3**（Ableton 等不吃 CLAP 的 DAW 直接可用），AU 为 macOS 远期。验收含**多 DAW 冒烟矩阵**（FL 主 + 免费 DAW 副测） |

## 2. 设计轮必查盘点项（带证据）

1. **插件现状**：plugin.cpp 入口/扩展声明一无 GUI（`rg clap_plugin_gui plugin/` 应 0 命中）；主线程结构（process/audio 线程 vs 缺少 UI 线程）；现有 40 处 CC 相关代码的可复用面；
2. ** Host 行为**：**FL Studio 的 CLAP 宿主支持**——headless CLAP 在 FL 里=无 editor/占位？FL 对 `clap/gui/win32`（HWND 嵌入）的支持现状（查 Image-Line 官方 changelog / forum 证据；FL 21.2+ 的 CLAP 支持走 bridge 还是 native）；**这是 A 方案可行性的关**；
3. **CLAP GUI API**：clap_host/gui 扩展回调表（与 clap_entry 的 PORTABILITY——win32 extension 在 FL 的窗口裁剪 DPI 行为；resize 扩展有无支持）；
4. **引擎/音路零共线**：UI 线程**不得**触碰 audio 线程与 ring（事件只走既有 control-plane 通道：CC 已有路径 / setLyrics；新 UI 控制要是复用 CC 映射=零新增音路通道——**优先零 diff 于音路**）；
5. **候选技术形态**（设计轮三形式草案）：
   - **A：CLAP clap/gui/win32 原生 HWND**——轻（raw Win32 API / 或最小 hw controls）；FL 原生嵌入（若 S2 盘点支持）；
   - **B：窗口 + 绘制库**（Dear ImGui / GDI+ 自绘）——观感好但包体/线程复杂度高；
   - **C：外部面板 exe**（独立窗口进程，走 control-plane）——不碰 plugin 代码但"多一个窗口进程"体验差；**默认不推**；
   - **D：clap-wrapper 双形态分发**（CLAP 原生 + wrapper 出 VST3）——**跨 DAW 兼容的正解**：同一插件核（plugin.cpp/config 不动或最少动），wrapper 编译出 VST3 版本；代价=加一个 wrapper 构建目标 + VST3 SDK 依赖；设计轮盘 compatible-worth（wrapper 活跃度/许可/构建集成成本）；
6. **DAW 兼容矩阵**（实现轮验收用）：FL（主力，人工实测）+ 免费侧副测（REAPER 可不限时试用/Bitwig 30 天试用等——挑 1–2 个代表）；每格="装载/出声/UI 出现/关闭无泄漏"四查；**矩阵在 MVP 之外逐 DAW 渐进**，不以"全 DAW 全绿"为 MVP 门；
7. **S1 可见性尖峰**（实现轮第一件）：最小 GUI clap（一个静态 HWND 子窗 + 标题），**只在 FL 里"看得见关得上"**——触发 K6 的"结构变更先尖峰"门。设计轮只出 spike 方案，不写码；若采纳 D 方案，S1 平行做 **VST3 wrapper 可见性尖峰**（wrapper 出包能被非 CLAP DAW 加载）。

## 3. UI 控件建议清单（设计轮按盘点改写）

| 控件 | 数据源 | 控制去向 |
|---|---|---|
| 四旋钮（tension/breathiness/voicing/gender） | 当前 CC 1/11/2/4 值 | 发等效 CC 事件（**复用既有映射，零新增**） |
| 状态显示（synth= new/classic、引擎在线、ring 健康） | 引擎日志/心跳（新增查询通道？——设计轮判"最小化新增"） | 无（只读） |
| 歌词表显示/点选（K5 B2 下标选择器可视化） | lyric 表（引擎已推） | 发 CC 下标事件（同 B2 通道） |

## 4. 边界

- **thin plugin 原则不变**：UI 逻辑在 C++ 侧、引擎进程 GUI-free；
- **音路锚全保**：classic 波形锚与新核锚（abi 25/25 / k3b 8/8 / k4a 两源 / ecd3baee）在实现轮 landing 后**全量重跑**；
- **失效安全**：UI 线程异常被捕获**不得拖拽 audio**（V66 精神）；窗口关闭 = 释放（GDI 泄漏=审计项）；
- **entry 分支纪律**：K3 P6 风格——新 UI 分支 + 新源文件，legacy/无 GUI 行为路径**原语句不动**；
- 设计轮**零代码**（同 K5 设计轮边界）；主报告 `artifacts/k6-design-proposal.md`。

## 5. 设计轮交付

1. 盘点表（§2 逐项"是/否/半是"+证据）；
2. 三形式方案对照表 + **发布方推荐**；
3. 控件 P 列表（MVP vs v2 分层；每条标注"零新增音路"或"新增通道"）；
4. S1 spike 方案（检查表：FL 里"窗口出现+不崩+造成 0 音路 diff"）；
5. **需所有者裁定的问题清单**（A/B/C 选型、控件取舍、外观层级）；
6. 实现批拆分与预算。

---

## 15. 发布方裁K6-设计轮（2026-10-16，采设计轮推荐默认 + 所有者"兼容各 DAW"已定基）

| # | 裁定 |
|---|---|
| Q1 | **采 A（原生 HWND）**——零第三方依赖、插件核保持薄；B/C/D 之外留作未来叠加 |
| Q11 | **采 A+D**：A 先落（MVP），D（clap-wrapper → VST3）为分发层，**S1-VST3 尖峰在 S1-GUI 通过后**开批（避免双风险并发调试）|
| Q15 | **采 thin 形态**（不重构 plugin.cpp；.vst3 与同源 .clap 成对部署）|
| Q13/Q14 | **FetchContent 或子模块钉 tag `v0.16.0`**；**许可证口径（MIT vs 旧 README GPL3 历史）owner 复核后**才进依赖|
| Q16 | **参数 ID 0..4 钉死**（CLAP params.h 恒定规则）；VST3 态加"存工程重开"回归项（U-10）|
| Q2 | MVP 控件 = **四旋钮 + 状态显示**；歌词点选排 S4 批 |
| Q5 | **UI 只读**：不写歌词文件/不热载（R-30 精神 + CLAP 目录管理员保护区）|
| Q4 | 状态显示 MVP = 插件自持值（kCcMap/引擎在线心跳）；高级快照块接线不进 MVP |
| Q3/Q7 | 外观由 owner 看截图判；嵌入 vs 浮窗由 **S1 实测定**（U1 未查证项）|
| Q17 | **暂不签名**（无证书；登记 OB-12 SmartScreen 零信誉注记）|
| Q12 | DAW 矩阵 MVP = **FL + REAPER**（后者一个宿主测 CLAP/VST3 双态）；其余逐 DAW 渐进|


**⇒ S1-GUI 尖峰批立刻派发**；S1-VST3（wrapper）批随后。owner 可随时否决任一条（主流水线照转）。

---

## 16. U1 定案（owner FL 实测，2026-10-16）

- **实测结果：窗口嵌在 FL 的插件面板内部（embedded）**——`set_parent` 被调用，`WS_CHILD+SetParent` 形态在 FL/Fruity Wrapper 上成立。
- 判定含义：S2 控件批按**嵌入形态**设计（随面板尺寸工作、无独立标题栏）；C 外部面板兜底**降为纯备档**。
- 定案去处：docs/07 §11.3 附定案行；codewise D126 记"U1=embedded 定案"（v35）。

---

## 17. S2 跟进登记（2026-10-16）

| # | 事项 | 处置 |
|---|---|---|
| F-1 | **冒烟仪器首次误写用户 `plugin.log`**（进程内 SetEnvironmentVariable 不影响已启动子进程的 CRT getenv 快照）——agent 已按最后一次启动标记截断还原，改由父进程设 `OULIVE_LOG_PATH` 隔离后续 | 教训：仪器日志一律隔离路径；截断还原=相应对仪器而非对用户数据。S3 派发带提醒：**仪器落笔只能进 artifacts/** |
| F-2 | 控件未新建 .cpp（避免动 CMakeLists = 违反 ark 零 diff 边界）——S2 落在 plugin_gui.{h,cpp} 内 | 若后续文件超 ~800 行，S4 开批时允许 plugin/src/gui/ 加新 gcc 源文件 + CMakeLists +N 行（届时属白名单，需预先申报）|
| F-3 | 四旋钮固定盯默认 CC1/11/2/4，**若工程用非默认 setMapping 则不跟随** | ✅ **已落（S2c-b2，v37/D131）**：`[bind] knobs=` 可换绑（默认仍 1/11/2/4）⇒ UI 标签 / 引擎 `setMapping` / 出站镜像三处同源；未配置 = 现状。证据 `docs/04` V126 |
| F-4 | U1 定案（embedded）已入 §16 | 关 |

| F-5 | **S2 排空回调的 LogLine 文件写入在音频线程**（cap 64 条、纯诊断）——终审⚠不阻塞 | ✅ **已落（S2b 顺带，v36/D128）**：音频线程诊断全部改走**无锁日志环**（`PluginGui::AudioLog`），**主线程**（GUI `WM_TIMER` / `destroy` / 插件 `deactivate`）排空后经 `LogLine` 落盘 ⇒ **音频线程代码零文件 I/O**（`grep LogLine plugin/src/plugin.cpp` 剩余命中全在主线程）。证据 `docs/04` V125 步骤 3 |

---

## 18. S2 外观裁决（owner，2026-10-16）

- **功能：可以（四旋钮通、嵌入活）**；**外观：不好看——成立**。owner 截图判它的四处糙点：
  (1) 顶部标题行截断（"breathiness /" 被裁）；(2) 值列/标签列不齐（行标签宽度不一、CC 注释有的有有的掉）；(3) 底部 `mode: embedded (parent` 溢出；④ 系统默认字体+无配色，与 FL 暗色面板格格不入。
- 处置：**S2b 外观抛光批**（规范见派发文本 §18 规范块）：360×240 + Segoe UI + 暗色配色 + 固定三列布局 + 省略号兜底；K 锚/GDI 全量复跑不变。
- Q3 外观终裁在 S2b 后由 owner 新截图判；当前判词"目前可以（功能）"已留档。
- **S2b 落定（2026-10-16）**：四糙点全修（见 `docs/04` **V125** 步骤 2 新旧截图对照）；F-5 一并落定（§17 打勾）。语义零变化：P0 小环/`PushCc`/`kCcMap`/参数 ID 0..4 未动；K 锚全绿、abi raw IDENTICAL S1、对拍四通道 memcmp 全同、GDI 50 循环 delta=0。偏差 **v36**（**D128**=S2b 外观抛光+F-5 落定 / **D129**=省略号·字体·配色三规范归档）。**待 owner 新截图复判（Q3）**。

---

## 19. 新需求登记：设备 MIDI CC ↔ 滑条双向链接（owner，2026-10-16）

**owner 问**："如何把自己设备的 MIDI CC 链接到插件滑块"。

- **今天已可用**：① 控制器直发 CC1/11/2/4 → kCcMap（UI 滑条=同路第二入口，S2 对拍字节等价）；② FL 原生 Link to controller → CLAP params 0..4（任意 CC 桥接，无插件改码）——owner 待实测，菜单路径随 FL 版本，实测后补 docs/07。
- **缺口（S2c 批，S2b 落地后派发——同文件不并行）**：
  - **S2c-a 视觉跟随**：process() 收到 kCcMap 四通道 CC → 状态快照（无锁，复用 S2 SPSC 模式）→ GUI 线程 WM_TIMER 刷新 TBM_SETPOS——"硬件推子动，屏上滑条跟着走"；
  - **S2c-b 绑定开放**（K5 [bind] 精神）：四旋钮 CC 号可配（外部表/扩展 [bind] 段/MIDI-learn 三方案由设计论证择一）——同时了结 F-3（跟随 setMapping 或显式覆盖）；
  - **S2c-c（仅登记不默认做）**：滑条动作上报宿主自动化（param 事件外发）——若 owner 要 FL 录自动化再立项。
- 顺序：**S2b（外观，进行中）→ S2c（本节）→ S3 状态显示 → S4 点选 → S1c-VST3**。

---

## 20. MIDI 关联调查轮结论（2026-10-16/17，零代码）

**owner 两症状的代码级根因（带证据）**：
- **(b) FL Link to controller 不可用**：插件**从不向宿主上报参数事件**（`out_events`/`PARAM_GESTURE_*`/`request_flush` 全仓 0 命中）——FL 的"Last tweaked parameter"机制靠"插件通知参数变化"，我们没有出口。入站 PARAM_VALUE 反而已处理（`plugin.cpp:1415-1427`/`1804-1819`）——方向反了，不是没接。
- **(a) 推子没反应**：CC 全转发但引擎只认 1/11/2/4（+CC20 歌词），其它号**静默丢弃**；且 CC 日志是**进程级前 16 条额度**，耗尽后误判"CC 没到"（诊断盲点，不是真没日志）。
- **意外惊喜**：**S2c-a 视觉跟随其实已在 HEAD 落地**（RefreshAllKnobs + 120ms WM_TIMER）——owner 还没实测到它是因为 (a) 未映射号 + (b) 无出站链；改列"待 owner 验收"。

**业界方案对照**：①宿主参数链（缺出站半边）②remote-controls（仅 Bitwig 证实支持）③插件内 MIDI-learn（Surge XT 式右键）④FL Wrapper 128 CC 桥（**今天就能用**的零改码兜底）。wrapper VST3 不能替代出站上报。

**S2c 重排（按调查结论）**：
- **S2c-0（P0）**：出站参数链（UI/CC 动作 → PARAM_VALUE + gesture + request_flush）+ get_value 同步 + 参数→UI 跟随验收 = **同时了结 (a)(b)**；
- **S2c-d**：CC 日志去额度/限流 + 未映射 CC 号落日志（终结诊断盲点）；
- **S2c-b2**：`[bind]` 在插件侧已解析零生效（plugin.cpp:526-529）→ 直接接线（CC 号可配，了结 F-3）；
- remote-controls 暂缓（仅 Bitwig 有收益）；S2c-c（自动化上报）并入 S2c-0。
- **owner 今天可用**：FL Wrapper 的 128 个"MIDI CC"参数桥接任意推子 → CC1/11/2/4（报告 §5 步骤）。

---

## 21. owner 实测通关：硬件 MIDI CC 链路打通（2026-10-17）

- **owner 自述："是我没有链接到控制器。现在我成功实现了"** —— (a) 症状结案：根因 = FL 侧控制器→通道的路由未接（非插件缺陷）；接通后硬件推子已实时驱动四旋钮。
- 判定意义：**硬件 CC 与 UI 滑条平权**（同走 kCcMap，S2 对拍字节等价）——四旋钮从"鼠标拧"升级为"演奏中实时拧"。
- 仍开放的后续（照 §20 排程，优先级不变）：**S2c-0 出站参数链**（了结 FL Link to controller/"Last tweaked"——(b) 症状仍未通）、**S2c-b2** CC 号可配（现在仍钉 1/11/2/4，owner 设备号若不同需 FL 桥接过渡）、**S2c-d** CC 日志额度盲点；S2c-a 视觉跟随**待 owner 复测**（推子动时屏上滑条是否跟着走——理论已在 HEAD）。
- 观测留档：本轮日志见 2 次"提交被钉住 ~100/216 ms 后自恢复"（K5b-2 同族实弹现身，引擎自愈无欠载）——owner 听感若有"开头卡一下"记忆请回报，作 K5b-2 立项素材。

| F-6 | **无 GUI 场景 F-5 日志环只在 deactivate 排空**（满 256 条后诊断丢弃；S2 之前无此题） | ✅ **已落（S2c-0，v37/D132）**：`activate` + 看门狗 200 ms tick 排空；`DrainAudioLog` 改 CAS 认领 ⇒ 多消费者安全；"无锁无分配"措辞对 CRT 收紧。证据 `docs/04` V126 §3 |
| F-7 | S2b 终审④⑤：GDI"欠报"断言撤回（改为删后计数稳定非泄漏；raw gdi_probe4-rerun.txt 入档）+ docs/04 :70→:105 行号更正 | 已办（6368bd2 后续更正 commit）；commit message 交`\n`笔误不重写历史、口头在案 |

---

## 22. S2b 外观复判 + S2c-a 验收（owner，2026-10-18）

- **owner："ui没问题，滑条在跟随了"** → **Q3 外观复判通过**（S2b 暗色三列/Segoe UI 版定案）；**S2c-a 视觉跟随通关**（硬件 CC → 屏上滑条自动跟随，RefreshAllKnobs+WM_TIMER 实弹成立）——§21 的"待 owner 复测"槽位关闭。
- 至此 MIDI↔UI **双向闭环**：推子→引擎（§21）+ 推子→滑条显示（本轮）+ 滑条→引擎（S2 对拍）三向全通。
- 仍开放：**S2c-0 出站参数链**（FL Link to controller/Last tweaked——(b) 根因）、S2c-b2（CC 号可配）、S2c-d（日志额度）、F-6（无 GUI 排空上限随批带）。

---

## 23. S2c-0 批落定（2026-10-18）：出站参数链 + `[bind]` 接线 + CC 日志 —— (b) 代码侧关闭

**基线 HEAD `c6f3b92`**；实现在 `plugin/src/plugin.cpp` + `plugin/src/gui/plugin_gui.{h,cpp}`（**`plugin/src` 之外零 diff**：engine/shared/tools/scripts/kernels、docs/10/11/12、`plugin/CMakeLists.txt` 全空）。

| 事项 | 结论 | 证据 |
|---|---|---|
| **S2c-0a 出站参数链**（了结 (b)） | ✅ UI 滑条 → `PARAM_GESTURE_BEGIN` + `PARAM_VALUE` + `PARAM_GESTURE_END`（process **与** flush 两条路径都实测）；`get_value` 与滑条/CC 同源；参数→UI 跟随已接 | `docs/04` **V126**；`artifacts/k6s2c/smoke.txt` |
| **CC 入站出站镜像** | ✅ CC 命中四旋钮 ⇒ `PARAM_VALUE`（无手势 + `DONT_RECORD`）；`request_flush` 计数实测（线程合规：音频线程只置 pending，主线程/看门狗补发） | 同上 |
| **S2c-b2 `[bind]` 接线**（了结 F-3） | ✅ `cc`/`cc-mode`/`cc-base` 与引擎 B2 同语义；新增 `knobs=` 四号可配（默认 1/11/2/4）；CC 透传不被吞（CC75 事件环可见） | `artifacts/k6s2c/smoke-bind.log` |
| **S2c-d 日志** | ✅ 去"前 16 条额度"→ 每号首条 + 1 s 变化节流；未映射落 `CC n（未映射，丢弃）` | `artifacts/k6s2c/smoke-default.log` |
| **F-6** | ✅ `activate` + 看门狗 200 ms 排空；CAS 多消费者；CRT 措辞收紧 | `docs/04` V126 §3 |
| **验收** | ✅ K 锚全绿（abi **与 S1 raw IDENTICAL**、classic **`ecd3baee…301b`**、k3b 8/8、k4a 两源、对拍四通道 memcmp 全同）；GDI/USER delta=0；参数 ID 0..4 零变化；`[bind] knobs=` 三处跟随实测 | `artifacts/k6s2c/k6s2c-reg-*.txt` |
| **构建指纹** | `ou_live_clap.clap` **166 912 B / `BD4FC19D…`**（S2b：154 112 B / `02F27C37…`） | `docs/04` V126 |

- **仍待 owner 真机**（离线仪器不可替代）：FL `Last tweaked` 抓参数 + `Link to controller` 成功一屏 —— 步骤见 `docs/07` **§11.6.4**（含日志判据表）。这是 (b) 的最终验收。
- **偏差 v36 → v37**：**D130** 出站参数链落定（(b) 定案槽；`request_flush` 线程合规说明）/ **D131** `[bind]` knobs 可配 + CC 透传 / **D132** 日志限流 + 未映射落日志 + F-6。
- **NEXT**：owner FL Link 实测 → S3 状态显示 → S4 歌词点选 → S1c-VST3。remote-controls 仍暂缓（仅 Bitwig 有确证收益）。

| F-8 | 终审⑤：V126 whole-file sha 后缀误写（…301b→…ab15）已更正（k6s2c report）；docs/04 三处 2c0269e5 为省略式（无后缀）核对无误；缺省路径等价结论=代码等价+S2c smoke default 段（未做 S2b raw 逐行 diff，口径已留）| 关（口径留档）|

---

## 24. S3 批落定（2026-10-18）：状态显示（**零协议新增**）—— §15-Q4 裁定落地

**基线 HEAD `ca65163`**（S2c-0 关单；状态板 `988bc56` 只改任务书）；实现在 `plugin/src/gui/plugin_gui.{h,cpp}` + `plugin/src/plugin.cpp`（**`plugin/src` 之外源码零 diff**；`plugin/CMakeLists.txt` 零 diff）。**F-2 申报**：`plugin_gui.cpp` 基线 **811 行** → 本批 **891 行**（S2c 关单时已 >800）；S3 不拆新文件（F-2 新源文件白名单属 **S4 开批**且需预先申报）⇒ CMakeLists 保持零 diff。

| 事项 | 结论 | 证据 |
|---|---|---|
| **状态区**（页脚上方一行） | ✅ `engine: live\|idle\|off \| lyrics: N \| CC 1/11/2/4 \| xruns: N`；360×240 不变，沿用 S2b 三列/8pt/省略号/暗色（不破 Q3） | `docs/04` **V127**；`artifacts/k6s3/win-status-{live,idle}.png` |
| **数据来源 = 插件自持（Q4）** | ✅ `shm.IsOpen()` + header 心跳 + `process_audio_blocks`/`active_notes`/`notes_on_total`/`underruns`/`lyrics_count`/`knob_cc[]`；**不做** `stats` 轮询、**不新增**连接、**不接**快照块 | `docs/07` §11.7 字段表 |
| **三态判据** | ✅ `off`=shm 未打开；`live`=心跳 2 s + 有声块 1.5 s + 演奏 2 s；`idle`=其余（含引擎被杀/空闲） | 同上（三态速查表） |
| **刷新纪律** | ✅ 复用既有 **120 ms** `WM_TIMER`；provider 只做 relaxed 原子读；状态路径**零文件 I/O / 零锁 / 零阻塞**；音频线程源码**零改动** | `artifacts/k6s3/status-noio.txt` |
| **验收** | ✅ K 锚全绿（abi **与 S1 raw 29 行零行差**、classic **data `ecd3baee…301b` MATCH**、k3b 8/8、k4a 两源、clap_check）；对拍四通道 **memcmp 4/4**；GDI/USER **delta=0**；三态 + 字段离线断言全过（`xruns` == header `underrun_count`，拔引擎 0→2） | `artifacts/k6s3/smoke.txt` / `k6s3-reg-*.txt` |
| **构建指纹** | `ou_live_clap.clap` **167 936 B / `EC919DB8…`**（S2c：166 912 B / `BD4FC19D…`） | `docs/04` V127 |
| **偏差 v37 → v38** | **D133** S3 状态区落定（零协议新增；三态判据固化）/ **D134** 状态刷新数据流（relaxed 原子读 / 自持单源 / 零 I/O） | `docs/04` V127 B5 |

- **owner 实测**：状态行专项一屏见 `docs/07` **§11.7.1**（停手 ~30 s → `idle`；演奏 → `live`；拔引擎 → `idle` 不崩；`xruns` 随卡顿增长）。
- **仍待 owner 真机**（承 §23）：FL `Last tweaked` → `Link to controller` 成功一屏（`docs/07` §11.6.4）；S3 状态行截图复判。
- **NEXT**：S4 歌词点选（表显示 + 点击发 CC 下标；复用 B2 通道）→ S1c-VST3。remote-controls 仍暂缓。

| F-9 | 终审①勘误：D134"全 relaxed"→"计数 relaxed / 心跳 acquire（OU_LIVE_LOAD）"已改档；②clap_check 退出码未记录 + stderr 包装噪声 → S4 派发叮嘱（reg.ps1 记 exit code + stderr 落盘）；③artifacts 本机留存=既有约定 | 关（F-9=①已办；②③入 S4）|

---

## 25. S4 批落定（2026-10-18）：歌词表显示 / 点选（**零协议新增**）—— K6 主链收官

**基线 HEAD `b0a7ae5`**（S3 关单 `4383f42` + 状态板）；实现在 `plugin/src/gui/plugin_gui.{h,cpp}` + **新源文件** `plugin/src/gui/plugin_gui_lyrics.cpp` + `plugin/src/plugin.cpp`；`plugin/CMakeLists.txt` **+1 行源文件项**（F-2 预先申报生效）。**`plugin/src` 之外源码零 diff**（engine/shared/tools/scripts/kernels、docs/10/11/12 全空）。

| 事项 | 结论 | 证据 |
|---|---|---|
| **歌词表 UI** | ✅ 右栏系统 `LISTBOX`（`LBS_OWNERDRAWFIXED` 自绘暗色；**零新增 GDI 对象**）；数据源 = 插件自持 `Plugin::lyrics`（`lyrics_count` + `lyrics_version` 原子；版本变化才重建）；360×240 不变，S3 状态行/页脚整行不挤坏 | `docs/04` **V128**；`artifacts/k6s4/win-lyrics-{3,48}.png` |
| **点选 ⇒ B2 通道** | ✅ 单击（含同项重按）发 `[bind]` 歌词选择 CC：`linear` = `(k+0.5)/N`、`direct` = `(k+base)/127`（与引擎 round 语义互逆）；缺省 CC20；env > `[bind]` > 20；**插件不持顺位指针** | `docs/07` §11.8 公式表 |
| **F-2 拆文件** | ✅ 新 `plugin_gui_lyrics.cpp` **278 行**（职责整体外置）；`plugin_gui.cpp` 891→980、`plugin_gui.h` 376→424；判据 = **职责边界**（行数仍 >800，增长有界） | `docs/04` V128 §7（D136） |
| **验收** | ✅ K 锚全绿（abi **29 行与 S1 零行差**、classic **data `ecd3baee…301b` MATCH**、k3b 8/8、k4a 两源、driver `b2159cc8…`/`7f375629…`、clap_check **exit=0** + stderr 落盘）；点选事件 N=3/48 两表 × linear/direct **4/4 case**、每击事件环 +1；鼠标真实路径 +1、同项重按 +1、滚动条 +0；对拍四通道 **4/4**；GDI/USER **delta=0**；状态区字段不回归 | `artifacts/k6s4/smoke.txt` / `k6s4-reg-*.txt` |
| **构建指纹** | `ou_live_clap.clap` **173 568 B / `14627D68…`**（S3：167 936 B / `EC919DB8…`） | `docs/04` V128 |
| **偏差 v38 → v39** | **D135** S4 点选落定（公式/单击/hold 共处）/ **D136** F-2 拆文件执行 | `docs/04` V128 B5 |

- **F-9② 关**：`reg.ps1` 用 `Start-Process -RedirectStandardError` 收 `clap_check` stderr 到 `k6s4-reg-clap-stderr.txt`，退出码写入 `k6s4-reg-clap.txt`（`exit code = 0`）——不再有 NativeCommandError 包装噪声。
- **顺位共处**：离线仪器证到事件环为止；引擎日志顺带观测到 `歌词选择 CC20 = 21 ⇒ 音素 #1/3「a」（下一个音符用它；顺序指针接到它之后）` 与 direct 同款行 ⇒ 与 K5 B2 判据一致（引擎行为引用 K5，不复测）。
- **owner 实测一屏**：`docs/07` **§11.8.1**（点第 3 行 → 弹音唱第 3 项；换行立即换；同项重按；长表滚动）。
- **NEXT**：**S1c-VST3**（clap-wrapper thin，双态 `.clap`+`.vst3`）→ 多 DAW 矩阵（FL + REAPER）。remote-controls 仍暂缓。

---

## 26. S4 终审收尾（2026-10-18）

- 终审③勘误已办：V128 S4-e 的 GDI/USER 数字据 raw 更正（GDI `10→10`、USER `17→15`；原写措辞不实；两计数均不增长、结论成立）——"delta=0"此后指"不增长"，非零差如实补记。
- 建议③④落跟进：**F-10**（负 cc-base 静默夹 0——文档注明 base 须 ≥0 或补日志，文档路线已办）/**F-11**（lyrics_count/version relaxed 口径与 F-9① 统一说明已落）。
- **K6 主链关单** ✅：S1/S2/S2b/S2c-0/S3/S4 六批全绿；owner §11.8.1 点选实测随时；§11.6.4 FL Link 同。NEXT=S1c-VST3。

---

## 27. S1c 批落定（2026-10-18）：clap-wrapper → **VST3 thin 尖峰**（跨 DAW 终局件）

**基线 HEAD `df60199`**（K6 主链关单 + S1c 派发板）。落点 **`plugin/CMakeLists.txt` 只新增** `OULIVE_BUILD_VST3` 块（新目标 `ou_live_vst3`）；
**`plugin/src/**`、`engine/`、`shared/`、`tools/`、`scripts/`、kernels 零 diff**；`ou_live_clap` 目标源/链接/后缀**一行未动**（K3 P6）。

| 事项 | 结论 | 证据 |
|---|---|---|
| **依赖接入（Q13/Q14）** | ✅ `free-audio/clap-wrapper` **v0.16.0**（commit `1cca996e…`）经 FetchContent tag tarball 钉 SHA256；VST3 SDK **3.8.0_build_66**（commit `9fad9770…`）；**均 MIT**（LICENSE 原文入报告）⇒ 不触发 Q13 停报；owner 签收槽位留一屏确认 | `docs/04` **V129** §1 |
| **许可口径复核** | ✅ clap-wrapper `LICENSE` = `MIT License`（2022 defiantnerd）；VST3 SDK `LICENSE.txt` = `MIT License`（2025 Steinberg）——**无 GPL3/签协议要求** | 同上（可复核本地 `_deps`/`third_party` 原文） |
| **thin 形态（Q15）** | ✅ `.vst3` 运行时按自身 stem 找同名 `.clap`；产物 `ou_live_clap.vst3/Contents/x86_64-win/ou_live_clap.vst3`（441 856 B）；与 `ou_live_clap.clap` **成对同名**（不改 `.clap` 名，显示名仍 = OpenUtauLive Singer） | V129 §2；`docs/07` §12 |
| **TUID/参数 ID（Q16/U-10）** | ✅ TUID 钉死 **`C9E9C573A293D543AC3C4295AB2F7D5B`**（编译期，实测工厂 cid 逐字符相等）；VST3 ParamID = CLAP id ⇒ **0..4 直通**（Tension/Breathiness/Voicing/Gender/Lyric）；wrapper 另加 2 096 个 MIDI 参数（`0xB00000+`） | V129 §3 |
| **IPlugView 桥（U-13）** | ✅ `createView("editor")` 非空；`attached(真实 HWND)` → CLAP `gui.set_parent`；实测 view 384×261 | V129 §4 |
| **S1V 七条** | ✅ (a) 离线到 bundle/装载 API/IPlugView，REAPER 真机 = owner 一屏；(b) **K 锚全绿**（abi 25/25、classic `ecd3baee…301b`、k3b 8/8、k4a 两源、convert、aeq/areset/driver、cross-lang）；(c) bundle 树 + 导出三件 + 工厂断言；(d) 80 轮装卸 handle/GDI/USER **delta=0**；(e)(f) 移走 `.clap` ⇒ 工厂 null、宿主不崩、扫描 trace 14 行（**"明确错误一行"= 上游 F-12 缺口，待 owner 裁定**）；(g) clap_check **exit=0** | V129 §5；`artifacts/k6s1c/` |
| **零 diff 断言** | ✅ wrapper 块加入时 `.clap` 磁盘未重建 = **`14627D68…EB70`**（与 S4 相同）；后续强制 clean 重建 sha 漂移属 **D113 MSVC PE 非确定性**（大小恒 173 568 B；K 锚全绿） | V129 §6 |
| **偏差 v39 → v40** | **D137** VST3 thin 发行态尖峰落定 / **D138** TUID + 参数 ID 钉死归档；**F-12** 上游缺"未找到"显式日志 / **F-13** 上游 log.h level-1 宏缺陷 + 总线 stderr 噪声 | V129 §7 |

- **集成关键点（技术复核，不升范围）**：wrapper v0.16.0 需要 CLAP **1.2.6** 的 draft 头；**未升级插件侧 CLAP（仍 1.2.2）**，只给 wrapper 三个目标加 1.2.6 头侧车 ⇒ 插件产物零变化（K3 P6）。
- **网络事实**：本机 `github.com` git clone 被阻断，`codeload.github.com` 可达 ⇒ FetchContent 用 **tag tarball + SHA256**（同一 tag，可复现）。依赖未入库（`plugin/build/{_deps,third_party}`，gitignored）。
- **owner 真机步骤**：`docs/07` **§12.3（REAPER 双态四查）/ §12.4（存工程重开）/ §12.5（Ableton VST3）**；失效演练 §12.6。
- **NEXT**：owner REAPER/Ableton 实测一屏 → 多 DAW 矩阵（FL + REAPER + Ableton）→ thick 自包含评估（Q15，独立批）。

---

## 28. S1c 终裁定案（2026-10-18）

- **终审 ✅（S1c 关单）——K6 机器侧全线绿**：七批 S1/S2/S2b/S2c-0/S3/S4/S1c 全部入库+终审毕（V123–V129 各就位）。
- 终审四条文档订正已落档（①指纹表述收紧 ②warm 基线 190 ③装卸逐轮改指向源码 ④F-13 补登 FetchContent_Populate 弃用警告）。
- **K6 正式闭环只差 owner 真机四查 + 整跑终裁**：① REAPER 双态四查 ② Ableton/Studio One VST3 装 ③ 点选+FL Link ④ 失效演练——步骤 §12.3/§12.5/§11.8.1/§11.6.4。
- 留答：F-12（上游缺口两路线：上游 PR / 独立补行批——测完终裁一起答）；Q15 thick 自包含... 评估留独立批。

---

## 29. owner 缺陷报告 + 新需求（2026-10-19）

| # | 内容 | 处置 |
|---|---|---|
| (1) | **缺陷：LISTBOX 点选后单字发音与之前不一致，音头有被裁剪感** | **诊断轮先行**（仪器复现+代码定位，引擎行为=音路域，禁猜派发）|
| (2) | **新需求：多种选词模式选择。模式待定；先做 listbox + 最初版直接录入词表（顺位）** | 模式注册表设计：mode=sequence（初版顺位，缺省）/mode=select（点选/CC 驱动）；表文件 [bind]/[meta] 配置；mode 字段开放扩展 |

**初判（发布方假设，待诊断证实/证伪）**：顺位模式从不"音符中途换词"，点选则可能在按住的音符中途改选 → 引擎对发声中 voice 重取词（或 legato/morph 窗吞掉新音素起始段）——此路径 S4 之前从未被真实音路走到。

---

## 30. S5 诊断轮裁定 + S6 派发（2026-10-19）

**诊断定案**：(i) mid-note 瞬移**证伪**；(iii) morph 80ms 窗=音头机制（顺位/点选同词同序逐位相同——**非点选回归**）；(iv) **hold 同词重复=真行为差异**（点选后每音都唱同词≠初版"顺位继续"）；(v) 预卷证伪；(vi) CC 日志渲染线程推落点 512 样本=次要缺陷（S6 修）。

**发布方裁定（owner 有否决槽）**：
- **D-S5-1**：`word-mode = sequence | select`，**缺省 sequence**（=初版直接录词语义）；select（hold 粘滞）=显式选择。
- **D-S5-2（R9 修正）**：sequence 模式下**一切选择源（CC/点选/键）生效一次**——下一音符用选中项、之后顺位指针=选中+1 继续（照 K5-B2 公文"顺位=下标+1"兑现；CC 常驻粘滞需求→owner 在表里显式 `word-mode=select`）。**点选的 once 语义由此而来——listbox 不再需要"每音一击"。**
- 修法采纳：**E**（=上述 word-mode+once；零音路改动）+ A（select-onset=fresh 强制断奏）**暂缓 opt-in**、C（音头保护窗）暂缓 opt-in；B 不采纳。
- (vi) 修：引擎 CC 选择日志移出渲染线程（限流/后台化），k6s5 T 场景复跑验"落点不再被推 512 样本"。
- **V130 归 S6 补**（S5 诊断+仪器全轮数字）；V131=S6。

**S6 批 = word-mode 注册表 + once 语义 + (vi) 日志修复 + V130/V131**（引擎 TableLoader/EngineHost + 插件 [bind] 容忍未名段 + parity 加 word-mode 例 + K 锚全套 + k6s5:H 复跑证 once）。

| F-12 | 终审落地五条：①D139 语义精化（once 化含 legacy 多音 CC 路径——owner 已裁定明示）②双端 word-mode 证据指向（k5b1b-s6-wordmode-*.log + instrument）③T-quiet 取词行限流来源补注 ④V130（基线 1636f29）/V131（基线 9ba3fa3 对齐）注明 ⑤构造期直接 stderr 的理由（队列未起/失败保真）+ 丢弃无计数（计器属仪器项暂缓）落 D140 | 关（全部文档级）|

---

## 31. owner 二次报告（2026-10-19）：缓冲区依赖实锤

- **owner："音头问题没有解决，2048smp 可听见音头辅音发声，4096 就不行了"**——症状随宿主块尺寸缩放（2048≈46ms 保留 / 4096≈93ms 辅音消失）。
- **发布方指向**：新 voice 落点夹到提交前沿（EngineHost.cs:1902，K5b-2 同族）；提交前瞻随宿主块尺寸走（4096 块 @44.1k ≈108ms——与 owner 日志"提交前瞻=108ms"行吻合）⇒ 夹取把**音素内部时间轴**也前移 = 辅音起始段整段跳过。S5-(iii) 的 morph 80ms 窗是另一层、非本症状主因。
- **S7 诊断轮**：仪器扫块尺寸（512/1024/2048/4096）复现实测"被吃时长 vs 块"曲线 + 定位夹取时音素时间轴处理（偏移保持 vs 重置）；修法：α=夹取后音素轴归零（延迟起音保全辅音）+ β=前瞻与宿主块解耦/上限；主人裁。

---

## 32. S7 诊断裁定 + S8 派发（2026-10-19）

**机制定案**：辅音消失 ≠ 轴偏移（α no-op——NoteRenderer 恒帧 0 起播）；真凶 = **首块提交丢失段（竞态带 [commitAhead−block, commitAhead]**：V85 助推先渲 30/50ms → CommitStep 快照越过写 0）。4096=吃 42.9-92.9ms、2048=16.4ms——与 owner 症状精确吻合。离线锚（block 512）结构性盲区。

**发布方裁定（owner 听感终审兜底）**：
- **采 γ（首落前沿钳制）= S8**：CreateVertex 起 sample 算出后写 `_pendingVoiceStart`→`FinalFrontier` 取 min→CommitStep 钳 count ——丢失段消失、延迟与音频内容不变；仅动 CreateVoice/FinalFrontier/CommitStep 三函数。
- **β2（512 子块消费）** 暂缓（第二优先；需 K5b-2 10 连跑证欠载——γ 后如 xruns 抬头再开）。
- **块扫锚入 reg**：γ 前 record-only → γ 后硬门（`LossLength==0`、`corr@0>0.999`、delay 在带内）——D142。
- **V132 归 S8 补**（S7 诊断全轮）+ V133=S8。

**S8 = γ 修复 + 块扫硬锚 + 全锚复跑（K3b 8/8 不变预期——γ 只恢复被吞段不改 morph 时序）+ V132/V133 + 部署刷新 → owner 听感终审**。
