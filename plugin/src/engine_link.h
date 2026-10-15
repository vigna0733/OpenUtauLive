// OuLive 共享内存客户端（插件侧）。纯 C++，无第三方依赖。
// 规格：docs/01-ipc-protocol.md；权威结构体：shared/include/ou_live_protocol.h
//
// 线程约定（决定了这个类为什么只有这么几个方法）：
//   · 事件环：**只有音频线程**写（PushEvent），永不阻塞、永不分配
//   · 音频环：**只有音频线程**读（ReadAudio），未就绪返回 0，由调用方输出静音
//   · Playhead/Underrun 由音频线程写；看门狗线程只读 IsEngineAlive
#pragma once

#include <cstdint>
#include <string>

#include "ou_live_protocol.h"

namespace oulive {

class SharedMemory {
 public:
  SharedMemory() = default;
  ~SharedMemory();
  SharedMemory(const SharedMemory&) = delete;
  SharedMemory& operator=(const SharedMemory&) = delete;

  /// 打开一个已存在的映射（插件侧正常用法；引擎先建好并回报名字）。
  bool Open(const std::string& name);

  /// 创建映射并初始化头（测试/引擎侧用）。
  bool Create(const std::string& name, uint32_t sample_rate, uint32_t channels,
              uint32_t ring_frames, uint32_t event_capacity, uint32_t param_count);

  void Close();
  bool IsOpen() const { return base_ != nullptr; }

  ou_live_header_t* Header() const { return reinterpret_cast<ou_live_header_t*>(base_); }
  uint8_t* Base() const { return base_; }
  const std::string& name() const { return name_; }

  /// 校验 magic / ABI / 头大小 / 通道数；不一致返回 false（不抛异常：这是音频线程可能走到的地方）。
  bool Validate(std::string* why = nullptr) const;

  // ---- 事件环（插件 → 引擎）----
  /// 环满时返回 false，调用方计 overrun，**绝不阻塞**。
  bool PushEvent(const ou_live_event_t& ev);

  // ---- 音频环（引擎 → 插件）----
  /// 读取 [pos, pos + frames) 的交错样本；未就绪返回 0。
  int ReadAudio(int64_t pos, float* dst, int frames);

  int64_t AudioWriteHead() const;
  void SetPlayhead(int64_t pos);
  void SetAudioReadHead(int64_t pos);
  void AddUnderrun();

  bool IsEngineAlive(int64_t now_ms, int64_t timeout_ms = 2000) const;

  // 布局查询（诊断用）
  uint64_t AudioOffsetBytes() const;
  uint64_t TotalBytes() const;

 private:
  void* handle_ = nullptr;  // Windows: HANDLE；POSIX: 未使用
  int fd_ = -1;             // POSIX: shm fd
  uint8_t* base_ = nullptr;
  std::string name_;
  uint64_t size_ = 0;
};

}  // namespace oulive
