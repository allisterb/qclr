"""Integration test of qclr-run and QClr.Sdk's run and deploy (task 0011 step 5) against one QNX target over SSH.

Usage: python -I tools/qclr_run_test.py --host HOST --known-hosts FILE [--identity KEY] [--interpreter DIR]
                                        [--debug-interpreter DIR] [--mono-runtime DIR [--allow-mono-skip]] [--sdp DIR]
                                        [--linux-lib FILE] [--corelib DIR] [--mdp DIR] [--work DIR] [--only tier0]

  --host           the target (logged in as root); --known-hosts pins its host key (never modified: the test copies it)
  --identity       SSH key (default ~/.ssh/qflat_qnx_vm)
  --interpreter    posix nanoCLR build folder, {arch} = the target's (default the repo's
                   ext/nf-interpreter/build/posix-qnx-{arch}-ipc); also the manifest packed into the SDK
  --debug-interpreter  the same build with the debugger (NANO_POSIX_ENABLE_DEBUGGER, --debug-attach-timeout) for the
                   nanodebug checks (default the repo's ext/nf-interpreter/build/posix-qnx-{arch}-ipc-dbgon); its
                   native_assemblies.json must match --interpreter's
  --mono-runtime   a runtime-only Mono stage (mono_qnx_run.py --runtime-only --libs-pack ...; {arch} allowed). Without
                   it the Mono checks are reported as skipped. If it is given and the target's /tmp lacks room for it,
                   they are skipped too, but the run fails unless --allow-mono-skip is given
  --sdp            QNX SDP root, for the mkqnx6fs that formats the out-of-space check's RAM disk (the target images
                   have none), and for linking the Tier 0 programs; without it those checks are reported as skipped
  --linux-lib      a glibc shared library for native/linux-warns (default the linux-x64 runtime pack's
                   libSystem.Native.so under D:\\qflat-runtime-build\\packages); that check is skipped, and says so at the
                   start, when the file is absent or the target isn't x86_64
  --corelib       mscorlib.dll/.pe/.pdbx for the test CoreLibrary package (default nf_corelib_build.py's output)
  --mdp            the .NET 10 MetadataProcessor build packed into the SDK (as qclr_sdk_test.py)
  --work           local scratch folder outside the repository (default %TEMP%\\qclr-runtest); emptied first, only if
                   this tool made it

Windows only: it stops runs with CTRL_BREAK_EVENT and kills tools with taskkill.

Setup, in --work: packs src/QClr.Sdk (which publishes src/QClr.Run into it) at 0.1.0-runtest.<timestamp> into a feed
of its own with a CoreLibrary-like package from --corelib, extracts the packed qclr-run (the CLI checks run the same
binary the SDK runs), and builds the fixture apps once with that SDK: Ticker (4 ticks 100 ms apart), LongTicker (120
ticks 500 ms apart), Sleeper (silent for 60 s), Decoy (silent for 30 min), Multi (netnano1.0;net10.0), MonoApp and
Lib (net10.0), and NativeProbe (net10.0, DllImport("qclra"), with QClrNativeLibrary items per -p:NativeCase); QLib (a
netnano1.0 library) is left unbuilt. It writes a targets file of its own (QCLR_TARGETS_FILE), and a copy of
--known-hosts for target add to append to.

On the target it uses only /tmp/qclr-runtest (the target's root) and /tmp/qclr-runtest-<name> folders beside it, and
for out-of-space a RAM disk (/dev/shmem/qclr-runtest-ramdisk.img through a devb-loopback of its own, mounted at
/tmp/qclr-runtest-ramdisk). All are removed at the start if a run left them, and at the end (qclr-run clean --all,
then the RAM disk, rm -rf and sync). Other folders, such as /tmp/qclr-vsdbg, /tmp/qclr-mono and /tmp/qclr-check, are
never touched. Processes are stopped only by the PIDs this test started, or with qnx_procs.kill_from over its own
folders. A decoy nanoCLR runner (the program name nf_qnx_debug.py runs, from /tmp/qclr-runtest-decoy) runs through the
whole test and must survive it.

Checks, one "[RUN] check <section>/<name>: ok|FAIL ...|skipped ..." line each:
  targets/   add-known (a key known_hosts lists), add-unknown (refused, fingerprint printed), add-wrong-key (a
             --host-key that doesn't match), add-pinned (a matching --host-key is accepted and appended), list (the
             default marked)
  hostkeys/  changed, revoked, unknown-host: run refuses each before anything is created on the target
  runs/      first-upload (runtime and 3 of 3 files), filtered (Ticker's lines only, nothing on stderr), rerun (0 of 3
             uploaded, runtime already there), live-output (ticks 500 ms apart: the first gap within 50 ms, since
             qclr-run copies output before its start-up bookkeeping, the later ones within 100 ms), ctrl-break (130,
             the program gone within 1 s), replace (a newer run stops the older, started first; the older exits 143),
             killed-chatty (a killed tool's ticking program dies), killed-silent (a killed tool's silent program is
             left, and the next run stops it), reused-pid (a sleep whose PID run.pid names survives)
  locks/     stale-dead (a dead holder is taken over), stale-recycled (a holder PID that now runs sleep), live-wait (a
             lock held from an open ssh connection makes a run wait about 60 s, then fail naming it), holder-gone (once
             that connection drops the next run takes over at once), contention (two runs both wait on a held lock,
             then both run when it is released), same-app (two runs of one app waiting on a held lock, released
             together: whichever gets it first is replaced by the other and exits 143), unlock
  errors/    qclr-run's own: args-nanoclr and env-name (QCLR1043), no-interpreter (QCLR1042), unknown-target (QCLR1044),
             no-target (QCLR1040)
  roots/     symlink, group-writable, other-owner (refused, nothing written), unmarked (a non-empty folder without
             .qclr-root is refused even by clean, "isn't the tool's folder; choose another --root", its file
             untouched), slash ("'/' can't be used; choose another --root")
  updates/   changed-file (one file uploaded over the old), out-of-space (on a 24 MiB qnx6 RAM disk of the test's own,
             the root of a second target entry, a filler leaves 2 MiB: the upload fails with that disk's df; skipped
             without --sdp or devb-loopback; the target's own file systems are never filled), killed-upload (a tool
             killed while uploading a 12 MiB runtime; the rerun takes the stale lock over without waiting and ends
             with that runtime whole; .part files still held open, by a planted sleep and by the killed tool's
             sftp-server if it outlived its connection, are truncated, so free space plus the root's du comes back
             within 256 KiB), prune-back (back to the real build: the padded runtime is deleted)
  sdk/       run (dotnet run -p:QClrTarget), rsp-env (a QClrRunEnvironment value with ';', '$' and quotes, verbatim),
             verbose, deploy (QClrDeploy; run.sh runs the app), run-sh-env, deployed-once (a redeploy keeps one line),
             clean-runtimes (keeps the deployed app's runtime, deletes an unused one), deploy-dir (QClrDeployDir with
             -f), deploy-dir-user-part (in that folder a redeploy clears only qclr-run's own .<name>.<32 hex>.part
             leftovers, at the top and in a data/ subfolder: a user's .mine.part folder and .notes.part file stay
             untouched, a tool-form leftover that is a symlink to a file outside is removed without touching that
             file, and a symlinked subfolder isn't followed), deploy-dir-inside (refused, nothing created; and a
             non-empty folder not the tool's is refused with "choose another QClrDeployDir"), redeploy-interpreter
             (run.sh and deployed move to the new runtime, unused ones pruned), run-rewrites-deployed, multi-nano (-f
             netnano1.0), run-local (QClrRunLocal on net10.0 runs on this PC), changed-source (a one-line change
             uploads only the files that changed), run-sh-boot (run.sh, started detached as a boot script would,
             records run.pid; clean --apps keeps its folder, a redeploy on another runtime keeps the one it runs on,
             and a qclr-run run of the app stops it), deploy-dir-boot (the same in a QClrDeployDir: its run.pid keeps
             its runtime through a redeploy on another one; once that run is stopped, clean --runtimes deletes the
             runtime; with run.pid a symlink to a FIFO outside, clean --runtimes neither follows it nor stalls)
  sdk-errors/ args (QCLR1043), unknown-target (QCLR1044), run-local-nano (QCLR1041), no-run-tool (QCLR1047),
             no-interpreter (QCLR1042), deploy-error (QCLR1044 alone: no MSB3073 or QCLR1045), deploy-dir-multi
             (QCLR1046), env-include (NAME=value, QCLR1043), deploy-library (QCLR1048 before building), no-mono-runtime
             and mono-runtime-unset (QCLR1042)
  mono/      run (arguments with space, '$' and quotes; environment; content file; first upload), stderr, cwd, rerun,
             search-paths (LD_LIBRARY_PATH and MONO_PATH joined), exit-code, exception (1, text on stderr), ctrl-break,
             killed-silent, deploy-run-sh (run.sh passes its arguments), multi-alternate (both legs in their own
             folders; alternating -f uploads nothing), runtime-change (a redeploy with another Mono runtime: one
             deployed line, the old runtime pruned)
  native/    QClrNativeLibrary (task 0012), with the step 0 probe libraries in tests/QClr.Run.Tests/Fixtures, through
             dotnet run and QClrDeploy of NativeProbe (DllImport "qclra"; the items are picked by -p:NativeCase), on
             the Mono runtime runtime-change left; skipped with the Mono checks: run (items for both architectures:
             native/ holds exactly the target's libqclra.so and libqclrb.so.1, byte for byte, and it prints 101),
             user-ld-path (libqclrb only in a QClrRunEnvironment LD_LIBRARY_PATH folder: 101, the program sees
             <app>/native:<user folder>:<runtime>/lib, no warning), missing-needed (the warning names libqclrb.so.1,
             DllNotFoundException), wrong-machine, other-arch-only, executable-refused (QCLR1049 each; the program
             never starts and the app folder is unchanged), rpath-warns (the DT_RPATH warning, still 101; it fails,
             without deleting anything, if the fixture's /tmp/qclr-ne0 exists on the target), deploy-run-sh (run.sh
             prints 101 with <folder>/native first on LD_LIBRARY_PATH), redeploy-drops (no items: the redeploy's
             folder is the app's, its manifest still lists NativeProbe.dll and no native/ file, native/ is empty, and
             run.sh gets DllNotFoundException), symlinked-native (a QClrDeployDir whose native/ is a symlink to a
             folder outside: "is a symlink", that folder untouched), linux-warns (x86_64 only, with --linux-lib's
             file: it warns "looks like a Linux build" and the run still succeeds)
  debug/     (task 0013, with the Mono checks; --mono-runtime must be a build with the debugger fix of 2026-11-30 or
             later) attach (dotnet run -p:QClrDebugPort=0 -p:QClrStopOnStdin=true prints "[qclr-run] debugger:
             127.0.0.1:N"; mono_debug_test.py's protocol client attaches through that forward, gets VM_START, resumes,
             and the program's exit code 7 comes through), stdin-stop (closing stdin while the agent waits: exit 130,
             no run.pid, nothing left), timeout (qclr-run with --debug-timeout 5 and nobody attaching: the agent ends
             Mono, "Timed out waiting to connect"), busy-port (a QClrDebugPort held on this PC: QCLR1051, nothing
             uploaded), remote-port-busy (the agent's port taken on the target by an ssh -R listener of the test's:
             qclr-run ends within the timeout plus 90 s, nothing left; what Mono does is a "[RUN] measure" line;
             skipped if the target refuses remote forwarding). A debug run that makes Mono abort has its core file
             removed from /var/dumper and fails. Breakpoints, locals and stepping are tools/qclr_debug_test.py's (step
             3); the protocol client here only attaches and resumes
  nanodebug/ (task 0014, nanoCLR, with --debug-interpreter's build) attach (dotnet run of Ticker with -p:QClrDebugPort=0,
             QClrStopOnStdin, QClrDebugTokenFile and QClrDebugInterpreterBuild prints "[qclr-run] symbols: <Ticker's
             bin/Debug/netnano1.0>" before "[qclr-run] debugger: 127.0.0.1:N nanoclr"; the runner's --debug-token-file
             is <app>/.qclr-debug/token-<32 hex>, a name of the run's own, in a 0700 folder, and the folder is empty
             within 10 s of the ready line (qclr-run deletes the token once the runner has read it); nf_debug_test.py's
             wire-protocol client authenticates through that forward and resumes, setting no breakpoints; the ticks
             come and the exit is 0),
             deployed-run-sh (Ticker QClrDeploy'ed first, into apps/Ticker-nanoclr: the debug runs use
             apps/Ticker-nanoclr-debug and leave the deployed folder's files, run.sh and deployed line as they were),
             wrong-token-stop (a client with another token gets AUTH_FAILED and TargetInfo is refused; closing stdin
             while the program is held: exit 130, no run.pid, no lock), timeout (qclr-run with --debug-timeout 5 and
             nobody attaching: the runner's "no debugger attached within 5 s" and exit 1), normal-after (right after
             that run on the debugger build, an ordinary -v run of the same app: exit 0, the ticks, no debugger
             listening), no-debugger-build (the run build as --debug-interpreter: the runner rejects --debug-listen,
             QCLR1053, exit 125, no ready line). Breakpoints and stepping are tools/nf_debug_test.py's and, later,
             qclr_debug_test.py's
  hygiene/   decoy (the unrelated runner survived), nothing-left (no process of the test's left: no program run from
             its folders, no sftp-server holding a file there, and no sftp-server or sshd-session that a killed tool
             left still running), deploy-dir-gone (a
             QClrDeployDir app on a runtime of its own whose folder is then deleted: clean --runtimes prunes that
             runtime and keeps the one live apps use, clean --apps drops its deployed line and keeps the live deploy
             folder's), clean-all (the last deploy folder deleted too: clean --all leaves no runtime and no deployed
             line)
  tier0/     (task 0017; last, on the root hygiene/clean-all emptied) skipped without --sdp, or without ILCompiler
             10.0.15's ilc.exe in this user's NuGet cache. T0Ticker (inline here: "tick N" every 500 ms up to argument
             1, exit 42; "args" prints its other arguments in brackets) and T0Checks (tests/tier0/Checks) are built as
             netrt1.0 (no QClrRuntime), with QClrIlc and QClrQnxSdp in the project. run (dotnet run -- 3: three ticks and
             exit 42; the app folder holds only the target architecture's executable, byte for byte, mode -rwx------,
             and the manifest; no runtime folder appears), args (MONO_ARGS verbatim), checks (Checks with no argument:
             42, its eager static constructor ran, no failed check), fail-fast (Checks divide: exit 67),
             run-replaces-run (a second qclr-run run stops the first, which exits 143; Ctrl+Break ends the second,
             130), deploy-run-sh (QClrDeploy writes a "native" deployed line; run.sh started detached records run.pid as
             pid, <app>/T0Ticker, <app>; clean --apps keeps the live folder), replace (a qclr-run CLI run of the app,
             both --executable lines, stops it: "stopping the previous run ... (pid N)"), ctrl-break (130, the
             program gone, the tool out within 1 s), clean-all (deletes the app and its deployed line; no runtime to
             delete). Processes are stopped by qnx_procs.kill_from over <root>/apps/T0Ticker-native only, and
             kill_ours also covers <root>/apps/*-native

--only tier0 runs the setup and then only the tier0 section (9 checks expected).

"[RUN] measure" lines give figures behind the checks: runs/first-line-delay (500 ms less the first tick gap),
updates/killed-upload-sftp-left (whether the killed tool's sftp-server outlived its connection, holding its .part file
open; the test ends it after the rerun) and updates/killed-upload-space (free space after the rerun and expected).

Every command's output is saved under --work/logs. Exits 0 only if no check failed and every expected check passed or
was skipped: the Mono and native checks without --mono-runtime (or with it and --allow-mono-skip), out-of-space without
--sdp or devb-loopback, native/linux-warns on an aarch64 target or without --linux-lib's file, tier0/* without --sdp or
ilc.exe.
"""
import argparse, json, os, re, shlex, shutil, signal, socket, stat, struct, subprocess, sys, tempfile, threading, time
import uuid, zipfile
import xml.etree.ElementTree as ET
from pathlib import Path

sys.dont_write_bytecode = True  # no tools/__pycache__ from the imports below
sys.path.insert(0, str(Path(__file__).resolve().parent))  # -I leaves the script's folder off sys.path
import qclr_sdk_test as sdk  # noqa: E402  (its package and project helpers)
import qnx_procs  # noqa: E402  (stops only this test's own processes on the target)
import mono_debug_test as sdb  # noqa: E402  (its soft-debugger protocol client, for the debug checks)
import nf_debug_test as nfd  # noqa: E402  (its nanoCLR wire-protocol client, for the nanodebug checks)

REPO = sdk.REPO
DEFAULT_INTERPRETER = REPO / "ext" / "nf-interpreter" / "build" / "posix-qnx-{arch}-ipc"
DEFAULT_IDENTITY = Path.home() / ".ssh" / "qflat_qnx_vm"
DEFAULT_WORK = Path(tempfile.gettempdir()) / "qclr-runtest"
MARKER_FILE = ".qclr-runtest"  # --work is emptied only when it holds this (or is empty)
NANO, NET, RT = sdk.NANO, sdk.NET, sdk.RT
RUNNER, MONO = "nanoFramework.nanoCLR.test", "mono-sgen"
TARGET = "runtest"
ROOT = "/tmp/qclr-runtest"
SIBLINGS = ("bin", "decoy", "link", "linked", "gw", "own", "full", "dd", "dd2", "dd3", "dd4", "dd5", "victim",
            "userlib", "ramdisk")  # /tmp/qclr-runtest-<name>
ENV_NAME, ENV_VALUE = "QCLR_GREETING", "semi;colon $HOME 'quoted'"
PADDING = 12 * 1024 * 1024  # appended to the runner for the out-of-space and killed-upload checks
NANO_ROOM = 20 * 1024  # KiB the nanoCLR checks need on the target's /tmp (the padded runtime, a 4 MiB held file)
SPACE_MARGIN = 256  # KiB: free space "back where it was" after the killed upload's rerun
# The out-of-space check fills a small qnx6 RAM disk of its own (never the target's /tmp): a /dev/shmem image served by
# a devb-loopback instance of the test's, formatted with the SDP's mkqnx6fs (the target images have none, so --sdp),
# mounted at RAMDISK's physical path (Context.ramdisk); its root is that of a second target entry, SMALL_TARGET
RAMDISK, RAMDISK_IMAGE, RAMDISK_DEV, RAMDISK_MB = f"{ROOT}-ramdisk", "/dev/shmem/qclr-runtest-ramdisk.img", "qclrrt", 24
SMALL_TARGET = TARGET + "-small"
FILL_LIMIT = 32 * 1024  # KiB: the filler refuses to fill more than this (the RAM disk is RAMDISK_MB)
FIRST_GAP_TOLERANCE = 50  # ms around 500 for the first tick gap (the later ones get 100)
# KiB of the test's own beside the Mono runtime while the Mono checks run: one nanoCLR runtime (about 0.9 MiB), the
# decoy's copy of it, and the app folders
MONO_MARGIN = 3 * 1024
SECTIONS = {"targets": 5, "hostkeys": 3, "runs": 9, "locks": 7, "errors": 5, "roots": 5, "updates": 4, "sdk": 17,
            "sdk-errors": 11, "mono": 12, "native": 11, "debug": 5, "nanodebug": 6, "hygiene": 4, "tier0": 9}
EXPECTED = sum(SECTIONS.values())  # 113
DEBUG_READY = r"^\[qclr-run\] debugger: 127\.0\.0\.1:(\d+)$"
NANO_READY = r"^\[qclr-run\] debugger: 127\.0\.0\.1:(\d+) nanoclr$"
DEFAULT_DEBUG_INTERPRETER = REPO / "ext" / "nf-interpreter" / "build" / "posix-qnx-{arch}-ipc-dbgon"
DUMPER = "/var/dumper"  # where QNX's dumper writes core files (a Mono abort writes about 27 MB)
STARTED = re.compile(r"started pid (\d+)")
DF_LINE = re.compile(r"\s\d+\s+\d+\s+\d+\s+\d+%")
DEPLOYED = re.compile(r"deployed (\S+) to [^:\s]+:(\S+); start it there with (\S+)")

META_ITEM = sdk.pkg(sdk.META_PKG)
TICKER_CS = """using System.Diagnostics;
using System.Threading;

namespace Ticker
{
    public static class Program
    {
        public static void Main()
        {
            for (var i = 1; i <= 4; i++)
            {
                Debug.WriteLine("tick " + i);
                Thread.Sleep(100);
            }
            Debug.WriteLine("ticker done");
        }
    }
}
"""
TICKER_LINES = ["tick 1", "tick 2", "tick 3", "tick 4", "ticker done"]
LONG_TICKER_CS = TICKER_CS.replace("Ticker", "LongTicker").replace("i <= 4", "i <= 120") \
    .replace("Sleep(100)", "Sleep(500)").replace("ticker done", "long ticker done")
