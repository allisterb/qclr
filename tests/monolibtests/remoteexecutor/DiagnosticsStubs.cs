// qflat: stands in for the Microsoft.Diagnostics.NETCore.Client and Microsoft.Diagnostics.Runtime (ClrMD) packages when
// tools/mono_libtests.py compiles arcade's Microsoft.DotNet.RemoteExecutor from source. RemoteExecutor uses them only to
// collect a dump and thread stacks from a timed-out child process, inside try/catch; these throw, so that collection
// is skipped. Only the members RemoteInvokeHandle.cs uses exist.
using System;
using System.Collections.Generic;

namespace Microsoft.Diagnostics.NETCore.Client
{
    public enum DumpType { Normal = 1, WithHeap = 2, Triage = 3, Full = 4 }

    public sealed class DiagnosticsClient
    {
        public DiagnosticsClient(int processId) => throw new NotSupportedException("no diagnostics client in qflat's test build");

        public void WriteDump(DumpType dumpType, string dumpPath, bool logDumpGeneration = false) => throw new NotSupportedException();
    }
}

namespace Microsoft.Diagnostics.Runtime
{
    [Flags]
    public enum ClrThreadState
    {
        TS_Background = 0x200,
        TS_InSTA = 0x4000,
        TS_InMTA = 0x8000,
        TS_TPWorkerThread = 0x1000000,
        TS_CompletionPortThread = 0x8000000,
    }

    public sealed class DataTarget : IDisposable
    {
        DataTarget() { }

        public static DataTarget CreateSnapshotAndAttach(int processId) => throw new NotSupportedException("no ClrMD in qflat's test build");

        public IEnumerable<ClrInfo> ClrVersions => throw new NotSupportedException();

        public void Dispose() { }
    }

    public sealed class ClrInfo
    {
        ClrInfo() { }

        public ClrRuntime CreateRuntime() => throw new NotSupportedException();
    }

    public sealed class ClrRuntime
    {
        ClrRuntime() { }

        public IEnumerable<ClrThread> Threads => throw new NotSupportedException();
    }

    public sealed class ClrThread
    {
        ClrThread() { }

        public bool IsAlive => throw new NotSupportedException();
        public bool IsFinalizer => throw new NotSupportedException();
        public bool IsGc => throw new NotSupportedException();
        public int ManagedThreadId => throw new NotSupportedException();
        public uint OSThreadId => throw new NotSupportedException();
        public ClrThreadState State => throw new NotSupportedException();

        public IEnumerable<ClrStackFrame> EnumerateStackTrace(bool includeContext = false) => throw new NotSupportedException();
    }

    public sealed class ClrStackFrame
    {
        ClrStackFrame() { }
    }
}
