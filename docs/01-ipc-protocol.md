# OuLive IPC 协议 v1（接口契约）

> 权威定义在同名 C 头文件 [`shared/include/ou_live_protocol.h`](../shared/include/ou_live_protocol.h)；
> C# 侧镜像在 [`shared/OuLive.Protocol`](../shared/OuLive.Protocol)，含**布局断言**，两侧不一致会直接编译/启动失败。
> 本文件是人与代码的共同契约，改协议必须同时改这三处（+ 版本号）。

---

## 1. 拓扑与版本策略

| 项 | 值 |
|---|---|
| 角色 | 插件（DAW 进程）= 控制面 **client**；引擎进程 = **server**（由插件 `spawn`） |
| 控制通道 | TCP `127.0.0.1:<port>`，换行分隔 JSON（UTF-8），握手携带随机 token |
| 数据通道 | 一块命名共享内存 |
| 当前 ABI | `OU_LIVE_ABI_VERSION = 1` |
| 兼容策略 | **只增不改**：新增事件类型/字段/控制消息；语义变更必须升 `abi_version` 并在 `hello` 阶段拒绝 |

**为什么控制面用 TCP 而不是管道**：跨平台一致、可抓包调试、与上游 DawIntegration 的做法一致（可复用其 discovery/握手经验）。**为什么音频不走 TCP**：TCP 无法满足样本级同步与低抖动。

