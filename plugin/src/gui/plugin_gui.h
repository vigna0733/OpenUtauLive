// K6 S1 —— 最小可见窗口（`clap.gui` / win32，原生 Win32）。
//
// 边界（任务书 §15 裁定 + 设计轮报告 §5/§6）：
//   · **Q1 采 A**：原生 Win32，**零第三方依赖**（不使用 ImGui / GDI+ / 任何库）；
//   · **Q5 UI 只读**：本文件**不接任何 CC / 参数 / 歌词的读写**，只显示静态标题与版本行；
//   · **线程纪律**：所有回调都是 CLAP 的 `[main-thread]`（宿主窗口泵线程）。
//     本文件**从不触碰**音频线程、事件环、共享内存（shm）或 rack；
//   · **entry 分支纪律（K3-P6）**：`plugin.cpp` 只**新增**声明与分支，
//     legacy / 无 GUI 的行为路径**原语句不动**（S1 之前 = headless 二进制语义）。
//
// 结构：`struct PluginGui` 是**纯 POD**（定长数组、无 std 容器、无分配），
// 由 `plugin.cpp` 的 `struct Plugin` 持有一个成员；音频线程从不引用它。
#pragma once

#include <clap/clap.h>

namespace oulive {

// 每个插件实例的 GUI 私有状态：**只有宿主 main-thread 读写**。
struct PluginGui {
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
};

// 从 `clap_plugin_t` 取本实例的 GUI 状态（由 plugin.cpp 提供实现；回调无需看见 struct Plugin）。
using GuiStateFn = PluginGui* (*)(const clap_plugin_t* plugin);
// 日志通道：复用插件既有的落文件 `LogLine`（宿主里看不到 stderr）。
using GuiLogFn = void (*)(const char* format, ...);

// plugin.cpp 在实例化时登记一次：①状态取回；②日志通道。
void GuiInstall(GuiStateFn state_fn, GuiLogFn log_fn);

// CLAP 扩展表（`clap.gui`）。`plugin.cpp::PluginGetExtension` 在 `CLAP_EXT_GUI` 分支返回它。
const clap_plugin_gui_t* GuiExtensionTable();

// 幂等清理（宿主漏调 `gui->destroy` 时的兜底；`plugin.cpp::PluginDestroy` 调一次）。
void GuiRelease(PluginGui* gui);

}  // namespace oulive
