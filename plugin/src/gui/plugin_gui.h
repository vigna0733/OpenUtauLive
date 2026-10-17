// K6 S1（可见窗）+ S2（四旋钮控制面）+ S3（状态显示）—— `clap.gui` / win32，**原生 Win32**。
//
// 边界（任务书 §15 裁定 + §16 U1 定案 + 设计轮报告 §5/§7）：
//   · **Q1 采 A**：原生 Win32，**零第三方依赖**（不使用 ImGui / GDI+ / 任何库）。
//     S2 的控件 = 系统 `TRACKBAR`（Common Controls，`InitCommonControlsEx`）+ 系统 `STATIC`；
//     S3 的状态行 = 系统 `STATIC`（**只读**，见下方 `GuiStatus`）；
//   · **S3 / Q4**：状态显示 MVP = **插件自持值**（shm 打开 + 心跳 + 进程计数）——**不做**引擎
//     `stats` 轮询、**不新增**控制面连接/协议/快照块；provider 只做锁自由原子读（零 I/O/零阻塞）；
//   · **Q5「UI 只读」仅指文件**（派发文本）：本文件**不写歌词文件、不热载**。S2 的旋钮是
//     **控制表面**——控制去向 = **等效 CC 事件**（不是文件写）；
//   · **零新增音路（P 列表条款）**：旋钮 →（UI→音频线程无锁小环 = P0）→ 音频线程在
//     `process()` 顶部排空 → 复用既有 `PushCc` → 引擎侧既有 CC 路径。**参数表 / 参数 ID
//     0..4 零变化**（Q16）；**不碰** shm 新通道 / rack / 协议 / 引擎；
//   · **线程纪律**：所有 CLAP 回调是 `[main-thread]`（宿主窗口泵线程）。UI 线程只写 P0 小环
//     与 `last_cc` 镜像，**从不**直接写事件环、**从不**触碰音频线程 / rack；**S3 例外（只读）**：
//     状态 provider 读 shm header 心跳（`OU_LIVE_LOAD` 原子读）与插件自持原子，不写 shm、不阻塞；
//   · **entry 分支纪律（K3-P6）**：`plugin.cpp` 只**新增**声明与分支，
//     legacy / 无 GUI 的行为路径**原语句不动**（S1 之前 = headless 二进制语义）。
#pragma once

#include <atomic>
#include <cstdarg>
#include <cstdint>
#include <cstdio>

#include <clap/clap.h>

