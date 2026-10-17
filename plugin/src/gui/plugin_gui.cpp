// K6 S1（可见窗）+ S2（四旋钮控制面）+ S3（状态显示）+ S4（歌词表点选）—— `clap.gui` / win32 原生 HWND。
// 设计轮报告 §6「S1 spike」/ §5-P0·P1、§7.1「S2 = P0 投递设施 + P1 四旋钮」落点。
//
// 本文件做四件事：
//   ① 实现 `clap_plugin_gui_t` 的 15 个回调（embedded + floating 两条路径；U1 已由
//      owner FL 实测**定案 = embedded**，见 docs/07 §11.3 / docs/04 V124 D126）；
//   ② **S2 四旋钮**：4 个系统 `TRACKBAR`（Common Controls）+ 静文字标签（西文短名 + 数值），
//      嵌入布局（`WM_SIZE` 重排、`WM_TIMER` 刷新），基础尺寸 ~320×200；
//   ③ **零新增音路**：旋钮变化 →（P0 UI→音频线程无锁小环）→ 由音频线程复用既有
//      `PushCc` 发**等效 CC 事件**（`plugin.cpp`）。**不碰** shm 新通道 / rack / 协议 / 引擎；
//      **参数表 / 参数 ID 0..4 零变化**（Q16）；
//   ④ 显示值 = 插件**自持**的最近 CC 值（`PluginGui::last_cc` 镜像；**非引擎查询**）。
//   ⑤ **S3 状态行**：页脚上方一行，显示 `engine: live|idle|off | lyrics: N | CC d/d/d/d | xruns: N`
//      —— 数据来自 plugin.cpp 的只读 provider（全部插件自持值；零协议新增，Q4）。
//   ⑥ **S4 歌词表**（`plugin_gui_lyrics.cpp`，F-2 职责拆分）：右栏系统 `LISTBOX` 列出自持表；
//      单击 = 发下标选择 CC（K5 B2 通道；linear `(idx+0.5)/N` / direct `(idx+base)/127`）。
//
// 线程：全部回调都是 CLAP `[main-thread]`；窗口过程由宿主（FL/Fruity Wrapper）的
// 窗口泵派发。本文件**从不**直接写事件环、**从不**触碰音频线程 / rack（S1/S2 线程纪律）。
// **S3**：状态行只读 provider（插件自持原子 + shm header 心跳的原子读）；零 I/O / 零锁 / 零阻塞。
// **S4**：列表重建只在表版本变化时发生；点选只写 P0 小环 + 本地镜像。
#include "plugin_gui.h"

#include <chrono>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>

#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <commctrl.h>  // **S2**：TRACKBAR（系统 Common Controls）
// **零 CMake 改动**：只在本文件里指名 comctl32（plugin/CMakeLists.txt 不动 ⇒ `plugin/src`
// 之外零 diff）。用户控件是系统控件，不引任何第三方库（Q1=A）。
#pragma comment(lib, "comctl32.lib")
#endif

