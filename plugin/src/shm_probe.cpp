// ou_live_shm_probe —— 共享内存探针 / 跨语言互通验证工具。
//
// 两个用法：
//   1) 跨语言验证（在引擎已启动的情况下）：
//        ou_live_shm_probe --name "Local\OpenUtauLive.<instance>"
//      它会打开 C# 侧创建的映射，核对 magic/ABI/布局、读心跳与统计。
//   2) 自检（不依赖任何其它进程）：
//        ou_live_shm_probe --self-test
//      创建映射 → 写 128 帧音频 → 回读比对 → 推事件 → 校验未就绪判定。
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string>
#include <vector>

#include "engine_link.h"

#if defined(_WIN32)
#include <windows.h>
#else
#include <chrono>
#include <thread>
#endif

namespace {

int64_t NowMs() {
#if defined(_WIN32)
  return static_cast<int64_t>(GetTickCount64());
#else
  using namespace std::chrono;
  return duration_cast<milliseconds>(steady_clock::now().time_since_epoch()).count();
#endif
}

/// 高精度时钟（微秒）。按块长节拍消费时必须有它：GetTickCount64 的粒度是 15.6 ms，
/// 用来给 1.33 ms 的块（64 采样）打节拍会整体错乱。
int64_t NowUs() {
#if defined(_WIN32)
  LARGE_INTEGER freq, counter;
  QueryPerformanceFrequency(&freq);
  QueryPerformanceCounter(&counter);
  return static_cast<int64_t>(static_cast<double>(counter.QuadPart) * 1e6 / static_cast<double>(freq.QuadPart));
#else
  using namespace std::chrono;
  return duration_cast<microseconds>(steady_clock::now().time_since_epoch()).count();
#endif
}

// **V86：丢帧的可测化** —— 以前"带音频的检查器不能按实时节奏、能按节奏的探针不能抓音频" ✗，
// 于是"高 smp 下丢帧"一直只能靠听 ✓。这里给探针补上 `--out`：按实时节奏读环，同时把读到的
// 样本写 WAV（读不到的地方写静音 ✓）⇒ 丢帧会直接以波形缺口/边界跳变现形 ✓✓。
std::vector<float>* g_audio = nullptr;
int g_silent_blocks = 0;        // 整块全零的次数
int g_boundary_jumps = 0;       // 相邻块边界处样本差 > 0.25 的次数（"啪"的一声）
float g_last_sample = 0.0f;
bool g_have_last = false;
const char* g_out_path = nullptr;
int g_pre_param_idx = -1;   // **V98**：`--param <idx>=<v>`（v 为 0..1 ✓）
double g_pre_param_val = 0.0;
int g_pre_cc_num = -1;      // **V97**：`--cc <num>=<val>` —— 在 note_on **之前**发一个 CC ✓
int g_pre_cc_val = 0;
int g_bend_cents = 0;      // **V96**：`--bend <cents>` —— 发一个弯音事件（验证 插件→引擎 通路 ✓）
int g_bend_at_frame = -1;

/// 交错立体声 float → 16-bit PCM WAV（工具链里的分析工具都吃 WAV ✓）
bool WriteWav(const char* path, const std::vector<float>& interleaved, int channels, int rate) {
  FILE* fp = std::fopen(path, "wb");
  if (fp == nullptr) return false;
  const uint32_t frames = static_cast<uint32_t>(interleaved.size() / channels);
  const uint32_t data_bytes = frames * channels * 2;
  auto u32 = [&](uint32_t v) { std::fwrite(&v, 4, 1, fp); };
  auto u16 = [&](uint16_t v) { std::fwrite(&v, 2, 1, fp); };
  std::fwrite("RIFF", 1, 4, fp); u32(36 + data_bytes); std::fwrite("WAVE", 1, 4, fp);
  std::fwrite("fmt ", 1, 4, fp); u32(16); u16(1); u16(static_cast<uint16_t>(channels));
  u32(static_cast<uint32_t>(rate)); u32(static_cast<uint32_t>(rate * channels * 2));
  u16(static_cast<uint16_t>(channels * 2)); u16(16);
  std::fwrite("data", 1, 4, fp); u32(data_bytes);
  for (float v : interleaved) {
    const double c = v < -1.0 ? -1.0 : (v > 1.0 ? 1.0 : v);
    const int16_t s = static_cast<int16_t>(c * 32767.0);
    std::fwrite(&s, 2, 1, fp);
  }
  std::fclose(fp);
  return true;
}

void SleepMs(int ms) {
#if defined(_WIN32)
  Sleep(static_cast<DWORD>(ms));
#else
  std::this_thread::sleep_for(std::chrono::milliseconds(ms));
#endif
}

/// 扮演插件演奏一个音：推 note_on → 按块推进 playhead、等待并读取音频 → 推 note_off。
/// 这是**跨语言端到端**验证的核心：C++ 侧只碰共享内存，C# 侧负责真正渲染。
///
/// <paramref name="paced"/> = true 时按墙钟节拍消费、**不等**引擎（真实宿主行为），
/// 这样测的是"引擎跟不跟得上"；false 时等引擎供数，测的是"管线对不对"。
int PlayNote(oulive::SharedMemory& shm, int tone, int64_t frames, int block, bool paced) {
  ou_live_event_t on{};
  on.type = OU_LIVE_EV_NOTE_ON;
  on.a = tone;
  on.value = 1.0f;
  on.sample_time = 0;

  // 预热：先让引擎把提交前瞻填满再按键。
  // 真实插件在加载/激活阶段就已经在跑，轮到用户演奏时早就在产数据；不等的话测到的是
  // "进程刚起来的冷启动"（实测会在 pos=0 处报 1 块欠载），不是稳态跟随能力。
  shm.SetPlayhead(0);
  const int64_t primeStart = NowMs();
  while (shm.AudioWriteHead() < shm.Header()->render_ahead_frames && NowMs() - primeStart < 2000) {
    SleepMs(1);
  }

  // **V97**：先发 CC（模拟"把 CC 画在音符之前"✓）⇒ 下一个 note_on 应当用被选中的音素 ✓
  if (g_pre_param_idx >= 0) {
    ou_live_event_t pv{};
    pv.type = OU_LIVE_EV_PARAM;
    pv.a = g_pre_param_idx;
    pv.value = static_cast<float>(g_pre_param_val);
    pv.sample_time = 0;
    shm.PushEvent(pv);
    std::printf("  已发 PARAM %d = %.4f（0..1）\\n", g_pre_param_idx, g_pre_param_val);
  }
  if (g_pre_cc_num >= 0) {
    ou_live_event_t cc{};
    cc.type = OU_LIVE_EV_CC;
    cc.a = g_pre_cc_num;
    cc.value = static_cast<float>(g_pre_cc_val) / 127.0f;
    cc.sample_time = 0;
    shm.PushEvent(cc);
    std::printf("  已发 CC %d = %d\\n", g_pre_cc_num, g_pre_cc_val);
  }
  if (!shm.PushEvent(on)) {
    std::printf("FAIL note_on 入队失败（事件环满）\n");
    return 1;
  }
  if (paced) std::printf("已推入 note_on: tone=%d（实时节拍，不等引擎）\n", tone);
  else std::printf("已推入 note_on: tone=%d（等引擎供数）\n", tone);

  std::vector<float> buffer(static_cast<size_t>(block) * 2);
  int underruns = 0;
  int64_t firstUnderrun = -1;
  double max_wait_ms = 0;
  double peak = 0;
  double sum_sq = 0;
  int64_t read_frames = 0;
  bool note_off_sent = false;
  int64_t first_sound = -1;
  bool bend_sent = false;

  const int64_t note_off_at = frames / 2;
  const int64_t start_us = NowUs();
  for (int64_t pos = 0; pos < frames; pos += block) {
    const int n = static_cast<int>(std::min<int64_t>(block, frames - pos));
    shm.SetPlayhead(pos);

    if (paced) {
      // 到点就交付；用忙等（探针是独立进程，不会挤掉引擎的渲染线程）
      const int64_t target_us = start_us + pos * 1000000 / 48000;
      while (NowUs() < target_us) {
      }
    } else {
      const int64_t wait_start = NowMs();
      while (shm.AudioWriteHead() < pos + n && NowMs() - wait_start < 3000) {
        SleepMs(1);
      }
      const double waited = static_cast<double>(NowMs() - wait_start);
      if (waited > max_wait_ms) max_wait_ms = waited;
    }

    // **V96**：到点发一个弯音事件（走的就是插件的弯音那条路 ✓）
    if (g_bend_cents != 0 && g_bend_at_frame >= 0 && !bend_sent && pos >= g_bend_at_frame) {
      ou_live_event_t bend{};
      bend.type = OU_LIVE_EV_PITCH_BEND;
      bend.a = g_bend_cents;
      bend.value = static_cast<float>(g_bend_cents) / 100.0f;
      bend.sample_time = pos;
      shm.PushEvent(bend);
      std::printf("  已发弯音事件 %d cents @ %d\n", g_bend_cents, static_cast<int>(pos));
      bend_sent = true;
    }
    if (!note_off_sent && pos >= note_off_at) {
      ou_live_event_t off{};
      off.type = OU_LIVE_EV_NOTE_OFF;
      off.a = tone;
      off.sample_time = pos;
      shm.PushEvent(off);
      note_off_sent = true;
    }

    const int got = shm.ReadAudio(pos, buffer.data(), n);
    if (got == 0) {
      if (firstUnderrun < 0) firstUnderrun = pos;
      ++underruns;
      shm.AddUnderrun();
      // **V86：丢帧统计** —— 读不到时也要把这一段**记成静音**写进输出 ✓
      // 这样抓下来的 WAV 与真实听到的一致（`--out`），丢帧会直接以波形缺口显形 ✓。
      if (g_audio != nullptr) {
        for (int i = 0; i < n; ++i) { g_audio->push_back(0.0f); g_audio->push_back(0.0f); }
      }
      continue;
    }
    for (int i = 0; i < n; ++i) {
      const double v = buffer[static_cast<size_t>(i) * 2];
      if (v > peak) peak = v;
      if (-v > peak) peak = -v;
      sum_sq += v * v;
      if (first_sound < 0 && (v > 0.01 || v < -0.01)) first_sound = pos + i;
    }
    // **V86**：把读到的样本收集起来（`--out` 时写 WAV ✓）。
    // 同时统计"整块全零"的次数 —— 那既可能是本该静音，也可能是**环里读到了陈旧/未写入的数据** ✗，
    // 是"丢帧"最直接的判据之一 ✓。
    if (g_audio != nullptr) {
      bool all_zero = true;
      for (int i = 0; i < n; ++i) {
        const float l = buffer[static_cast<size_t>(i) * 2];
        const float r = buffer[static_cast<size_t>(i) * 2 + 1];
        g_audio->push_back(l);
        g_audio->push_back(r);
        if (l != 0.0f || r != 0.0f) all_zero = false;
      }
      if (all_zero) ++g_silent_blocks;
      // **跳变检测**：相邻块边界处样本差过大 ⇒ 断点/丢帧（真机上听起来就是"啪"的一声 ✓）
      if (n > 0 && g_have_last) {
        const float first = buffer[0];
        const float d = first > g_last_sample ? first - g_last_sample : g_last_sample - first;
        if (d > 0.25f) ++g_boundary_jumps;
      }
      g_last_sample = buffer[static_cast<size_t>(n - 1) * 2];
      g_have_last = true;
    }
    read_frames += n;
    shm.SetAudioReadHead(pos + n);
  }

  const double rms = read_frames > 0 ? std::sqrt(sum_sq / read_frames) : 0.0;
  std::printf("跨语言端到端:\n");
  std::printf("  读取帧数          %lld / %lld\n", static_cast<long long>(read_frames),
              static_cast<long long>(frames));
  std::printf("  峰值 / RMS        %.4f / %.5f  %s\n", peak, rms, peak > 0.01 ? "有声音 OK" : "**静音**");
  if (first_sound >= 0) {
    std::printf("  按键→首样本       %.1f ms\n", first_sound * 1000.0 / 48000.0);
  }
  std::printf("  欠载块数          %d %s（首次位置 %lld = %.1f ms）\n", underruns,
              underruns == 0 ? "OK" : "**跟不上**",
              static_cast<long long>(firstUnderrun),
              firstUnderrun < 0 ? 0.0 : firstUnderrun * 1000.0 / 48000.0);
  std::printf("  单块最大等待      %.1f ms\n", max_wait_ms);
  std::printf("  引擎统计          write_head=%lld overrun=%lld underrun=%lld\n",
              static_cast<long long>(shm.AudioWriteHead()),
              static_cast<long long>(shm.Header()->overrun_count),
              static_cast<long long>(shm.Header()->underrun_count));
  return (peak > 0.01 && underruns == 0) ? 0 : 2;
}

void PrintHeader(const oulive::SharedMemory& shm) {
  const ou_live_header_t* h = shm.Header();
  std::printf("name                  %s\n", shm.name().c_str());
  std::printf("magic                 0x%08X\n", h->magic);
  std::printf("abi_version           %u\n", h->abi_version);
  std::printf("header_size           %u\n", h->header_size);
  std::printf("sample_rate           %u\n", h->sample_rate);
  std::printf("channels              %u\n", h->channels);
  std::printf("ring_frames           %u\n", h->ring_frames);
  std::printf("event_capacity        %u\n", h->event_capacity);
  std::printf("param_count           %u\n", h->param_count);
  std::printf("flags                 0x%X\n", h->flags);
  std::printf("audio_write_head      %lld\n", static_cast<long long>(h->audio_write_head));
  std::printf("audio_playhead        %lld\n", static_cast<long long>(h->audio_playhead));
  std::printf("render_ahead_frames   %lld\n", static_cast<long long>(h->render_ahead_frames));
  std::printf("engine_pid            %lld\n", static_cast<long long>(h->engine_pid));
  std::printf("engine_heartbeat_ms   %lld\n", static_cast<long long>(h->engine_heartbeat_ms));
  std::printf("underrun_count        %lld\n", static_cast<long long>(h->underrun_count));
  std::printf("overrun_count         %lld\n", static_cast<long long>(h->overrun_count));
  std::printf("pending_events        %lld\n",
              static_cast<long long>(h->event_write_head - h->event_read_head));
  std::printf("audio_offset_bytes    %llu\n", static_cast<unsigned long long>(shm.AudioOffsetBytes()));
  std::printf("total_bytes           %llu\n", static_cast<unsigned long long>(shm.TotalBytes()));
}

int SelfTest() {
  const std::string name = "Local\\OuLiveProbeSelfTest";
  oulive::SharedMemory shm;
  if (!shm.Create(name, 48000, 2, 4096, 1024, 16)) {
    std::printf("FAIL 创建共享内存\n");
    return 1;
  }
  std::string why;
  if (!shm.Validate(&why)) {
    std::printf("FAIL 自检校验: %s\n", why.c_str());
    return 1;
  }

  // 1) 写 128 帧 → 回读
  constexpr int kFrames = 128;
  float* audio = ou_live_audio_base(shm.Base(), shm.Header()->event_capacity);
  for (int i = 0; i < kFrames; ++i) {
    audio[i * 2] = static_cast<float>(i) * 0.001f;
    audio[i * 2 + 1] = -static_cast<float>(i) * 0.001f;
  }
  OU_LIVE_STORE(shm.Header()->audio_write_head, kFrames);

  float back[kFrames * 2];
  const int got = shm.ReadAudio(0, back, kFrames);
  float max_diff = 0.0f;
  for (int i = 0; i < got * 2; ++i) {
    const float expect = audio[i];
    const float d = back[i] - expect;
    if (d > max_diff) max_diff = d;
    if (-d > max_diff) max_diff = -d;
  }
  std::printf("音频环读写           读回 %d 帧, 最大偏差 %.3e %s\n", got, max_diff,
              (got == kFrames && max_diff == 0.0f) ? "OK" : "**异常**");

  // 2) 未就绪判定
  const int not_ready = shm.ReadAudio(1'000'000, back, kFrames);
  std::printf("未就绪判定           返回 %d 帧 %s\n", not_ready, not_ready == 0 ? "OK" : "**异常**");

  // 3) 事件环
  ou_live_event_t ev{};
  ev.type = OU_LIVE_EV_NOTE_ON;
  ev.a = 69;
  ev.value = 1.0f;
  ev.sample_time = 12345;
  const bool pushed = shm.PushEvent(ev);
  ou_live_header_t* h = shm.Header();
  const bool visible = h->event_write_head == 1;
  std::printf("事件环                push=%s write_head=%lld %s\n", pushed ? "true" : "false",
              static_cast<long long>(h->event_write_head),
              (pushed && visible) ? "OK" : "**异常**");

  // 4) 心跳
  shm.SetPlayhead(999);
  OU_LIVE_STORE(h->engine_heartbeat_ms, 1000);
  h->flags |= OU_LIVE_FLAG_ENGINE_ALIVE;
  const bool alive = shm.IsEngineAlive(1000);
  std::printf("心跳/存活             alive=%s playhead=%lld %s\n", alive ? "true" : "false",
              static_cast<long long>(h->audio_playhead), alive ? "OK" : "**异常**");

  shm.Close();
  return (got == kFrames && max_diff == 0.0f && not_ready == 0 && pushed && visible && alive) ? 0 : 2;
}

void PrintUsage() {
  std::printf(
      "用法:\n"
      "  ou_live_shm_probe --name \"Local\\OpenUtauLive.<instance>\" [--play-note <midi> --frames N --block B [--paced]]\n"
      "      打开引擎创建的映射并转储头部；给出 --play-note 时扮演插件演奏一个音\n"
      "  ou_live_shm_probe --self-test     不依赖其它进程的自检\n");
}

}  // namespace

