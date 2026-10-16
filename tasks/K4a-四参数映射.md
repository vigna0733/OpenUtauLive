# K4a-四参数映射（new 态四旋钮回归）

状态：**技术关已过（commit `0002295`）——N6 听感终裁待所有者**（四组 AB 素材 `artifacts/k4a-ab-*.wav`）
依据：D74 裁定（2026-10-16）；`docs/07` §四（M3 参数表）；K1c §16 影响面清单（Formant shift 属"时变 sp"的凸变换场景）；K1c/K3bp 三轮"仪器先行"模板。

---

## 1. 目标与非目标

**目标**：在 new 合成态恢复**四个音色旋钮**（tension / breathiness / voicing / gender），语义与 classic 的听感方向对齐（docs/06 §4 的方向表为基准：tension↑更亮、breathiness↑更噪声、voicing↓清音化、gender↑更暗/共振峰下移），**在特征域实现**：

| 参数 | 映射语义（初案，方向必须可量测） |
|---|---|
| `tension` | sp **亮度增益**：窗内（含 harmonic）按频谱位置从"低频 1×"起、向高频段做 0→1.5× 的单调上抬（tension 0.5=1.0 不动） |
| `breathiness` | **ap 加法**：ap_target = clamped(ap + w·b)，w ≤ 0.25（对清音谷方向上） |
| `voicing` | **谐波/噪声比缩放**：谐波路功率 × kv（默认 1.0；voicing↓ ⇒ kv↓ → 清音化），噪声路按 (1−kv·δ) 对称反转 |
| `gender` | **sp 频轴重采样**（共振峰移动）：缩放因子 s∈[0.85,1.15]，1.15=更"小/亮"，0.85=更"大/暗"（ptembre 语义按所有者 final-cut 时校准） |

**实现位置 = 特征域 Shaper（Push 前）**：`engine/OuLive.Synth/FeatureShaper.cs` 新类，签名 `Shape(PFrame[] frames, LiveParams live)`——按帧读 live 四参数逐帧变换。**核与 Dsp 禁碰**（Shaper 是"把配方调好再做菜"，不是"改菜谱架构"）。

**硬锚**：**四参数全中性（0.5/0.5/0.5/1.0）时 FeatureShaper 必须是数学恒等** ⇒ 锚 `b2159cc8…`/`17e20a08…`/classic=`ecd3baee…` **逐位不变**——例证"新态默认声音 = K4 已交付声音"不变（否则就是又引入一次"换默认值"的隐性回归，与 K1c D46/D50 教训同一级一票否决）。

**非目标**：不做四参数的"worldline 精确拟真"（听感方向对齐即可，方向量测 = docs/06 §4 表）；不做 classic；不做 K3b-II（衔接感深化）；不改 protocol/plugin。

## 2. 白名单

| 路径 | 操作 |
|---|---|
| `engine/OuLive.Synth/FeatureShaper.cs`（新） | ✅ |
| `engine/OuLive.Engine/EngineHost.cs`（已有 LiveParams → new 渲染路径接线） | ✅ |
| `engine/OuLive.Render/`（new 分支内 Frame 生成管线里挂 Shaper 调用；classic 行零 diff） | ✅ |
| `tools/OuLive.SynthSpike/`（四参数 sweep 仪器的 CLI：`--params "tension=…,…"`（已有）；增量ihilation 逐级变 X 方向验证） | ✅ |
| `docs/04` V110？ → 编号顺延 **V112 已用，V114 追加**、`docs/07`（§四标注更新） | ✅ |
| `Modulator.cs`/`Transition.cs`/两核/`Dsp.cs`、`shared/`、`plugin/`、docs/10/11 | ✗ |

## 3. 验收标准

| # | 断言 | 门 |
|---|---|---|
| N1 | **中性恒等**：全中性时四文件（单/双音、classic/new 离线、mod on/off 等 K3 全锚）**逐位不变**（锚集含 doc/07 sha） | sha 全等 ❌即停 |
| N2 | **方向量测**（单参数 sweep，tone=固定，真实音源；每参数 0/0.75/1.0 与 neutral 对照四点）：每方向与 docs/06 §4 表一致 | RMS/ZCR/f0偏差/重心 等四条曲线各方向 |
| N3 | **逐帧投影一致性**（实时 vs 离线）：`OULIVE_PARAMS="tension=0.95"` 时 engine 离线渲染 vs spike 同参渲染 sha 相等 | 一致 |
| N4 | **classic 分支零 diff + classic 四旋钮行为不变**（原 docs/06 V58 参数路径原样） | git diff 空 + 抽验 |
| N5 | **回归四连** + K0–K2/K3b 现有锚集 | 全绿 |
| N6 | **所有者听感验收**（K4a-ab 素材：四参数各一对比 neutral） | 方向"应当可以听出"的方向正确性 |