namespace oulive {
namespace {

GuiStateFn g_state_fn = nullptr;
GuiLogFn g_log_fn = nullptr;

// 窗口类名唯一化用（同进程可有多实例；每个实例独占一个类 ⇒ 注销互不影响）。
unsigned g_class_seq = 0;

// 静态内容尺寸（MVP 固定 1.0 缩放、不可缩放；U2/U3 未查证项在 S1/S2 之外）。
// **S2b 基础尺寸 360×240**（发布方裁定 §18 规范块）；宿主不发 resize 就固定用这个尺寸。
constexpr uint32_t kGuiWidth = 360;
constexpr uint32_t kGuiHeight = 240;

// **S2b 布局参数（规范块：WM_SIZE 内布局参数化）**——全部为物理像素（1.0 缩放）。
constexpr int kMargin = 10;        // 四周边距
constexpr int kTitleNameH = 18;    // 标题第一行（名）
constexpr int kTitleBuildH = 16;   // 标题第二行（版本/build，小灰字）
constexpr int kRowH = 28;          // 每行高
constexpr int kLabelW = 92;        // 标签列宽（右对齐）
constexpr int kValueW = 56;        // 数值列宽（右对齐、固定字宽输出）
constexpr int kColGap = 6;         // 列间空隙
constexpr int kFooterH = 16;       // 页脚 mode 行高
constexpr int kStatusH = 16;       // **S3**：状态区行高（页脚正上方一行，小字）
constexpr int kStaticH = 18;       // 标签/数值静文字高度（行内垂直居中）
constexpr int kTrackH = 22;        // 滑条高度（行内垂直居中）

// **S3 状态区窗口**（UI 线程私有判定；纯显示，不影响任何音路/协议）
constexpr int64_t kStatusAudioWindowMs = 1500;  // "最近 process 有声"窗口
constexpr int64_t kStatusNoteTailMs = 2000;     // 松键后的尾巴（< 30 s "闲置"判据）

// 控件 id
constexpr int kIdTitle = 1001;
constexpr int kIdBuild = 1002;             // 版本/build 行（S2b 标题第二行）
constexpr int kIdMode = 1003;              // 页脚诊断行（embedded/floating）
constexpr int kIdStatus = 1004;            // **S3**：状态区（engine/lyrics/CC/xruns）
constexpr int kIdKnobNameBase = 1100;      // 1100..1103
constexpr int kIdKnobValueBase = 1110;     // 1110..1113
constexpr int kIdKnobTrackBase = 1120;     // 1120..1123
constexpr UINT_PTR kTimerRefresh = 1;      // WM_TIMER：定时刷新自持 CC 显示 + 排空音频线程日志
constexpr UINT kRefreshMs = 120;

// 参数序号 → 西文短名（与 plugin.cpp `kParams` 名称一致）。
const char* KnobName(uint32_t param) {
  switch (param) {
    case 0: return "tension";
    case 1: return "breathiness";
    case 2: return "voicing";
    case 3: return "gender";
    default: return "param";
  }
}

void GuiLog(const char* format, ...) {
  if (!g_log_fn) return;
  char buf[512];
  va_list args;
  va_start(args, format);
  std::vsnprintf(buf, sizeof(buf), format, args);
  va_end(args);
  g_log_fn("%s", buf);
}

PluginGui* GuiOf(const clap_plugin_t* plugin) {
  return (plugin && g_state_fn) ? g_state_fn(plugin) : nullptr;
}

#ifdef _WIN32

HINSTANCE ModuleInstance() {
  HMODULE self = nullptr;
  GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS |
                         GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                     reinterpret_cast<LPCSTR>(&ModuleInstance), &self);
  return reinterpret_cast<HINSTANCE>(self);
}

/// 进程当前 GDI 句柄数（S1-4/S2-c 证据：create/destroy 各打一次）。
DWORD GdiObjectCount() { return GetGuiResources(GetCurrentProcess(), GR_GDIOBJECTS); }

// **S2b 暗色配色（贴 FL 暗面板）**——全部经 WM_CTLCOLORSTATIC / WM_ERASEBKGND 自填刷。
constexpr COLORREF kColBg = RGB(28, 30, 34);
constexpr COLORREF kColText = RGB(200, 204, 210);
constexpr COLORREF kColValue = RGB(120, 220, 255);  // 数值突出
constexpr COLORREF kColMuted = RGB(140, 144, 150);  // build 行 / 页脚
constexpr COLORREF kColTitle = RGB(228, 231, 236);

/// **F-5**：主线程排空音频线程日志环（`AudioLog` 的消费者），经 `LogLine` 落盘。
/// 队列积压的丢弃数一并说明（诊断；**不影响音路**）。
void FlushAudioLog(PluginGui* gui) {
  if (!gui || !g_log_fn) return;
  // 环里存的是**原始文本**（音频线程已格式化），这里只负责落盘（非音频线程 ⇒ 允许文件 I/O）。
  const uint32_t n = gui->DrainAudioLog([](const char* msg) { g_log_fn("%s", msg); });
  gui->audio_log_flushed.fetch_add(n, std::memory_order_relaxed);
  const uint64_t dropped = gui->audio_log_dropped.load(std::memory_order_relaxed);
  if (dropped > 0) {
    static std::atomic<uint64_t> reported{0};
    uint64_t prev = reported.load(std::memory_order_relaxed);
    if (dropped != prev && reported.compare_exchange_weak(prev, dropped)) {
      g_log_fn("[plugin] 音频线程日志丢弃累计 %llu 条（排空不及时；纯诊断）",
               static_cast<unsigned long long>(dropped));
    }
  }
}

/// 让"标题两行 / 四旋钮行 / 页脚 mode 行"跟随客户区重排（embedded 下宿主会改尺寸）。
/// **三列固定布局**：标签列 92（右对齐）| 滑条列填满 | 数值列 56（右对齐）。全部行**共用中轴**
/// （`cy`）⇒ 标签/数值/滑条垂直居中一致（S2b 糙点 e）。
void LayoutChildren(PluginGui* gui) {
  if (!gui || !gui->hwnd) return;
  HWND hwnd = static_cast<HWND>(gui->hwnd);
  RECT rc{};
  GetClientRect(hwnd, &rc);
  int w = rc.right;
  int h = rc.bottom;
  if (w < 1) w = 1;
  if (h < 1) h = 1;

  const int M = kMargin;
  // 顶部两行紧凑标题（名 + 版本）
  if (HWND t = GetDlgItem(hwnd, kIdTitle))
    MoveWindow(t, M, M, w - 2 * M, kTitleNameH, TRUE);
  if (HWND b = GetDlgItem(hwnd, kIdBuild))
    MoveWindow(b, M, M + kTitleNameH, w - 2 * M, kTitleBuildH, TRUE);

  const int rows_top = M + kTitleNameH + kTitleBuildH + 8;
  const int footer_top = h - M - kFooterH;
  // **S3**：状态区占页脚正上方一行；四旋钮块在标题与状态区之间居中（尺寸 360×240 不变）。
  const int status_top = footer_top - kStatusH;
  const int rows_bottom = status_top - 6;

  // **S4**：右栏歌词列表（系统 LISTBOX）。四旋钮块收窄到左侧三列（标签/滑条/数值），
  // 状态行与页脚仍是整行 ⇒ S3 字段不被挤坏；360×240 面板尺寸不变（Q3 定案保持）。
  int list_w = kGuiLyricsWidth;
  const int knob_min_w = kLabelW + kValueW + 2 * kColGap + 30;
  if (w - 2 * M - kColGap - list_w < knob_min_w) list_w = w - 2 * M - kColGap - knob_min_w;
  if (list_w < 72) list_w = 72;   // 极小面板保底（宿主若缩得比 360 小）
  const int list_x = w - M - list_w;
  const int block_w = list_x - kColGap - M;
  const int list_h = rows_bottom - rows_top;

  const int rows = gui->knob_count > 0 ? gui->knob_count : 0;
  if (rows > 0) {
    int row_h = kRowH;
    int avail = rows_bottom - rows_top;
    if (avail < rows * 20) row_h = 20;   // 极小面板：压缩行高（不重叠、不越界）
    const int block_h = rows * row_h;
    int y0 = rows_top;
    if (avail > block_h) y0 = rows_top + (avail - block_h) / 2;   // 行块在标题与状态区之间居中
    if (y0 < rows_top) y0 = rows_top;

    const int track_x = M + kLabelW + kColGap;
    int track_w = block_w - kLabelW - kValueW - 2 * kColGap;
    if (track_w < 30) track_w = 30;
    const int value_x = M + block_w - kValueW;

    for (int i = 0; i < rows; ++i) {
      const int cy = y0 + i * row_h + row_h / 2;
      if (HWND n = GetDlgItem(hwnd, kIdKnobNameBase + i))
        MoveWindow(n, M, cy - kStaticH / 2, kLabelW, kStaticH, TRUE);
      if (HWND tb = GetDlgItem(hwnd, kIdKnobTrackBase + i))
        MoveWindow(tb, track_x, cy - kTrackH / 2, track_w, kTrackH, TRUE);
      if (HWND v = GetDlgItem(hwnd, kIdKnobValueBase + i))
        MoveWindow(v, value_x, cy - kStaticH / 2, kValueW, kStaticH, TRUE);
    }
  }
  // **S4**：歌词表占右栏整块高度（超出限高滚动；LBS_NOINTEGRALHEIGHT + WS_VSCROLL）。
  GuiLyricsLayout(gui, list_x, rows_top, list_w, list_h);
  if (HWND s = GetDlgItem(hwnd, kIdStatus)) MoveWindow(s, M, status_top, w - 2 * M, kStatusH, TRUE);
  if (HWND m = GetDlgItem(hwnd, kIdMode)) MoveWindow(m, M, h - M - kFooterH, w - 2 * M, kFooterH, TRUE);
}

/// 页脚 mode 行（**S2b：缩为单行小字**，三词级 + 省略号兜底）。
void SetModeLine(PluginGui* gui) {
  if (!gui || !gui->hwnd) return;
  const char* line = "mode: embedded";
  if (gui->is_floating) {
    line = "mode: floating";
  } else if (!gui->parent) {
    line = "mode: embedded (waiting)";
  }
  SetDlgItemTextA(static_cast<HWND>(gui->hwnd), kIdMode, line);
}

/// **S2b 字体**：CreateFont Segoe UI；失败回退系统 `DEFAULT_GUI_FONT`（stock，不得 delete）。
HFONT MakeFont(int point_size, bool* is_stock) {
  HFONT f = CreateFontA(-MulDiv(point_size, 96, 72), 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE,
                         DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS,
                         CLEARTYPE_QUALITY, DEFAULT_PITCH | FF_DONTCARE, "Segoe UI");
  if (!f) {
    if (is_stock) *is_stock = true;
    return static_cast<HFONT>(GetStockObject(DEFAULT_GUI_FONT));
  }
  return f;
}

void ApplyFont(HWND control, void* font) {
  if (control && font) SendMessageA(control, WM_SETFONT, reinterpret_cast<WPARAM>(font), TRUE);
}

/// 数值标签：归一化（0..1，照 CC 现行"线性"口径）+ 原始 CC 值（0..127）。
void SetKnobValueText(PluginGui* gui, int idx, int raw) {
  if (!gui || !gui->hwnd || idx < 0 || idx >= gui->knob_count) return;
  char buf[64];
  std::snprintf(buf, sizeof(buf), "%.3f (%d)", raw / 127.0, raw);
  SetDlgItemTextA(static_cast<HWND>(gui->hwnd), kIdKnobValueBase + idx, buf);
}

/// 把滑条位置与数值标签设成给定原始 CC 值（0..127）。
void ApplyKnobRaw(PluginGui* gui, int idx, int raw) {
  if (!gui || !gui->hwnd || idx < 0 || idx >= gui->knob_count) return;
  if (raw < 0) raw = 0;
  if (raw > 127) raw = 127;
  if (HWND tb = GetDlgItem(static_cast<HWND>(gui->hwnd), kIdKnobTrackBase + idx))
    SendMessageA(tb, TBM_SETPOS, TRUE, raw);
  SetKnobValueText(gui, idx, raw);
}

/// 定时刷新：把"最近自持 CC 值"（含宿主手发的 MIDI CC）反映到滑条与标签。
/// 正在拖动的滑条不回写位置，避免与用户的手指打架。
void RefreshAllKnobs(PluginGui* gui) {
  if (!gui || !gui->hwnd || !gui->controls_created) return;
  for (int i = 0; i < gui->knob_count; ++i) {
    if (gui->dragging) continue;
    int32_t raw = -1;
    if (PluginGui::LastCc(gui, gui->knobs[i].cc, &raw)) {
      ApplyKnobRaw(gui, i, raw);
    } else if (HWND tb = GetDlgItem(static_cast<HWND>(gui->hwnd), kIdKnobTrackBase + i)) {
      const int pos = static_cast<int>(SendMessageA(tb, TBM_GETPOS, 0, 0));
      SetKnobValueText(gui, i, pos);
    }
  }
}

/// **S3**：状态区刷新（**只读插件自持值**；零文件 I/O / 零锁 / 零阻塞 / 零分配）。
///
/// 判定（逐字对应 docs/07 §11.7 的字段语义表）：
///   · `off`  = 共享内存未打开（本次会话还没 activate / 创建失败）；
///   · `live` = shm 开 + 引擎心跳新鲜 + 最近 1.5 s 有"有声块"推进 + 最近 2 s 在演奏
///              （有键按住，或刚起音）；
///   · `idle` = 其余（引擎空闲退出/被杀、宿主停止供块、只是没在弹）。
/// 数据全部来自 `status_fn`（plugin.cpp：只读原子），**不查询引擎、不解析新协议**（Q4 裁定）。
int64_t UiNowMs() {
  return std::chrono::duration_cast<std::chrono::milliseconds>(
             std::chrono::steady_clock::now().time_since_epoch()).count();
}

void RefreshStatus(PluginGui* gui) {
  if (!gui || !gui->status_created || !gui->status_fn) return;
  GuiStatus st{};
  gui->status_fn(gui->status_ctx, &st);   // 只读自持值（原子/锁自由）
  const int64_t now = UiNowMs();
  if (st.audio_blocks != gui->status_prev_blocks) {
    gui->status_prev_blocks = st.audio_blocks;
    gui->status_last_audio_ms = now;
  }
  if (st.notes_on != gui->status_prev_notes_on) {
    gui->status_prev_notes_on = st.notes_on;
    gui->status_last_note_ms = now;
  }
  if (st.active_notes > 0) gui->status_last_note_ms = now;   // 持续按住 = 持续在演奏
  const bool audio_recent = gui->status_last_audio_ms != 0 &&
                            now - gui->status_last_audio_ms <= kStatusAudioWindowMs;
  const bool note_recent = gui->status_last_note_ms != 0 &&
                           now - gui->status_last_note_ms <= kStatusNoteTailMs;
  const char* engine = "off";
  if (st.shm_open) engine = (st.engine_alive && audio_recent && note_recent) ? "live" : "idle";

  char buf[192];
  std::snprintf(buf, sizeof(buf), "engine: %s | lyrics: %u | CC %d/%d/%d/%d | xruns: %llu", engine,
                st.lyrics, static_cast<int>(st.knob_cc[0]), static_cast<int>(st.knob_cc[1]),
                static_cast<int>(st.knob_cc[2]), static_cast<int>(st.knob_cc[3]),
                static_cast<unsigned long long>(st.xruns));
  SetDlgItemTextA(static_cast<HWND>(gui->hwnd), kIdStatus, buf);
}

/// 通知宿主"浮窗被用户关了"（CLAP `clap_host_gui.closed`；只有 floating 有意义）。
void NotifyHostClosed(PluginGui* gui, bool was_destroyed) {
  if (!gui || !gui->host || !gui->host->get_extension) return;
  const auto* hg =
      static_cast<const clap_host_gui_t*>(gui->host->get_extension(gui->host, CLAP_EXT_GUI));
  if (hg && hg->closed) hg->closed(gui->host, was_destroyed);
}

LRESULT CALLBACK GuiWndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
  auto* gui = reinterpret_cast<PluginGui*>(GetWindowLongPtrA(hwnd, GWLP_USERDATA));
  switch (msg) {
    case WM_NCCREATE: {
      const auto* cs = reinterpret_cast<const CREATESTRUCTA*>(lp);
      SetWindowLongPtrA(hwnd, GWLP_USERDATA,
                        reinterpret_cast<LONG_PTR>(cs ? cs->lpCreateParams : nullptr));
      return TRUE;
    }
    case WM_SIZE:
      LayoutChildren(gui);
      return 0;
    case WM_HSCROLL: {
      // **S2 控制链**：宿主拖动/键盘操作系统 TRACKBAR ⇒ 我们在这里把它翻译成**等效 CC**，
      // 入 P0 小环（UI→音频线程），由音频线程调用既有 `PushCc`（零新增音路）。
      // **S2c-0**：同一动作点还把 `PARAM_VALUE` + 拖动起止手势交给出站环（宿主自动化
      // / FL 的 Last tweaked 才有目标）；并请宿主 `params.flush()`（CLAP params.h 场景 III）。
      if (!gui || !gui->controls_created) break;
      HWND track = reinterpret_cast<HWND>(lp);
      if (!track) break;
      const int idx = GetDlgCtrlID(track) - kIdKnobTrackBase;
      if (idx < 0 || idx >= gui->knob_count) break;
      const int code = LOWORD(wp);
      const int pos = static_cast<int>(SendMessageA(track, TBM_GETPOS, 0, 0));
      const int32_t cc = gui->knobs[idx].cc;
      const uint32_t param = gui->knobs[idx].param;
      // 拖动**起止边沿**：TB_THUMBTRACK 首次 = 手势开始；TB_ENDTRACK = 手势结束。
      // 必须有这个包裹 —— CLAP params.h 场景 III 明示"用户调节时要标出 gesture"。
      const bool gesture_begin = (code == TB_THUMBTRACK && !gui->dragging);
      const bool gesture_end = (code == TB_ENDTRACK && gui->dragging);
      if (code == TB_THUMBTRACK) gui->dragging = true;
      if (code == TB_ENDTRACK) gui->dragging = false;
      // **去重/合并（U-5）**：值没变就不发（`TB_ENDTRACK` 与 `TB_THUMBTRACK` 同值 ⇒ 只发一次；
      // 拖动时也只有真正跨格才发）⇒ 事件环不会被拖动刷爆。
      const bool changed = pos != gui->last_sent[idx];
      if (gesture_begin) gui->EmitParam(param, 0.0, 1);   // GESTURE_BEGIN
      if (changed) {
        gui->last_sent[idx] = pos;
        const float value = static_cast<float>(pos) / 127.0f;
        PluginGui::NoteCc(gui, cc, value);  // 本地回显（显示）
        gui->EmitParam(param, value, 0);    // S2c-0：PARAM_VALUE 出站（process/flush 发出）
        gui->PushCcCommand(cc, value);      // P0：交给音频线程 → 既有 PushCc
      }
      if (gesture_end) gui->EmitParam(param, 0.0, 2);     // GESTURE_END
      SetKnobValueText(gui, idx, pos);
      // 只在真的产生了事件时请求 flush（避免空转）。主线程调用，符合 CLAP 线程标注。
      if (gesture_begin || changed || gesture_end) GuiRequestHostFlush(gui);
      return 0;
    }
    case WM_MEASUREITEM: {
      // **S4**：歌词列表 = LBS_OWNERDRAWFIXED（固定行高；8pt 小字）。
      auto* mis = reinterpret_cast<MEASUREITEMSTRUCT*>(lp);
      if (mis && mis->CtlID == static_cast<UINT>(kGuiLyricsId)) {
        mis->itemHeight = static_cast<UINT>(kGuiLyricsRowH);
        return TRUE;
      }
      return DefWindowProcA(hwnd, msg, wp, lp);
    }
    case WM_DRAWITEM: {
      // **S4**：自绘歌词行（暗底 + 选中系统高亮；`DT_END_ELLIPSIS` 防长词溢出）。
      auto* dis = reinterpret_cast<DRAWITEMSTRUCT*>(lp);
      if (!gui || !dis || dis->CtlID != static_cast<UINT>(kGuiLyricsId)) {
        return DefWindowProcA(hwnd, msg, wp, lp);
      }
      if (dis->itemID == static_cast<UINT>(-1)) return TRUE;
      wchar_t text[256]{};
      SendMessageW(dis->hwndItem, LB_GETTEXT, static_cast<WPARAM>(dis->itemID),
                   reinterpret_cast<LPARAM>(text));
      const bool sel = (dis->itemState & ODS_SELECTED) != 0;
      HBRUSH bg = sel ? GetSysColorBrush(COLOR_HIGHLIGHT)
                      : static_cast<HBRUSH>(gui->brush_bg);
      FillRect(dis->hDC, &dis->rcItem, bg);
      SetBkMode(dis->hDC, TRANSPARENT);
      SetTextColor(dis->hDC, sel ? GetSysColor(COLOR_HIGHLIGHTTEXT) : kColText);
      HGDIOBJ old_font = SelectObject(dis->hDC, static_cast<HFONT>(gui->font_small));
      RECT rc = dis->rcItem;
      rc.left += 4;
      rc.right -= 2;
      DrawTextW(dis->hDC, text, -1, &rc,
                DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS | DT_NOPREFIX);
      SelectObject(dis->hDC, old_font);
      return TRUE;
    }
    case WM_COMMAND:
      // **S4**：歌词列表单击/键盘选择（`LBN_SELCHANGE`）⇒ 发下标选择 CC（P0 小环）。
      // 其它控件的 WM_COMMAND（本面板无）留给默认处理。
      if (gui && GuiLyricsOnCommand(gui, LOWORD(wp), HIWORD(wp))) return 0;
      return DefWindowProcA(hwnd, msg, wp, lp);
    case WM_TIMER:
      if (wp == kTimerRefresh) {
        RefreshAllKnobs(gui);
        RefreshStatus(gui);  // **S3**：状态区（只读自持值；provider 零 I/O）
        GuiLyricsRefresh(gui);  // **S4**：表版本变化才重建（稳态 = 一次原子读）
        FlushAudioLog(gui);  // **F-5**：主线程周期性排空音频线程日志环（音频线程零文件 I/O）
        // **S2c-0**：CC 入站镜像是由**音频线程**发出的；它只置位 pending（音频线程禁调
        // request_flush），由这里的主线程补一次请求（宿主未给扩展 ⇒ 静默跳过）。
        if (gui && gui->host_flush_pending.exchange(false, std::memory_order_acq_rel)) {
          GuiRequestHostFlush(gui);
        }
      }
      return 0;
    case WM_ERASEBKGND: {
      // **S2b**：自填暗色背景刷（不再依赖系统 COLOR_BTNFACE）。
      if (gui && gui->brush_bg) {
        RECT rc{};
        GetClientRect(hwnd, &rc);
        FillRect(reinterpret_cast<HDC>(wp), &rc, static_cast<HBRUSH>(gui->brush_bg));
      }
      return 1;
    }
    case WM_CTLCOLORSTATIC: {
      // **S2b 配色**：标签/数值/标题/页脚统一暗底 + 分档文字色；数值突出、页脚灰。
      if (!gui || !gui->brush_bg) break;
      HDC hdc = reinterpret_cast<HDC>(wp);
      const int id = GetDlgCtrlID(reinterpret_cast<HWND>(lp));
      SetBkMode(hdc, TRANSPARENT);
      COLORREF col = kColText;
      if (id >= kIdKnobValueBase && id < kIdKnobValueBase + kGuiKnobCount) {
        col = kColValue;
      } else if (id == kIdTitle) {
        col = kColTitle;
      } else if (id == kIdBuild || id == kIdMode) {
        col = kColMuted;
      }
      SetTextColor(hdc, col);
      return reinterpret_cast<LRESULT>(static_cast<HBRUSH>(gui->brush_bg));
    }
    case WM_CTLCOLORLISTBOX: {
      // **S4**：歌词列表空区/边框沿用 S2b 暗色（条目本身由 WM_DRAWITEM 自绘；
      // 列表子类另处理 WM_ERASEBKGND ⇒ 系统默认白底不出现）。
      if (!gui || !gui->brush_bg) break;   // 与 WM_CTLCOLORSTATIC 同形（极早期无刷时交默认）
      HDC hdc = reinterpret_cast<HDC>(wp);
      SetBkColor(hdc, kColBg);
      SetTextColor(hdc, kColText);
      return reinterpret_cast<LRESULT>(static_cast<HBRUSH>(gui->brush_bg));
    }
    case WM_CLOSE:
      // 用户关浮窗 = 隐藏（不销毁资源；资源只由 destroy() 释放）。
      ShowWindow(hwnd, SW_HIDE);
      if (gui) gui->visible = false;
      NotifyHostClosed(gui, false);
      return 0;
    default:
      return DefWindowProcA(hwnd, msg, wp, lp);
  }
}

