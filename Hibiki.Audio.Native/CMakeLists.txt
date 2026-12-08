cmake_minimum_required(VERSION 3.20)
# The oldest macOS the libraries run on; has to be set before project().
set(CMAKE_OSX_DEPLOYMENT_TARGET "15.0" CACHE STRING "Minimum macOS version")
project(HibikiAudioNative C CXX)

# Static C runtime on Windows, so the library needs no Visual C++ redistributable.
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded")
set(CMAKE_C_STANDARD 11)
set(CMAKE_C_STANDARD_REQUIRED ON)
set(CMAKE_C_VISIBILITY_PRESET hidden)
set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_VISIBILITY_PRESET hidden)

# ---- hibiki_miniaudio: output --------------------------------------------------------------------------------------
add_library(hibiki_miniaudio SHARED shim/hibiki_miniaudio.c shim/miniaudio_impl.c shim/hbk_atomic.h)
target_include_directories(hibiki_miniaudio PUBLIC shim PRIVATE third_party/miniaudio)

# Device I/O only; decoding is FFmpeg's job. Only the modern audio systems: WASAPI on Windows, PulseAudio and ALSA on
# Linux, CoreAudio on macOS (a null device is always there for tests). Backends are loaded at run time, so none is
# a link-time dependency, except on macOS.
target_compile_definitions(hibiki_miniaudio PRIVATE
    MA_NO_DECODING MA_NO_ENCODING MA_NO_ENGINE MA_NO_NODE_GRAPH MA_NO_RESOURCE_MANAGER MA_NO_GENERATION
    MA_NO_WINMM MA_NO_DSOUND MA_NO_JACK MA_NO_OSS MA_NO_AUDIO4 MA_NO_SNDIO
    MA_NO_AAUDIO MA_NO_OPENSL MA_NO_WEBAUDIO)

if(UNIX AND NOT APPLE)
    target_link_libraries(hibiki_miniaudio PRIVATE m dl pthread)
endif()
if(APPLE)
    # An application that loads the frameworks at run time can fail Apple's notarization; they are on every Mac.
    target_compile_definitions(hibiki_miniaudio PRIVATE MA_NO_RUNTIME_LINKING)
    target_link_libraries(hibiki_miniaudio PRIVATE
        "-framework CoreFoundation" "-framework CoreAudio" "-framework AudioToolbox")
endif()

if(MSVC)
    set_source_files_properties(shim/hibiki_miniaudio.c PROPERTIES COMPILE_OPTIONS "/W4;/WX")
else()
    set_source_files_properties(shim/hibiki_miniaudio.c PROPERTIES COMPILE_OPTIONS "-Wall;-Wextra;-Werror")
endif()

# One folder for everything built, so a test finds the library next to itself on Windows.
set_target_properties(hibiki_miniaudio PROPERTIES
    RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/out"
    LIBRARY_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/out"
    RUNTIME_OUTPUT_DIRECTORY_DEBUG "${CMAKE_BINARY_DIR}/out"
    RUNTIME_OUTPUT_DIRECTORY_RELEASE "${CMAKE_BINARY_DIR}/out"
    LIBRARY_OUTPUT_DIRECTORY_DEBUG "${CMAKE_BINARY_DIR}/out"
    LIBRARY_OUTPUT_DIRECTORY_RELEASE "${CMAKE_BINARY_DIR}/out")

# ---- hibiki_stretch: time stretching --------------------------------------------------------------------------------
add_library(hibiki_stretch SHARED shim/hibiki_stretch.cpp shim/hibiki_stretch.h)
target_include_directories(hibiki_stretch PUBLIC shim PRIVATE third_party)

# On Linux the C++ runtime goes inside the library, so that it asks nothing of the system beyond glibc. Not every
# distribution has the static runtime installed; a local build there links the shared one.
if(UNIX AND NOT APPLE)
    include(CheckCXXSourceCompiles)
    set(CMAKE_REQUIRED_LINK_OPTIONS -static-libstdc++ -static-libgcc)
    check_cxx_source_compiles("#include <string>\nint main() { return (int)std::string(\"x\").size(); }" HBK_STATIC_CXX)
    unset(CMAKE_REQUIRED_LINK_OPTIONS)
    if(HBK_STATIC_CXX)
        target_link_options(hibiki_stretch PRIVATE -static-libstdc++ -static-libgcc LINKER:--exclude-libs,ALL)
    endif()
endif()

if(MSVC)
    target_compile_options(hibiki_stretch PRIVATE /EHsc /bigobj)
else()
    target_compile_options(hibiki_stretch PRIVATE -O3)
endif()

set_target_properties(hibiki_stretch PROPERTIES
    RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/out"
    LIBRARY_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/out"
    RUNTIME_OUTPUT_DIRECTORY_DEBUG "${CMAKE_BINARY_DIR}/out"
    RUNTIME_OUTPUT_DIRECTORY_RELEASE "${CMAKE_BINARY_DIR}/out"
    LIBRARY_OUTPUT_DIRECTORY_DEBUG "${CMAKE_BINARY_DIR}/out"
    LIBRARY_OUTPUT_DIRECTORY_RELEASE "${CMAKE_BINARY_DIR}/out")

# ---- tests ---------------------------------------------------------------------------------------------------------
enable_testing()
add_executable(miniaudio_smoke tests/miniaudio_smoke.c)
target_link_libraries(miniaudio_smoke PRIVATE hibiki_miniaudio)
if(UNIX AND NOT APPLE)
    target_link_libraries(miniaudio_smoke PRIVATE m)
endif()
if(MSVC)
    target_compile_options(miniaudio_smoke PRIVATE /W4 /WX)
else()
    target_compile_options(miniaudio_smoke PRIVATE -Wall -Wextra -Werror)
endif()
set_target_properties(miniaudio_smoke PROPERTIES
    RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/out"
    RUNTIME_OUTPUT_DIRECTORY_DEBUG "${CMAKE_BINARY_DIR}/out"
    RUNTIME_OUTPUT_DIRECTORY_RELEASE "${CMAKE_BINARY_DIR}/out")
add_test(NAME miniaudio_smoke COMMAND miniaudio_smoke)

add_executable(stretch_smoke tests/stretch_smoke.c)
target_link_libraries(stretch_smoke PRIVATE hibiki_stretch)
if(UNIX AND NOT APPLE)
    target_link_libraries(stretch_smoke PRIVATE m)
endif()
set_target_properties(stretch_smoke PROPERTIES
    RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/out"
    RUNTIME_OUTPUT_DIRECTORY_DEBUG "${CMAKE_BINARY_DIR}/out"
    RUNTIME_OUTPUT_DIRECTORY_RELEASE "${CMAKE_BINARY_DIR}/out")
add_test(NAME stretch_smoke COMMAND stretch_smoke)

# Needs a real audio system (plays silence on the default device). Off for CI machines without one.
option(HBK_HARDWARE_TESTS "Add the test that opens the real default audio device" OFF)
if(HBK_HARDWARE_TESTS)
    add_test(NAME miniaudio_real_device COMMAND miniaudio_smoke --real)
endif()
