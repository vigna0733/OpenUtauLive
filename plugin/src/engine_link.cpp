#include "engine_link.h"

#include <cstring>

#if defined(_WIN32)
#include <windows.h>
#else
#include <fcntl.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <unistd.h>
#endif

namespace oulive {
namespace {
constexpr int64_t RingMask(uint32_t v) { return static_cast<int64_t>(v) - 1; }
}  // namespace

SharedMemory::~SharedMemory() { Close(); }

bool SharedMemory::Open(const std::string& name) {
  Close();
  name_ = name;
#if defined(_WIN32)
  HANDLE mapping = OpenFileMappingA(FILE_MAP_READ | FILE_MAP_WRITE, FALSE, name.c_str());
  if (mapping == nullptr) return false;
  void* view = MapViewOfFile(mapping, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, 0);
  if (view == nullptr) {
    CloseHandle(mapping);
    return false;
  }
  handle_ = mapping;
  base_ = static_cast<uint8_t*>(view);
#else
  std::string path = name;
  if (path.empty() || path[0] != '/') path = "/" + path;
  const int fd = shm_open(path.c_str(), O_RDWR, 0600);
  if (fd < 0) return false;
  struct stat st {};
  if (fstat(fd, &st) != 0) {
    ::close(fd);
    return false;
  }
  void* view = mmap(nullptr, static_cast<size_t>(st.st_size), PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
  if (view == MAP_FAILED) {
    ::close(fd);
    return false;
  }
  fd_ = fd;
  base_ = static_cast<uint8_t*>(view);
  size_ = static_cast<uint64_t>(st.st_size);
#endif
  if (size_ == 0) size_ = TotalBytes();
  return true;
}

bool SharedMemory::Create(const std::string& name, uint32_t sample_rate, uint32_t channels,
                          uint32_t ring_frames, uint32_t event_capacity, uint32_t param_count) {
  Close();
  const uint64_t total = OU_LIVE_TOTAL_BYTES(event_capacity, ring_frames, channels);
  name_ = name;
#if defined(_WIN32)
  HANDLE mapping = CreateFileMappingA(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE,
                                      static_cast<DWORD>(total >> 32),
                                      static_cast<DWORD>(total & 0xFFFFFFFFull), name.c_str());
  if (mapping == nullptr) return false;
  void* view = MapViewOfFile(mapping, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, 0);
  if (view == nullptr) {
    CloseHandle(mapping);
    return false;
  }
  handle_ = mapping;
  base_ = static_cast<uint8_t*>(view);
#else
  std::string path = name;
  if (path.empty() || path[0] != '/') path = "/" + path;
  const int fd = shm_open(path.c_str(), O_RDWR | O_CREAT | O_EXCL, 0600);
  if (fd < 0) return false;
  if (ftruncate(fd, static_cast<off_t>(total)) != 0) {
    ::close(fd);
    shm_unlink(path.c_str());
    return false;
  }
  void* view = mmap(nullptr, total, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
  if (view == MAP_FAILED) {
    ::close(fd);
    shm_unlink(path.c_str());
    return false;
  }
  fd_ = fd;
  base_ = static_cast<uint8_t*>(view);
#endif
  size_ = total;
  std::memset(base_, 0, static_cast<size_t>(total));
  ou_live_header_t* hdr = Header();
  hdr->magic = OU_LIVE_MAGIC;
  hdr->abi_version = OU_LIVE_ABI_VERSION;
  hdr->header_size = OU_LIVE_HEADER_SIZE;
  hdr->sample_rate = sample_rate;
  hdr->channels = channels;
  hdr->ring_frames = ring_frames;
  hdr->event_capacity = event_capacity;
  hdr->param_count = param_count;
  return true;
}

void SharedMemory::Close() {
  if (base_ != nullptr) {
#if defined(_WIN32)
    UnmapViewOfFile(base_);
#else
    munmap(base_, static_cast<size_t>(size_));
#endif
    base_ = nullptr;
  }
#if defined(_WIN32)
  if (handle_ != nullptr) {
    CloseHandle(static_cast<HANDLE>(handle_));
    handle_ = nullptr;
  }
#else
  if (fd_ >= 0) {
    ::close(fd_);
    fd_ = -1;
  }
#endif
  size_ = 0;
}

bool SharedMemory::Validate(std::string* why) const {
  if (base_ == nullptr) {
    if (why) *why = "共享内存未打开";
    return false;
  }
  const ou_live_header_t* hdr = Header();
  if (hdr->magic != OU_LIVE_MAGIC) {
    if (why) *why = "magic 不匹配";
    return false;
  }
  if (hdr->abi_version != OU_LIVE_ABI_VERSION) {
    if (why) *why = "ABI 版本不匹配";
    return false;
  }
  if (hdr->header_size != OU_LIVE_HEADER_SIZE) {
    if (why) *why = "header_size 不匹配";
    return false;
  }
  if (hdr->channels == 0 || hdr->channels > OU_LIVE_MAX_CHANNELS) {
    if (why) *why = "通道数非法";
    return false;
  }
  return true;
}

bool SharedMemory::PushEvent(const ou_live_event_t& ev) {
  ou_live_header_t* hdr = Header();
  const int64_t w = OU_LIVE_LOAD(hdr->event_write_head);
  const int64_t r = OU_LIVE_LOAD(hdr->event_read_head);
  if (w - r >= static_cast<int64_t>(hdr->event_capacity) - 1) {
    OU_LIVE_STORE(hdr->overrun_count, OU_LIVE_LOAD(hdr->overrun_count) + 1);
    return false;
  }
  ou_live_event_base(base_)[OU_LIVE_EVENT_SLOT(w, hdr->event_capacity)] = ev;
  OU_LIVE_STORE(hdr->event_write_head, w + 1);
  return true;
}

int SharedMemory::ReadAudio(int64_t pos, float* dst, int frames) {
  ou_live_header_t* hdr = Header();
  if (OU_LIVE_LOAD(hdr->audio_write_head) < pos + frames) {
    return 0;  // 调用方输出静音并 AddUnderrun()
  }
  const uint32_t ch = hdr->channels;
  const int64_t mask = RingMask(hdr->ring_frames);
  float* audio = ou_live_audio_base(base_, hdr->event_capacity);
  for (int f = 0; f < frames; ++f) {
    const int64_t slot = (pos + f) & mask;
    for (uint32_t c = 0; c < ch; ++c) {
      dst[f * ch + c] = audio[slot * ch + c];
    }
  }
  return frames;
}

int64_t SharedMemory::AudioWriteHead() const { return OU_LIVE_LOAD(Header()->audio_write_head); }

void SharedMemory::SetPlayhead(int64_t pos) { OU_LIVE_STORE(Header()->audio_playhead, pos); }

void SharedMemory::SetAudioReadHead(int64_t pos) { OU_LIVE_STORE(Header()->audio_read_head, pos); }

void SharedMemory::AddUnderrun() {
  ou_live_header_t* hdr = Header();
  OU_LIVE_STORE(hdr->underrun_count, OU_LIVE_LOAD(hdr->underrun_count) + 1);
}

bool SharedMemory::IsEngineAlive(int64_t now_ms, int64_t timeout_ms) const {
  // 注意：这里用非 const 指针 —— 心跳/标志位按协议要用原子读（atomic_ref 不接受 const 引用）
  ou_live_header_t* hdr = Header();
  if ((hdr->flags & OU_LIVE_FLAG_ENGINE_ALIVE) == 0) return false;
  const int64_t beat = OU_LIVE_LOAD(hdr->engine_heartbeat_ms);
  return beat != 0 && now_ms - beat <= timeout_ms;
}

uint64_t SharedMemory::AudioOffsetBytes() const {
  return OU_LIVE_AUDIO_OFFSET(Header()->event_capacity);
}

uint64_t SharedMemory::TotalBytes() const {
  if (base_ == nullptr) return 0;
  const ou_live_header_t* hdr = Header();
  return OU_LIVE_TOTAL_BYTES(hdr->event_capacity, hdr->ring_frames, hdr->channels);
}

}  // namespace oulive