HWND CreateStatic(HWND parent, int id, const char* text, DWORD extra_style) {
  return CreateWindowExA(0, "STATIC", text, WS_CHILD | WS_VISIBLE | extra_style, 0, 0, 10, 10,
                         parent, reinterpret_cast<HMENU>(static_cast<INT_PTR>(id)),
                         ModuleInstance(), nullptr);
}

/// **S2b**：静态文字统一加**省略号样式**（SS_ENDELLIPSIS）+ SS_NOPREFIX ⇒ 再不会截半字。
DWORD StaticStyle(bool right_align) {
  return (right_align ? SS_RIGHT : SS_LEFT) | SS_ENDELLIPSIS | SS_NOPREFIX;
}

/// **S2**：系统滑条（Common Controls `msctls_trackbar32`）。范围 = 原始 CC 0..127。
/// **S2b**：`TBS_HORZ|TBS_NOTICKS`（去刻度毛边）+ `TBM_SETPAGESIZE=1` + `TBM_SETTHUMBLENGTH=14`
/// ⇒ 拇指可到端点、观感更贴（**不杠自绘滑块**，本体仍走系统样式）。
HWND CreateTrackbar(HWND parent, int id, int pos) {
  HWND tb = CreateWindowExA(0, "msctls_trackbar32", "",
                            WS_CHILD | WS_VISIBLE | TBS_HORZ | TBS_NOTICKS, 0, 0, 10, 10, parent,
                            reinterpret_cast<HMENU>(static_cast<INT_PTR>(id)), ModuleInstance(),
                            nullptr);
  if (tb) {
    SendMessageA(tb, TBM_SETRANGE, TRUE, MAKELPARAM(0, 127));
    SendMessageA(tb, TBM_SETPAGESIZE, 0, 1);
    SendMessageA(tb, TBM_SETTHUMBLENGTH, 14, 0);
    if (pos < 0) pos = 0;
    if (pos > 127) pos = 127;
    SendMessageA(tb, TBM_SETPOS, TRUE, pos);
  }
  return tb;
}

