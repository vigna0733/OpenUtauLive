// OuLive CLAP 插件壳（薄客户端）—— M2。
//
// 音频回调的硬约束见 docs/00-architecture.md §4：零分配、零锁、零系统调用、零异常。
//
// 职责边界（这是本文件最重要的信息）：
//   · 它只做：接收 MIDI/自动化 → 写事件环；从音频环读样本 → 输出；
//     看门狗（拉起/监控/重启引擎）；上报 PDC。
//   · 它**不做**：任何合成、任何分配、任何文件 IO。合成全在 OuLive.Engine 进程里。
//
// 两个决定成败的设计（都来自 M1 的实测结论，不要随手改）：
//   ①**共享内存由插件创建**（R-34/M1-7）：引擎崩溃时插件仍持有映射，才能"退化成静音"并重启引擎；
//     若让引擎创建，引擎一死映射就没了，插件连静音都做不到。
//   ②**音高/音符落点由引擎决定**：插件只把事件写进环，不做任何时间对齐判断。
#include <clap/clap.h>

#include <atomic>
#include <cctype>     // **K5 B1b**：新格式表解析用（isalnum/tolower）✓
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstdarg>
#include <cstdlib>
#include <cstring>
#include <fstream>    // **V99**：读歌词表文件 ✓
#include <iterator>
#include <mutex>
#include <string>
#include <thread>
#include <utility>
#include <vector>

#ifdef _WIN32
// winsock2.h 必须在 windows.h 之前
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>
#endif

#include "engine_link.h"
#include "gui/plugin_gui.h"