namespace oulive {

// ---------------------------------------------------------------------------
// K6 S2：P0 —— UI→音频线程的无锁投递（插件**内部**设施；引擎/协议/shm 零改动）
//
// 事件环是 SPSC 且**唯一生产者 = 音频线程**（设计轮 §2.2 T2）。UI（宿主 main-thread）
// 产生的控制**不能**直接写环，必须经这个固定容量的小环投递给音频线程，再由音频线程调用
// 既有的 `PushCc`。它**不是**新增音路通道：引擎看到的事件与宿主手发同值 MIDI CC 逐字节相同。
// 生产者 = 宿主 main-thread（控件回调）；消费者 = 音频线程（`process()` 顶部）。
// ---------------------------------------------------------------------------
struct GuiCcEvent {
  int32_t cc = 0;    // CC 号
  float value = 0;   // 0..1（与 MIDI 路径 `d2/127` 同口径）
};
constexpr uint32_t kGuiCcCapacity = 128;  // 必须是 2 的幂

// 一个旋钮的定义：**等效 CC 号** + 参数序号 + 初值。
// CC 号由 `plugin.cpp` 从 `kCcMap` 填入（CC1→tension / CC11→breathiness /
// CC2→voicing / CC4→gender），**不在此处写死**，避免与 `kCcMap` 分叉。
// 数值域：CC 0..127 ↔ 旋钮 0..1（**线性**；引擎 `setMapping` 的 `curve:"linear"` 口径）。
struct GuiKnob {
  int32_t cc = -1;             // 等效 CC 号（来自 kCcMap）
  uint32_t param = 0;          // 参数序号 0..4（仅文档/初值来源）
  double default_value = 0.5;  // 初值（`kParams[param].def`；**未收到 CC 前**的显示）
};
constexpr int kGuiKnobCount = 4;  // MVP 四旋钮（Q2；歌词点选排 S4）

// ---------------------------------------------------------------------------
// **S2b / F-5：音频线程日志环** —— 音频线程**零文件 I/O**的出口。
//
// 问题（S2 终审 ⚠）：S2 在音频线程 `process()` 的排空回调里直接 `LogLine`（写盘）——
// 文件 I/O 落在音频线程上。本环把音频线程的诊断**只**写成定长记录（本层无锁、无显式分配、
// 无文件 I/O），由**主线程 / 看门狗线程**（GUI `WM_TIMER` / `gui->destroy` / 插件
// `activate`·`deactivate` / 看门狗 200 ms tick，F-6）排空后经 `LogLine` 落盘。
// 生产者 = 音频线程（单生产者）；消费者可有多个（SPSC 语义 + `read` 的 CAS 认领 ⇒ 多消费者安全）。
// 判据：**音频线程代码内零文件 I/O**（`AudioLog` 只做 `vsnprintf` 到环，不 fopen）。
//
// **措辞收紧（F-6，诚实表述）**：`vsnprintf` 是 CRT 调用，其内部实现可能取 locale 锁或使用
// 线程局部缓冲 —— 本环只承诺"**本层**无显式分配、无我们自己的锁、无文件 I/O"，**不承诺**
// "CRT 内部也零锁零分配"。音路（事件环/音频读）不经本环，诊断丢弃也只计数，绝不影响音频。
// 队满丢弃并计数（主线程排空时把丢弃数一并落盘）。
// ---------------------------------------------------------------------------
constexpr uint32_t kAudioLogCapacity = 256;  // 必须是 2 的幂
constexpr uint32_t kAudioLogMsgLen = 384;    // 单条上限（超长截断，NUL 结尾）
struct AudioLogRec {
  char msg[kAudioLogMsgLen] = {};
};

// ---------------------------------------------------------------------------
// **S2c-0：出站参数事件环** —— `clap_output_events` 只能在 `process()` / `params.flush()`
// 里使用，而 UI 动作发生在宿主 main-thread 的窗口过程里。所以 UI 动作先把
// `PARAM_VALUE` / `PARAM_GESTURE_BEGIN|END` 写进这个定长环（**唯一生产者 = main-thread**），
// 再由 `process()`（音频线程）或 `params.flush()`（主线程）认领并 `try_push` 给宿主。
//
// 消费者可能有两个（process 与 flush 并发）⇒ 认领用 `param_out_read` 的 CAS，且**先拷贝
// 槽位再认领**（认领会释放槽位，生产者可能立刻复用）。队满丢弃并计数（纯宿主通知，
// 不影响音路/引擎；宿主侧最多丢一次自动化点）。
// ---------------------------------------------------------------------------
struct GuiParamEvent {
  uint32_t param = 0;   // CLAP 参数 id（0..4；UI 四旋钮 = kCcMap 的 param）
  double value = 0.0;   // 0..1（kind=value 时有效）
  uint32_t kind = 0;    // 0 = PARAM_VALUE，1 = GESTURE_BEGIN，2 = GESTURE_END
  uint32_t flags = 0;   // CLAP 事件 flags（CC 入站镜像用 CLAP_EVENT_DONT_RECORD）
};
constexpr uint32_t kGuiParamOutCapacity = 256;  // 必须是 2 的幂

// **S2c-0**：main-thread → plugin 的参数事件接收器（插件侧落 `params[]` 原子 + 入环）。
// `ctx` = `Plugin*`（plugin.cpp 提供实现；本头文件无需看见 `struct Plugin`）。
using GuiParamSinkFn = void (*)(void* ctx, uint32_t param, double value, int32_t kind);

// ---------------------------------------------------------------------------
// **S3：状态区（只读显示）** —— Q4 裁定：**全部字段 = 插件自持值**。
//
// 零协议新增：**不**做引擎 `stats` 轮询、**不**新增控制面连接、**不**接快照块。
// 数据来源（逐字段）：
//   · `engine`      = `shm.IsOpen()` + shm header 心跳（`engine_link.h:54` 的
//                     `IsEngineAlive`，锁自由原子读）+ 最近 process 有声块推进；
//   · `lyrics`      = 插件歌词表条目数（== `setLyrics` 推送侧的 `self->lyrics.size()`）；
//   · `knob_cc[]`   = S2c-b2 单一数据源 `Plugin::knob_cc[]`（`[bind] knobs=` 换绑后即实际值）；
//   · `xruns`       = 进程级欠载计数（`Plugin::underruns`，与诊断行同源）。
//
// 线程纪律（S3 硬约束）：provider 在**宿主 main-thread**（`WM_TIMER`）被调用，**只做
// 原子 / 锁自由读**——零文件 I/O、零阻塞等待、零锁、零分配、零日志落盘。
// 与音频线程共享的计数（audio_blocks / active_notes / notes_on）一律 `memory_order_relaxed`
// 读（与 `AudioLog` 同族：只用于显示，不建立任何音路次序关系）。
// ---------------------------------------------------------------------------
struct GuiStatus {
  bool shm_open = false;      // `SharedMemory::IsOpen()`（无共享内存 ⇒ off）
  bool engine_alive = false;  // shm header 心跳新鲜（`IsEngineAlive(now, 2000)`）
  uint32_t lyrics = 0;        // 歌词表条目数（原子镜像；主线程/状态装载线程写）
  int32_t knob_cc[kGuiKnobCount] = {-1, -1, -1, -1};  // 四旋钮实际 CC 号
  uint64_t xruns = 0;         // 进程级欠载累计（`Plugin::underruns`）
  uint64_t audio_blocks = 0;  // 进程级"有声块"累计（`process_audio_blocks`）
  int32_t active_notes = 0;   // 当前按住的音符数
  uint64_t notes_on = 0;      // 起音累计（"最近在演奏"的判定）
};
// `ctx` = `Plugin*`；插件侧实现只读原子（无 I/O / 无锁 / 无阻塞）。
using GuiStatusFn = void (*)(void* ctx, GuiStatus* out);

// ---------------------------------------------------------------------------
// **S4：歌词表显示 / 点选** —— 数据源 = 插件自持歌词表（`Plugin::lyrics`，零协议新增）。
//
// 与 S3 状态区同族纪律：provider 在宿主 main-thread（GUI `WM_TIMER` / 列表重建）被调用；
// 音频线程**从不**触碰这些函数。`text` 只在**表版本变化**时被调用（重建列表），
// 临界区 = 一次条目拷贝（`state_mutex` 只在主线程/状态装载线程之间，音频线程不参与）。
// 点选去向 = **发 CC 下标事件**（复用 K5 B2 通道；P0 小环 → 音频线程 `PushCc`）。
// ---------------------------------------------------------------------------
using GuiLyricsCountFn = uint32_t (*)(void* ctx);
using GuiLyricsVersionFn = uint32_t (*)(void* ctx);
using GuiLyricsTextFn = void (*)(void* ctx, uint32_t index, char* out, size_t cap);

constexpr int kGuiLyricsWidth = 120;   // 右栏列表宽度（像素；360×240 内，不扩面板）
constexpr int kGuiLyricsId = 1200;     // LISTBOX 控件 id（WM_COMMAND / WM_DRAWITEM 共用）
constexpr int kGuiLyricsRowH = 18;     // 每行高（8pt 小字，自绘固定行高）
constexpr uint32_t kGuiLyricsMaxRows = 512;  // 列表最多显示条目（超出部分不显示；表本身不变）

struct PluginGui {
  PluginGui() {
    // `last_cc` 用 -1 作"从未收到过"哨兵（float 的 0.0 位模式也是 0，不能当哨兵）。
    for (int i = 0; i < 128; ++i) last_cc[i].store(-1, std::memory_order_relaxed);
    for (int i = 0; i < kGuiKnobCount; ++i) {
      knobs[i].cc = -1;
      last_sent[i] = -1;  // 该旋钮上一次已发出的原始 CC 值（去重/合并，避免拖动刷爆事件环）
    }
  }

