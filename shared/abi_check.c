/* ABI 校验：打印 C 侧的结构体大小/偏移与布局派生值。
 * scripts/verify-abi.ps1 会把它与 C# 侧（OuLive.Spike --abi）逐行比对。
 * 编译：g++ -std=c11 -I shared/include shared/abi_check.c -o abi_check
 */
#include <stddef.h>
#include <stdio.h>

#include "ou_live_protocol.h"

#define P_INT(name, value) printf("%s %d\n", name, (int)(value))
/* 用 unsigned long + %lu：布局值都远小于 4G，且避免 MinGW 对 %llu 的格式告警 */
#define P_ULL(name, value) printf("%s %lu\n", name, (unsigned long)(value))

int main(void) {
  P_INT("sizeof.header", sizeof(ou_live_header_t));
  P_INT("sizeof.event", sizeof(ou_live_event_t));
  P_INT("sizeof.params", sizeof(ou_live_params_t));

  P_INT("offset.magic", offsetof(ou_live_header_t, magic));
  P_INT("offset.abi_version", offsetof(ou_live_header_t, abi_version));
  P_INT("offset.sample_rate", offsetof(ou_live_header_t, sample_rate));
  P_INT("offset.ring_frames", offsetof(ou_live_header_t, ring_frames));
  P_INT("offset.param_count", offsetof(ou_live_header_t, param_count));
  P_INT("offset.flags", offsetof(ou_live_header_t, flags));
  P_INT("offset.audio_write_head", offsetof(ou_live_header_t, audio_write_head));
  P_INT("offset.audio_playhead", offsetof(ou_live_header_t, audio_playhead));
  P_INT("offset.engine_heartbeat_ms", offsetof(ou_live_header_t, engine_heartbeat_ms));
  P_INT("offset.underrun_count", offsetof(ou_live_header_t, underrun_count));
  P_INT("offset.render_ahead_frames", offsetof(ou_live_header_t, render_ahead_frames));
  P_INT("offset.event_write_head", offsetof(ou_live_header_t, event_write_head));
  P_INT("offset.event_read_head", offsetof(ou_live_header_t, event_read_head));

  P_INT("offset.event.type", offsetof(ou_live_event_t, type));
  P_INT("offset.event.a", offsetof(ou_live_event_t, a));
  P_INT("offset.event.b", offsetof(ou_live_event_t, b));
  P_INT("offset.event.value", offsetof(ou_live_event_t, value));
  P_INT("offset.event.sample_time", offsetof(ou_live_event_t, sample_time));

  /* 布局派生值：C 与 C# 必须算出同一个数 */
  P_ULL("layout.event_ring_offset", OU_LIVE_EVENT_RING_OFFSET);
  P_ULL("layout.params_offset_1024", OU_LIVE_PARAMS_OFFSET(1024));
  P_ULL("layout.audio_offset_1024", OU_LIVE_AUDIO_OFFSET(1024));
  P_ULL("layout.total_1024_4096_2", OU_LIVE_TOTAL_BYTES(1024, 4096, 2));
  return 0;
}
