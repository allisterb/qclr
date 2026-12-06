namespace QClr.Debug;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using Mono.Debugging.Client;
using Mono.Debugging.Soft;

/// <summary>
/// <see cref="IDebugger"/> over debugger-libs' Mono.Debugging.Soft (ext/debugger-libs, task 0013), talking to Mono's
/// soft-debugger agent on QNX through qclr-run's SSH forward. Ids handed out are small counters: threads keep theirs
/// for the session; frames and values are reset whenever the program resumes.
/// </summary>
public sealed class SoftDebugger : IDebugger
{
    #region Constructors
    public SoftDebugger(Action<string> log)
    {
        this.log = log;
        session.LogWriter = (_, text) => log("debugger-libs: " + text.TrimEnd());
        session.OutputWriter = (_, text) => log("program (agent): " + text.TrimEnd());
        session.ExceptionHandler = e =>
        {
            log("debugger-libs exception: " + e);
            Message?.Invoke($"debugger: {e.Message}");
            return true;
        };
        // raised before Mono.Debugging adds the stored breakpoints and resumes the program: the hold for configurationDone
        session.TargetReady += (_, _) => Ready?.Invoke();
        session.TargetHitBreakpoint += (_, e) => OnStopped(e, "breakpoint");
        // a pause also arrives as TargetStopped (SoftDebuggerSession.OnStop), never as TargetInterrupted
        session.TargetStopped += (_, e) => OnStopped(e, Interlocked.Exchange(ref pausing, 0) != 0 ? "pause" : "step");
        session.TargetInterrupted += (_, e) => OnStopped(e, "pause");
        session.TargetExceptionThrown += (_, e) => OnStopped(e, "exception");
        session.TargetUnhandledException += (_, e) => OnStopped(e, "exception");
        session.TargetThreadStarted += (_, e) => { if (e.Thread is { } t) ThreadChanged?.Invoke(ThreadId(t), true); };
        session.TargetThreadStopped += (_, e) => { if (e.Thread is { } t) ThreadChanged?.Invoke(ThreadId(t), false); };
        session.TargetExited += (_, _) => Exited?.Invoke();
        session.AssemblyLoaded += (_, e) =>
        {
            if (justMyCode && !string.IsNullOrEmpty(e.Location)) MarkUserCode(e.Location);
            AssemblyLoaded?.Invoke();
        };
    }
    #endregion

    #region Events
    public event Action? Ready;

    public event Action<int, string>? Stopped;

    public event Action<int, bool>? ThreadChanged;

    public event Action<string>? Message;

    public event Action? Exited;

    public event Action? AssemblyLoaded;

    // Mono.Debugging binds breakpoints as types load, and they are reported verified from the start
    public event Action<string, IReadOnlyList<(int Line, string? Condition)>, IReadOnlyList<DebugBreakpoint>>? BreakpointsChanged { add { } remove { } }
    #endregion