  // ---- S1：窗口状态（只有宿主 main-thread 读写）----
  const clap_host_t* host = nullptr;  // 宿主导（用来取 clap_host_gui 报 closed）
  void* hwnd = nullptr;               // 本插件创建的窗口（embedded=子窗 / floating=顶层窗）
  void* parent = nullptr;             // embedded 的父 HWND（set_parent 记下）
  void* hinstance = nullptr;          // 模块实例句柄
  char class_name[64] = {};           // 本次 create 注册的窗口类（destroy 时注销 ⇒ 即用即释放）
  char title[128] = {};               // suggest_title 记下（floating）
  bool created = false;               // create() 成功、destroy() 未调用
  bool is_floating = false;
  bool visible = false;
  double scale = 1.0;
  uint32_t width = 0;
  uint32_t height = 0;

  // ---- S2b：外观资源（GDI 句柄；**只有 UI 线程**读写；destroy 时 DeleteObject）----
  // 背景刷 + 两个字体（9pt 正文 / 8pt 小字）。`*_stock=true` = CreateFont 失败后回退到
  // 系统 `DEFAULT_GUI_FONT`（**stock 对象不得 DeleteObject**）。对账：create 建 3 个 GDI 对象，
  // destroy 释放 3 个 ⇒ 50 循环净增 0。
  void* brush_bg = nullptr;      // HBRUSH：暗色背景 RGB(28,30,34)
  void* font_main = nullptr;     // HFONT：Segoe UI 9pt（标签/数值/标题）
  void* font_small = nullptr;    // HFONT：Segoe UI 8pt（build 行/页脚）
  bool font_main_stock = false;
  bool font_small_stock = false;