SLEEPER_CS = """using System.Threading;

namespace %s
{
    // Silent: a program that never writes doesn't die when its SSH channel closes
    public static class Program
    {
        public static void Main() => Thread.Sleep(%d);
    }
}
"""
MULTI_CS = """namespace Multi
{
    public static class Program
    {
#if NETNANOFRAMEWORK
        public static void Main() => System.Diagnostics.Debug.WriteLine("multi on nanoCLR");
#else
        public static void Main() => System.Console.WriteLine("multi on Mono");
#endif
    }
}
"""
QLIB_CS = "namespace QLib { public static class L { public static int X => 1; } }\n"
LIB_CS = 'namespace Lib { public static class Greeter { public static string Greet(string s) => "hello " + s; } }\n'
MONO_APP_CS = """using System;
using System.IO;
using System.Threading;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "sleep") { Thread.Sleep(60000); return 0; }
        if (args.Length > 0 && args[0] == "tick") { for (var i = 1; i <= 120; i++) { Console.WriteLine("tick " + i); Thread.Sleep(500); } return 0; }
        if (args.Length > 0 && args[0] == "throw") throw new InvalidOperationException("boom from Mono");
        if (args.Length > 1 && args[0] == "exit") return int.Parse(args[1]);
        if (args.Length > 0 && args[0] == "paths")
        {
            Console.WriteLine("LD_LIBRARY_PATH=" + Environment.GetEnvironmentVariable("LD_LIBRARY_PATH"));
            Console.WriteLine("MONO_PATH=" + Environment.GetEnvironmentVariable("MONO_PATH"));
            return 0;
        }
        Console.WriteLine(Lib.Greeter.Greet("mono"));
        Console.WriteLine("args: " + string.Join("|", args));
        Console.WriteLine("env: " + Environment.GetEnvironmentVariable("QCLR_GREETING"));
        Console.WriteLine("settings: " + File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "data", "settings.txt")));
        Console.WriteLine("cwd: " + Directory.GetCurrentDirectory());
        Console.Error.WriteLine("to stderr");
        return 0;
    }
}
"""
MONO_ARGS = ["a", "b c", "d$e", "f'g"]
# Task 0012: the QNX probe libraries built in step 0 (libqclra-plain.so.1: SONAME libqclra.so.1, NEEDED
# libqclrb.so.1, qclr_a() = 100 + qclr_b(); libqclrb.so.1: qclr_b() = 1; libqclra-rpath.so.1: DT_RPATH
# /tmp/qclr-ne0/rp; loadtest: a PIE executable), and a glibc library from the linux-x64 runtime pack
NATIVE_FIXTURES = REPO / "tests" / "QClr.Run.Tests" / "Fixtures"
DEFAULT_LINUX_LIB = Path(r"D:\qflat-runtime-build\packages\linux-x64-10.0.15\runtimes\linux-x64\native"
                         r"\libSystem.Native.so")
USERLIB = f"{ROOT}-userlib"
NATIVE_APP_CS = """using System;
using System.Runtime.InteropServices;

static class Program
{
    [DllImport("qclra", EntryPoint = "qclr_a")]
    private static extern int A();

    private static int Main()
    {
        Console.WriteLine("LD_LIBRARY_PATH=" + Environment.GetEnvironmentVariable("LD_LIBRARY_PATH"));
        try { Console.WriteLine($"PROBE qclr_a={A()}"); return 0; }
        catch (Exception e) { Console.WriteLine($"PROBE {e.GetType().Name}: {e.Message}"); return 1; }
    }
}
"""
EXTRA_LIBS = "/data/extra-libs"
# Tier 0 (task 0017): a static QNX executable per architecture, built by QClr.Sdk with ILCompiler and the SDP. T0Ticker
# writes "tick N" every 500 ms, N up to argument 1 (default 120), then exits 42; with "args" first it prints the
# other arguments, each in brackets, and exits 42. T0Checks is tests/tier0/Checks (fail-fast codes, eager cctor).
T0_TICKER_CS = """using System;
using QClr.Rt;
using QClr.Rt.Qnx;

static class Program
{
    static int Main()
    {
        if (Runtime.ArgumentCount > 1 && Is(Runtime.Argument(1), "args"))
        {
            for (int i = 2; i < Runtime.ArgumentCount; i++)
            {
                Runtime.Write("[");
                Runtime.Write(Runtime.Argument(i));
                Runtime.Write("]");
            }
            Runtime.Write("\\n");
            return 42;
        }

        int count = Runtime.ArgumentCount > 1 ? Parse(Runtime.Argument(1)) : 120;
        long next = Clock.MonotonicNanoseconds;
        for (int i = 1; i <= count; i++)
        {
            Runtime.Write("tick ");
            Runtime.Write(i);
            Runtime.Write("\\n");
            next += 500000000;
            Clock.SleepUntil(next);
        }
        Runtime.WriteLine("t0 ticker done");
        return 42;
    }

    private static bool Is(ReadOnlySpan<byte> argument, string name)
    {
        if (argument.Length != name.Length) return false;
        for (int i = 0; i < name.Length; i++)
        {
            if (argument[i] != (byte)name[i]) return false;
        }
        return true;
    }

    private static int Parse(ReadOnlySpan<byte> text)
    {
        int result = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] < (byte)'0' || text[i] > (byte)'9') return -1;
            result = result * 10 + (text[i] - '0');
        }
        return result;
    }
}
"""
T0_APP = "T0Ticker"
T0_FOLDER = f"{ROOT}/apps/{T0_APP}-native"  # where dotnet run and QClrDeploy put it


def fail(msg):
    sys.exit(f"qclr_run_test: {msg}")


class Skip(Exception):
    """Raised by a check that can't run on this target; reported as skipped, with the reason."""


def sh_quote(s):
    """Single-quoted for QNX's sh, as qclr-run quotes ('\\'' for ')."""
    return "'" + s.replace("'", "'\\''") + "'"


class Checks:
    def __init__(self):
        self.results = []  # (section, name, "ok" | "fail" | "skip")

    def __call__(self, name, problems):
        ok = not problems
        self.results.append((name.split("/")[0], name, "ok" if ok else "fail"))
        print(f"[RUN] check {name}: " + ("ok" if ok else "FAIL " + "; ".join(problems)), flush=True)
        return ok

    def skip(self, name, why):
        self.results.append((name.split("/")[0], name, "skip"))
        print(f"[RUN] check {name}: skipped ({why})", flush=True)

    def count(self, status, section=None):
        return sum(s == status and (section is None or sec == section) for sec, _, s in self.results)


class Result:
    def __init__(self, rc, out, err, log, seconds):
        self.rc, self.out, self.err, self.log, self.seconds = rc, out, err, log, seconds

    @property
    def text(self):
        return self.out + self.err

    @property
    def lines(self):
        return self.out.splitlines()

    def brief(self, n=400):
        return f"exit {self.rc}, {self.seconds:.1f}s, stdout {self.out[-n:]!r}, stderr {self.err[-n:]!r} (log {self.log})"


class Live:
    """A started process whose stdout and stderr lines are collected, with their arrival times, as they come."""

    def __init__(self, ctx, label, args, cwd=None, stdin=subprocess.DEVNULL):
        self.ctx, self.args, self.log = ctx, args, ctx.next_log(label)
        self.started = time.monotonic()
        self.p = subprocess.Popen(args, stdin=stdin, stdout=subprocess.PIPE, stderr=subprocess.PIPE, cwd=cwd,
                                  env=ctx.env, text=True, encoding="utf-8", errors="replace",
                                  creationflags=subprocess.CREATE_NEW_PROCESS_GROUP)
        self.lines = {"out": [], "err": []}
        self.cond = threading.Condition()
        self.threads = [threading.Thread(target=self._read, args=(k, s), daemon=True)
                        for k, s in (("out", self.p.stdout), ("err", self.p.stderr))]
        for t in self.threads:
            t.start()
        self.rc = None
        ctx.live.append(self)

    def _read(self, key, stream):
        for line in iter(stream.readline, ""):
            with self.cond:
                self.lines[key].append((time.monotonic(), line.rstrip("\r\n")))
                self.cond.notify_all()

    def text(self, key):
        with self.cond:
            return "\n".join(l for _, l in self.lines[key])

    def wait_for(self, pattern, key="err", timeout=60):
        """The first match of pattern in a line of key, waiting up to timeout; None if none came (or the process
        ended without one)."""
        rx = re.compile(pattern)

        def found():
            return next((m for _, l in self.lines[key] if (m := rx.search(l))), None)
        deadline = time.monotonic() + timeout
        with self.cond:
            while (m := found()) is None and time.monotonic() < deadline:
                if self.p.poll() is not None and not any(t.is_alive() for t in self.threads):
                    return None
                self.cond.wait(0.2)
            return m

    def send(self, text):
        """Writes text as UTF-8 bytes: a text-mode pipe would turn '\\n' into '\\r\\n' on Windows."""
        self.p.stdin.buffer.write(text.encode("utf-8"))
        self.p.stdin.buffer.flush()

    def brk(self):
        self.p.send_signal(signal.CTRL_BREAK_EVENT)

    def kill(self):
        """Kills the process and its children (dotnet run starts qclr-run as a child)."""
        subprocess.run(["taskkill", "/F", "/T", "/PID", str(self.p.pid)], capture_output=True)
        self.p.wait(30)

    def finish(self, timeout=120):
        """Waits for the exit (killing the process after timeout) and returns the exit code."""
        try:
            self.rc = self.p.wait(timeout)
        except subprocess.TimeoutExpired:
            self.kill()
            self.rc = None
        self.ended = time.monotonic()
        for t in self.threads:
            t.join(10)
        self.log.write_text(subprocess.list2cmdline(self.args) + f"\n[exit {self.rc}]\n\n[stdout]\n" + self.text("out")
                            + "\n\n[stderr]\n" + self.text("err") + "\n", encoding="utf-8")
        if self in self.ctx.live:
            self.ctx.live.remove(self)
        return self.rc

    def brief(self, n=300):
        return f"exit {self.rc}, stdout {self.text('out')[-n:]!r}, stderr {self.text('err')[-n:]!r} (log {self.log})"


class Remote:
    """ssh to the target as root, with the host key pinned by --known-hosts."""

    def __init__(self, a):
        self.base = ["ssh", "-i", str(a.identity), "-o", "IdentitiesOnly=yes", "-o",
                     f"UserKnownHostsFile={a.known_hosts.as_posix()}", "-o", "StrictHostKeyChecking=yes", "-o",
                     "BatchMode=yes", "-o", "ConnectTimeout=10", "root" + "@" + a.host]

    def run(self, cmd, timeout=120, data=None):
        r = subprocess.run(self.base + [cmd], capture_output=True, timeout=timeout, input=data,
                           stdin=subprocess.DEVNULL if data is None else None)
        return r.returncode, r.stdout.decode("utf-8", "replace"), r.stderr.decode("utf-8", "replace")

    def out(self, cmd, timeout=120):
        return self.run(cmd, timeout)[1]

    def put(self, local, remote):
        rc, _, err = self.run(f"cat > {shlex.quote(remote)}", data=Path(local).read_bytes())
        if rc:
            fail(f"copying {local} to the target's {remote} failed: {err.strip()}")

    def fetch(self, remote):
        """A remote file's bytes (b"" if it can't be read)."""
        r = subprocess.run(self.base + [f"cat {shlex.quote(remote)}"], capture_output=True, timeout=120,
                           stdin=subprocess.DEVNULL)
        return r.stdout if r.returncode == 0 else b""

    def put_text(self, remote, text, folders=()):
        """Writes text to a remote file exactly (bytes, no newline translation), making folders first."""
        mk = f"mkdir -p {' '.join(map(shlex.quote, folders))} && " if folders else ""
        rc, _, err = self.run(f"{mk}cat > {shlex.quote(remote)}", data=text.encode("utf-8"))
        if rc:
            raise RuntimeError(f"writing the target's {remote} failed: {err.strip()}")

    def alive(self, pid):
        return self.out(f"kill -0 {pid} 2>/dev/null && echo yes").strip() == "yes"

    def gone_within(self, pid, seconds):
        deadline = time.monotonic() + seconds
        while self.alive(pid):
            if time.monotonic() > deadline:
                return False
            time.sleep(0.3)
        return True


class Context:
    def __init__(self, a, work):
        self.a, self.work = a, work
        self.logs, self.feed, self.projects = work / "logs", work / "feed", work / "projects"
        self.targets, self.known = work / "targets.json", work / "known_hosts"
        english = {"DOTNET_CLI_UI_LANGUAGE": "en", "DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_NOLOGO": "1",
                   "MSBUILDDISABLENODEREUSE": "1"}
        self.pack_env = {**os.environ, **english}  # the pack uses the repo's own NuGet settings, as qclr_sdk_test.py
        self.env = {**{k: v for k, v in os.environ.items()
                       if k not in ("CI", "TF_BUILD", "GITHUB_ACTIONS", "QCLR_TARGET", "QCLR_TARGETS_FILE")},
                    **english, "NUGET_PACKAGES": str(work / "packages"), "QCLR_TARGETS_FILE": str(self.targets)}
        self.remote = Remote(a)
        self.runs, self.live = 0, []
        self.tool = self.version = self.arch = self.tmp_phys = self.phys = None
        self.interpreter = str(a.interpreter)  # may hold {arch}
        self.debug_interpreter = str(a.debug_interpreter)  # the debugger build (task 0014); may hold {arch}
        self.real = self.padded_name = None  # the runtime folder names of the real and padded interpreter builds
        self.fake = self.padded = None  # interpreter folder patterns: one byte and PADDING bytes added to the runner
        self.ticker_folder = None  # where QClrDeploy put Ticker
        self.decoy_pid = None
        self.strays = []  # (sftp-server, sshd-session monitor) a killed tool left, ended by the test
        self.mono_skip = None  # why the Mono checks are skipped, or None
        # the Mono runtime on the target now, a resolved path (main sets it; mono/runtime-change changes it)
        self.mono_current = None

    def next_log(self, label):
        self.runs += 1
        return self.logs / f"{self.runs:03d}-{label}.txt"

    def run(self, label, args, cwd=None, env=None, timeout=600):
        log = self.next_log(label)
        t0 = time.monotonic()
        try:
            r = subprocess.run(args, cwd=cwd, env=env or self.env, capture_output=True, text=True, encoding="utf-8",
                               errors="replace", timeout=timeout, stdin=subprocess.DEVNULL)
            rc, out, err = r.returncode, r.stdout, r.stderr
        except subprocess.TimeoutExpired as e:
            rc, out, err = None, str(e.stdout or ""), str(e.stderr or "") + f"\n[timed out after {timeout}s]"
        log.write_text(subprocess.list2cmdline(args) + f"\n[exit {rc}]\n\n[stdout]\n{out}\n\n[stderr]\n{err}\n",
                       encoding="utf-8")
        return Result(rc, out, err, log, time.monotonic() - t0)

    def qclr(self, label, *args, env=None, timeout=300):
        return self.run(label, ["dotnet", str(self.tool), *args], env=env, timeout=timeout)

    def qclr_live(self, label, *args):
        return Live(self, label, ["dotnet", str(self.tool), *args])

    def dotnet(self, label, *args, timeout=600):
        return self.run(label, ["dotnet", *args], cwd=self.projects, timeout=timeout)

    def dotnet_live(self, label, *args):
        return Live(self, label, ["dotnet", *args], cwd=self.projects)

    def held(self, label, cmd):
        """An ssh command kept open, with a pipe to its stdin."""
        return Live(self, label, self.remote.base + [cmd], stdin=subprocess.PIPE)

    # --- the target -------------------------------------------------------------------------------------------------

    def ls(self, folder, hidden=False):
        return set(self.remote.out(f"ls {'-a ' if hidden else ''}{folder} 2>/dev/null").split()) - {".", ".."}

    def runtimes(self, hidden=False):
        return self.ls(f"{self.phys}/runtimes", hidden)

    def deployed(self):
        """[(runtime name, folder)] from the root's deployed file."""
        return [tuple(l.split(" ", 1)) for l in self.remote.out(f"cat {self.phys}/deployed 2>/dev/null").splitlines()
                if " " in l.strip()]

    def ours(self):
        """'pid exe' of every process run from the root or the test's bin folder (not the decoy, which must live)."""
        roots = [f"{p}/qclr-runtest{s}/*" for p in ("/tmp", self.tmp_phys) for s in ("", "-bin")]
        return self.remote.out(r"""for f in /proc/[0-9]*/exefile; do p=${f#/proc/}; p=${p%/exefile}
[ "$p" = "$$" ] && continue
e=$(tr -d '\000' < "$f" 2>/dev/null) || continue
case "$e" in """ + "|".join(roots) + r""") echo "$p $e";; esac
done; true""").strip()

    def leftovers(self):
        """A problem if any process of the test's is still running."""
        left = self.ours()
        return [f"still running on the target: {left!r}"] if left else []

    def start_sleep(self, seconds=300):
        """Starts the test's own copy of sleep (toybox: the copy keeps the name) and returns its PID."""
        pid = self.remote.out(f"{ROOT}-bin/sleep {seconds} </dev/null >/dev/null 2>&1 & echo $!").strip()
        if not pid.isdigit():
            raise RuntimeError(f"could not start {ROOT}-bin/sleep: {pid!r}")
        return pid

    def dead_pid(self):
        """The PID of a process that has exited."""
        return self.remote.out("sh -c 'echo $$'").strip()

    def make_lock(self, holder, exe_cmd="echo /system/bin/sshd-session"):
        lock = f"{self.phys}/.lock"
        rc, out, err = self.remote.run(f"mkdir -m 700 {lock} && echo {holder} > {lock}/holder && "
                                       f"date +%s > {lock}/time && {exe_cmd} > {lock}/exe")
        if rc:
            raise RuntimeError(f"could not make a lock: {(out + err).strip()}")

    def lock_exists(self):
        return self.remote.out(f"[ -e {self.phys}/.lock ] && echo yes").strip() == "yes"

    def hold_lock(self, label):
        """Holds the target lock from an open ssh connection, as qclr-run does: its sshd-session ($PPID) is the
        holder. Writing 'release' releases it; killing the connection leaves it stale."""
        lock, gone = f"{self.phys}/.lock", f"{self.phys}/.lock-gone.runtest$$"
        h = self.held(label, f"""mkdir -m 700 {lock} || {{ echo busy; exit 1; }}
echo $PPID > {lock}/holder; date +%s > {lock}/time; cat /proc/$PPID/exefile > {lock}/exe
echo "held $PPID"
if read x && [ "$x" = release ]; then mv {lock} {gone} && rm -rf {gone}; echo released; fi""")
        m = h.wait_for(r"^held (\d+)$", "out", 30)
        if not m:
            h.kill()
            h.finish()
            raise RuntimeError(f"could not hold the lock: {h.brief()}")
        return h, m[1]

    def sftp_holding(self, folder, prefix=False):
        """[(sftp-server pid, its connection's sshd-session monitor pid)] for each sftp-server with a file in folder (a
        physical path; with prefix, any path starting with it) open."""
        out = self.remote.out(f"""pidin -F '%a %e %n' | while read p pp n; do
case "$n" in */sftp-server) pidin -p $p fds 2>/dev/null | grep -q -F {shlex.quote(folder + ('' if prefix else '/'))} || continue
m=$(pidin -p $pp -F '%e' | tail -1); echo "$p $(echo $m)";; esac; done; true""")
        return [tuple(l.split()) for l in out.splitlines() if len(l.split()) == 2]

    def end_strays(self, strays):
        """Ends a killed tool's leftover sftp-server and its sshd-session monitor, only while the server's PID still
        runs sftp-server with the recorded monitor as its grandparent, and the monitor still runs sshd-session (PIDs
        are reused): nothing is signalled before both checks."""
        for sftp, monitor in strays:
            # pidin pads its columns with spaces: echo $s trims them
            self.remote.run(f"""s=$(pidin -p {sftp} -F '%e %n' | tail -1); s=$(echo $s)
case "$s" in *sftp-server) ;; *) exit 0;; esac
c=${{s%% *}}; m=$(pidin -p $c -F '%e' | tail -1); m=$(echo $m)
[ "$m" = {monitor} ] || exit 0
kill -TERM {sftp}
case "$(pidin -p {monitor} -F '%n' | tail -1)" in *sshd-session*) kill -TERM {monitor};; esac""")

    def stray_left(self):
        """Problems for leftover SSH processes of the test's: an sftp-server holding a file under its folders, or an
        sftp-server/sshd-session the killed-upload check recorded that still runs that program."""
        problems = [f"sftp-server {s} (sshd {m}) holds a file in {self.tmp_phys}/qclr-runtest*"
                    for s, m in self.sftp_holding(f"{self.tmp_phys}/qclr-runtest", prefix=True)]
        for sftp, monitor in self.strays:
            out = self.remote.out(f"pidin -p {sftp} -F '%n' | tail -1; pidin -p {monitor} -F '%n' | tail -1")
            if "sftp-server" in out or "sshd-session" in out:
                problems.append(f"the killed tool's sftp-server {sftp} or sshd-session {monitor} still runs: {out!r}")
        return problems

    def kill_ours(self):
        """SIGKILL to everything run from the test's own remote folders (runtimes, its sleep, the decoy)."""
        folders = [f"{ROOT}/runtimes/{n}" for n in self.ls(f"{ROOT}/runtimes") if qnx_procs.FOLDER.fullmatch(f"/{n}")]
        # a Tier 0 program runs its own executable, from its app folder (task 0017)
        folders += [f"{ROOT}/apps/{n}" for n in self.ls(f"{ROOT}/apps")
                    if n.endswith("-native") and qnx_procs.FOLDER.fullmatch(f"/{n}")]
        folders += [f"{ROOT}-bin", f"{ROOT}-decoy"]
        self.remote.run(qnx_procs.kill_from("KILL", *folders))

    def remove_remote(self):
        self.ramdisk_down()  # first: rm -rf must not meet a mounted file system
        names = " ".join([ROOT] + [f"{ROOT}-{s}" for s in SIBLINGS])
        return self.remote.run(f"rm -rf {names}; sync")

    def ramdisk_pids(self):
        """PIDs of the devb-loopback serving the test's own image (its fd= argument names it); no other instance."""
        out = self.remote.out("pidin -p devb-loopback arg 2>/dev/null")
        return [l.split()[0] for l in out.splitlines() if f"fd={RAMDISK_IMAGE}" in l and l.split()[0].isdigit()]

    def ramdisk_up(self, mkfs):
        """Makes the out-of-space check's RAM disk and returns its devb-loopback PID; raises Skip if the target can't."""
        if not self.remote.out("command -v devb-loopback").strip():
            raise Skip("the target has no devb-loopback for a RAM disk")
        self.ramdisk_down()  # one an interrupted run left
        tool, mnt = f"{ROOT}-bin/mkqnx6fs", self.ramdisk  # /dev/shmem can't execute
        self.remote.put(mkfs, tool)
        # devb-loopback's output is redirected, or ssh waits for the driver; qnx6 needs sync=ignore on a device
        # without a hardware sync (as tools/mono_libtests.py)
        # a /dev/qclrrt0 still there after ramdisk_down isn't the test's to use: exit 9
        rc, out, err = self.remote.run(
            f"[ ! -e /dev/{RAMDISK_DEV}0 ] || exit 9; chmod 700 {tool} && truncate -s {RAMDISK_MB}m {RAMDISK_IMAGE} && "
            f"devb-loopback loopback async,prefix={RAMDISK_DEV},fd={RAMDISK_IMAGE} </dev/null >/dev/null 2>&1 && "
            f"waitfor /dev/{RAMDISK_DEV}0 10 && {tool} -q /dev/{RAMDISK_DEV}0 && mkdir -m 700 -p {mnt} && "
            f"mount -t qnx6 -o sync=ignore /dev/{RAMDISK_DEV}0 {mnt} && mkdir -m 700 {mnt}/root && "
            f"echo [mounted]", timeout=120)
        if rc == 9:
            raise RuntimeError(f"/dev/{RAMDISK_DEV}0 exists, served by something other than the test's devb-loopback "
                               f"(fd={RAMDISK_IMAGE}): refusing to make the RAM disk")
        pids = self.ramdisk_pids()
        if "[mounted]" not in out or len(pids) != 1:
            self.ramdisk_down()
            raise RuntimeError(f"could not make the RAM disk (devb-loopback {pids}): {(out + err).strip()}")
        return pids[0]

    def ramdisk_down(self):
        """Unmounts the RAM disk and stops the test's devb-loopback by its PID, then removes its image."""
        pids = " ".join(self.ramdisk_pids())
        alive = f"[ -e /dev/{RAMDISK_DEV}0 ] || pidin -p devb-loopback arg 2>/dev/null | grep -q -F 'fd={RAMDISK_IMAGE}'"
        wait = f"i=0; while [ $i -lt 10 ] && {{ {alive}; }}; do sleep 1; i=$((i+1)); done"
        kill = f"kill {pids} 2>/dev/null; {wait}; {{ {alive}; }} && kill -9 {pids} 2>/dev/null; {wait}; " if pids else ""
        mnt = self.ramdisk
        # unmounted only when the test's device exists (stopping its devb-loopback removes the mount anyway)
        self.remote.run(f"[ -e /dev/{RAMDISK_DEV}0 ] && {{ umount {mnt} 2>/dev/null || umount -f {mnt} 2>/dev/null; }}; "
                        f"{kill}rm -f {RAMDISK_IMAGE}; rmdir {mnt} 2>/dev/null; true", timeout=120)

    @property
    def ramdisk(self):
        """The RAM disk's mount point, on the physical path: mounted at /tmp/..., QNX would register that literal path,
        and qclr-run's parent check would then meet /tmp itself, a symlink (lrwxrwxrwx)."""
        return f"{self.tmp_phys}/{RAMDISK.rsplit('/', 1)[1]}"

    # --- qclr-run command lines ------------------------------------------------------------------------------------

    def files(self, project, assembly, pdbx=False):
        out = self.projects / project / "bin" / "Debug" / NANO
        return [str(out / "mscorlib.pe"), str(out / f"{assembly}.pe")] + ([str(out / f"{assembly}.pdbx")] if pdbx else [])

    def run_args(self, app, *extra, interpreter=None, files=None):
        """qclr-run run for one of the CLI apps (ticker, longticker, sleeper)."""
        files = files or {"ticker": self.files("Ticker", "Ticker", True),
                          "longticker": self.files("LongTicker", "LongTicker"),
                          "sleeper": self.files("Sleeper", "Sleeper")}[app]
        return ["run", "--runtime", "nanoclr", "--app-name", app, "--interpreter", interpreter or self.interpreter,
                *extra, *files]

    def targets_variant(self, name, **changes):
        """A copy of the targets file with the target's fields changed; returns its path."""
        doc = json.loads(self.targets.read_text(encoding="utf-8"))
        for t in doc["targets"]:
            if t["name"] == TARGET:
                t.update(changes)
        path = self.work / f"targets-{name}.json"
        path.write_text(json.dumps(doc, indent=2), encoding="utf-8")
        return path