namespace {

constexpr uint32_t kStateVersion = 1;
constexpr int64_t kHeartbeatTimeoutMs = 2000;

// 参数：与 docs/01-ipc-protocol.md 的映射目标一致（CC 也映射到同一组曲线）
enum ParamId { kParamTension = 0, kParamBreathiness, kParamVoicing, kParamGender, kParamLyric, kParamCount };

struct ParamInfo {
  const char* id;
  const char* name;
  double min;
  double max;
  double def;
};

const ParamInfo kParams[kParamCount] = {
    {"tension", "Tension", 0.0, 1.0, 0.5},
    {"breathiness", "Breathiness", 0.0, 1.0, 0.5},
    {"voicing", "Voicing", 0.0, 1.0, 1.0},
    {"gender", "Gender", 0.0, 1.0, 0.5},
    // **V98：歌词选择旋钮** ✓✓（即兴的关键 —— 用户："插件里没有啊" ✓）
    //   0            = **不指定**（照旧按顺序消耗 ✓，所以默认不会破坏现有工作流 ✓）
    //   0.001 .. 1.0 = 选到歌词表的第 1 .. 最后一项 ✓（`下标 = floor((v-ε)/(1-ε) × N)` ✓）
    // 在 FL 里可以直接给这个旋钮**画包络** ✓ ⇒ 和音符一起即兴 ✓（比画 CC 更直观 ✓）。
    {"lyric", "Lyric", 0.0, 1.0, 0.0},
};

// CC → 参数（默认映射；正式映射由控制面的 setMapping 决定，这里只是让插件把 CC 原样送进环）
struct CcMap {
  int cc;
  uint32_t param;
};
const CcMap kCcMap[] = {{1, kParamTension}, {11, kParamBreathiness}, {2, kParamVoicing}, {4, kParamGender}};

// 解析 `OULIVE_LYRICS`（多个歌词用 `|` 分隔，歌词本身可含空格，如 VCV 的 `e あ`）。
// 放在结构体外面：结构体成员声明区不能写语句（我为此编译失败过一次）。
// 环境变量是否显式设置了歌词（用于压过"工程里保存的旧状态"）。
// **V99：歌词表优先从"文件"读** ✓✓ —— 优先级 **文件 > 环境变量** ✓
//
// 为什么（用户的实际问题）：*"原本的歌词表还在呢"* ✓ —— 老表留在**用户环境变量**里一直生效 ✗，
// 而新表要粘贴一条**上百项的巨长字符串**才能换 ✗（一错就整条表乱 ✓）。
// 文件方式：`%LOCALAPPDATA%\OpenUtauLive\lyrics.txt`（或 `OULIVE_LYRICS_FILE` ✓），
// 分隔符 `|` **或换行**都行 ✓ ⇒ 一行一个音素，最好维护 ✓。
// **文件存在就优先** ⇒ 旧环境变量自动失效 ✓（引擎侧同规则 ✓）。
std::string LyricsFilePath() {
#ifdef _WIN32
  wchar_t buf[8]{};
  if (GetEnvironmentVariableW(L"OULIVE_LYRICS_FILE", buf, 8) > 0) {
    std::wstring w;
    DWORD n = GetEnvironmentVariableW(L"OULIVE_LYRICS_FILE", nullptr, 0);
    if (n > 0) {
      w.resize(n);
      DWORD got = GetEnvironmentVariableW(L"OULIVE_LYRICS_FILE", &w[0], n);
      w.resize(got);
      return std::string(w.begin(), w.end());   // 仅用于测试；正式路径见下
    }
  }
  wchar_t local[MAX_PATH]{};
  DWORD n = GetEnvironmentVariableW(L"LOCALAPPDATA", local, MAX_PATH);
  if (n == 0 || n >= MAX_PATH) return std::string();
  std::wstring dir(local);
  std::wstring path = dir + L"\\OpenUtauLive\\lyrics.txt";
  // 转 UTF-8（路径可能含中文，如用户名）
  int need = WideCharToMultiByte(CP_UTF8, 0, path.c_str(), -1, nullptr, 0, nullptr, nullptr);
  if (need <= 1) return std::string();
  std::string out(static_cast<size_t>(need - 1), '\0');
  WideCharToMultiByte(CP_UTF8, 0, path.c_str(), -1, &out[0], need, nullptr, nullptr);
  return out;
#else
  const char* env = std::getenv("OULIVE_LYRICS_FILE");
  if (env != nullptr && env[0] != 0) return std::string(env);
  const char* home = std::getenv("HOME");
  if (home == nullptr) return std::string();
  return std::string(home) + "/.local/share/OpenUtauLive/lyrics.txt";
#endif
}

// 读文件并切分（`|` 或换行 ✓）。文件不存在/为空 ⇒ 返回空表 ✓（调用方回退到环境变量 ✓）。
std::vector<std::string> LyricsFromFile() {
  std::vector<std::string> out;
  const std::string path = LyricsFilePath();
  if (path.empty()) return out;
  std::ifstream in(path.c_str(), std::ios::binary);
  if (!in) return out;
  std::string raw((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  // 去掉 UTF-8 BOM（记事本保存会带 ✓）
  if (raw.size() >= 3 && static_cast<unsigned char>(raw[0]) == 0xEF &&
      static_cast<unsigned char>(raw[1]) == 0xBB && static_cast<unsigned char>(raw[2]) == 0xBF) {
    raw.erase(0, 3);
  }
  std::string cur;
  auto flush = [&]() {
    // 去首尾空白（含 \r ✓）
    size_t b = cur.find_first_not_of(" \t\r\n");
    size_t e = cur.find_last_not_of(" \t\r\n");
    if (b != std::string::npos && e != std::string::npos) out.push_back(cur.substr(b, e - b + 1));
    cur.clear();
  };
  for (char c : raw) {
    if (c == '|' || c == '\n') { flush(); } else { cur.push_back(c); }
  }
  flush();
  return out;
}

std::vector<std::string> LyricsFromEnv(std::vector<std::pair<std::string, std::string>>* bind_out = nullptr);
bool LyricsEnvConfigured() {
  // **V99**：文件存在也算"已配置" ✓（这样工程里保存的旧状态不会盖掉它 ✓）
  if (!LyricsFromFile().empty()) return true;
#ifdef _WIN32
  wchar_t buf[8]{};
  return GetEnvironmentVariableW(L"OULIVE_LYRICS", buf, 8) > 0;
#else
  const char* env = std::getenv("OULIVE_LYRICS");
  return env != nullptr && env[0] != 0;
#endif
}

// key switch 区间：`OULIVE_KEYSWITCH`。旋律弹到该区间的音时，歌词指针复位到第一个音素
// （Alter/Ego 风格）—— 即"用一个（或一段）低音键把歌词拨回开头"。
//
// **V72：支持音名**，因为"36-47"对使用者不友好（用户正是因此以为功能没作用 ✗）。
// 接受（大小写/空格随意）："C1"（单个复位键）、"C1-B1"（一段复位区）、"36-47"（MIDI 音高号）。
// 换算与引擎一致：C4 = 60（C1 = 24）。
void LogLine(const char* format, ...);   // 定义在文件后面（日志函数）

// 单调毫秒（安全网用；跨平台，不依赖宿主）
int64_t NowMs() {
  return std::chrono::duration_cast<std::chrono::milliseconds>(
             std::chrono::steady_clock::now().time_since_epoch()).count();
}

struct KeySwitchRange {
  int low = -1;
  int high = -1;
  bool pinned = false;
};

// "C#1" / "Db1" 之类 → MIDI 音高；解析失败返回 -1。
int NoteNameToTone(std::string s) {
  std::string t;
  for (char c : s) {
    if (c == ' ' || c == '\t') continue;
    t += static_cast<char>(std::toupper(static_cast<unsigned char>(c)));
  }
  if (t.empty()) return -1;
  int semitone;
  size_t i = 1;
  switch (t[0]) {
    case 'C': semitone = 0; break;
    case 'D': semitone = 2; break;
    case 'E': semitone = 4; break;
    case 'F': semitone = 5; break;
    case 'G': semitone = 7; break;
    case 'A': semitone = 9; break;
    case 'B': semitone = 11; break;
    default: return -1;
  }
  if (i < t.size() && (t[i] == '#' || t[i] == 'S')) { semitone++; i++; }
  else if (i + 1 < t.size() && t[i] == 'B') { semitone--; i++; }
  if (i >= t.size()) return -1;
  int octave = 0;
  for (; i < t.size(); i++) {
    if (t[i] < '0' || t[i] > '9') return -1;
    octave = octave * 10 + (t[i] - '0');
  }
  if (octave < 0 || octave > 9) return -1;
  int tone = (octave + 1) * 12 + semitone;   // C4 = 60
  return (tone >= 0 && tone <= 127) ? tone : -1;
}

// 单个记号 → 音高（先试音名，再试纯数字）
int KeyTokenToTone(const std::string& token) {
  int byName = NoteNameToTone(token);
  if (byName >= 0) return byName;
  try {
    int v = std::stoi(token);
    return (v >= 0 && v <= 127) ? v : -1;
  } catch (...) {
    return -1;
  }
}

KeySwitchRange KeySwitchFromEnv() {
  KeySwitchRange range;
  const char* env = std::getenv("OULIVE_KEYSWITCH");
  if (env == nullptr || env[0] == 0) return range;
  std::string spec(env);
  size_t dash = spec.find('-', 1);           // 从 1 开始找，避免把负号当分隔符
  std::string loText = (dash == std::string::npos) ? spec : spec.substr(0, dash);
  std::string hiText = (dash == std::string::npos) ? spec : spec.substr(dash + 1);
  int lo = KeyTokenToTone(loText);
  int hi = (dash == std::string::npos) ? lo : KeyTokenToTone(hiText);
  if (lo >= 0 && hi >= lo) {
    range.low = lo;
    range.high = hi;
    range.pinned = true;
    // **必须走日志**：写 stderr 在 FL 里看不到，用户因此以为功能没作用 ✗
    LogLine("[plugin] key switch（复位区）= %d..%d（由 OULIVE_KEYSWITCH=\"%s\" 解析）", lo, hi, env);
  } else {
    LogLine("[plugin] OULIVE_KEYSWITCH 解析失败（应为 \"C1\"、\"C1-B1\" 或 \"36-47\"）：%s", env);
  }
  return range;
}

// ---------------------------------------------------------------------------
// **K5 B1b · F1 新格式表解析（插件侧）** —— 与引擎 `engine/OuLive.Engine/TableLoader.cs`
// **逐条语义对齐**（同一文件、同一行序；避免"两处解析器行为分叉"）。
//
// 进入条件：文件**第一条非空、非注释行** = `#!oulive-table N`（允许其前有空行 / 前导 `#` 注释）。
//   · `[meta]`：仅记录、打印（R11/R-30；不改运行时音源）；
//   · `[bind]`：**解析存储、本批行为零生效**（B2 才接线 —— R2）；
//   · `[table]`：每行 = 一条歌词，**首列 = 歌词文本**（行序 = 文件原样），余列 metadata 仅存储；
//   · 格式错误：打印**明确行号**且**不降级为 legacy**（与引擎同一口径）。
// **legacy 分支（`LyricsFromFile` / `LyricsFromEnv` 下方原语句）一字未改** —— K3 P6(a)：只增行 / 分支。
// ---------------------------------------------------------------------------

const char kTableMagic[] = "#!oulive-table";

// .NET `char.IsWhiteSpace` 的等价集（忠实移植 `.Trim()`）：返回该字符的 UTF-8 字节数，0 = 非空白。
int Utf8WhitespaceBytes(const std::string& s, size_t pos) {
  const unsigned char c = static_cast<unsigned char>(s[pos]);
  if (c < 0x80) {
    switch (c) {
      case 0x09: case 0x0A: case 0x0B: case 0x0C: case 0x0D: case 0x20: return 1;
      default: return 0;
    }
  }
  uint32_t cp = 0;
  int len = 0;
  if ((c & 0xE0) == 0xC0) { cp = c & 0x1Fu; len = 2; }
  else if ((c & 0xF0) == 0xE0) { cp = c & 0x0Fu; len = 3; }
  else if ((c & 0xF8) == 0xF0) { cp = c & 0x07u; len = 4; }
  else return 0;
  if (pos + static_cast<size_t>(len) > s.size()) return 0;
  for (int i = 1; i < len; ++i) {
    const unsigned char cc = static_cast<unsigned char>(s[pos + static_cast<size_t>(i)]);
    if ((cc & 0xC0) != 0x80) return 0;
    cp = (cp << 6) | (cc & 0x3Fu);
  }
  switch (cp) {
    case 0x85: case 0xA0: case 0x1680:
    case 0x2028: case 0x2029: case 0x202F: case 0x205F: case 0x3000:
      return len;
    default: break;
  }
  return (cp >= 0x2000 && cp <= 0x200A) ? len : 0;
}

// 去首尾空白（等价引擎的 `.Trim()`；含 \r）。
std::string TrimWs(const std::string& s) {
  size_t b = 0, e = s.size();
  while (b < e) {
    const int n = Utf8WhitespaceBytes(s, b);
    if (n == 0) break;
    b += static_cast<size_t>(n);
  }
  while (e > b) {
    size_t k = e - 1;
    while (k > b && (static_cast<unsigned char>(s[k]) & 0xC0) == 0x80) --k;
    const int n = Utf8WhitespaceBytes(s, k);
    if (n == 0 || k + static_cast<size_t>(n) != e) break;
    e = k;
  }
  return s.substr(b, e - b);
}

// 剥除行内注释：第一个"行首或空白之后"的 `#` 起截断（`a#b` 不算注释）—— 移植 `StripInlineComment`。
std::string StripInlineComment(const std::string& s) {
  for (size_t i = 0; i < s.size(); ++i) {
    if (s[i] != '#') continue;
    if (i == 0) return s.substr(0, i);
    size_t k = i - 1;
    while (k > 0 && (static_cast<unsigned char>(s[k]) & 0xC0) == 0x80) --k;
    const int n = Utf8WhitespaceBytes(s, k);
    if (n != 0 && k + static_cast<size_t>(n) == i) return s.substr(0, i);
  }
  return s;
}

// 新格式解析结果（本批只用 `lines` 驱动取词；`meta`/`bind` 解析存储、零生效）。
struct ModernTable {
  bool ok = false;              // 解析成功？（false = 格式错误）
  int version = 0;              // 表头版本（-1 = 版本缺失 / 非法）
  std::string header;           // 表头原文
  std::vector<std::string> sections;
  std::vector<std::string> lines;                              // [table] 首列（行序 = 文件原样）
  std::vector<std::pair<std::string, std::string>> meta, bind; // 解析存储（本批不生效）
  std::vector<std::string> diag;
  std::string error;            // 格式错误描述（含"第 N 行"）
};

// 首条实体行是否 = 表头（移植 `TableLoader.TryReadHeader`）。
bool DetectTableHeader(const std::string& raw, int* version, std::string* header) {
  *version = 0;
  header->clear();
  std::string text = raw;
  if (text.size() >= 3 && static_cast<unsigned char>(text[0]) == 0xEF &&
      static_cast<unsigned char>(text[1]) == 0xBB && static_cast<unsigned char>(text[2]) == 0xBF) {
    text.erase(0, 3);   // BOM 防御（V100 教训；调用方已剥一次）
  }
  size_t start = 0;
  while (start <= text.size()) {
    const size_t nl = text.find('\n', start);
    const std::string line = (nl == std::string::npos) ? text.substr(start) : text.substr(start, nl - start);
    start = (nl == std::string::npos) ? text.size() + 1 : nl + 1;
    const std::string t = TrimWs(line);
    if (t.empty()) continue;
    if (t.starts_with(kTableMagic)) {
      *header = t;
      const std::string rest = TrimWs(t.substr(std::strlen(kTableMagic)));
      bool digits = !rest.empty();
      for (const char ch : rest) {
        if (ch < '0' || ch > '9') { digits = false; break; }
      }
      *version = (!digits || rest.size() > 9) ? -1 : std::atoi(rest.c_str());
      return true;
    }
    if (t[0] == '#') continue;   // 前导注释：跳过
    return false;                // 第一个实体行不是表头 ⇒ legacy
  }
  return false;
}

// 移植 `TableLoader.ParseModern`（段落 / 键值 / 表行 / 行内注释 / 错误行号）。
ModernTable ParseModernTable(const std::string& raw, int version, const std::string& header) {
  ModernTable file;
  file.version = version;
  file.header = header;
  int header_line_no = -1;
  std::string section;   // ""（尚未进段）/ meta / bind / table
  size_t start = 0;
  int line_no = 0;
  while (start <= raw.size()) {
    const size_t nl = raw.find('\n', start);
    const std::string line = (nl == std::string::npos) ? raw.substr(start) : raw.substr(start, nl - start);
    start = (nl == std::string::npos) ? raw.size() + 1 : nl + 1;
    ++line_no;
    const std::string t = TrimWs(line);
    if (t.empty()) continue;
    if (header_line_no < 0 && t.starts_with(kTableMagic)) { header_line_no = line_no; continue; }
    if (t[0] == '#' && !t.starts_with("#!")) continue;   // `#` 开头 = 注释

    if (t[0] == '[') {   // 段落头（必须严格 `[name]`）
      bool valid = t.size() >= 3 && t.back() == ']';
      std::string name;
      if (valid) {
        name = t.substr(1, t.size() - 2);
        valid = !name.empty();
        if (valid) {
          for (const unsigned char ch : name) {
            if (!(std::isalnum(ch) || ch == '_' || ch == '-' || ch >= 0x80)) { valid = false; break; }
          }
        }
      }
      if (!valid) {
        file.error = "第 " + std::to_string(line_no) + " 行：段落名格式非法：`" + t +
                     "`（应为 [meta] / [bind] / [table]）";
        return file;
      }
      for (char& ch : name) ch = static_cast<char>(std::tolower(static_cast<unsigned char>(ch)));
      if (name != "meta" && name != "bind" && name != "table") {
        file.error = "第 " + std::to_string(line_no) + " 行：未知段落 `[" + name +
                     "]`（本插件认识：[meta] / [bind] / [table]）";
        return file;
      }
      section = name;
      bool dup = false;
      for (const std::string& s : file.sections) { if (s == name) { dup = true; break; } }
      if (dup) {
        file.diag.push_back("第 " + std::to_string(line_no) + " 行：段落 [" + name + "] 重复出现（后段内容并入前段）");
      } else {
        file.sections.push_back(name);
      }
      continue;
    }

    if (section == "meta" || section == "bind") {   // `键 = 值`
      const size_t eq = t.find('=');
      if (eq == std::string::npos || eq == 0) {
        file.error = "第 " + std::to_string(line_no) + " 行：[" + section + "] 段应为 `键 = 值`：`" + t + "`";
        return file;
      }
      const std::string key = TrimWs(t.substr(0, eq));
      if (key.empty()) {
        file.error = "第 " + std::to_string(line_no) + " 行：[" + section + "] 段的键为空：`" + t + "`";
        return file;
      }
      const std::string value = TrimWs(StripInlineComment(t.substr(eq + 1)));
      std::vector<std::pair<std::string, std::string>>& dict = (section == "meta") ? file.meta : file.bind;
      bool replaced = false;
      for (auto& kv : dict) {
        if (kv.first == key) {
          file.diag.push_back("第 " + std::to_string(line_no) + " 行：[" + section + "] 键 `" + key +
                              "` 重复（后值覆盖前值）");
          kv.second = value;
          replaced = true;
          break;
        }
      }
      if (!replaced) dict.emplace_back(key, value);
      continue;
    }

    if (section == "table") {   // 每行 = 一条歌词；`|` 分列（无 `|` 时 TAB）；首列 = 歌词
      std::vector<std::string> cols;
      const char sep = t.find('|') != std::string::npos ? '|' : '\t';
      size_t p = 0;
      while (true) {
        const size_t at = t.find(sep, p);
        cols.push_back(TrimWs(at == std::string::npos ? t.substr(p) : t.substr(p, at - p)));
        if (at == std::string::npos) break;
        p = at + 1;
      }
      if (cols.empty() || cols[0].empty()) {
        file.error = "第 " + std::to_string(line_no) + " 行：表条目的歌词列（第一列）为空：`" + t + "`";
        return file;
      }
      file.lines.push_back(cols[0]);
      continue;
    }

    file.error = "第 " + std::to_string(line_no) + " 行：内容出现在任何段落之前：`" + t +
                 "`（应写在 [meta] / [bind] / [table] 段内）";
    return file;
  }

  if (header_line_no < 0) {
    file.error = "第 1 行：找不到表头行 `" + std::string(kTableMagic) + " 1`";
    return file;
  }
  if (version != 1) {
    file.error = "第 " + std::to_string(header_line_no) + " 行：表头版本不支持：`" + header +
                 "`（本插件只认 `" + std::string(kTableMagic) + " 1`）";
    return file;
  }
  file.ok = true;
  return file;
}

std::string DescribeKv(const std::vector<std::pair<std::string, std::string>>& kv) {
  std::string out;
  for (size_t i = 0; i < kv.size(); ++i) {
    if (i) out += "；";
    out += kv[i].first + "=" + kv[i].second;
  }
  return out;
}

// 读 `lyrics.txt`；若首条实体行 = 新表头 ⇒ 解析 + 打印插件侧日志并返回 true（`out` = 行序）。
// 返回 false = "不是新格式" ⇒ 交给 legacy 分支（一字未动）。
// **S2c-b2**：`bind_out` 非空时把 `[bind]` 解析结果交给调用方（插件侧接线：knobs / cc 透传判定）。
bool TryLoadModernTableFile(std::vector<std::string>* out,
                            std::vector<std::pair<std::string, std::string>>* bind_out = nullptr) {
  const std::string path = LyricsFilePath();
  if (path.empty()) return false;
  std::ifstream in(path.c_str(), std::ios::binary);
  if (!in) return false;
  std::string raw((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  if (raw.size() >= 3 && static_cast<unsigned char>(raw[0]) == 0xEF &&
      static_cast<unsigned char>(raw[1]) == 0xBB && static_cast<unsigned char>(raw[2]) == 0xBF) {
    raw.erase(0, 3);
  }
  int version = 0;
  std::string header;
  if (!DetectTableHeader(raw, &version, &header)) return false;

  const ModernTable table = ParseModernTable(raw, version, header);
  if (!table.ok) {
    LogLine("[plugin] **歌词表格式错误**（%s）：%s", path.c_str(), table.error.c_str());
    LogLine("[plugin] ⇒ 表头 `#!oulive-table` 存在 ⇒ **不降级为 legacy**"
            "（否则会把表头/段名当成歌词音素）；本文件**不加载表**（保留默认「a」）。");
    return true;   // 已识别为新格式（out 留空 ⇒ 调用方用默认「a」）
  }
  for (const std::string& d : table.diag) LogLine("[plugin] 表文件诊断：%s", d.c_str());
  std::string span;
  if (!table.lines.empty()) {
    span = "（首项「" + table.lines.front() + "」、末项「" + table.lines.back() + "」）";
  }
  LogLine("[plugin] 歌词表来自文件 %s 新格式 v%d：%zu 项%s ✓", path.c_str(), version,
          table.lines.size(), span.c_str());
  if (!table.meta.empty()) {
    LogLine("[plugin] 表 [meta]：%s（**仅记录**，不影响运行时音源 —— R11/R-30）",
            DescribeKv(table.meta).c_str());
  }
  if (!table.bind.empty()) {
    LogLine("[plugin] 表 [bind]：已解析 %zu 项（S2c-b2 起 cc/cc-mode/cc-base/knobs 由插件侧接线；"
            "S6 起 word-mode 解析存储并打日志，行为由引擎执行）：%s",
            table.bind.size(), DescribeKv(table.bind).c_str());
  }
  if (bind_out != nullptr) *bind_out = table.bind;
  *out = table.lines;
  return true;
}

std::vector<std::string> LyricsFromEnv(std::vector<std::pair<std::string, std::string>>* bind_out) {
  // **K5 B1b**：文件首条实体行 = `#!oulive-table N` ⇒ 走新格式（自带日志；行序与引擎 TableLoader 一致）；
  // 下方 legacy 原语句**一字未改** —— K3 P6(a)：只增行 / 分支。
  {
    std::vector<std::string> modern;
    if (TryLoadModernTableFile(&modern, bind_out)) {
      // 与引擎一致：表头存在即不降级；空表（无 [table] 条目）⇒ 只有默认「a」。
      if (modern.empty()) return std::vector<std::string>{"a"};
      return modern;
    }
  }
  // **V99：文件优先** ✓✓ —— 文件存在就直接用它，环境变量完全不参与 ✓
  // （⇒ 用户环境里那张老表不会再干扰 ✓；换歌只改编 lyrics.txt ✓）
  {
    std::vector<std::string> fromFile = LyricsFromFile();
    if (!fromFile.empty()) {
      LogLine("[plugin] 歌词表来自文件 %s：%zu 项（首项「%s」）✓",
              LyricsFilePath().c_str(), fromFile.size(), fromFile[0].c_str());
      return fromFile;
    }
  }
  std::string spec;
#ifdef _WIN32
  // **必须走宽字符 API**：`std::getenv` 返回的是 ANSI 代码页（本机 CP936/GBK）字节，
  // 而歌词要经 JSON（UTF-8）送给引擎、再与音源（Shift-JIS 解码后）的别名比较 ⇒
  // 编码不一致会导致**永远匹配不上**。实测：`OULIVE_LYRICS="e あ"` 时引擎收到乱码，
  // 匹配落到兜底 `- aG4`（另一条录音 ✗）。这是"改了歌词也没用"的真正原因。
  wchar_t buf[512]{};
  DWORD n = GetEnvironmentVariableW(L"OULIVE_LYRICS", buf, 511);
  if (n > 0 && n < 511) {
    int bytes = WideCharToMultiByte(CP_UTF8, 0, buf, -1, nullptr, 0, nullptr, nullptr);
    if (bytes > 1) {
      std::string tmp(static_cast<size_t>(bytes - 1), '\0');
      WideCharToMultiByte(CP_UTF8, 0, buf, -1, tmp.data(), bytes, nullptr, nullptr);
      spec = tmp;
    }
  }
#else
  const char* env = std::getenv("OULIVE_LYRICS");
  if (env != nullptr) spec = env;
#endif
  if (spec.empty()) return std::vector<std::string>{"a"};
  std::vector<std::string> out;
  std::string current;
  for (const char* p = spec.c_str();; ++p) {
    if (*p == '|' || *p == '\0') {
      size_t b = current.find_first_not_of(" \t");
      size_t e = current.find_last_not_of(" \t");
      if (b != std::string::npos) out.push_back(current.substr(b, e - b + 1));
      current.clear();
      if (*p == '\0') break;
    } else {
      current.push_back(*p);
    }
  }
  return out.empty() ? std::vector<std::string>{"a"} : out;
}
struct Plugin {
  Plugin() {
    // **S2c-b2**：旋钮 CC 默认 = `kCcMap`（1/11/2/4）；`[bind] knobs=` 可在创建时换绑。
    for (int i = 0; i < oulive::kGuiKnobCount; ++i) knob_cc[i].store(kCcMap[i].cc);
    // **S3**：歌词表条目数镜像（此时 `lyrics` 已由 `LyricsFromEnv()` 初始化完毕）。
    lyrics_count.store(static_cast<uint32_t>(lyrics.size()), std::memory_order_relaxed);
    // **S2c-d**：CC 日志限流状态（音频线程私有；-1 = 该 CC 尚未记录过）。
    for (int i = 0; i < 128; ++i) {
      cc_log_value[i] = -1;
      cc_log_ms[i] = -1;
      cc_unmapped_ms[i] = -1;
    }
  }

  clap_plugin_t plugin{};
  const clap_host_t* host = nullptr;
  // **K6 S1**：最小可见窗口状态（clap.gui/win32）。**只有宿主 main-thread 触碰**；
  // 音频线程/看门狗从不引用（线程纪律见 plugin/src/gui/plugin_gui.h）。
  oulive::PluginGui gui;

  // 与引擎的通道（音频线程只碰 shm）
  oulive::SharedMemory shm;
  std::atomic<bool> engine_ready{false};
  std::atomic<bool> state_synced{false};
  /// 本次激活是否已经把状态同步给引擎（`hello` 会触发引擎侧的时间线归零）。
  /// **必须保证每次激活恰好一次**：漏掉 ⇒ 复用时引擎读到上一次会话的陈旧音频；
  /// 重复 ⇒ 归零会把正在发声的音符抹掉。（V43 实测：看门狗先阻塞在读握手上，
  /// 归零被推迟约 1 s ⇒ 激活后约 1 秒没有新音频。）
  std::atomic<int64_t> next_sample_time{0};
  /// 我们**自己的**时间轴（样本数）。绝不能用宿主给的 `steady_time` 当绝对位置：
  /// FL 的 CLAP 承载层实测一直传 0，于是引擎的提交前沿永远停在 0、
  /// 插件也永远读 [0,128) 那段"音符之前"的静音 —— 表现就是"弹音符没声音"（真机踩到，见 V22）。
  std::atomic<int64_t> sample_position{0};
  std::atomic<double> params[kParamCount];
  std::atomic<uint32_t> active_notes{0};

  // ---- K6 S2c-0/b2：出站参数链 + 旋钮绑定（音频线程只读原子；主线程换绑）----
  /// 四旋钮当前等效 CC 号（`kCcMap[i].param` 为对应参数；`[bind] knobs=` 可换绑）。
  std::atomic<int32_t> knob_cc[oulive::kGuiKnobCount];
  /// 引擎侧"歌词选择 CC"的**有效号**（env 显式 > `[bind] cc` > 20；-1 = 关闭）。
  /// 插件只用它判定"哪些 CC 不是哑的"（未映射日志）与日志自述；选择语义在引擎侧。
  std::atomic<int32_t> lyric_cc{20};
  /// **K6 S4**：歌词选择的换算模式/减基（与引擎 `[bind] cc-mode` / `cc-base` 同源；
  /// 0 = linear（缺省） / 1 = direct）。UI 点选按它把"表下标"换算成 CC 值。
  std::atomic<int32_t> lyric_cc_mode{0};
  std::atomic<int32_t> lyric_cc_base{0};
  /// CC 0..127 的"引擎侧有去向"位图（旋钮 / 歌词选择 / 工程状态 cc_map）——音频线程读。
  std::atomic<uint64_t> mapped_cc[2] = {0, 0};

  // ---- K6 S2c-d：CC 日志限流（音频线程私有；无锁、无分配）----
  int32_t cc_log_value[128];      // 该 CC 上次记录的值（-1 = 未记录）
  int64_t cc_log_ms[128];         // 该 CC 上次记录的单调毫秒
  int64_t cc_unmapped_ms[128];    // 该 CC 上次"未映射"记录的单调毫秒（-1 = 未记录）

  // 音频线程用的预分配缓冲（**绝不在 process 里分配**）
  static constexpr int kMaxFrames = 4096;
  float scratch[kMaxFrames * 2] = {};

  // 看门狗（非音频线程）
  std::thread watchdog;
  std::atomic<bool> running{false};
  std::atomic<bool> stop_watchdog{false};
  std::atomic<uint32_t> underruns{0};
  std::atomic<uint32_t> overruns{0};
  std::atomic<uint32_t> restart_count{0};
  std::atomic<uint64_t> process_calls{0};
  std::atomic<uint64_t> process_audio_blocks{0};
  std::atomic<uint64_t> process_silent_blocks{0};
  std::atomic<uint64_t> process_bad_buffer{0};
  // **V73**：起音/停音的账（诊断"松开不停"用：起音 ≫ 停音 ⇒ 宿主没发 note_off ✗）
  std::atomic<uint64_t> notes_on_total{0};
  std::atomic<uint64_t> notes_off_total{0};
  // **V78 安全网**：按住数归零的时刻、以及本次空闲是否已经发过 panic
  // （"一个键都没按住就不该有任何声音" —— 漏发 note_off 时靠它兜底）
  int64_t hold_zero_since_ms = 0;
  bool idle_panic_sent = false;
  int64_t last_read_fail_log_ms = 0;   // V83：读失败诊断的限流
  uint32_t sample_rate = 48000;

  // ---- M2 params/state：随 DAW 工程保存的东西 ----
  std::string voicebank;                    // 音源目录
  // 歌词表（按顺序消耗）。默认值与解析都在 `LyricsFromEnv()` 里（见文件上方）——
  // **默认值曾经写死成 "a"**，对有 VCV 别名的音源来说这是灾难：别名形如 `a さG4` / `e あG4`
  // （`<前元音> <假名><音高>`），裸 `a` 只落成后缀命中 ⇒ 实测匹配到 `- aG4`（另一条录音 ✗）。
  // 现在可用环境变量指定：`OULIVE_LYRICS`，多个歌词之间用 `|` 分隔（歌词本身可能含空格，
  // 例如 VCV 的 `e あ`，所以不能用空格分隔）。
  //   例：OULIVE_LYRICS="e あ"
  //   例：OULIVE_LYRICS="a あ|e あ|i あ"
  // **S2c-b2**：`[bind]` 段随歌词表一起解析（`bind_kv` 必须先于 `lyrics` 声明）。
  std::vector<std::pair<std::string, std::string>> bind_kv;   // 新格式表 [bind]（插件侧接线用）
  std::vector<std::string> lyrics = LyricsFromEnv(&bind_kv);
  /// **S3**：歌词表条目数的**原子镜像**（GUI 只读；构造时与 `StateLoad` 换表后更新）。
  /// 语义 == `setLyrics` 推送侧的 `lyrics.size()`（引擎收到的就是这张表）——单一真值。
  std::atomic<uint32_t> lyrics_count{0};
  /// **S4**：歌词表**版本**（换表/装载工程后 +1；GUI 列表据此重建，稳态零拷贝）。
  std::atomic<uint32_t> lyrics_version{1};
  // 环境变量一旦显式设置，就**压过**工程里保存的旧歌词：否则用户在 FL 工程里存过 `a`，
  // 后面无论怎么设环境变量都会被状态回读覆盖（实测踩到）。
  bool lyrics_pinned = LyricsEnvConfigured();
  /// **S2c-b2**：`[bind] knobs=` 显式配置 ⇒ 旋钮绑定**压过**工程状态里的 `cc=` 行
  /// （歌词表是"真值来源"；与 `lyrics_pinned` 同精神）。未配置 ⇒ 状态行为与 S2b 完全一致。
  bool knobs_pinned = false;
  /// `[bind]` 段是否出现（仅诊断日志）。
  bool bind_seen = false;
  // key switch 区间（**V69 起可用环境变量配置**）：旋律弹到该音高区间内的音时，
  // 歌词指针复位到第一个音素（Alter/Ego 风格）——即"用低音区当复位键"。
  //   例：OULIVE_KEYSWITCH="36-47"   （C1..B1 作复位区）
  // 不设 = -1,-1（关闭，歌词表一直往下轮换）。
  KeySwitchRange key_switch_range = KeySwitchFromEnv();
  int key_switch_low = key_switch_range.low;
  int key_switch_high = key_switch_range.high;
  bool key_switch_pinned = key_switch_range.pinned;
  std::vector<std::pair<int, std::string>> cc_map{{1, "tension"}, {11, "breathiness"},
                                                  {2, "voicing"}, {4, "gender"}};
  std::mutex state_mutex;                   // 只保护上面这些"主线程数据"，音频线程不碰
  std::string last_handshake;               // 握手 JSON（控制面客户端要用 port/token）
  int lookahead_ms = -1;                    // 提交前瞻（ms）；由 activate 按宿主块长算出
  uint32_t max_host_frames = 0;             // 宿主一次 process 的最大块长（来自 activate）
  // 离线导出（bounce）判定：观测宿主索要样本的速度，显著快于实时即认为在导出。
  // 离线时允许插件阻塞等引擎供数（实时路径永不进入这条分支）。
  int64_t offline_start_ms = 0;
  int64_t offline_frames = 0;

#ifdef _WIN32
  HANDLE engine_process = nullptr;  // 引擎进程句柄（看门狗用）
  HANDLE engine_stdout = nullptr;   // 握手用的 stdout 管道读端
  HANDLE engine_stderr = nullptr;   // 引擎日志（转发进 plugin.log）
  uint32_t engine_pid = 0;
#else
  void* engine_process = nullptr;
  void* engine_stdout = nullptr;
  void* engine_stderr = nullptr;
  uint32_t engine_pid = 0;
#endif
};

// ---------------------------------------------------------------------------
// 落文件日志（M2 调试必需）
//
// DAW 里插件的 stderr 是看不到的（FL 的 Fruity Wrapper 会吞掉），所以所有诊断信息
// 一律写 `%LOCALAPPDATA%\OpenUtauLive\plugin.log`；引擎进程的 stderr 也会被转发进来。
// ---------------------------------------------------------------------------

std::mutex g_log_mutex;
std::FILE* g_log = nullptr;

void LogLine(const char* format, ...) {
  std::lock_guard<std::mutex> lock(g_log_mutex);
  if (!g_log) {
#ifdef _WIN32
    // 日志路径可用 OULIVE_LOG_PATH 覆盖：**我的自测必须写自己的文件**，
    // 否则会把用户 FL 现场的日志混在一起、甚至被我清掉（我已经犯过一次，
    // 结果让用户以为"FL 从没运行过插件"）。FL 里不会设这个变量，行为不变。
    std::string path;
    const char* override_path = std::getenv("OULIVE_LOG_PATH");
    if (override_path != nullptr && *override_path != '\0') {
      path = override_path;
      const size_t slash = path.find_last_of("\\/");
      if (slash != std::string::npos) CreateDirectoryA(path.substr(0, slash).c_str(), nullptr);
    } else {
      char dir[1024]{};
      const DWORD n = GetEnvironmentVariableA("LOCALAPPDATA", dir, sizeof(dir));
      path = (n > 0 && n < sizeof(dir)) ? std::string(dir) + "\\OpenUtauLive" : std::string(".");
      CreateDirectoryA(path.c_str(), nullptr);
      path += "\\plugin.log";
    }
    fopen_s(&g_log, path.c_str(), "a");
    if (g_log) {
      // **构建指纹**：宿主（FL）会缓存已扫描的插件，换了 .clap 却只做"查找已安装过的插件"时
      // 可能仍在跑旧二进制。把编译时间与自身文件的写入时间写进日志，就能一眼确认加载的是哪一版。
      char module_path[1024]{};
      HMODULE self_module = nullptr;
      GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS |
                             GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                         reinterpret_cast<LPCSTR>(&LogLine), &self_module);
      GetModuleFileNameA(self_module, module_path, sizeof(module_path));
      std::string write_time = "?";
      WIN32_FILE_ATTRIBUTE_DATA attrs{};
      if (GetFileAttributesExA(module_path, GetFileExInfoStandard, &attrs)) {
        ULARGE_INTEGER t{};
        t.LowPart = attrs.ftLastWriteTime.dwLowDateTime;
        t.HighPart = attrs.ftLastWriteTime.dwHighDateTime;
        const ULONGLONG unix_ms = (t.QuadPart - 116444736000000000ULL) / 10000ULL;
        char buf[64]{};
        std::snprintf(buf, sizeof(buf), "%llu", static_cast<unsigned long long>(unix_ms));
        write_time = buf;
      }
      std::fprintf(g_log, "==== OuLive 插件启动（pid=%lu）====\n",
                   static_cast<unsigned long>(GetCurrentProcessId()));
      std::fprintf(g_log, "[plugin] 构建=%s %s  文件=%s  文件写入时间(ms since epoch)=%s\n",
                   __DATE__, __TIME__, module_path, write_time.c_str());
      std::fflush(g_log);
    }
#endif
  }
  if (!g_log) return;
  va_list args;
  va_start(args, format);
  std::vfprintf(g_log, format, args);
  va_end(args);
  std::fprintf(g_log, "\n");
  std::fflush(g_log);
}

// ---------------------------------------------------------------------------
// **S2c-0 / S2c-b2 / S2c-d**：参数出站、旋钮绑定、CC 日志限流（全部在 plugin.cpp 内）
// ---------------------------------------------------------------------------

/// `[bind] knobs=` 值解析：恰好 4 个互不相同的 0..127 整数（逗号分隔，允许空白）。
bool ParseKnobCcs(const std::string& spec, int32_t out[oulive::kGuiKnobCount]) {
  int32_t vals[oulive::kGuiKnobCount] = {};
  int n = 0;
  size_t p = 0;
  while (p <= spec.size()) {
    const size_t comma = spec.find(',', p);
    const std::string tok =
        TrimWs(spec.substr(p, comma == std::string::npos ? std::string::npos : comma - p));
    if (tok.empty() || n >= oulive::kGuiKnobCount) return false;
    int v = 0;
    for (const char ch : tok) {
      if (ch < '0' || ch > '9') return false;
      v = v * 10 + (ch - '0');
      if (v > 127) return false;
    }
    vals[n++] = v;
    if (comma == std::string::npos) break;
    p = comma + 1;
  }
  if (n != oulive::kGuiKnobCount) return false;
  for (int i = 0; i < n; ++i) {
    for (int j = i + 1; j < n; ++j) {
      if (vals[i] == vals[j]) return false;   // 两个旋钮同号 ⇒ 语义不明，拒绝
    }
  }
  for (int i = 0; i < n; ++i) out[i] = vals[i];
  return true;
}

/// CC → 四旋钮的参数序号（0..3）；未命中返回 -1。**音频线程可调**（只读原子）。
int32_t KnobParamForCc(const Plugin* self, int32_t cc) {
  for (int i = 0; i < oulive::kGuiKnobCount; ++i) {
    if (self->knob_cc[i].load(std::memory_order_relaxed) == cc) {
      return static_cast<int32_t>(kCcMap[i].param);
    }
  }
  return -1;
}

/// 重建"引擎侧有去向"的 CC 位图（主线程；旋钮 + 歌词选择 + 工程 cc_map）。
void RebuildMappedCc(Plugin* self) {
  uint64_t lo = 0, hi = 0;
  auto set = [&](int cc) {
    if (cc < 0 || cc >= 128) return;
    if (cc < 64) lo |= (1ull << cc);
    else hi |= (1ull << (cc - 64));
  };
  {
    std::lock_guard<std::mutex> lock(self->state_mutex);
    for (const auto& kv : self->cc_map) set(kv.first);
  }
  for (int i = 0; i < oulive::kGuiKnobCount; ++i) set(self->knob_cc[i].load(std::memory_order_relaxed));
  set(self->lyric_cc.load(std::memory_order_relaxed));
  self->mapped_cc[0].store(lo, std::memory_order_relaxed);
  self->mapped_cc[1].store(hi, std::memory_order_relaxed);
}

/// 该 CC 是否在引擎侧有去向（音频线程可调）。
bool CcMapped(const Plugin* self, int cc) {
  if (cc < 0 || cc >= 128) return false;
  const uint64_t bits = self->mapped_cc[cc >> 6].load(std::memory_order_relaxed);
  return ((bits >> (cc & 63)) & 1ull) != 0;
}

/// 四旋钮换绑：原子表 + 引擎 `cc_map`（setMapping 内容）+ GUI 标签同源更新。
void ApplyKnobCcs(Plugin* self, const int32_t ccs[oulive::kGuiKnobCount]) {
  for (int i = 0; i < oulive::kGuiKnobCount; ++i) self->knob_cc[i].store(ccs[i]);
  {
    std::lock_guard<std::mutex> lock(self->state_mutex);
    self->cc_map.clear();
    for (int i = 0; i < oulive::kGuiKnobCount; ++i) {
      self->cc_map.emplace_back(ccs[i], kParams[kCcMap[i].param].id);
    }
  }
  oulive::GuiKnob knobs[oulive::kGuiKnobCount] = {};
  for (int i = 0; i < oulive::kGuiKnobCount; ++i) {
    knobs[i].cc = ccs[i];
    knobs[i].param = kCcMap[i].param;
    knobs[i].default_value = kParams[kCcMap[i].param].def;
  }
  oulive::GuiSetKnobs(&self->gui, knobs, oulive::kGuiKnobCount);
  RebuildMappedCc(self);
}

/// `[bind]` 段 → 插件侧接线（S2c-b2）。语义与引擎 B2 对齐：
///   · `cc` / `cc-mode` / `cc-base` = **引擎侧歌词选择**配置（引擎自己读同一文件；插件侧用 `cc`
///     判定"哪些 CC 不是哑的"并写日志，**不改变转发** ⇒ 命中的 CC 原样进事件环）；
///   · `knobs` = **插件层四旋钮映射**（新增可选键；缺省 = 1,11,2,4 = 现状）。换绑后
///     UI 标签 / 引擎 setMapping / 出站镜像三处同源跟随。
void ApplyBindConfig(Plugin* self) {
  const bool has_bind = !self->bind_kv.empty();
  self->bind_seen = has_bind;
  auto bind_value = [self](const char* key, std::string* out) {
    for (const auto& kv : self->bind_kv) {
      if (kv.first == key) { *out = kv.second; return true; }
    }
    return false;
  };

  // ---- knobs（插件层四旋钮映射）----
  int32_t ccs[oulive::kGuiKnobCount];
  for (int i = 0; i < oulive::kGuiKnobCount; ++i) ccs[i] = kCcMap[i].cc;
  std::string knobs_spec;
  const bool knobs_configured = bind_value("knobs", &knobs_spec);
  bool knobs_applied = false;
  if (knobs_configured) {
    if (ParseKnobCcs(knobs_spec, ccs)) {
      self->knobs_pinned = true;
      knobs_applied = true;
    } else {
      LogLine("[plugin] 表 [bind] knobs=`%s` 非法（须 4 个互不相同的 0–127 整数，逗号分隔）"
              "⇒ **保持默认 CC1/11/2/4**（不猜）", knobs_spec.c_str());
    }
  }
  ApplyKnobCcs(self, ccs);

  // ---- cc（引擎侧歌词选择；优先级与引擎一致：env 显式 > [bind] > 20）----
  int32_t effective_cc = 20;
  const char* env = std::getenv("OULIVE_CC_LYRIC");
  bool env_configured = false;
  if (env != nullptr && *env != '\0') {
    char* end = nullptr;
    const long v = std::strtol(env, &end, 10);
    if (end != env && *end == '\0' && v >= 0 && v <= 127) {
      effective_cc = static_cast<int32_t>(v);
      env_configured = true;
    }
  }
  std::string cc_spec;
  const bool bind_cc_present = bind_value("cc", &cc_spec);
  if (!env_configured && bind_cc_present) {
    if (cc_spec.empty()) {
      effective_cc = -1;   // 与引擎一致：空 = 关闭 CC 选择
    } else {
      char* end = nullptr;
      const long v = std::strtol(cc_spec.c_str(), &end, 10);
      if (end != cc_spec.c_str() && *end == '\0' && v >= 0 && v <= 127) {
        effective_cc = static_cast<int32_t>(v);
      } else {
        LogLine("[plugin] 表 [bind] cc=`%s` 非法（须 0–127 或空）⇒ 沿用 %d（与引擎同规则）",
                cc_spec.c_str(), effective_cc);
      }
    }
  }
  self->lyric_cc.store(effective_cc, std::memory_order_relaxed);

  // ---- cc-mode / cc-base（与引擎同口径：缺省 linear；direct 是新 opt-in 分支）----
  std::string mode = "linear";
  if (!bind_value("cc-mode", &mode) || mode.empty()) mode = "linear";
  // 与引擎一致：去空白 + 小写（引擎 `ApplyBindRegistry` 用 `Trim().ToLowerInvariant()`）。
  // 若两侧归一化不一致，S4 点选换算与引擎实际模式会分叉（S2c 起存在，本批顺手对齐）。
  mode = TrimWs(mode);
  for (char& ch : mode) {
    if (ch >= 'A' && ch <= 'Z') ch = static_cast<char>(ch - 'A' + 'a');
  }
  if (mode != "linear" && mode != "direct") {
    LogLine("[plugin] 表 [bind] cc-mode=`%s` 本批未实现（只认 linear/direct）⇒ 引擎按 linear",
            mode.c_str());
    mode = "linear";
  }
  int32_t cc_base = 0;
  std::string base_spec;
  if (bind_value("cc-base", &base_spec) && !base_spec.empty()) {
    char* end = nullptr;
    const long v = std::strtol(base_spec.c_str(), &end, 10);
    if (end != base_spec.c_str() && *end == '\0') cc_base = static_cast<int32_t>(v);
    else LogLine("[plugin] 表 [bind] cc-base=`%s` 非法（须整数）⇒ 忽略", base_spec.c_str());
  }

  // ---- word-mode（K6 S6）：与引擎 TableLoader/ApplyBindRegistry 同语义 ----
  // 插件侧只**解析存储 + 打日志**（取词行为在引擎）；未知值不猜 ⇒ 按缺省 sequence。
  // 容忍任何未名 `[bind]` 键（通用 `键 = 值` 解析已存储），绝不因 word-mode 报错/退回 legacy。
  std::string word_mode = "sequence";
  std::string wm_spec;
  const bool word_mode_present = bind_value("word-mode", &wm_spec);
  if (word_mode_present) {
    wm_spec = TrimWs(wm_spec);
    for (char& ch : wm_spec) {
      if (ch >= 'A' && ch <= 'Z') ch = static_cast<char>(ch - 'A' + 'a');
    }
    if (wm_spec == "sequence" || wm_spec.empty()) {
      word_mode = "sequence";
    } else if (wm_spec == "select") {
      word_mode = "select";
    } else {
      LogLine("[plugin] 表 [bind] word-mode=`%s` 未实现（只认 sequence/select）⇒ 按缺省 sequence",
              wm_spec.c_str());
    }
  }
  // **K6 S4**：把"歌词选择 CC + 换算模式 + 减基"交给 GUI（点选换算的唯一来源 = `[bind]`；
  // 与引擎同规则：env > [bind] > 20，mode 缺省 linear）。GUI 只读这些值，不改转发。
  const int32_t mode_code = (mode == "direct") ? 1 : 0;
  self->lyric_cc_mode.store(mode_code, std::memory_order_relaxed);
  self->lyric_cc_base.store(cc_base, std::memory_order_relaxed);
  oulive::GuiSetLyricBinding(&self->gui, effective_cc, mode_code, cc_base);
  RebuildMappedCc(self);

  // ---- 启动日志（一眼看清插件侧最终生效值）----
  const char* cc_source = env_configured ? "env" : (bind_cc_present ? "[bind]" : "缺省");
  LogLine("[plugin] 表 [bind] 插件侧激活：歌词选择 CC=%d（%s）｜cc-mode=%s｜cc-base=%d｜word-mode=%s%s｜"
          "旋钮 CC=%d,%d,%d,%d（%s）%s",
          effective_cc, cc_source, mode.c_str(), cc_base, word_mode.c_str(),
          word_mode_present ? "" : "（缺省）",
          ccs[0], ccs[1], ccs[2], ccs[3],
          knobs_applied ? "[bind] knobs" : "默认", has_bind ? "" : "（无 [bind] 段）");
  if (effective_cc >= 0) {
    for (int i = 0; i < oulive::kGuiKnobCount; ++i) {
      if (ccs[i] == effective_cc) {
        LogLine("[plugin] ⚠ [bind] cc=%d 与旋钮 CC 重号：引擎**先判歌词选择** ⇒ 该旋钮的 CC "
                "不会驱动参数（仍会出站镜像）；建议换号", effective_cc);
      }
    }
  }
}

/// **S2c-0**：把 `clap_event_param_value` / `PARAM_GESTURE_*` 推给宿主。
/// `kind`：0 = 值，1 = 手势开始，2 = 手势结束。`out == nullptr` ⇒ 不推（失效安全）。
bool PushOutParamEvent(const clap_output_events_t* out, uint32_t param, double value, uint32_t kind,
                       uint32_t flags, uint32_t time) {
  if (!out || !out->try_push || param >= kParamCount) return false;
  if (kind == 1 || kind == 2) {
    clap_event_param_gesture_t ev{};
    ev.header.size = sizeof(ev);
    ev.header.time = time;
    ev.header.space_id = CLAP_CORE_EVENT_SPACE_ID;
    ev.header.type = (kind == 1) ? CLAP_EVENT_PARAM_GESTURE_BEGIN : CLAP_EVENT_PARAM_GESTURE_END;
    ev.header.flags = 0;
    ev.param_id = param;
    return out->try_push(out, &ev.header);
  }
  clap_event_param_value_t ev{};
  ev.header.size = sizeof(ev);
  ev.header.time = time;
  ev.header.space_id = CLAP_CORE_EVENT_SPACE_ID;
  ev.header.type = CLAP_EVENT_PARAM_VALUE;
  ev.header.flags = flags;
  ev.param_id = param;
  ev.cookie = nullptr;
  ev.note_id = -1;
  ev.port_index = -1;
  ev.channel = -1;
  ev.key = -1;
  ev.value = value;
  return out->try_push(out, &ev.header);
}

/// main-thread UI sink：落 `params[]`（get_value 同步）+ 入出站环。
void PluginGuiParamSink(void* ctx, uint32_t param, double value, int32_t kind) {
  auto* self = static_cast<Plugin*>(ctx);
  if (!self || param >= kParamCount) return;
  if (kind == 0) {
    if (value < kParams[param].min) value = kParams[param].min;
    if (value > kParams[param].max) value = kParams[param].max;
    self->params[param].store(value);   // 宿主 get_value 立即与屏上滑条一致
  }
  self->gui.PushParamEvent(param, value, static_cast<uint32_t>(kind));
}

/// 把出站环里的 UI 事件推给宿主（process 音频线程 / params.flush 主线程均可调）。
/// `main_thread`：true ⇒ 日志走 `LogLine`（flush 是主线程）；false ⇒ 走无锁日志环（音频线程）。
void DrainParamOutToHost(Plugin* self, const clap_output_events_t* out, uint32_t time,
                         bool main_thread) {
  if (!out) return;
  const uint32_t n = self->gui.DrainParamEvents([self, out, time](const oulive::GuiParamEvent& e) {
    if (PushOutParamEvent(out, e.param, e.value, e.kind, e.flags, time)) {
      self->gui.param_out_emitted.fetch_add(1, std::memory_order_relaxed);
    } else {
      self->gui.param_out_failed.fetch_add(1, std::memory_order_relaxed);
    }
  });
  if (n == 0) return;
  static std::atomic<uint32_t> logged{0};
  const uint32_t seq = logged.fetch_add(1, std::memory_order_relaxed);
  const bool due = (seq < 24) || (seq % 64 == 0);
  if (!due) return;
  if (main_thread) {
    LogLine("[plugin] 出站参数事件 %u 条（UI→宿主；params.flush 主线程发出）", n);
  } else {
    self->gui.AudioLog("[plugin] 出站参数事件 %u 条（UI→宿主；process 音频线程发出）", n);
  }
}

/// 宿主参数变化（自动化 / 链接）→ 面板滑条跟随（S2c-0；§20 的"参数→UI 跟随"）。
void NoteParamToUi(Plugin* self, uint32_t param, double value) {
  if (param >= static_cast<uint32_t>(kParamCount)) return;
  for (int i = 0; i < oulive::kGuiKnobCount; ++i) {
    if (kCcMap[i].param == param) {   // 歌词参数（4）没有滑条 ⇒ 不命中
      oulive::PluginGui::NoteCc(&self->gui, self->knob_cc[i].load(std::memory_order_relaxed),
                                static_cast<float>(value));
      return;
    }
  }
}

/// **S2c-d**：每号首条 + 变化节流（1 s/条）——取代"进程级前 16 条额度"。
bool CcLogDue(Plugin* self, int32_t cc, uint32_t raw) {
  if (cc < 0 || cc >= 128) return false;
  const int64_t now = NowMs();
  if (self->cc_log_value[cc] < 0) {
    self->cc_log_value[cc] = static_cast<int32_t>(raw);
    self->cc_log_ms[cc] = now;
    return true;
  }
  if (self->cc_log_value[cc] != static_cast<int32_t>(raw) && now - self->cc_log_ms[cc] >= 1000) {
    self->cc_log_value[cc] = static_cast<int32_t>(raw);
    self->cc_log_ms[cc] = now;
    return true;
  }
  return false;
}

/// **S2c-d**：未映射 CC 每号 1 s 一条（首条立即）。
bool CcUnmappedLogDue(Plugin* self, int32_t cc) {
  if (cc < 0 || cc >= 128) return false;
  const int64_t now = NowMs();
  if (self->cc_unmapped_ms[cc] < 0 || now - self->cc_unmapped_ms[cc] >= 1000) {
    self->cc_unmapped_ms[cc] = now;
    return true;
  }
  return false;
}

#if defined(_WIN32)
/// 把引擎进程的 stderr 一行行转发进日志（DAW 里这是唯一能看到引擎在干什么的途径）。
void EngineStderrThread(Plugin* self);
#endif

// ---------------------------------------------------------------------------
// 拉起引擎（非音频线程：activate / 看门狗）
// ---------------------------------------------------------------------------

#ifdef _WIN32

std::string DirectoryOfCurrentModule() {
  HMODULE self = nullptr;
  if (!GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS |
                              GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                          reinterpret_cast<LPCSTR>(&DirectoryOfCurrentModule), &self)) {
    return {};
  }
  char path[1024]{};
  const DWORD len = GetModuleFileNameA(self, path, sizeof(path));
  if (len == 0 || len >= sizeof(path)) return {};
  std::string dir(path, len);
  const size_t slash = dir.find_last_of("\\/");
  return slash == std::string::npos ? std::string{} : dir.substr(0, slash + 1);
}

/// 引擎可执行文件的位置，按优先级：
///   ① 环境变量 `OULIVE_ENGINE_EXE`（开发/调试）
///   ② **插件自身所在目录**（部署形态：引擎与 .clap 放一起，DAW 里没有环境变量）
///   ③ 同目录下的 `engine\` 子目录（本仓库的构建输出布局）
///   ④ 交给 PATH
std::string ResolveEngineExe() {
  char buf[1024]{};
  DWORD n = GetEnvironmentVariableA("OULIVE_ENGINE_EXE", buf, sizeof(buf));
  if (n > 0 && n < sizeof(buf)) return std::string(buf, n);
  const std::string dir = DirectoryOfCurrentModule();
  if (!dir.empty()) {
    const std::string same_dir = dir + "OuLive.Engine.exe";
    if (GetFileAttributesA(same_dir.c_str()) != INVALID_FILE_ATTRIBUTES) return same_dir;
    const std::string nested = dir + "engine\\OuLive.Engine.exe";
    if (GetFileAttributesA(nested.c_str()) != INVALID_FILE_ATTRIBUTES) return nested;
  }
  return "OuLive.Engine.exe";
}

std::string ResolveVoicebank() {
  char buf[1024]{};
  DWORD n = GetEnvironmentVariableA("OULIVE_VOICEBANK", buf, sizeof(buf));
  if (n > 0 && n < sizeof(buf)) return std::string(buf, n);
  return {};  // 空 = 引擎用合成音源（自检场景）
}

bool SpawnEngine(Plugin* self) {
  SECURITY_ATTRIBUTES sa{};
  sa.nLength = sizeof(sa);
  sa.bInheritHandle = TRUE;
  HANDLE out_read = nullptr, out_write = nullptr;
  if (!CreatePipe(&out_read, &out_write, &sa, 0)) return false;
  SetHandleInformation(out_read, HANDLE_FLAG_INHERIT, 0);
  // 引擎的 stderr 也收进来：DAW 里看不到它的控制台，这是唯一能看到引擎在干什么的途径
  HANDLE err_read = nullptr, err_write = nullptr;
  if (!CreatePipe(&err_read, &err_write, &sa, 0)) {
    CloseHandle(out_read);
    CloseHandle(out_write);
    return false;
  }
  SetHandleInformation(err_read, HANDLE_FLAG_INHERIT, 0);

  std::string cmd = "\"" + ResolveEngineExe() + "\"";
  cmd += " --sample-rate " + std::to_string(self->sample_rate);
  std::string voicebank = ResolveVoicebank();
  if (!voicebank.empty()) cmd += " --voicebank \"" + voicebank + "\"";
  // 提交前瞻：默认 40 ms。它是**附加延迟**，但换来的抖动容限是"不卡顿"的关键——
  // 引擎默认只算到 ~12 ms，后台预热/GC 随便一下就吃穿了。引擎据此设置 RenderAheadFrames，
  // 插件再原样作为 PDC 上报，所以两侧看到的是同一个数。
  if (self->lookahead_ms > 0) cmd += " --lookahead-ms " + std::to_string(self->lookahead_ms);
  // **V83：必须把宿主的最大块长告诉引擎** ✗ —— 否则引擎内部全按默认 128 帧算
  // （首块 = ceil(128/hop)+1 = 2 帧 = 20 ms、渲染前瞻只多 2×128 样本 ✗），
  // 而宿主一次 `process` 要读**整块**（FL 默认 4096 帧 = 93 ms）⇒ 永远读不满 ⇒ **完全没声音** ✗。
  // 真机/本地证据：4096 帧时检查器报"30 秒内没有出声"，引擎日志 `block=128` ✗。
  // 传 `max_frames`（CLAP 在 activate 里申报的上限）即可；宿主不会超过它自己申报的上限 ✓。
  if (self->max_host_frames > 0) cmd += " --block " + std::to_string(self->max_host_frames);
  // ①：插件拥有共享内存，引擎附着上来
  cmd += " --attach-shm \"" + self->shm.name() + "\"";
  LogLine("[plugin] 启动引擎：%s", cmd.c_str());

  STARTUPINFOA si{};
  si.cb = sizeof(si);
  si.dwFlags = STARTF_USESTDHANDLES;
  si.hStdOutput = out_write;
  si.hStdError = err_write;
  si.hStdInput = nullptr;

  PROCESS_INFORMATION pi{};
  std::vector<char> mutable_cmd(cmd.begin(), cmd.end());
  mutable_cmd.push_back('\0');
  BOOL ok = CreateProcessA(nullptr, mutable_cmd.data(), nullptr, nullptr, TRUE,
                           CREATE_NO_WINDOW, nullptr, nullptr, &si, &pi);
  CloseHandle(out_write);
  CloseHandle(err_write);
  if (!ok) {
    CloseHandle(out_read);
    CloseHandle(err_read);
    LogLine("[plugin] **CreateProcess 失败** err=%lu（引擎路径：%s）", GetLastError(),
            ResolveEngineExe().c_str());
    return false;
  }
  CloseHandle(pi.hThread);
  if (self->engine_process) CloseHandle(self->engine_process);
  if (self->engine_stdout) CloseHandle(self->engine_stdout);
  if (self->engine_stderr) CloseHandle(self->engine_stderr);
  self->engine_process = pi.hProcess;
  self->engine_stdout = out_read;
  self->engine_stderr = err_read;
  self->engine_pid = pi.dwProcessId;
  std::thread([self] { EngineStderrThread(self); }).detach();
  LogLine("[plugin] 引擎已启动 pid=%lu（attach shm=%s）",
          static_cast<unsigned long>(pi.dwProcessId), self->shm.name().c_str());
  return true;
}

/// 把引擎的 stderr 一行行转发进 plugin.log（引擎退出后管道关闭，线程自然结束）。
void EngineStderrThread(Plugin* self) {
  std::string line;
  char c = 0;
  DWORD got = 0;
  for (;;) {
    HANDLE handle = self->engine_stderr;
    if (!handle) break;
    if (!ReadFile(handle, &c, 1, &got, nullptr) || got == 0) break;
    if (c == '\n') {
      LogLine("[engine] %s", line.c_str());
      line.clear();
      continue;
    }
    if (c != '\r') line.push_back(c);
    if (line.size() > 4096) {
      LogLine("[engine] %s", line.c_str());
      line.clear();
    }
  }
  LogLine("[plugin] 引擎日志管道关闭（进程已退出）");
}

/// 读一行（stderr 日志无关紧要，这里只读 stdout 的握手 JSON）。
std::string ReadHandshakeLine(Plugin* self, int timeout_ms) {
  std::string line;
  char c = 0;
  DWORD got = 0;
  auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(timeout_ms);
  while (std::chrono::steady_clock::now() < deadline) {
    DWORD avail = 0;
    if (!self->engine_stdout) return line;
    if (!PeekNamedPipe(self->engine_stdout, nullptr, 0, nullptr, &avail, nullptr)) return line;
    if (avail == 0) {
      // 进程已经死了就别再等
      DWORD code = 0;
      if (self->engine_process && GetExitCodeProcess(self->engine_process, &code) && code != STILL_ACTIVE) return line;
      std::this_thread::sleep_for(std::chrono::milliseconds(5));
      continue;
    }
    if (!ReadFile(self->engine_stdout, &c, 1, &got, nullptr) || got == 0) return line;
    if (c == '\n') return line;
    line.push_back(c);
  }
  return line;
}

#else  // 非 Windows：M2 只面向 Windows（DAW 场景），这里给出可编译的退化实现

bool SpawnEngine(Plugin*) { return false; }
std::string ReadHandshakeLine(Plugin*, int) { return {}; }

#endif

/// 从握手 JSON 里取一个字符串字段（够用即可，不引 JSON 库）。
std::string JsonField(const std::string& json, const char* key) {
  std::string needle = std::string("\"") + key + "\":\"";
  size_t at = json.find(needle);
  if (at == std::string::npos) return {};
  at += needle.size();
  std::string value;
  for (; at < json.size(); ++at) {
    char c = json[at];
    if (c == '\\' && at + 1 < json.size()) {  // 处理 \\ 转义（shmName 里含反斜杠）
      value.push_back(json[++at]);
      continue;
    }
    if (c == '"') break;
    value.push_back(c);
  }
  return value;
}

// 前向声明：实现在下面（控制面那一段），看门狗线程要用它
void PushStateToEngine(Plugin* self, const std::string& handshake);

/// 看门狗：异步等握手 → 就绪；之后监控进程，死了就重启（共享内存仍归插件，所以能无缝续上）。
void WatchdogThread(Plugin* self) {
  // **复用路径上不能再去读握手**：管道里已经没有握手行了，`ReadHandshakeLine` 会一直阻塞
  // （最长 20 s），而它后面就是 `PushStateToEngine` ⇒ 引擎侧的时间线归零被推迟
  // ⇒ 实测"每次激活约 0.98 s 没声音"。所以：本次激活若已同步过，就直接用存下来的握手。
  const bool already_synced = self->state_synced.load(std::memory_order_acquire);
  std::string handshake = already_synced ? self->last_handshake : ReadHandshakeLine(self, 20000);
  if (!handshake.empty()) {
    std::string shm_name = JsonField(handshake, "shmName");
    // 附着模式下引擎用的是我们给的名字；这里做一次一致性校验并置就绪
    if (shm_name.empty() || shm_name == self->shm.name()) {
      self->engine_ready.store(true, std::memory_order_release);
      self->last_handshake = handshake;
      // 把歌词表与 CC 映射同步给引擎（契约 §3 的 setLyrics / setMapping）。
      // 放在看门狗线程里：activate 不能因为一次 TCP 往返而阻塞宿主。
      // **但每次激活只能同步一次**：`hello` 会触发引擎时间线归零，重复发会把正在发声的音符抹掉。
      if (!self->state_synced.exchange(true, std::memory_order_acq_rel)) {
        PushStateToEngine(self, handshake);
      }
      std::fprintf(stderr, "[plugin] 引擎就绪（shm=%s）\n", self->shm.name().c_str());
    } else {
      std::fprintf(stderr, "[plugin] 握手里的 shm 名不符：%s vs %s\n", shm_name.c_str(),
                   self->shm.name().c_str());
    }
  } else {
    std::fprintf(stderr, "[plugin] **握手超时**：继续以静音运行，稍后重试启动引擎\n");
  }

  while (!self->stop_watchdog.load()) {
#ifdef _WIN32
    if (self->engine_process) {
      DWORD code = 0;
      if (GetExitCodeProcess(self->engine_process, &code) && code != STILL_ACTIVE) {
        std::fprintf(stderr, "[plugin] **引擎退出（code=%lu），重启**\n", static_cast<unsigned long>(code));
        self->engine_ready.store(false, std::memory_order_release);
        self->restart_count.fetch_add(1);
        if (SpawnEngine(self)) {
          std::string hs = ReadHandshakeLine(self, 20000);
          if (!hs.empty()) {
            self->engine_ready.store(true, std::memory_order_release);
            std::fprintf(stderr, "[plugin] 引擎已重启并重新就绪\n");
          }
        } else {
          std::fprintf(stderr, "[plugin] 引擎重启失败（将以静音继续）\n");
        }
      }
    }
    // 心跳兜底：进程还在但长时间不提交，也算不健康
    if (self->shm.IsOpen() && !self->shm.IsEngineAlive(
            std::chrono::duration_cast<std::chrono::milliseconds>(
                std::chrono::steady_clock::now().time_since_epoch()).count(),
            kHeartbeatTimeoutMs)) {
      self->engine_ready.store(false, std::memory_order_release);
    }
#endif
    // **F-6**：无 GUI（宿主不泵 WM_TIMER）时的运行期排空点 —— 看门狗是非音频线程，
    // 且与 GUI/deactivate 的排空共用 CAS 认领 ⇒ 多消费者安全。满 256 条丢弃的老问题消失。
    oulive::GuiFlushLog(&self->gui);
    // **S2c-0**：CC 镜像置的 pending 在无 GUI 时也能被消费（request_flush 标注 thread-safe、
    // 仅禁 audio-thread；看门狗满足）。有 GUI 时通常由 WM_TIMER 先消费。
    if (self->gui.host_flush_pending.exchange(false, std::memory_order_acq_rel)) {
      oulive::GuiRequestHostFlush(&self->gui);
    }
    std::this_thread::sleep_for(std::chrono::milliseconds(200));
  }
}

// ---------------------------------------------------------------------------
// 生命周期
// ---------------------------------------------------------------------------

bool PluginInit(const clap_plugin_t* plugin) {
  // 这里不做重活：采样率要到 activate 才知道，所以建环与拉引擎都放在 activate。
  // 但把**宿主身份**记下来：日志里一眼就能分清是 FL 还是我的迷你校验器在跑
  // （我为此浪费过一轮：用 -TotalCount 取到的是旧条目，看起来像 FL 的其实是自测）。
  auto* self = static_cast<Plugin*>(plugin->plugin_data);
  if (self && self->host) {
    LogLine("[plugin] 宿主：name=%s vendor=%s version=%s",
            self->host->name ? self->host->name : "?",
            self->host->vendor ? self->host->vendor : "?",
            self->host->version ? self->host->version : "?");
  } else {
    LogLine("[plugin] 宿主：未知（host 指针为空）");
  }
  // **把歌词来源写进日志**：真机反馈"没办法改插件歌词，唱的音素是预置的"。
  // 现在支持 `OULIVE_LYRICS`（`|` 分隔）。这一行用于确认"环境变量到底读到没有"——
  // 我上一版改完没生效，先让插件自证，不再靠推断。
  {
    std::lock_guard<std::mutex> lock(self->state_mutex);
    std::string joined;
    for (size_t i = 0; i < self->lyrics.size(); ++i) {
      if (i) joined += " | ";
      joined += self->lyrics[i];
    }
    const char* env = std::getenv("OULIVE_LYRICS");
    LogLine("[plugin] 歌词表 = [%s]（%zu 个）｜OULIVE_LYRICS=%s",
            joined.c_str(), self->lyrics.size(), env ? env : "（未设置）");
  }
  return true;
}

void PluginDestroy(const clap_plugin_t* plugin) {
  auto* self = static_cast<Plugin*>(plugin->plugin_data);
  // **K6 S1**：GUI 资源兜底清理（宿主若已调 gui->destroy 则这里是幂等 no-op）。
  oulive::GuiRelease(&self->gui);
  self->stop_watchdog.store(true);
  if (self->watchdog.joinable()) self->watchdog.join();
#ifdef _WIN32
  if (self->engine_process) {
    TerminateProcess(self->engine_process, 0);
    CloseHandle(self->engine_process);
    self->engine_process = nullptr;
  }
  if (self->engine_stdout) {
    CloseHandle(self->engine_stdout);
    self->engine_stdout = nullptr;
  }
#endif
  self->shm.Close();
  delete self;
}

bool PluginActivate(const clap_plugin_t* plugin, double sample_rate, uint32_t min_frames,
                    uint32_t max_frames) {
  auto* self = static_cast<Plugin*>(plugin->plugin_data);
  // **F-6**：activate 是主线程 ⇒ 排空上一次会话/激活遗留在音频日志环里的诊断
  // （无 GUI 场景下这是"进入新会话前"的兜底落盘点；运行期另有看门狗 tick）。
  oulive::GuiFlushLog(&self->gui);
  self->sample_rate = static_cast<uint32_t>(sample_rate);
  self->sample_position.store(0, std::memory_order_relaxed);   // 新一次激活从 0 开始计时
  self->max_host_frames = max_frames;
  // **前瞻必须盖过宿主一次 process 的块长**——这是"周期性卡顿"的根因：
  // 引擎只提交到 `播放头 + 前瞻`，若前瞻小于块长，每个块的后半段都还没提交，
  // 插件只能填静音 ⇒ 卡顿周期正好等于块率（FL 大缓冲下实测约 12 Hz ≈ 4096 帧 @48k）。
  // CLAP 在 activate 里给了 min/max_frames_count，正是用来定这件事的（早先我把这两个参数忽略了）。
  int lookahead_ms = 40;   // 基础值：吸收引擎侧 GC/磁盘抖动
  if (sample_rate > 1.0 && max_frames > 0) {
    const int block_ms = static_cast<int>(max_frames * 1000.0 / sample_rate) + 1;
    lookahead_ms = block_ms + 15;                       // 一个整块 + 余量
  }
  // **下限兜底**：FL 的 Fruity Wrapper 未必如实申报 max_frames（若申报 0/1，按块长算就回到 40 ms，
  // 卡顿会原样保留）。所以这里给一个足够盖住大缓冲的默认值；
  // 代价是附加延迟变大（PDC 会如实上报），可用 OULIVE_LOOKAHEAD_MS 调小。
  // **回退到 40 ms**：把它抬到 150 ms 后用户反馈"卡顿不变"，而日志显示 commit = 播放头 + 7200
  // （正是这个抬高值），怀疑会牵动提交/渲染的前沿行为。先回到"能出声那版"附近的取值。
  constexpr int kLookaheadFloorMs = 40;
  if (lookahead_ms < kLookaheadFloorMs) lookahead_ms = kLookaheadFloorMs;
  const char* lookahead_env = std::getenv("OULIVE_LOOKAHEAD_MS");
  if (lookahead_env) {
    const int override_ms = std::atoi(lookahead_env);
    if (override_ms > 0) lookahead_ms = override_ms;
  }
  self->lookahead_ms = lookahead_ms;
  LogLine("[plugin] 提交前瞻 = %d ms（宿主块 %u..%u 帧 @ %.0f Hz；OULIVE_LOOKAHEAD_MS 可覆盖）",
          self->lookahead_ms, min_frames, max_frames, sample_rate);
  // ①共享内存由插件创建（引擎 --attach-shm 附着）
  char name[128]{};
  std::snprintf(name, sizeof(name), "Local\\OuLivePlugin.%lu", static_cast<unsigned long>(GetCurrentProcessId()));
  // **复用路径**：deactivate 不再杀引擎，所以再次 activate 时引擎往往还活着。
  // 此时既不重建共享内存也不重启引擎——直接沿用，只把看门狗重新拉起来。
  const bool reuse = self->shm.IsOpen() && self->engine_process != nullptr &&
                     self->sample_rate == static_cast<uint32_t>(sample_rate);
  if (!reuse) {
    // 诊断：把三个条件都打出来（不要靠猜——V43 我就是先猜了一轮）
    LogLine("[plugin] activate：不复用（共享内存打开=%d 引擎句柄=%d 采样率 %u→%u）",
            self->shm.IsOpen() ? 1 : 0, self->engine_process != nullptr ? 1 : 0,
            self->sample_rate, static_cast<uint32_t>(sample_rate));
  }
  if (reuse) {
    LogLine("[plugin] activate：复用仍然存活的引擎与共享内存（不重启、不重建）");
    self->engine_ready.store(true, std::memory_order_release);
    // **同步做状态推送**（而不是交给看门狗）：`hello` 会让引擎把时间线归零，
    // 而看门狗在复用路径上会先阻塞"重读握手行"（管道里已经没有握手了）——
    // 归零因此被推迟约 1 s，这 1 s 内引擎不提交新音频、插件读到环里的陈旧内容
    // ⇒ 实测"每次激活约 0.98 s 没声音"。放在这里同步做，激活即可出声。
    self->state_synced.store(false, std::memory_order_release);
    if (!self->last_handshake.empty()) PushStateToEngine(self, self->last_handshake);
    self->state_synced.store(true, std::memory_order_release);
    self->stop_watchdog.store(false);
    self->watchdog = std::thread([self] { WatchdogThread(self); });
    return true;
  }
  // param_count 必须与引擎侧的 ParamCount 一致（引擎是 64）：传小了映射会偏小，
  // 引擎一写参数区就越界。这里用协议里的 OU_LIVE_MAX_PARAMS。
  if (!self->shm.Create(name, self->sample_rate, 2, 65536, 4096, OU_LIVE_MAX_PARAMS)) {
    std::fprintf(stderr, "[plugin] **共享内存创建失败**，将以静音运行\n");
    return true;  // 不阻塞宿主：静音降级
  }
  // ②拉起引擎：**这里必须真的拉一次**——看门狗只负责"引擎死了再重启"，
  //   早先漏了这一句，于是引擎从未启动、表现就是"握手超时、一直静音"（M2 联调踩到）。
  if (!SpawnEngine(self)) {
    std::fprintf(stderr, "[plugin] **引擎拉起失败**（检查 OULIVE_ENGINE_EXE），将以静音运行\n");
  }
  self->stop_watchdog.store(false);
  self->watchdog = std::thread([self] { WatchdogThread(self); });
  return true;
}

void PluginDeactivate(const clap_plugin_t* plugin) {
  auto* self = static_cast<Plugin*>(plugin->plugin_data);
  self->stop_watchdog.store(true);
  if (self->watchdog.joinable()) self->watchdog.join();
  // **保留引擎与共享内存**（V43）：FL 一个会话里 activate/deactivate 约 10 次，
  // 而每次重启引擎都要重新装载音源（816 个文件 ≈ 1 s）⇒ **每次激活约 1 s 硬静音**，
  // 用户听到的就是"只要演奏就周期性静音/发声"。
  // 本地 `--activate-cycles` 实测：修前 **1.14 s/次**；复用路径（下方 activate 里的 `reuse`）已就绪。
  //
  // V29 的教训：上一轮"保留引擎"导致内存耗尽（FL 扫描时会反复创建插件实例，
  // 每个实例留一个约 500 MB 的引擎）⇒ **FL 卡死**。这次两道安全阀：
  //   ① `PluginDestroy` 仍然结束引擎（宿主真正销毁实例时不会漏）；
  //   ② **引擎自己空闲超时退出**（`OULIVE_IDLE_EXIT_S`，默认 60 s；见 EngineHost 主循环）
  //      ⇒ 即使宿主既不 deactivate 也不 destroy，泄漏也是有界的、会自行回收。
  self->engine_ready.store(false, std::memory_order_release);
  // **F-5**：deactivate 是主线程 ⇒ 这里顺手排空音频线程日志环（音频线程零文件 I/O 的兜底落盘点；
  // GUI 未开/宿主不泵 `WM_TIMER` 时，这里至少把环里剩余的诊断落盘）。
  oulive::GuiFlushLog(&self->gui);
  LogLine("[plugin] deactivate：保留引擎与共享内存（供复用；引擎空闲会自行退出）");
}

bool PluginStartProcessing(const clap_plugin_t*) {
  return true;  // 预分配已完成（成员数组），此处不做任何分配
}

void PluginStopProcessing(const clap_plugin_t*) {}

void PluginReset(const clap_plugin_t* plugin) {
  auto* self = static_cast<Plugin*>(plugin->plugin_data);
  ou_live_event_t ev{};
  ev.type = OU_LIVE_EV_PANIC;
  self->shm.PushEvent(ev);
  self->active_notes.store(0);
}

// ---------------------------------------------------------------------------
// 控制面客户端（M2）：setLyrics / setMapping 走契约里的 TCP+JSON
//
// 为什么必须走控制面而不是事件环：歌词表是"整张表"而不是逐音符事件，
// 契约（docs/01-ipc-protocol.md §3）就是把它定义成控制面消息的。
// 这个客户端只在非音频线程上跑（activate 之后 / state load 时）。
// ---------------------------------------------------------------------------

struct ControlClient {
#ifdef _WIN32
  SOCKET sock = INVALID_SOCKET;
  std::string buffer;

  bool Connect(uint16_t port) {
    WSADATA wsa{};
    WSAStartup(MAKEWORD(2, 2), &wsa);
    sock = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (sock == INVALID_SOCKET) return false;
    sockaddr_in addr{};
    addr.sin_family = AF_INET;
    addr.sin_port = htons(port);
    inet_pton(AF_INET, "127.0.0.1", &addr.sin_addr);
    if (connect(sock, reinterpret_cast<sockaddr*>(&addr), sizeof(addr)) != 0) {
      Close();
      return false;
    }
    return true;
  }

  void Close() {
    if (sock != INVALID_SOCKET) {
      closesocket(sock);
      sock = INVALID_SOCKET;
    }
  }

  bool SendLine(const std::string& line) {
    if (sock == INVALID_SOCKET) return false;
    std::string with_newline = line + "\n";
    size_t sent = 0;
    while (sent < with_newline.size()) {
      int n = send(sock, with_newline.data() + sent, static_cast<int>(with_newline.size() - sent), 0);
      if (n <= 0) return false;
      sent += static_cast<size_t>(n);
    }
    return true;
  }

  /// 读到一行（含超时）；返回空 = 失败/超时。
  std::string ReadLine(int timeout_ms) {
    auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(timeout_ms);
    while (std::chrono::steady_clock::now() < deadline) {
      size_t at = buffer.find('\n');
      if (at != std::string::npos) {
        std::string line = buffer.substr(0, at);
        buffer.erase(0, at + 1);
        return line;
      }
      fd_set set;
      FD_ZERO(&set);
      FD_SET(sock, &set);
      timeval tv{0, 20000};   // 20 ms
      if (select(0, &set, nullptr, nullptr, &tv) <= 0) continue;
      char chunk[512];
      int n = recv(sock, chunk, sizeof(chunk), 0);
      if (n <= 0) return {};
      buffer.append(chunk, static_cast<size_t>(n));
    }
    return {};
  }
#else
  bool Connect(uint16_t) { return false; }
  void Close() {}
  bool SendLine(const std::string&) { return false; }
  std::string ReadLine(int) { return {}; }
#endif
};

/// 从握手 JSON 里取一个整数字段（port）。
int JsonIntField(const std::string& json, const char* key) {
  std::string needle = std::string("\"") + key + "\":";
  size_t at = json.find(needle);
  if (at == std::string::npos) return -1;
  at += needle.size();
  return std::atoi(json.c_str() + at);
}

std::string JsonEscape(const std::string& in) {
  std::string out;
  for (char c : in) {
    if (c == '\\' || c == '"') {
      out.push_back('\\');
      out.push_back(c);
    } else {
      out.push_back(c);
    }
  }
  return out;
}

/// 把歌词表与 CC 映射发给引擎（契约 §3 的 setLyrics / setMapping）。
void PushStateToEngine(Plugin* self, const std::string& handshake) {
  const int port = JsonIntField(handshake, "port");
  std::string token = JsonField(handshake, "token");
  if (port <= 0) {
    std::fprintf(stderr, "[plugin] 握手里没有 port，跳过控制面同步\n");
    return;
  }
  ControlClient client;
  if (!client.Connect(static_cast<uint16_t>(port))) {
    std::fprintf(stderr, "[plugin] 控制面连接失败（port=%d）\n", port);
    return;
  }
  std::string hello = "{\"id\":\"1\",\"type\":\"hello\",\"token\":\"" + JsonEscape(token) + "\"}";
  client.SendLine(hello);
  client.ReadLine(2000);

  std::lock_guard<std::mutex> lock(self->state_mutex);
  std::string lyrics = "[";
  for (size_t i = 0; i < self->lyrics.size(); ++i) {
    lyrics += (i ? ",\"" : "\"") + JsonEscape(self->lyrics[i]) + "\"";
  }
  lyrics += "]";
  std::string map = "[";
  for (size_t i = 0; i < self->cc_map.size(); ++i) {
    if (i != 0) map += ",";
    // 注意：早先写成 (i ? ",{" : "{\"cc\":") 会在第 2 条起丢掉 "cc" 键，
    // 拼出 ,{11,...} 这种非法 JSON，引擎直接判"控制连接异常"（日志里抓到过）。
    map += "{\"cc\":" + std::to_string(self->cc_map[i].first) +
           ",\"target\":\"" + JsonEscape(self->cc_map[i].second) + "\",\"curve\":\"linear\"}";
  }
  map += "]";
  std::string set_lyrics = "{\"id\":\"2\",\"type\":\"setLyrics\",\"lines\":[" + lyrics + "],\"keySwitchLow\":" +
                           std::to_string(self->key_switch_low) + ",\"keySwitchHigh\":" +
                           std::to_string(self->key_switch_high) + "}";
  std::string set_mapping = "{\"id\":\"3\",\"type\":\"setMapping\",\"map\":" + map + "}";
  client.SendLine(set_lyrics);
  client.ReadLine(2000);
  client.SendLine(set_mapping);
  client.ReadLine(2000);
  client.Close();
  std::fprintf(stderr, "[plugin] 已把歌词表（%zu 个）与 CC 映射（%zu 条）同步给引擎\n",
               self->lyrics.size(), self->cc_map.size());
}

// ---------------------------------------------------------------------------
// 音频线程：唯一允许做的事就是"写事件 + 读环 + 拷贝"
// ---------------------------------------------------------------------------

void PushNote(Plugin* self, int32_t type, int32_t key, int32_t channel, float velocity, int64_t when) {
  ou_live_event_t ev{};
  ev.type = type;
  ev.a = key;
  ev.b = channel;
  ev.value = velocity;
  ev.sample_time = when;
  if (!self->shm.PushEvent(ev)) self->overruns.fetch_add(1);
}

void PushCc(Plugin* self, int32_t cc, float value, int64_t when) {
  // **K6 S2**：把最近 CC 值记进插件**自持**镜像（UI 显示用；**非引擎查询**）。
  // 音频线程写、UI 线程读（原子）；MIDI 与 UI 两条来源都经这里 ⇒ 显示口径一致。
  oulive::PluginGui::NoteCc(&self->gui, cc, value);
  // **K6 S2c-0**：CC/UI 命中四旋钮 ⇒ 同步"最后已知值"参数原子（`params.get_value` 与
  // 屏上滑条一致；宿主自动化读值不再陈旧）。**不改事件环字节**（音路零变化）。
  const int32_t knob_param = KnobParamForCc(self, cc);
  if (knob_param >= 0) {
    float v = value;
    if (v < 0.0f) v = 0.0f;
    if (v > 1.0f) v = 1.0f;
    self->params[knob_param].store(static_cast<double>(v));
  }
  ou_live_event_t ev{};
  ev.type = OU_LIVE_EV_CC;
  ev.a = cc;              // CC 号
  ev.b = 0;               // 通道
  ev.value = value;       // 0..1
  ev.sample_time = when;
  if (!self->shm.PushEvent(ev)) self->overruns.fetch_add(1);
}

// 定义在文件后面（`ParamsFlush` 附近）：这里的事件循环要转发参数变化，需先声明。
void PushParam(Plugin* self, uint32_t index, double value, int64_t when);

void HandleClapEvent(Plugin* self, const clap_event_header_t* header, int64_t base_time,
                     const clap_output_events_t* out) {
  const int64_t when = base_time + static_cast<int64_t>(header->time);
  switch (header->type) {
    case CLAP_EVENT_NOTE_ON: {
      const auto* note = reinterpret_cast<const clap_event_note_t*>(header);
      PushNote(self, OU_LIVE_EV_NOTE_ON, note->key, note->channel, static_cast<float>(note->velocity), when);
      self->active_notes.fetch_add(1);
      self->notes_on_total.fetch_add(1);        // V73：起音/停音的账
      break;
    }
    case CLAP_EVENT_NOTE_OFF: {
      const auto* note = reinterpret_cast<const clap_event_note_t*>(header);
      PushNote(self, OU_LIVE_EV_NOTE_OFF, note->key, note->channel, static_cast<float>(note->velocity), when);
      self->notes_off_total.fetch_add(1);
      if (self->active_notes.load() > 0) self->active_notes.fetch_sub(1);
      break;
    }
    case CLAP_EVENT_MIDI: {
      const auto* midi = reinterpret_cast<const clap_event_midi_t*>(header);
      const uint8_t status = midi->data[0] & 0xF0;
      const uint8_t d1 = midi->data[1] & 0x7F;
      const uint8_t d2 = midi->data[2] & 0x7F;
      if (status == 0x90 && d2 > 0) {
        PushNote(self, OU_LIVE_EV_NOTE_ON, d1, midi->data[0] & 0x0F, d2 / 127.0f, when);
        self->active_notes.fetch_add(1);
        self->notes_on_total.fetch_add(1);
      } else if (status == 0x80 || (status == 0x90 && d2 == 0)) {
        PushNote(self, OU_LIVE_EV_NOTE_OFF, d1, midi->data[0] & 0x0F, 0.0f, when);
        self->notes_off_total.fetch_add(1);
        if (self->active_notes.load() > 0) self->active_notes.fetch_sub(1);
      } else if (status == 0xE0) {
        // **V96：弯音转发** —— 以前它落进 `else` 被**直接丢掉** ✗ ⇒
        // FL 里的弯音/颤音自动化完全没生效，长音因此"死" ✗（用户："像效果稍微好一点的 freeze"）。
        // 14 位值：`(d2 << 7) | d1`，中位 8192 ⇒ 归一到 ±1，再乘**弯音范围**（默认 ±200 cents ✓）。
        const int raw14 = ((static_cast<int>(d2) << 7) | static_cast<int>(d1)) - 8192;
        const double bendRangeCents = 200.0;   // 常见默认：±2 半音 ✓（可后续做成宿主参数）
        const int cents = static_cast<int>(std::lround(raw14 * bendRangeCents / 8192.0));
        ou_live_event_t bend{};
        bend.type = OU_LIVE_EV_PITCH_BEND;
        bend.a = cents;
        bend.value = static_cast<float>(cents) / 100.0f;
        bend.sample_time = when;
        self->shm.PushEvent(bend);
      } else if (status == 0xB0) {
        // **V74：CC 120/123 = 全部声音关闭 / 全部音符关闭** —— 宿主在"停止"或急停时会发它。
        // 以前这些 CC 只被当作"参数映射"处理（映射表里没有 120/123 ⇒ 直接丢掉 ✗）⇒
        // 那一个"被按住"的音永远关不掉，用户听到的就是"松开不停" ✗。
        // 真机日志的账目正好是 `起音 = 停音 + 1`、`按住中` 从头到尾为 1 ⇒ 少了一个 note_off ✓。
        if (d1 == 123 || d1 == 120) {
          PushNote(self, OU_LIVE_EV_PANIC, 0, 1, 0.0f, when);   // V80：b=1 表示"宿主明确要求全部关闭"⇒ 可作废排队
          self->active_notes.store(0);
          self->gui.AudioLog("[plugin] 收到 CC %u（全部音符关闭）⇒ 通知引擎释放全部发声", d1);  // F-5：环（非文件 I/O）
        } else {
          PushCc(self, d1, d2 / 127.0f, when);   // 参数曲线在引擎侧按 setMapping 解释
          // **S2c-d**：CC 日志从"进程级前 16 条额度"改为**每号首条 + 变化节流 1 s/条**
          // ⇒ 长会话里推子仍然可诊断（旧额度耗尽后一条都不打 = owner 误判"CC 没到"）。
          const bool cc_log_due = CcLogDue(self, d1, d2);
          if (cc_log_due) {
            self->gui.AudioLog("[plugin] MIDI CC %u = %u（通道 %u）", d1, d2,
                               midi->data[0] & 0x0F);  // F-5：环（非文件 I/O）
          }
          // **S2c-0**：CC 入站映射的**出站镜像** —— 命中四旋钮 ⇒ 发对应 param 的
          // `PARAM_VALUE`（**不带手势**：这不是用户在插件界面上的调节，照 CLAP params.h 的
          // "MIDI CC 改变参数值"口径）；带 `CLAP_EVENT_DONT_RECORD` 防止宿主把 CC 自动化与
          // 参数自动化双录（playback 时互相打架）。
          const int32_t knob_param = KnobParamForCc(self, d1);
          if (knob_param >= 0) {
            const double v01 = static_cast<double>(d2) / 127.0;
            if (PushOutParamEvent(out, static_cast<uint32_t>(knob_param), v01, 0,
                                  CLAP_EVENT_DONT_RECORD, header->time)) {
              self->gui.param_out_emitted.fetch_add(1, std::memory_order_relaxed);
              // 音频线程**不调** request_flush（CLAP 标注 !audio-thread）；置位由主线程补。
              self->gui.host_flush_pending.store(true, std::memory_order_relaxed);
              if (cc_log_due) {
                self->gui.AudioLog("[plugin] CC%u → 参数 %d 出站镜像（DONT_RECORD）", d1, knob_param);
              }
            } else {
              self->gui.param_out_failed.fetch_add(1, std::memory_order_relaxed);
            }
          }
          // **S2c-d**：未映射 CC 也落日志（限流）—— 区分"没收到"与"收到但没去向"。
          // "[bind] 命中的 CC 原样转发引擎"是既有行为（本函数从不按 kCcMap 过滤）；
          // 这里只做诊断分类（旋钮 / 歌词选择 / 工程 cc_map 之外的算未映射）。
          if (!CcMapped(self, d1) && CcUnmappedLogDue(self, d1)) {
            self->gui.AudioLog("[plugin] CC %u（未映射，丢弃）", d1);
          }
        }
      }
      break;
    }
    // **CLAP 参数变化必须在这里处理（V67）**：宿主（FL）把"旋钮被拧"以
    // `CLAP_EVENT_PARAM_VALUE` 的形式随 `process()` 的事件流送进来，而这里原来落到
    // `default: break;` ⇒ **手动拧旋钮永远送不到引擎** ✗（真机现象：界面上四个旋钮拧了没反应，
    // 引擎日志里 `参数来自宿主` 一行都没有）。
    // `ParamsFlush` 里也有同样的处理（另一条投递路径），两边都要有。
    case CLAP_EVENT_PARAM_VALUE: {
      const auto* pv = reinterpret_cast<const clap_event_param_value_t*>(header);
      if (pv->param_id < kParamCount) {
        self->params[pv->param_id].store(pv->value);
        PushParam(self, static_cast<uint32_t>(pv->param_id), pv->value, when);
        // **S2c-0**：宿主自动化/链接改变参数 ⇒ 面板滑条跟随（§20 的"参数→UI 跟随"）。
        NoteParamToUi(self, static_cast<uint32_t>(pv->param_id), pv->value);
        static std::atomic<uint32_t> logged_params{0};
        if (logged_params.fetch_add(1) < 8) {
          self->gui.AudioLog("[plugin] 参数事件 param_id=%u value=%.3f（已转发给引擎）",
                             static_cast<unsigned>(pv->param_id), pv->value);  // F-5：环（非文件 I/O）
        }
      }
      break;
    }
    default:
      break;
  }
}

clap_process_status PluginProcess(const clap_plugin_t* plugin, const clap_process_t* process) {
  auto* self = static_cast<Plugin*>(plugin->plugin_data);
  const uint32_t frames = process->frames_count;
  // **用自己的样本计数当时间轴**（宿主不保证 steady_time：FL 实测恒为 0）。
  // 引擎与插件两侧用的是同一个单调计数，所以环的位置语义仍然成立。
  const int64_t pos = self->sample_position.load(std::memory_order_relaxed);
  // 立刻推进时间轴：即使下面因为缓冲不可用而提前返回，时间轴也不能停，
  // 否则会和宿主的实际播放进度越差越远。
  self->sample_position.store(pos + static_cast<int64_t>(frames), std::memory_order_relaxed);
  self->next_sample_time.store(pos);
  self->shm.SetPlayhead(pos);
  self->process_calls.fetch_add(1);

  // **K6 S2**：排空 UI→音频线程的 CC 投递（P0 小环）。UI（宿主 main-thread）产生的旋钮
  // CC 在这里由**音频线程**交给既有的 `PushCc` —— 与宿主手发 MIDI CC 完全同一条道
  // （零新增音路；引擎侧零改动）。`shm` 未开时先积压、不丢、不崩。
  if (self->shm.IsOpen()) {
    static std::atomic<uint32_t> logged_gui_cc{0};
    self->gui.DrainCc([self, pos](int32_t cc, float value) {
      const int raw = static_cast<int>(value * 127.0f + 0.5f);
      // 有界日志（音频线程内只打前若干条，避免拖动刷屏）。**`gui→cc` 行 = PushCc 被调的直接证据**。
      // **F-5**：音频线程**零文件 I/O** —— 只写无锁日志环（`AudioLog`），由主线程排空后落盘。
      if (logged_gui_cc.fetch_add(1, std::memory_order_relaxed) < 64) {
        self->gui.AudioLog("[plugin] gui→cc ch=%d value=%d norm=%.6f when=%lld", cc, raw,
                           static_cast<double>(value), static_cast<long long>(pos));
      }
      PushCc(self, cc, value, pos);
    });
  }

  // **S2c-0**：UI 动作的 `PARAM_VALUE`/手势在 process 里出站（`out_events` 只在这里/flush 可用）。
  // 与上面的 P0 排空同一点：引擎 CC 与宿主参数事件在同一个 process 块里成对发生。
  // 宿主不给 out_events ⇒ 环里的 UI 事件留在原地，等 `params.flush()` 再发（不丢、不崩）。
  DrainParamOutToHost(self, process->out_events, 0, false);

  // **V78：安全网 —— "一个键都没按住，就不该有任何声音"** ✓
  //
  // 为什么需要它（真机反复出现，第 4 次修）：宿主在**连续快速触发同一个音高**时，
  // 会有 note_off 与我们的 note_on 错配/漏发（日志证据：`⚠ 有 1 个 voice 一直没有收到
  // note_off`、账目恒为"起音 = 停音 + 1"、`暂存=0`、`溢出=0` ⇒ 宿主没发 ✓）。
  // 那种情况下那个音会一直响到 20 s 上限 ✗。
  //
  // 原理上不可能出错的判据：**没有键按住时，任何还在发声的音都是 bug** ✓。
  // 所以：按住数归零并**持续 200 ms**（给正常释放留出 83 ms 的尾巴，避免砍掉尾音）后，
  // 发一次 Panic（引擎侧=快速释放）。只在"归零那一刻"发一次，不刷屏。
  {
    const uint32_t held = self->active_notes.load();
    if (held == 0) {
      if (self->hold_zero_since_ms == 0) {
        self->hold_zero_since_ms = static_cast<int64_t>(NowMs());
      } else if (!self->idle_panic_sent &&
                 NowMs() - self->hold_zero_since_ms > 200 &&
                 self->notes_off_total.load() > 0) {
        // 只在"确实弹过音"之后才发（避免启动阶段无意义地发）
        ou_live_event_t ev{};
        ev.type = OU_LIVE_EV_PANIC;
        ev.b = 0;   // **V80：0 = 只释放发声，不要作废排队中的 note_on** ✗
        ev.sample_time = pos;
        if (self->shm.PushEvent(ev)) {
          self->idle_panic_sent = true;
          self->gui.AudioLog(
              "[plugin] 已无按键按住（持续 200 ms）⇒ 通知引擎释放残留发声（防漏发 note_off）");  // F-5：环（非文件 I/O）
        }
      }
    } else {
      self->hold_zero_since_ms = 0;
      self->idle_panic_sent = false;
    }
  }

  // 输出缓冲：宿主可能给 float32 或 float64，也可能只给 1 个通道。
  // 早先这里只认"data32 非空且 ≥2 通道"，其它情况直接 return ⇒ 在部分宿主（含包装层）
  // 下会**永远静音且毫无提示**，所以现在三种情况都处理，并把异常计入日志。
  if (process->audio_outputs_count == 0 || frames > static_cast<uint32_t>(Plugin::kMaxFrames)) {
    self->process_bad_buffer.fetch_add(1);
    return CLAP_PROCESS_CONTINUE;
  }
  const clap_audio_buffer_t& buffer = process->audio_outputs[0];
  float* out_l = nullptr;
  float* out_r = nullptr;
  double* out64_l = nullptr;
  double* out64_r = nullptr;
  if (buffer.data32 != nullptr && buffer.channel_count >= 2) {
    out_l = buffer.data32[0];
    out_r = buffer.data32[1];
  } else if (buffer.data32 != nullptr && buffer.channel_count == 1) {
    out_l = buffer.data32[0];
    out_r = buffer.data32[0];   // 单声道：两路都写同一个缓冲
  } else if (buffer.data64 != nullptr && buffer.channel_count >= 2) {
    out64_l = buffer.data64[0];
    out64_r = buffer.data64[1];
  } else if (buffer.data64 != nullptr && buffer.channel_count == 1) {
    out64_l = buffer.data64[0];
    out64_r = buffer.data64[0];
  } else {
    self->process_bad_buffer.fetch_add(1);
    static std::atomic<uint32_t> warned{0};
    if (warned.fetch_add(1) == 0) {
      self->gui.AudioLog("[plugin] **宿主给的音频缓冲无法写入**（data32=%p data64=%p channels=%u）",
                         buffer.data32, buffer.data64, buffer.channel_count);  // F-5：环（非文件 I/O）
    }
    return CLAP_PROCESS_CONTINUE;
  }

  // 把样本写进目标缓冲（stratch 里是交错立体声 float）
  auto write_output = [&](const float* interleaved, uint32_t count) {
    for (uint32_t i = 0; i < count; ++i) {
      if (out64_l) {
        out64_l[i] = interleaved[i * 2];
        out64_r[i] = interleaved[i * 2 + 1];
      } else {
        out_l[i] = interleaved[i * 2];
        out_r[i] = interleaved[i * 2 + 1];
      }
    }
  };

  // 1) MIDI/自动化 → 事件环（失败只计 overrun，绝不阻塞）
  if (process->in_events) {
    const uint32_t count = process->in_events->size(process->in_events);
    for (uint32_t i = 0; i < count; ++i) {
      const clap_event_header_t* header = process->in_events->get(process->in_events, i);
      if (!header) continue;
      static std::atomic<uint32_t> logged{0};
      if (logged.fetch_add(1) < 12) {
        // 注意按类型取值：早先一律按 note 结构体解释，收到 MIDI 事件时会打出看不懂的
        // "key=24 vel=0"（其实那是 port 字段），把排查带偏过。
        // **F-5**：以下三行是音频线程诊断 —— 走无锁日志环（`AudioLog`），**零文件 I/O**。
        if (header->type == CLAP_EVENT_NOTE_ON || header->type == CLAP_EVENT_NOTE_OFF) {
          const auto* note = reinterpret_cast<const clap_event_note_t*>(header);
          self->gui.AudioLog("[plugin] 音符事件 type=%u key=%d vel=%.3f", header->type, note->key,
                             note->velocity);
        } else if (header->type == CLAP_EVENT_MIDI) {
          const auto* midi = reinterpret_cast<const clap_event_midi_t*>(header);
          self->gui.AudioLog("[plugin] MIDI 事件 status=0x%02X d1=%u d2=%u", midi->data[0],
                             midi->data[1], midi->data[2]);
        } else {
          self->gui.AudioLog("[plugin] 其它事件 type=%u size=%u", header->type, header->size);
        }
      }
      HandleClapEvent(self, header, pos, process->out_events);
    }
  }

  // 2) 从音频环读样本；读不到就静音（**绝不阻塞、绝不等待**）
  // 顺带定期把计数写进日志：真机上"卡顿"几乎总是静音块比例高，这些数字是唯一判据。
  {
    const uint64_t calls = self->process_calls.load();
    if (calls != 0 && calls % 256 == 0) {
      self->gui.AudioLog("[plugin] 诊断：process %llu 次／有声块 %llu／静音块 %llu／欠载 %llu／缓冲不可用 %llu"
              "／起音 %llu／停音 %llu／按住中 %lld／事件环溢出 %llu",  // F-5：环（非文件 I/O）
              static_cast<unsigned long long>(calls),
              static_cast<unsigned long long>(self->process_audio_blocks.load()),
              static_cast<unsigned long long>(self->process_silent_blocks.load()),
              static_cast<unsigned long long>(self->underruns.load()),
              static_cast<unsigned long long>(self->process_bad_buffer.load()),
              // **V73：起音/停音的账** —— "松开不停"是宿主没发 note_off、插件丢了、还是引擎没处理，
              // 看这几个数就够：起音 ≫ 停音 且"按住中"一直不降 ⇒ 宿主没发 ✗；
              // 事件环溢出 > 0 ⇒ 插件丢了 ✗。
              static_cast<unsigned long long>(self->notes_on_total.load()),
              static_cast<unsigned long long>(self->notes_off_total.load()),
              static_cast<long long>(self->active_notes.load()),
              static_cast<unsigned long long>(self->overruns.load()));
    }
  }
  if (!self->engine_ready.load(std::memory_order_acquire)) {
    std::memset(self->scratch, 0, sizeof(float) * frames * 2);
    write_output(self->scratch, frames);
    static std::atomic<uint32_t> not_ready_logged{0};
    if (not_ready_logged.fetch_add(1) == 0)
      self->gui.AudioLog("[plugin] 引擎尚未就绪，本块输出静音");  // F-5：环（非文件 I/O）
    return CLAP_PROCESS_CONTINUE;
  }
  const int got = self->shm.ReadAudio(pos, self->scratch, static_cast<int>(frames));
  if (got == 0) {
    // **V83 诊断**：读失败时把"到底差多少"打出来 —— 之前只能看到"读头=0"，
    // 无法判断是提交不够、还是别的原因（这正是大块路径查不下去的卡点 ✓）。
    // 每秒最多一条，不会刷屏。
    {
      const int64_t now_ms2 = std::chrono::duration_cast<std::chrono::milliseconds>(
                                  std::chrono::steady_clock::now().time_since_epoch()).count();
      if (now_ms2 - self->last_read_fail_log_ms > 1000) {
        self->last_read_fail_log_ms = now_ms2;
        const int64_t write_head = self->shm.AudioWriteHead();
        self->gui.AudioLog("[plugin] 读音频失败：pos=%lld frames=%u 写头=%lld ⇒ 需要 %lld，"
                "缺 %lld ｜ 欠载=%llu",  // F-5：环（非文件 I/O）
                static_cast<long long>(pos), frames, static_cast<long long>(write_head),
                static_cast<long long>(pos + static_cast<int64_t>(frames)),
                static_cast<long long>(pos + static_cast<int64_t>(frames) - write_head),
                static_cast<unsigned long long>(self->underruns.load()));
      }
    }
    // **离线导出的判定必须严格，否则会误伤实时路径**：
    // 早先只要"索要速度 > 1.5x"就等引擎，结果在引擎尚未就绪时误判、把音频线程卡住
    // （实测：校验器每 1.3 s 才走一圈 process ⇒ 表现为"完全没声音"）。
    // 现在的三重约束：①引擎已就绪（否则等也没用）②窗口 ≥1 s 且速度快于实时
    // ③等待上限 1 s/块。
    const int64_t now_ms = std::chrono::duration_cast<std::chrono::milliseconds>(
                               std::chrono::steady_clock::now().time_since_epoch()).count();
    if (self->offline_start_ms == 0) self->offline_start_ms = now_ms;
    self->offline_frames += frames;
    const int64_t elapsed_ms = now_ms - self->offline_start_ms;
    const double rate_ratio = elapsed_ms > 0
        ? (self->offline_frames * 1000.0 / elapsed_ms) / self->sample_rate : 0.0;
    // **默认开启**（V45）：早先默认关闭，理由是我的校验器当时无法验证它是否安全
    // （"很可能正是把声音卡没的原因"）。现在两个前提都变了：
    //   ① 校验器修好了（V43 的单位错误）⇒ 实时路径可本地验证，离线等待开启后
    //      `--activate-cycles` 与正常通路都仍然通过；
    //   ② 提交前沿死锁已修（V39）⇒ 以前"等到超时也没数据"的根因消失。
    // 关闭方式：`OULIVE_OFFLINE_WAIT=0`。
    static const bool offline_wait_enabled = [] {
      const char* v = std::getenv("OULIVE_OFFLINE_WAIT");
      return !(v != nullptr && v[0] == '0');
    }();
    const bool offline_like = offline_wait_enabled &&
        self->engine_ready.load(std::memory_order_acquire) &&
        elapsed_ms > 1000 && rate_ratio > 1.5;
    if (offline_like) {
      static std::atomic<uint32_t> offline_logged{0};
      if (offline_logged.fetch_add(1) < 3) {
        self->gui.AudioLog("[plugin] 判定为离线导出（索要速度 %.2fx 实时），改为等待引擎供数",
                           rate_ratio);  // F-5：环（非文件 I/O）
      }
      // 上限 3 s/块：导出比实时快 10–20 倍，而引擎只有 3–8 倍实时 ⇒ 必须给它时间。
      // 实时路径进不到这里（三重条件里的"索要速度快于实时"在正常播放时不成立）。
      int64_t waited_ms = 0;
      while (waited_ms < 3000) {
        if (self->shm.AudioWriteHead() >= pos + static_cast<int64_t>(frames)) break;
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
        ++waited_ms;
      }
      const int retry = self->shm.ReadAudio(pos, self->scratch, static_cast<int>(frames));
      if (retry != 0) {
        self->process_audio_blocks.fetch_add(1);
        write_output(self->scratch, frames);
        self->shm.SetAudioReadHead(pos + frames);
        return CLAP_PROCESS_CONTINUE;
      }
      static std::atomic<uint32_t> offline_fail_logged{0};
      if (offline_fail_logged.fetch_add(1) < 3) {
        self->gui.AudioLog("[plugin] 离线等待 %lld ms 仍无数据（写头=%lld 需要=%lld）",
                           static_cast<long long>(waited_ms),
                           static_cast<long long>(self->shm.AudioWriteHead()),
                           static_cast<long long>(pos + frames));  // F-5：环（非文件 I/O）
      }
    }
    self->underruns.fetch_add(1);
    self->process_silent_blocks.fetch_add(1);
    self->shm.AddUnderrun();
    std::memset(self->scratch, 0, sizeof(float) * frames * 2);
    write_output(self->scratch, frames);
    return CLAP_PROCESS_CONTINUE;
  }
  self->process_audio_blocks.fetch_add(1);
  write_output(self->scratch, frames);
  self->shm.SetAudioReadHead(pos + frames);
  return CLAP_PROCESS_CONTINUE;
}

// ---------------------------------------------------------------------------
// 扩展：音频端口 / 音符端口 / 延迟上报（PDC）
// ---------------------------------------------------------------------------

uint32_t AudioPortsCount(const clap_plugin_t*, bool is_input) { return is_input ? 0 : 1; }

bool AudioPortsGet(const clap_plugin_t*, uint32_t index, bool is_input, clap_audio_port_info_t* info) {
  if (is_input || index != 0 || !info) return false;
  info->id = 0;
  std::snprintf(info->name, sizeof(info->name), "%s", "Output");
  info->flags = CLAP_AUDIO_PORT_IS_MAIN;
  info->channel_count = 2;
  info->port_type = CLAP_PORT_STEREO;
  info->in_place_pair = CLAP_INVALID_ID;
  return true;
}

const clap_plugin_audio_ports_t kAudioPorts = {AudioPortsCount, AudioPortsGet};

uint32_t NotePortsCount(const clap_plugin_t*, bool is_input) { return is_input ? 1 : 0; }

bool NotePortsGet(const clap_plugin_t*, uint32_t index, bool is_input, clap_note_port_info_t* info) {
  if (!is_input || index != 0 || !info) return false;
  info->id = 0;
  std::snprintf(info->name, sizeof(info->name), "%s", "MIDI In");
  info->supported_dialects = CLAP_NOTE_DIALECT_MIDI | CLAP_NOTE_DIALECT_CLAP;
  info->preferred_dialect = CLAP_NOTE_DIALECT_CLAP;
  return true;
}

const clap_plugin_note_ports_t kNotePorts = {NotePortsCount, NotePortsGet};

uint32_t PluginLatency(const clap_plugin_t* plugin) {
  auto* self = static_cast<Plugin*>(plugin->plugin_data);
  // **诊断开关**：`OULIVE_REPORT_PDC=0` 时上报 0 延迟。
  // 用途：真机"周期性跳动"已确认**不在我们的合成里**（离线渲染 3 秒只有 2–4 个孤立帧变化，
  // 且与 chunk 大小无关），而插件侧欠载又是 0 ⇒ 怀疑落在宿主的延迟补偿上。
  // 关掉 PDC 是一个**用户能直接做**的决定性实验：跳动若消失，就是 FL 在按这个延迟搬动我们的音频。
  static const bool report_pdc = [] {
    const char* v = std::getenv("OULIVE_REPORT_PDC");
    return !(v != nullptr && v[0] == '0');
  }();
  if (!report_pdc) return 0;
  // 延迟 = 引擎承诺的前瞻（见 docs/01-ipc-protocol.md）
  const int64_t ahead = self->shm.IsOpen() ? self->shm.Header()->render_ahead_frames : 0;
  return static_cast<uint32_t>(ahead);
}

const clap_plugin_latency_t kLatencyExt = {PluginLatency};

// 前向声明：params/state 的定义在下面（描述符那一段之前），这里要先引用
extern const clap_plugin_params_t kParamsExt;
extern const clap_plugin_state_t kStateExt;

const void* PluginGetExtension(const clap_plugin_t*, const char* id) {
  if (std::strcmp(id, CLAP_EXT_LATENCY) == 0) return &kLatencyExt;
  if (std::strcmp(id, CLAP_EXT_AUDIO_PORTS) == 0) return &kAudioPorts;
  if (std::strcmp(id, CLAP_EXT_NOTE_PORTS) == 0) return &kNotePorts;
  if (std::strcmp(id, CLAP_EXT_PARAMS) == 0) return &kParamsExt;
  if (std::strcmp(id, CLAP_EXT_STATE) == 0) return &kStateExt;
  if (std::strcmp(id, CLAP_EXT_GUI) == 0) return oulive::GuiExtensionTable();  // K6 S1
  return nullptr;
}

// ---------------------------------------------------------------------------
// 扩展：参数（M2）—— 张力/气声/发声/性别，可被 DAW 自动化
// ---------------------------------------------------------------------------

uint32_t ParamsCount(const clap_plugin_t*) { return kParamCount; }

bool ParamsGetInfo(const clap_plugin_t*, uint32_t index, clap_param_info_t* info) {
  if (index >= kParamCount || !info) return false;
  std::memset(info, 0, sizeof(*info));
  info->id = index;
  info->flags = CLAP_PARAM_IS_AUTOMATABLE;
  info->cookie = nullptr;
  std::snprintf(info->name, sizeof(info->name), "%s", kParams[index].name);
  info->module[0] = '\0';
  info->min_value = kParams[index].min;
  info->max_value = kParams[index].max;
  info->default_value = kParams[index].def;
  return true;
}

bool ParamsGetValue(const clap_plugin_t* plugin, clap_id id, double* out_value) {
  if (id >= kParamCount || !out_value) return false;
  auto* self = static_cast<Plugin*>(plugin->plugin_data);
  *out_value = self->params[id].load();
  return true;
}

bool ParamsValueToText(const clap_plugin_t*, clap_id id, double value, char* out, uint32_t cap) {
  if (id >= kParamCount || !out) return false;
  std::snprintf(out, cap, "%.3f", value);
  return true;
}

bool ParamsTextToValue(const clap_plugin_t*, clap_id id, const char* text, double* out_value) {
  if (id >= kParamCount || !text || !out_value) return false;
  double v = std::atof(text);
  if (v < kParams[id].min) v = kParams[id].min;
  if (v > kParams[id].max) v = kParams[id].max;
  *out_value = v;
  return true;
}

/// 把参数值写进事件环：引擎侧 M3 才会真正作用到渲染，但通路现在就要打通。
void PushParam(Plugin* self, uint32_t index, double value, int64_t when) {
  ou_live_event_t ev{};
  ev.type = OU_LIVE_EV_PARAM;
  ev.a = static_cast<int32_t>(index);
  ev.b = 0;
  ev.value = static_cast<float>(value);
  ev.sample_time = when;
  if (!self->shm.PushEvent(ev)) self->overruns.fetch_add(1);
}

void ParamsFlush(const clap_plugin_t* plugin, const clap_input_events_t* in,
                 const clap_output_events_t* out) {
  auto* self = static_cast<Plugin*>(plugin->plugin_data);
  if (in) {
    const uint32_t count = in->size(in);
    for (uint32_t i = 0; i < count; ++i) {
      const clap_event_header_t* header = in->get(in, i);
      if (!header) continue;
      if (header->type == CLAP_EVENT_PARAM_VALUE) {
        const auto* pv = reinterpret_cast<const clap_event_param_value_t*>(header);
        if (pv->param_id < kParamCount) {
          self->params[pv->param_id].store(pv->value);
          PushParam(self, static_cast<uint32_t>(pv->param_id), pv->value,
                    self->next_sample_time.load());
          NoteParamToUi(self, static_cast<uint32_t>(pv->param_id), pv->value);   // S2c-0
        }
      }
    }
  }
  // **S2c-0**：UI 动作若等到 `flush()` 才被宿主泵到，就在这条路径把出站环发掉。
  // （flush 是 [main-thread]；与 process 的音频线程消费用 CAS 认领 ⇒ 并发安全。）
  DrainParamOutToHost(self, out, 0, true);
}

const clap_plugin_params_t kParamsExt = {
    ParamsCount, ParamsGetInfo, ParamsGetValue, ParamsValueToText, ParamsTextToValue, ParamsFlush,
};

// ---------------------------------------------------------------------------
// 扩展：状态（M2）—— 歌词表 / CC 映射 / 音源 / 参数随 DAW 工程保存
//
// 格式是我们的私有文本格式（宿主只当二进制 blob 存取），行式解析比引 JSON 库稳当。
// ---------------------------------------------------------------------------

bool StateSave(const clap_plugin_t* plugin, const clap_ostream_t* stream) {
  auto* self = static_cast<Plugin*>(plugin->plugin_data);
  std::string text = "oulive-state/1\n";
  {
    std::lock_guard<std::mutex> lock(self->state_mutex);
    text += "voicebank=" + self->voicebank + "\n";
    for (const auto& lyric : self->lyrics) text += "lyric=" + lyric + "\n";
    text += "keyswitch=" + std::to_string(self->key_switch_low) + "," +
            std::to_string(self->key_switch_high) + "\n";
    for (const auto& kv : self->cc_map) text += "cc=" + std::to_string(kv.first) + ":" + kv.second + "\n";
  }
  for (int i = 0; i < kParamCount; ++i) {
    char line[64];
    std::snprintf(line, sizeof(line), "param=%.6f\n", self->params[i].load());
    text += line;
  }
  const int64_t written = stream->write(stream, text.data(), text.size());
  return written == static_cast<int64_t>(text.size());
}

bool StateLoad(const clap_plugin_t* plugin, const clap_istream_t* stream) {
  auto* self = static_cast<Plugin*>(plugin->plugin_data);
  std::string text;
  char buffer[512];
  for (;;) {
    const int64_t n = stream->read(stream, buffer, sizeof(buffer));
    if (n <= 0) break;
    text.append(buffer, static_cast<size_t>(n));
  }
  if (text.rfind("oulive-state/1", 0) != 0) {
    std::fprintf(stderr, "[plugin] 状态格式不识别，忽略\n");
    return false;
  }
  std::vector<std::string> lyrics;
  std::vector<std::pair<int, std::string>> cc_map;
  std::vector<double> params;
  int ks_low = -1, ks_high = -1;
  std::string voicebank;
  size_t at = 0;
  while (at < text.size()) {
    size_t end = text.find('\n', at);
    if (end == std::string::npos) end = text.size();
    std::string line = text.substr(at, end - at);
    at = end + 1;
    size_t eq = line.find('=');
    if (eq == std::string::npos) continue;
    const std::string key = line.substr(0, eq);
    const std::string value = line.substr(eq + 1);
    // 环境变量优先：见 `lyrics_pinned` 的说明（这里的 `self` 是状态装载函数的入参）
    if (key == "lyric" && !self->lyrics_pinned) lyrics.push_back(value);
    else if (key == "voicebank") voicebank = value;
    else if (key == "param") params.push_back(std::atof(value.c_str()));
    else if (key == "cc") {
      size_t colon = value.find(':');
      if (colon != std::string::npos) {
        cc_map.emplace_back(std::atoi(value.substr(0, colon).c_str()), value.substr(colon + 1));
      }
    } else if (key == "keyswitch") {
      size_t comma = value.find(',');
      if (comma != std::string::npos) {
        ks_low = std::atoi(value.substr(0, comma).c_str());
        ks_high = std::atoi(value.substr(comma + 1).c_str());
      }
    }
  }
  {
    std::lock_guard<std::mutex> lock(self->state_mutex);
    bool table_replaced = false;
    if (!lyrics.empty() && !self->lyrics_pinned) {
      self->lyrics = lyrics;
      table_replaced = true;
    }
    // **S2c-b2**：`[bind] knobs=` 显式配置时，歌词表是绑定真值来源 ⇒ 工程状态里的 `cc=` 行
    // 不得把四旋钮换回旧号（与 `lyrics_pinned` 同精神）。未配置 ⇒ 与 S2b 行为完全一致。
    if (!cc_map.empty() && !self->knobs_pinned) self->cc_map = cc_map;
    // V69：环境变量若指定了 key switch，就**不被工程状态覆盖**（否则工程里存的 -1 会把它抹掉 ✗）
    if (!self->key_switch_pinned) {
      self->key_switch_low = ks_low;
      self->key_switch_high = ks_high;
    }
    if (!voicebank.empty()) self->voicebank = voicebank;
    // **S3**：歌词表可能被工程状态换掉 ⇒ 同步 GUI 状态区的条目数（原子镜像；在锁内取 size）。
    self->lyrics_count.store(static_cast<uint32_t>(self->lyrics.size()), std::memory_order_relaxed);
    // **S4**：版本在**行数之后** +1（GUI 先见新版本再见旧行数会漏重建）⇒ 列表在
    // 下个 WM_TIMER 重建；稳态不拷贝。
    if (table_replaced) self->lyrics_version.fetch_add(1, std::memory_order_relaxed);
  }
  if (self->knobs_pinned && !cc_map.empty()) {
    std::fprintf(stderr,
                 "[plugin] 状态里的 CC 映射 %zu 条被 [bind] knobs= 压过（绑定以歌词表为准）\n",
                 cc_map.size());
  }
  RebuildMappedCc(self);   // 状态载入可能改了 cc_map ⇒ 刷新"有去向"位图（音频线程读）
  for (size_t i = 0; i < params.size() && i < kParamCount; ++i) self->params[i].store(params[i]);
  std::fprintf(stderr, "[plugin] 状态已载入：歌词 %zu 个、CC 映射 %zu 条\n", lyrics.size(), cc_map.size());
  // 同步给引擎（放后台线程：不在宿主回调里做网络往返）
  std::thread([self] { PushStateToEngine(self, self->last_handshake); }).detach();
  return true;
}

const clap_plugin_state_t kStateExt = {StateSave, StateLoad};

// ---------------------------------------------------------------------------
// 描述符与工厂
// ---------------------------------------------------------------------------

const char* const kFeatures[] = {CLAP_PLUGIN_FEATURE_INSTRUMENT, CLAP_PLUGIN_FEATURE_SYNTHESIZER, nullptr};

const clap_plugin_descriptor_t kDescriptor = {
    .clap_version = CLAP_VERSION_INIT,
    .id = "dev.oulive.singer",
    .name = "OpenUtauLive Singer",
    .vendor = "OpenUtauLive",
    .url = "https://github.com/",
    .manual_url = "",
    .support_url = "",
    .version = "0.1.0",
    .description = "OpenUTAU voicebank singing synth driven by MIDI, rendered in a separate process",
    .features = kFeatures,
};

// **K6 S1**：GUI 桥。把"从 clap_plugin_t 取本实例 GUI 状态"的访问器交给
// `plugin/src/gui/plugin_gui.cpp`（那里的 GUI 回调无需看见 struct Plugin 的定义）。
oulive::PluginGui* PluginGuiState(const clap_plugin_t* plugin) {
  auto* self = static_cast<Plugin*>(plugin->plugin_data);
  return self ? &self->gui : nullptr;
}

// **K6 S3**：状态区的插件侧数据源 —— **只读自持值**（零 I/O / 零锁 / 零阻塞 / 零分配）。
// 调用点 = GUI `WM_TIMER`（宿主 main-thread）。与音频线程共享的计数一律 relaxed 原子读
// （纯显示，不建立任何音路次序关系；与 `AudioLog` 同族内存序纪律）。
// **Q4 裁定**：不做引擎 `stats` 轮询、不新增控制面连接、不接参数快照块。
void PluginGuiStatus(void* ctx, oulive::GuiStatus* out) {
  if (!out) return;
  *out = oulive::GuiStatus{};
  auto* self = static_cast<Plugin*>(ctx);
  if (!self) return;
  const bool open = self->shm.IsOpen();
  out->shm_open = open;
  if (open) {
    // 心跳读走 engine_link.h:54（OU_LIVE_LOAD 原子读；与看门狗同一判据，零协议新增）。
    const int64_t now_ms = std::chrono::duration_cast<std::chrono::milliseconds>(
                               std::chrono::steady_clock::now().time_since_epoch()).count();
    out->engine_alive = self->shm.IsEngineAlive(now_ms, kHeartbeatTimeoutMs);
  }
  out->lyrics = self->lyrics_count.load(std::memory_order_relaxed);
  for (int i = 0; i < oulive::kGuiKnobCount; ++i) {
    out->knob_cc[i] = self->knob_cc[i].load(std::memory_order_relaxed);
  }
  out->xruns = self->underruns.load(std::memory_order_relaxed);
  out->audio_blocks = self->process_audio_blocks.load(std::memory_order_relaxed);
  out->active_notes = self->active_notes.load(std::memory_order_relaxed);
  out->notes_on = self->notes_on_total.load(std::memory_order_relaxed);
}

// **K6 S4**：歌词表数据源（GUI 列表）。三件事都是**只读**；`text` 只在列表重建（表版本变化）
// 时被主线程调用。`state_mutex` 只服务主线程/状态装载线程/看门狗（音频线程从不触碰）⇒
// 这里的短暂持锁**不可能**阻塞音路；临界区 = 一次条目拷贝（不是每 120 ms 都发生）。
uint32_t PluginGuiLyricsCount(void* ctx) {
  auto* self = static_cast<Plugin*>(ctx);
  return self ? self->lyrics_count.load(std::memory_order_relaxed) : 0u;
}

uint32_t PluginGuiLyricsVersion(void* ctx) {
  auto* self = static_cast<Plugin*>(ctx);
  return self ? self->lyrics_version.load(std::memory_order_relaxed) : 0u;
}

void PluginGuiLyricsText(void* ctx, uint32_t index, char* out, size_t cap) {
  if (!out || cap == 0) return;
  out[0] = '\0';
  auto* self = static_cast<Plugin*>(ctx);
  if (!self) return;
  std::lock_guard<std::mutex> lock(self->state_mutex);
  if (index < self->lyrics.size()) {
    std::snprintf(out, cap, "%s", self->lyrics[index].c_str());
  }
}

const clap_plugin_t* FactoryCreate(const clap_plugin_factory_t*, const clap_host_t* host, const char* plugin_id) {
  if (std::strcmp(plugin_id, kDescriptor.id) != 0) return nullptr;
  auto* self = new Plugin();
  self->host = host;
  // **K6 S1**：登记 GUI 桥（状态取回 + 日志通道）并记下宿主导。
  // 无 GUI 行为路径不受影响（宿主不查 clap.gui ⇒ 这些字段不会被触碰）。
  oulive::GuiInstall(&PluginGuiState, &LogLine);
  self->gui.host = host;
  // **K6 S2c-0**：UI 参数事件的插件侧接收器（落 `params[]` + 出站环）。
  self->gui.param_sink_ctx = self;
  self->gui.param_sink = &PluginGuiParamSink;
  // **K6 S3**：状态区的插件侧数据源（只读自持原子；GUI `WM_TIMER` 调用）。
  oulive::GuiSetStatusProvider(&self->gui, self, &PluginGuiStatus);
  // **K6 S4**：歌词表数据源（列表显示；零协议新增——取插件自持表，不查引擎）。
  oulive::GuiSetLyricsSource(&self->gui, self, &PluginGuiLyricsCount, &PluginGuiLyricsVersion,
                             &PluginGuiLyricsText);
  // **K6 S2c-b2**：`[bind]` 接线 —— 四旋钮 CC（默认 `kCcMap`，可被 `[bind] knobs=` 换绑）
  // + 歌词选择 CC 的有效号/映射位图。**参数表 / 参数 ID 0..4 零变化**（Q16）。
  ApplyBindConfig(self);
  for (int i = 0; i < kParamCount; ++i) self->params[i].store(kParams[i].def);

  self->plugin.desc = &kDescriptor;
  self->plugin.plugin_data = self;
  self->plugin.init = PluginInit;
  self->plugin.destroy = PluginDestroy;
  self->plugin.activate = PluginActivate;
  self->plugin.deactivate = PluginDeactivate;
  self->plugin.start_processing = PluginStartProcessing;
  self->plugin.stop_processing = PluginStopProcessing;
  self->plugin.reset = PluginReset;
  self->plugin.process = PluginProcess;
  self->plugin.get_extension = PluginGetExtension;
  // M2 余下：params / state 扩展（把歌词表与 CC 映射存进 DAW 工程）
  return &self->plugin;
}

uint32_t FactoryGetPluginCount(const clap_plugin_factory_t*) { return 1; }

const clap_plugin_descriptor_t* FactoryGetPluginDescriptor(const clap_plugin_factory_t*, uint32_t index) {
  return index == 0 ? &kDescriptor : nullptr;
}

const clap_plugin_factory_t kFactory = {
    .get_plugin_count = FactoryGetPluginCount,
    .get_plugin_descriptor = FactoryGetPluginDescriptor,
    .create_plugin = FactoryCreate,
};

bool EntryInit(const char*) { return true; }
void EntryDeinit() {}
const void* EntryGetFactory(const char* factory_id) {
  return std::strcmp(factory_id, CLAP_PLUGIN_FACTORY_ID) == 0 ? &kFactory : nullptr;
}

}  // namespace

extern "C" const clap_plugin_entry_t clap_entry = {
    .clap_version = CLAP_VERSION_INIT,
    .init = EntryInit,
    .deinit = EntryDeinit,
    .get_factory = EntryGetFactory,
};
