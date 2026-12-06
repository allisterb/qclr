namespace QClr.Debug.NanoClr;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// <see cref="IDebugger"/> over nanoCLR's wire protocol (task 0014), through qclr-run's SSH forward to a runner that
/// listens on the target's loopback behind a token. The target's hits are taken from its <c>BreakpointHit</c> events (on
/// a worker thread of this class, since the wire client's reader can't send); steps are line steps built from the
/// device's IL-range steps with Visual Studio's flag sets; values are read through the wire's handles, which last until
/// the program resumes. Every operation runs under one lock, so the target sees one request at a time from here.
/// </summary>
public sealed partial class NanoDebugger : IDebugger
{
    #region Constructors
    /// <param name="token">The runner's <c>--debug-token-file</c> content.</param>
    /// <param name="symbolFolders">Folders of the app's and libraries' <c>.pdbx</c>/<c>.pdb</c>/<c>.dll</c> (<see cref="NanoSymbols.Load"/>).</param>
    /// <param name="connect">Opens the wire connection (tests pass a fake target's client).</param>
    /// <param name="programOutput">Relay the program's text (<c>Monitor_Message</c>) as <see cref="IDebugger.Message"/> lines: for an attach, where no qclr-run relays its stdout.</param>
    public NanoDebugger(Action<string> log, byte[] token, IReadOnlyList<string> symbolFolders, Func<IPAddress, int, WireClient>? connect = null,
                        bool programOutput = false)
    {
        this.log = log;
        this.token = token;
        this.symbolFolders = symbolFolders;
        this.programOutput = programOutput;
        this.connect = connect ?? ((address, port) => WireClient.Connect(address, port, text => log("nanoclr " + text)));
        worker = new Thread(Work) { IsBackground = true, Name = "nanoclr-events" };
        worker.Start();
    }
    #endregion

    #region Events
    public event Action? Ready;

    public event Action<int, string>? Stopped;

    public event Action<int, bool>? ThreadChanged;

    public event Action<string>? Message;

    public event Action? Exited;

    public event Action<string, IReadOnlyList<(int Line, string? Condition)>, IReadOnlyList<DebugBreakpoint>>? BreakpointsChanged;

    // nanoCLR loads every assembly at start (before Ready)
    public event Action? AssemblyLoaded { add { } remove { } }
    #endregion

    #region Properties
    /// <summary>The assembly whose <c>.dll</c> has an entry point, once it is known to be loaded; null without symbols for it.</summary>
    public string? EntryAssemblyName { get; private set; }

    // Just My Code in effect: asked for, and some user code marked (a JMC step out with none would never stop)
    private bool Jmc => justMyCode && userAssemblies.Count > 0;
    #endregion

    #region Methods
    /// <summary>
    /// Connects, authenticates and turns on source-level debugging; a program held at its start (<c>--wait-for-debugger</c>)
    /// runs to its assemblies' load, one already running is paused. Raises <see cref="IDebugger.Ready"/> there and lets the
    /// program run once it returns. Failures before Ready are thrown (the session reports them); later ones end the
    /// session as <see cref="IDebugger.Exited"/>.
    /// </summary>
    public void Connect(IPAddress address, int port, TimeSpan retryFor, bool justMyCode)
    {
        this.justMyCode = justMyCode;
        var c = Open(address, port, retryFor);
        c.BreakpointHit += hit => Post(() => OnHit(hit));
        c.TargetRequest += (header, _) => OnTargetRequest(c, header);
        c.Message += OnProgramText;
        c.Closed += () => Post(OnClosed);
        lock (gate)
        {
            if (ended)
            {
                c.Dispose();
                return;
            }
            client = c;
        }
        if (c.IsClosed) throw new IOException("the debugger connection ended");
        switch (c.Authenticate(token))
        {
            case Wire.AuthOk: break;
            case null: throw new IOException("the program didn't answer the debugger's authentication");
            default: throw new InvalidOperationException("the program refused the debugger's token: a wrong token file, a runner started " +
                                                         "without --debug-token-file, or another program on the debugger port");
        }
        symbols = NanoSymbols.Load(symbolFolders, w => Message?.Invoke(w));
        if (!symbols.Assemblies.Any()) Message?.Invoke("no nanoCLR symbols (.pdbx) found: frames will have names but no source");
        var conditions = c.ChangeConditions(Wire.ConditionSourceLevelDebugging, 0) ?? throw new IOException("the program refused source-level debugging");
        if ((conditions & ConditionProgramExited) != 0) throw new InvalidOperationException("the program has already ended");
        if ((conditions & ConditionProgramRunning) == 0)
        {
            // held before its assemblies load (--wait-for-debugger): breakpoints need their indexes, so run to the load
            loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate) Install(AssembliesLoadedOnly);
            if (!c.Resume()) throw new IOException("the program refused to run to its assemblies' load");
            // WaitAny: Wait would throw the closed connection's exception as an AggregateException
            if (Task.WaitAny([loaded.Task], LoadWait) < 0) throw new TimeoutException($"the program didn't load its assemblies in {LoadWait.TotalSeconds:0} s");
            if (loaded.Task.IsFaulted) throw new IOException("the debugger connection ended before the program loaded");
        }
        else if (!c.Pause()) throw new IOException("the program refused to pause");

