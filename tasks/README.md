# tasks/ —— 新引擎任务发布板

> 框架见 `docs/10-新合成核设计.md`；协作与验收纪律见 `docs/11-新引擎协作流程.md`。
> 任务书由发布方编写并维护状态；编码 agent 按"派发提示词"实现；review agent 按"Review checklist"审查。

## 状态板

| 门 | 任务书 | 状态 | 前置 |
|---|---|---|---|
| K0 | [`K0-合成核尖峰对比.md`](K0-合成核尖峰对比.md) | ✅ **已通过（关闭）**：harmonic 主线定型（A5 0.45–0.79 dB、p50 −0.03/−1.75 dB、RTF 0.06、构造三性质逐位成立）；pulse 为对照核（C1/C2 挂账 D28/D29）；基线 commit 见 git log | — |
| K1 | [`K1-延音活气.md`](K1-延音活气.md) | ✅ **已通过（关闭）**：裁6 定默认深度=4（所有者听感首闻档），d8 保有用户档；B11“无区别”→ B12 爬梯 → K1c 连续噪声流 → 裁6 三段闭环；听感例外（B3-worst @d4 1.423×）登记 §16；入库 commit `805cbd4` | K0 |
| K1c | [`K1c-噪声路连续化.md`](K1c-噪声路连续化.md) | ✅ **已通过（关闭）**：连续噪声流（首个核改动）落地、C1 全绿、三次仪器拟设考古 D49–D54 教训完整（闭式模型 d8 残差 0.19/0.27 ≤0.5 封刀）；终审 5 项文档修复归档 §12；随 K1 裁6 闭环 | K1 挂起 |
| K2 | [`K2-连音过渡.md`](K2-连音过渡.md) | ✅ **已通过（关闭）**：Transition.cs（feature 域 morph + oto 三字段首用——overlap/consonant/cutoff）全部落地；L1–L9 全过（L9 所有者："legato 更融合"）；补证轮（D65/D66 + 副本重建逐位 dll）全绿；deviation v17；commit `d893eb9`（K2 基线） | K1c |
| K3 | [`K3-流式集成.md`](K3-流式集成.md) | ✅ **已通过（关闭）**（commit `955e238`）；记录层补丁 F1–F3 落地；L10 所有者"new 自然得多"= K4 切默认主证据 | K2 |
| K3b | [`K3b-实时连音.md`](K3b-实时连音.md) | ✅ **已通过（关闭）**：T12-160 定案（commit `8bb336e`）+ K3bp-2 修复" A#5→G#5 衔接爆音"（commit `afe94a3`，D100 清音帧守卫）；fl-deploy 已刷至修复版 | K4 |
| K4a | [`K4a-四参数映射.md`](K4a-四参数映射.md) | 🔄 **N6 收口中**：三旋钮（气声/浊音/性别）可听 ✅；**tension 不可闻** → 增益重校准轮（1.5×→3.0×全幅，中性恒等锚不动）后 fresh AB 一对（`k4a-ab-tension3x-*`）供你重听一次 | K3b |
| K5 | [`K5-歌词与音素接口.md`](K5-歌词与音素接口.md) | ✅ **已通过（关闭）**——六 commit：B1 `7be8cd0` / B1b `580ebec` / B2 `88b2cfc` / B3 `ce8186b` / B4 `3f0c2ad` / B4b `0b22fb7` + 落板 `be8096e`。歌词表新格式+端到端冷载入+CC71 下标选择器+Note 选择器（select-and-sing/冲突校验）+编辑套件三件套；B4b 打回-修正-复审闭环留档（D121教训：验收声明必须可指 raw）。部署=fl-deploy 刷新版。遗留池：K3b-2 / K5b-1 热载入 / K5b-2 边缘竞态 / 可选 soak | K4a |
| K6 | [`K6-插件UI.md`](K6-插件UI.md) | ✅ **S1c-VST3 落定（V129）：clap-wrapper v0.16.0 / thin 尖峰全绿**——`.clap` 零产物变化（K 锚全绿）+ 新 `.vst3` bundle（TUID/0..4 参数钉死、IPlugView 桥、装卸 delta=0、缺 `.clap` 不崩）；MIT 复核已入档 → **owner REAPER/Ableton 真机一屏**（`docs/07` §12） | K5 |

| K4 | [`K4-默认切换与真机验证.md`](K4-默认切换与真机验证.md) | ✅ **已通过（关闭）**：R11 三门 ✓ → 阶段 B 微轮：缺省=new（未设即 new）；回退=`OULIVE_SYNTHK=classic`（逐位锚）；未知值防呆；R1-c/R2-new/①②③ 矩阵全绿；**双态部署包已刷至 K4 版本，等你复制进 CLAP 目录生效**；commit `bc63f4e` | K3 |
## 派发流程（一句话版）

1. 把对应任务书的 **§派发提示词** 原样粘贴给编码 agent（含仓库根路径）；
2. 编码 agent 交付后，把 **§Review checklist** 原样粘贴给 review agent，附上 `git status`/diff 与报告路径；
3. review 通过 → 发布方跑 §5 回归清单复核 → 所有者跑 §4 验收命令；
4. 结论回写本状态板与任务书状态字段。