# --- setup -----------------------------------------------------------------------------------------------------------

def prepare_work(work):
    if work == REPO or REPO in work.parents:
        fail("--work must be outside the repository")
    for d in work.parents:  # MSBuild would import these into every fixture
        for f in ("Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"):
            if (d / f).exists():
                fail(f"{d / f} would be imported by the fixtures: use a --work elsewhere")
    if work.exists():
        if not work.is_dir() or (any(work.iterdir()) and not (work / MARKER_FILE).is_file()):
            fail(f"{work} exists and was not made by this tool: remove it or choose another --work")

        def writable(func, path, _):
            os.chmod(path, stat.S_IWRITE)
            func(path)
        shutil.rmtree(work, **({"onexc": writable} if sys.version_info >= (3, 12) else {"onerror": writable}))
    work.mkdir(parents=True)
    (work / MARKER_FILE).write_text("made by tools/qclr_run_test.py; emptied on each run\n", encoding="utf-8")
    for d in ("feed", "packages", "logs", "projects"):
        (work / d).mkdir()


def probe_target(ctx):
    """The target's architecture and physical /tmp; removes what an earlier run of this test left there."""
    rc, out, err = ctx.remote.run("uname -p; cd -P /tmp && pwd -P")
    lines = out.split()
    if rc or len(lines) < 2:
        fail(f"cannot reach {ctx.a.host}: {(out + err).strip()}")
    ctx.arch = "aarch64" if lines[0].startswith("aarch64") else "x86_64" if lines[0].startswith("x86_64") else None
    if ctx.arch is None:
        fail(f"unknown processor {lines[0]!r} from uname -p")
    ctx.tmp_phys = lines[1]
    ctx.phys = f"{ctx.tmp_phys}/{ROOT.rsplit('/', 1)[1]}"
    if ctx.remote.out(f"ls -d {ROOT} {ROOT}-* {RAMDISK_IMAGE} 2>/dev/null").strip() or ctx.ramdisk_pids():
        print(f"removing what an earlier run left on the target: {ROOT}*", flush=True)
        ctx.kill_ours()
        ctx.remove_remote()


def free_kib(ctx, path="/tmp"):
    fields = ctx.remote.out(f"df -k {path}").split()
    return int(fields[3]) if len(fields) >= 4 and fields[3].isdigit() else 0


def settled_free_kib(ctx, path, seconds=15):
    """df's free KiB once two readings a second apart agree: qnx6 frees deleted blocks some time after rm and sync."""
    last, deadline = None, time.monotonic() + seconds
    while time.monotonic() < deadline:
        ctx.remote.run("sync")
        now = free_kib(ctx, path)
        if now == last:
            return now
        last = now
        time.sleep(1)
    return last


def root_kib(ctx):
    """KiB the root holds (du -sk)."""
    fields = ctx.remote.out(f"du -sk {ctx.phys} 2>/dev/null").split()
    return int(fields[0]) if fields and fields[0].isdigit() else 0


def pack_sdk(ctx):
    ctx.version = "0.1.0-runtest." + time.strftime("%Y%m%d%H%M%S")
    r = ctx.run("pack-sdk", ["dotnet", "pack", str(sdk.SDK_PROJ), "-nologo", "-tl:off", "-nodeReuse:false", "-o",
                             str(ctx.feed), "-p:RestoreLockedMode=true",
                             f"-p:QClrMetadataProcessorDir={ctx.a.mdp}{os.sep}",
                             f"-p:QClrInterpreterBuild={ctx.interpreter}{os.sep}",
                             f"-p:NuspecOutputPath={ctx.work / 'pack-obj'}{os.sep}", f"-p:Version={ctx.version}"],
                cwd=REPO, env=ctx.pack_env)
    nupkg = ctx.feed / f"QClr.Sdk.{ctx.version}.nupkg"
    if r.rc or not nupkg.is_file():
        fail(f"dotnet pack of {sdk.SDK_PROJ} failed: {r.brief()}")
    # the CLI checks run the qclr-run the SDK carries, so both halves test one binary
    tool_dir = ctx.work / "qclr-run"
    with zipfile.ZipFile(nupkg) as z:
        for n in z.namelist():
            if n.startswith(sdk.RUN_IN_PACKAGE) and not n.endswith("/"):
                dest = tool_dir / n[len(sdk.RUN_IN_PACKAGE):]
                dest.parent.mkdir(parents=True, exist_ok=True)
                dest.write_bytes(z.read(n))
    ctx.tool = tool_dir / sdk.RUN_DLL
    if not ctx.tool.is_file():
        fail(f"{nupkg} has no {sdk.RUN_IN_PACKAGE}{sdk.RUN_DLL}")
    mscorlib = {f"lib/{NANO}/mscorlib.{e}": ctx.a.corelib / f"mscorlib.{e}" for e in ("dll", "pe", "pdbx")}
    # the stand-in CoreLibrary at the version the SDK references implicitly
    sdk.nupkg(ctx.feed, sdk.CORELIB_PKG, [sdk.dependencies([])], mscorlib, sdk.CORELIB_VERSION)
    sdk.nupkg(ctx.feed, sdk.META_PKG, [sdk.dependencies([sdk.CORELIB_PKG])], {})
    # empty stand-ins for the runtime packages a program's restore downloads (task 0024 step 3R): these checks set
    # QClrInterpreterBuild and QClrMonoRuntime, but a property left unset still downloads its package
    marker = ctx.work / "runtime-stand-in.txt"
    marker.write_text("stand-in for a runtime package in tools/qclr_run_test.py's feed\n", encoding="utf-8")
    for pid in (sdk.MONO_RUNTIME_PKG, sdk.NANOCLR_RUNTIME_PKG):
        sdk.nupkg(ctx.feed, pid, [], {"stand-in.txt": marker}, ctx.version)


def native_fixture(arch, name):
    return NATIVE_FIXTURES / arch / name


def native_project(ctx):
    """NativeProbe (net10.0): DllImport("qclra"). Its QClrNativeLibrary items are in ItemGroups selected by the
    NativeCase property (-p:NativeCase=...), so a case changes nothing that is compiled."""
    a, o = ctx.arch, other_arch(ctx.arch)

    def item(path, arch, name=None):
        return ("QClrNativeLibrary", {"Include": str(path), "Arch": arch, **({"TargetName": name} if name else {})})

    def plain(arch):
        return item(native_fixture(arch, "libqclra-plain.so.1"), arch, "libqclra.so")

    def b(arch):
        return item(native_fixture(arch, "libqclrb.so.1"), arch)
    cases = {"both": [plain(a), b(a), plain(o), b(o)],
             "aonly": [plain(a)],
             "userpath": [plain(a), ("QClrRunEnvironment", {"Include": "LD_LIBRARY_PATH", "Value": USERLIB})],
             "wrong": [item(native_fixture(o, "libqclrb.so.1"), a)],
             "other": [plain(o), b(o)],
             "exe": [item(native_fixture(a, "loadtest"), a)],
             "rpath": [item(native_fixture(a, "libqclra-rpath.so.1"), a, "libqclra.so"), b(a)],
             "linux": [plain(a), b(a), item(ctx.a.linux_lib, "x86_64", "libLinuxThing.so")]}
    sdk.write_project(ctx.projects / "NativeProbe", "NativeProbe", dict(OutputType="Exe", TargetFramework=NET),
                      [(f"'$(NativeCase)' == '{k}'", v) for k, v in cases.items()], {"Program.cs": NATIVE_APP_CS})


def other_arch(arch):
    return "aarch64" if arch == "x86_64" else "x86_64"


def write_projects(ctx):
    p = ctx.projects
    config = ET.Element("configuration")
    for section, extra in (("packageSources", {"local": str(ctx.feed)}), ("fallbackPackageFolders", {}),
                           ("auditSources", {})):
        s = ET.SubElement(config, section)
        ET.SubElement(s, "clear")
        for k, v in extra.items():
            ET.SubElement(s, "add", key=k, value=v)
    ET.SubElement(ET.SubElement(config, "config"), "add", key="globalPackagesFolder", value=str(ctx.work / "packages"))
    ET.indent(config)
    (p / "nuget.config").write_text(sdk.xml(config), encoding="utf-8")
    (p / "global.json").write_text(json.dumps({"msbuild-sdks": {"QClr.Sdk": ctx.version}}, indent=2) + "\n",
                                   encoding="utf-8")
    # outside the repository the SDK has no default interpreter build
    props = ET.Element("Project")
    group = ET.SubElement(props, "PropertyGroup")
    ET.SubElement(group, "QClrInterpreterBuild").text = ctx.interpreter + os.sep
    if ctx.a.mono_runtime:
        ET.SubElement(group, "QClrMonoRuntime").text = str(ctx.a.mono_runtime) + os.sep
    ET.indent(props)
    (p / "Directory.Build.props").write_text(ET.tostring(props, encoding="unicode") + "\n", encoding="utf-8")

    nano = dict(OutputType="Exe", TargetFramework=NANO, DefineConstants="$(DefineConstants);DEBUG")
    env_item = ("QClrRunEnvironment", {"Include": ENV_NAME, "Value": ENV_VALUE})
    bad_env = ("QClrRunEnvironment", {"Include": "A=1", "Value": "x", "Condition": "'$(QClrRunTestBadEnv)' == 'true'"})
    sdk.write_project(p / "Ticker", "Ticker", nano, [(None, [META_ITEM, env_item, bad_env])], {"Program.cs": TICKER_CS})
    sdk.write_project(p / "LongTicker", "LongTicker", nano, [(None, [META_ITEM])], {"Program.cs": LONG_TICKER_CS})
    sdk.write_project(p / "Sleeper", "Sleeper", nano, [(None, [META_ITEM])],
                      {"Program.cs": SLEEPER_CS % ("Sleeper", 60000)})
    sdk.write_project(p / "Decoy", "Decoy", nano, [(None, [META_ITEM])], {"Program.cs": SLEEPER_CS % ("Decoy", 1800000)})
    sdk.write_project(p / "Multi", "Multi", dict(OutputType="Exe", TargetFrameworks=f"{NANO};{NET}"),
                      [(sdk.NANOCLR_ONLY, [META_ITEM])], {"Program.cs": MULTI_CS})
    sdk.write_project(p / "QLib", "QLib", dict(TargetFramework=NANO), [(None, [META_ITEM])], {"Lib.cs": QLIB_CS})
    sdk.write_project(p / "Lib", "Lib", dict(TargetFramework=NET, ImplicitUsings="disable"), [],
                      {"Greeter.cs": LIB_CS}, sdk="Microsoft.NET.Sdk")
    sdk.write_project(p / "MonoApp", "MonoApp", dict(OutputType="Exe", TargetFramework=NET),
                      [(None, [("ProjectReference", {"Include": "..\\Lib\\Lib.csproj"}),
                               ("None", {"Include": "data\\settings.txt", "CopyToOutputDirectory": "PreserveNewest"}),
                               env_item, ("QClrRunEnvironment", {"Include": "LD_LIBRARY_PATH", "Value": EXTRA_LIBS})])],
                      {"Program.cs": MONO_APP_CS})
    (p / "MonoApp" / "data").mkdir()
    (p / "MonoApp" / "data" / "settings.txt").write_text("x=1", encoding="utf-8")
    native_project(ctx)
    for name in ("Ticker", "LongTicker", "Sleeper", "Decoy", "Multi", "MonoApp",
                 "NativeProbe"):  # QLib stays unbuilt (QCLR1048)
        r = ctx.dotnet(f"build-{name}", "build", name, "-nologo", "-tl:off", "-v:q")
        if r.rc:
            fail(f"building {name} failed: {r.brief(1500)}")


def make_interpreters(ctx):
    """Copies of the real build whose runner differs: by one byte (fake) and by PADDING bytes (padded)."""
    real = Path(ctx.interpreter.replace("{arch}", ctx.arch))
    for name, tail in (("fake", b"\0"), ("padded", b"\0" * PADDING)):
        folder = ctx.work / f"interp-{name}-{ctx.arch}"
        (folder / "bin").mkdir(parents=True)
        (folder / "lib").mkdir()
        (folder / "bin" / RUNNER).write_bytes((real / "bin" / RUNNER).read_bytes() + tail)
        shutil.copy(real / "lib" / "nanoFramework.nanoCLR.so", folder / "lib")
    ctx.fake = str(ctx.work / "interp-fake-{arch}")
    ctx.padded = str(ctx.work / "interp-padded-{arch}")


def start_decoy(ctx):
    """A runner outside the root, as nf_qnx_debug.py starts one in its own folder: qclr-run must never stop it."""
    real = Path(ctx.interpreter.replace("{arch}", ctx.arch))
    d = f"{ROOT}-decoy"
    out = ctx.projects / "Decoy" / "bin" / "Debug" / NANO
    ctx.remote.run(f"mkdir -m 700 {d} {d}/lib {ROOT}-bin && cp \"$(command -v sleep)\" {ROOT}-bin/sleep")
    for local, remote in ((real / "bin" / RUNNER, f"{d}/{RUNNER}"), (real / "lib" / "nanoFramework.nanoCLR.so",
                          f"{d}/lib/nanoFramework.nanoCLR.so"), (out / "mscorlib.pe", f"{d}/mscorlib.pe"),
                          (out / "Decoy.pe", f"{d}/Decoy.pe")):
        ctx.remote.put(local, remote)
    # a simple command in the background, so $! is the runner's own PID
    pid = ctx.remote.out(f"chmod 700 {d}/{RUNNER}; cd {d}; LD_LIBRARY_PATH={d}/lib {d}/{RUNNER} {d}/mscorlib.pe "
                         f"{d}/Decoy.pe </dev/null >/dev/null 2>&1 & echo $!").strip()
    time.sleep(1)
    exe = ctx.remote.out(f"tr -d '\\000' < /proc/{pid}/exefile 2>/dev/null").strip() if pid.isdigit() else ""
    if exe != f"{d}/{RUNNER}":
        fail(f"the decoy runner didn't start (pid {pid!r}, exefile {exe!r})")
    ctx.decoy_pid = pid


# --- targets and host keys ---------------------------------------------------------------------------------------------

def known_line(ctx):
    for line in ctx.a.known_hosts.read_text(encoding="utf-8").splitlines():
        f = line.split()
        if len(f) >= 3 and f[1] == "ssh-ed25519" and ctx.a.host in f[0].split(","):
            return line, f[2]
    fail(f"{ctx.a.known_hosts} has no plain '{ctx.a.host} ssh-ed25519' line to build the host-key checks from")


def add_args(ctx, name, known, *extra):
    return ["target", "add", name, "--host", ctx.a.host, "--identity", str(ctx.a.identity), "--known-hosts", str(known),
            "--root", ROOT, *extra]