/// 释放本实例建的 GDI 资源（背景刷 + 两个字体；stock 字体不删）。幂等。
/// **S2b 对账**：逐条记 `DeleteObject` 成败（CreateFont/CreateSolidBrush ↔ DeleteObject）。
void DestroyGuiResources(PluginGui* gui) {
  if (!gui) return;
  const bool any = gui->brush_bg || gui->font_main || gui->font_small;
  int deleted = 0;
  int failed = 0;
  auto del = [&](const char* name, void* obj, bool stock) {
    if (!obj || stock) return;  // stock 对象（DEFAULT_GUI_FONT）不删
    if (DeleteObject(static_cast<HGDIOBJ>(obj))) {
      ++deleted;
    } else {
      ++failed;
      GuiLog("[plugin] gui: **DeleteObject 失败** %s=%p err=%lu", name, obj, GetLastError());
    }
  };
  del("font9", gui->font_main, gui->font_main_stock);
  del("font8", gui->font_small, gui->font_small_stock);
  del("brush", gui->brush_bg, false);
  if (any) {
    GuiLog("[plugin] gui: 外观资源 destroy：DeleteObject 成功 %d / 失败 %d（字体 <-> 刷全释放）",
           deleted, failed);
  }
  gui->font_main = nullptr;
  gui->font_small = nullptr;
  gui->font_main_stock = false;
  gui->font_small_stock = false;
  gui->brush_bg = nullptr;
}

