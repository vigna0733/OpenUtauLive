// K6 S4（歌词表显示 / 点选）—— 从 `plugin_gui.cpp` 拆出的**职责边界**文件（F-2 / D136）。
//
// 本文件只做一件事：**歌词表（系统 `LISTBOX`）**——
//   ① 建/销毁列表控件（随父窗销毁；**零 GDI 对象**：系统控件 + 复用 S2b 字体/刷）；
//   ② 数据源 = 插件自持歌词表（`GuiSetLyricsSource` 的三个 provider；零协议新增）；
//      仅当**表版本变化**时重建（`lyrics_version` 原子；换表/装载工程后自动跟随）；
//   ③ **点选 = 发下标选择 CC**（复用 K5 B2 通道）：
//        · `[bind] cc-mode=linear`（缺省）⇒ 引擎 `idx = round(v × (N−1))`
//          ⇒ 本侧取 **v = (idx + 0.5) / N**（对任意 1 ≤ N、0 ≤ idx < N 均 round 回 idx；
//             N=1 时 v=0.5 ⇒ round(0)=0，不除零）；
//        · `[bind] cc-mode=direct` ⇒ 引擎 `idx = round(v × 127) − base`
//          ⇒ 本侧取 **v = (idx + base) / 127**（越界按 127 夹紧并记日志）。
//      值经 **P0 小环**（`PluginGui::PushCcCommand`）交给音频线程，由音频线程调用既有
//      `PushCc` ⇒ 引擎看到的事件与手发 MIDI CC 逐字节同形（**零新增音路**）。
//   ④ 单击选择（`LBN_SELCHANGE`）：`LB_SETCURSEL` 程序化设置**不会**触发该通知，
//      故重建列表时不会误发；键盘上下键改变选中同样走此通知（同一语义）。
//
// 线程：全部调用都是宿主 main-thread（CLAP `[main-thread]` / 窗口消息）。**从不**直接写事件环、
// **从不**触碰音频线程。`text` provider 的拷贝只在**版本变化**时发生（临界区 = 一次条目拷贝；
// 音频线程不参与 `state_mutex`）。
#include "plugin_gui.h"

#include <cstddef>
#include <cstdio>
#include <cstring>

#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <commctrl.h>   // SetWindowSubclass / DefSubclassProc（背景擦除）
#pragma comment(lib, "comctl32.lib")
#endif