def check_targets(ctx):
    shutil.copy(ctx.a.known_hosts, ctx.known)
    r = ctx.qclr("target-add", *add_args(ctx, TARGET, ctx.known))
    add_known = [] if r.rc == 0 and ctx.arch in r.out and ctx.targets.is_file() else [r.brief()]
    empty = ctx.work / "empty_known_hosts"
    empty.write_text("", encoding="utf-8")
    r = ctx.qclr("target-add-unknown", *add_args(ctx, "pinned", empty))
    fp = next((w.rstrip(",.") for w in r.err.split() if w.startswith("SHA256:")), None)
    unknown = [] if r.rc == 125 and fp and "--host-key" in r.err else [r.brief()]
    r = ctx.qclr("target-add-wrong", *add_args(ctx, "pinned", empty, "--host-key", "SHA256:AAAA"))
    wrong = [] if r.rc == 125 and "not SHA256:AAAA" in r.err and not empty.read_text() else [r.brief()]
    r = ctx.qclr("target-add-pinned", *add_args(ctx, "pinned", empty, "--host-key", fp or "SHA256:none"))
    recorded = empty.read_text(encoding="utf-8")
    pinned = [] if r.rc == 0 and ctx.a.host in recorded and "ssh-ed25519" in recorded else [r.brief(), f"known_hosts {recorded!r}"]
    r = ctx.qclr("target-list", "target", "list")
    lines = r.out.splitlines()
    listed = [] if r.rc == 0 and lines and lines[0].startswith(f"* {TARGET}") and any("pinned" in l for l in lines) \
        else [r.brief()]
    return add_known, unknown, wrong, pinned, listed


def check_hostkeys(ctx):
    """Each refused before anything exists on the target: the root isn't even created."""
    line, key = known_line(ctx)
    i = 60
    bad = key[:i] + ("A" if key[i] != "A" else "B") + key[i + 1:]
    files = {"changed": (f"{ctx.a.host} ssh-ed25519 {bad}\n", "DOES NOT MATCH"),
             "revoked": (f"{line}\n@revoked * ssh-ed25519 {key}\n", "REVOKES"),
             "unknown-host": ("", "has no key in")}
    results = []
    for name, (text, expect) in files.items():
        known = ctx.work / f"{name}_known_hosts"
        known.write_text(text, encoding="utf-8")
        r = ctx.qclr(f"hostkey-{name}", *ctx.run_args("ticker", "--targets-file",
                                                       str(ctx.targets_variant(name, knownHosts=str(known)))))
        problems = [] if r.rc == 125 and expect in r.err else [r.brief()]
        if ctx.remote.out(f"[ -e {ROOT} ] && echo exists").strip():
            problems.append(f"{ROOT} exists on the target after the refused run")
        results.append(problems)
    return tuple(results)


# --- runs ------------------------------------------------------------------------------------------------------------

def check_first_runs(ctx):
    r = ctx.qclr("run-first", *ctx.run_args("ticker", "-v"))
    m = re.search(r"uploaded runtime (nanoclr-\S+)", r.err)
    first = [] if r.rc == 0 and m and "3 of 3 files uploaded" in r.err else [r.brief()]
    ctx.real = m[1] if m else None
    if ctx.remote.out(f"cat {ROOT}/.qclr-root >/dev/null && echo marked").strip() != "marked":
        first.append(f"{ROOT} has no .qclr-root marker")
    r = ctx.qclr("run-filtered", *ctx.run_args("ticker"))
    filtered = [] if r.rc == 0 and r.lines == TICKER_LINES and r.err.strip() == "" else [r.brief()]
    r = ctx.qclr("run-rerun", *ctx.run_args("ticker", "-v"))
    rerun = [] if r.rc == 0 and "0 of 3 files uploaded" in r.err and "already on" in r.err \
        and "uploaded runtime" not in r.err else [r.brief()]
    return first, filtered, rerun


def check_ctrl_break(ctx):
    """LongTicker's ticks arrive 500 ms apart while it runs; Ctrl+Break then stops it."""
    p = ctx.qclr_live("run-ctrl-break", *ctx.run_args("longticker", "-v"))
    m = p.wait_for(STARTED.pattern, "err", 60)
    p.wait_for(r"^tick 7$", "out", 30)
    t_break = time.monotonic()
    p.brk()
    rc = p.finish(60)
    with p.cond:
        ticks = [t for t, l in p.lines["out"] if re.fullmatch(r"tick \d+", l)]
    gaps = [round((b - a) * 1000) for a, b in zip(ticks, ticks[1:])]
    # qclr-run once held the first lines back while it wrote run.pid and released the lock (first gaps of 330-440 ms
    # where plain ssh gives 500); it now copies output as soon as the PID line arrives (first gaps of 501 ms). The
    # first gap gets a tighter bound, so a 60-100 ms return of that delay fails.
    live = [] if len(gaps) >= 6 and abs(gaps[0] - 500) <= FIRST_GAP_TOLERANCE and \
        all(abs(g - 500) <= 100 for g in gaps[1:]) else \
        [f"tick gaps {gaps} ms, expected 500 +- {FIRST_GAP_TOLERANCE} for the first, +- 100 after ({p.brief()})"]
    print(f"[RUN] measure runs/first-line-delay: {500 - gaps[0] if gaps else '?'} ms (first tick gap {gaps[:1]} ms)",
          flush=True)
    # the tool exits 130 only once it has seen the program gone, so its exit bounds the program's end
    seconds = p.ended - t_break
    stop = [] if rc == 130 and m else [p.brief()]
    if m and ctx.remote.alive(m[1]):
        stop.append(f"pid {m[1]} still alive after the tool exited")
    if seconds > 1:
        stop.append(f"the tool took {seconds:.1f}s to exit after Ctrl+Break, not within 1 s")
    print(f"  Ctrl+Break: tool exited {seconds:.2f}s after the break; tick gaps {gaps} ms", flush=True)
    return live, stop + ctx.leftovers()


def check_replace(ctx):
    """A newer run of an app replaces the older one, which exits 143. The newer starts once the older's PID is known."""
    a = ctx.qclr_live("run-replace-older", *ctx.run_args("longticker", "-v"))
    ma = a.wait_for(STARTED.pattern, "err", 60)
    if not ma:
        a.kill()
        a.finish()
        return [f"the first run didn't start: {a.brief()}"]
    b = ctx.qclr_live("run-replace-newer", *ctx.run_args("longticker", "-v"))
    rc_a = a.finish(60)
    mb = b.wait_for(STARTED.pattern, "err", 60)
    b.wait_for(r"^tick 1$", "out", 30)
    b.brk()
    rc_b = b.finish(60)
    problems = [] if rc_a == 143 and rc_b == 130 and mb and \
        re.search(rf"stopping the previous run of longticker on {TARGET} \(pid {ma[1]}\)", b.text("err")) \
        else [f"older {a.brief()}", f"newer {b.brief()}"]
    if ctx.remote.alive(ma[1]):
        problems.append(f"the older run's pid {ma[1]} is alive")
    return problems + ctx.leftovers()


def check_killed(ctx):
    """A killed tool: a chatty program dies on its next write; a silent one is left, and the next run stops it."""
    k = ctx.qclr_live("run-killed-chatty", *ctx.run_args("longticker", "-v"))
    m = k.wait_for(STARTED.pattern, "err", 60)
    k.wait_for(r"^tick 2$", "out", 30)
    k.kill()
    k.finish()
    chatty = [] if m and ctx.remote.gone_within(m[1], 5) else [f"pid {m and m[1]} still alive 5 s after its tool was "
                                                               f"killed ({k.brief()})"]
    chatty += ctx.leftovers()
    k = ctx.qclr_live("run-killed-silent", *ctx.run_args("sleeper", "-v"))
    m = k.wait_for(STARTED.pattern, "err", 60)
    k.kill()
    k.finish()
    time.sleep(2)
    left = bool(m) and ctx.remote.alive(m[1])
    r = ctx.qclr_live("run-after-killed", *ctx.run_args("sleeper", "-v"))
    m2 = r.wait_for(STARTED.pattern, "err", 60)
    r.brk()
    rc = r.finish(60)
    silent = [] if left and m2 and rc == 130 and \
        re.search(rf"stopping the previous run of sleeper on {TARGET} \(pid {m[1]}\)", r.text("err")) \
        else [f"left={left} {r.brief()}"]
    if m and ctx.remote.alive(m[1]):
        silent.append(f"the killed tool's program, pid {m[1]}, is alive")
    return chatty, silent + ctx.leftovers()


def check_reused_pid(ctx):
    """run.pid naming a live PID that now runs another program: the run goes ahead and leaves that process alone."""
    pid = ctx.start_sleep()
    app = f"{ctx.phys}/apps/ticker-nanoclr"
    ctx.remote.run(f"printf '%s\\n' {pid} {ctx.phys}/runtimes/{ctx.real}/{RUNNER} {app} > {app}/run.pid")
    r = ctx.qclr("run-reused-pid", *ctx.run_args("ticker"))
    survived = ctx.remote.alive(pid)
    ctx.remote.run(f"kill -KILL {pid}")
    return [] if r.rc == 0 and survived and "previous" not in r.err else [f"survived={survived} {r.brief()}"]


# --- locks -----------------------------------------------------------------------------------------------------------

def check_stale_locks(ctx):
    ctx.make_lock(ctx.dead_pid())
    r = ctx.qclr("lock-stale-dead", *ctx.run_args("ticker"))
    dead = [] if r.rc == 0 and "taking over a stale lock" in r.err and "is gone" in r.err else [r.brief()]
    pid = ctx.start_sleep()
    sshd = ctx.remote.out("tr -d '\\000' < /proc/$PPID/exefile").strip()
    ctx.make_lock(pid, "cat /proc/$PPID/exefile")
    r = ctx.qclr("lock-stale-recycled", *ctx.run_args("ticker"))
    ctx.remote.run(f"kill -KILL {pid}")
    recycled = [] if r.rc == 0 and f"PID {pid} now runs" in r.err and f"not {sshd}" in r.err else [r.brief()]
    return dead, recycled


def check_live_lock(ctx):
    """One held lock: a run waits about 60 s and fails naming its holder; once the holder's connection drops, the
    next run takes it over without waiting."""
    holder, sshd = ctx.hold_lock("lock-holder-1")
    t0 = time.monotonic()
    r = ctx.qclr("lock-live-wait", *ctx.run_args("ticker"), timeout=180)
    waited = time.monotonic() - t0
    live = [] if r.rc == 125 and "is locked by another run" in r.err and f"sshd {sshd}" in r.err and 58 < waited < 90 \
        else [f"waited {waited:.0f}s, {r.brief()}"]
    print(f"  a run waited {waited:.1f}s for the held lock", flush=True)
    holder.kill()
    holder.finish()
    time.sleep(1)  # the holder's sshd-session exits when its connection drops
    r = ctx.qclr("lock-holder-gone", *ctx.run_args("ticker", "-v"))
    gone = [] if r.rc == 0 and "taking over a stale lock" in r.err and f"sshd {sshd}, is gone" in r.err and \
        "waiting for the lock" not in r.err else [r.brief()]
    return live, gone


def check_contention(ctx):
    """Two runs started while the lock is held both wait; released, both run."""
    holder, sshd = ctx.hold_lock("lock-holder-2")
    a = ctx.qclr_live("lock-contention-a", *ctx.run_args("ticker", "-v"))
    b = ctx.qclr_live("lock-contention-b", *ctx.run_args("longticker", "-v"))
    waits = [bool(p.wait_for(f"waiting for the lock on {TARGET}, held by sshd {sshd}", "err", 30)) for p in (a, b)]
    holder.send("release\n")
    released = bool(holder.wait_for("^released$", "out", 30))
    holder.finish(30)
    rc_a = a.finish(120)
    ran_b = bool(b.wait_for(r"^tick 1$", "out", 90))
    b.brk()
    rc_b = b.finish(60)
    problems = [] if all(waits) and released and rc_a == 0 and "ticker done" in a.text("out") and ran_b and rc_b == 130 \
        else [f"waited {waits}, released {released}", f"a {a.brief()}", f"b {b.brief()}"]
    return problems + ctx.leftovers()


def check_same_app(ctx):
    """Two runs of one app started together: made deterministic by starting both while the lock is held, so both are
    waiting when it is released. Whichever takes it first starts; the other then takes it and replaces that run, which
    exits 143. Either order passes."""
    holder, sshd = ctx.hold_lock("lock-holder-3")
    runs = [ctx.qclr_live(f"lock-same-app-{n}", *ctx.run_args("longticker", "-v")) for n in "ab"]
    waits = [bool(p.wait_for(f"waiting for the lock on {TARGET}, held by sshd {sshd}", "err", 30)) for p in runs]
    holder.send("release\n")
    released = bool(holder.wait_for("^released$", "out", 30))
    holder.finish(30)
    stopping = rf"stopping the previous run of longticker on {TARGET} \(pid (\d+)\)"
    deadline, newer = time.monotonic() + 90, None
    while newer is None and time.monotonic() < deadline:
        newer = next((p for p in runs if p.wait_for(stopping, "err", 0.5)), None)
    older = next((p for p in runs if p is not newer), None) if newer else None
    m_old = older.wait_for(STARTED.pattern, "err", 5) if older else None
    m_stop = newer.wait_for(stopping, "err", 1) if newer else None
    rc_old = older.finish(60) if older else None
    m_new = newer.wait_for(STARTED.pattern, "err", 60) if newer else None
    for p in runs:
        if p.rc is None and p in ctx.live:
            p.brk()
            p.finish(60)
    replaced = bool(m_old and m_stop and m_stop[1] == m_old[1])
    problems = [] if all(waits) and released and replaced and rc_old == 143 and m_new and newer.rc == 130 and \
        not older.wait_for(stopping, "err", 0) else \
        [f"waited {waits}, released {released}, replaced {replaced}"] + [p.brief() for p in runs]
    return problems + ctx.leftovers()


def check_unlock(ctx):
    ctx.make_lock(ctx.dead_pid())
    r = ctx.qclr("unlock", "unlock", TARGET)
    r2 = ctx.qclr("unlock-again", "unlock", TARGET)
    return [] if r.rc == 0 and f"removed the lock on {TARGET}" in r.out and not ctx.lock_exists() and r2.rc == 0 and \
        f"{TARGET} is not locked" in r2.out else [r.brief(), r2.brief()]


# --- qclr-run's own errors -------------------------------------------------------------------------------------------

def check_errors(ctx):
    def coded(r, code):
        return [] if r.rc == 125 and f"qclr-run : error {code}:" in r.err else [r.brief()]
    nowhere = str(ctx.work / "nowhere" / "{arch}")
    return (coded(ctx.qclr("error-args", *ctx.run_args("ticker"), "--", "x"), "QCLR1043"),
            coded(ctx.qclr("error-env-name", *ctx.run_args("ticker", "--env", "BAD-NAME=1")), "QCLR1043"),
            coded(ctx.qclr("error-interpreter", *ctx.run_args("ticker", interpreter=nowhere)), "QCLR1042"),
            coded(ctx.qclr("error-target", *ctx.run_args("ticker", "--target", "nope")), "QCLR1044"),
            coded(ctx.qclr("error-no-target", *ctx.run_args("ticker"),
                           env={**ctx.env, "QCLR_TARGETS_FILE": str(ctx.work / "none.json")}), "QCLR1040"))


def check_roots(ctx):
    d = {s: f"{ROOT}-{s}" for s in SIBLINGS}
    ctx.remote.run(f"mkdir -m 700 {d['linked']} && ln -s {d['linked']} {d['link']}; "
                   f"mkdir -m 770 {d['gw']}; mkdir -m 700 {d['own']} && chown 100 {d['own']}; "
                   f"mkdir -m 700 {d['full']} && echo data > {d['full']}/precious")

    def empty(folder):
        listed = ctx.ls(folder, hidden=True)
        return [] if not listed else [f"{folder} now holds {sorted(listed)}"]

    def refused(label, root, expect, command="run"):
        args = ctx.run_args("ticker") if command == "run" else ["clean", TARGET, "--all"]
        r = ctx.qclr(f"root-{label}", *args, "--targets-file", str(ctx.targets_variant(label, root=root)))
        return [] if r.rc == 125 and expect in r.err else [r.brief()]
    results = (refused("symlink", d["link"], "is a symlink") + empty(d["linked"]),
               refused("gw", d["gw"], "writable by group or others") + empty(d["gw"]),
               refused("own", d["own"], "owned by uid 100") + empty(d["own"]),
               refused("unmarked", d["full"], "isn't the tool's folder; choose another --root", "clean"),
               refused("slash", "/", "'/' can't be used; choose another --root", "clean"))
    full = ctx.ls(d["full"], hidden=True)
    precious = ctx.remote.out(f"cat {d['full']}/precious").strip()
    if full != {"precious"} or precious != "data":
        results[3].append(f"the unmarked folder changed: {sorted(full)}, precious {precious!r}")
    ctx.remote.run(" ".join(["rm -rf"] + [d[s] for s in ("link", "linked", "gw", "own", "full")]) + "; sync")
    return results


# --- updates ---------------------------------------------------------------------------------------------------------

def check_changed_file(ctx):
    files = ctx.files("Ticker", "Ticker", True)
    changed = ctx.work / "changed" / "Ticker.pdbx"
    changed.parent.mkdir()
    changed.write_bytes(Path(files[2]).read_bytes() + b"\n")
    r = ctx.qclr("update-changed-file", *ctx.run_args("ticker", "-v", files=files[:2] + [f"{changed}|Ticker.pdbx"]))
    size = ctx.remote.out(f"ls -ln {ROOT}/apps/ticker-nanoclr/Ticker.pdbx").split()
    remote = int(size[4]) if len(size) > 4 and size[4].isdigit() else None
    return [] if r.rc == 0 and "1 of 3 files uploaded" in r.err and remote == changed.stat().st_size \
        else [f"remote size {remote}, local {changed.stat().st_size}", r.brief()]


def check_out_of_space(ctx):
    """On a RAM disk of the test's own (RAMDISK_MB, the root of SMALL_TARGET), a filler leaves 2 MiB: the padded
    runtime's upload fails, naming df's figures. The target's own file systems are never filled: the filler refuses
    more than FILL_LIMIT, and its dd runs under timeout -s KILL."""
    if not ctx.a.sdp:
        raise Skip("no --sdp: the RAM disk is formatted with the SDP's mkqnx6fs")
    mkfs = ctx.a.sdp / "target" / "qnx" / {"x86_64": "x86_64", "aarch64": "aarch64le"}[ctx.arch] / "sbin" / "mkqnx6fs"
    if not mkfs.is_file():
        raise Skip(f"no {mkfs}")
    try:
        ctx.ramdisk_up(mkfs)
        mnt = ctx.ramdisk
        root = f"{mnt}/root"
        doc = json.loads(ctx.targets.read_text(encoding="utf-8"))
        main = next(t for t in doc["targets"] if t["name"] == TARGET)
        doc["targets"] = [t for t in doc["targets"] if t["name"] != SMALL_TARGET] + \
            [{**main, "name": SMALL_TARGET, "root": root, "default": False}]
        ctx.targets.write_text(json.dumps(doc, indent=2), encoding="utf-8")
        # The filler only ever goes on the RAM disk, in a folder made after the mount: df of the mount point itself also
        # lists the /data folder under it (QNX unions them), while df of that folder must show the RAM disk alone. It
        # fills no more than FILL_LIMIT.
        fill = f"{mnt}/fill"
        df_lines = ctx.remote.out(f"mkdir -m 700 {fill} && df -k {fill}").splitlines()
        df_line = df_lines[0].split() if len(df_lines) == 1 else []
        free = int(df_line[3]) if len(df_line) > 3 and df_line[3].isdigit() else 0
        if not df_line or df_line[0] != f"/dev/{RAMDISK_DEV}0" or not 0 < free <= FILL_LIMIT:
            return [f"refusing to fill {fill}: df shows {df_lines!r}, not /dev/{RAMDISK_DEV}0 alone with at most "
                    f"{FILL_LIMIT} KiB free"]
        ctx.remote.run(f"timeout -s KILL 60 dd if=/dev/zero of={fill}/filler bs=1024 count={max(free - 2048, 0)} "
                       f"2>/dev/null; sync", timeout=90)
        left = free_kib(ctx, root)
        r = ctx.qclr("update-out-of-space", *ctx.run_args("ticker", "-v", "--target", SMALL_TARGET,
                                                          interpreter=ctx.padded))
    finally:
        ctx.ramdisk_down()
    problems = [] if left * 1024 < PADDING else [f"the filler left {left} KiB free"]
    df = [l for l in r.err.splitlines() if DF_LINE.search(l)]
    if ctx.ramdisk_pids() or ctx.remote.out(f"[ -e {RAMDISK_IMAGE} ] || [ -e {ctx.ramdisk} ] && echo left").strip():
        problems.append(f"the RAM disk ({ctx.ramdisk}, {RAMDISK_IMAGE}, devb-loopback) wasn't removed")
    return problems + ([] if r.rc == 125 and f"uploading to {SMALL_TARGET} failed" in r.err and df else [r.brief()])


