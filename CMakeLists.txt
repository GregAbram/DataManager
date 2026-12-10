cmake_minimum_required(VERSION 3.20)
project(DataManager VERSION 0.1.0 LANGUAGES C CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)

option(DM_BUILD_SHARED "Build the core as a shared library (off for iOS)" ON)
option(DM_BUILD_TOOLS  "Build the dm executable and test tools" ON)
option(DM_BUILD_TESTS  "Build unit tests" ON)

# Android 15+ devices may use 16 KB pages; NDKs before r28 link for 4 KB.
if(ANDROID)
  add_link_options(-Wl,-z,max-page-size=16384)
endif()

if(CMAKE_SYSTEM_NAME STREQUAL "iOS")
  set(DM_BUILD_SHARED OFF)
  set(DM_BUILD_TOOLS OFF)
  set(DM_BUILD_TESTS OFF)
endif()

# --- zstd (pinned release, built from source so every platform matches) ---
include(FetchContent)
set(ZSTD_BUILD_PROGRAMS OFF CACHE BOOL "" FORCE)
set(ZSTD_BUILD_TESTS    OFF CACHE BOOL "" FORCE)
set(ZSTD_BUILD_SHARED   OFF CACHE BOOL "" FORCE)
set(ZSTD_BUILD_STATIC   ON  CACHE BOOL "" FORCE)
set(ZSTD_LEGACY_SUPPORT OFF CACHE BOOL "" FORCE)
FetchContent_Declare(zstd
  URL https://github.com/facebook/zstd/releases/download/v1.5.7/zstd-1.5.7.tar.gz
  URL_HASH SHA256=eb33e51f49a15e023950cd7825ca74a4a2b43db8354825ac24fc1b7ee09e6fa3
  SOURCE_SUBDIR build/cmake
  DOWNLOAD_EXTRACT_TIMESTAMP ON)
FetchContent_MakeAvailable(zstd)

find_package(Threads REQUIRED)

if(WIN32)
  # Keep windows.h from defining min/max macros and pulling in the world.
  add_compile_definitions(NOMINMAX WIN32_LEAN_AND_MEAN _CRT_SECURE_NO_WARNINGS)
endif()

set(DM_SOURCES
  src/codec.cpp
  src/wire.cpp
  src/net.cpp
  src/store.cpp
  src/hub.cpp
  src/access.cpp
  src/upstream.cpp
  src/server.cpp
  src/client.cpp
  src/capi.cpp)

if(DM_BUILD_SHARED)
  add_library(dmcore SHARED ${DM_SOURCES})
else()
  add_library(dmcore STATIC ${DM_SOURCES})
endif()

target_include_directories(dmcore
  PUBLIC  include
  PRIVATE src third_party ${zstd_SOURCE_DIR}/lib)
target_compile_definitions(dmcore PRIVATE DM_BUILDING_LIBRARY)
target_link_libraries(dmcore PRIVATE libzstd_static Threads::Threads)
if(WIN32)
  target_link_libraries(dmcore PRIVATE ws2_32 iphlpapi)
endif()
if(ANDROID)
  target_link_libraries(dmcore PRIVATE log)
endif()
# Linux: export only the dm_ API, not the zstd or (when linked in) C++ runtime
# symbols, so the library can't clash with the host app's copies.
if(CMAKE_SYSTEM_NAME STREQUAL "Linux" AND DM_BUILD_SHARED)
  target_link_options(dmcore PRIVATE -Wl,--exclude-libs,ALL)
endif()
if(CMAKE_CXX_COMPILER_ID MATCHES "Clang|GNU")
  target_compile_options(dmcore PRIVATE -Wall -Wextra -Wno-unused-parameter)
endif()

