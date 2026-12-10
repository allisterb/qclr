// On-target checks for task 0023 step 1, run by tools/qclr_vision_test.py. Each check prints
// "[VC] check name=<name> pass=<0|1> value=<n>"; the exit status is 0 only if every check passed.
//
//   VisionChecks shm             SharedMemory: names, sizes, create, seal (the creator can't resize), bytes, 32-bit
//                                access, stale replacement, unlink. Leaves /qclr-vc (64 KiB: 'QVF1' at 0,
//                                (i * 7) & 0xFF from 64) for a second process to read
//   VisionChecks shm-resize      a second process opens /qclr-vc read-write: shrinking and growing it both fail
//   VisionChecks shm-bad <off>   ReadUInt32 at <off> in a 4 KiB object (-4 is passed as 'm4'): fails fast unless valid
//   VisionChecks pulses          ReceiveAnyUntil, SenderPid, negative codes, Process.Id
//   VisionChecks server          prints "[VC] server chid=<n>", then waits up to 10 s for two pulses (code 5, value =
//                                the sender's pid) from one client: SenderPid names the client, not this process, and
//                                both carry the same scoid
//   VisionChecks client <pid> <chid>   sends the server those two pulses
//   VisionChecks pool <n> <k>    a channel with a pool of n pulses gets k pulses from this process before any receive:
//                                the process must survive (a full pool refuses sends, never SIGKILLs); prints what
//                                arrived; after the drain, n more sends must all succeed and arrive (pulses recycle)
using System;
using System.Runtime.InteropServices;
using QClr.Rt;
using QClr.Rt.Qnx;

static class Program
{
    const string Name = "/qclr-vc";
    const string Stale = "/qclr-vc-stale";
    const int Size = 65536;
    const int ETIMEDOUT = 260;
    const int ENOENT = 2;
    const int EPERM = 1; // what a sealed object's ftruncate gives (step 0)
    static int failures;

    [Allocates]
    static int Main()
    {
        if (Runtime.ArgumentCount < 2)
        {
            return Usage();
        }

        var mode = Runtime.Argument(1);
        if (Is(mode, "shm") && Runtime.ArgumentCount == 2)
        {
            Shm();
        }
        else if (Is(mode, "shm-resize") && Runtime.ArgumentCount == 2)
        {
            int shrink = ResizeVc(4096), grow = ResizeVc(2 * Size);
            Check("other_shrink_refused", shrink == EPERM, shrink);
            Check("other_grow_refused", grow == EPERM, grow);
        }
        else if (Is(mode, "shm-bad") && Runtime.ArgumentCount == 3)
        {
            return ShmBad();
        }
        else if (Is(mode, "pulses") && Runtime.ArgumentCount == 2)
        {
            Pulse();
        }
        else if (Is(mode, "server") && Runtime.ArgumentCount == 2)
        {
            Server();
        }
        else if (Is(mode, "client") && Runtime.ArgumentCount == 4 && Parse(2, out int pid) && Parse(3, out int chid))
        {
            Client(pid, chid);
        }
        else if (Is(mode, "pool") && Runtime.ArgumentCount == 4 && Parse(2, out int pool) && Parse(3, out int count))
        {
            Pool(pool, count);
        }
        else
        {
            return Usage();
        }

        Runtime.Write("[VC] done failures=");
        Runtime.Write(failures);
        Runtime.WriteLine("");
        return failures == 0 ? 0 : 1;
    }