def check_killed_upload(ctx):
    """A tool killed while it uploads the padded runtime; rerun at once, the next run takes the stale lock over
    without waiting, discards the .part folder and ends with that runtime whole. Leftover .part files that a process
    still holds open are truncated before they are deleted, so the target's free space comes back: a 4 MiB file in a
    planted .part folder, held open by the test's sleep, and the killed tool's own .part file when its sftp-server
    outlives the connection (it doesn't always)."""
    runtimes = f"{ctx.phys}/runtimes"
    held = f"{runtimes}/.runtest-held.{uuid.uuid4().hex}.part"  # qclr-run's own .<name>.<32 chars>.part form
    holder = ctx.remote.out(f"mkdir -p {held} && dd if=/dev/zero of={held}/file bs=1024 count=4096 2>/dev/null && "
                            f"sync; {ROOT}-bin/sleep 600 >> {held}/file 2>/dev/null </dev/null & echo $!").strip()
    # free + what the root holds stays the same, whatever is uploaded, pruned or deleted in it, unless something keeps
    # the blocks of a deleted file: the planted held file, or the killed tool's .part when its sftp-server lingers
    before = settled_free_kib(ctx, ROOT) + root_kib(ctx)
    # The runtime's .part folder holds the runner at its top (the padded 12 MiB file, uploaded first): the kill comes
    # as soon as it has bytes on the target, so even a fast link can't finish the upload first
    watcher = ctx.held("update-upload-watcher", f"""old=$(ls -d {runtimes}/.*.part 2>/dev/null); echo ready
i=0; while [ $i -lt 1200 ]; do
for d in {runtimes}/.*.part; do [ -d "$d" ] || continue; echo "$old" | grep -qx "$d" && continue
[ -s "$d/{RUNNER}" ] && {{ echo "part $d"; exit 0; }}; done
sleep 0.05; i=$((i+1)); done; echo timeout""")
    problems = []
    if not watcher.wait_for("^ready$", "out", 30):
        problems.append(f"the watcher didn't start: {watcher.brief()}")
    k = ctx.qclr_live("update-killed-upload", *ctx.run_args("ticker", "-v", interpreter=ctx.padded))
    m = watcher.wait_for(r"^part (\S+)$", "out", 90)
    k.kill()
    k.finish()
    watcher.finish(30)
    part = m[1] if m else None
    if not part or ctx.remote.out(f"[ -d {part} ] && echo yes").strip() != "yes":
        problems.append(f"no .part folder left mid-upload (watcher {watcher.brief()}, tool {k.brief()})")
    if "uploaded runtime" in k.text("err"):
        problems.append("the killed tool finished its upload first")
    # The killed tool's SFTP connection: its sftp-server should exit with the connection. Sometimes (2 runs in 4 on
    # the QEMU guest, 2026-12-04) sshd never sees the connection drop (ClientAliveInterval 0), and the sftp-server
    # keeps the .part file open, so deleting it alone wouldn't free its blocks. It is left alone until the rerun has
    # cleared the .part folder, then ended with its sshd-session (this test's own connection's).
    strays, deadline = [], time.monotonic() + 5
    while part and (strays := ctx.sftp_holding(part)) and time.monotonic() < deadline:
        time.sleep(0.5)
    print(f"[RUN] measure updates/killed-upload-sftp-left: {len(strays)} sftp-server(s) of the killed tool still "
          f"held its .part file 5 s after the kill{f' (pid, sshd monitor) {strays}' if strays else ''}", flush=True)
    ctx.strays += strays
    time.sleep(1)  # the killed tool's sshd-session exits when its connection drops
    try:
        r = ctx.qclr("update-after-killed", *ctx.run_args("ticker", "-v", interpreter=ctx.padded))
        m = re.search(r"uploaded runtime (nanoclr-\S+)", r.err)
        ctx.padded_name = m[1] if m else None
        now = ctx.runtimes(hidden=True)
        runner = Path(ctx.padded.replace("{arch}", ctx.arch)) / "bin" / RUNNER
        size = ctx.remote.out(f"ls -ln {runtimes}/{ctx.padded_name}/{RUNNER}").split() if m else []
        if not (r.rc == 0 and "ticker done" in r.lines and "taking over a stale lock" in r.err and m
                and "waiting for the lock" not in r.err):
            problems.append(r.brief())
        if m and now != {ctx.padded_name}:
            problems.append(f"runtimes {sorted(now)}, expected only {ctx.padded_name}")
        if m and (len(size) < 5 or size[4] != str(runner.stat().st_size)):
            problems.append(f"the runner on the target is {size[4:5]} bytes, not {runner.stat().st_size}")
        # with the held files' blocks freed, free + the root's du is what it was (qnx6 frees lazily)
        deadline = time.monotonic() + 10
        while abs((after := free_kib(ctx, ROOT) + root_kib(ctx)) - before) > SPACE_MARGIN and \
                time.monotonic() < deadline:
            ctx.remote.run("sync")
            time.sleep(1)
        print(f"[RUN] measure updates/killed-upload-space: free + the root's du {after} KiB after the rerun, {before} "
              f"before the killed upload", flush=True)
        if abs(after - before) > SPACE_MARGIN:
            problems.append(f"free + the root's du is {after} KiB after the rerun, {before} before (+- {SPACE_MARGIN}):"
                            f" a held .part file's blocks weren't freed")
        if ctx.remote.out(f"[ -e {held} ] && echo exists").strip():
            problems.append(f"the planted {held} is still there")
    finally:
        ctx.remote.run(f"kill -KILL {holder}" if holder.isdigit() else "true")
        ctx.end_strays(strays)
    if not holder.isdigit():
        problems.append(f"the planted .part file's holder didn't start: {holder!r}")
    return problems + ctx.leftovers()


def check_prune_back(ctx):
    r = ctx.qclr("update-prune-back", *ctx.run_args("ticker", "-v"))
    now = ctx.runtimes()
    return [] if r.rc == 0 and f"deleted unused runtime {ctx.padded_name}" in r.err and now == {ctx.real} \
        else [f"runtimes {sorted(now)}, expected {{{ctx.real}}}", r.brief()]


# --- the SDK ---------------------------------------------------------------------------------------------------------

def deploy_folder(r):
    m = DEPLOYED.search(r.out)
    return (m[2], m[3]) if m else (None, None)


def deployed_line(ctx, folder):
    return [d for d in ctx.deployed() if d[1] == folder]


def check_sdk_runs(ctx):
    r = ctx.dotnet("sdk-run", "run", "--project", "Ticker", f"-p:QClrTarget={TARGET}")
    run = [] if r.rc == 0 and r.lines[-5:] == TICKER_LINES else [r.brief()]
    rsp = ctx.projects / "Ticker" / "obj" / "Debug" / NANO / "qclr-run.rsp"
    lines = rsp.read_text(encoding="utf-8").split("\n") if rsp.is_file() else []
    rsp_env = [] if f"{ENV_NAME}={ENV_VALUE}" in lines else [f"no '{ENV_NAME}={ENV_VALUE}' line in {rsp}: {lines}"]
    r = ctx.dotnet("sdk-verbose", "run", "--project", "Ticker", "-p:QClrRunVerbose=true")
    verbose = [] if r.rc == 0 and "Ready." in r.out and "[qclr-run]" in r.err else [r.brief()]
    return run, rsp_env, verbose


def check_sdk_deploy(ctx):
    r = ctx.dotnet("sdk-deploy", "build", "Ticker", "-t:QClrDeploy", "-nologo")
    folder, script = deploy_folder(r)
    ctx.ticker_folder = folder
    out = ctx.remote.out(f"{script} 2>&1") if script else ""
    deploy = [] if r.rc == 0 and script == f"{folder}/run.sh" and "ticker done" in out and "tick 1" in out \
        else [r.brief(), f"run.sh printed {out[-300:]!r}"]
    text = ctx.remote.out(f"cat {script}") if script else ""
    env = [] if f"{ENV_NAME}={sh_quote(ENV_VALUE)}" in text else [f"run.sh: {text!r}"]
    once = deployed_line(ctx, folder)
    r2 = ctx.dotnet("sdk-redeploy", "build", "Ticker", "-t:QClrDeploy", "-nologo")
    twice = deployed_line(ctx, folder)
    deployed = [] if r2.rc == 0 and len(once) == 1 and len(twice) == 1 else [f"deployed lines {once} then {twice}",
                                                                             r2.brief()]
    return deploy, env, deployed


def check_clean_runtimes(ctx):
    """clean --runtimes deletes a runtime nothing uses and keeps the one the deployed app's run.sh names."""
    r = ctx.qclr("sdk-fake-runtime", *ctx.run_args("ticker", "-v", interpreter=ctx.fake))
    m = re.search(r"uploaded runtime (nanoclr-\S+)", r.err)
    fake = m[1] if m else None
    c = ctx.qclr("sdk-clean-runtimes", "clean", TARGET, "--runtimes")
    now = ctx.runtimes()
    out = ctx.remote.out(f"{ctx.ticker_folder}/run.sh 2>&1") if ctx.ticker_folder else ""
    return [] if r.rc == 0 and fake and c.rc == 0 and f"deleted runtime {fake}" in c.out and now == {ctx.real} and \
        "ticker done" in out else [f"runtimes {sorted(now)}, run.sh {out[-200:]!r}", r.brief(), c.brief()]


def check_deploy_dir(ctx):
    dd = f"{ROOT}-dd"
    r = ctx.dotnet("sdk-deploy-dir", "build", "Multi", "-t:QClrDeploy", "-f", NANO, f"-p:QClrDeployDir={dd}", "-nologo")
    folder, script = deploy_folder(r)
    out = ctx.remote.out(f"{dd}/run.sh 2>&1")
    deploy_dir = [] if r.rc == 0 and folder == f"{ctx.tmp_phys}/{dd.rsplit('/', 1)[1]}" and \
        "multi on nanoCLR" in out else [r.brief(), f"run.sh printed {out[-300:]!r}"]
    inside = f"{ROOT}/apps/inside"
    r = ctx.dotnet("sdk-deploy-dir-inside", "build", "Ticker", "-t:QClrDeploy", f"-p:QClrDeployDir={inside}", "-nologo")
    made = ctx.remote.out(f"[ -e {inside} ] && echo exists").strip()
    inside_ = [] if r.rc != 0 and "inside the target's QCLR root" in r.out and not made else [r.brief(), f"made={made}"]
    # a non-empty folder that isn't the tool's: refused, with the advice naming QClrDeployDir, and left as it was
    full = f"{ROOT}-full"
    ctx.remote.run(f"mkdir -m 700 -p {full} && echo data > {full}/precious")
    r = ctx.dotnet("sdk-deploy-dir-unmarked", "build", "Ticker", "-t:QClrDeploy", f"-p:QClrDeployDir={full}", "-nologo")
    listed = ctx.ls(full, hidden=True)
    if not (r.rc != 0 and "isn't the tool's folder; choose another QClrDeployDir" in r.out and listed == {"precious"}):
        inside_ += [f"{full} now holds {sorted(listed)}", r.brief()]
    ctx.remote.run(f"rm -rf {full}; sync")
    return deploy_dir, inside_


def check_deploy_dir_user_part(ctx):
    """A redeploy to a QClrDeployDir clears only qclr-run's own leftovers (.<name>.<32 hex>.part files), in the
    folder and its real subfolders, and never follows a symlink:
    - kept: a user's .mine.part folder and .notes.part file, contents intact;
    - cleared: a tool-form leftover at the top and one in a data/ subfolder;
    - a tool-form leftover that is a symlink to a victim file outside the folder: the link goes, the victim stays;
    - a symlinked subfolder pointing at a folder outside holding a tool-form leftover: not followed, so that stays."""
    dd, victim = f"{ROOT}-dd", f"{ROOT}-victim"
    tool_part, sub_part = (f"{dd}/.Multi.pe.{uuid.uuid4().hex}.part", f"{dd}/data/.settings.txt.{uuid.uuid4().hex}.part")
    link_part, outside_part = f"{dd}/.mscorlib.pe.{uuid.uuid4().hex}.part", f"{victim}/dir/.x.{uuid.uuid4().hex}.part"
    victim_text = "victim data, not qclr-run's\n" * 100
    ctx.remote.run(f"mkdir -p {dd}/.mine.part {dd}/data && echo 'user data' > {dd}/.mine.part/keep && "
                   f"echo notes > {dd}/.notes.part && echo leftover > {tool_part} && echo leftover > {sub_part}")
    ctx.remote.put_text(f"{victim}/victim.txt", victim_text, folders=[victim, f"{victim}/dir"])
    ctx.remote.run(f"echo outside > {outside_part} && ln -s {victim}/victim.txt {link_part} && "
                   f"ln -s {victim}/dir {dd}/linkdir; sync")
    r = ctx.dotnet("sdk-deploy-dir-user-part", "build", "Multi", "-t:QClrDeploy", "-f", NANO,
                   f"-p:QClrDeployDir={dd}", "-nologo")
    state = ctx.remote.out(f"""cat {dd}/.mine.part/keep {dd}/.notes.part
for f in {tool_part} {sub_part} {outside_part}; do [ -e "$f" ] && echo "exists ${{f##*/}}" || echo "gone ${{f##*/}}"; done
[ -L {link_part} ] || [ -e {link_part} ] && echo "link kept" || echo "link gone"
cat {outside_part} 2>/dev/null""").splitlines()
    want = ["user data", "notes", f"gone {tool_part.rsplit('/', 1)[1]}", f"gone {sub_part.rsplit('/', 1)[1]}",
            f"exists {outside_part.rsplit('/', 1)[1]}", "link gone", "outside"]
    problems = [] if r.rc == 0 and state == want else [f"after the redeploy {state}, expected {want}", r.brief()]
    after = ctx.remote.out(f"cat {victim}/victim.txt")
    if after != victim_text:
        problems.append(f"the victim file changed: {len(after)} bytes, not {len(victim_text)}")
    out = ctx.remote.out(f"{dd}/run.sh 2>&1")
    if "multi on nanoCLR" not in out:
        problems.append(f"run.sh printed {out[-200:]!r}")
    ctx.remote.run(f"rm -f {dd}/linkdir; rm -rf {victim}; sync")
    return problems


def check_sdk_redeploys(ctx):
    """A redeploy with another interpreter moves run.sh and the deployed line to the new runtime; dotnet run then
    moves them back. Nothing unused is left either time."""
    folder = ctx.ticker_folder

    def state():
        line = deployed_line(ctx, folder)
        return (line[0][0] if len(line) == 1 else None), ctx.remote.out(f"cat {folder}/run.sh"), ctx.runtimes(), \
            {d[0] for d in ctx.deployed()}
    r = ctx.dotnet("sdk-redeploy-interpreter", "build", "Ticker", "-t:QClrDeploy",
                   f"-p:QClrInterpreterBuild={ctx.fake}{os.sep}", "-nologo")
    rt, script, names, refs = state()
    out = ctx.remote.out(f"{folder}/run.sh 2>&1")
    redeploy = [] if r.rc == 0 and rt and rt != ctx.real and f"/runtimes/{rt}/" in script and names <= refs and \
        "ticker done" in out else [f"line {rt}, runtimes {sorted(names)}, referenced {sorted(refs)}", r.brief()]
    r = ctx.dotnet("sdk-run-rewrites", "run", "--project", "Ticker")
    rt2, script, names, refs = state()
    rewrites = [] if r.rc == 0 and rt2 == ctx.real and f"/runtimes/{rt2}/" in script and names <= refs and \
        rt not in names else [f"line {rt2}, runtimes {sorted(names)}, referenced {sorted(refs)}", r.brief()]
    return redeploy, rewrites


def check_sdk_misc(ctx):
    r = ctx.dotnet("sdk-multi-nano", "run", "--project", "Multi", "-f", NANO)
    multi = [] if r.rc == 0 and r.lines[-1:] == ["multi on nanoCLR"] else [r.brief()]
    r = ctx.dotnet("sdk-run-local", "run", "--project", "Multi", "-f", NET, "-p:QClrRunLocal=true")
    local = [] if r.rc == 0 and r.lines[-1:] == ["multi on Mono"] and "qclr-run" not in r.text else [r.brief()]
    return multi, local


def check_changed_source(ctx):
    """A one-line change: of the deploy set (the rsp's <local>|<relative> lines), only the files whose bytes changed
    are uploaded, the .pe among them."""
    rsp = ctx.projects / "Ticker" / "obj" / "Debug" / NANO / "qclr-run.rsp"
    deploy = [l.split("|", 1)[0] for l in rsp.read_text(encoding="utf-8").splitlines() if "|" in l]
    before = {f: Path(f).read_bytes() for f in deploy}
    program = ctx.projects / "Ticker" / "Program.cs"
    program.write_text(TICKER_CS.replace("Thread.Sleep(100)", "Thread.Sleep(101)"), encoding="utf-8")
    r = ctx.dotnet("sdk-changed-source", "run", "--project", "Ticker", "-p:QClrRunVerbose=true")
    changed = [Path(f).name for f in deploy if Path(f).read_bytes() != before[f]]
    m = re.search(r"Ticker-nanoclr: (\d+) of (\d+) files uploaded", r.err)
    print(f"  the one-line change altered {changed} of {[Path(f).name for f in deploy]}", flush=True)
    return [] if r.rc == 0 and "Ticker.pe" in changed and m and int(m[1]) == len(changed) and \
        int(m[2]) == len(deploy) and "ticker done" in r.out else [f"changed locally {changed}", r.brief()]


def check_run_sh_boot(ctx):
    """run.sh started detached, as a boot script would, records run.pid; that keeps the app folder from clean --apps
    and its runtime from a redeploy's pruning, and a qclr-run run of the app replaces it. The first deploy uses the
    one-byte-changed interpreter, so the boot copy's runtime is its alone. Runs after the Mono checks: clean --apps
    deletes every other app folder."""
    r = ctx.dotnet("sdk-boot-deploy", "build", "LongTicker", "-t:QClrDeploy",
                   f"-p:QClrInterpreterBuild={ctx.fake}{os.sep}", "-nologo")
    folder, script = deploy_folder(r)
    line = deployed_line(ctx, folder) if folder else []
    if r.rc or not script or len(line) != 1 or line[0][0] == ctx.real:
        return [f"deployed lines {line}", r.brief()]
    own = line[0][0]
    pid = ctx.remote.out(f"{script} </dev/null >/dev/null 2>&1 & echo $!").strip()
    time.sleep(2)
    recorded = ctx.remote.out(f"cat {folder}/run.pid").splitlines()
    problems = [] if pid.isdigit() and ctx.remote.alive(pid) and \
        recorded == [pid, f"{ctx.phys}/runtimes/{own}/{RUNNER}", folder] else \
        [f"run.sh's pid {pid!r}, run.pid {recorded}"]
    name = folder.rsplit("/", 1)[1]
    c = ctx.qclr("sdk-boot-clean-apps", "clean", TARGET, "--apps")
    if c.rc or f"deleted app {name}" in c.out or not ctx.remote.out(f"[ -d {folder} ] && echo yes").strip():
        problems += [f"clean --apps deleted the running {name}", c.brief()]
    r = ctx.dotnet("sdk-boot-redeploy", "build", "LongTicker", "-t:QClrDeploy", "-nologo")  # the real interpreter
    line = deployed_line(ctx, folder)
    if r.rc or line != [(ctx.real, folder)] or own not in ctx.runtimes() or not ctx.remote.alive(pid):
        problems += [f"after the redeploy: deployed {line}, runtimes {sorted(ctx.runtimes())}, the boot copy "
                     f"{'alive' if ctx.remote.alive(pid) else 'gone'}", r.brief()]
    p = ctx.dotnet_live("sdk-boot-run", "run", "--project", "LongTicker", "-p:QClrRunVerbose=true")
    stopped = p.wait_for(rf"stopping the previous run of LongTicker on {TARGET} \(pid {pid}\)", "err", 120)
    started = p.wait_for(STARTED.pattern, "err", 60)
    p.brk()
    rc = p.finish(60)
    if not (stopped and started and rc == 130) or ctx.remote.alive(pid):
        problems += [f"the boot copy (pid {pid}) is {'alive' if ctx.remote.alive(pid) else 'gone'}", p.brief()]
    if pid.isdigit() and ctx.remote.alive(pid):  # never left running, whatever happened above
        ctx.remote.run(f"case \"$(tr -d '\\000' < /proc/{pid}/exefile)\" in {ctx.phys}/runtimes/*) kill -KILL {pid};; esac")
    return problems + ctx.leftovers()