  // ---- S2：四旋钮（控件状态；只有 UI 线程读写，`dragging` 除外见下）----
  GuiKnob knobs[kGuiKnobCount] = {};
  int knob_count = 0;
  bool controls_created = false;  // TRACKBAR + 标签已建
  bool comctl_ready = false;      // InitCommonControlsEx 已调用
  bool dragging = false;          // UI 线程私有：正在拖某滑条（拖时定时器不回写位置）
  unsigned timer_id = 0;
  int last_sent[kGuiKnobCount] = {};  // UI 线程私有：上次已发出的原始 CC 值（去重）

  // ---- S2：P0 投递（UI 写、音频读）+ 自持 CC 镜像（音频写、UI 读）----
  GuiCcEvent cc_queue[kGuiCcCapacity] = {};
  std::atomic<uint32_t> cc_write{0};    // UI 生产位
  std::atomic<uint32_t> cc_read{0};     // 音频消费位
  std::atomic<uint64_t> cc_pushed{0};   // UI 侧累计（验收诊断）
  std::atomic<uint64_t> cc_drained{0};  // 音频侧累计（验收诊断）
  std::atomic<uint64_t> cc_dropped{0};  // 队满丢弃（**不影响音路**，仅诊断）
  std::atomic<int32_t> last_cc[128];    // 最近自持 CC 原始值 0..127；-1 = 未收到过

  // ---- S2c-0：出站参数链（UI main-thread 生产；process/flush 认领并 try_push）----
  GuiParamEvent param_out[kGuiParamOutCapacity] = {};
  std::atomic<uint32_t> param_out_write{0};
  std::atomic<uint32_t> param_out_read{0};
  std::atomic<uint64_t> param_out_dropped{0};
  std::atomic<uint64_t> param_out_emitted{0};  // 已成功交给宿主（诊断）
  std::atomic<uint64_t> param_out_failed{0};   // 宿主 out_events 为 null / try_push 失败
  void* param_sink_ctx = nullptr;              // = `Plugin*`
  GuiParamSinkFn param_sink = nullptr;

  // ---- S2c-0 / F-6：宿主 params 扩展（request_flush，主线程调用；缺失即跳过）----
  std::atomic<bool> host_flush_pending{false};  // 音频线程置位；主线程（WM_TIMER）消费
  std::atomic<uint64_t> flush_requests{0};      // 实际调用 request_flush 次数（诊断）
  std::atomic<uint64_t> flush_unavailable{0};   // 宿主未给 params/request_flush（失效安全）