/// create/destroy 共用的销毁路径（幂等）。
void DestroyGui(PluginGui* gui) {
  if (!gui) return;
  FlushAudioLog(gui);  // **F-5**：窗口还在时把音频线程环里的诊断落盘（随后不再有主线程泵）
  if (gui->hwnd) {
    if (gui->timer_id) {
      KillTimer(static_cast<HWND>(gui->hwnd), kTimerRefresh);
      gui->timer_id = 0;
    }
    DestroyWindow(static_cast<HWND>(gui->hwnd));  // 子控件（TRACKBAR/STATIC）随父窗一并销毁
    gui->hwnd = nullptr;
  }
  if (gui->class_name[0]) {
    UnregisterClassA(gui->class_name, static_cast<HINSTANCE>(gui->hinstance));
    gui->class_name[0] = '\0';
  }
  DestroyGuiResources(gui);  // **S2b**：DeleteObject 背景刷/字体（stock 不删）⇒ GDI 净增 0
  GuiLyricsReset(gui);       // **S4**：列表随父窗销毁；清 UI 私有状态（选中/行数/版本哨兵）
  gui->parent = nullptr;
  gui->created = false;
  gui->visible = false;
  gui->controls_created = false;
  gui->status_created = false;
  gui->dragging = false;
  gui->status_prev_blocks = 0;
  gui->status_prev_notes_on = 0;
  gui->status_last_audio_ms = 0;
  gui->status_last_note_ms = 0;
  for (int i = 0; i < kGuiKnobCount; ++i) gui->last_sent[i] = -1;
}

#endif  // _WIN32

// ---------------------------------------------------------------------------
// clap_plugin_gui_t 回调
// ---------------------------------------------------------------------------