def check_deploy_dir_boot(ctx):
    """The deployed-folder branch of LiveRuns: a QClrDeployDir app's run.sh, started detached, records run.pid there,
    and that keeps its runtime from a redeploy's pruning while it runs; once it is stopped, clean --runtimes deletes the
    runtime, so it was the live run that kept it. Then that run.pid is a symlink to a FIFO outside: clean --runtimes
    must neither follow it (opening a FIFO with no writer would block) nor take long."""
    dd, victim = f"{ROOT}-dd4", f"{ROOT}-victim"
    deploy = ["build", "Decoy", "-t:QClrDeploy", f"-p:QClrDeployDir={dd}", "-nologo"]  # Decoy: silent for 30 min
    r = ctx.dotnet("sdk-dd-boot-deploy", *deploy, f"-p:QClrInterpreterBuild={ctx.fake}{os.sep}")
    folder, script = deploy_folder(r)
    line = deployed_line(ctx, folder) if folder else []
    if r.rc or not script or len(line) != 1 or line[0][0] == ctx.real:
        return [f"deployed lines {line}", r.brief()]
    own, pid = line[0][0], None
    try:
        pid = ctx.remote.out(f"{script} </dev/null >/dev/null 2>&1 & echo $!").strip()
        time.sleep(2)
        recorded = ctx.remote.out(f"cat {folder}/run.pid").splitlines()
        problems = [] if pid.isdigit() and ctx.remote.alive(pid) and \
            recorded == [pid, f"{ctx.phys}/runtimes/{own}/{RUNNER}", folder] else \
            [f"run.sh's pid {pid!r}, run.pid {recorded}"]
        r = ctx.dotnet("sdk-dd-boot-redeploy", *deploy)  # the real interpreter: prunes, own unreferenced but live
        line = deployed_line(ctx, folder)
        if r.rc or line != [(ctx.real, folder)] or own not in ctx.runtimes() or not ctx.remote.alive(pid):
            problems += [f"after the redeploy: deployed {line}, runtimes {sorted(ctx.runtimes())}, the boot copy "
                         f"{'alive' if ctx.remote.alive(pid) else 'gone'} (the live run should keep {own})", r.brief()]
    finally:
        if pid and pid.isdigit():  # by PID, only while it is still this test's runner
            ctx.remote.run(f"case \"$(tr -d '\\000' < /proc/{pid}/exefile 2>/dev/null)\" in "
                           f"{ctx.phys}/runtimes/*/{RUNNER}) kill -KILL {pid};; esac")
    if ctx.remote.alive(pid):
        problems.append(f"the boot copy (pid {pid}) didn't stop")
    c = ctx.qclr("sdk-dd-boot-clean", "clean", TARGET, "--runtimes")
    if c.rc or f"deleted runtime {own}" not in c.out or own in ctx.runtimes() or ctx.real not in ctx.runtimes():
        problems += [f"once the boot copy stopped, clean --runtimes left {sorted(ctx.runtimes())}", c.brief()]
    # run.pid as a symlink to a FIFO outside the folder: skipped, not opened
    ctx.remote.run(f"mkdir -m 700 -p {victim} && mkfifo {victim}/fifo && rm -f {folder}/run.pid && "
                   f"ln -s {victim}/fifo {folder}/run.pid")
    c = ctx.qclr("sdk-dd-boot-fifo", "clean", TARGET, "--runtimes", timeout=60)
    kept = ctx.remote.out(f"[ -p {victim}/fifo ] && [ -L {folder}/run.pid ] && echo kept").strip()
    if c.rc != 0 or c.seconds > 20 or kept != "kept":
        problems += [f"clean --runtimes with run.pid a symlink to a FIFO: {c.seconds:.1f}s, link and FIFO "
                     f"{kept or 'changed'}", c.brief()]
        # a reader that did follow the link is blocked in open(): a writer releases it
        ctx.remote.run(f"[ -p {victim}/fifo ] && timeout -s KILL 5 sh -c 'echo x > {victim}/fifo'; true")
    ctx.remote.run(f"rm -rf {dd} {victim}; sync")  # its deployed line goes with the folder (deploy-dir-gone)
    return problems + ctx.leftovers()


def check_sdk_errors(ctx):
    def coded(r, code, texts=()):
        return [] if r.rc not in (0, None) and code in r.text and all(t in r.text for t in texts) else [r.brief()]
    nowhere = ctx.work / "nowhere"
    results = (
        coded(ctx.dotnet("sdk-error-args", "run", "--project", "Ticker", "--", "arg"), "QCLR1043"),
        coded(ctx.dotnet("sdk-error-target", "run", "--project", "Ticker", "-p:QClrTarget=nope"), "QCLR1044"),
        coded(ctx.dotnet("sdk-error-run-local", "run", "--project", "Ticker", "-p:QClrRunLocal=true"), "QCLR1041"),
        coded(ctx.dotnet("sdk-error-run-tool", "run", "--project", "Ticker",
                         f"-p:QClrRunTool={nowhere / 'qclr-run.dll'}"), "QCLR1047"),
        coded(ctx.dotnet("sdk-error-interpreter", "run", "--project", "Ticker",
                         f"-p:QClrInterpreterBuild={nowhere / '{arch}'}{os.sep}"), "QCLR1042"))
    r = ctx.dotnet("sdk-error-deploy", "build", "Ticker", "-t:QClrDeploy", "-p:QClrTarget=nope", "-nologo")
    deploy = [] if r.rc != 0 and "QCLR1044" in r.out and "MSB3073" not in r.out and "QCLR1045" not in r.out \
        else [r.brief()]
    multi = coded(ctx.dotnet("sdk-error-deploy-dir", "build", "Multi", "-t:QClrDeploy",
                             f"-p:QClrDeployDir={ROOT}-dd2", "-nologo"), "QCLR1046")
    include = coded(ctx.dotnet("sdk-error-env-include", "run", "--project", "Ticker", "-p:QClrRunTestBadEnv=true"),
                    "QCLR1043", ["Value="])
    r = ctx.dotnet("sdk-error-library", "build", "QLib", "-t:QClrDeploy", "-nologo")
    library = coded(r, "QCLR1048") + (["QLib was built"] if (ctx.projects / "QLib" / "bin").exists() else [])
    mono = coded(ctx.dotnet("sdk-error-mono-missing", "run", "--project", "MonoApp",
                            f"-p:QClrMonoRuntime={nowhere / '{arch}'}{os.sep}"), "QCLR1042", ["Mono runtime"])
    unset = coded(ctx.dotnet("sdk-error-mono-unset", "run", "--project", "MonoApp", "-p:QClrMonoRuntime="),
                  "QCLR1042", ["set QClrMonoRuntime"])
    return (*results, deploy, multi, include, library, mono, unset)


# --- Mono ------------------------------------------------------------------------------------------------------------

def mono_run(ctx, label, *args, verbose=False):
    return ctx.dotnet(label, "run", "--project", "MonoApp", *(["-p:QClrRunVerbose=true"] if verbose else []), "--", *args)


def check_mono_runs(ctx):
    r = mono_run(ctx, "mono-run", *MONO_ARGS, verbose=True)
    print(f"  first Mono run (runtime upload): {r.seconds:.0f}s", flush=True)
    lines = r.lines
    run = [] if r.rc == 0 and "hello mono" in lines and f"args: {'|'.join(MONO_ARGS)}" in lines and \
        f"env: {ENV_VALUE}" in lines and "settings: x=1" in lines and "uploaded runtime mono-" in r.err else [r.brief()]
    stderr = [] if "to stderr" in r.err and "to stderr" not in r.out else [r.brief()]
    cwd = [] if f"cwd: {ctx.phys}/apps/MonoApp-mono" in lines else [r.brief()]
    r = mono_run(ctx, "mono-rerun", verbose=True)
    rerun = [] if r.rc == 0 and "already on" in r.err and re.search(r"MonoApp-mono: 0 of \d+ files uploaded", r.err) \
        else [r.brief()]
    r = mono_run(ctx, "mono-paths", "paths")
    ld = next((l.split("=", 1)[1] for l in r.lines if l.startswith("LD_LIBRARY_PATH=")), "")
    mp = next((l.split("=", 1)[1] for l in r.lines if l.startswith("MONO_PATH=")), "")
    lib = re.fullmatch(rf"{re.escape(EXTRA_LIBS)}:({re.escape(ctx.phys)}/runtimes/mono-{ctx.arch}-[0-9a-f]+/lib)", ld)
    paths = [] if r.rc == 0 and lib and mp == f"{ctx.phys}/apps/MonoApp-mono:{lib[1]}" else [f"LD {ld!r}, MONO {mp!r}"]
    r = mono_run(ctx, "mono-exit", "exit", "7")
    exit_ = [] if r.rc == 7 else [r.brief()]
    r = mono_run(ctx, "mono-throw", "throw")
    throw = [] if r.rc == 1 and "boom from Mono" in r.err else [r.brief()]
    return run, stderr, cwd, rerun, paths, exit_, throw


def check_mono_stops(ctx):
    p = ctx.dotnet_live("mono-ctrl-break", "run", "--project", "MonoApp", "-p:QClrRunVerbose=true", "--", "tick")
    m = p.wait_for(STARTED.pattern, "err", 120)
    ticked = bool(p.wait_for(r"^tick 2$", "out", 60))
    p.brk()
    rc = p.finish(60)
    brk = [] if m and ticked and rc == 130 and not ctx.remote.alive(m[1]) else [p.brief()]
    brk += ctx.leftovers()
    k = ctx.dotnet_live("mono-killed", "run", "--project", "MonoApp", "-p:QClrRunVerbose=true", "--", "sleep")
    m = k.wait_for(STARTED.pattern, "err", 120)
    k.kill()
    k.finish()
    time.sleep(2)
    left = bool(m) and ctx.remote.alive(m[1])
    r = ctx.dotnet_live("mono-after-killed", "run", "--project", "MonoApp", "-p:QClrRunVerbose=true", "--", "sleep")
    m2 = r.wait_for(STARTED.pattern, "err", 120)
    r.brk()
    rc = r.finish(60)
    killed = [] if left and m2 and rc == 130 and \
        re.search(rf"stopping the previous run of MonoApp on {TARGET} \(pid {m[1]}\)", r.text("err")) \
        else [f"left={left} {r.brief()}"]
    return brk, killed + ctx.leftovers()


def check_mono_deploy(ctx):
    r = ctx.dotnet("mono-deploy", "build", "MonoApp", "-t:QClrDeploy", "-nologo")
    folder, script = deploy_folder(r)
    out = ctx.remote.out(f"{script} one 'two three' 2>&1") if script else ""
    return [] if r.rc == 0 and "args: one|two three" in out and "hello mono" in out else [r.brief(), f"run.sh {out!r}"]


def check_multi_alternate(ctx):
    """Each leg has its own folder; alternating -f uploads nothing the second time."""
    first = ctx.dotnet("mono-multi-net", "run", "--project", "Multi", "-f", NET, "-p:QClrRunVerbose=true")
    nano = ctx.dotnet("mono-multi-nano-again", "run", "--project", "Multi", "-f", NANO, "-p:QClrRunVerbose=true")
    net = ctx.dotnet("mono-multi-net-again", "run", "--project", "Multi", "-f", NET, "-p:QClrRunVerbose=true")
    apps = ctx.ls(f"{ctx.phys}/apps")
    problems = [] if first.rc == 0 and "multi on Mono" in first.lines else [first.brief()]
    problems += [] if nano.rc == 0 and re.search(r"Multi-nanoclr: 0 of \d+ files uploaded", nano.err) else [nano.brief()]
    problems += [] if net.rc == 0 and re.search(r"Multi-mono: 0 of \d+ files uploaded", net.err) and \
        "multi on Mono" in net.lines else [net.brief()]
    return problems + ([] if {"Multi-nanoclr", "Multi-mono"} <= apps else [f"apps {sorted(apps)}"])


def check_mono_runtime_change(ctx):
    """A redeploy with another Mono runtime (one file more): one deployed line naming it, the old runtime pruned."""
    src = Path(str(ctx.a.mono_runtime).replace("{arch}", ctx.arch))
    changed = ctx.work / "mono-changed"
    shutil.copytree(src, changed)
    (changed / "lib" / "qclr-runtest-extra.txt").write_text("a changed runtime\n", encoding="utf-8")
    before = {n for n in ctx.runtimes() if n.startswith("mono-")}
    r = ctx.dotnet("mono-runtime-change", "build", "MonoApp", "-t:QClrDeploy", f"-p:QClrMonoRuntime={changed}{os.sep}",
                   "-p:QClrRunVerbose=true", "-nologo")
    folder, script = deploy_folder(r)
    m = re.search(r"uploaded runtime (mono-\S+)", r.out + r.err)
    now = {n for n in ctx.runtimes() if n.startswith("mono-")}
    if m:  # the changed runtime is on the target now, whatever else failed: the native checks use it, so no second
        ctx.mono_current = str(changed)  # Mono runtime is uploaded beside it on a small /tmp
    lines = deployed_line(ctx, folder)
    out = ctx.remote.out(f"{script} 2>&1") if script else ""
    return [] if r.rc == 0 and m and now == {m[1]} and len(before) == 1 and not before & now and \
        lines == [(m[1], folder)] and "hello mono" in out else \
        [f"mono runtimes {sorted(before)} then {sorted(now)}, lines {lines}, run.sh {out[-200:]!r}", r.brief()]


# --- native libraries (task 0012) -----------------------------------------------------------------------------------

def native_run(ctx, label, case, *extra, deploy=False):
    """dotnet run (or -t:QClrDeploy) of NativeProbe with -p:NativeCase=<case>, on the Mono runtime on the target now."""
    head = ["build", "NativeProbe", "-t:QClrDeploy", "-nologo"] if deploy else ["run", "--project", "NativeProbe"]
    return ctx.dotnet(label, *head, f"-p:NativeCase={case}", f"-p:QClrMonoRuntime={ctx.mono_current}{os.sep}", *extra)


def native_folder(ctx):
    return f"{ctx.phys}/apps/NativeProbe-mono"


def check_native_loads(ctx):
    """run: items for both architectures; only the target's two files are uploaded, under TargetName and SONAME,
    byte for byte, and the DllImport and its NEEDED load (101). user-ld-path: only libqclra in native/, libqclrb in a
    user LD_LIBRARY_PATH folder: still 101, LD_LIBRARY_PATH is <app>/native:<user>:<runtime>/lib, and no warning.
    missing-needed: only libqclra: the warning names libqclrb.so.1 and the app gets DllNotFoundException."""
    a, native = ctx.arch, f"{native_folder(ctx)}/native"
    r = native_run(ctx, "native-run", "both")
    files = ctx.ls(native)
    want = {"libqclra.so": native_fixture(a, "libqclra-plain.so.1"), "libqclrb.so.1": native_fixture(a, "libqclrb.so.1")}
    differ = [n for n, local in want.items() if ctx.remote.fetch(f"{native}/{n}") != local.read_bytes()]
    run = [] if r.rc == 0 and "PROBE qclr_a=101" in r.lines and files == set(want) and not differ else \
        [f"native/ holds {sorted(files)}, differing from the {a} fixtures: {differ}", r.brief()]

    ctx.remote.run(f"mkdir -m 700 -p {USERLIB}")
    ctx.remote.put(native_fixture(a, "libqclrb.so.1"), f"{USERLIB}/libqclrb.so.1")
    r = native_run(ctx, "native-user-ld-path", "userpath")
    ld = next((l.split("=", 1)[1] for l in r.lines if l.startswith("LD_LIBRARY_PATH=")), "")
    order = re.fullmatch(rf"{re.escape(native)}:{re.escape(USERLIB)}:{re.escape(ctx.phys)}/runtimes/mono-{a}-[0-9a-f]+/lib",
                         ld)
    user = [] if r.rc == 0 and "PROBE qclr_a=101" in r.lines and order and ctx.ls(native) == {"libqclra.so"} and \
        "needs libqclrb" not in r.text else [f"LD_LIBRARY_PATH {ld!r}, native/ {sorted(ctx.ls(native))}", r.brief()]
    ctx.remote.run(f"rm -rf {USERLIB}; sync")

    r = native_run(ctx, "native-missing-needed", "aonly")
    missing = [] if r.rc == 1 and "warning: native/libqclra.so needs libqclrb.so.1" in r.text and \
        any(l.startswith("PROBE DllNotFoundException") for l in r.lines) else [r.brief()]
    return run, user, missing


def check_native_refusals(ctx):
    """wrong-machine (the other architecture's file under the target's Arch), other-arch-only and
    executable-refused (the PIE loadtest): QCLR1049 each, before anything is uploaded (the app folder unchanged)."""
    a, o = ctx.arch, other_arch(ctx.arch)
    snapshot = f"cd {native_folder(ctx)} && ls -lanR . && cat .qclr-manifest"
    results = []
    for label, case, text in (("native-wrong-machine", "wrong", f"is built for {o}, but its item says {a}"),
                              ("native-other-arch-only", "other", f"not the target's {a}"),
                              ("native-executable", "exe", "isn't a shared library (it is an executable)")):
        before = ctx.remote.out(snapshot)
        r = native_run(ctx, label, case)
        after = ctx.remote.out(snapshot)
        # the program never starts: no PROBE line
        results.append([] if r.rc not in (0, None) and "QCLR1049" in r.text and text in r.text and before == after
                        and before and "PROBE" not in r.text else
                        [f"the app folder {'changed' if before != after else 'unchanged'}", r.brief()])
    return tuple(results)


def check_native_rpath(ctx):
    """The rpath fixture (DT_RPATH /tmp/qclr-ne0/rp) warns, and with its NEEDED deployed it still loads (101). That
    folder, which QNX's loader searches before native/, must be absent: it isn't the test's, so it is only reported,
    never deleted."""
    present = ctx.remote.out("ls -d /tmp/qclr-ne0 2>/dev/null").strip()
    if present:
        return [f"{present} exists on the target (the fixture's DT_RPATH folder, searched before native/): remove it "
                "by hand and rerun; this test doesn't delete folders that aren't its own"]
    r = native_run(ctx, "native-rpath", "rpath")
    return [] if r.rc == 0 and "has DT_RPATH /tmp/qclr-ne0/rp" in r.text and "PROBE qclr_a=101" in r.lines \
        else [r.brief()]


def check_native_deploy(ctx):
    """deploy-run-sh: QClrDeploy, then run.sh on the target loads them (101), with <folder>/native first on its
    LD_LIBRARY_PATH. redeploy-drops: a redeploy without items empties native/ and the manifest's native lines."""
    r = native_run(ctx, "native-deploy", "both", deploy=True)
    folder, script = deploy_folder(r)
    out = ctx.remote.out(f"{script} 2>&1") if script else ""
    text = ctx.remote.out(f"cat {script}") if script else ""
    paths = re.findall(r"LD_LIBRARY_PATH=\S+", text)
    deploy = [] if r.rc == 0 and folder and "PROBE qclr_a=101" in out and \
        re.search(rf"LD_LIBRARY_PATH='?{re.escape(folder)}/native:", text) else \
        [f"run.sh printed {out[-200:]!r}; its LD_LIBRARY_PATH: {paths}", r.brief()]
    # the folder this redeploy names, which must be the app folder, with a real manifest (so an empty native/ isn't a
    # missing folder), and run.sh no longer finds the library
    r = native_run(ctx, "native-redeploy", "none", deploy=True)
    folder, script = deploy_folder(r)
    left = ctx.ls(f"{folder}/native") if folder else set()
    manifest = ctx.remote.out(f"cat {folder}/.qclr-manifest") if folder else ""
    out = ctx.remote.out(f"{script} 2>&1") if script else ""
    natives = [l for l in manifest.splitlines() if "native/" in l]
    drops = [] if r.rc == 0 and folder == native_folder(ctx) and "NativeProbe.dll" in manifest and not natives and \
        not left and "PROBE DllNotFoundException" in out else \
        [f"folder {folder!r}, native/ still holds {sorted(left)}, manifest native lines {natives}, "
         f"NativeProbe.dll {'in' if 'NativeProbe.dll' in manifest else 'not in'} the manifest, run.sh {out[-160:]!r}",
         r.brief()]
    return deploy, drops


def check_native_symlinked(ctx):
    """A QClrDeployDir whose native/ was replaced by a symlink to a folder of the test's: the next deploy is refused
    with "is a symlink" (not the out-of-space hint), and the folder it points to is byte for byte the same."""
    dd, victim = f"{ROOT}-dd5", f"{ROOT}-victim"
    try:
        first = native_run(ctx, "native-symlinked-first", "both", f"-p:QClrDeployDir={dd}", deploy=True)
        ctx.remote.put_text(f"{victim}/libqclrb.so.1", "keep\n", folders=[victim])
        ctx.remote.run(f"rm -rf {dd}/native && ln -s {victim} {dd}/native")
        r = native_run(ctx, "native-symlinked", "both", f"-p:QClrDeployDir={dd}", deploy=True)
        listed, kept = ctx.ls(victim, hidden=True), ctx.remote.fetch(f"{victim}/libqclrb.so.1")
        return [] if first.rc == 0 and r.rc != 0 and "is a symlink" in r.out and "once there is room" not in r.out \
            and listed == {"libqclrb.so.1"} and kept == b"keep\n" else \
            [f"victim {sorted(listed)} {kept!r}", first.brief(), r.brief()]
    finally:
        ctx.remote.run(f"rm -f {dd}/native; rm -rf {dd} {victim}; sync")


def linux_skip(ctx):
    """Why native/linux-warns can't run here, or None."""
    if ctx.arch != "x86_64":
        return f"the Linux library is x86_64 and the target is {ctx.arch}"
    return None if ctx.a.linux_lib.is_file() else f"no {ctx.a.linux_lib} (--linux-lib)"