if(DM_BUILD_TOOLS)
  # The dm executable uses the C++ internals directly (it is the server).
  add_executable(dm tools/dm_main.cpp ${DM_SOURCES})
  target_include_directories(dm PRIVATE include src third_party ${zstd_SOURCE_DIR}/lib)
  target_compile_definitions(dm PRIVATE DM_STATIC_INTERNAL)
  target_link_libraries(dm PRIVATE libzstd_static Threads::Threads)
  if(WIN32)
    target_link_libraries(dm PRIVATE ws2_32 iphlpapi)
  endif()

  # dm_gen writes a synthetic project into a store, for measuring large data.
  add_executable(dm_gen tools/dm_gen.cpp ${DM_SOURCES})
  target_include_directories(dm_gen PRIVATE include src third_party ${zstd_SOURCE_DIR}/lib)
  target_compile_definitions(dm_gen PRIVATE DM_STATIC_INTERNAL)
  target_link_libraries(dm_gen PRIVATE libzstd_static Threads::Threads)
  if(WIN32)
    target_link_libraries(dm_gen PRIVATE ws2_32 iphlpapi)
  endif()

  # dm_probe is a client written only against the public C API.
  add_executable(dm_probe tools/dm_probe.c)
  target_link_libraries(dm_probe PRIVATE dmcore)
endif()

# macOS: sign binaries after every link with a fixed identity, so the
# application firewall (which tracks code signatures) keeps its "allow
# incoming connections" setting across rebuilds. E.g.
#   cmake -B build -DDM_CODESIGN_IDENTITY="Apple Development: you@example.com (TEAMID)"
set(DM_CODESIGN_IDENTITY "$ENV{DM_CODESIGN_IDENTITY}" CACHE STRING
    "macOS code-signing identity for dm, dm_probe and dmcore (empty: do not sign)")
function(dm_codesign target)
  if(APPLE AND DM_CODESIGN_IDENTITY)
    add_custom_command(TARGET ${target} POST_BUILD
      COMMAND codesign --force --timestamp=none --sign "${DM_CODESIGN_IDENTITY}" $<TARGET_FILE:${target}>
      COMMENT "Signing ${target}"
      VERBATIM)
  endif()
endfunction()
dm_codesign(dmcore)
if(DM_BUILD_TOOLS)
  dm_codesign(dm)
  dm_codesign(dm_probe)
endif()

if(DM_BUILD_TESTS)
  enable_testing()
  add_executable(dm_tests tests/unit_tests.cpp ${DM_SOURCES})
  target_include_directories(dm_tests PRIVATE include src third_party ${zstd_SOURCE_DIR}/lib)
  target_compile_definitions(dm_tests PRIVATE DM_STATIC_INTERNAL)
  target_link_libraries(dm_tests PRIVATE libzstd_static Threads::Threads)
  if(WIN32)
    target_link_libraries(dm_tests PRIVATE ws2_32 iphlpapi)
  endif()
  add_test(NAME unit COMMAND dm_tests)
  add_test(NAME vendored_dmlink COMMAND ${CMAKE_COMMAND}
    -DORIGINAL=${CMAKE_CURRENT_SOURCE_DIR}/paraview/DMLink.py
    -DVENDORED=${CMAKE_CURRENT_SOURCE_DIR}/abr_server/abr_server/DMLink.py
    -P ${CMAKE_CURRENT_SOURCE_DIR}/tests/check_vendored.cmake)
  find_package(Python3 COMPONENTS Interpreter)
  if(Python3_Interpreter_FOUND)
    add_test(NAME abr_states COMMAND Python3::Interpreter
      ${CMAKE_CURRENT_SOURCE_DIR}/tests/test_abr_states.py $<TARGET_FILE:dm>)
    add_test(NAME upstream COMMAND Python3::Interpreter
      ${CMAKE_CURRENT_SOURCE_DIR}/tests/test_upstream.py $<TARGET_FILE:dm>)
    add_test(NAME cache_removals COMMAND Python3::Interpreter
      ${CMAKE_CURRENT_SOURCE_DIR}/tests/test_cache_removals.py $<TARGET_FILE:dm>)
  endif()
endif()
