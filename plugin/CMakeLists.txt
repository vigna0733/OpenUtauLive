cmake_minimum_required(VERSION 3.28)
project(OpenUtauLive LANGUAGES C CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)

if(MSVC)
  # /utf-8 必须有：源码是 UTF-8（含中文注释），否则 MSVC 在 GBK 代码页下会把注释解错，
  # 甚至导致预处理器错乱（实测报 C1020 unexpected #endif）。
  add_compile_options(/W4 /permissive- /utf-8)
else()
  add_compile_options(-Wall -Wextra)
endif()

set(OULIVE_SHARED_INCLUDE "${CMAKE_CURRENT_SOURCE_DIR}/../shared/include" CACHE PATH "共享协议头目录")

# ---------------------------------------------------------------------------
# 1) 协议客户端（插件与引擎共用的薄封装）—— M1，已可在本机编译
# ---------------------------------------------------------------------------
add_library(ou_live_link STATIC src/engine_link.cpp)
target_include_directories(ou_live_link PUBLIC
  "${CMAKE_CURRENT_SOURCE_DIR}/src"
  "${OULIVE_SHARED_INCLUDE}")

# ---------------------------------------------------------------------------
# 2) 共享内存探针 —— 跨语言互通验证与现场诊断
# ---------------------------------------------------------------------------
add_executable(ou_live_shm_probe src/shm_probe.cpp)
target_link_libraries(ou_live_shm_probe PRIVATE ou_live_link)

# ---------------------------------------------------------------------------
# 3) CLAP 插件（薄客户端）—— M2
#
# 默认关闭：需要拉取 CLAP SDK。打开后：
#   cmake -S plugin -B plugin/build -DOULIVE_BUILD_CLAP=ON
#   cmake --build plugin/build --config Release
# VST3/AU 由 clap-wrapper 从 CLAP 反向投影得到（见 docs/00-architecture.md §3）。
# ---------------------------------------------------------------------------
option(OULIVE_BUILD_CLAP "构建 CLAP 插件壳（M2）" OFF)
if(OULIVE_BUILD_CLAP)
  include(FetchContent)
  FetchContent_Declare(clap
    GIT_REPOSITORY https://github.com/free-audio/clap.git
    GIT_TAG 1.2.2)
  FetchContent_MakeAvailable(clap)

  add_library(ou_live_clap MODULE src/plugin.cpp src/gui/plugin_gui.cpp src/gui/plugin_gui_lyrics.cpp)
  target_link_libraries(ou_live_clap PRIVATE ou_live_link clap)
  target_include_directories(ou_live_clap PRIVATE "${CMAKE_CURRENT_SOURCE_DIR}/src")
  if(WIN32)
    target_link_libraries(ou_live_clap PRIVATE ws2_32)   # 控制面 TCP 客户端
  endif()
  if(APPLE)
    set_target_properties(ou_live_clap PROPERTIES BUNDLE TRUE
      BUNDLE_EXTENSION clap
      XCODE_ATTRIBUTE_PRODUCT_BUNDLE_IDENTIFIER "dev.oulive.plugin")
  elseif(WIN32)
    # Windows 上 CLAP 就是"后缀为 .clap 的 DLL"（宿主按后缀扫描插件目录）
    set_target_properties(ou_live_clap PROPERTIES SUFFIX ".clap" PREFIX "")
  endif()

  # 迷你 CLAP 宿主校验器 —— M2 验收（本机没有 DAW，但它走同一套 ABI）
  add_executable(ou_live_clap_check src/clap_host_check.cpp)
  target_link_libraries(ou_live_clap_check PRIVATE clap ou_live_link)
endif()