def check_native_linux(ctx):
    """x86_64 only: a glibc library (--linux-lib, by default the linux-x64 runtime pack's libSystem.Native.so, as
    libLinuxThing.so) warns that it looks like a Linux build; the probe still loads its own libraries (101)."""
    if why := linux_skip(ctx):
        raise Skip(why)
    r = native_run(ctx, "native-linux", "linux")
    return [] if r.rc == 0 and "looks like a Linux build" in r.text and "PROBE qclr_a=101" in r.lines else [r.brief()]


# --- the end ---------------------------------------------------------------------------------------------------------

# --- the debugger (task 0013) ----------------------------------------------------------------------------------------

def debug_run(ctx, label, *extra, program=()):
    """dotnet run of MonoApp under the debugger agent (QClrDebugPort=0) with a pipe on stdin (QClrStopOnStdin), on the
    Mono runtime on the target now."""
    return Live(ctx, label, ["dotnet", "run", "--project", "MonoApp", "-p:QClrDebugPort=0", "-p:QClrStopOnStdin=true",
                             f"-p:QClrMonoRuntime={ctx.mono_current}{os.sep}", *extra, *(["--", *program] if program else [])],
                cwd=ctx.projects, stdin=subprocess.PIPE)


def dumper_cores(ctx, program="mono-sgen"):
    """'name size mtime' of each core file of program (Mono's by default) in the target's dumper folder."""
    return set(ctx.remote.out(f"ls -l {DUMPER} 2>/dev/null | grep {shlex.quote(program)} | awk '{{print $NF, $5, $6, $7, $8}}'")
               .splitlines())


def debug_rsp_args(ctx):
    """qclr-run's arguments from the rsp the debug runs wrote, without --stop-on-stdin (stdin is NUL for ctx.qclr)
    and without --debug and its value; [] if there is no rsp."""
    rsp = ctx.projects / "MonoApp" / "obj" / "Debug" / NET / "qclr-run.rsp"
    lines = [l for l in rsp.read_text(encoding="utf-8").split("\n") if l] if rsp.is_file() else []
    out, skip = [], False
    for l in lines:
        if skip:
            skip = False
        elif l == "--debug":
            skip = True
        elif l != "--stop-on-stdin":
            out.append(l)
    return out


def drop_new_cores(ctx, before, program="mono-sgen"):
    """Removes program's core files that appeared (or changed) since before; a problem if any did."""
    new = dumper_cores(ctx, program) - before
    for line in new:
        ctx.remote.run(f"rm -f {DUMPER}/{shlex.quote(line.split()[0])}; sync")
    return [f"{program} aborted and left a core file (removed): {sorted(new)}"] if new else []


def check_debug(ctx):
    cores = dumper_cores(ctx)
    run_pid = f"{ctx.phys}/apps/MonoApp-mono/run.pid"

    # attach: through qclr-run's forward, a protocol client sees VM_START, resumes, and the exit code comes through
    r = debug_run(ctx, "debug-attach", program=("exit", "7"))
    m = r.wait_for(DEBUG_READY, "err", 300)
    attach = []
    if not m:
        attach.append("no ready line")
    else:
        try:
            c = sdb.Client(int(m[1]), lambda: r.p.poll() is None, time.time() + 60)
            c.call(sdb.SET_VM, sdb.VM_VERSION)
            c.call(sdb.SET_VM, sdb.VM_SET_PROTOCOL, struct.pack(">ii", *sdb.PROTOCOL))
            c.wait(sdb.EV_VM_START)
            c.resume()
            rc = r.finish(120)
            c.sock.close()
            attach += [] if rc == 7 else [f"exit {rc}, expected 7"]
        except Exception as e:  # a protocol failure is this check's problem, reported with the run
            attach.append(f"debugger client: {e!r}")
            r.p.stdin.close()  # the clean stop, rather than finish's kill after a timeout
    rc = r.finish(60) if r.rc is None else r.rc
    attach = ([] if not attach else attach + [r.brief()]) + drop_new_cores(ctx, cores) + ctx.leftovers()

    # stdin-stop: closing stdin while the agent waits for a debugger stops the run as Ctrl+C does
    r = debug_run(ctx, "debug-stdin-stop")
    m = r.wait_for(DEBUG_READY, "err", 300)
    r.p.stdin.close()
    rc = r.finish(60)
    left = ctx.remote.out(f"ls {run_pid} 2>/dev/null").strip()
    locked = ctx.lock_exists()
    stop = ([] if m and rc == 130 and not left and not locked else
            [f"ready {bool(m)}, run.pid {left!r}, lock left {locked}", r.brief()]) + drop_new_cores(ctx, cores) + \
        ctx.leftovers()

    # timeout: qclr-run itself, from the rsp the runs above wrote, without --stop-on-stdin (stdin is NUL here)
    args = debug_rsp_args(ctx)
    r = ctx.qclr("debug-timeout", *args, "--debug", "0", "--debug-timeout", "5", timeout=240) if args else None
    timeout = (["no rsp from the debug runs"] if r is None else
               [] if r.rc == 1 and "Timed out waiting to connect" in r.err and re.search(DEBUG_READY, r.err, re.M)
               else [r.brief()]) + drop_new_cores(ctx, cores) + ctx.leftovers()

    # busy-port: a port this PC already listens on is QCLR1051 before anything is uploaded
    with socket.socket() as held:
        held.bind(("127.0.0.1", 0))
        held.listen()
        port = held.getsockname()[1]
        r = ctx.dotnet("debug-busy-port", "run", "--project", "MonoApp", f"-p:QClrDebugPort={port}",
                       f"-p:QClrMonoRuntime={ctx.mono_current}{os.sep}", "-p:QClrRunVerbose=true")
    busy = [] if r.rc == 125 and "QCLR1051" in r.err and "connected to" not in r.err else [r.brief()]
    return attach, stop, timeout, busy


def check_debug_remote_port(ctx):
    """The agent's port already taken on the target (by an ssh -R listener of the test's own, so the port on this PC
    stays free): what Mono does is measured ("Unable to listen" at once, or a wait for the timeout); qclr-run must end
    within --debug-timeout plus a margin and leave nothing behind."""
    args = debug_rsp_args(ctx)
    if not args:
        return ["no rsp from the debug runs"]
    port = free_local_port()
    host = ctx.remote.base[-1]
    holder = Live(ctx, "debug-remote-holder", ctx.remote.base[:-1] + ["-N", "-o", "ExitOnForwardFailure=yes", "-R",
                                                                      f"127.0.0.1:{port}:127.0.0.1:9", host])
    try:
        time.sleep(3)
        if holder.p.poll() is not None:
            raise Skip(f"the target refused a remote forward for the test's listener: {holder.text('err')[-200:]!r}")
        cores = dumper_cores(ctx)
        r = ctx.qclr("debug-remote-busy", *args, "--debug", str(port), "--debug-timeout", "5", timeout=240)
        unable = "Unable to listen" in r.err
        print(f"[RUN] measure debug/remote-port-busy: exit {r.rc} after {r.seconds:.1f}s, "
              f"{'Mono said Unable to listen' if unable else 'no Unable to listen'}", flush=True)
        # the agent started (ready line) and ended Mono itself: at once or after the timeout, not a tool error (125)
        ended = r.rc == 1 and re.search(DEBUG_READY, r.err, re.M) and (unable or "Timed out waiting to connect" in r.err)
        return ([] if ended and r.seconds < 5 + 90 else [r.brief()]) + drop_new_cores(ctx, cores) + ctx.leftovers()
    finally:
        holder.kill()
        holder.finish(10)


def nano_debug_run(ctx, label, token):
    """dotnet run of Ticker held for the nanoCLR debugger (task 0014): QClrDebugPort=0, a pipe on stdin
    (QClrStopOnStdin), the token file and --debug-interpreter's build."""
    return Live(ctx, label, ["dotnet", "run", "--project", "Ticker", "-p:QClrDebugPort=0", "-p:QClrStopOnStdin=true",
                             f"-p:QClrDebugTokenFile={token}", f"-p:QClrDebugInterpreterBuild={ctx.debug_interpreter}{os.sep}"],
                cwd=ctx.projects, stdin=subprocess.PIPE)


def token_problems(ctx, app):
    """A problem if the run's token is still in the app folder."""
    left = ctx.remote.out(f"ls -a {app}/.qclr-debug 2>/dev/null").split()
    return [f"{app}/.qclr-debug still holds {left}"] if set(left) - {".", ".."} else []


def check_nano_debug(ctx):
    """(task 0014) nanoCLR's debugger through qclr-run and the SDK, with --debug-interpreter's build."""
    secret = uuid.uuid4().hex + uuid.uuid4().hex  # 64 characters, the most the runner takes
    token = ctx.work / "nano-debug-token"
    token.write_text(secret, encoding="ascii")
    # Ticker is QClrDeploy'ed below, so its debug runs use a folder of their own (Runner.DebugFolderSuffix)
    app = f"{ctx.phys}/apps/Ticker-nanoclr-debug"
    want_symbols = os.path.normcase(str(ctx.projects / "Ticker" / "bin" / "Debug" / NANO))

    # deployed-run-sh, first half: Ticker QClrDeploy'ed into apps/Ticker-nanoclr, which a debug run leaves alone
    r = ctx.dotnet("nano-debug-deploy", "build", "Ticker", "-t:QClrDeploy", "-nologo")
    folder, script = deploy_folder(r)
    run_sh, deployed = (ctx.remote.out(f"cat {script}") if script else ""), ctx.deployed()
    files = ctx.remote.out(f"ls -l {shlex.quote(folder)}") if folder else ""
    deployed_kept = [] if r.rc == 0 and folder and folder.endswith("/apps/Ticker-nanoclr") and run_sh else \
        [f"the deploy: {r.brief()}"]

    # attach: symbols line, then the ready line; the token sits in a 0700 folder as a 0400 file while the run holds;
    # a client with the token authenticates through the forward, resumes, and the program runs to its end
    r = nano_debug_run(ctx, "nano-debug-attach", token)
    m = r.wait_for(NANO_READY, "err", 300)
    attach = []
    if not m:
        attach.append("no ready line")
        r.p.stdin.close()
    else:
        err = r.text("err").splitlines()
        symbols = [l[len("[qclr-run] symbols: "):] for l in err if l.startswith("[qclr-run] symbols: ")]
        ready_at = next(i for i, l in enumerate(err) if re.match(NANO_READY, l))
        if [os.path.normcase(s) for s in symbols] != [want_symbols] or \
                not all(i < ready_at for i, l in enumerate(err) if l.startswith("[qclr-run] symbols: ")):
            attach.append(f"symbols lines {symbols} (before the ready line?), expected [{want_symbols}]")
        # the runner was given a token of the run's own in a 0700 folder (its own checks refuse a file others can read),
        # which qclr-run deletes once the runner has read it
        pid = ctx.remote.out(f"head -1 {app}/run.pid 2>/dev/null").strip()
        argv = ctx.remote.out(f"tr '\\000' '\\n' < /proc/{pid}/cmdline 2>/dev/null").splitlines() if pid.isdigit() else []
        given = argv[argv.index("--debug-token-file") + 1] if "--debug-token-file" in argv[:-1] else ""
        if not re.fullmatch(rf"{re.escape(app)}/\.qclr-debug/token-[0-9a-f]{{32}}", given):
            attach.append(f"the runner's --debug-token-file is {given!r} (argv {argv})")
        if not ctx.remote.out(f"ls -ldn {app}/.qclr-debug 2>/dev/null").startswith("drwx------"):
            attach.append("the token folder isn't mode 0700")
        deadline = time.monotonic() + 10
        while token_problems(ctx, app) and time.monotonic() < deadline:
            time.sleep(0.5)
        attach += [f"after the ready line: {p}" for p in token_problems(ctx, app)]
        c = None
        try:
            c = nfd.Client(int(m[1]))
            result = nfd.authenticate(c, secret.encode("ascii"))
            resumed = c.request(nfd.CHANGE_CONDITIONS, struct.pack("<II", 0, nfd.STOPPED))
            if result != nfd.AUTH_OK or not (resumed and resumed[0]):
                attach.append(f"authenticate {result}, resume {resumed}")
                r.p.stdin.close()
        except Exception as e:  # a protocol failure is this check's problem, reported with the run
            attach.append(f"debugger client: {e!r}")
            r.p.stdin.close()
        rc = r.finish(120)
        if c:
            c.close()
        if rc != 0 or not all(t in r.text("out") for t in TICKER_LINES):
            attach.append(f"exit {rc} or the ticks missing")
    attach = ([] if not attach else attach + [r.brief()]) + token_problems(ctx, app) + ctx.leftovers()

    # deployed-run-sh: the debug run (on the debugger build, in a folder of its own) left the deployed app's files,
    # run.sh and deployed line as they were, so a boot run.sh keeps starting what was deployed, on the build without the
    # debugger
    if not deployed_kept:
        after_sh, after_deployed = ctx.remote.out(f"cat {script}"), ctx.deployed()
        after_files = ctx.remote.out(f"ls -l {shlex.quote(folder)}")
        if after_sh != run_sh or after_deployed != deployed or after_files != files:
            deployed_kept.append(f"run.sh, deployed or the folder changed: {run_sh!r} -> {after_sh!r}, {deployed} -> "
                                 f"{after_deployed}, {files!r} -> {after_files!r}")

    # wrong-token-stop: a client with another token is refused; closing stdin while the program is held stops the run
    r = nano_debug_run(ctx, "nano-debug-wrong-token", token)
    m = r.wait_for(NANO_READY, "err", 300)
    wrong = [] if m else ["no ready line"]
    if m:
        c = None
        try:
            c = nfd.Client(int(m[1]))
            result = nfd.authenticate(c, b"not-the-token")
            info = c.request(nfd.TARGET_INFO)
            if result != nfd.AUTH_FAILED or info is None or info[0]:
                wrong.append(f"a wrong token: authenticate {result}, TargetInfo {info}")
        except Exception as e:
            wrong.append(f"debugger client: {e!r}")
        finally:
            if c:
                c.close()
    r.p.stdin.close()
    rc = r.finish(60)
    left = ctx.remote.out(f"ls {app}/run.pid 2>/dev/null").strip()
    locked = ctx.lock_exists()
    if rc != 130 or left or locked:
        wrong.append(f"exit {rc}, run.pid {left!r}, lock left {locked}")
    wrong = ([] if not wrong else wrong + [r.brief()]) + token_problems(ctx, app) + ctx.leftovers()

    # timeout: qclr-run itself with --debug-timeout 5 and nobody attaching; the runner ends with 1 and says so
    r = ctx.qclr("nano-debug-timeout", *ctx.run_args("ticker", "--debug", "0", "--debug-timeout", "5",
                                                     "--debug-token-file", str(token), "--debug-interpreter",
                                                     ctx.debug_interpreter), timeout=240)
    app_cli = f"{ctx.phys}/apps/ticker-nanoclr"
    timeout = ([] if r.rc == 1 and "no debugger attached within 5 s" in r.err and re.search(NANO_READY, r.err, re.M)
               else [r.brief()]) + token_problems(ctx, app_cli) + ctx.leftovers()

    # normal-after: right after that run on the debugger build, a run of the same app without the debugger works on
    # the build without it
    r = ctx.qclr("nano-debug-normal-after", *ctx.run_args("ticker", "-v"), timeout=240)
    normal = ([] if r.rc == 0 and [l for l in r.lines if l in TICKER_LINES] == TICKER_LINES and
              "Debugger listening" not in r.out else [r.brief()]) + ctx.leftovers()

    # no-debugger-build: the run build as --debug-interpreter (same native contracts) rejects --debug-listen: QCLR1053,
    # the tool's exit code, and no ready line
    r = ctx.qclr("nano-debug-off-build", *ctx.run_args("ticker", "--debug", "0", "--debug-token-file", str(token),
                                                       "--debug-interpreter", ctx.interpreter), timeout=240)
    off = ([] if r.rc == 125 and "error QCLR1053:" in r.err and not re.search(NANO_READY, r.err, re.M)
           else [r.brief()]) + token_problems(ctx, app_cli) + ctx.leftovers()
    return attach, deployed_kept, wrong, timeout, normal, off


# --- Tier 0 (task 0017) ----------------------------------------------------------------------------------------------

def tier0_skip_reason(a):
    """Why the Tier 0 checks can't run here (no SDP or no ILCompiler), or None."""
    if not a.sdp:
        return "no --sdp (Tier 0 links with the SDP's qcc)"
    a.ilc = sdk.default_ilc()
    return sdk.tier0_skip_reason(a)


def tier0_exe(ctx, name, arch):
    return ctx.projects / name / "bin" / "Debug" / RT / "qnx" / arch / name


def kill_tier0(ctx):
    """SIGKILL to whatever runs from the Tier 0 app folder (only this test's: kill_from skips a folder it doesn't
    own or that is a symlink)."""
    ctx.remote.run(qnx_procs.kill_from("KILL", T0_FOLDER))


def check_tier0_runs(ctx):
    """Builds T0Ticker and T0Checks (netrt1.0, with QClrIlc and QClrQnxSdp in the project), then dotnet runs:
    the ticker with an argument (3 ticks, exit 42; the app folder holds only the target's executable, mode 700, and its
    manifest; no runtime folder is uploaded), its "args" mode (MONO_ARGS come through verbatim), Checks with no argument
    (42, no failed check: its eager static constructor ran) and Checks "divide" (the fail-fast reason 67)."""
    if why := tier0_skip_reason(ctx.a):
        raise Skip(why)
    props = dict(QClrIlc=str(ctx.a.ilc), QClrQnxSdp=str(ctx.a.sdp))
    sdk.write_project(ctx.projects / T0_APP, T0_APP, dict(OutputType="Exe", TargetFramework=RT, **props), [],
                      {"Program.cs": T0_TICKER_CS})
    sdk.write_project(ctx.projects / "T0Checks", "T0Checks", dict(OutputType="Exe", TargetFramework=RT, **props), [],
                      {"Program.cs": (sdk.TIER0_TESTS / "Checks" / "Program.cs").read_text(encoding="utf-8-sig")})
    for name in (T0_APP, "T0Checks"):
        r = ctx.dotnet(f"tier0-build-{name}", "build", name, "-nologo", "-tl:off", "-v:q")
        if r.rc:
            raise RuntimeError(f"building {name} failed: {r.brief(1500)}")
    runtimes = ctx.runtimes()
    r = ctx.dotnet("tier0-run", "run", "--project", T0_APP, "--", "3")
    run = [] if r.rc == 42 and r.lines[-4:] == ["tick 1", "tick 2", "tick 3", "t0 ticker done"] else [r.brief()]
    listing = ctx.remote.out(f"ls -la {T0_FOLDER}").splitlines()
    files = sorted(l.split()[-1] for l in listing if l and l[0] in "-dl" and l.split()[-1] not in (".", ".."))
    mode = next((l.split()[0] for l in listing if l.endswith(f" {T0_APP}")), None)
    if files != [".qclr-manifest", T0_APP] or mode != "-rwx------":
        run.append(f"{T0_FOLDER} holds {files}, {T0_APP} mode {mode}: expected only the executable (-rwx------) and "
                   f"the manifest")
    elif ctx.remote.fetch(f"{T0_FOLDER}/{T0_APP}") != tier0_exe(ctx, T0_APP, ctx.arch).read_bytes():
        run.append(f"the uploaded {T0_APP} isn't the {ctx.arch} build")
    if (now := ctx.runtimes()) != runtimes:
        run.append(f"a Tier 0 run changed the runtimes: {sorted(runtimes)} -> {sorted(now)}")
    r = ctx.dotnet("tier0-args", "run", "--project", T0_APP, "--", "args", *MONO_ARGS)
    want = "".join(f"[{x}]" for x in MONO_ARGS)
    args = [] if r.rc == 42 and r.lines[-1:] == [want] else [f"expected {want!r}", r.brief()]
    r = ctx.dotnet("tier0-checks", "run", "--project", "T0Checks")
    checks = [] if r.rc == 42 and "check name=eager_cctor_reference pass=1" in r.out and "pass=0" not in r.out \
        else [r.brief(1000)]
    r = ctx.dotnet("tier0-fail-fast", "run", "--project", "T0Checks", "--", "divide")
    fail_fast = [] if r.rc == 67 and "not reached" not in r.out else [f"expected exit 67", r.brief()]
    return run, args, checks, fail_fast + ctx.leftovers()