int main(int argc, char** argv) {
  std::string name;
  bool self_test = false;
  int play_note = -1;
  bool paced = false;
  int64_t frames = 24000;
  int block = 128;
  for (int i = 1; i < argc; ++i) {
    const std::string arg = argv[i];
    if (arg == "--name" && i + 1 < argc) {
      name = argv[++i];
    } else if (arg == "--self-test") {
      self_test = true;
    } else if (arg == "--paced") {
      paced = true;
    } else if (arg == "--param" && i + 1 < argc) {
      const char* spec = argv[++i];
      const char* eq = std::strchr(spec, '=');
      if (eq != nullptr) {
        g_pre_param_idx = std::atoi(spec);
        g_pre_param_val = std::atof(eq + 1);
      }
    } else if (arg == "--cc" && i + 1 < argc) {
      const char* spec = argv[++i];
      const char* eq = std::strchr(spec, '=');
      if (eq != nullptr) {
        g_pre_cc_num = std::atoi(spec);
        g_pre_cc_val = std::atoi(eq + 1);
      }
    } else if (arg == "--bend" && i + 1 < argc) {
      g_bend_cents = std::atoi(argv[++i]);
    } else if (arg == "--bend-at" && i + 1 < argc) {
      g_bend_at_frame = std::atoi(argv[++i]);
    } else if (arg == "--out" && i + 1 < argc) {
      // **V86**：边按实时节奏读环、边把音频写 WAV ⇒ 丢帧会以波形缺口显形 ✓
      g_out_path = argv[++i];
    } else if (arg == "--play-note" && i + 1 < argc) {
      play_note = std::atoi(argv[++i]);
    } else if (arg == "--frames" && i + 1 < argc) {
      frames = std::atoll(argv[++i]);
    } else if (arg == "--block" && i + 1 < argc) {
      block = std::atoi(argv[++i]);
    } else if (arg == "--help" || arg == "-h") {
      PrintUsage();
      return 0;
    } else {
      std::printf("未知参数: %s\n", arg.c_str());
      PrintUsage();
      return 1;
    }
  }

  if (self_test) {
    std::printf("== ou_live_shm_probe 自检 ==\n");
    const int rc = SelfTest();
    std::printf(rc == 0 ? "== 自检通过 ==\n" : "== 自检未通过 ==\n");
    return rc;
  }

  if (name.empty()) {
    PrintUsage();
    return 1;
  }

  oulive::SharedMemory shm;
  if (!shm.Open(name)) {
    std::printf("FAIL 打不开共享内存: %s（引擎没在跑？名字对不对？）\n", name.c_str());
    return 1;
  }
  std::string why;
  const bool ok = shm.Validate(&why);
  std::printf("== ou_live_shm_probe ==\n");
  PrintHeader(shm);
  std::printf("validate              %s\n", ok ? "OK" : why.c_str());
  if (!ok) return 2;

  if (play_note >= 0) {
    // **V86**：`--out` 时把读到的音频收集起来（含读不到处的静音 ✓），结束时写 WAV
    // + 打印"丢帧"判据（整块全零 / 块边界跳变）✓ —— 这是"高 smp 下丢帧"唯一能测的仪器 ✓。
    std::vector<float> captured;
    if (g_out_path != nullptr) {
      captured.reserve(static_cast<size_t>(frames) * 2);
      g_audio = &captured;
    }
    const int rc = PlayNote(shm, play_note, frames, block, paced);
    if (g_out_path != nullptr) {
      if (WriteWav(g_out_path, captured, 2, 48000)) {
        std::printf("  音频已写出        %s（%zu 采样帧）\n", g_out_path, captured.size() / 2);
      } else {
        std::printf("  **音频写出失败**  %s\n", g_out_path);
      }
      std::printf("  整块全零          %d 块\n", g_silent_blocks);
      std::printf("  块边界跳变(>0.25) %d 处   ← 丢帧/断点的最直接判据\n", g_boundary_jumps);
    }
    return rc;
  }
  return 0;
}
