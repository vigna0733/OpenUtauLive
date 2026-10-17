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

# ---------------------------------------------------------------------------
# 4) VST3 发行态（clap-wrapper，thin 形态）—— K6 S1c
#
# thin：.vst3 不内嵌插件核，运行时按自身文件名在前述 CLAP 搜索路径里找
#       "同名 .clap"（这里是 ou_live_clap.clap，与上方 CLAP 目标产物同名）。
#       因此 .vst3 与 .clap 必须成对、同目录部署（docs/07 §12）。
# 纪律：本块只新增目标，ou_live_clap 目标的源/链接/后缀一行未动（K3 P6）。
# 依赖：free-audio/clap-wrapper v0.16.0（MIT），VST3 SDK v3.8.0_build_66（MIT）。
# ---------------------------------------------------------------------------
option(OULIVE_BUILD_VST3 "构建 VST3 发行态（clap-wrapper thin；需与同名 .clap 成对）" OFF)
if(OULIVE_BUILD_VST3)
  if(NOT OULIVE_BUILD_CLAP)
    message(FATAL_ERROR "OULIVE_BUILD_VST3=ON 需要同时打开 OULIVE_BUILD_CLAP=ON（wrapper 复用 clap 目标）")
  endif()

  include(FetchContent)
  # FetchContent 钉 tag v0.16.0（Q14）。用 tag 的 tarball 快照而非 git clone：
  # 产物与 tag 一一对应，且用 SHA256 钉死（可复现）；URL 指向 GitHub 的 codeload。
  FetchContent_Declare(clap_wrapper
    URL https://codeload.github.com/free-audio/clap-wrapper/tar.gz/refs/tags/v0.16.0
    URL_HASH SHA256=A82AAA537AEC88A25F48C1733567BFD000663A7A6E921CED3BD2FAA040E159EA
    DOWNLOAD_EXTRACT_TIMESTAMP TRUE)

  # CLAP SDK 侧车：wrapper v0.16.0 的源码无条件 include `clap/ext/draft/
  # gain-adjustment-metering.h`（CLAP 1.2.6 才有的 draft 扩展头），而本工程的
  # CLAP 目标仍钉 1.2.2（K3 P6：不改插件侧依赖/产物）。因此给 wrapper 单独
  # 提供一份 1.2.6 头文件（CLAP 1.x ABI 向后兼容：新头文件可加载旧插件）。
  FetchContent_Declare(oulive_clap126
    URL https://codeload.github.com/free-audio/clap/tar.gz/refs/tags/1.2.6
    URL_HASH SHA256=6548B5831AD9E92551C752753E535B18FEAD4001165EF1DF8E643EFEFA7133B7
    DOWNLOAD_EXTRACT_TIMESTAMP TRUE)

  # MSVC 运行库对齐：wrapper 在顶层使用时会把运行库改成 /MT；作为子工程集成时
  # 显式沿用本工程的默认 /MD（DLL），避免同一 .vst3 里 CRT 混装。
  if(MSVC AND NOT DEFINED CMAKE_MSVC_RUNTIME_LIBRARY)
    set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>DLL")
  endif()

  # VST3 SDK 解析顺序：
  #   1) -DVST3_SDK_ROOT=... 显式给定
  #   2) 本机离线装配目录 plugin/build/third_party/vst3sdk（docs/04 V129 有装配清单）
  #   3) 交给 wrapper 自己的依赖下载（CLAP_WRAPPER_DOWNLOAD_DEPENDENCIES，正常网络下可用）
  if(NOT DEFINED VST3_SDK_ROOT OR "${VST3_SDK_ROOT}" STREQUAL "")
    if(EXISTS "${CMAKE_CURRENT_BINARY_DIR}/third_party/vst3sdk/public.sdk/source/main/pluginfactory.cpp")
      set(VST3_SDK_ROOT "${CMAKE_CURRENT_BINARY_DIR}/third_party/vst3sdk" CACHE PATH "VST3 SDK 根目录")
    else()
      set(CLAP_WRAPPER_DOWNLOAD_DEPENDENCIES TRUE)
    endif()
  endif()

  # FetchContent_MakeAvailable 已包含 add_subdirectory（集成形态 = wrapper wiki 的 Integrated 路线）
  FetchContent_MakeAvailable(clap_wrapper)

  # TUID 钉死（Q16/U-10）：固定 32 位十六进制，绝不随构建/版本漂移。
  set(OULIVE_VST3_TUID "C9E9C573A293D543AC3C4295AB2F7D5B")
  # wrapper 函数内部会读这个变量设置 DLL 的 LIBRARY_OUTPUT_NAME。
  set(CLAP_WRAPPER_OUTPUT_NAME "ou_live_clap")

  add_library(ou_live_vst3 MODULE)
  target_add_vst3_wrapper(
    TARGET ou_live_vst3
    OUTPUT_NAME "ou_live_clap"
    SINGLE_PLUGIN_TUID "${OULIVE_VST3_TUID}"
    SUPPORTS_ALL_NOTE_EXPRESSIONS FALSE
    WINDOWS_FOLDER_VST3 TRUE)          # 标准 bundle：Name.vst3/Contents/x86_64-win/Name.vst3

  # 失败可诊断（V66）：wrapper 缺省在 Release 下把日志编译成空操作。
  # 这里把日志级别调到 2（LOGINFO+LOGDETAIL），不改 wrapper 源码；输出走 OutputDebugStringA。
  # 注：级别 1 在本版有上游宏缺陷（log.h 的 LOGINFO 是对象宏，展开成非法调用），故用 2。
  target_compile_definitions(ou_live_vst3-clap-wrapper-vst3-lib PRIVATE CLAP_WRAPPER_LOGLEVEL=2)
  target_compile_definitions(ou_live_vst3 PRIVATE CLAP_WRAPPER_LOGLEVEL=2)

  # 把 wrapper 目标的头文件搜索路径切到 CLAP 1.2.6 侧车（BEFORE：优先于 clap 1.2.2 的
  # INTERFACE include）。只影响 wrapper 的编译单元，插件目标一行未动。
  FetchContent_GetProperties(oulive_clap126)
  if(NOT oulive_clap126_POPULATED)
    FetchContent_Populate(oulive_clap126)
  endif()
  foreach(_tgt clap-wrapper-shared-detail ou_live_vst3-clap-wrapper-vst3-lib ou_live_vst3)
    target_include_directories(${_tgt} BEFORE PRIVATE "${oulive_clap126_SOURCE_DIR}/include")
  endforeach()
endif()