  // ---- S3：状态区（只读；数据来源 = 插件自持原子值，见上方 GuiStatus 注释）----
  GuiStatusFn status_fn = nullptr;   // 插件侧 provider（只读原子；零 I/O）
  void* status_ctx = nullptr;        // = `Plugin*`
  bool status_created = false;       // 状态行 STATIC 已建
  uint64_t status_prev_blocks = 0;   // UI 线程私有：上次看到的有声块累计
  uint64_t status_prev_notes_on = 0; // UI 线程私有：上次看到的起音累计
  int64_t status_last_audio_ms = 0;  // UI 线程私有：最近一次有声块推进的时刻（UI 时钟）
  int64_t status_last_note_ms = 0;   // UI 线程私有：最近一次起音/按住的时刻（UI 时钟）

  // ---- S4：歌词表（LISTBOX；UI 线程私有）+ 点选绑定（[bind] 单一数据源）----
  bool lyrics_created = false;         // 列表控件已建
  uint32_t lyric_rows = 0;             // 列表当前条目数
  uint32_t lyric_version_seen = 0xFFFFFFFFu;  // 上次重建时看到的表版本（哨兵 ⇒ create 后必填）
  int32_t lyric_selected = -1;         // 最近点选下标（0 基；-1 = 尚未选择）——自持镜像
  bool lyric_suppress_notify = false;  // 重建期间抑制 WM_COMMAND（防御性；LB_SETCURSEL 本不发通知）
  int32_t lyric_cc = 20;               // 歌词选择 CC 有效号（env > [bind] cc > 20；-1 = 关闭）
  int32_t lyric_cc_mode = 0;           // 0 = linear（缺省）；1 = direct
  int32_t lyric_cc_base = 0;           // direct 模式的减基（引擎 `cc-base`）
  GuiLyricsCountFn lyrics_count_fn = nullptr;
  GuiLyricsVersionFn lyrics_version_fn = nullptr;
  GuiLyricsTextFn lyrics_text_fn = nullptr;
  void* lyrics_ctx = nullptr;          // = `Plugin*`

  // ---- S2b / F-5：音频线程日志环（音频写、主线程读；零文件 I/O）----
  AudioLogRec audio_log[kAudioLogCapacity] = {};
  std::atomic<uint32_t> audio_log_write{0};    // 音频线程生产位
  std::atomic<uint32_t> audio_log_read{0};     // 排空方消费位（CAS 认领 ⇒ 多消费者安全）
  std::atomic<uint64_t> audio_log_posted{0};   // 累计入环（诊断）
  std::atomic<uint64_t> audio_log_dropped{0};  // 队满丢弃（**不影响音路**，仅诊断）
  std::atomic<uint64_t> audio_log_flushed{0};  // 累计已落盘条数（多排空点共享）

  /// **音频线程**日志出口（**零文件 I/O**）：把一行格式化文本写进定长环。
  /// 本层无锁、无显式分配；`vsnprintf` 属 CRT（其内部开销不在本层承诺范围内）。
  /// 队满丢弃并计数。**绝不允许**在此函数里 fopen/fwrite/LogLine。
  void AudioLog(const char* fmt, ...) {
    const uint32_t w = audio_log_write.load(std::memory_order_relaxed);
    const uint32_t r = audio_log_read.load(std::memory_order_acquire);
    if (w - r >= kAudioLogCapacity) {
      audio_log_dropped.fetch_add(1, std::memory_order_relaxed);
      return;
    }
    AudioLogRec& rec = audio_log[w & (kAudioLogCapacity - 1)];
    va_list args;
    va_start(args, fmt);
    std::vsnprintf(rec.msg, kAudioLogMsgLen, fmt, args);
    va_end(args);
    audio_log_write.store(w + 1, std::memory_order_release);
    audio_log_posted.fetch_add(1, std::memory_order_relaxed);
  }

  /// **排空**（多消费者安全）：先**拷贝**槽位，再用 CAS 认领；对每条文本回调 `fn(msg)`。
  /// 返回本次排空条数。拷贝必须先于认领（认领释放槽位后生产者可能立刻复用）。
  template <typename Fn>
  uint32_t DrainAudioLog(Fn&& fn) {
    uint32_t n = 0;
    for (;;) {
      uint32_t r = audio_log_read.load(std::memory_order_relaxed);
      if (r == audio_log_write.load(std::memory_order_acquire)) break;
      const AudioLogRec local = audio_log[r & (kAudioLogCapacity - 1)];
      if (!audio_log_read.compare_exchange_weak(r, r + 1, std::memory_order_acq_rel,
                                                std::memory_order_relaxed)) {
        continue;
      }
      fn(local.msg);
      ++n;
    }
    return n;
  }