## 4. 派发提示词（直接粘贴给编码 agent）

```
你在 D:\OpenUTAULive 仓库工作（Windows，.NET 10）。任务书：tasks\K4a-四参数映射.md（先完整读）。
基线 HEAD = 所 K3b/K4 全部入库后的最新 commit。
纪律 docs\11（硬纪律+三轮教训模板）；K1c §16 影响面清单继续强制执行：gender 的 sp 频轴重采样
每次发生时都会改变窗内"ap/(1−ap) 凸性期望"哦！—— 对所有"均值型量测"的 Jensen/相干影响
照 K1c §16 清单沿用检查（在报告 §" 影响面"专章登记）。

三条军规（K4a 特供）：
① 中性恒等（N1）：四参数 neutral 时 FeatureShaper 必须数学恒等 ⇒ 全锚逐位不变（❌即停、
   不许"调小差异"硬塞——那 属于隐性改默认声音）；
② 特征域约束：不动 kernel/Dsp/Modulator/Transition；核只在 PFrame 入口（Push 前）被 Shaper 影响；
③ classic 全零 diff + classic 音色行为原样（classic 的四参数走 V58 worldline 路线原样）。

实现顺序（照 K3b 三阶段风格，各自独立自证）：
阶段一：FeatureShaper 在 spike 侧（--params sweep 式仪器）——中性恒等 + N2 方向量测 + N3 一致性
  数字全绿 → 依序推进
阶段二：engine/OuLive.Engine/EngineHost 接线（LiveParams→Shaper 逐帧读；引擎离线渲染 N3/全锚）；
阶段三：全锚回归 R5 + K4a-ab 素材 + docs（§四更新）。
判据异议 → 停下（宁停勿猜）。交付照惯例：构建指纹 + N1–N6 数字/命令 + docs 增册 + git status（相对 HEAD）。
```

## 5. Review checklist（给终审用）

1. N1 中性恒等必须**逐位**（sha 对照表）；
2. FeatureShaper 不读核内部状态（只吃 PFrame/LiveParams；减联社）；
3. LiveParams 到 Shaper 的接线与 LiveParams 的三源管线**不重置缺省** (0.5/0.5/0.5/1.0)；
4. classic 分支 diff 空（审计 fail-safe 方法照 K3 P6（classic 行不动，仅新增））；
5. 影响面清单专章（Jensen/相干对 sp 重采样的 registering）；
6. 偏差表 v24→v25（只加）。docs/07 §四更新到位。

---

## 10. 裁K4a-1（2026-10-16，终审后）

1. **N2/breathiness 判为未通过**（终审 R-①/③）：实测 br=0.75 时工程 ap 应≈0.14 而输出分析 ap=0.017（无响应）；br=1.0 时工程 ap 应为 clamp 0.27，结果整音 f0=0 / ap=1.0（全清音化，超过 w≤0.25 的设计）。N2 表的 breathiness 行"✅"作废； tension 行保留 ✅ 但注明"效应量小（0.4% 重心），听感可闻性交 N6"。
2. **机理排查范围（修复轮第一步）**：先在 **PFrame 特征层 dump**（不用输出分析）逐 br 档直接读"Shaper 实际写进帧的 ap"——分清是 (a) shaper 公式 bug（如符号/钳位/次序错位、与 gender 重采样的次序交互）还是 (b) shaper 正确但**输出分析的 ap 估计**在这种混合能量下读不出来（若是 (b)，就改用"特征层 ap"作为 N2 的合法口径，R-31/D105 的教训可援引）。
3. **修复后必跑**：N1 全锚（9 组）逐位；N2 四方向重测（br 细化 0/0.25/0.5/0.75/1.0）；br=1.0 的"整音清音化"若确认实现如此 ⇒ 走"方向对齐、钳位语义与 classic tail 一致"的裁定（尾行为不超过 voicing=0 的效果面），否则修掉。
4. **D107 登记**：终审 R②⚠（NoteRenderer 的 `Live?.X ?? spec.X` 回退链——Live 非空时覆盖显式 NoteSpec 值）：new 态显式曲线语义优先级声明为 **Live 优先**（文档化，不改行为），防后续引用二义。
5. **K3b 状态矛盾裁定**：tasks/K3b §10 的"B6 未过/不关闭"被**裁K3b-3（梯子→所有者选型 T12-160）取代**，K3b 状态 = **已关闭**（v23/v24/v25 后续记录一致）；为此改写 K3b §10 加"取代声明行"。README 同步（发布方已修）。
6. **tasks/K4a 与 README 状态行**由发布方同步为"**K4a 收口中（breathiness 补证轮）**"。