def check_tier0_boot(ctx):
    """QClrDeploy of T0Ticker writes run.sh and a "native" deployed line; run.sh started detached, as at boot, records
    run.pid naming <app>/T0Ticker, and clean --apps keeps that live folder. A qclr-run run of the same app (the CLI, with
    both --executable lines) then replaces it ("stopping the previous run", through AppRun.Matches on the app's own
    executable), and Ctrl+Break stops that run: 130, the program gone within 1 s."""
    if why := tier0_skip_reason(ctx.a):
        raise Skip(why)
    if not tier0_exe(ctx, T0_APP, ctx.arch).is_file():
        raise RuntimeError("no T0Ticker build from tier0/run")
    pid = None
    try:
        r = ctx.dotnet("tier0-deploy", "build", T0_APP, "-t:QClrDeploy", "-nologo")
        folder, script = deploy_folder(r)
        line = deployed_line(ctx, folder) if folder else []
        if r.rc or not script or line != [("native", folder)]:
            return [f"deployed lines {line}", r.brief()], ["no deploy"], ["no deploy"]
        pid = ctx.remote.out(f"{script} 600 </dev/null >/dev/null 2>&1 & echo $!").strip()
        time.sleep(2)
        recorded = ctx.remote.out(f"cat {folder}/run.pid").splitlines()
        exe = ctx.remote.out(f"tr -d '\\000' < /proc/{pid}/exefile 2>/dev/null").strip() if pid.isdigit() else ""
        boot = [] if pid.isdigit() and ctx.remote.alive(pid) and recorded == [pid, f"{folder}/{T0_APP}", folder] and \
            exe == f"{folder}/{T0_APP}" else [f"run.sh's pid {pid!r} (exefile {exe!r}), run.pid {recorded}"]
        c = ctx.qclr("tier0-clean-apps", "clean", TARGET, "--apps")
        if c.rc or f"deleted app {T0_APP}-native" in c.out or not ctx.remote.alive(pid):
            boot += [f"clean --apps deleted or stopped the running {T0_APP}", c.brief()]
        p = ctx.qclr_live("tier0-replace", "run", "--runtime", "native", "--app-name", T0_APP, "-v",
                          *[x for arch in ("x86_64", "aarch64")
                            for x in ("--executable", f"{arch}|{tier0_exe(ctx, T0_APP, arch)}")], "--", "600")
        stopped = p.wait_for(rf"stopping the previous run of {T0_APP} on {TARGET} \(pid {pid}\)", "err", 120)
        started = p.wait_for(STARTED.pattern, "err", 60)
        tick = p.wait_for(r"^tick 2$", "out", 30)
        replace = [] if stopped and started and tick and not ctx.remote.alive(pid) else \
            [f"the boot copy (pid {pid}) is {'alive' if ctx.remote.alive(pid) else 'gone'}", p.brief()]
        t_break = time.monotonic()
        p.brk()
        rc = p.finish(60)
        seconds = p.ended - t_break
        stop = [] if rc == 130 and started else [p.brief()]
        if started and ctx.remote.alive(started[1]):
            stop.append(f"pid {started[1]} still alive after the tool exited")
        if seconds > 1:
            stop.append(f"the tool took {seconds:.1f}s to exit after Ctrl+Break, not within 1 s")
        return boot, replace, stop + ctx.leftovers()
    finally:
        kill_tier0(ctx)  # never left running, whatever happened above


def check_tier0_run_replaces_run(ctx):
    """Two qclr-run runs of the Tier 0 app: the second, started once the first's PID is known, stops the first (exit
    143, "stopping the previous run ... (pid N)", its program gone); Ctrl+Break then stops the second (130)."""
    if why := tier0_skip_reason(ctx.a):
        raise Skip(why)
    if not tier0_exe(ctx, T0_APP, ctx.arch).is_file():
        raise RuntimeError("no T0Ticker build from tier0/run")
    args = ["run", "--runtime", "native", "--app-name", T0_APP, "-v",
            *[x for arch in ("x86_64", "aarch64") for x in ("--executable", f"{arch}|{tier0_exe(ctx, T0_APP, arch)}")],
            "--", "600"]
    try:
        a = ctx.qclr_live("tier0-run-older", *args)
        ma = a.wait_for(STARTED.pattern, "err", 60)
        if not ma:
            a.kill()
            a.finish()
            return [f"the first run didn't start: {a.brief()}"]
        b = ctx.qclr_live("tier0-run-newer", *args)
        rc_a = a.finish(60)
        mb = b.wait_for(STARTED.pattern, "err", 60)
        b.wait_for(r"^tick 1$", "out", 30)
        b.brk()
        rc_b = b.finish(60)
        problems = [] if rc_a == 143 and rc_b == 130 and mb and \
            re.search(rf"stopping the previous run of {T0_APP} on {TARGET} \(pid {ma[1]}\)", b.text("err")) \
            else [f"older {a.brief()}", f"newer {b.brief()}"]
        problems += [f"pid {m[1]} is alive" for m in (ma, mb) if m and ctx.remote.alive(m[1])]
        return problems + ctx.leftovers()
    finally:
        kill_tier0(ctx)


def check_tier0_clean_all(ctx):
    """After hygiene/clean-all, with only the Tier 0 app deployed: clean --all deletes its folder and its deployed
    line, and there is no runtime to delete (Tier 0 never uploads one)."""
    if why := tier0_skip_reason(ctx.a):
        raise Skip(why)
    r = ctx.qclr("tier0-clean-all", "clean", TARGET, "--all")
    names, rest, apps = ctx.runtimes(), ctx.deployed(), ctx.ls(f"{ctx.phys}/apps")
    return [] if r.rc == 0 and f"deleted app {T0_APP}-native" in r.out and "deleted runtime" not in r.out and \
        not names and not rest and not apps else [f"runtimes {sorted(names)}, deployed {rest}, apps {sorted(apps)}",
                                                  r.brief()]


TIER0_CHECKS = [(("tier0/run", "tier0/args", "tier0/checks", "tier0/fail-fast"), check_tier0_runs),
                ("tier0/run-replaces-run", check_tier0_run_replaces_run),
                (("tier0/deploy-run-sh", "tier0/replace", "tier0/ctrl-break"), check_tier0_boot),
                ("tier0/clean-all", check_tier0_clean_all)]


def free_local_port():
    """A port free on this PC's 127.0.0.1 a moment ago."""
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def check_hygiene(ctx):
    decoy = [] if ctx.decoy_pid and ctx.remote.alive(ctx.decoy_pid) else [f"the decoy runner (pid {ctx.decoy_pid}) is gone"]
    left = ctx.leftovers() + ctx.stray_left()
    return decoy, left, check_deploy_dir_gone(ctx), check_clean_all(ctx)


def check_deploy_dir_gone(ctx):
    """A deploy folder that no longer exists keeps nothing: clean --runtimes prunes its runtime, clean --apps drops
    its deployed line. The live deploy folder (sdk/deploy-dir's) and its runtime stay."""
    gone, live = f"{ROOT}-dd3", f"{ctx.tmp_phys}/{ROOT.rsplit('/', 1)[1]}-dd"
    r = ctx.dotnet("hygiene-deploy-dir-gone", "build", "Multi", "-t:QClrDeploy", "-f", NANO,
                   f"-p:QClrDeployDir={gone}", f"-p:QClrInterpreterBuild={ctx.fake}{os.sep}", "-nologo")
    folder, _ = deploy_folder(r)
    line = deployed_line(ctx, folder) if folder else []
    own = line[0][0] if len(line) == 1 else None
    problems = [] if r.rc == 0 and own and own != ctx.real else [f"deployed lines {line}", r.brief()]
    ctx.remote.run(f"rm -rf {gone}; sync")
    rr = ctx.qclr("hygiene-clean-runtimes", "clean", TARGET, "--runtimes")
    names = ctx.runtimes()
    if not (rr.rc == 0 and own and f"deleted runtime {own}" in rr.out and own not in names and ctx.real in names):
        problems += [f"runtimes after clean --runtimes {sorted(names)}", rr.brief()]
    apps = ctx.ls(f"{ctx.phys}/apps")
    ra = ctx.qclr("hygiene-clean-apps", "clean", TARGET, "--apps")
    deleted = set(re.findall(r"^deleted app (\S+)$", ra.out, re.M))
    rest = ctx.deployed()
    if not (ra.rc == 0 and deleted == apps and not ctx.ls(f"{ctx.phys}/apps") and folder
            and all(d[1] != folder for d in rest) and rest == [(ctx.real, live)]):
        problems += [f"apps {sorted(apps)}, deleted {sorted(deleted)}, deployed after clean --apps {rest}", ra.brief()]
    return problems


def check_clean_all(ctx):
    """With the last deploy folder deleted too, clean --all leaves no runtime and an empty deployed file."""
    ctx.remote.run(f"rm -rf {ROOT}-dd; sync")
    r = ctx.qclr("clean-all", "clean", TARGET, "--all")
    names, rest = ctx.runtimes(), ctx.deployed()
    return [] if r.rc == 0 and f"deleted runtime {ctx.real}" in r.out and not names and not rest and \
        not ctx.ls(f"{ctx.phys}/apps") else [f"runtimes left {sorted(names)}, deployed {rest}", r.brief()]


def cleanup(ctx):
    for p in list(ctx.live):
        try:
            p.kill()
            p.finish(10)
        except Exception:  # best effort: everything below still runs
            pass
    if ctx.phys:
        ctx.kill_ours()
        ctx.end_strays(ctx.strays)  # already ended unless a check crashed; each PID's identity is checked again
        rc, out, err = ctx.remove_remote()
        if rc or ctx.remote.out(f"ls -d {ROOT} {ROOT}-* 2>/dev/null").strip():
            print(f"warning: could not remove {ROOT}* from the target: {(out + err).strip()}", flush=True)


def main():
    started = time.monotonic()
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--host", required=True)
    ap.add_argument("--known-hosts", type=Path, required=True)
    ap.add_argument("--identity", type=Path, default=DEFAULT_IDENTITY)
    ap.add_argument("--interpreter", default=str(DEFAULT_INTERPRETER))
    ap.add_argument("--debug-interpreter", default=str(DEFAULT_DEBUG_INTERPRETER))
    ap.add_argument("--mono-runtime")
    ap.add_argument("--allow-mono-skip", action="store_true")
    ap.add_argument("--sdp", type=Path)
    ap.add_argument("--linux-lib", type=Path, default=DEFAULT_LINUX_LIB)
    ap.add_argument("--corelib", type=Path, default=sdk.DEFAULT_CORELIB)
    ap.add_argument("--mdp", type=Path, default=sdk.DEFAULT_MDP)
    ap.add_argument("--work", type=Path, default=DEFAULT_WORK)
    ap.add_argument("--only", choices=["tier0"], help="after the setup, run only this section's checks")
    a = ap.parse_args()
    if os.name != "nt":
        fail("Windows only (CTRL_BREAK_EVENT, taskkill)")
    a.corelib, a.mdp, a.known_hosts, a.identity = (a.corelib.resolve(), a.mdp.resolve(), a.known_hosts.resolve(),
                                                   a.identity.expanduser().resolve())
    a.interpreter = str(Path(a.interpreter).resolve())
    a.debug_interpreter = str(Path(a.debug_interpreter).resolve())
    a.sdp = a.sdp.resolve() if a.sdp else None
    a.linux_lib = a.linux_lib.resolve()
    for f in [*(a.corelib / f"mscorlib.{e}" for e in ("dll", "pe", "pdbx")), a.mdp / sdk.MDP_DLL, a.known_hosts,
              a.identity, sdk.SDK_PROJ]:
        if not f.is_file():
            fail(f"missing {f}")
    for tool in ("dotnet", "ssh", "taskkill"):
        if shutil.which(tool) is None:
            fail(f"{tool} is not on PATH")
    work = a.work.resolve()
    prepare_work(work)
    ctx = Context(a, work)

    probe_target(ctx)
    real = Path(ctx.interpreter.replace("{arch}", ctx.arch))
    for f in (real / "bin" / RUNNER, real / "lib" / "nanoFramework.nanoCLR.so"):
        if not f.is_file():
            fail(f"missing {f} (--interpreter)")
    debug_build = Path(ctx.debug_interpreter.replace("{arch}", ctx.arch))
    for f in (debug_build / "bin" / RUNNER, debug_build / "lib" / "nanoFramework.nanoCLR.so",
              debug_build / "native_assemblies.json"):
        if not f.is_file():
            fail(f"missing {f} (--debug-interpreter)")
    if a.mono_runtime:
        mono = Path(a.mono_runtime.replace("{arch}", ctx.arch)).resolve()
        if not (mono / MONO).is_file() or not (mono / ".qclr-mono-runtime").is_file():
            fail(f"{mono} isn't a runtime-only Mono stage (mono_qnx_run.py --runtime-only --libs-pack ...)")
        a.mono_runtime = str(Path(a.mono_runtime).resolve())
        ctx.mono_current = a.mono_runtime
    free = free_kib(ctx)
    if free < NANO_ROOM:
        fail(f"the target's /tmp has {free} KiB free; the nanoCLR checks need {NANO_ROOM}")
    if not a.mono_runtime:
        ctx.mono_skip = "no --mono-runtime"
    else:
        need = sum(-(-f.stat().st_size // 4096) * 4 for f in mono.rglob("*") if f.is_file()) + MONO_MARGIN  # 4 KiB blocks
        if free < need:
            ctx.mono_skip = f"the target's /tmp has {free} KiB free and the Mono checks need about {need}"
    if ctx.mono_skip:
        print(f"the Mono checks are skipped: {ctx.mono_skip}"
              + (" (a failure: --mono-runtime was given, without --allow-mono-skip)"
                 if a.mono_runtime and not a.allow_mono_skip else ""), flush=True)
    if not ctx.mono_skip and (why := linux_skip(ctx)):
        print(f"the native/linux-warns check is skipped: {why}", flush=True)

    check = Checks()
    section_times = {}

    def run(names, func, *args):
        names = (names,) if isinstance(names, str) else names
        t0 = time.monotonic()
        try:
            results = func(*args)
            for name, problems in zip(names, (results,) if len(names) == 1 else results):
                check(name, problems)
        except Skip as e:
            for name in names:
                check.skip(name, str(e))
        except Exception as e:  # a crashed check fails; the others still run
            for name in names:
                check(name, [f"crashed: {e!r}"])
        section = names[0].split("/")[0]
        section_times[section] = section_times.get(section, 0) + time.monotonic() - t0

    try:  # the setup too: a failure there (fail() is a SystemExit) still ends the decoy and removes the folders
        pack_sdk(ctx)
        write_projects(ctx)
        make_interpreters(ctx)
        start_decoy(ctx)
        print(f"setup: QClr.Sdk {ctx.version}, target {a.host} ({ctx.arch}, /tmp -> {ctx.tmp_phys}, {free} KiB "
              f"free), decoy pid {ctx.decoy_pid}, {time.monotonic() - started:.0f} s", flush=True)
        if a.only == "tier0":  # the targets/ section's target add, as setup: the Tier 0 checks use that target
            shutil.copy(a.known_hosts, ctx.known)
            r = ctx.qclr("target-add", *add_args(ctx, TARGET, ctx.known))
            if r.rc:
                fail(f"qclr-run target add failed: {r.brief()}")
        if a.only != "tier0":  # --only tier0: the setup, then the Tier 0 checks alone
            run(("targets/add-known", "targets/add-unknown", "targets/add-wrong-key", "targets/add-pinned", "targets/list"),
                check_targets, ctx)
            run(("hostkeys/changed", "hostkeys/revoked", "hostkeys/unknown-host"), check_hostkeys, ctx)
            run(("runs/first-upload", "runs/filtered", "runs/rerun"), check_first_runs, ctx)
            run(("runs/live-output", "runs/ctrl-break"), check_ctrl_break, ctx)
            run("runs/replace", check_replace, ctx)
            run(("runs/killed-chatty", "runs/killed-silent"), check_killed, ctx)
            run("runs/reused-pid", check_reused_pid, ctx)
            run(("locks/stale-dead", "locks/stale-recycled"), check_stale_locks, ctx)
            run(("locks/live-wait", "locks/holder-gone"), check_live_lock, ctx)
            run("locks/contention", check_contention, ctx)
            run("locks/same-app", check_same_app, ctx)
            run("locks/unlock", check_unlock, ctx)
            run(("errors/args-nanoclr", "errors/env-name", "errors/no-interpreter", "errors/unknown-target",
                 "errors/no-target"), check_errors, ctx)
            run(("roots/symlink", "roots/group-writable", "roots/other-owner", "roots/unmarked", "roots/slash"),
                check_roots, ctx)
            run("updates/changed-file", check_changed_file, ctx)
            run("updates/out-of-space", check_out_of_space, ctx)
            run("updates/killed-upload", check_killed_upload, ctx)
            run("updates/prune-back", check_prune_back, ctx)
            run(("sdk/run", "sdk/rsp-env", "sdk/verbose"), check_sdk_runs, ctx)
            run(("sdk/deploy", "sdk/run-sh-env", "sdk/deployed-once"), check_sdk_deploy, ctx)
            run("sdk/clean-runtimes", check_clean_runtimes, ctx)
            run(("sdk/deploy-dir", "sdk/deploy-dir-inside"), check_deploy_dir, ctx)
            run("sdk/deploy-dir-user-part", check_deploy_dir_user_part, ctx)
            run(("sdk/redeploy-interpreter", "sdk/run-rewrites-deployed"), check_sdk_redeploys, ctx)
            run(("sdk/multi-nano", "sdk/run-local"), check_sdk_misc, ctx)
            run("sdk/changed-source", check_changed_source, ctx)
            run(("sdk-errors/args", "sdk-errors/unknown-target", "sdk-errors/run-local-nano", "sdk-errors/no-run-tool",
                 "sdk-errors/no-interpreter", "sdk-errors/deploy-error", "sdk-errors/deploy-dir-multi",
                 "sdk-errors/env-include", "sdk-errors/deploy-library", "sdk-errors/no-mono-runtime",
                 "sdk-errors/mono-runtime-unset"), check_sdk_errors, ctx)
            mono_checks = [(("mono/run", "mono/stderr", "mono/cwd", "mono/rerun", "mono/search-paths", "mono/exit-code",
                             "mono/exception"), check_mono_runs), (("mono/ctrl-break", "mono/killed-silent"), check_mono_stops),
                           ("mono/deploy-run-sh", check_mono_deploy), ("mono/multi-alternate", check_multi_alternate),
                           ("mono/runtime-change", check_mono_runtime_change),
                           # native libraries need Mono; after runtime-change, on the runtime it left on the target
                           (("native/run", "native/user-ld-path", "native/missing-needed"), check_native_loads),
                           (("native/wrong-machine", "native/other-arch-only", "native/executable-refused"),
                            check_native_refusals),
                           ("native/rpath-warns", check_native_rpath),
                           (("native/deploy-run-sh", "native/redeploy-drops"), check_native_deploy),
                           ("native/symlinked-native", check_native_symlinked),
                           ("native/linux-warns", check_native_linux),
                           (("debug/attach", "debug/stdin-stop", "debug/timeout", "debug/busy-port"), check_debug),
                           ("debug/remote-port-busy", check_debug_remote_port)]
            for names, func in mono_checks:
                if ctx.mono_skip:
                    for name in (names,) if isinstance(names, str) else names:
                        check.skip(name, ctx.mono_skip)
                else:
                    run(names, func, ctx)
            run(("nanodebug/attach", "nanodebug/deployed-run-sh", "nanodebug/wrong-token-stop", "nanodebug/timeout",
                 "nanodebug/normal-after", "nanodebug/no-debugger-build"), check_nano_debug, ctx)
            run("sdk/run-sh-boot", check_run_sh_boot, ctx)  # after the Mono checks: its clean --apps empties apps/
            run("sdk/deploy-dir-boot", check_deploy_dir_boot, ctx)  # its clean --runtimes prunes the Mono runtime too
            run(("hygiene/decoy", "hygiene/nothing-left", "hygiene/deploy-dir-gone", "hygiene/clean-all"),
                check_hygiene, ctx)
        # Tier 0 last: it needs no runtime, so it runs on the root hygiene/clean-all emptied, and its own clean --all
        # must find no runtime to delete
        for names, func in TIER0_CHECKS:
            run(names, func, ctx)
    finally:
        cleanup(ctx)
    finish(a, ctx, check, section_times, started, work, {"tier0": SECTIONS["tier0"]} if a.only == "tier0" else SECTIONS)


def finish(a, ctx, check, section_times, started, work, sections):
    """Prints the section and summary lines and exits: 0 only if every expected check of sections passed or was
    skipped as allowed."""
    expected_total = sum(sections.values())
    for section, expected in sections.items():
        print(f"[RUN] section {section}: pass={check.count('ok', section)} fail={check.count('fail', section)} "
              f"skip={check.count('skip', section)} expected={expected} time={section_times.get(section, 0):.0f}s")
    passed, failed, skipped = check.count("ok"), check.count("fail"), check.count("skip")
    print(f"[RUN] summary pass={passed} fail={failed} skip={skipped} expected={expected_total} "
          f"time={time.monotonic() - started:.0f}s")
    # Mono checks skipped although --mono-runtime was given (no room on the target) fail the run unless allowed
    mono_skip_fails = bool(a.mono_runtime and ctx.mono_skip and not a.allow_mono_skip)
    if mono_skip_fails:
        print(f"[RUN] the Mono checks were skipped although --mono-runtime was given ({ctx.mono_skip}): exit 1 "
              f"(--allow-mono-skip accepts that)")
    print(f"output: {work}")
    sys.exit(0 if failed == 0 and passed + skipped == len(check.results) == expected_total and not mono_skip_fails
             else 1)


if __name__ == "__main__":
    main()
