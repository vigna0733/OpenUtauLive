// OuLive IPC protocol v1 — 权威定义（C/C++ 侧）
// 规格说明见 docs/01-ipc-protocol.md；C# 侧镜像见 shared/OuLive.Protocol（含布局断言）。
// 修改本文件必须同步修改：docs/01-ipc-protocol.md、shared/OuLive.Protocol、OU_LIVE_ABI_VERSION。
#ifndef OU_LIVE_PROTOCOL_H_
#define OU_LIVE_PROTOCOL_H_

#include <stdint.h>

#if defined(__cplusplus)
#include <atomic>
#else
#include <stdatomic.h>
#endif

#define OU_LIVE_ABI_VERSION 1u
#define OU_LIVE_HEADER_SIZE 128u
#define OU_LIVE_MAX_CHANNELS 2u
#define OU_LIVE_MAX_PARAMS 64u

/* "OUL1" little-endian */
#define OU_LIVE_MAGIC 0x314C554Fu

/* header.flags */
#define OU_LIVE_FLAG_ENGINE_ALIVE 0x1u
#define OU_LIVE_FLAG_OFFLINE_RENDER 0x2u
#define OU_LIVE_FLAG_SILENT_DEGRADED 0x4u /* 引擎不可用，插件正在静音降级 */

