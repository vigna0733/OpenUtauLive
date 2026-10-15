# K3b-实时连音（引擎实时 crossover morph）

状态：**已发布**（**排程：在 K4 阶段 B（默认切换微轮）入库之后立即派发**——避免与切默认微轮在 NoteRenderer 上并发写）
依据：K3 §12 裁K3 P5（实时连音自 K3 剥离）；K2 §18 记录；**所有者 2026-10-15 L10/FL 现场反馈"没衔接感，像采样器依次播放歌词声"确认为 K3b 的触发事件**；K1c §16 影响面清单继续强制。

---

## 1. 目标与非目标

**目标**：真引擎（`OuLive.Engine` 实时路径）音符边界接入 K2 的特征域 morph——上一 voice 的尾帧特征 + 下一音符的首部在 morph 窗（oto `overlap` 等）内融合，使实时演奏获得连续演唱感（"歌词之间不再蹦"）。

**增量式设计（与 K2 离线的唯一区别）**：K2 离线 `Transition.BuildChain` 拿"整条音符链"；实时只有"上一个 voice 已唱过的尾巴"。新增**增量 Builder**：

```
K3b 新增：Transition.BeginNote(prevTailFrames, prevOto, nextSpec)
  —— 与离线 BuildChain 的 morph 数学**共用同一组函数**；
  —— 尖峰侧先建增量版并验证 == 离线版逐位（V85 军令的尖峰先行）。
```

**非目标**：
- ❌ 促音（っ）/特殊连接器语义；❌ 四参数（K4a）；❌ 支持跨 keyswitch/复位区的连音（复位 = 乐句边界，断奏）；❌ 与偷声配对外加任何"复活"逻辑。

## 2. 白名单

| 路径 | 操作 |
|---|---|
| `engine/OuLive.Synth/Transition.cs`（增量 Builder 新增，共用 morph 数学） | ✅ |
| `engine/OuLive.Engine/EngineHost.cs`（prev-tail 帧缓存 + voice 接续标记 + 边界调度） | ✅ |
| `engine/OuLive.Render/`（渲染钩子传递接续信息；NoteRenderer new 分支 internal 接受 tail 参数；classic 分支逐行不动） | ✅ |
| `tools/OuLive.SynthSpike/`（增量/离线等价锚 + 复现仪器） | ✅ |
| `docs/04`（V109 追加）、`docs/07`（文档更新） | ✅ |
| `shared/`、`plugin/`、`docs/10/11`、kernels | ✗ |

## 3. 核心机制（三条预先定死的规则）

1. **触发资格**（防误伤）：连音只发生在"*同一歌词路径上的顺序音符*" ≤ A4 距离内（可配，默认 ≤ 12 半音）；prev voice 在 note_on 时**仍处于发声或释放前段**且其尾帧特征可取。keyswitch 命中、panic、locate、偷声（voice 被偷） ⇒ **退化为断奏**；
2. **causal 不破坏实时契约**：morph 只消费**过去**的帧（prev 尾帧缓存 ≈ overlap 窗长，默认 80 ms ≈ 8 帧，常量登记）；不阻塞渲染/提交；不加锁（沿用快照迭代语义）；
3. **classic 零变化**：classic 分支完全不动（P6 规则沿用），实时连音只存在于 new 态。

## 4. 验收标准

| # | 断言 | 门 |
|---|---|---|
| B1 | 增量 == 离线**逐位**（SynthSpike：同一两音符链，`BuildChain` 与 `BeginNote` 增量链渲染逐位相等） | sha 全等 ❌即停 |
| B2 | 单音符锚不变：无接续资格的按键行为与 K3 new 态**逐位相等** | sha 全等 |
| B3 | morph 窗相对门（K2 裁K2-3 口径）：实时链路 morph 段谱步进 ≤ 断奏同位置 ×0.5 | 双音源（合成/真实） |
| B4 | 实时契约：全块长 0 欠载；触发/盗声/CC123/locate 混合场景无爆音、无事件粘连（报告给"边界场景矩阵"） | 全绿 |
| B5 | 偏差表 v19 只加；V109 | — |
| B6 | **所有者听感终裁**（k3b-ab 素材：实时断奏 vs 实时连音，2/4 音符两音源） | "衔接感出现" |

## 5. 风险登记（预先声明）

| ID | 风险 | 缓解 |
|---|---|---|
| K3b-R1 | prev 尾帧缓存放大内存 | 重排：只缓存 overlap 窗长的**特征帧**（每 voice ≤ 8 帧 ≈ KB 级） |
| K3b-R2 | 偷声/快速触发与 morph 竞争 | 资格硬条件不满足即退化为断奏（退化路径 = 现行行为，绝对安全） |
| K3b-R3 | 相干叠加的影响面 | 延长 K1c §16 清单执行（morph 窗时变 ap 的量测检测，K2 裁K2-5 的教训直接引用） |
| K3b-R4 | 引擎层新状态被 classic 分支读到 | 状态载体独立（`SynthHostState`，classic 完全不可见） |