  /// **出站参数事件**：UI（main-thread，唯一生产者）入环。队满丢弃并计数。
  bool PushParamEvent(uint32_t param, double value, uint32_t kind, uint32_t flags = 0) {
    const uint32_t w = param_out_write.load(std::memory_order_relaxed);
    const uint32_t r = param_out_read.load(std::memory_order_acquire);
    if (w - r >= kGuiParamOutCapacity) {
      param_out_dropped.fetch_add(1, std::memory_order_relaxed);
      return false;
    }
    GuiParamEvent& e = param_out[w & (kGuiParamOutCapacity - 1)];
    e.param = param;
    e.value = value;
    e.kind = kind;
    e.flags = flags;
    param_out_write.store(w + 1, std::memory_order_release);
    return true;
  }

  /// **出站参数事件排空**（process / flush 两个消费者；CAS 认领 ⇒ 并发安全）。
  template <typename Fn>
  uint32_t DrainParamEvents(Fn&& fn) {
    uint32_t n = 0;
    for (;;) {
      uint32_t r = param_out_read.load(std::memory_order_relaxed);
      if (r == param_out_write.load(std::memory_order_acquire)) break;
      const GuiParamEvent local = param_out[r & (kGuiParamOutCapacity - 1)];
      if (!param_out_read.compare_exchange_weak(r, r + 1, std::memory_order_acq_rel,
                                                std::memory_order_relaxed)) {
        continue;
      }
      fn(local);
      ++n;
    }
    return n;
  }

  /// UI（main-thread）把一个参数动作交给插件侧接收器（落 `params[]` + 入出站环）。
  /// `kind`：0 = 值变化，1 = 手势开始，2 = 手势结束。未登记接收器 ⇒ no-op（无 GUI 语义）。
  void EmitParam(uint32_t param, double value, int32_t kind) {
    if (param_sink) param_sink(param_sink_ctx, param, value, kind);
  }

  /// UI（main-thread）入队一个 CC。队满丢弃并计数（**绝不阻塞 UI、绝不分配**）。
  bool PushCcCommand(int32_t cc, float value) {
    const uint32_t w = cc_write.load(std::memory_order_relaxed);
    const uint32_t r = cc_read.load(std::memory_order_acquire);
    if (w - r >= kGuiCcCapacity) {
      cc_dropped.fetch_add(1, std::memory_order_relaxed);
      return false;
    }
    cc_queue[w & (kGuiCcCapacity - 1)] = GuiCcEvent{cc, value};
    cc_write.store(w + 1, std::memory_order_release);
    cc_pushed.fetch_add(1, std::memory_order_relaxed);
    return true;
  }

  /// 音频线程排空（**单消费者**）：对每个事件回调 `fn(cc, value)`；返回排空的事件数。
  template <typename Fn>
  uint32_t DrainCc(Fn&& fn) {
    uint32_t r = cc_read.load(std::memory_order_relaxed);
    const uint32_t w = cc_write.load(std::memory_order_acquire);
    uint32_t n = 0;
    while (r != w) {
      const GuiCcEvent& e = cc_queue[r & (kGuiCcCapacity - 1)];
      fn(e.cc, e.value);
      ++r;
      ++n;
    }
    if (n != 0) {
      cc_read.store(r, std::memory_order_release);
      cc_drained.fetch_add(n, std::memory_order_relaxed);
    }
    return n;
  }

  /// 记下最近一次经**既有 CC 通道**（MIDI 或 UI）看到的 CC 值（音频线程写、UI 读）。
  static void NoteCc(PluginGui* g, int32_t cc, float value01) {
    if (!g || cc < 0 || cc >= 128) return;
    float v = value01;
    if (v < 0.0f) v = 0.0f;
    if (v > 1.0f) v = 1.0f;
    const int32_t raw = static_cast<int32_t>(v * 127.0f + 0.5f);
    g->last_cc[cc].store(raw, std::memory_order_relaxed);
  }