#ifdef __cplusplus
extern "C" {
#endif

/* 该头文件同时被 C（校验程序）与 C++（插件）包含：静态断言要选对关键字 */
#if defined(__cplusplus)
#define OU_LIVE_STATIC_ASSERT(cond, msg) static_assert(cond, msg)
#else
#define OU_LIVE_STATIC_ASSERT(cond, msg) _Static_assert(cond, msg)
#endif

typedef struct ou_live_header {
  uint32_t magic;            /*  0 */
  uint16_t abi_version;      /*  4 */
  uint16_t header_size;      /*  6 */
  uint32_t sample_rate;      /*  8 */
  uint32_t channels;         /* 12 */
  uint32_t ring_frames;      /* 16  2 的幂 */
  uint32_t event_capacity;   /* 20  2 的幂 */
  uint32_t param_count;      /* 24  <= OU_LIVE_MAX_PARAMS */
  uint32_t flags;            /* 28 */
  int64_t audio_write_head;  /* 32  引擎写: 已可见的绝对采样位置 + 1 (release) */
  int64_t audio_read_head;   /* 40  插件写: 已消费位置 (诊断) */
  int64_t audio_playhead;    /* 48  插件写: 当前 block 起始绝对位置 */
  int64_t engine_heartbeat_ms; /* 56 引擎写: 单调毫秒 */
  int64_t engine_pid;        /* 64 */
  int64_t underrun_count;    /* 72  插件写 */
  int64_t overrun_count;     /* 80  引擎写 */
  int64_t render_ahead_frames; /* 88 引擎承诺领先 playhead 的采样数 */
  int64_t event_write_head;  /* 96  插件写 (SPSC 生产) */
  int64_t event_read_head;   /*104  引擎写 (SPSC 消费) */
  int64_t reserved[2];       /*112 */
} ou_live_header_t;

OU_LIVE_STATIC_ASSERT(sizeof(ou_live_header_t) == OU_LIVE_HEADER_SIZE, "header must be 128 bytes");
OU_LIVE_STATIC_ASSERT(sizeof(((ou_live_header_t*)0)->audio_write_head) == 8, "int64 expected");

/* 事件类型 */
typedef enum ou_live_event_type {
  OU_LIVE_EV_NONE = 0,
  OU_LIVE_EV_NOTE_ON = 1,
  OU_LIVE_EV_NOTE_OFF = 2,
  OU_LIVE_EV_CC = 3,
  OU_LIVE_EV_PARAM = 4,
  OU_LIVE_EV_PITCH_BEND = 5,
  OU_LIVE_EV_TRANSPORT_START = 6,
  OU_LIVE_EV_TRANSPORT_STOP = 7,
  OU_LIVE_EV_LOCATE = 8,
  OU_LIVE_EV_TEMPO = 9,
  OU_LIVE_EV_PANIC = 10
} ou_live_event_type_t;

/* 事件记录：24 字节，无隐式 padding */
typedef struct ou_live_event {
  int32_t type;         /*  0 */
  int32_t a;            /*  4 */
  int32_t b;            /*  8 */
  float value;          /* 12 */
  int64_t sample_time;  /* 16 */
} ou_live_event_t;

OU_LIVE_STATIC_ASSERT(sizeof(ou_live_event_t) == 24, "event must be 24 bytes");

/* 参数快照：双缓冲，每槽 264 字节 */
typedef struct ou_live_params {
  uint32_t seq;                    /*  0 */
  uint32_t count;                  /*  4 */
  float values[OU_LIVE_MAX_PARAMS]; /* 8 */
} ou_live_params_t;

OU_LIVE_STATIC_ASSERT(sizeof(ou_live_params_t) == 264, "params slot must be 264 bytes");

/* ---- 跨语言原子访问 ----
 * 头里的索引/心跳字段由两个进程、两种语言读写，必须用 acquire/release 语义。
 *   · C   ：<stdatomic.h>
 *   · C++ ：优先 C++20 的 std::atomic_ref；编译器太老时回退到 GCC/Clang 内建 __atomic_*
 *           （MinGW GCC 6 这类老工具链仍能编过，方便在没有 MSVC 的机器上做验证） */
#if defined(__cplusplus)
#if defined(__cpp_lib_atomic_ref) || defined(_MSC_VER)
#include <atomic>
#define OU_LIVE_LOAD(field) \
  (::std::atomic_ref<int64_t>(reinterpret_cast<int64_t&>(field)).load(::std::memory_order_acquire))
#define OU_LIVE_STORE(field, value) \
  (::std::atomic_ref<int64_t>(reinterpret_cast<int64_t&>(field)).store((value), ::std::memory_order_release))
#else
#define OU_LIVE_LOAD(field) __atomic_load_n(&(field), __ATOMIC_ACQUIRE)
#define OU_LIVE_STORE(field, value) __atomic_store_n(&(field), (value), __ATOMIC_RELEASE)
#endif
#else
#include <stdatomic.h>
#define OU_LIVE_LOAD(field) atomic_load_explicit((_Atomic int64_t*)&(field), memory_order_acquire)
#define OU_LIVE_STORE(field, value) atomic_store_explicit((_Atomic int64_t*)&(field), (value), memory_order_release)
#endif

/* ---- 布局计算 ---- */

#define OU_LIVE_ALIGN_UP(x, a) (((x) + ((a) - 1u)) & ~((uint64_t)(a) - 1u))

#define OU_LIVE_EVENT_RING_OFFSET OU_LIVE_HEADER_SIZE
#define OU_LIVE_EVENT_RING_BYTES(cap) ((uint64_t)(cap) * sizeof(ou_live_event_t))
#define OU_LIVE_PARAMS_OFFSET(cap) (OU_LIVE_EVENT_RING_OFFSET + OU_LIVE_EVENT_RING_BYTES(cap))
#define OU_LIVE_PARAMS_BYTES (2u * sizeof(ou_live_params_t))
#define OU_LIVE_AUDIO_OFFSET(cap) \
  OU_LIVE_ALIGN_UP(OU_LIVE_PARAMS_OFFSET(cap) + OU_LIVE_PARAMS_BYTES, 64u)
#define OU_LIVE_TOTAL_BYTES(cap, frames, ch) \
  (OU_LIVE_AUDIO_OFFSET(cap) + (uint64_t)(frames) * (ch) * sizeof(float))

/* ---- 环索引 ---- */

#define OU_LIVE_RING_MASK(frames_pow2) ((int64_t)(frames_pow2) - 1)
/* 绝对采样位置 -> 环内样本索引（返回交错样本下标，需再乘 channels） */
#define OU_LIVE_AUDIO_SLOT(pos, frames_pow2) ((pos) & OU_LIVE_RING_MASK(frames_pow2))
/* 绝对采样位置 -> 环内帧下标 */
#define OU_LIVE_EVENT_SLOT(pos, cap_pow2) ((pos) & OU_LIVE_RING_MASK(cap_pow2))

/* 参数槽指针 */
static inline ou_live_params_t* ou_live_params_slot(uint8_t* base, uint32_t event_capacity, int slot) {
  return (ou_live_params_t*)(base + OU_LIVE_PARAMS_OFFSET(event_capacity)) + slot;
}

static inline float* ou_live_audio_base(uint8_t* base, uint32_t event_capacity) {
  return (float*)(base + OU_LIVE_AUDIO_OFFSET(event_capacity));
}

static inline ou_live_event_t* ou_live_event_base(uint8_t* base) {
  return (ou_live_event_t*)(base + OU_LIVE_EVENT_RING_OFFSET);
}

#ifdef __cplusplus
} /* extern "C" */
#endif

#endif /* OU_LIVE_PROTOCOL_H_ */