bool GuiIsApiSupported(const clap_plugin_t*, const char* api, bool is_floating) {
  // 空 api（或空串）只可能出现在 floating 情形。
  const bool ok = (api == nullptr || api[0] == '\0')
                      ? is_floating
                      : (std::strcmp(api, CLAP_WINDOW_API_WIN32) == 0);
  // **U1 实测探针**：宿主每次询问都记下来，owner 在 FL 里能直接看到它选了什么。
  GuiLog("[plugin] gui: is_api_supported(api=%s, is_floating=%d) -> %d",
         api ? api : "(null)", is_floating ? 1 : 0, ok ? 1 : 0);
  return ok;
}

bool GuiGetPreferredApi(const clap_plugin_t*, const char** api, bool* is_floating) {
  if (api) *api = CLAP_WINDOW_API_WIN32;
  if (is_floating) *is_floating = false;  // 偏好嵌入；宿主不采信时会退到 floating
  return true;
}

bool GuiCreate(const clap_plugin_t* plugin, const char* api, bool is_floating) {
  PluginGui* gui = GuiOf(plugin);
  if (!gui) return false;
#ifndef _WIN32
  (void)api;
  (void)is_floating;
  GuiLog("[plugin] gui: create 在非 win32 平台未实现 -> false");
  return false;
#else
  if (gui->created) {
    GuiLog("[plugin] gui: create 重复调用（已创建，忽略）");
    return true;
  }
  if (api && api[0] && std::strcmp(api, CLAP_WINDOW_API_WIN32) != 0) {
    GuiLog("[plugin] gui: create 拒绝非 win32 的 api=%s", api);
    return false;
  }

  gui->is_floating = is_floating;
  gui->scale = 1.0;
  gui->width = kGuiWidth;
  gui->height = kGuiHeight;
  gui->hinstance = ModuleInstance();

  // **S2**：用户控件（TRACKBAR）属 Common Controls，先初始化（幂等）。
  if (!gui->comctl_ready) {
    INITCOMMONCONTROLSEX icc{};
    icc.dwSize = sizeof(icc);
    icc.dwICC = ICC_BAR_CLASSES;
    if (InitCommonControlsEx(&icc)) {
      gui->comctl_ready = true;
    } else {
      GuiLog("[plugin] gui: InitCommonControlsEx 失败 err=%lu（滑条可能无法创建）", GetLastError());
    }
  }

  const DWORD gdi_before = GdiObjectCount();

  // **S2b 外观资源**：暗色背景刷 + 两个字体（9pt 正文 / 8pt 小字）。create 建 3 个 GDI 对象，
  // destroy 由 `DestroyGuiResources` 释放 ⇒ GDI 净增 0（对账见报告）。
  gui->brush_bg = CreateSolidBrush(kColBg);
  if (!gui->brush_bg) GuiLog("[plugin] gui: CreateSolidBrush 失败 err=%lu", GetLastError());
  gui->font_main = MakeFont(9, &gui->font_main_stock);
  gui->font_small = MakeFont(8, &gui->font_small_stock);
  GuiLog("[plugin] gui: 外观资源 create  brush=%p font9=%p(stock=%d) font8=%p(stock=%d)",
         gui->brush_bg, gui->font_main, gui->font_main_stock ? 1 : 0, gui->font_small,
         gui->font_small_stock ? 1 : 0);

  std::snprintf(gui->class_name, sizeof(gui->class_name), "OuLiveGuiWnd_%lu_%u",
                static_cast<unsigned long>(GetCurrentProcessId()), g_class_seq++);
  WNDCLASSEXA wc{};
  wc.cbSize = sizeof(wc);
  wc.style = CS_HREDRAW | CS_VREDRAW;
  wc.lpfnWndProc = GuiWndProc;
  wc.hInstance = static_cast<HINSTANCE>(gui->hinstance);
  wc.hCursor = LoadCursorA(nullptr, IDC_ARROW);
  // **S2b**：**不用类背景刷** —— 背景改由 `WM_ERASEBKGND`/`WM_CTLCOLORSTATIC` 自填 `brush_bg`。
  // 为什么（本轮实测）：类背景刷一旦挂到 `WNDCLASS`，`DeleteObject(brush)` 恒返回 0（即使已
  // `UnregisterClass`）⇒ 句柄无法确认释放；自填刷则 `DeleteObject` 成功 ⇒ 对账干净。
  wc.hbrBackground = nullptr;
  wc.lpszClassName = gui->class_name;
  if (!RegisterClassExA(&wc)) {
    GuiLog("[plugin] gui: **RegisterClassEx 失败** err=%lu", GetLastError());
    gui->class_name[0] = '\0';
    DestroyGuiResources(gui);
    return false;
  }

  // embedded 先建 WS_POPUP 顶层窗，set_parent 再转 WS_CHILD（CLAP 的调用次序如此）。
  const DWORD style = is_floating ? (WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU | WS_MINIMIZEBOX)
                                  : (WS_POPUP | WS_CLIPSIBLINGS);
  HWND hwnd = CreateWindowExA(0, gui->class_name, "OpenUtauLive", style, CW_USEDEFAULT,
                              CW_USEDEFAULT, static_cast<int>(kGuiWidth),
                              static_cast<int>(kGuiHeight), nullptr, nullptr,
                              static_cast<HINSTANCE>(gui->hinstance), gui);
  if (!hwnd) {
    GuiLog("[plugin] gui: **CreateWindowEx 失败** err=%lu", GetLastError());
    UnregisterClassA(gui->class_name, static_cast<HINSTANCE>(gui->hinstance));
    gui->class_name[0] = '\0';
    DestroyGuiResources(gui);
    return false;
  }
  gui->hwnd = hwnd;

  // 顶部两行紧凑标题（**S2b 糙点 a**）：第一行名，第二行版本/build（小灰字）。
  // ASCII-only：CreateWindowExA 按 ANSI 代码页解释窄串，非 ASCII 会乱码。
  {
    HWND h_title = CreateStatic(hwnd, kIdTitle, "OpenUtauLive", StaticStyle(false));
    ApplyFont(h_title, gui->font_main);
    char build[128];
    std::snprintf(build, sizeof(build), "v0.1.0  -  build %s %s", __DATE__, __TIME__);
    HWND h_build = CreateStatic(hwnd, kIdBuild, build, StaticStyle(false));
    ApplyFont(h_build, gui->font_small);
  }

  // **S2 四旋钮**：系统 TRACKBAR + 静文字短名/数值。**S2b**：统一省略号样式 + 字号；标签形制
  // `tension (1)`（**糙点 b**：CC 号短注、四行齐）。
  for (int i = 0; i < gui->knob_count; ++i) {
    const GuiKnob& k = gui->knobs[i];
    char name[64];
    std::snprintf(name, sizeof(name), "%s (%d)", KnobName(k.param), static_cast<int>(k.cc));
    HWND h_label = CreateStatic(hwnd, kIdKnobNameBase + i, name, StaticStyle(true));
    ApplyFont(h_label, gui->font_main);
    int pos = static_cast<int>(k.default_value * 127.0 + 0.5);
    CreateTrackbar(hwnd, kIdKnobTrackBase + i, pos);
    HWND h_value = CreateStatic(hwnd, kIdKnobValueBase + i, "", StaticStyle(true));
    ApplyFont(h_value, gui->font_main);
    SetKnobValueText(gui, i, pos);
  }

  // **S4 歌词表**：右栏系统 LISTBOX（数据源 = 插件自持表；单击发下标选择 CC）。
  // 建控件 + 首帧填表（provider 只在版本变化时逐条取文本）。
  GuiLyricsCreate(gui, hwnd);

  // **S3 状态区**：页脚正上方一行小字（engine / lyrics / CC / xruns）。**只读显示**，
  // 数据由 plugin.cpp 的 provider 提供（插件自持值；零协议新增）。
  HWND h_status = CreateStatic(hwnd, kIdStatus, "", StaticStyle(false));
  ApplyFont(h_status, gui->font_small);
  gui->status_created = h_status != nullptr;

  HWND h_mode = CreateStatic(hwnd, kIdMode, "", StaticStyle(false));
  ApplyFont(h_mode, gui->font_small);
  gui->controls_created = gui->knob_count > 0;
  SetModeLine(gui);
  LayoutChildren(gui);
  RefreshStatus(gui);   // 首帧即有内容（不等第一次 WM_TIMER）

  // 定时刷新自持 CC 显示（宿主手发 MIDI CC 也经 `PushCc` 进镜像 ⇒ 滑条会跟随）。
  // **F-5**：同一 WM_TIMER 也是音频线程日志环的主线程排空点（音频线程零文件 I/O）。
  // **S3**：状态区与旋钮共用这一个 120 ms 定时器（统一刷新，不新增定时器）。
  // **S4**：歌词列表也挂在同一 tick（版本未变 ⇒ 零成本）。
  if (gui->controls_created || gui->status_created || gui->lyrics_created) {
    gui->timer_id = SetTimer(hwnd, kTimerRefresh, kRefreshMs, nullptr);
  }

  gui->created = true;
  GuiLog("[plugin] gui: create OK (is_floating=%d, hwnd=%p, knobs=%d, class=%s, GDI %lu)",
         is_floating ? 1 : 0, gui->hwnd, gui->knob_count, gui->class_name,
         static_cast<unsigned long>(GdiObjectCount() - gdi_before));
  return true;
#endif
}

