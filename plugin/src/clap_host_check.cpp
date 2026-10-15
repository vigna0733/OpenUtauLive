// 迷你 CLAP 宿主校验器 —— M2 验收用。
//
// 本机没有 DAW（也无 clap-validator），但它**走的是同一套 CLAP ABI**：
// 加载 .clap → clap_entry.init → 取工厂 → 建实例 → 查扩展 → activate → start_processing
// → 构造 clap_process_t（1 路立体声输出 + 一个 note-on 事件）→ 反复调用 process → 检查输出。
//
// 因此它能验证 M2 最关键的一条链：**插件真的把引擎拉起来了，并且按键会出声**。
// 用法：ou_live_clap_check <ou_live_clap.clap> [秒数]
#include <clap/clap.h>

#define NOMINMAX
#define WIN32_LEAN_AND_MEAN
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <vector>
#include <string>
#include <thread>

#ifdef _WIN32
#include "engine_link.h"
#include <windows.h>
#endif

namespace {

// ---- 最小宿主实现（CLAP 要求这三个 request_* 与 get_extension 非空）----
void HostRequestRestart(const clap_host_t*) {}
void HostRequestProcess(const clap_host_t*) {}
void HostRequestCallback(const clap_host_t*) {}
const void* HostGetExtension(const clap_host_t*, const char*) { return nullptr; }

// ---- 最小事件列表 ----
struct EventList {
  const clap_event_header_t* event = nullptr;
};

// ---- 内存流（状态存取用）----
struct MemStream {
  std::string data;
  size_t read_at = 0;
};

int64_t MemWrite(const clap_ostream_t* stream, const void* buffer, uint64_t size) {
  auto* mem = static_cast<MemStream*>(stream->ctx);
  mem->data.append(static_cast<const char*>(buffer), static_cast<size_t>(size));
  return static_cast<int64_t>(size);
}

int64_t MemRead(const clap_istream_t* stream, void* buffer, uint64_t size) {
  auto* mem = static_cast<MemStream*>(stream->ctx);
  const size_t remaining = mem->data.size() - mem->read_at;
  const size_t take = remaining < size ? remaining : static_cast<size_t>(size);
  if (take == 0) return 0;
  std::memcpy(buffer, mem->data.data() + mem->read_at, take);
  mem->read_at += take;
  return static_cast<int64_t>(take);
}

uint32_t EventSize(const clap_input_events_t* list) { return list->ctx && static_cast<EventList*>(list->ctx)->event ? 1 : 0; }

const clap_event_header_t* EventGet(const clap_input_events_t* list, uint32_t index) {
  if (index != 0 || !list->ctx) return nullptr;
  return static_cast<EventList*>(list->ctx)->event;
}

}  // namespace