    [Allocates]
    static void Shm()
    {
        var none = default(SharedMemory);
        Check("shm_default", !none.IsOpen && none.Size == 0 && none.Bytes.Length == 0);
        Check("shm_name_no_slash", SharedMemory.Create("qclr-vc", Size, out _) == Libc.EINVAL);
        Check("shm_name_slash_only", SharedMemory.Create("/", Size, out _) == Libc.EINVAL);
        Check("shm_name_control", SharedMemory.Create("/qclr\tvc", Size, out _) == Libc.EINVAL);
        Check("shm_name_non_ascii", SharedMemory.Create("/qclr-é", Size, out _) == Libc.EINVAL);
        Check("shm_name_null", SharedMemory.Create(null, Size, out _) == Libc.EINVAL);
        Check("shm_name_too_long", SharedMemory.Create(
            "/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            Size, out _) == SharedMemory.ENAMETOOLONG);
        const string Longest =
            "/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        int longest = SharedMemory.Create(Longest, 4096, out _);
        Check("shm_name_max", Longest.Length == SharedMemory.NameMax && longest == 0, longest);
        Check("shm_name_max_unlink", SharedMemory.Unlink(Longest) == 0);
        Check("shm_size_zero", SharedMemory.Create(Name, 0, out _) == Libc.EINVAL);
        Check("shm_size_negative", SharedMemory.Create(Name, -1, out _) == Libc.EINVAL);

        int error = SharedMemory.Create(Name, Size, out var memory);
        Check("shm_create", error == 0 && memory.IsOpen && memory.Size == Size && memory.Bytes.Length == Size, error);
        int resize = ResizeVc(4096);
        Check("shm_creator_resize_refused", resize == EPERM && memory.Size == Size, resize);
        Check("shm_zeroed", memory.Bytes[0] == 0 && memory.Bytes[Size / 2] == 0 && memory.Bytes[Size - 1] == 0);

        memory.WriteUInt32(Size - 4, 0xDEADBEEF);
        memory.WriteUInt32(4, 0x01020304);
        var bytes = memory.Bytes;
        Check("shm_word_roundtrip", memory.ReadUInt32(Size - 4) == 0xDEADBEEF && memory.ReadUInt32(4) == 0x01020304);
        Check("shm_word_little_endian", bytes[4] == 4 && bytes[5] == 3 && bytes[6] == 2 && bytes[7] == 1);
        var copy = memory;
        Check("shm_copy_agrees", copy.ReadUInt32(4) == 0x01020304 && copy.Bytes.Length == Size);

        // the pattern the second process checks: magic last, after a barrier (the protocol's creation order)
        for (int i = 64; i < Size; i++)
        {
            bytes[i] = (byte)(i * 7);
        }

        SharedMemory.Barrier();
        memory.WriteUInt32(0, 0x31465651); // 'QVF1'

        // a stale object of the same name is replaced; the old mapping stays valid and unshared with the new one
        error = SharedMemory.Create(Stale, 4096, out var first);
        first.WriteUInt32(0, 0x11111111);
        int again = SharedMemory.Create(Stale, 4096, out var second);
        Check("shm_stale_replaced", error == 0 && again == 0 && second.ReadUInt32(0) == 0, again);
        second.WriteUInt32(0, 0x22222222);
        Check("shm_stale_old_mapping", first.ReadUInt32(0) == 0x11111111);
        Check("shm_unlink", SharedMemory.Unlink(Stale) == 0);
        Check("shm_unlink_again", SharedMemory.Unlink(Stale) == ENOENT);
        Check("shm_unlink_bad_name", SharedMemory.Unlink("x") == Libc.EINVAL);
        Check("shm_after_unlink_mapping", second.ReadUInt32(0) == 0x22222222);
    }

    [Allocates]
    static int ShmBad()
    {
        var text = Runtime.Argument(2);
        int offset;
        if (Is(text, "m4"))
        {
            offset = -4;
        }
        else if (!Parse(2, out offset))
        {
            return Usage();
        }

        int error = SharedMemory.Create("/qclr-vc-bad", 4096, out var memory);
        if (error != 0)
        {
            Check("shm_bad_create", false, error);
            return 1;
        }

        uint word = memory.ReadUInt32(offset);
        Runtime.Write("[VC] read offset=");
        Runtime.Write(offset);
        Runtime.Write(" value=");
        Runtime.Write(word);
        Runtime.WriteLine("");
        return 0;
    }

    [Allocates]
    static void Pulse()
    {
        Check("process_id", Process.Id > 0, Process.Id);
        Check("pool_negative", Pulses.CreateChannel(true, -1) == -Libc.EINVAL);

        int chid = Pulses.CreateChannel();
        int coid = Pulses.Connect(0, chid);
        Check("channel", chid >= 0 && coid >= 0, chid);

        // a passed deadline on an empty channel returns at once
        long start = Clock.MonotonicNanoseconds;
        int error = Pulses.ReceiveAnyUntil(chid, start, out _, out _, out _);
        long elapsed = Clock.MonotonicNanoseconds - start;
        Check("poll_empty", error == ETIMEDOUT, error);
        Check("poll_empty_fast", elapsed < 1000000, elapsed);

        Check("send", Pulses.Send(coid, 7, 42, -1) == 0);
        error = Pulses.ReceiveAnyUntil(chid, 0, out int code, out int value, out int scoid);
        Check("any_code", error == 0 && code == 7 && value == 42, error);
        int pid = Pulses.SenderPid(scoid);
        Check("sender_pid", pid == Process.Id, pid);
        Check("sender_pid_bogus", Pulses.SenderPid(scoid + 1000) < 0, Pulses.SenderPid(scoid + 1000));

        Check("send_negative_value", Pulses.Send(coid, 3, -123456, -1) == 0);
        error = Pulses.ReceiveAnyUntil(chid, 0, out code, out value, out _);
        Check("negative_value", error == 0 && code == 3 && value == -123456, value);

        // kernel-range (negative) codes come back too, one per call, in order
        int raw = SendRaw(coid, -5, 11);
        Check("raw_negative_send", raw == 0, raw);
        error = Pulses.Send(coid, 9, 12, -1);
        int first = Pulses.ReceiveAnyUntil(chid, 0, out int code1, out int value1, out _);
        int second = Pulses.ReceiveAnyUntil(chid, 0, out int code2, out int value2, out _);
        int third = Pulses.ReceiveAnyUntil(chid, 0, out _, out _, out _);
        Check("negative_code_returned", first == 0 && code1 == -5 && value1 == 11, code1);
        Check("negative_then_next", error == 0 && second == 0 && code2 == 9 && value2 == 12, code2);
        Check("drained", third == ETIMEDOUT, third);

        Check("send_code_range", Pulses.Send(coid, 128, 0, -1) == Libc.EINVAL);
        Pulses.Disconnect(coid);
        Pulses.DestroyChannel(chid);
    }

    [Allocates]
    static void Pool(int pool, int count)
    {
        int chid = Pulses.CreateChannel(true, pool);
        int coid = Pulses.Connect(0, chid);
        Check("pool_channel", chid >= 0 && coid >= 0, chid);
        int sendErrors = 0, lastError = 0;
        for (int i = 0; i < count; i++)
        {
            int error = Pulses.Send(coid, 10, i, -1);
            if (error != 0)
            {
                sendErrors++;
                lastError = error;
            }
        }

        int received = 0, inOrder = 1, code, value;
        while (Pulses.ReceiveAnyUntil(chid, 0, out code, out value, out _) == 0)
        {
            inOrder &= code == 10 && value == received ? 1 : 0;
            received++;
        }

        Runtime.Write("[VC] pool size=");
        Runtime.Write(pool);
        Runtime.Write(" sent=");
        Runtime.Write(count);
        Runtime.Write(" send_errors=");
        Runtime.Write(sendErrors);
        Runtime.Write(" last_error=");
        Runtime.Write(lastError);
        Runtime.Write(" received=");
        Runtime.Write(received);
        Runtime.WriteLine("");
        Check("pool_survived", true);
        Check("pool_bounded", pool == 0 || received <= pool, received);
        Check("pool_first_in_order", inOrder == 1);

        // received pulses return to the pool: a full pool's worth goes through again
        int refill = pool == 0 ? count : pool, refillErrors = 0, refilled = 0;
        for (int i = 0; i < refill; i++)
        {
            refillErrors += Pulses.Send(coid, 11, i, -1) == 0 ? 0 : 1;
        }

        while (Pulses.ReceiveAnyUntil(chid, 0, out code, out value, out _) == 0)
        {
            refilled += code == 11 ? 1 : 0;
        }

        Check("pool_recycled", refillErrors == 0 && refilled == refill, refilled);
    }

    [Allocates]
    static void Server()
    {
        int chid = Pulses.CreateChannel();
        Runtime.Write("[VC] server chid=");
        Runtime.Write(chid);
        Runtime.WriteLine("");
        long deadline = Clock.MonotonicNanoseconds + 10_000_000_000;
        int first = Pulses.ReceiveAnyUntil(chid, deadline, out int code1, out int value1, out int scoid1);
        int pid = Pulses.SenderPid(scoid1);
        int second = Pulses.ReceiveAnyUntil(chid, deadline, out int code2, out int value2, out int scoid2);
        Check("server_received", first == 0 && second == 0 && code1 == 5 && code2 == 5, first != 0 ? first : second);

        // once the client has gone, its scoid names nobody
        Clock.SleepUntil(Clock.MonotonicNanoseconds + 3_000_000_000);
        int gone = Pulses.SenderPid(scoid1);
        Check("server_sender_gone", gone < 0, gone);
        Check("server_sender_pid", pid == value1 && pid != Process.Id, pid);
        Check("server_same_scoid", scoid1 == scoid2 && value1 == value2, scoid2);
        Pulses.DestroyChannel(chid);
    }

    [Allocates]
    static void Client(int pid, int chid)
    {
        int coid = Pulses.Connect(pid, chid);
        Check("client_connect", coid >= 0, coid);
        Check("client_send", Pulses.Send(coid, 5, Process.Id, -1) == 0 && Pulses.Send(coid, 5, Process.Id, -1) == 0);

        // stay connected while the server asks who sent them: a scoid outlives neither the connection nor the process
        Clock.SleepUntil(Clock.MonotonicNanoseconds + 2_000_000_000);
        Pulses.Disconnect(coid);
    }

    // SAFETY: integers only; the C helper passes them to MsgSendPulse and touches no memory of ours.
    [DllImport("vision_checks", EntryPoint = "vision_checks_send_raw_pulse")]
    static extern int SendRaw(int coid, int code, int value);

    // SAFETY: an integer only; the C helper opens /qclr-vc itself and touches no memory of ours.
    [DllImport("vision_checks", EntryPoint = "vision_checks_resize_vc")]
    static extern int ResizeVc(int size);

    static void Check(string name, bool pass, long value = 0)
    {
        Runtime.Write("[VC] check name=");
        Runtime.Write(name);
        Runtime.Write(pass ? " pass=1 value=" : " pass=0 value=");
        Runtime.Write(value);
        Runtime.WriteLine("");
        failures += pass ? 0 : 1;
    }

    static bool Is(ReadOnlySpan<byte> text, string literal)
    {
        if (text.Length != literal.Length)
        {
            return false;
        }

        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != literal[i])
            {
                return false;
            }
        }

        return true;
    }

    static bool Parse(int index, out int value)
    {
        var text = Runtime.Argument(index);
        value = 0;
        // up to 9 digits: QNX pids have 8
        if (text.Length == 0 || text.Length > 9)
        {
            return false;
        }

        foreach (byte c in text)
        {
            if (c < '0' || c > '9')
            {
                return false;
            }

            value = value * 10 + (c - '0');
        }

        return true;
    }

    static int Usage()
    {
        Runtime.WriteLine(
            "usage: VisionChecks shm | shm-resize | shm-bad <offset|m4> | pulses | server | client <pid> <chid> | pool <size> <count>");
        return 2;
    }
}