void GuiDestroy(const clap_plugin_t* plugin) {
  PluginGui* gui = GuiOf(plugin);
  if (!gui || !gui->created) return;
#ifdef _WIN32
  const DWORD gdi_before = GdiObjectCount();
  DestroyGui(gui);
  GuiLog("[plugin] gui: destroy OK (GDI delta=%ld)", static_cast<long>(GdiObjectCount()) -
                                                         static_cast<long>(gdi_before));
#else
  gui->created = false;
#endif
}

bool GuiSetScale(const clap_plugin_t* plugin, double scale) {
  PluginGui* gui = GuiOf(plugin);
  if (gui) gui->scale = scale;
  // win32 用物理像素；S1/S2 固定 1.0 缩放、不自绘 ⇒ 不改变任何东西（诚实返回 false）。
  GuiLog("[plugin] gui: set_scale(%g) 忽略（固定 1.0；U2/U3 留后续批）", scale);
  return false;
}

bool GuiGetSize(const clap_plugin_t* plugin, uint32_t* width, uint32_t* height) {
  const PluginGui* gui = GuiOf(plugin);
  if (width) *width = gui && gui->width ? gui->width : kGuiWidth;
  if (height) *height = gui && gui->height ? gui->height : kGuiHeight;
  return true;
}

bool GuiCanResize(const clap_plugin_t*) { return false; }

bool GuiGetResizeHints(const clap_plugin_t*, clap_gui_resize_hints_t* hints) {
  if (hints) std::memset(hints, 0, sizeof(*hints));
  return false;  // 不可缩放（MVP；U2 未查证项）
}

bool GuiAdjustSize(const clap_plugin_t*, uint32_t*, uint32_t*) {
  return false;  // 不可缩放
}

bool GuiSetSize(const clap_plugin_t* plugin, uint32_t width, uint32_t height) {
  PluginGui* gui = GuiOf(plugin);
  if (!gui || !gui->hwnd || width == 0 || height == 0) return false;
#ifdef _WIN32
  gui->width = width;
  gui->height = height;
  MoveWindow(static_cast<HWND>(gui->hwnd), 0, 0, static_cast<int>(width),
             static_cast<int>(height), TRUE);
  GuiLog("[plugin] gui: set_size(%u x %u) OK", width, height);
  return true;
#else
  return false;
#endif
}

bool GuiSetParent(const clap_plugin_t* plugin, const clap_window_t* window) {
  PluginGui* gui = GuiOf(plugin);
  if (!gui || !gui->hwnd || gui->is_floating) return false;
  if (!window || !window->api || std::strcmp(window->api, CLAP_WINDOW_API_WIN32) != 0 ||
      !window->win32) {
    GuiLog("[plugin] gui: set_parent 拒绝非法窗口（api=%s）", window && window->api ? window->api : "(null)");
    return false;
  }
#ifdef _WIN32
  HWND parent = static_cast<HWND>(window->win32);
  HWND self_hwnd = static_cast<HWND>(gui->hwnd);
  // WS_POPUP -> WS_CHILD 后再 SetParent（CLAP 文档的嵌入次序）。
  const LONG_PTR old_style = GetWindowLongPtrA(self_hwnd, GWL_STYLE);
  const LONG_PTR new_style =
      (old_style & ~static_cast<LONG_PTR>(WS_POPUP)) | static_cast<LONG_PTR>(WS_CHILD);
  SetWindowLongPtrA(self_hwnd, GWL_STYLE, new_style);
  SetLastError(ERROR_SUCCESS);
  SetParent(self_hwnd, parent);
  // **S1 终审②修正**：`SetParent` 的返回值在"原父窗为空"时也是 NULL，不能用 `!ret` 判失败；
  // 权威判据 = `GetParent() == parent`。**失败 ⇒ 回滚已改的窗口样式**（不留半改状态）。
  if (GetParent(self_hwnd) != parent) {
    const DWORD err = GetLastError();
    SetWindowLongPtrA(self_hwnd, GWL_STYLE, old_style);
    GuiLog("[plugin] gui: **SetParent 失败** err=%lu ⇒ 已回滚窗口样式", err);
    return false;
  }
  gui->parent = parent;
  RECT rc{};
  if (GetClientRect(parent, &rc)) {
    gui->width = rc.right > 0 ? static_cast<uint32_t>(rc.right) : gui->width;
    gui->height = rc.bottom > 0 ? static_cast<uint32_t>(rc.bottom) : gui->height;
    MoveWindow(self_hwnd, 0, 0, static_cast<int>(gui->width), static_cast<int>(gui->height), TRUE);
  }
  LayoutChildren(gui);
  SetModeLine(gui);
  GuiLog("[plugin] gui: set_parent OK (parent=%p) ⇒ **embedded**（U1 定案）", gui->parent);
  return true;
#else
  return false;
#endif
}