int main(int argc, char** argv) {
  const char* path = argc > 1 ? argv[1] : "ou_live_clap.clap";
  const double seconds = argc > 2 ? std::atof(argv[2]) : 6.0;
  // `--zero-steady-time`：复现 FL 的 CLAP 承载层行为（steady_time 恒为 0）
  bool zero_steady = false;
  for (int i = 1; i < argc; ++i) {
    if (std::strcmp(argv[i], "--zero-steady-time") == 0) zero_steady = true;
  }

  std::printf("== M2 CLAP 宿主校验 ==\n  插件 %s\n", path);
#ifdef _WIN32
  HMODULE lib = LoadLibraryA(path);
  if (!lib) {
    std::printf("  **加载失败** err=%lu\n", GetLastError());
    return 1;
  }
  const auto* entry = reinterpret_cast<const clap_plugin_entry_t*>(GetProcAddress(lib, "clap_entry"));
#else
  void* lib = nullptr;
  const clap_plugin_entry_t* entry = nullptr;
#endif
  if (!entry) {
    std::printf("  **找不到 clap_entry 符号**\n");
    return 1;
  }
  if (!entry->init(path)) {
    std::printf("  **entry->init 失败**\n");
    return 1;
  }
  std::printf("  clap_entry   OK（ABI %u.%u.%u）\n", entry->clap_version.major,
              entry->clap_version.minor, entry->clap_version.revision);

  const auto* factory = static_cast<const clap_plugin_factory_t*>(entry->get_factory(CLAP_PLUGIN_FACTORY_ID));
  if (!factory) {
    std::printf("  **拿不到插件工厂**\n");
    return 1;
  }
  const uint32_t count = factory->get_plugin_count(factory);
  const clap_plugin_descriptor_t* desc = factory->get_plugin_descriptor(factory, 0);
  if (count < 1 || !desc) {
    std::printf("  **工厂里没有插件**\n");
    return 1;
  }
  std::printf("  工厂         OK（%u 个插件：id=%s name=%s）\n", count, desc->id, desc->name);

  clap_host_t host{};
  host.clap_version = CLAP_VERSION_INIT;
  host.host_data = nullptr;
  host.name = "OuLive Mini Host";
  host.vendor = "OpenUtauLive";
  host.url = "https://example.invalid/";
  host.version = "0.1.0";
  host.get_extension = HostGetExtension;
  host.request_restart = HostRequestRestart;
  host.request_process = HostRequestProcess;
  host.request_callback = HostRequestCallback;

  const clap_plugin_t* plugin = factory->create_plugin(factory, &host, desc->id);
  if (!plugin) {
    std::printf("  **create_plugin 失败**\n");
    return 1;
  }
  if (!plugin->init(plugin)) {
    std::printf("  **plugin->init 失败**\n");
    return 1;
  }
  std::printf("  实例化       OK\n");

  const auto* audio_ports = static_cast<const clap_plugin_audio_ports_t*>(
      plugin->get_extension(plugin, CLAP_EXT_AUDIO_PORTS));
  const auto* note_ports = static_cast<const clap_plugin_note_ports_t*>(
      plugin->get_extension(plugin, CLAP_EXT_NOTE_PORTS));
  const auto* latency = static_cast<const clap_plugin_latency_t*>(
      plugin->get_extension(plugin, CLAP_EXT_LATENCY));
  if (!audio_ports || !note_ports) {
    std::printf("  **缺音频端口或音符端口扩展**（宿主不会接线）\n");
    return 1;
  }
  clap_audio_port_info_t ap{};
  clap_note_port_info_t np{};
  const bool ap_ok = audio_ports->count(plugin, false) == 1 && audio_ports->get(plugin, 0, false, &ap);
  const bool np_ok = note_ports->count(plugin, true) == 1 && note_ports->get(plugin, 0, true, &np);
  std::printf("  端口         %s（输出 %u 通道 %s / 音符输入 dialect=0x%x）\n",
              ap_ok && np_ok ? "OK" : "**异常**", ap.channel_count, ap.name, np.supported_dialects);
  if (!ap_ok || !np_ok) return 1;

  uint32_t kFrames = 256;   // 可用 --frames 覆盖，用来复现宿主的块长
  for (int i = 1; i < argc - 1; ++i) {
    if (std::strcmp(argv[i], "--frames") == 0) {
      kFrames = static_cast<uint32_t>(std::atoi(argv[i + 1]));
    }
  }
  // 诊断开关：自己打开共享内存，看引擎的写头 vs 插件读到哪儿。
  // 这是区分"引擎没提交"与"插件没读"的唯一直接手段（校验器坏掉时靠它定位）。
  bool probe_shm = false;
  double offline_factor = 1.0;   // --offline-factor N：>1 时按 N 倍速索要（模拟导出）
  int activate_cycles = 0;   // --activate-cycles N：模拟 FL 反复激活（每次都会重启引擎）
  for (int i = 1; i < argc; ++i) {
    if (std::strcmp(argv[i], "--probe-shm") == 0) probe_shm = true;
    if (std::strcmp(argv[i], "--activate-cycles") == 0 && i + 1 < argc) activate_cycles = std::atoi(argv[++i]);
    if (std::strcmp(argv[i], "--offline-factor") == 0 && i + 1 < argc) offline_factor = std::atof(argv[++i]);
  }
  constexpr double kRate = 48000.0;
  if (!plugin->activate(plugin, kRate, kFrames, kFrames)) {   // min=max=块长：模拟 FL 的大缓冲
    std::printf("  **activate 失败**\n");
    return 1;
  }
  // 诊断：直接打开插件创建的共享内存，观测引擎写头 / 播放头 / 读头
  oulive::SharedMemory probe;
  if (probe_shm) {
    char shm_name[128]{};
    std::snprintf(shm_name, sizeof(shm_name), "Local\\OuLivePlugin.%lu",
                  static_cast<unsigned long>(GetCurrentProcessId()));
    if (probe.Open(shm_name)) {
      std::printf("  [probe] 已附着 %s\n", shm_name);
    } else {
      std::printf("  [probe] **附着失败** %s\n", shm_name);
      probe_shm = false;
    }
  }
  plugin->start_processing(plugin);
  std::printf("  激活/启动    OK\n");

  std::vector<float> left(kFrames, 0.0f), right(kFrames, 0.0f);
  float* outs[2] = {left.data(), right.data()};
  clap_audio_buffer_t out{};
  out.data32 = outs;
  out.data64 = nullptr;
  out.channel_count = 2;
  out.latency = 0;
  out.constant_mask = 0;

  EventList list{};
  clap_input_events_t events{};
  events.ctx = &list;
  events.size = EventSize;
  events.get = EventGet;

  clap_event_note_t note{};
  clap_event_note_t note_off{};
  note.header.size = sizeof(note);
  note.header.time = 0;
  note.header.space_id = CLAP_CORE_EVENT_SPACE_ID;
  note.header.type = CLAP_EVENT_NOTE_ON;
  note.header.flags = 0;
  note.note_id = -1;
  note.channel = 0;
  note.key = 69;         // A4
  note.velocity = 100.0 / 127.0;

  // 真实演奏里 note-on 一定配一个 note-off；校验器要模拟这一点，
  // 否则声音会只增不减（引擎的复音上限就是为这种漏 off 兜底的）。
  note_off = note;
  note_off.header.type = CLAP_EVENT_NOTE_OFF;
  note_off.velocity = 0.0;

  clap_process_t proc{};
  proc.transport = nullptr;
  proc.audio_inputs = nullptr;
  proc.audio_inputs_count = 0;
  proc.audio_outputs = &out;
  proc.audio_outputs_count = 1;
  proc.frames_count = kFrames;
  proc.in_events = &events;
  proc.out_events = nullptr;

  // ================= --activate-cycles：模拟 FL 的"反复激活" =================
  // 为什么需要它：真机日志实测 FL 一个会话里 activate/deactivate 约 **10 次**，而我们的
  // `deactivate` 会杀掉引擎、`activate` 会重新拉起它并重新装载音源（816 个文件 ≈ 1 s），
  // **期间没有任何音频** ⇒ 用户听到的"只要演奏就周期性静音/发声"。
  // 校验器原来只激活一次，所以怎么都复现不出来——这个模式就是补上这一环。
  if (activate_cycles > 0) {
    std::printf("  == 反复激活测量：%d 个周期 ==\n", activate_cycles);
    double total_silence = 0;
    for (int c = 0; c < activate_cycles; ++c) {
      plugin->stop_processing(plugin);
      plugin->deactivate(plugin);
      const auto t0 = std::chrono::steady_clock::now();
      if (!plugin->activate(plugin, kRate, kFrames, kFrames)) {
        std::printf("    周期 %d：**activate 失败**\n", c + 1);
        break;
      }
      plugin->start_processing(plugin);
      // 反复按键（真实演奏就是这样）：引擎启动期间的按键会被丢弃，
      // 所以只按一次的话永远测不到"多快能出声"——第一版就是这么写错的。
      double first_audio_s = -1;
      for (int iter = 0; iter < 6000; ++iter) {
        std::memset(left.data(), 0, sizeof(float) * kFrames);
        std::memset(right.data(), 0, sizeof(float) * kFrames);
        proc.steady_time = zero_steady ? 0 : static_cast<int64_t>(iter) * kFrames;
        // 每 ~0.2 s 重发一次 note-on（对应真实演奏的反复按键）
        list.event = (iter % 60) == 0 ? &note.header : nullptr;
        plugin->process(plugin, &proc);
        double peak = 0;
        for (uint32_t i = 0; i < kFrames; ++i) {
          peak = (std::max)(peak, std::fabs(static_cast<double>(left[i])));
        }
        if (peak > 0.001) {
          first_audio_s = std::chrono::duration<double>(std::chrono::steady_clock::now() - t0).count();
          break;
        }
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
      }
      const char* verdict = first_audio_s < 0 ? "**始终没出声**" : "";
      std::printf("    周期 %d：到首次出声 %.2f s %s\n", c + 1, first_audio_s, verdict);
      if (first_audio_s > 0) total_silence += first_audio_s;
    }
    std::printf("  == 结论：%d 次激活合计静音 %.1f s（平均 %.2f s/次）==\n",
                activate_cycles, total_silence, total_silence / (std::max)(1, activate_cycles));
    plugin->stop_processing(plugin);
    plugin->deactivate(plugin);
    plugin->destroy(plugin);
    entry->deinit();
    return 0;
  }

  // 第一阶段：等引擎就绪（反复重发 note-on + 推进播放头，检查是否出声）
  int64_t pos = 0;
  double peak = 0;
  const auto wait_start = std::chrono::steady_clock::now();
  // 两个必须做对的地方（早先这里写错过，导致"引擎只收到一个 note_on、一直静音"）：
  //   ① 引擎就绪前送进去的 note-on 会被丢弃，所以要**反复重发**（真实 DAW 里用户也会再按）
  //   ② **必须推进播放头**：引擎只提交到"播放头 + 前瞻"，把 pos 冻在 0 就永远读到最早那段已提交的静音
  double next_note_at = 0.0;
  uint32_t wait_iters = 0;
  while (std::chrono::steady_clock::now() - wait_start < std::chrono::seconds(30)) {
    const double elapsed = std::chrono::duration<double>(std::chrono::steady_clock::now() - wait_start).count();
    if (elapsed >= next_note_at) {
      list.event = &note.header;
      next_note_at = elapsed + 0.5;   // 每 0.5 s 重发一次，直到出声
    } else {
      list.event = nullptr;
    }
    proc.steady_time = zero_steady ? 0 : pos;
    plugin->process(plugin, &proc);
    double block_peak = 0;
    for (uint32_t i = 0; i < kFrames; ++i) block_peak = (std::max)(block_peak, std::fabs(static_cast<double>(left[i])));
    if (block_peak > 0.001) {
      peak = block_peak;
      std::printf("  **首次出声** 在等待 %.1f s 后（该块峰值 %.4f）\n", elapsed, peak);
      break;
    }
    // 每 ~0.5 s 打一次共享内存的三方进度：引擎写到哪、插件把播放头设到哪、我们读到哪。
    if (probe_shm && (wait_iters % 24) == 0) {
      std::printf("  [probe] t=%.2fs  引擎写头=%lld  播放头=%lld  读头=%lld  我方 pos=%lld\n", elapsed,
                  static_cast<long long>(probe.AudioWriteHead()),
                  static_cast<long long>(probe.Header()->audio_playhead),
                  static_cast<long long>(probe.Header()->audio_read_head),
                  static_cast<long long>(pos));
    }
    ++wait_iters;
    pos += kFrames;
    // 等待阶段也要**按实时节奏**推进时间轴：否则大块（如 4096 帧）下
    // 位置会跑得比实时快十几倍，引擎永远追不上，测出来永远是"没出声"（自己坑过自己）。
    //
    // **单位必须一致（V42 修）**：这里原来写 `pos * 1000.0 / kRate`（毫秒）去和
    // `duration<double>(...).count()`（秒）比较 ⇒ 目标值比实时大 **1000 倍** ⇒
    // 第一个块就要等到 5.8 s、第二个 11.6 s……30 秒超时前走不了几圈 ⇒
    // 表现为"校验器永远没声音、每圈约 5 秒"。正是这个 bug 让我长时间无法本地复现真机症状。
    const double realtime_seconds = static_cast<double>(pos) / kRate;
    while (std::chrono::duration<double>(std::chrono::steady_clock::now() - wait_start).count() <
           realtime_seconds - 0.0005) {
      std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }
    std::this_thread::sleep_for(std::chrono::milliseconds(1));
  }

  if (peak <= 0.001) {
    plugin->stop_processing(plugin);
    plugin->deactivate(plugin);
    plugin->destroy(plugin);
    entry->deinit();
    std::printf("  **30 秒内没有出声** —— 引擎没起来或没渲染\n");
    return 2;
  }

  // 第二阶段：按墙钟推进，统计欠载与峰值
  const uint32_t blocks = static_cast<uint32_t>(seconds * kRate / kFrames);
  uint32_t silent_blocks = 0;
  uint32_t silent_while_held = 0;
  uint32_t silent_mid_note = 0;   // 排除起音延迟后的"音符中段静音"（真正的闸门判据）
  uint32_t held_blocks = 0;
  bool note_held = false;
  uint32_t note_held_at = 0;
  double note_held_at_time = 0.0; // 本次按下音符的播放时间（秒）——按时间排，与块大小无关
  double hold_until = 0.0;        // 本次按住到什么时候松开
  double overall_peak = 0;
  std::vector<float> capture;                     // 录下来：周期性卡顿只能从波形上测出周期
  capture.reserve(static_cast<size_t>(blocks) * kFrames);
  const auto play_start = std::chrono::steady_clock::now();
  // **第二阶段开始前必须重置音符调度**：阶段一（等引擎就绪）会把 `next_note_at` 推到 4 秒之后，
  // 而阶段二的 `t_now` 从 0 重新算 ⇒ 一个音符都发不出去 ⇒ 出现
  // "全静音、中段静音 0、按住期间 0/0" 的**假结果**（实测踩到，差点又误判成"大块必然静音"）。
  next_note_at = 0.0;
  note_held = false;
  for (uint32_t b = 0; b < blocks; ++b) {
    const double target = b * kFrames / kRate;
    // **离线模式**（`--offline-factor N>1`）：不按实时节奏推进，而是尽可能快地索要音频，
    // 复现"导出比实时快 10–20 倍"的场景，用来验证插件的离线等待能否让导出出声音。
    if (offline_factor <= 1.0) {
      while (std::chrono::duration<double>(std::chrono::steady_clock::now() - play_start).count() < target) {
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
      }
    }
    proc.steady_time = zero_steady ? 0 : pos;
    // 演奏段模拟真实演奏：每 ~0.5 s 按一次，按住 ~1.4 s 后松开（成对 note-on/note-off）。
    // **必须按时间排，不能按块计数**：早先用 `b % 96` / `b - note_held_at > 260`，
    // 在 4096 帧的大块下 96 块 = 8.2 s ⇒ 5 秒的测试里一个音符都排不到 ⇒
    // 得出"4096 帧没问题"的假象 ✗。而真机录音显示断音周期 ≈ 80–100 ms
    // ≈ FL 最大块 93 ms（4096 帧 @44.1k）⇒ **大块正是关键场景**。
    const double t_now = b * kFrames / kRate;
    if (!note_held && t_now >= next_note_at) {
      list.event = &note.header;
      note_held = true;
      note_held_at_time = t_now;
      hold_until = t_now + 1.4;
    } else if (note_held && t_now >= hold_until) {
      list.event = &note_off.header;
      note_held = false;
      next_note_at = t_now + 0.5;
    } else {
      list.event = nullptr;
    }
    // 本块是否处于"按住音符"期间（卡顿判据的分母）
    if (note_held) ++held_blocks;
    plugin->process(plugin, &proc);
    double block_peak = 0;
    for (uint32_t i = 0; i < kFrames; ++i) block_peak = (std::max)(block_peak, std::fabs(static_cast<double>(left[i])));
    if (block_peak < 1e-6) {
      ++silent_blocks;
      // **只有"按住音符"期间的静音才算卡顿**：音符之间的空隙本来就是静音。
      // 早先把它也算进去，得出 5.9% 的假卡顿（真正的掉数据是插件侧欠载计数，那边是 0）。
      if (note_held) {
        ++silent_while_held;
        // **中段静音**才是"闸门"的判据（排除起音延迟，见 V43）：按**时间**判定，
        // 与块大小无关（原来是按块计数，4096 帧时窗口全错）。
        const double held_s = t_now - note_held_at_time;
        if (held_s > 0.16 && held_s < 1.2) ++silent_mid_note;
      }
    }
    overall_peak = (std::max)(overall_peak, block_peak);
    for (uint32_t i = 0; i < kFrames; ++i) capture.push_back(left[i]);
    pos += kFrames;
  }
  const double silent_ratio = held_blocks ? (100.0 * silent_while_held / held_blocks) : 0.0;
  // 把实时输出写成 wav（16 bit 单声道）：周期性卡顿只能从波形上量周期，不能靠猜。
  {
    const char* out_path = nullptr;
    for (int i = 1; i < argc - 1; ++i) {
      if (std::strcmp(argv[i], "--out") == 0) out_path = argv[i + 1];
    }
    if (out_path) {
      std::FILE* fp = std::fopen(out_path, "wb");
      if (fp) {
        const uint32_t data_bytes = static_cast<uint32_t>(capture.size() * 2);
        const uint32_t chunk = 36 + data_bytes;
        const uint32_t rate = static_cast<uint32_t>(kRate);
        const uint16_t channels = 1, bits = 16;
        std::fwrite("RIFF", 1, 4, fp);
        std::fwrite(&chunk, 4, 1, fp);
        std::fwrite("WAVEfmt ", 1, 8, fp);
        const uint32_t fmt_size = 16;
        const uint16_t fmt_tag = 1;
        const uint32_t byte_rate = rate * channels * bits / 8;
        const uint16_t block_align = channels * bits / 8;
        std::fwrite(&fmt_size, 4, 1, fp);
        std::fwrite(&fmt_tag, 2, 1, fp);
        std::fwrite(&channels, 2, 1, fp);
        std::fwrite(&rate, 4, 1, fp);
        std::fwrite(&byte_rate, 4, 1, fp);
        std::fwrite(&block_align, 2, 1, fp);
        std::fwrite(&bits, 2, 1, fp);
        std::fwrite("data", 1, 4, fp);
        std::fwrite(&data_bytes, 4, 1, fp);
        for (float sample : capture) {
          double clamped = (std::max)(-1.0, (std::min)(1.0, static_cast<double>(sample)));
          int16_t v = static_cast<int16_t>(clamped * 32767.0);
          std::fwrite(&v, 2, 1, fp);
        }
        std::fclose(fp);
        std::printf("  已录音       %s（%zu 帧）\n", out_path, capture.size());
      }
    }
  }
  std::printf("  实时演奏     %.1f s，峰值 %.4f，静音块 %u / %u；**按住期间静音 %u / %u（%.1f%%）**，其中**中段静音 %u**（闸门判据）\n",
              seconds, overall_peak, silent_blocks, blocks, silent_while_held, held_blocks, silent_ratio,
              silent_mid_note);

  // ---- M2 params / state 验收 ----
  const auto* params = static_cast<const clap_plugin_params_t*>(plugin->get_extension(plugin, CLAP_EXT_PARAMS));
  const auto* state = static_cast<const clap_plugin_state_t*>(plugin->get_extension(plugin, CLAP_EXT_STATE));
  // **V99**：参数个数 4 → **5**（新增「Lyric」歌词选择旋钮 ✓）。
  // 检查器原来硬编码 `== 4` ✗ ⇒ 加旋钮后误报"缺 CLAP_EXT_PARAMS 或数量不对" ✗
  // （害我以为播放出了问题 —— 其实静音 2.1%、中段静音 0 都正常 ✓）。
  // 改成"≥ 4 且第 0 个是 Tension"✓（参数增多不该被判为失败 ✓）。
  bool params_ok = params != nullptr && params->count(plugin) >= 4;
  clap_param_info_t info0{};
  if (params_ok) {
    params_ok = params->get_info(plugin, 0, &info0) && std::strcmp(info0.name, "Tension") == 0;
    double value = -1;
    params_ok = params_ok && params->get_value(plugin, 0, &value);
    char text[64]{};
    params_ok = params_ok && params->value_to_text(plugin, 0, 0.25, text, sizeof(text));
    std::printf("  参数         %s（%u 个：%s，Tension=%.3f → \"%s\"）\n", params_ok ? "OK" : "**异常**",
                params ? params->count(plugin) : 0, info0.name, value, text);
  } else {
    std::printf("  参数         **缺 CLAP_EXT_PARAMS 或数量不对**\n");
  }

  bool state_ok = state != nullptr;
  std::string blob;
  if (state_ok) {
    MemStream out;
    clap_ostream_t ostream{};
    ostream.ctx = &out;
    ostream.write = MemWrite;
    state_ok = state->save(plugin, &ostream);
    blob = out.data;
    state_ok = state_ok && blob.find("lyric=") != std::string::npos &&
               blob.find("cc=1:tension") != std::string::npos;
    MemStream in;
    in.data = blob;
    clap_istream_t istream{};
    istream.ctx = &in;
    istream.read = MemRead;
    const bool loaded = state->load(plugin, &istream);
    state_ok = state_ok && loaded;
    std::printf("  状态         %s（%zu 字节，含歌词与 CC 映射，可回读）\n", state_ok ? "OK" : "**异常**",
                blob.size());
  } else {
    std::printf("  状态         **缺 CLAP_EXT_STATE**\n");
  }
  const bool params_state_ok = params_ok && state_ok;

  plugin->stop_processing(plugin);
  const uint32_t reported_latency = latency ? latency->get(plugin) : 0;
  plugin->deactivate(plugin);
  plugin->destroy(plugin);
  entry->deinit();

  std::printf("  实时演奏     %.1f s，峰值 %.4f，静音块 %u / %u\n", seconds, overall_peak, silent_blocks, blocks);
  std::printf("  上报 PDC     %u samples（%.2f ms @ %.0f Hz）\n", reported_latency,
              reported_latency * 1000.0 / kRate, kRate);
  const bool ok = overall_peak > 0.001 && reported_latency > 0 && params_state_ok && silent_ratio < 5.0;
  std::printf(ok ? "== 结论：CLAP 壳通过（可加载、端口齐备、能出声、上报 PDC、参数与状态可用）==\n"
                 : "== 结论：**未通过**（静音比例过高即为卡顿）==\n");
  return ok ? 0 : 2;
}