namespace oulive {
namespace {

constexpr int kLyricTextCap = 128;  // provider 输出缓冲（UTF-8 字节）

#ifdef _WIN32
HWND LyricsHwnd(PluginGui* gui) {
  return gui ? static_cast<HWND>(GetDlgItem(static_cast<HWND>(gui->hwnd), kGuiLyricsId)) : nullptr;
}

/// UTF-8 → UTF-16（列表控件用 W 版消息；歌词可能是日文假名，不能按 ANSI 代码页解释）。
void Utf8ToWide(const char* src, wchar_t* out, int cap) {
  if (!out || cap <= 0) return;
  out[0] = L'\0';
  if (!src || !*src) return;
  if (MultiByteToWideChar(CP_UTF8, 0, src, -1, out, cap) <= 0) {
    // 非法 UTF-8 时退化为逐字节（至少不空；不让 UI 崩）
    int i = 0;
    for (; src[i] && i < cap - 1; ++i) out[i] = static_cast<unsigned char>(src[i]);
    out[i] = L'\0';
  }
}

/// 取第 i 条歌词文本（provider；主线程）。失败 ⇒ 空串。
void FetchText(PluginGui* gui, uint32_t index, char* out, size_t cap) {
  if (!out || cap == 0) return;
  out[0] = '\0';
  if (gui && gui->lyrics_text_fn) gui->lyrics_text_fn(gui->lyrics_ctx, index, out, cap);
}
#endif  // _WIN32

}  // namespace

void GuiSetLyricBinding(PluginGui* gui, int32_t cc, int32_t mode, int32_t base) {
  if (!gui) return;
  gui->lyric_cc = cc;
  gui->lyric_cc_mode = (mode == 1) ? 1 : 0;
  gui->lyric_cc_base = base;
}

void GuiSetLyricsSource(PluginGui* gui, void* ctx, GuiLyricsCountFn count, GuiLyricsVersionFn version,
                        GuiLyricsTextFn text) {
  if (!gui) return;
  gui->lyrics_ctx = ctx;
  gui->lyrics_count_fn = count;
  gui->lyrics_version_fn = version;
  gui->lyrics_text_fn = text;
}

#ifdef _WIN32

namespace {

/// **点选唯一出口**（鼠标单击 / 键盘选择都走这里）：写入选中镜像 + P0 小环 + 日志。
/// 反复点同一项也会重新发送（hold 语义下可用于"再选它一次"——选中高亮不变也照发）。
void Activate(PluginGui* gui, int idx) {
  if (!gui || idx < 0 || static_cast<uint32_t>(idx) >= gui->lyric_rows) return;
  const uint32_t n = gui->lyric_rows;
  gui->lyric_selected = idx;

  if (gui->lyric_cc < 0) {
    GuiLogf("[plugin] gui: 歌词点选 #%d/%u（[bind] cc 为空 ⇒ 关闭 CC 选择，未发送）", idx + 1, n);
    return;
  }

  // ---- 换算（与引擎 K5 B2 的 round 语义互逆；见文件头注释）----
  int raw = 0;                  // direct 模式下实际发送的 0..127 原始值（日志用）
  float value = 0.0f;           // 0..1（事件环口径）
  if (gui->lyric_cc_mode == 1) {
    int want = idx + gui->lyric_cc_base;
    if (want < 0) want = 0;
    if (want > 127) {
      want = 127;
      GuiLogf("[plugin] gui: ⚠ direct 换算越界（idx=%d + base=%d > 127）⇒ 夹到 127；"
              "该条可能无法被选中（建议改 cc-base）",
              idx, gui->lyric_cc_base);
    }
    raw = want;
    value = static_cast<float>(raw) / 127.0f;
  } else {
    // linear：引擎 idx = round(v × (N−1))；取 v=(idx+0.5)/N ⇒ 必 round 回 idx（N≥1）。
    value = (static_cast<float>(idx) + 0.5f) / static_cast<float>(n);
    const float v127 = value * 127.0f;
    raw = static_cast<int>(v127 + 0.5f);
  }

  char text[kLyricTextCap];
  FetchText(gui, static_cast<uint32_t>(idx), text, sizeof(text));
  // 本地回显（与音频线程 `PushCc` 的 NoteCc 同口径；shm 未开时也能看到"最近发送值"）。
  PluginGui::NoteCc(gui, gui->lyric_cc, value);
  gui->PushCcCommand(gui->lyric_cc, value);   // P0 → 音频线程 → 既有 PushCc

  GuiLogf("[plugin] gui: 歌词点选 #%d/%u「%s」⇒ CC%d = %d（%.6f；mode=%s base=%d）", idx + 1, n,
          text, gui->lyric_cc, raw, static_cast<double>(value),
          gui->lyric_cc_mode == 1 ? "direct" : "linear", gui->lyric_cc_base);
}

}  // namespace

/// 列表子类：擦背景（暗色）+ **鼠标单击即点选**（同一项重按也会重发；键盘走 WM_COMMAND）。
/// `LBS_OWNERDRAWFIXED` 的条目由父窗 `WM_DRAWITEM` 自绘。
LRESULT CALLBACK LyricsSubclass(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp, UINT_PTR,
                                DWORD_PTR ref) {
  auto* gui = reinterpret_cast<PluginGui*>(ref);
  if (msg == WM_ERASEBKGND && gui && gui->brush_bg) {
    RECT rc{};
    GetClientRect(hwnd, &rc);
    FillRect(reinterpret_cast<HDC>(wp), &rc, static_cast<HBRUSH>(gui->brush_bg));
    return 1;
  }
  if (msg == WM_LBUTTONDOWN && gui) {
    // 先判断点是否落在某一条上（滚动条/空白区不算）——`LB_ITEMFROMPOINT` 的 HIWORD=1 = 外部。
    const int x = static_cast<int>(static_cast<short>(LOWORD(lp)));
    const int y = static_cast<int>(static_cast<short>(HIWORD(lp)));
    const LRESULT hit = SendMessageW(hwnd, LB_ITEMFROMPOINT, 0,
                                     MAKELPARAM(static_cast<WORD>(x), static_cast<WORD>(y)));
    if (HIWORD(hit) == 0) {
      const int idx = static_cast<int>(static_cast<short>(LOWORD(hit)));
      // 单击任意条目都必须产生**一次** LBN_SELCHANGE：
      // 同项重按（选中未变）先清选中（LB_SETCURSEL 本身不发通知）⇒ 默认过程重新选中 ⇒ 恰好一次。
      if (SendMessageW(hwnd, LB_GETCURSEL, 0, 0) == static_cast<LRESULT>(idx)) {
        SendMessageW(hwnd, LB_SETCURSEL, static_cast<WPARAM>(-1), 0);
      }
      return DefSubclassProc(hwnd, msg, wp, lp);
    }
  }
  if (msg == WM_NCDESTROY) RemoveWindowSubclass(hwnd, LyricsSubclass, 1);
  return DefSubclassProc(hwnd, msg, wp, lp);
}

void GuiLyricsCreate(PluginGui* gui, void* parent_hwnd) {
  if (!gui || !parent_hwnd || gui->lyrics_created) return;
  HWND parent = static_cast<HWND>(parent_hwnd);
  // **系统 LISTBOX**（user32；非 Common Controls）——不新增任何 GDI 对象。
  // `LBS_NOTIFY`：单击/键盘选择发 `WM_COMMAND(LBN_SELCHANGE)`；`LBS_NOINTEGRALHEIGHT`：限高滚动；
  // `LBS_OWNERDRAWFIXED|LBS_HASSTRINGS`：条目由父窗自绘（暗色贴 S2b；字符串仍由控件存储，
  // `LB_GETTEXT` 可取）——系统默认白底会破坏 Q3 外观定案。
  HWND lb = CreateWindowExW(WS_EX_CLIENTEDGE, L"LISTBOX", L"",
                            WS_CHILD | WS_VISIBLE | WS_VSCROLL | WS_TABSTOP | LBS_NOTIFY |
                                LBS_NOINTEGRALHEIGHT | LBS_OWNERDRAWFIXED | LBS_HASSTRINGS,
                            0, 0, 10, 10, parent,
                            reinterpret_cast<HMENU>(static_cast<INT_PTR>(kGuiLyricsId)),
                            static_cast<HINSTANCE>(gui->hinstance), nullptr);
  if (!lb) {
    GuiLogf("[plugin] gui: **歌词列表 LISTBOX 创建失败** err=%lu（面板其余部分不受影响）",
            GetLastError());
    return;
  }
  SendMessageW(lb, LB_SETITEMHEIGHT, 0, kGuiLyricsRowH);
  SetWindowSubclass(lb, LyricsSubclass, 1, reinterpret_cast<DWORD_PTR>(gui));
  if (gui->font_small) {
    SendMessageW(lb, WM_SETFONT, reinterpret_cast<WPARAM>(gui->font_small), TRUE);
  }
  gui->lyrics_created = true;
  gui->lyric_version_seen = 0xFFFFFFFFu;  // 哨兵 ⇒ 紧接着的 Refresh 必重建
  GuiLyricsRefresh(gui);
  GuiLogf("[plugin] gui: 歌词列表 create（LISTBOX #%d；rows=%u；CC=%d mode=%s base=%d）",
          kGuiLyricsId, gui->lyric_rows, gui->lyric_cc,
          gui->lyric_cc_mode == 1 ? "direct" : "linear", gui->lyric_cc_base);
}

void GuiLyricsLayout(PluginGui* gui, int x, int y, int w, int h) {
  if (!gui || !gui->lyrics_created) return;
  HWND lb = LyricsHwnd(gui);
  if (!lb) return;
  if (w < 40) w = 40;
  if (h < 24) h = 24;
  // 条目少时贴合内容高度（不留大片空白）；条目多时用满栏高并滚动。
  const int content_h = static_cast<int>(gui->lyric_rows) * kGuiLyricsRowH + 6;
  if (content_h < h) h = content_h;
  if (h < kGuiLyricsRowH + 4) h = kGuiLyricsRowH + 4;
  MoveWindow(lb, x, y, w, h, TRUE);
}

void GuiLyricsRefresh(PluginGui* gui) {
  if (!gui || !gui->lyrics_created) return;
  const uint32_t version =
      gui->lyrics_version_fn ? gui->lyrics_version_fn(gui->lyrics_ctx) : 0u;
  if (version == gui->lyric_version_seen) return;   // 稳态：每 120 ms 只读一个原子
  gui->lyric_version_seen = version;

  uint32_t n = gui->lyrics_count_fn ? gui->lyrics_count_fn(gui->lyrics_ctx) : 0u;
  if (n > kGuiLyricsMaxRows) n = kGuiLyricsMaxRows;

  HWND lb = LyricsHwnd(gui);
  if (!lb) return;
  gui->lyric_suppress_notify = true;
  SendMessageW(lb, WM_SETREDRAW, FALSE, 0);
  SendMessageW(lb, LB_RESETCONTENT, 0, 0);
  char text[kLyricTextCap];
  wchar_t wide[kLyricTextCap];
  for (uint32_t i = 0; i < n; ++i) {
    FetchText(gui, i, text, sizeof(text));
    Utf8ToWide(text, wide, kLyricTextCap);
    SendMessageW(lb, LB_ADDSTRING, 0, reinterpret_cast<LPARAM>(wide));
  }
  gui->lyric_rows = n;
  // 换表后：原选中下标仍有效就保持高亮；否则清空（不猜"引擎当前选中"——Q10/P4b 不在本批）。
  if (gui->lyric_selected >= 0 && static_cast<uint32_t>(gui->lyric_selected) < n) {
    SendMessageW(lb, LB_SETCURSEL, static_cast<WPARAM>(gui->lyric_selected), 0);
  } else {
    gui->lyric_selected = -1;
    SendMessageW(lb, LB_SETCURSEL, static_cast<WPARAM>(-1), 0);
  }
  SendMessageW(lb, WM_SETREDRAW, TRUE, 0);
  InvalidateRect(lb, nullptr, TRUE);
  gui->lyric_suppress_notify = false;
  GuiLogf("[plugin] gui: 歌词列表重建 rows=%u（表版本 %u；选中=%d）", gui->lyric_rows, version,
          gui->lyric_selected);
  GuiRelayout(gui);   // 行数变化 ⇒ 重新贴合高度（GUI 已建时；create 期间也无害）
}

bool GuiLyricsOnCommand(PluginGui* gui, int id, int code) {
  if (!gui || !gui->lyrics_created || id != kGuiLyricsId) return false;
  if (gui->lyric_suppress_notify) return true;
  // 键盘选择（上下键/首字母）= LBN_SELCHANGE；鼠标单击已在子类里走 Activate（这里被抑制）。
  if (code != LBN_SELCHANGE) return true;
  HWND lb = LyricsHwnd(gui);
  if (!lb) return true;
  const LRESULT sel = SendMessageW(lb, LB_GETCURSEL, 0, 0);
  Activate(gui, static_cast<int>(sel));
  return true;
}

void GuiLyricsReset(PluginGui* gui) {
  if (!gui) return;
  gui->lyrics_created = false;
  gui->lyric_rows = 0;
  gui->lyric_version_seen = 0xFFFFFFFFu;
  gui->lyric_selected = -1;
  gui->lyric_suppress_notify = false;
}

#else  // !_WIN32

void GuiLyricsCreate(PluginGui*, void*) {}
void GuiLyricsLayout(PluginGui*, int, int, int, int) {}
void GuiLyricsRefresh(PluginGui*) {}
bool GuiLyricsOnCommand(PluginGui*, int, int) { return false; }
void GuiLyricsReset(PluginGui*) {}

#endif  // _WIN32

}  // namespace oulive
