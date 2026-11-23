# Shared settings for the QNX 8.0 GCC toolchain files (tools/cmake/qnx-<arch>-gcc.cmake).
#
# Uses the SDP's nto<arch>-gcc drivers directly rather than qcc, so CMake identifies the compiler as GNU:
# dotnet/runtime's CMake (eng/native, src/mono) only applies its GCC settings to GNU or Clang.
# Requires QNX_HOST and QNX_TARGET (qnxsdp-env, or tools/mono_qnx_build.py --sdp).

macro(qflat_qnx_gcc_toolchain nto_prefix)
    if(NOT DEFINED ENV{QNX_HOST} OR NOT DEFINED ENV{QNX_TARGET})
        message(FATAL_ERROR "QNX_HOST and QNX_TARGET must be set; run the QNX SDP environment script first.")
    endif()

    file(TO_CMAKE_PATH "$ENV{QNX_HOST}" _qflat_qnx_host)
    file(TO_CMAKE_PATH "$ENV{QNX_TARGET}" _qflat_qnx_target)

    if(CMAKE_HOST_WIN32)
        set(_qflat_qnx_exe ".exe")
    else()
        set(_qflat_qnx_exe "")
    endif()

    set(CMAKE_C_COMPILER "${_qflat_qnx_host}/usr/bin/${nto_prefix}-gcc${_qflat_qnx_exe}")
    set(CMAKE_CXX_COMPILER "${_qflat_qnx_host}/usr/bin/${nto_prefix}-g++${_qflat_qnx_exe}")
    set(CMAKE_ASM_COMPILER "${CMAKE_C_COMPILER}")
    # eng/native/configuretools.cmake looks up ar, nm, objcopy, ... as "<target>-<tool>".
    set(CMAKE_C_COMPILER_TARGET ${nto_prefix})
    set(CMAKE_CXX_COMPILER_TARGET ${nto_prefix})

    string(REGEX REPLACE "^nto" "" _qflat_qnx_arch ${nto_prefix})
    if(_qflat_qnx_arch STREQUAL "aarch64")
        set(_qflat_qnx_arch "aarch64le")  # the SDP's target folder for 64-bit ARM (little-endian)
    endif()
    set(CMAKE_FIND_ROOT_PATH "${_qflat_qnx_target}/${_qflat_qnx_arch}" "${_qflat_qnx_target}")
    set(CMAKE_FIND_ROOT_PATH_MODE_PROGRAM NEVER)
    set(CMAKE_FIND_ROOT_PATH_MODE_LIBRARY ONLY)
    set(CMAKE_FIND_ROOT_PATH_MODE_INCLUDE ONLY)
    set(CMAKE_FIND_ROOT_PATH_MODE_PACKAGE ONLY)
endmacro()