        var raise = new List<Action>();
        lock (gate)
        {
            stopped = true;
            Loaded(c, raise);
            ready = true;
        }
        raise.ForEach(r => r());
        Ready?.Invoke();
        raise.Clear();
        lock (gate)
        {
            if (ended || c.IsClosed) return;
            ReportThreads(c, raise);
            Install();
            // a pause during the hold was reported: it stays paused
            if (!reported) ResumeCore();
        }
        raise.ForEach(r => r());
    }

    public IReadOnlyList<DebugBreakpoint> SetBreakpoints(string path, IReadOnlyList<(int Line, string? Condition)> lines)
    {
        var raise = new List<Action>();
        IReadOnlyList<DebugBreakpoint> results;
        lock (gate)
        {
            var file = new FileBreakpoints(lines);
            files[path] = file;
            if (!ready)
            {
                // bound once the assemblies are known (BreakpointsChanged at Ready); until then, as asked
                file.Results = [.. lines.Select(l => new DebugBreakpoint(++breakpointIds, true, l.Line, null))];
                return file.Results;
            }
            Bind(path, file);
            // breakpoints elsewhere refused for want of room may fit now
            foreach (var (other, f) in files.Where(f => f.Value != file && f.Value.Results.Any(r => r.Message == CapacityMessage)).ToList())
                Rebind(other, f, raise);
            if (client is { IsClosed: false }) Install();
            results = file.Results;
        }
        raise.ForEach(r => r());
        return results;
    }

    /// <summary>Uncaught exceptions always stop; with <paramref name="on"/>, every first-chance throw too (with Just My Code, only on threads with the app's frames).</summary>
    public void BreakOnAllExceptions(bool on)
    {
        lock (gate) allExceptions = on;
    }

    public IReadOnlyList<DebugThread> Threads()
    {
        lock (gate)
            // a thread reported as exited stays so (ReportThreads)
            return client is { IsClosed: false } c && ready
                ? [.. c.Threads().Where(p => !exited.Contains(p)).Select(p => new DebugThread(ThreadId(p), $"Thread {p}"))] : [];
    }

    public IReadOnlyList<DebugFrame> StackTrace(int threadId, int start, int levels, out int total)
    {
        lock (gate)
        {
            var c = StoppedClient();
            var pid = Pid(threadId);
            var stack = c.ThreadStack(pid) ?? [];
            total = stack.Count;
            var end = levels > 0 ? Math.Min(total, start + levels) : total;
            var result = new List<DebugFrame>();
            for (var i = Math.Max(0, start); i < end; i++)
            {
                // the wire lists frames outermost first; DAP wants the innermost first
                var depth = total - 1 - i;
                var (md, ip) = stack[depth];
                frames[++frameIds] = new(pid, (uint)depth, md, ip, i == 0);
                var location = symbols.Location(AssemblyName(md), Wire.RowOf(md), ip);
                result.Add(new(frameIds, MethodName(c, md), location?.Path, location?.Line ?? 0, Math.Max(1, location?.Column ?? 1)));
            }
            return result;
        }
    }

    public IReadOnlyList<(string Name, int Reference)> Scopes(int frameId)
    {
        lock (gate)
        {
            StoppedClient();
            var frame = Frame(frameId);
            var scopes = new List<(string, int)> { ("Locals", Store(new FrameScope(frame))) };
            if (frame.Innermost && exceptionPid == frame.Pid) scopes.Add(("Exception", Store(new ExceptionScope(frame.Pid))));
            return scopes;
        }
    }

    public IReadOnlyList<DebugValue> Variables(int reference, TimeSpan timeout)
    {
        lock (gate)
        {
            var c = StoppedClient();
            var container = values.TryGetValue(reference, out var v) ? v
                : throw new ArgumentException($"no variables with reference {reference} (the program has resumed since)");
            return container switch
            {
                FrameScope f => [.. FrameVariables(c, f.Frame).Select(v => Describe(c, v.Name, v.Values, v.Name))],
                ExceptionScope e => [Describe(c, "$exception", c.ThreadException(e.Pid), null)],
                Children ch => Members(c, ch.Value, ch.EvaluateName),
                _ => []
            };
        }
    }

    /// <summary>
    /// Names only (task 0014, decision 3): a local, an argument, <c>this</c>, then fields (<c>.name</c>, an auto-property by
    /// its name) and array elements (<c>[2]</c>); <c>Length</c> of a string or an array. Anything else is refused.
    /// </summary>
    public DebugValue Evaluate(string expression, int frameId, bool noSideEffects, TimeSpan timeout)
    {
        if (PathPattern().Match(expression) is not { Success: true } m)
            throw new InvalidOperationException("only names, fields and array elements can be evaluated on nanoCLR");
        lock (gate)
        {
            var c = StoppedClient();
            var frame = frameId > 0 ? Frame(frameId) : TopFrame(c);
            var root = m.Groups[1].Value;
            var current = FrameVariables(c, frame).FirstOrDefault(v => v.Name == root).Values
                          ?? throw new InvalidOperationException($"the name '{root}' does not exist in this frame");
            foreach (Match step in StepPattern().Matches(m.Groups[2].Value))
            {
                var value = current.Count > 0 ? current[^1] : null;
                if (value is null || IsNull(current)) throw new InvalidOperationException($"'{expression}': a null reference on the way");
                if (step.Groups[1].Success)
                {
                    var name = step.Groups[1].Value;
                    if (name == "Length" && value.DataType == WireValue.String)
                        return Number(expression, (c.StringText(value) ?? "").Length);
                    if (name == "Length" && value.DataType == WireValue.SzArray)
                        return Number(expression, (int)value.ArrayLength);
                    var field = InstanceFields(c, value.Td).FirstOrDefault(f => f.Name == name);
                    current = field.Name is null
                        ? throw new InvalidOperationException($"'{name}' isn't a field of {TypeName(c, value.Td) ?? "this value"} (properties and methods need function evaluation, which nanoCLR debugging doesn't do)")
                        : c.Field(value.Reference, 0, field.Fd);
                }
                else
                {
                    var index = uint.Parse(step.Groups[2].Value, CultureInfo.InvariantCulture);
                    if (value.DataType != WireValue.SzArray) throw new InvalidOperationException($"'{expression}': not an array");
                    if (index >= value.ArrayLength) throw new InvalidOperationException($"'{expression}': index {index} is outside the array (length {value.ArrayLength})");
                    current = c.Element(value.Reference, index);
                }
            }
            return Describe(c, expression, current, expression);
        }
    }

    public DebugException? ExceptionInfo(int threadId)
    {
        lock (gate)
        {
            var c = StoppedClient();
            var pid = Pid(threadId);
            if (exceptionPid != pid || c.ThreadException(pid) is not { Count: > 0 } e || IsNull(e)) return null;
            var exception = e[^1];
            var type = TypeName(c, exception.Td) ?? "System.Exception";
            var message = InstanceFields(c, exception.Td).FirstOrDefault(f => f.Name == "_message") is { Name: not null } field &&
                          c.Field(exception.Reference, 0, field.Fd) is { Count: > 0 } m && m[^1].DataType == WireValue.String
                ? c.StringText(m[^1]) ?? Wire.CString(m[^1].Builtin) : null;
            var stack = c.ThreadStack(pid) ?? [];
            var trace = string.Join("\n", stack.Reverse().Select(f =>
                symbols.Location(AssemblyName(f.Md), Wire.RowOf(f.Md), f.IP) is { } at
                    ? $"   at {MethodName(c, f.Md)}() in {at.Path}:line {at.Line}" : $"   at {MethodName(c, f.Md)}()"));
            return new("CLR/" + type, message ?? type, type, trace);
        }
    }

    public void Continue()
    {
        lock (gate)
        {
            StoppedClient();
            step = null;
            stepping = null;
            Install();
            ResumeCore();
        }
    }

    public void Next(int threadId) => Step(threadId, StepKind.Over);

    public void StepIn(int threadId) => Step(threadId, StepKind.In);

    public void StepOut(int threadId) => Step(threadId, StepKind.Out);

    /// <summary>
    /// Stops the program; the target sends no hit for it, so the stop is raised here, on the first thread. Hits already
    /// queued are reported as what they are. Also reports a stop the program is in but that wasn't reported (a failure
    /// while handling it).
    /// </summary>
    public void Pause() => Post(() =>
    {
        var raise = new List<Action>();
        lock (gate)
        {
            if (!ready || restarting || ended || client is not { IsClosed: false } c || stopped && reported) return;
            try
            {
                if (!stopped)
                {
                    if (!c.Pause()) return;
                    stopped = true;
                }
                // a hit already on its way (its event follows and finds the queue empty)
                HandleHits(c, c.DrainHits(), raise, pausing: true);
            }
            catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException) { Recover(e, raise); }
        }
        raise.ForEach(r => r());
    });

    /// <summary>Clears the breakpoints and lets the program run without the debugger (as the target does on a disconnect).</summary>
    public void Detach()
    {
        WireClient? c;
        lock (gate)
        {
            ended = true;
            c = client;
        }
        if (c is null) return;
        try
        {
            c.SetBreakpoints([]);
            c.ChangeConditions(0, Wire.ConditionStopped | Wire.ConditionSourceLevelDebugging);
        }
        catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException) { log("detach: " + e.Message); }
        c.Dispose();
    }

    /// <summary>Ends the runner (a plain <c>Monitor_Reboot</c> on posix) and closes the connection.</summary>
    public void Terminate()
    {
        WireClient? c;
        lock (gate)
        {
            ended = true;
            c = client;
        }
        if (c is null) return;
        try { c.Reboot(); }
        catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException) { log("terminate: " + e.Message); }
        c.Dispose();
    }

    public void Dispose()
    {
        WireClient? c;
        lock (gate)
        {
            ended = true;
            c = client;
        }
        c?.Dispose();
        work.CompleteAdding();
    }

    // A client whose target answers a Ping: the forward accepts before the runner's end is open
    private WireClient Open(IPAddress address, int port, TimeSpan retryFor)
    {
        var deadline = DateTime.UtcNow + retryFor;
        while (true)
        {
            WireClient? c = null;
            try
            {
                c = connect(address, port);
                // with the stop flag: a Ping without it would start a program held for the debugger
                if (c.Request(Wire.Ping, Wire.Words(Wire.PingSourceHost, Wire.PingStop), PingWait).Ack) return c;
            }
            catch (Exception e) when (e is SocketException or IOException or TimeoutException) { log($"connect {address}:{port}: {e.Message}"); }
            c?.Dispose();
            if (DateTime.UtcNow >= deadline) throw new IOException($"no nanoCLR debugger answered at {address}:{port}");
            Thread.Sleep(RetryInterval);
        }
    }

    private void Step(int threadId, StepKind kind)
    {
        lock (gate)
        {
            var c = StoppedClient();
            var pid = Pid(threadId);
            if (c.ThreadStack(pid) is not { Count: > 0 } stack)
            {
                // a thread with no frames left: nothing to step
                step = null;
                Install();
                ResumeCore();
                return;
            }
            var depth = (uint)(stack.Count - 1);
            var (md, ip) = stack[^1];
            stepping = new(kind, pid, depth, md, symbols.Location(AssemblyName(md), Wire.RowOf(md), ip)?.Line ?? -1);
            Arm(kind, pid, depth, md, ip);
            Install();
            ResumeCore();
        }
    }

    // The device step for a line step from (pid, depth) at md+ip: VS's flag sets (task 0014, "Stepping"); a frame without
    // lines steps out
    private void Arm(StepKind kind, uint pid, uint depth, uint md, uint ip)
    {
        var asm = AssemblyName(md);
        var range = kind == StepKind.Out ? null : symbols.LineRange(asm, Wire.RowOf(md), ip);
        if (range is null) kind = StepKind.Out;
        var flags = (ushort)((kind switch
        {
            StepKind.In => BreakpointDef.FlagStepIn | BreakpointDef.FlagStepOver,
            StepKind.Over => BreakpointDef.FlagStepOver,
            _ => 0
        }) | BreakpointDef.FlagStepOut | BreakpointDef.FlagExceptionCaught | BreakpointDef.FlagThreadTerminated);
        // a JMC step over or in never stops in a method that isn't the user's (Execution.cpp's STEP_OVER check); a JMC
        // step out stops at the first user caller
        if (Jmc && (kind == StepKind.Out || userAssemblies.Contains(asm))) flags |= BreakpointDef.FlagStepJmc;
        step = new(StepId, flags, (int)pid, depth, range?.Start ?? 0, range?.End ?? 0, md, ip, 0, 0);
    }

    // On the worker: the target has stopped at one or more queued hits. An empty queue means a pause took them already.
    private void OnHit(BreakpointDef first)
    {
        var raise = new List<Action>();
        lock (gate)
        {
            if (ended || client is not { IsClosed: false } c) return;
            try
            {
                var hits = c.DrainHits();
                var assembliesLoaded = hits.Any(h => (h.Flags & BreakpointDef.FlagAssembliesLoaded) != 0);
                if (hits.Count == 0) log($"hit flags 0x{first.Flags:X} pid {first.Pid}: already taken");
                else if (!ready && assembliesLoaded) loaded?.TrySetResult();
                else if (restarting && assembliesLoaded) Restarted(c, raise);
                else if (!ready || restarting) c.Resume();
                else
                {
                    stopped = true;
                    HandleHits(c, hits, raise, pausing: false);
                }
            }
            catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException) { Recover(e, raise); }
        }
        raise.ForEach(r => r());
    }

    // The program is stopped at these hits (or a pause, with none): reports the stop they make, steps on, or resumes
    private void HandleHits(WireClient c, IReadOnlyList<BreakpointDef> hits, List<Action> raise, bool pausing)
    {
        if (hits.Count > 0)
            log("hits: " + string.Join(", ", hits.Select(h => $"flags 0x{h.Flags:X} pid {h.Pid} depth 0x{h.Depth:X} md 0x{h.Md:X} ip {h.IP} deh 0x{h.DepthExceptionHandler:X}")));
        if (hits.FirstOrDefault(h => (h.Flags & BreakpointDef.FlagHard) != 0) is { Flags: not 0 } hard)
            Stop(c, (uint)hard.Pid, "breakpoint", raise);
        else if (hits.FirstOrDefault(h => (h.Flags & BreakpointDef.FlagExceptionThrown) != 0 && StopsOn(c, h)) is { Flags: not 0 } thrown)
            Stop(c, (uint)thrown.Pid, "exception", raise);
        else if (pausing)
        {
            // DAP needs a thread for the stop; with none, the program runs on
            if (c.Threads().Where(p => !exited.Contains(p)).ToList() is [var first, ..]) Stop(c, first, "pause", raise);
            else
            {
                step = null;
                stepping = null;
                Install();
                ResumeCore();
            }
        }
        else if (stepping is { } s && hits.FirstOrDefault(h => h.Pid == (int)s.Pid && (h.Flags & StepFlags) != 0) is { Flags: not 0 } landed)
            StepLanded(c, s, landed, raise);
        else ResumeCore();
    }

    // A failure while the program was stopped and nothing was reported (a wire timeout): it is let run, as the client
    // believes, and the user told; if even that fails, a pause can still report the stop
    private void Recover(Exception e, List<Action> raise)
    {
        log("handling a stop: " + e);
        raise.Add(() => Message?.Invoke($"debugger: {e.Message}"));
        if (!stopped || reported) return;
        try
        {
            step = null;
            stepping = null;
            // the target sends a hit event only when its queue was empty: hits left in it would stop the program silently
            if (!restarting) client?.DrainHits();
            // a restarted CLR starts without source-level debugging (the request may be what failed)
            else client?.ChangeConditions(Wire.ConditionSourceLevelDebugging, 0);
            Install(restarting ? AssembliesLoadedOnly : null);
            ResumeCore();
        }
        catch (Exception again) when (again is IOException or TimeoutException or InvalidOperationException)
        {
            log("resuming: " + again.Message);
            raise.Add(() => Message?.Invoke($"debugger: the program couldn't be let run on: {again.Message}"));
        }
    }

    // An exception hit that stops: an uncaught one always; a first-chance one with the "all" filter (and, with Just My
    // Code, a frame of the app's on the thread). The handler-found hit never does (it would make two stops of a throw).
    private bool StopsOn(WireClient c, BreakpointDef hit) =>
        hit.DepthExceptionHandler == BreakpointDef.DepthUncaught ||
        hit.DepthExceptionHandler == BreakpointDef.DepthExceptionFirstChance && allExceptions &&
        (!Jmc || (c.ThreadStack((uint)hit.Pid) ?? []).Any(f => userAssemblies.Contains(AssemblyName(f.Md))));

    // Where a device step stopped: a statement's start ends the line step; mid-line, hidden code or the same line again
    // steps on; a frame without lines steps out; the thread's end ends it
    private void StepLanded(WireClient c, StepState s, BreakpointDef hit, List<Action> raise)
    {
        if ((hit.Flags & BreakpointDef.FlagThreadTerminated) != 0 || c.ThreadStack(s.Pid) is not { Count: > 0 } stack)
        {
            step = null;
            stepping = null;
            if (threadIds.TryGetValue(s.Pid, out var gone) && known.Remove(s.Pid))
            {
                exited.Add(s.Pid);
                raise.Add(() => ThreadChanged?.Invoke(gone, false));
            }
            Install();
            ResumeCore();
            return;
        }
        var depth = (uint)(stack.Count - 1);
        var (md, ip) = stack[^1];
        var method = symbols.Method(AssemblyName(md), Wire.RowOf(md));
        // a visible point wins over a hidden one at the same offset
        var at = method?.Points.Where(p => p.NanoIL == ip).OrderBy(p => p.IsHidden).FirstOrDefault();
        var again = ++s.Steps < MaxSteps && (
            method is not { Points.Count: > 0 } ||
            s.Kind != StepKind.Out && (at is null || at.IsHidden || depth == s.Depth && md == s.Md && at.Line == s.Line));
        if (!again)
        {
            Stop(c, s.Pid, "step", raise);
            return;
        }
        // a frame without lines (no JMC to skip it) steps out; otherwise on to the next statement's start
        Arm(method is { Points.Count: > 0 } ? s.Kind : StepKind.Out, s.Pid, depth, md, ip);
        Install();
        ResumeCore();
    }

    // The program stays stopped: reported on a thread with a reason
    private void Stop(WireClient c, uint pid, string reason, List<Action> raise)
    {
        step = null;
        stepping = null;
        exceptionPid = reason == "exception" ? pid : null;
        stoppedPid = pid;
        frames.Clear();
        values.Clear();
        ReportThreads(c, raise);
        // after the requests above: a failure in them leaves the stop unreported, for Recover
        reported = true;
        var id = ThreadId(pid);
        raise.Add(() => Stopped?.Invoke(id, reason));
    }

    // Lets the stopped program run; this stop's handles lapse (the target's issued-handles rule)
    private void ResumeCore()
    {
        if (!stopped || client is not { IsClosed: false } c) return;
        frames.Clear();
        values.Clear();
        exceptionPid = null;
        stoppedPid = null;
        stopped = false;
        reported = false;
        c.Resume();
    }

    // Sends the breakpoint list when it changed: the hard breakpoints, the exception definition, the current step (the
    // target's list is replaced whole)
    private void Install(IReadOnlyList<BreakpointDef>? only = null)
    {
        // a restarted program runs to its load with only that definition; Restarted installs the rest
        if (client is not { IsClosed: false } c || only is null && restarting) return;
        var defs = only ?? [
            .. hardLocations.Select((l, i) => BreakpointDef.Hard((ushort)(i + 1), l.Md, l.IP)),
            BreakpointDef.Event(ExceptionId, BreakpointDef.FlagExceptionThrown),
            .. step is { } s ? [s] : Array.Empty<BreakpointDef>()
        ];
        if (defs.SequenceEqual(installed)) return;
        if (!c.SetBreakpoints(defs)) log("the target refused the breakpoint list");
        installed = defs;
    }

    // A file's breakpoints against the symbols: conditions aren't supported, and the target takes MaxBreakpoints in all
    private void Bind(string path, FileBreakpoints file)
    {
        var others = files.Where(f => f.Value != file).SelectMany(f => f.Value.Locations).ToHashSet();
        var mine = new List<(uint Md, uint IP)>();
        file.Results = [.. file.Lines.Select(l =>
        {
            var id = ++breakpointIds;
            if (!string.IsNullOrWhiteSpace(l.Condition)) return new DebugBreakpoint(id, false, l.Line, "conditions aren't supported on nanoCLR");
            if (symbols.Breakpoint(path, l.Line) is not { } at) return new DebugBreakpoint(id, false, l.Line, "no code at this line in the app's symbols");
            if (!assemblyIndex.TryGetValue(at.Assembly, out var asm)) return new DebugBreakpoint(id, false, l.Line, $"{at.Assembly} isn't loaded");
            var location = (Wire.Index(asm, at.MethodRow), at.NanoIL);
            if (!mine.Contains(location) && !others.Contains(location))
            {
                if (others.Count + mine.Count >= HardCapacity)
                    return new DebugBreakpoint(id, false, l.Line, CapacityMessage);
                mine.Add(location);
            }
            return new DebugBreakpoint(id, true, at.Line, null);
        })];
        file.Locations = mine;
        hardLocations = [.. files.Values.SelectMany(f => f.Locations).Distinct()];
    }

    // Binds a file again and reports it
    private void Rebind(string path, FileBreakpoints file, List<Action> raise)
    {
        Bind(path, file);
        var (lines, results) = (file.Lines, file.Results);
        raise.Add(() => BreakpointsChanged?.Invoke(path, lines, results));
    }

    // The program's assemblies have loaded (at the start, or after a restart): what depends on their indexes
    private void Loaded(WireClient c, List<Action> raise)
    {
        ReadAssemblies(c);
        EntryAssemblyName = symbols.EntryAssembly is { } entry && assemblyIndex.ContainsKey(entry) ? entry : null;
        MarkUserCode(c);
        foreach (var (path, file) in files.ToList()) Rebind(path, file, raise);
    }

    // A target Ping announces a CLR restart (a ClrOnly reboot): our Ping reply held it, so it runs to its assemblies' load
    // as at the start, without the old run's state
    private void Restart(WireClient c)
    {
        var raise = new List<Action>();
        lock (gate)
        {
            // discovery repeats its Ping until one is answered: the first Restart's resume covers the rest
            if (!ready || restarting || ended || c.IsClosed) return;
            log("the program's CLR restarted");
            raise.Add(() => Message?.Invoke("the program's runtime restarted"));
            foreach (var pid in known)
            {
                var id = ThreadId(pid);
                raise.Add(() => ThreadChanged?.Invoke(id, false));
            }
            // a new run's pids are new threads, with new ids
            foreach (var pid in known.Concat(exited)) threadIds.Remove(pid);
            known.Clear();
            exited.Clear();
            assemblyIndex.Clear();
            assemblyNames.Clear();
            deviceAssemblies.Clear();
            userAssemblies.Clear();
            fieldCache.Clear();
            typeNames.Clear();
            methodNames.Clear();
            foreach (var file in files.Values) file.Locations = [];
            hardLocations = [];
            step = null;
            stepping = null;
            restarting = true;
            // held by our Ping reply; set first, so a failure below is recovered (Recover)
            stopped = true;
            try
            {
                c.ChangeConditions(Wire.ConditionSourceLevelDebugging, 0);
                installed = [];
                Install(AssembliesLoadedOnly);
                ResumeCore();
            }
            catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException) { Recover(e, raise); }
        }
        raise.ForEach(r => r());
    }

    // The restarted program has loaded: breakpoints again, then it runs
    private void Restarted(WireClient c, List<Action> raise)
    {
        restarting = false;
        stopped = true;
        Loaded(c, raise);
        ReportThreads(c, raise);
        Install();
        ResumeCore();
    }

    private void ReadAssemblies(WireClient c)
    {
        foreach (var index in c.Assemblies())
            if (c.ResolveAssembly(index) is { } a)
            {
                assemblyIndex[a.Name] = Wire.AssemblyOf(index);
                assemblyNames[Wire.AssemblyOf(index)] = a.Name;
                deviceAssemblies[a.Name] = index;
            }
        log("assemblies: " + string.Join(", ", assemblyIndex.Select(kv => $"{kv.Key}={kv.Value}")));
    }

    // Just My Code: the assemblies with source lines (their own .pdb), mscorlib aside, marked on the target, where every
    // method starts as not the user's (Info_SetJMC's assembly kind, fixed in the fork's step 1). Not by folder: the SDK
    // copies mscorlib's .pdbx beside the app's.
    private void MarkUserCode(WireClient c)
    {
        if (!justMyCode) return;
        foreach (var name in symbols.Assemblies.Where(a => deviceAssemblies.ContainsKey(a) && symbols.HasLines(a) &&
                                                           !a.Equals("mscorlib", StringComparison.OrdinalIgnoreCase)))
        {
            if (c.SetJmc(Wire.ReflectionAssembly, deviceAssemblies[name])) userAssemblies.Add(name);
            else log("user code: the target refused " + name);
        }
        log("user code: " + string.Join(", ", userAssemblies));
    }

    // ThreadChanged from the difference between the target's threads and the ones reported; a thread reported as exited
    // (a step that ended with it) isn't reported again while the target still lists it
    private void ReportThreads(WireClient c, List<Action> raise)
    {
        var now = c.Threads().Where(p => !exited.Contains(p)).ToHashSet();
        foreach (var pid in now.Except(known).ToList())
        {
            var id = ThreadId(pid);
            raise.Add(() => ThreadChanged?.Invoke(id, true));
        }
        foreach (var pid in known.Except(now).ToList())
        {
            var id = ThreadId(pid);
            exited.Add(pid);
            raise.Add(() => ThreadChanged?.Invoke(id, false));
        }
        known.Clear();
        known.UnionWith(now);
    }

    // A frame's arguments (this first) and named locals: (name, the values Value_GetStack gave)
    private List<(string Name, IReadOnlyList<WireValue> Values)> FrameVariables(WireClient c, FrameRef f)
    {
        var result = new List<(string, IReadOnlyList<WireValue>)>();
        if (c.StackInfo(f.Pid, f.Depth) is not { } info) return result;
        var method = symbols.Method(AssemblyName(info.Md), Wire.RowOf(info.Md));
        var self = method is { IsStatic: false } ? 1 : 0;
        for (uint i = 0; i < info.Arguments; i++)
        {
            var name = method is null ? $"arg{i}" : i < self ? "this"
                : i - self < method.Parameters.Count ? method.Parameters[(int)(i - self)] : $"arg{i - self}";
            result.Add((name, c.StackValue(f.Pid, f.Depth, Wire.StackArgument, i)));
        }
        // with lines, the PDB names the user's locals and the rest are the compiler's
        var hasLines = method is { Points.Count: > 0 };
        for (uint i = 0; i < info.Locals; i++)
        {
            var name = method?.Locals.GetValueOrDefault((int)i);
            if (name is null && hasLines) continue;
            result.Add((name ?? $"local{i}", c.StackValue(f.Pid, f.Depth, Wire.StackLocal, i)));
        }
        return result;
    }

    // A value as DAP shows it: a reference comes as the slot and then the object (only the slot when it is null)
    private DebugValue Describe(WireClient c, string name, IReadOnlyList<WireValue> found, string? evaluateName)
    {
        if (found.Count == 0) return new(name, "(not available)", null, 0, evaluateName);
        var v = found[^1];
        if (IsNull(found)) return new(name, "null", TypeName(c, v.Td) is { } t ? Alias(t) : null, 0, evaluateName);
        var (text, type, children) = Format(c, v);
        return new(name, text, type, children ? Store(new Children(v, evaluateName)) : 0, evaluateName);
    }

    private (string Text, string? Type, bool Children) Format(WireClient c, WireValue v)
    {
        var b = v.Builtin;
        var type = TypeName(c, v.Td) is { } named ? Alias(named) : null;
        switch (v.DataType)
        {
            case WireValue.Boolean: return (b[0] != 0 ? "true" : "false", "bool", false);
            case WireValue.I1: return (((sbyte)b[0]).ToString(CultureInfo.InvariantCulture), type ?? "sbyte", false);
            case WireValue.U1: return (b[0].ToString(CultureInfo.InvariantCulture), type ?? "byte", false);
            case WireValue.Char:
                var ch = BitConverter.ToUInt16(b);
                return ($"{ch} '{Escape(((char)ch).ToString(), '\'')}'", "char", false);
            case WireValue.I2: return (BitConverter.ToInt16(b).ToString(CultureInfo.InvariantCulture), type ?? "short", false);
            case WireValue.U2: return (BitConverter.ToUInt16(b).ToString(CultureInfo.InvariantCulture), type ?? "ushort", false);
            case WireValue.I4: return (BitConverter.ToInt32(b).ToString(CultureInfo.InvariantCulture), type ?? "int", false);
            case WireValue.U4: return (BitConverter.ToUInt32(b).ToString(CultureInfo.InvariantCulture), type ?? "uint", false);
            case WireValue.I8 when type == "System.DateTime": return (DateTimeText(BitConverter.ToUInt64(b)), type, false);
            case WireValue.I8 when type == "System.TimeSpan": return (TimeSpan.FromTicks(BitConverter.ToInt64(b)).ToString("c", CultureInfo.InvariantCulture), type, false);
            case WireValue.I8: return (BitConverter.ToInt64(b).ToString(CultureInfo.InvariantCulture), type ?? "long", false);
            case WireValue.U8: return (BitConverter.ToUInt64(b).ToString(CultureInfo.InvariantCulture), type ?? "ulong", false);
            case WireValue.R4: return (BitConverter.ToSingle(b).ToString("R", CultureInfo.InvariantCulture), "float", false);
            case WireValue.R8: return (BitConverter.ToDouble(b).ToString("R", CultureInfo.InvariantCulture), "double", false);
            case WireValue.DateTime: return (DateTimeText(BitConverter.ToUInt64(b)), "System.DateTime", false);
            case WireValue.TimeSpan: return (TimeSpan.FromTicks(BitConverter.ToInt64(b)).ToString("c", CultureInfo.InvariantCulture), "System.TimeSpan", false);
            case WireValue.String: return ("\"" + Escape(c.StringText(v) ?? Wire.CString(b), '"') + "\"", "string", false);
            case WireValue.SzArray:
                var element = TypeName(c, v.ArrayTd) is { } e ? Alias(e) : "?";
                var ranks = string.Concat(Enumerable.Repeat("[]", (int)Math.Max(0, v.ArrayDepth - 1)));
                return ($"{{{element}[{v.ArrayLength}]{ranks}}}", element + "[]" + ranks, v.ArrayLength > 0);
            case WireValue.Class or WireValue.ValueType:
                // a boxed primitive: its value is its one field
                if (v.DataType == WireValue.ValueType && type is not null && PrimitiveAliases.ContainsValue(type) &&
                    c.Field(v.Reference, 1) is { Count: > 0 } boxed && boxed[^1].DataType is not (WireValue.Class or WireValue.ValueType))
                    return Format(c, boxed[^1]);
                return ($"{{{type ?? "object"}}}", type, InstanceFields(c, v.Td).Count > 0);
            case WireValue.Void: return ("void", null, false);
            default: return ($"{{{type ?? $"data type {v.DataType}"}}}", type, false);
        }
    }

    // An object's fields or an array's elements (the first MaxElements)
    private List<DebugValue> Members(WireClient c, WireValue v, string? evaluateName)
    {
        if (v.DataType == WireValue.SzArray)
            return [.. Enumerable.Range(0, (int)Math.Min(v.ArrayLength, MaxElements))
                                 .Select(i => Describe(c, $"[{i}]", c.Element(v.Reference, (uint)i), evaluateName is null ? null : $"{evaluateName}[{i}]"))];
        return [.. InstanceFields(c, v.Td).Select(f => Describe(c, f.Name, c.Field(v.Reference, 0, f.Fd), evaluateName is null ? null : $"{evaluateName}.{f.Name}"))];
    }

    // A type's instance fields with its base types', by name (an auto-property's backing field by the property's name),
    // with their field indexes on the target
    private IReadOnlyList<(string Name, uint Fd)> InstanceFields(WireClient c, uint td)
    {
        if (td == 0) return [];
        if (fieldCache.TryGetValue(td, out var cached)) return cached;
        var fields = new List<(string, uint)>();
        var type = symbols.Type(AssemblyName(td), Wire.RowOf(td));
        for (var level = 0; type is not null && level < 32; level++)
        {
            if (!assemblyIndex.TryGetValue(type.Assembly, out var asm)) break;
            fields.AddRange(type.Fields.Where(f => !f.IsStatic).Select(f =>
                (BackingField().Match(f.Name) is { Success: true } m ? m.Groups[1].Value : f.Name, Wire.Index(asm, f.Row))));
            type = type.BaseType is { } b && b is not ("System.Object" or "System.ValueType" or "System.Enum") ? symbols.FindType(b) : null;
        }
        return fieldCache[td] = fields;
    }

    private string? TypeName(WireClient c, uint td)
    {
        if (td == 0) return null;
        if (typeNames.TryGetValue(td, out var cached)) return cached;
        var name = symbols.Type(AssemblyName(td), Wire.RowOf(td))?.FullName.Replace('/', '.') ?? c.ResolveType(td)?.Replace('+', '.');
        return typeNames[td] = name;
    }

    private string MethodName(WireClient c, uint md)
    {
        if (methodNames.TryGetValue(md, out var cached)) return cached;
        var name = symbols.Method(AssemblyName(md), Wire.RowOf(md)) is { } m ? $"{m.TypeName.Replace('/', '.')}.{m.Name}"
            : c.ResolveMethod(md) is { } r ? $"{TypeName(c, r.Td) ?? "?"}.{r.Name}" : $"[method 0x{md:X8}]";
        return methodNames[md] = name;
    }

    private string AssemblyName(uint index) => assemblyNames.GetValueOrDefault(Wire.AssemblyOf(index), "");

    // The stopped thread's innermost frame, for an evaluation without a frame id
    private FrameRef TopFrame(WireClient c)
    {
        var pid = stoppedPid ?? throw new InvalidOperationException("the program isn't stopped on a thread");
        var stack = c.ThreadStack(pid) is { Count: > 0 } s ? s : throw new InvalidOperationException("the thread has no frames");
        return new(pid, (uint)(stack.Count - 1), stack[^1].Md, stack[^1].IP, true);
    }

    private FrameRef Frame(int frameId) =>
        frames.TryGetValue(frameId, out var f) ? f : throw new ArgumentException($"no frame {frameId} (the program has resumed since)");

    // The client, if the program is stopped (handles exist only then)
    private WireClient StoppedClient() =>
        client is { IsClosed: false } c && stopped && ready ? c : throw new InvalidOperationException("the program isn't stopped");

    private int Store(object container)
    {
        values[++valueIds] = container;
        return valueIds;
    }

    // Small, never reused thread ids (VS's rule)
    private int ThreadId(uint pid)
    {
        if (!threadIds.TryGetValue(pid, out var id)) threadIds[pid] = id = ++threadCount;
        return id;
    }

    private uint Pid(int threadId) =>
        threadIds.FirstOrDefault(kv => kv.Value == threadId) is { Value: > 0 } kv ? kv.Key : throw new ArgumentException($"no thread {threadId}");

    // A target Ping is the CLR restarting (a ClrOnly reboot): answered keeping the program held (Restart)
    private void OnTargetRequest(WireClient c, Header header)
    {
        if (header.Command != Wire.Ping)
        {
            c.Reply(header, [], ack: false);
            return;
        }
        c.Reply(header, Wire.Words(Wire.PingSourceHost, Wire.PingStop));
        Post(() => Restart(c));
    }

    // On the reader thread: the program's text, relayed by whole lines when asked to
    private void OnProgramText(string text)
    {
        log("program (wire): " + text.TrimEnd());
        // before Ready it is the runner's own ("Debugger found. Resuming boot sequence."), not the program's
        if (!programOutput || !Volatile.Read(ref ready)) return;
        var lines = new List<string>();
        lock (programText)
        {
            programText.Append(text);
            var all = programText.ToString();
            var end = all.LastIndexOf('\n');
            if (end < 0) return;
            lines.AddRange(all[..end].Split('\n').Select(l => l.TrimEnd('\r')));
            programText.Remove(0, end + 1);
        }
        lines.ForEach(l => Message?.Invoke(l));
    }

    private void OnClosed()
    {
        bool report;
        lock (gate)
        {
            loaded?.TrySetException(new IOException("the debugger connection ended"));
            report = ready && !ended;
            ended = true;
            stopped = false;
        }
        if (report) Exited?.Invoke();
    }

    private void Post(Action action)
    {
        try { work.Add(action); }
        catch (InvalidOperationException) { }  // disposed
    }

    private void Work()
    {
        foreach (var action in work.GetConsumingEnumerable())
        {
            try { action(); }
            catch (Exception e) when (e is not OutOfMemoryException) { log("nanoclr events: " + e); }
        }
    }

    private static DebugValue Number(string expression, int n) => new(expression, n.ToString(CultureInfo.InvariantCulture), "int", 0, expression);

    // Only the slot of a reference: a null one
    private static bool IsNull(IReadOnlyList<WireValue> found) => found is [{ DataType: WireValue.Object or WireValue.ByRef }];

    // nanoFramework's DateTime: ticks from its origin (1601), the top bit for UTC (CoreLibrary DateTime.cs)
    private static string DateTimeText(ulong raw)
    {
        var ticks = (long)(raw & 0x3FFF_FFFF_FFFF_FFFF) + 504911232000000000;
        return ticks <= DateTime.MaxValue.Ticks
            ? new DateTime(ticks).ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture) + ((raw & 0x8000_0000_0000_0000) != 0 ? "Z" : "")
            : raw.ToString(CultureInfo.InvariantCulture);
    }

    private static string Alias(string type) => PrimitiveAliases.GetValueOrDefault(type, type);

    private static string Escape(string text, char quote)
    {
        var s = new StringBuilder(text.Length);
        foreach (var ch in text)
            s.Append(ch switch
            {
                '\\' => "\\\\", '\n' => "\\n", '\r' => "\\r", '\t' => "\\t", '\0' => "\\0",
                _ when ch == quote => "\\" + quote,
                _ => ch.ToString()
            });
        return s.ToString();
    }

    [GeneratedRegex(@"^\s*(this|[A-Za-z_][A-Za-z0-9_]*)((?:\s*\.\s*[A-Za-z_][A-Za-z0-9_]*|\s*\[\s*[0-9]+\s*\])*)\s*\z")]
    private static partial Regex PathPattern();

    [GeneratedRegex(@"\.\s*([A-Za-z_][A-Za-z0-9_]*)|\[\s*([0-9]+)\s*\]")]
    private static partial Regex StepPattern();

    [GeneratedRegex(@"^<(.+)>k__BackingField\z")]
    private static partial Regex BackingField();
    #endregion

    #region Types
    private enum StepKind { Over, In, Out }

    // A line step in progress: where it started, and how many device steps it has taken
    private sealed record StepState(StepKind Kind, uint Pid, uint Depth, uint Md, int Line)
    {
        public int Steps { get; set; }
    }

    // A frame of this stop: its thread, its device depth (Main is 0), method and IP
    private sealed record FrameRef(uint Pid, uint Depth, uint Md, uint IP, bool Innermost);

    private sealed record FrameScope(FrameRef Frame);

    private sealed record ExceptionScope(uint Pid);

    private sealed record Children(WireValue Value, string? EvaluateName);

    // One file's breakpoints: as asked, as answered, and the target locations they took
    private sealed class FileBreakpoints(IReadOnlyList<(int Line, string? Condition)> lines)
    {
        public IReadOnlyList<(int Line, string? Condition)> Lines { get; } = lines;

        public IReadOnlyList<DebugBreakpoint> Results { get; set; } = [];

        public IReadOnlyList<(uint Md, uint IP)> Locations { get; set; } = [];
    }
    #endregion

    #region Fields
    private const ushort ExceptionId = 0x7F00, StepId = 0x7F01, AssembliesLoadedId = 0x7F02;

    // The list while a program runs to its assemblies' load (at the start, or after a restart)
    private static readonly IReadOnlyList<BreakpointDef> AssembliesLoadedOnly = [BreakpointDef.Event(AssembliesLoadedId, BreakpointDef.FlagAssembliesLoaded)];

    // The hit flags a line step's device step reports
    private const ushort StepFlags = BreakpointDef.FlagStepIn | BreakpointDef.FlagStepOver | BreakpointDef.FlagStepOut | BreakpointDef.FlagThreadTerminated;

    // CLR_RT_ExecutionEngine::c_fDebugger_StateProgramRunning / StateProgramExited
    private const uint ConditionProgramRunning = 0x400, ConditionProgramExited = 0x800;

    // What's left of the target's list for hard breakpoints beside the exception and step definitions
    private const int HardCapacity = WireClient.MaxBreakpoints - 2;

    private static readonly string CapacityMessage = $"nanoCLR takes {HardCapacity} breakpoints at most";

    // Device steps per line step before it is reported where it is (a loop on one line)
    private const int MaxSteps = 200;

    private const int MaxElements = 1000, RetryInterval = 500;

    private static readonly TimeSpan PingWait = TimeSpan.FromSeconds(3), LoadWait = TimeSpan.FromSeconds(60);

    private static readonly Dictionary<string, string> PrimitiveAliases = new()
    {
        ["System.Boolean"] = "bool", ["System.Char"] = "char", ["System.SByte"] = "sbyte", ["System.Byte"] = "byte",
        ["System.Int16"] = "short", ["System.UInt16"] = "ushort", ["System.Int32"] = "int", ["System.UInt32"] = "uint",
        ["System.Int64"] = "long", ["System.UInt64"] = "ulong", ["System.Single"] = "float", ["System.Double"] = "double",
        ["System.String"] = "string", ["System.Object"] = "object"
    };

    private readonly Action<string> log;

    private readonly byte[] token;

    private readonly IReadOnlyList<string> symbolFolders;

    private readonly bool programOutput;

    private readonly Func<IPAddress, int, WireClient> connect;

    private readonly Thread worker;

    private readonly BlockingCollection<Action> work = [];

    // Guards everything below, and serializes this class's requests
    private readonly Lock gate = new();

    private readonly Dictionary<string, FileBreakpoints> files = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, int> assemblyIndex = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<int, string> assemblyNames = [];

    private readonly Dictionary<string, uint> deviceAssemblies = new(StringComparer.OrdinalIgnoreCase);

    private readonly HashSet<string> userAssemblies = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<uint, int> threadIds = [];

    private readonly HashSet<uint> known = [], exited = [];

    // Monitor_Message text up to its line end (the target sends a line's text and its end apart)
    private readonly StringBuilder programText = new();

    // This stop's frames and variable containers; their ids are never reused, so a stale reference fails
    private readonly Dictionary<int, FrameRef> frames = [];

    private readonly Dictionary<int, object> values = [];

    private readonly Dictionary<uint, IReadOnlyList<(string Name, uint Fd)>> fieldCache = [];

    private readonly Dictionary<uint, string?> typeNames = [];

    private readonly Dictionary<uint, string> methodNames = [];

    private NanoSymbols symbols = NanoSymbols.Load([]);

    private WireClient? client;

    private TaskCompletionSource? loaded;

    private IReadOnlyList<BreakpointDef> installed = [];

    private IReadOnlyList<(uint Md, uint IP)> hardLocations = [];

    private BreakpointDef? step;

    private StepState? stepping;

    private uint? exceptionPid;

    private uint? stoppedPid;

    // reported: the stop the program is in was reported; restarting: a restarted CLR runs to its assemblies' load
    private bool justMyCode, allExceptions, ready, stopped, reported, restarting, ended;

    private int breakpointIds;

    private int frameIds, valueIds, threadCount;
    #endregion
}