bool GuiSetTransient(const clap_plugin_t* plugin, const clap_window_t* window) {
  PluginGui* gui = GuiOf(plugin);
  if (!gui || !gui->hwnd || !gui->is_floating) return false;
#ifdef _WIN32
  if (window && window->api && std::strcmp(window->api, CLAP_WINDOW_API_WIN32) == 0 &&
      window->win32) {
    gui->parent = window->win32;
    SetWindowLongPtrA(static_cast<HWND>(gui->hwnd), GWLP_HWNDPARENT,
                      reinterpret_cast<LONG_PTR>(window->win32));
  }
  SetModeLine(gui);
  GuiLog("[plugin] gui: set_transient OK (owner=%p) ⇒ **floating**（U1 探针）", gui->parent);
  return true;
#else
  return false;
#endif
}

void GuiSuggestTitle(const clap_plugin_t* plugin, const char* title) {
  PluginGui* gui = GuiOf(plugin);
  if (!gui || !title) return;
  std::snprintf(gui->title, sizeof(gui->title), "%s", title);
#ifdef _WIN32
  if (gui->hwnd) SetWindowTextA(static_cast<HWND>(gui->hwnd), title);
#endif
}

bool GuiShow(const clap_plugin_t* plugin) {
  PluginGui* gui = GuiOf(plugin);
  if (!gui || !gui->hwnd) return false;
#ifdef _WIN32
  ShowWindow(static_cast<HWND>(gui->hwnd), SW_SHOW);
  if (gui->is_floating) {
    SetForegroundWindow(static_cast<HWND>(gui->hwnd));
  }
  gui->visible = true;
  GuiLog("[plugin] gui: show OK");
  return true;
#else
  return false;
#endif
}

bool GuiHide(const clap_plugin_t* plugin) {
  PluginGui* gui = GuiOf(plugin);
  if (!gui || !gui->hwnd) return false;
#ifdef _WIN32
  ShowWindow(static_cast<HWND>(gui->hwnd), SW_HIDE);
  gui->visible = false;
  GuiLog("[plugin] gui: hide OK");
  return true;
#else
  return false;
#endif
}

const clap_plugin_gui_t kGuiExt = {
    GuiIsApiSupported, GuiGetPreferredApi, GuiCreate,      GuiDestroy,   GuiSetScale,
    GuiGetSize,        GuiCanResize,      GuiGetResizeHints, GuiAdjustSize, GuiSetSize,
    GuiSetParent,      GuiSetTransient,   GuiSuggestTitle,  GuiShow,      GuiHide,
};

}  // namespace

/// **S4**：跨文件（`plugin_gui_lyrics.cpp`）用的主线程日志入口（等价 `GuiLog`，非匿名命名空间）。
void GuiLogf(const char* format, ...) {
  if (!g_log_fn) return;
  char buf[512];
  va_list args;
  va_start(args, format);
  std::vsnprintf(buf, sizeof(buf), format, args);
  va_end(args);
  g_log_fn("%s", buf);
}

#ifdef _WIN32
void GuiRelayout(PluginGui* gui) {
  if (gui && gui->hwnd) LayoutChildren(gui);
}
#else
void GuiRelayout(PluginGui*) {}
#endif

void GuiInstall(GuiStateFn state_fn, GuiLogFn log_fn) {
  g_state_fn = state_fn;
  g_log_fn = log_fn;
}

void GuiSetKnobs(PluginGui* gui, const GuiKnob* knobs, int count) {
  if (!gui) return;
  if (count < 0) count = 0;
  if (count > kGuiKnobCount) count = kGuiKnobCount;
  gui->knob_count = count;
  for (int i = 0; i < kGuiKnobCount; ++i) {
    gui->knobs[i] = (i < count && knobs) ? knobs[i] : GuiKnob{};
    if (i >= count) gui->knobs[i].cc = -1;
    gui->last_sent[i] = -1;   // 换绑（[bind] knobs / 状态载入）后重新允许发送
  }
#ifdef _WIN32
  // 控件已建（运行中换绑）⇒ 立即刷新标签里的 CC 号，不必等重开面板。
  if (gui->hwnd && gui->controls_created) {
    for (int i = 0; i < gui->knob_count; ++i) {
      char name[64];
      std::snprintf(name, sizeof(name), "%s (%d)", KnobName(gui->knobs[i].param),
                    static_cast<int>(gui->knobs[i].cc));
      SetDlgItemTextA(static_cast<HWND>(gui->hwnd), kIdKnobNameBase + i, name);
    }
  }
  // **S3**：状态区的绑定摘要同源刷新（`CC 1/11/2/4` ⇒ 换绑后立即变）。
  if (gui->hwnd && gui->status_created) RefreshStatus(gui);
#endif
}

const clap_plugin_gui_t* GuiExtensionTable() { return &kGuiExt; }

void GuiSetStatusProvider(PluginGui* gui, void* ctx, GuiStatusFn fn) {
  if (!gui) return;
  gui->status_ctx = ctx;
  gui->status_fn = fn;
}

void GuiRelease(PluginGui* gui) {
#ifdef _WIN32
  if (gui && gui->created) {
    GuiLog("[plugin] gui: GuiRelease 兜底清理（宿主未调 destroy）");
    DestroyGui(gui);
  }
#else
  if (gui) gui->created = false;
#endif
}

void GuiFlushLog(PluginGui* gui) {
#ifdef _WIN32
  FlushAudioLog(gui);
#else
  (void)gui;
#endif
}

void GuiRequestHostFlush(PluginGui* gui) {
  if (!gui || !gui->host || !gui->host->get_extension) return;
  // 宿主 params 扩展（CLAP 1.x 六元组）。多数宿主都会给；没有就跳过（失效安全）。
  const auto* hp =
      static_cast<const clap_host_params_t*>(gui->host->get_extension(gui->host, CLAP_EXT_PARAMS));
  if (!hp || !hp->request_flush) {
    gui->flush_unavailable.fetch_add(1, std::memory_order_relaxed);
    return;
  }
  hp->request_flush(gui->host);
  const uint64_t n = gui->flush_requests.fetch_add(1, std::memory_order_relaxed) + 1;
  if (n == 1) {
    GuiLog("[plugin] gui: 已请求宿主 params.flush()（clap_host_params.request_flush；后续仅计数）");
  }
}

}  // namespace oulive
