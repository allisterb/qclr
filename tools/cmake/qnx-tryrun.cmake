# try_run() answers for cross-compiling dotnet/runtime's src/native/libs to QNX 8.0 (cmake -C this file).
# Exit code 0 means the probe program succeeded. Both are POSIX behaviours QNX 8.0 documents.
set(HAVE_CLOCK_REALTIME_EXITCODE 0 CACHE STRING "clock_gettime(CLOCK_REALTIME) works")
set(HAVE_SHM_OPEN_THAT_WORKS_WELL_ENOUGH_WITH_MMAP_EXITCODE 0 CACHE STRING "shm_open + ftruncate + mmap works")