    #region Properties
    public string? EntryAssemblyName
    {
        get
        {
            try { return session.VirtualMachine?.RootDomain?.GetEntryAssembly()?.GetName()?.Name; }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                log("entry assembly: " + e.Message);
                return null;
            }
        }
    }
    #endregion

    #region Methods
    public void Connect(IPAddress address, int port, TimeSpan retryFor, bool justMyCode)
    {
        var args = new SoftDebuggerConnectArgs("", address, port)
        {
            // the agent listens a moment after qclr-run's ready line (task 0013, "The ready line")
            MaxConnectionAttempts = Math.Max(1, (int)(retryFor.TotalMilliseconds / RetryInterval)),
            TimeBetweenConnectionAttempts = RetryInterval
        };
        // Just My Code: steps stay in the app's assemblies (MarkUserCode names them as they load). Without
        // it a step over a throw in Main stops in the exception's constructor, a frame with no source: Mono turns a step
        // over with nowhere to land in the method or a caller into a step into.
        this.justMyCode = justMyCode;
        session.SetJustMyCode(justMyCode).GetAwaiter().GetResult();  // completes at once when turned on
        session.Run(new SoftDebuggerStartInfo(args) { UserAssemblyNames = justMyCode ? [] : null },
                    new DebuggerSessionOptions { EvaluationOptions = Options(DefaultTimeout, false), ProjectAssembliesOnly = justMyCode });
    }

    public IReadOnlyList<DebugBreakpoint> SetBreakpoints(string path, IReadOnlyList<(int Line, string? Condition)> lines)
    {
        lock (gate)
        {
            if (breakpoints.Remove(path, out var old))
                foreach (var bp in old) session.Breakpoints.Remove(bp);
            var added = lines.Select(l =>
            {
                var bp = session.Breakpoints.Add(path, l.Line);
                if (!string.IsNullOrWhiteSpace(l.Condition)) bp.ConditionExpression = l.Condition;
                return bp;
            }).ToList();
            breakpoints[path] = added;
            // bound or not, Mono.Debugging binds them as types load; reported verified, as clients then keep them
            return [.. added.Select(bp => new DebugBreakpoint(++breakpointIds, true, bp.Line, null))];
        }
    }

    public void BreakOnAllExceptions(bool on)
    {
        lock (gate)
        {
            if (on && catchpoint is null) catchpoint = session.Breakpoints.AddCatchpoint("System.Exception", true);
            else if (!on && catchpoint is not null)
            {
                session.Breakpoints.Remove(catchpoint);
                catchpoint = null;
            }
        }
    }

    public IReadOnlyList<DebugThread> Threads()
    {
        var threads = session.IsConnected ? session.GetProcesses().FirstOrDefault()?.GetThreads() ?? [] : [];
        return [.. threads.Select(t => new DebugThread(ThreadId(t), string.IsNullOrEmpty(t.Name) ? $"Thread {t.Id}" : t.Name))];
    }

    public IReadOnlyList<DebugFrame> StackTrace(int threadId, int start, int levels, out int total)
    {
        var backtrace = Thread(threadId).Backtrace;
        total = backtrace?.FrameCount ?? 0;
        var end = levels > 0 ? Math.Min(total, start + levels) : total;
        var result = new List<DebugFrame>();
        lock (gate)
            for (var i = Math.Max(0, start); i < end; i++)
            {
                var f = backtrace!.GetFrame(i);
                frames.Add((f, threadId, i));
                var location = f.SourceLocation;
                result.Add(new(frames.Count, string.IsNullOrEmpty(location.MethodName) ? "[external code]" : location.MethodName,
                               string.IsNullOrEmpty(location.FileName) ? null : location.FileName, location.Line, Math.Max(1, location.Column)));
            }
        return result;
    }

    public IReadOnlyList<(string Name, int Reference)> Scopes(int frameId)
    {
        var (frame, threadId, index) = Frame(frameId);
        var options = Options(DefaultTimeout, false);
        var locals = new List<ObjectValue>();
        if (frame.GetThisReference(options) is { } self) locals.Add(self);
        locals.AddRange(frame.GetParameters(options));
        locals.AddRange(frame.GetLocalVariables(options));
        var scopes = new List<(string, int)> { ("Locals", Store(new Scope(locals))) };
        bool onException;
        lock (gate) onException = index == 0 && stoppedOnException.Contains(threadId);
        // outside the lock: GetException may evaluate, and the event thread's OnStopped needs the lock
        if (onException && frame.GetException(options)?.Instance is { } exception) scopes.Add(("Exception", Store(new Scope([exception]))));
        return scopes;
    }

    public IReadOnlyList<DebugValue> Variables(int reference, TimeSpan timeout)
    {
        object? container;
        lock (gate) container = reference > 0 && reference <= values.Count ? values[reference - 1] : null;
        // a hover's children are expanded under the hover's rules; one deadline for the whole request
        var deadline = DateTime.UtcNow + timeout;
        var (children, parent, noSideEffects) = container switch
        {
            Scope s => (s.Values, (string?)null, false),
            Child c => (c.Value.GetAllChildren(Options(timeout, c.NoSideEffects)), c.EvaluateName, c.NoSideEffects),
            _ => throw new ArgumentException($"no variables with reference {reference} (the program has resumed since)")
        };
        return [.. children.Select(v =>
        {
            Wait(v, deadline - DateTime.UtcNow);
            var name = string.IsNullOrEmpty(v.Name) ? "?" : v.Name;
            var evaluateName = parent is null ? name : v.ChildSelector is { Length: > 0 } selector ? parent + selector : null;
            return new DebugValue(name, v.DisplayValue ?? "", v.TypeName,
                                  v.HasChildren ? Store(new Child(v, evaluateName, noSideEffects)) : 0, evaluateName);
        })];
    }

    public DebugValue Evaluate(string expression, int frameId, bool noSideEffects, TimeSpan timeout)
    {
        var frame = frameId > 0 ? Frame(frameId).Frame : current?.Backtrace?.GetFrame(0)
                    ?? throw new InvalidOperationException("the program isn't stopped");
        var v = frame.GetExpressionValue(expression, Options(timeout, noSideEffects));
        Wait(v, timeout);
        // errors come back as values with a message (e.g. "The name 'x' does not exist"): shown, not a failed request,
        // since VS ends the session on most failed responses
        return v.IsError || v.IsUnknown || v.IsNotSupported || v.IsImplicitNotSupported
            ? new(expression, v.DisplayValue ?? "(not available)", null, 0, null)
            : new(expression, v.DisplayValue ?? "", v.TypeName, v.HasChildren ? Store(new Child(v, expression, noSideEffects)) : 0, expression);
    }

    public DebugException? ExceptionInfo(int threadId)
    {
        var frame = Thread(threadId).Backtrace?.GetFrame(0);
        var e = frame?.GetException(Options(DefaultTimeout, false));
        if (e is null) return null;
        var deadline = DateTime.UtcNow + DefaultTimeout;
        while ((e.IsEvaluating || e.StackIsEvaluating) && DateTime.UtcNow < deadline) System.Threading.Thread.Sleep(20);
        return new("CLR/" + e.Type, e.Message ?? e.Type, e.Type, e.StackTrace is { } st ? string.Join("\n", st.Select(f => f.DisplayText)) : null);
    }

    public void Continue()
    {
        Reset();
        session.Continue();
    }

    public void Next(int threadId) => Step(threadId, session.NextLine);

    public void StepIn(int threadId) => Step(threadId, session.StepLine);

    public void StepOut(int threadId) => Step(threadId, session.Finish);

    public void Pause()
    {
        pausing = 1;
        session.Stop();
    }

    public void Detach()
    {
        detached = true;
        try
        {
            // IsConnected only turns true once the TargetReady handler returns: before that, detach the VM itself
            if (session.IsConnected) session.Detach();
            else session.VirtualMachine?.Detach();
        }
        catch (Exception e) when (e is not OutOfMemoryException) { log("detach: " + e.Message); }
    }

    public void Terminate()
    {
        detached = true;
        try { session.VirtualMachine?.Exit(0); }
        catch (Exception e) when (e is not OutOfMemoryException) { log("terminate: " + e.Message); }
    }

    /// <summary>Disposes the session; after <see cref="Detach"/> or <see cref="Terminate"/> it is left alone, since a dispose sends the program an exit.</summary>
    public void Dispose()
    {
        if (!detached) session.Dispose();
    }

    private void Step(int threadId, Action step)
    {
        session.ActiveThread = Thread(threadId);
        Reset();
        step();
    }

    // Raised before debugger-libs files the assembly, which then puts it in the step filter; debugger-libs matches full
    // names, which only the VM has. The runtime's folder is asked of the VM: CoreLib's own load event isn't sent to a
    // deferred (suspend=n) attach, and CoreLib isn't in the domain's assembly list.
    private void MarkUserCode(string location)
    {
        try
        {
            if (runtimeFolder is null && session.VirtualMachine?.RootDomain?.Corlib?.Location is { Length: > 0 } corlib)
            {
                runtimeFolder = Folder(corlib);
                log("runtime folder: " + runtimeFolder);
            }
            if (runtimeFolder is null)
            {
                // nothing is marked: steps stay in single-stepping and the "all" filter never stops
                log("user code: runtime folder unknown, skipping " + location);
                return;
            }
            if (!IsAppLocation(location, runtimeFolder)) return;
            var asm = session.VirtualMachine?.RootDomain?.GetAssemblies()?.FirstOrDefault(a => a.Location == location);
            if (asm?.GetName()?.FullName is { } name)
            {
                session.AddUserAssembly(name);
                log("user code: " + name);
            }
            else log("user code: not found by location " + location);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { log($"user code: {location}: {e.Message}"); }
    }

    /// <summary>
    /// Just My Code's rule: an assembly outside the runtime's folder (CoreLib's) is the app's, package assemblies deployed
    /// with it included; none is while that folder is unknown. Paths are the target's ('/').
    /// </summary>
    public static bool IsAppLocation(string location, string? runtimeFolder) =>
        runtimeFolder is not null && location.Length > 0 && !string.Equals(Folder(location), runtimeFolder, StringComparison.Ordinal);

    /// <summary>A target path's folder, without the trailing '/'; "" for a bare name or a file at the root.</summary>
    public static string Folder(string location) => location[..Math.Max(0, location.LastIndexOf('/'))];

    private void OnStopped(TargetEventArgs e, string reason)
    {
        var thread = e.Thread ?? session.ActiveThread;
        if (thread is null) return;
        int id;
        lock (gate)
        {
            frames.Clear();
            values.Clear();
            current = thread;
            id = ThreadId(thread);
            if (reason == "exception") stoppedOnException.Add(id);
            else stoppedOnException.Remove(id);
        }
        Stopped?.Invoke(id, reason);
    }

    private void Reset()
    {
        pausing = 0;  // a pause that never stopped
        lock (gate)
        {
            frames.Clear();
            values.Clear();
            stoppedOnException.Clear();
            current = null;
        }
    }

    // Small, never reused thread ids for the runtime's 64-bit ones (VS's Int32 and no-reuse rules)
    private int ThreadId(ThreadInfo thread)
    {
        lock (gate)
        {
            if (!threadIds.TryGetValue(thread.Id, out var id))
            {
                threadIds[thread.Id] = id = threadIds.Count + 1;
                threadInfos[id] = thread;
            }
            else threadInfos[id] = thread;  // the latest ThreadInfo carries the current backtrace
            return id;
        }
    }

    private ThreadInfo Thread(int threadId)
    {
        // a fresh ThreadInfo for this stop: the process's list is rebuilt while stopped
        foreach (var t in session.GetProcesses().FirstOrDefault()?.GetThreads() ?? []) ThreadId(t);
        lock (gate)
            return threadInfos.TryGetValue(threadId, out var t2) ? t2 : throw new ArgumentException($"no thread {threadId}");
    }

    private (StackFrame Frame, int ThreadId, int Index) Frame(int frameId)
    {
        lock (gate)
            return frameId > 0 && frameId <= frames.Count ? frames[frameId - 1]
                : throw new ArgumentException($"no frame {frameId} (the program has resumed since)");
    }

    private int Store(object container)
    {
        lock (gate)
        {
            values.Add(container);
            return values.Count;
        }
    }

    private static void Wait(ObjectValue v, TimeSpan timeout)
    {
        if (v.IsEvaluating) v.WaitHandle.WaitOne(timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout);
    }

    // noSideEffects (hovers): no property getters, ToString or method calls in the program
    private static EvaluationOptions Options(TimeSpan timeout, bool noSideEffects)
    {
        var o = EvaluationOptions.DefaultOptions.Clone();
        o.EvaluationTimeout = (int)timeout.TotalMilliseconds;
        o.MemberEvaluationTimeout = (int)timeout.TotalMilliseconds;
        if (noSideEffects)
        {
            o.AllowTargetInvoke = false;
            o.AllowMethodEvaluation = false;
        }
        return o;
    }
    #endregion

    #region Types
    private sealed record Scope(IReadOnlyList<ObjectValue> Values);

    private sealed record Child(ObjectValue Value, string? EvaluateName, bool NoSideEffects);
    #endregion

    #region Fields
    private const int RetryInterval = 500;

    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    private readonly SoftDebuggerSession session = new();

    private readonly Action<string> log;

    // Guards the maps and handle lists between the DAP thread and the session's event thread
    private readonly object gate = new();

    private readonly Dictionary<long, int> threadIds = [];

    private readonly Dictionary<int, ThreadInfo> threadInfos = [];

    private readonly List<(StackFrame Frame, int ThreadId, int Index)> frames = [];

    private readonly List<object> values = [];

    private readonly HashSet<int> stoppedOnException = [];

    private readonly Dictionary<string, List<Breakpoint>> breakpoints = new(StringComparer.OrdinalIgnoreCase);

    private Catchpoint? catchpoint;

    private ThreadInfo? current;

    private int breakpointIds;

    // Set by Pause: the next TargetStopped is reported as "pause"
    private int pausing;

    private volatile bool detached;

    private bool justMyCode;

    // CoreLib's folder, asked of the VM at the first assembly load (MarkUserCode, on the event thread)
    private string? runtimeFolder;
    #endregion
}
