// K6 S1（可见窗）+ S2（四旋钮控制面）—— `clap.gui` / win32 原生 HWND。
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
//
// 线程：全部回调都是 CLAP `[main-thread]`；窗口过程由宿主（FL/Fruity Wrapper）的
// 窗口泵派发。本文件**从不**直接写事件环、**从不**触碰音频线程 / shm / rack（S1/S2 线程纪律）。
#include "plugin_gui.h"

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
// **S2 基础尺寸 ~320×200**（派发文本）；宿主不发 resize 就固定用这个尺寸。
constexpr uint32_t kGuiWidth = 320;
constexpr uint32_t kGuiHeight = 200;

// 控件 id
constexpr int kIdTitle = 1001;
constexpr int kIdMode = 1003;              // 诊断行（embedded/floating）
constexpr int kIdKnobNameBase = 1100;      // 1100..1103
constexpr int kIdKnobValueBase = 1110;     // 1110..1113
constexpr int kIdKnobTrackBase = 1120;     // 1120..1123
constexpr UINT_PTR kTimerRefresh = 1;      // WM_TIMER：定时刷新自持 CC 显示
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

/// 让"标题 / 四旋钮行 / 模式行"跟随客户区宽度重排（embedded 下宿主会改尺寸）。
void LayoutChildren(PluginGui* gui) {
  if (!gui || !gui->hwnd) return;
  HWND hwnd = static_cast<HWND>(gui->hwnd);
  RECT rc{};
  GetClientRect(hwnd, &rc);
  const int w = rc.right > 16 ? rc.right : 16;
  const int h = rc.bottom > 16 ? rc.bottom : 16;

  const int title_h = 20;
  const int mode_h = 16;
  const int top = 6 + title_h + 6;              // 标题之下
  const int bottom = 4 + mode_h + 4;            // 模式行之上
  if (HWND t = GetDlgItem(hwnd, kIdTitle)) MoveWindow(t, 8, 6, w - 16, title_h, TRUE);

  const int rows = gui->knob_count > 0 ? gui->knob_count : 0;
  if (rows > 0) {
    int avail = h - top - bottom;
    if (avail < rows * 28) avail = rows * 28;
    const int row_h = avail / rows;
    const int val_w = 68;
    const int name_w = 124;
    const int track_x = 8 + name_w + 4;
    int track_w = w - track_x - val_w - 8;
    if (track_w < 40) track_w = 40;
    for (int i = 0; i < rows; ++i) {
      const int y = top + i * row_h;
      const int cy = y + (row_h - 20) / 2;
      if (HWND n = GetDlgItem(hwnd, kIdKnobNameBase + i))
        MoveWindow(n, 8, cy, name_w, 18, TRUE);
      if (HWND v = GetDlgItem(hwnd, kIdKnobValueBase + i))
        MoveWindow(v, w - val_w - 4, cy, val_w, 18, TRUE);
      if (HWND tb = GetDlgItem(hwnd, kIdKnobTrackBase + i))
        MoveWindow(tb, track_x, y + (row_h - 24) / 2, track_w, 24, TRUE);
    }
  }
  if (HWND m = GetDlgItem(hwnd, kIdMode)) MoveWindow(m, 8, h - mode_h - 4, w - 16, mode_h, TRUE);
}

void SetModeLine(PluginGui* gui) {
  if (!gui || !gui->hwnd) return;
  char line[160];
  if (gui->is_floating) {
    std::snprintf(line, sizeof(line), "mode: floating (owner %p)", gui->parent);
  } else if (gui->parent) {
    std::snprintf(line, sizeof(line), "mode: embedded (parent %p)", gui->parent);
  } else {
    std::snprintf(line, sizeof(line), "mode: embedded (waiting for set_parent)");
  }
  SetDlgItemTextA(static_cast<HWND>(gui->hwnd), kIdMode, line);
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
      if (!gui || !gui->controls_created) break;
      HWND track = reinterpret_cast<HWND>(lp);
      if (!track) break;
      const int idx = GetDlgCtrlID(track) - kIdKnobTrackBase;
      if (idx < 0 || idx >= gui->knob_count) break;
      const int code = LOWORD(wp);
      if (code == TB_THUMBTRACK) gui->dragging = true;
      if (code == TB_ENDTRACK) gui->dragging = false;
      const int pos = static_cast<int>(SendMessageA(track, TBM_GETPOS, 0, 0));
      const int32_t cc = gui->knobs[idx].cc;
      // **去重/合并（U-5）**：值没变就不发（`TB_ENDTRACK` 与 `TB_THUMBTRACK` 同值 ⇒ 只发一次；
      // 拖动时也只有真正跨格才发）⇒ 事件环不会被拖动刷爆。
      if (pos != gui->last_sent[idx]) {
        gui->last_sent[idx] = pos;
        const float value = static_cast<float>(pos) / 127.0f;
        PluginGui::NoteCc(gui, cc, value);  // 本地回显（显示）
        gui->PushCcCommand(cc, value);      // P0：交给音频线程 → 既有 PushCc
      }
      SetKnobValueText(gui, idx, pos);
      return 0;
    }
    case WM_TIMER:
      if (wp == kTimerRefresh) RefreshAllKnobs(gui);
      return 0;
    case WM_ERASEBKGND:
      return 1;  // 背景由窗口类画刷擦除；避免闪烁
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

