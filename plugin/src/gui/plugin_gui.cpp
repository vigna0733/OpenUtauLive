// K6 S1 —— 最小可见窗口的实现（`clap.gui` / win32 原生 HWND）。
// 设计轮报告 §6「S1 spike」落点；scope = **只有"看得见、关得上、不伤音路"**。
//
// 本文件只做三件事：
//   ① 实现 `clap_plugin_gui_t` 的 15 个回调（embedded + floating 两条路径都实现，
//      宿主实际选哪条由日志揭示 —— 设计轮 U1 未查证项）；
//   ② 用**系统原生 STATIC 控件**显示静文字（标题 + build 版本行 + 模式行）——
//      **不创建任何 GDI 对象**（不 NewBrush/NewFont/CreateCompatibleDC），
//      所以反复开/关不会累积 GDI 句柄（S1-4）；
//   ③ 窗口类**即用即释放**：`create()` 里 `RegisterClassEx`、`destroy()` 里
//      `DestroyWindow` + `UnregisterClass`（不留下进程级窗口类）。
//
// 线程：全部回调都是 CLAP `[main-thread]`；窗口过程由宿主（FL/Fruity Wrapper）的
// 窗口泵派发。**零触碰**音频线程 / 事件环 / shm / rack（S1 线程纪律）。
#include "plugin_gui.h"

#include <cstdarg>
#include <cstdio>
#include <cstring>

#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#endif

namespace oulive {
namespace {

GuiStateFn g_state_fn = nullptr;
GuiLogFn g_log_fn = nullptr;

// 窗口类名唯一化用（同进程可有多实例；每个实例独占一个类 ⇒ 注销互不影响）。
unsigned g_class_seq = 0;

// 静态内容尺寸（MVP 固定 1.0 缩放、不可缩放；U2/U3 未查证项在 S1 之外）。
constexpr uint32_t kGuiWidth = 520;
constexpr uint32_t kGuiHeight = 168;

// 控件 id
constexpr int kIdTitle = 1001;
constexpr int kIdBuild = 1002;
constexpr int kIdMode = 1003;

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

/// 进程当前 GDI 句柄数（S1-4 证据：create/destroy 各打一次）。
DWORD GdiObjectCount() { return GetGuiResources(GetCurrentProcess(), GR_GDIOBJECTS); }

/// 让窗口内的静文字跟随客户区宽度重排（embedded 下宿主会改尺寸）。
void LayoutChildren(PluginGui* gui) {
  if (!gui || !gui->hwnd) return;
  HWND hwnd = static_cast<HWND>(gui->hwnd);
  RECT rc{};
  GetClientRect(hwnd, &rc);
  const int w = rc.right > 24 ? rc.right - 24 : 10;
  if (HWND t = GetDlgItem(hwnd, kIdTitle)) MoveWindow(t, 12, 14, w, 30, TRUE);
  if (HWND b = GetDlgItem(hwnd, kIdBuild)) MoveWindow(b, 12, 50, w, 20, TRUE);
  if (HWND m = GetDlgItem(hwnd, kIdMode)) MoveWindow(m, 12, 76, w, 20, TRUE);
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

/// create/destroy 共用的销毁路径（幂等）。
void DestroyGui(PluginGui* gui) {
  if (!gui) return;
  if (gui->hwnd) {
    DestroyWindow(static_cast<HWND>(gui->hwnd));  // 子控件随父窗一并销毁
    gui->hwnd = nullptr;
  }
  if (gui->class_name[0]) {
    UnregisterClassA(gui->class_name, static_cast<HINSTANCE>(gui->hinstance));
    gui->class_name[0] = '\0';
  }
  gui->parent = nullptr;
  gui->created = false;
  gui->visible = false;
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
  HWND hwnd = CreateWindowExA(0, gui->class_name, "OpenUtauLive[S1]", style, CW_USEDEFAULT,
                              CW_USEDEFAULT, static_cast<int>(kGuiWidth),
                              static_cast<int>(kGuiHeight), nullptr, nullptr,
                              static_cast<HINSTANCE>(gui->hinstance), gui);
  if (!hwnd) {
    GuiLog("[plugin] gui: **CreateWindowEx 失败** err=%lu", GetLastError());
    UnregisterClassA(gui->class_name, static_cast<HINSTANCE>(gui->hinstance));
    gui->class_name[0] = '\0';
    return false;
  }
  gui->hwnd = hwnd;

  // 静文字：标题 + build 版本行 + 模式行。**系统原生 STATIC，无自绘 ⇒ 零 GDI 对象**。
  CreateStatic(hwnd, kIdTitle, "OpenUtauLive[S1]", SS_LEFT);
  {
    char build[128];
    std::snprintf(build, sizeof(build), "build %s %s   (read-only UI - S1)", __DATE__,
                  __TIME__);
    CreateStatic(hwnd, kIdBuild, build, SS_LEFT);
  }
  CreateStatic(hwnd, kIdMode, "", SS_LEFT);
  SetModeLine(gui);

  gui->created = true;
  GuiLog("[plugin] gui: create OK (is_floating=%d, hwnd=%p, class=%s, GDI %lu)",
         is_floating ? 1 : 0, gui->hwnd, gui->class_name,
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
  // win32 用物理像素；S1 固定 1.0 缩放、不自绘 ⇒ 不改变任何东西（诚实返回 false）。
  GuiLog("[plugin] gui: set_scale(%g) 忽略（S1 固定 1.0；U2/U3 留后续批）", scale);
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
  // WS_POPUP -> WS_CHILD 后再 SetParent（CLAP 文档的嵌入次序）。
  LONG_PTR style = GetWindowLongPtrA(static_cast<HWND>(gui->hwnd), GWL_STYLE);
  style = (style & ~static_cast<LONG_PTR>(WS_POPUP)) | static_cast<LONG_PTR>(WS_CHILD);
  SetWindowLongPtrA(static_cast<HWND>(gui->hwnd), GWL_STYLE, style);
  if (!SetParent(static_cast<HWND>(gui->hwnd), parent)) {
    GuiLog("[plugin] gui: **SetParent 失败** err=%lu", GetLastError());
    return false;
  }
  gui->parent = parent;
  RECT rc{};
  if (GetClientRect(parent, &rc)) {
    gui->width = rc.right > 0 ? static_cast<uint32_t>(rc.right) : gui->width;
    gui->height = rc.bottom > 0 ? static_cast<uint32_t>(rc.bottom) : gui->height;
    MoveWindow(static_cast<HWND>(gui->hwnd), 0, 0, static_cast<int>(gui->width),
               static_cast<int>(gui->height), TRUE);
  }
  LayoutChildren(gui);
  SetModeLine(gui);
  GuiLog("[plugin] gui: set_parent OK (parent=%p) ⇒ **embedded**（U1 实测）", gui->parent);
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
  GuiLog("[plugin] gui: set_transient OK (owner=%p) ⇒ **floating**（U1 实测）", gui->parent);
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
