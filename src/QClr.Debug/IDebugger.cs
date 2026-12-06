namespace QClr.Debug;

using System;
using System.Collections.Generic;
using System.Net;

/// <summary>A thread as DAP shows it; ids are small and never reused (VS's rule).</summary>
public sealed record DebugThread(int Id, string Name);

/// <summary>A stack frame; <see cref="Id"/> is valid until the program resumes.</summary>
public sealed record DebugFrame(int Id, string Name, string? Path, int Line, int Column);

/// <summary>A variable or an evaluation's result; <see cref="Reference"/> &gt; 0 when it has children (valid until resume).</summary>
public sealed record DebugValue(string Name, string Value, string? Type, int Reference, string? EvaluateName);

/// <summary>A breakpoint as set: VS needs <see cref="Line"/> when verified and <see cref="Message"/> when not.</summary>
public sealed record DebugBreakpoint(int Id, bool Verified, int Line, string? Message);

/// <summary>The exception a thread stopped on, for DAP's exceptionInfo (<see cref="Id"/> is "CLR/&lt;type&gt;").</summary>
public sealed record DebugException(string Id, string Description, string? TypeName, string? StackTrace);

/// <summary>
/// Which backend a session needs (task 0014): <see cref="Runtime"/> "mono" or "nanoclr", from qclr-run's ready line or
/// an attach's <c>runtime</c>; nanoCLR's also take the debugger token and the folders of the app's symbols.
/// <see cref="ProgramOutput"/>: the debugger relays the program's own text (an attach, where no qclr-run does).
/// </summary>
public sealed record DebugTarget(string Runtime, byte[]? Token, IReadOnlyList<string> SymbolFolders, bool ProgramOutput = false)
{
    public const string Mono = "mono", NanoClr = "nanoclr";
}

/// <summary>
/// What the adapter needs from a debugger backend (task 0013): Mono's soft debugger through debugger-libs, nanoCLR's
/// wire protocol (task 0014), or a fake in tests. Ids in results are the backend's small counters, never the runtime's
/// own; breakpoint ids are replaced by the session's.
/// </summary>
public interface IDebugger : IDisposable
{
    #region Events
    /// <summary>
    /// A file's breakpoints have changed (bound once the program has loaded): the path, the lines list given to the
    /// <see cref="SetBreakpoints"/> they are for (the same object, so a listener can tell a stale change), and the whole
    /// list of results in the same order.
    /// </summary>
    event Action<string, IReadOnlyList<(int Line, string? Condition)>, IReadOnlyList<DebugBreakpoint>>? BreakpointsChanged;

    /// <summary>
    /// The program has connected and is suspended before it runs; the handler returns when it may run (the session holds
    /// it here until the client's configurationDone). Raised once, on a background thread.
    /// </summary>
    event Action? Ready;

    /// <summary>All threads stopped: thread id and DAP reason ("breakpoint", "step", "exception", "pause").</summary>
    event Action<int, string>? Stopped;

    /// <summary>A thread started (true) or exited (false).</summary>
    event Action<int, bool>? ThreadChanged;

    /// <summary>The debugger's own messages for the user (category "console").</summary>
    event Action<string>? Message;

    /// <summary>
    /// The connection to the program ended: it exited, the debugger detached, or <see cref="Connect"/> gave up (its
    /// failures arrive here, not as exceptions).
    /// </summary>
    event Action? Exited;

    /// <summary>The program loaded an assembly (raised on the debugger's event thread).</summary>
    event Action? AssemblyLoaded;
    #endregion

    #region Properties
    /// <summary>
    /// The name of the assembly the program started from (to check the debugger reached the launched app); null until the
    /// runtime has opened it, which is after <see cref="Ready"/> for a program that hasn't started yet.
    /// </summary>
    string? EntryAssemblyName { get; }
    #endregion

    #region Methods
    /// <summary>
    /// Starts connecting to an agent at <paramref name="address"/>:<paramref name="port"/>, retrying while it doesn't listen
    /// yet. <paramref name="justMyCode"/>: steps stay in the app's own assemblies, and an exception is skipped when none of
    /// the app's frames is on the thread (breakpoints aren't filtered).
    /// </summary>
    void Connect(IPAddress address, int port, TimeSpan retryFor, bool justMyCode);

    IReadOnlyList<DebugBreakpoint> SetBreakpoints(string path, IReadOnlyList<(int Line, string? Condition)> lines);

    /// <summary>Stop on every exception thrown (unhandled ones always stop).</summary>
    void BreakOnAllExceptions(bool on);

    IReadOnlyList<DebugThread> Threads();

    IReadOnlyList<DebugFrame> StackTrace(int threadId, int start, int levels, out int total);

    IReadOnlyList<(string Name, int Reference)> Scopes(int frameId);

    IReadOnlyList<DebugValue> Variables(int reference, TimeSpan timeout);

    /// <summary>Evaluates in a frame; <paramref name="noSideEffects"/> (hovers) allows no method calls in the program.</summary>
    DebugValue Evaluate(string expression, int frameId, bool noSideEffects, TimeSpan timeout);

    DebugException? ExceptionInfo(int threadId);

    void Continue();

    void Next(int threadId);

    void StepIn(int threadId);

    void StepOut(int threadId);

    void Pause();

    /// <summary>Lets the program run on without the debugger (also before <see cref="Ready"/> has returned).</summary>
    void Detach();

    /// <summary>Ends the program (the runtime's own exit, code 0) and waits for the request to be sent: for an attach, where there is no qclr-run to stop it.</summary>
    void Terminate();
    #endregion
}