  /// 读最近自持 CC 原始值（UI 显示）。返回 false = 从未收到过。
  static bool LastCc(const PluginGui* g, int32_t cc, int32_t* raw) {
    if (!g || cc < 0 || cc >= 128) return false;
    const int32_t v = g->last_cc[cc].load(std::memory_order_relaxed);
    if (v < 0) return false;
    if (raw) *raw = v;
    return true;
  }
};

// 从 `clap_plugin_t` 取本实例的 GUI 状态（由 plugin.cpp 提供实现；回调无需看见 struct Plugin）。
using GuiStateFn = PluginGui* (*)(const clap_plugin_t* plugin);
// 日志通道：复用插件既有的落文件 `LogLine`（宿主里看不到 stderr）。
using GuiLogFn = void (*)(const char* format, ...);

// 主线程日志（GUI 模块内部跨文件用；最终落到插件 `LogLine`）。
void GuiLogf(const char* format, ...);

// plugin.cpp 在实例化时登记一次：①状态取回；②日志通道。
void GuiInstall(GuiStateFn state_fn, GuiLogFn log_fn);

// **K6 S2**：plugin.cpp 在实例化时把四旋钮定义（等效 CC 号来自 `kCcMap`、初值来自
// `kParams`）交给 GUI 模块（`create()` 建控件时用）。
void GuiSetKnobs(PluginGui* gui, const GuiKnob* knobs, int count);

// **K6 S3**：登记状态区数据源（插件侧只读 provider：全原子读，零 I/O / 零锁 / 零阻塞）。
void GuiSetStatusProvider(PluginGui* gui, void* ctx, GuiStatusFn fn);

// **K6 S4**：登记歌词表数据源（插件自持；零协议新增）。
// `count`/`version` 只做原子读；`text` 仅在版本变化（重建列表）时逐条调用。
void GuiSetLyricsSource(PluginGui* gui, void* ctx, GuiLyricsCountFn count, GuiLyricsVersionFn version,
                        GuiLyricsTextFn text);

// **K6 S4**：歌词点选换算绑定（唯一来源 = `[bind]`；缺省 CC20 / linear / base0）。
// `mode`：0 = linear（引擎 `round(v×(N−1))`）；1 = direct（`round(v×127) − base`）。
void GuiSetLyricBinding(PluginGui* gui, int32_t cc, int32_t mode, int32_t base);

// **K6 S4**：歌词列表控件的生命周期 / 布局 / 刷新 / 通知（实现见 plugin_gui_lyrics.cpp）。
void GuiLyricsCreate(PluginGui* gui, void* parent_hwnd);
void GuiLyricsLayout(PluginGui* gui, int x, int y, int w, int h);
void GuiLyricsRefresh(PluginGui* gui);   // 仅当表版本变化时重建；否则零成本返回
bool GuiLyricsOnCommand(PluginGui* gui, int id, int code);  // 返回 true = 已处理
void GuiLyricsReset(PluginGui* gui);     // DestroyWindow 之后清 UI 私有状态（控件随父窗销毁）
void GuiRelayout(PluginGui* gui);        // 重新执行 WM_SIZE 同一套布局（表行数变化后贴合高度）

// CLAP 扩展表（`clap.gui`）。`plugin.cpp::PluginGetExtension` 在 `CLAP_EXT_GUI` 分支返回它。
const clap_plugin_gui_t* GuiExtensionTable();

// 幂等清理（宿主漏调 `gui->destroy` 时的兜底；`plugin.cpp::PluginDestroy` 调一次）。
void GuiRelease(PluginGui* gui);

// **S2b / F-5**：主线程排空音频线程日志环（`AudioLog` 的消费者），经 `LogLine` 落盘。
// 调用点 = GUI `WM_TIMER` / `gui->destroy` / 插件 `activate`·`deactivate` / 看门狗 tick（全非音频线程）。
void GuiFlushLog(PluginGui* gui);

// **S2c-0**：向宿主请求一次 `params.flush()`（CLAP params.h 场景 III）。
// **只能在主线程 / 非音频线程调用**（CLAP 标注 `[thread-safe, !audio-thread]`）；
// 宿主未提供 `clap_host_params.request_flush` ⇒ 静默跳过（失效安全，计数进 `flush_unavailable`）。
void GuiRequestHostFlush(PluginGui* gui);

}  // namespace oulive
