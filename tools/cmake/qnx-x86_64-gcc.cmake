# CMake toolchain file for QNX 8.0 x86_64 with the SDP's GCC driver. See qnx-gcc-common.cmake.
set(CMAKE_SYSTEM_NAME QNX)
set(CMAKE_SYSTEM_PROCESSOR x86_64)

include(${CMAKE_CURRENT_LIST_DIR}/qnx-gcc-common.cmake)
qflat_qnx_gcc_toolchain(ntox86_64)