**实例与命名**：每个插件实例一个 `instance_id`（GUID）。共享内存名 `OpenUtauLive.<instance_id>`（Windows 加 `Local\` 前缀）；端口由引擎绑定后经 stdout 首行 `{"port":N,"token":"..."}` 回报给插件。**多实例互不干扰**。

---

## 2. 共享内存布局

```
offset 0                       header (128 B, 8 字节对齐)
offset 128                     event ring  = event_capacity * 24 B
offset 128 + event_bytes       params block = 2 * 264 B (双缓冲 + 序号)
...                            padding 到 64 B 对齐
audio_offset                   audio ring = ring_frames * channels * 4 B
```

### 2.1 `ou_live_header_t`（128 字节）

| 偏移 | 类型 | 字段 | 写者 | 读法 |
|---|---|---|---|---|
| 0 | `uint32` | `magic` (`0x314C554F` = "OUL1") | 创建者 | 一次性校验 |
| 4 | `uint16` | `abi_version` | 创建者 | 一次性校验 |
| 6 | `uint16` | `header_size` (128) | 创建者 | 一次性校验 |
| 8 | `uint32` | `sample_rate` | 创建者 | 一次性 |
| 12 | `uint32` | `channels` (2) | 创建者 | 一次性 |
| 16 | `uint32` | `ring_frames`（2 的幂） | 创建者 | 索引掩码 |
| 20 | `uint32` | `event_capacity`（2 的幂） | 创建者 | 索引掩码 |
| 24 | `uint32` | `param_count` | 创建者 | ≤ 64 |
| 28 | `uint32` | `flags` | 双方 | 位标志 |
| 32 | `int64` | `audio_write_head` | **引擎** | 引擎 release 写；插件 acquire 读。= 已可见的绝对采样位置 + 1 |
| 40 | `int64` | `audio_read_head` | 插件 | 插件已消费位置（诊断用，引擎不依赖它） |
| 48 | `int64` | `audio_playhead` | 插件 | 当前 block 起始绝对位置；引擎据此决定渲染多远 |
| 56 | `int64` | `engine_heartbeat_ms` | 引擎 | 单调时钟毫秒；插件超时判定 |
| 64 | `int64` | `engine_pid` | 引擎 | 诊断/杀进程 |
| 72 | `int64` | `underrun_count` | 插件 | 数据未就绪被迫静音的次数 |
| 80 | `int64` | `overrun_count` | 引擎 | 事件环溢出次数 |
| 88 | `int64` | `render_ahead_frames` | 引擎 | 承诺领先 `playhead` 的采样数（决定 PDC） |
| 96 | `int64` | `event_write_head` | 插件 | SPSC 生产索引 |
| 104 | `int64` | `event_read_head` | 引擎 | SPSC 消费索引 |
| 112 | `int64[2]` | `reserved` | — | 预留 |

**绝对采样位置**：以 DAW 工程时间轴 origin 为 0 的全局采样序号（`int64`，永不回绕）。跳转/循环只是位置突变，环按 `pos & (ring_frames-1)` 自然覆盖旧数据。

### 2.2 音频环（引擎 → 插件）

- 立体声交织 `float32`，`channels = 2`。
- 引擎写：填 `[pos, pos+n)` 的样本 → `Volatile.Write(ref audio_write_head, pos+n)`。
- 插件读：`Volatile.Read(write_head)`；若 `write_head >= blockEnd` 则读环内对应位置；否则整块输出静音并 `underrun_count++`。
- **不变量**：引擎必须保证 `write_head - playhead >= render_ahead_frames` 才提交（否则先补渲）。
- 覆盖保护：引擎写入前检查 `pos - ring_frames >= audio_read_head` → 若成立说明插件落后一整环，记 `overrun` 并跳过（不做阻塞）。

### 2.3 事件环（插件 → 引擎）

| 偏移 | 类型 | 字段 | 说明 |
|---|---|---|---|
| 0 | `int32` | `type` | 见 §2.5 枚举 |
| 4 | `int32` | `a` | 主参数：note=音符号；cc=CC 号；param=参数索引 |
| 8 | `int32` | `b` | 次参数：note_off=释放速度；cc=通道 |
| 12 | `float` | `value` | note_on=力度(0–1)；cc=归一化值(0–1) |
| 16 | `int64` | `sample_time` | 事件在工程时间轴上的**采样位置**（样本精确） |

`24` 字节，**无 padding 依赖**（`static_assert(sizeof == 24)`）。

- 生产：插件写入记录 → `Volatile.Write(ref event_write_head, w+1)`。
- 消费：引擎读 `event_write_head` → 处理到 `w` → `Volatile.Write(ref event_read_head, w)`。
- 满判定：`event_write_head - event_read_head >= event_capacity` → 插件丢事件并 `overrun_count++`（**永不阻塞**）。

### 2.4 参数快照（插件 → 引擎，双缓冲）

```c
typedef struct { uint32_t seq; uint32_t count; float values[64]; } ou_live_params_t; // 264 B
```
插件每次改动参数：写入**非当前**的槽 → `Volatile.Write(ref slot.seq, seq+1)`。引擎读两侧 `seq`，取较新的一致快照。用于"非样本精确参数"（例如 UI 拖动），样本精确自动化**必须**走事件环的 `param` 事件。

### 2.5 事件类型

| 值 | 名称 | a | b | value | 引擎行为 |
|---|---|---|---|---|---|
| 0 | `none` | — | — | — | 忽略 |
| 1 | `note_on` | MIDI 音高 | 通道 | 力度 | 选音素 + 起音，从 `sample_time` 起渲染 |
| 2 | `note_off` | MIDI 音高 | 通道 | 释放速度 | 转入释音/尾音 |
| 3 | `cc` | CC 号 | 通道 | 归一化值 | 查映射矩阵 → 目标参数曲线 |
| 4 | `param` | 参数索引 | — | 归一化值 | 直接写参数曲线（自动化） |
| 5 | `pitch_bend` | 通道 | — | 归一化(-1..1) | 写 f0 曲线 |
| 6 | `transport_start` | — | — | — | 复位内部播放状态（**不清音源缓存**） |
| 7 | `transport_stop` | — | — | — | 停止调度，保留已渲染尾巴可继续读 |
| 8 | `locate` | — | — | — | 位置跳转；丢弃 `sample_time` 之前的未消费事件 |
| 9 | `tempo` | 微 BPM | — | BPM | 仅用于 UI/换算，不重映射工程 |
| 10 | `panic` | — | — | — | 立即全静音并清音符状态机 |

---

## 3. 控制通道（TCP + JSON 行）

每行一个 JSON 对象：`{"id":<可选>,"type":"<消息>", ...}`。请求带 `id`，响应回同一 `id`；通知无 `id`。

| 方向 | 消息 | 载荷要点 | 说明 |
|---|---|---|---|
| P→E | `hello` | `token`, `abi`, `sampleRate`, `channels`, `ringFrames`, `eventCapacity`, `pluginVersion` | 握手；`shmName` 由引擎按 `instance_id` 计算并回报 |
| E→P | `ready` | `shmName`, `renderAheadFrames`, `engineVersion`, `latencySamples` | 握手成功；插件据此打开共享内存并设 PDC |
| P→E | `loadVoicebank` | `path` | 加载音源目录；引擎回 `voicebankLoaded{name,phonemes,prewarmMs,bytes}` |
| P→E | `unloadVoicebank` | — | 释放分析缓存 |
| P→E | `setLyrics` | `lines:[[音节,…],…]`, `keySwitchLow`, `keySwitchHigh` | 歌词表（Alter/Ego 风格顺序消耗 + key switch 复位） |
| P→E | `setMapping` | `map:[{cc, target, curve}]` | CC → 目标参数映射 |
| P→E | `renderRange` | `startSample`, `endSample`, `format` | **离线渲染**（freeze/导出）：异步推进，进度用 `renderProgress` 通知 |
| E→P | `renderProgress` | `done`, `total` | 进度 |
| E→P | `renderDone` | `startSample`, `endSample` | 离线范围就绪（数据已在音频环，插件可连续读） |
| P→E | `setRenderAhead` | `frames` | 调整前瞻（影响 PDC，插件需重算上报） |
| E→P | `stats` | `underruns`, `overruns`, `cacheHitRate`, `cacheBytes`, `cpuPercent`, `activeVoices` | 1 Hz；UI 显示 |
| E→P | `error` | `code`, `message` | 非致命：UI 提示；致命：引擎退出，插件走重启流程 |
| P→E | `bye` | — | 优雅退出（插件卸载/DAW 关闭） |

**离线渲染流程（Freeze / Bounce）**：DAW 进入离线模式 → 插件对每个需要导出的区间发 `renderRange` → 引擎按块渲染并 commit 到环（不依赖实时时钟）→ 插件在 `process()` 中连续读出 → 完成后 `renderDone`。**离线时可放宽 PDC**（不影响听感），但插件必须仍按 `renderAheadFrames` 读，避免越界。

---

## 4. 生命周期、心跳与崩溃恢复

```
插件 process() 中 spawn 引擎(exe) → 读 stdout 首行拿 port/token
        │
        ├─ TCP connect → hello/ready → 打开共享内存 → 设置 PDC
        │
        ├─ 稳态：事件环 + 音频环；心跳字段每 500 ms 更新
        │     插件心跳判定：now_ms - engine_heartbeat_ms > 2000 → 视为死亡
        │
        ├─ 死亡处理：立即静音输出（不阻塞、不抛异常）→ 后台重启（退避 0.5/1/2 s，最多 3 次）
        │     重启成功后：hello → loadVoicebank → setLyrics → setMapping → 全量重同步
        │
        └─ 插件卸载/DAW 退出：发 bye → 等 200 ms → 若仍存活则 kill
```

**引擎启动失败（缺 .NET 运行时、被杀软拦截、端口耗尽）**：插件进入"静音降级"状态并在 UI 显示错误码与一键诊断；**绝不阻塞 DAW 的音频线程，也不弹模态框**。

**PDC 口径**：`latencySamples = renderAheadFrames + pluginReadDelay`，其中 `pluginReadDelay` = 插件为保证数据就绪而固定滞后的采样数（v1 = 1 个 block）。任何一项变化都必须重新上报。

---

## 5. 校验与调试

- **布局断言**：`OuLive.Protocol` 启动时校验 `sizeof/offsetof`；`scripts/verify-abi.ps1` 用 g++ 编译 C 头打印偏移，与 C# 侧比对，**不一致直接失败**。
- **调试转储**：引擎支持 `--dump-events <file>`（事件流 → JSONL）与 `--dump-audio <file>`（音频环 → wav），用于离线复现"按键没出声"。
- **压力开关**：`--simulate-crash <sec>`、`--simulate-stall <ms>` 用于验证看门狗与降级路径。
