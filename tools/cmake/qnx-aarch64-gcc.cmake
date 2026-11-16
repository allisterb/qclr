# CMake toolchain file for QNX 8.0 aarch64 (little-endian) with the SDP's GCC driver. See qnx-gcc-common.cmake.
set(CMAKE_SYSTEM_NAME QNX)
set(CMAKE_SYSTEM_PROCESSOR aarch64)

include(${CMAKE_CURRENT_LIST_DIR}/qnx-gcc-common.cmake)
qflat_qnx_gcc_toolchain(ntoaarch64)