/// **S2**：系统滑条（Common Controls `msctls_trackbar32`）。范围 = 原始 CC 0..127。
HWND CreateTrackbar(HWND parent, int id, int pos) {
  HWND tb = CreateWindowExA(0, "msctls_trackbar32", "",
                            WS_CHILD | WS_VISIBLE | TBS_HORZ | TBS_NOTICKS, 0, 0, 10, 10, parent,
                            reinterpret_cast<HMENU>(static_cast<INT_PTR>(id)), ModuleInstance(),
                            nullptr);
  if (tb) {
    SendMessageA(tb, TBM_SETRANGE, TRUE, MAKELPARAM(0, 127));
    if (pos < 0) pos = 0;
    if (pos > 127) pos = 127;
    SendMessageA(tb, TBM_SETPOS, TRUE, pos);
  }
  return tb;
}

/// create/destroy 共用的销毁路径（幂等）。
void DestroyGui(PluginGui* gui) {
  if (!gui) return;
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
  gui->parent = nullptr;
  gui->created = false;
  gui->visible = false;
  gui->controls_created = false;
  gui->dragging = false;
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

  std::snprintf(gui->class_name, sizeof(gui->class_name), "OuLiveGuiWnd_%lu_%u",
                static_cast<unsigned long>(GetCurrentProcessId()), g_class_seq++);
  WNDCLASSEXA wc{};
  wc.cbSize = sizeof(wc);
  wc.style = CS_HREDRAW | CS_VREDRAW;
  wc.lpfnWndProc = GuiWndProc;
  wc.hInstance = static_cast<HINSTANCE>(gui->hinstance);
  wc.hCursor = LoadCursorA(nullptr, IDC_ARROW);
  wc.hbrBackground = reinterpret_cast<HBRUSH>(static_cast<INT_PTR>(COLOR_BTNFACE + 1));
  wc.lpszClassName = gui->class_name;
  if (!RegisterClassExA(&wc)) {
    GuiLog("[plugin] gui: **RegisterClassEx 失败** err=%lu", GetLastError());
    gui->class_name[0] = '\0';
    return false;
  }

  // embedded 先建 WS_POPUP 顶层窗，set_parent 再转 WS_CHILD（CLAP 的调用次序如此）。
  const DWORD style = is_floating ? (WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU | WS_MINIMIZEBOX)
                                  : (WS_POPUP | WS_CLIPSIBLINGS);
  HWND hwnd = CreateWindowExA(0, gui->class_name, "OpenUtauLive - 4 knobs (S2)", style,
                              CW_USEDEFAULT, CW_USEDEFAULT, static_cast<int>(kGuiWidth),
                              static_cast<int>(kGuiHeight), nullptr, nullptr,
                              static_cast<HINSTANCE>(gui->hinstance), gui);
  if (!hwnd) {
    GuiLog("[plugin] gui: **CreateWindowEx 失败** err=%lu", GetLastError());
    UnregisterClassA(gui->class_name, static_cast<HINSTANCE>(gui->hinstance));
    gui->class_name[0] = '\0';
    return false;
  }
  gui->hwnd = hwnd;

  // 标题（ASCII-only：CreateWindowExA 按 ANSI 代码页解释窄串，非 ASCII 会乱码）。
  CreateStatic(hwnd, kIdTitle, "OpenUtauLive - tension / breathiness / voicing / gender", SS_LEFT);

  // **S2 四旋钮**：系统 TRACKBAR + 静文字短名/数值。**零 GDI 对象**（系统控件用默认字体/画刷）。
  for (int i = 0; i < gui->knob_count; ++i) {
    const GuiKnob& k = gui->knobs[i];
    char name[64];
    std::snprintf(name, sizeof(name), "%s (CC%d)", KnobName(k.param), k.cc);
    CreateStatic(hwnd, kIdKnobNameBase + i, name, SS_LEFT);
    int pos = static_cast<int>(k.default_value * 127.0 + 0.5);
    CreateTrackbar(hwnd, kIdKnobTrackBase + i, pos);
    CreateStatic(hwnd, kIdKnobValueBase + i, "", SS_LEFT);
    SetKnobValueText(gui, i, pos);
  }

  CreateStatic(hwnd, kIdMode, "", SS_LEFT);
  gui->controls_created = gui->knob_count > 0;
  SetModeLine(gui);
  LayoutChildren(gui);

  // 定时刷新自持 CC 显示（宿主手发 MIDI CC 也经 `PushCc` 进镜像 ⇒ 滑条会跟随）。
  if (gui->controls_created) gui->timer_id = SetTimer(hwnd, kTimerRefresh, kRefreshMs, nullptr);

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
  }
}

const clap_plugin_gui_t* GuiExtensionTable() { return &kGuiExt; }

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

}  // namespace oulive
