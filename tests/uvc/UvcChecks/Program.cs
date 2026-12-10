// On-target checks for task 0022 step 3, run by tools/qclr_uvc_test.py. Each check prints
// "[UVC] check name=<name> pass=<0|1> value=<n>"; the exit status is 0 only if every check passed.
//
//   UvcChecks files <dir>                        FileWriter: errors, stale copies, slots (writes <dir>/written.txt)
//   UvcChecks nodevice                           Open with no camera: NoDevice within the timeout plus 1 s
//   UvcChecks camera                             busy start, small storage, stale copies, a bigger second mode
//   UvcChecks busy <evtprio|0> <frames> <workMs> CPU work after each frame at the caller's priority (evtprio 0: the
//                                                default): frames keep coming, losses are counted, not errors
//                                                ("[UVC] busy ..." line)
using System;
using QClr.Rt;
using QClr.Rt.Qnx;
using QClr.Usb.Video;

[System.Runtime.CompilerServices.InlineArray(640 * 480 * 2 * 2)]
struct FrameStorage
{
    private byte element;
}

static class Program
{
    static FrameStorage storage;
    static int failures;

    [Allocates]
    static int Main()
    {
        if (Runtime.ArgumentCount < 2)
        {
            return Usage();
        }

        var mode = Runtime.Argument(1);
        if (Is(mode, "files") && Runtime.ArgumentCount == 3)
        {
            Files(Runtime.Argument(2));
        }
        else if (Is(mode, "nodevice") && Runtime.ArgumentCount == 2)
        {
            NoDevice();
        }
        else if (Is(mode, "camera") && Runtime.ArgumentCount == 2)
        {
            Camera();
        }
        else if (Is(mode, "busy") && Runtime.ArgumentCount == 5 && Parse(2, out int priority) &&
            Parse(3, out int frames) && Parse(4, out int workMs) && frames > 0)
        {
            Busy(priority, frames, workMs);
        }
        else
        {
            return Usage();
        }

        Runtime.Write("[UVC] done failures=");
        Runtime.Write(failures);
        Runtime.WriteLine("");
        return failures == 0 ? 0 : 1;
    }

    [Allocates]
    static void Files(ReadOnlySpan<byte> dir)
    {
        Span<byte> path = stackalloc byte[FileWriter.PathMax + 16];

        var closed = default(FileWriter);
        Check("file_default_closed", !closed.IsOpen && closed.Write("x") == FileWriter.EBADF &&
            closed.Close() == FileWriter.EBADF);

        int error = FileWriter.Create(Join(dir, "/written.txt", path), out var writer);
        Check("file_create", error == 0 && writer.IsOpen, error);
        error = writer.Write("hello ");
        error = error != 0 ? error : writer.WriteDecimal(-42);
        error = error != 0 ? error : writer.Write(" ");
        error = error != 0 ? error : writer.WriteDecimal(long.MaxValue);
        error = error != 0 ? error : writer.Write(" ");
        error = error != 0 ? error : writer.WriteDecimal(long.MinValue);
        error = error != 0 ? error : writer.Write(" ");
        error = error != 0 ? error : writer.WriteDecimal(0);
        error = error != 0 ? error : writer.Write("\n");
        Check("file_write", error == 0, error);

        // a copy shares the handle: disposing it closes the file for both. stale keeps the old handle's number (Close
        // zeroes only the copy it's called on), so the generation check is what rejects it below.
        var copy = writer;
        var stale = writer;
        copy.Dispose();
        Check("file_copy_disposed_write", writer.Write("x") == FileWriter.EBADF);
        Check("file_copy_disposed_close", writer.Close() == FileWriter.EBADF && !writer.IsOpen);

        // the lowest free slot is reused (the only one opened so far), with a new generation: stale stays stale
        error = FileWriter.Create(Join(dir, "/reused.txt", path), out var reused);
        Check("file_reuse_create", error == 0, error);
        Check("file_reuse_stale_copy", !stale.IsOpen && stale.Write("x") == FileWriter.EBADF &&
            stale.Close() == FileWriter.EBADF && reused.Write("ok\n") == 0);
        Check("file_write_null", reused.Write((string)null) == Libc.EINVAL);
        Check("file_reuse_close", reused.Close() == 0);

        Span<byte> tooLong = stackalloc byte[FileWriter.PathMax];
        tooLong.Fill((byte)'a');
        Check("file_path_max", FileWriter.Create(tooLong, out _) == FileWriter.ENAMETOOLONG);
        Check("file_non_ascii", FileWriter.Create(Join(dir, "/é", path), out _) == Libc.EINVAL);
        Check("file_non_ascii_string", FileWriter.Create("/tmp/é", out _) == Libc.EINVAL);
        Check("file_nul", FileWriter.Create("/tmp/a\0b", out _) == Libc.EINVAL);
        Check("file_null", FileWriter.Create((string)null, out _) == Libc.EINVAL);
        error = FileWriter.Create(Join(dir, "/missing/x", path), out _);
        Check("file_missing_dir", error == Libc.ENOENT, error);

        error = FileWriter.Create("/dev/null", out var devNull);
        Check("file_string_path", error == 0 && devNull.Write("x") == 0 && devNull.Close() == 0, error);

        // every slot open, then one more
        var a = default(FileWriter); var b = default(FileWriter); var c = default(FileWriter);
        var d = default(FileWriter); var e = default(FileWriter); var f = default(FileWriter);
        var g = default(FileWriter); var h = default(FileWriter);
        int opened = (FileWriter.Create("/dev/null", out a) == 0 ? 1 : 0) +
            (FileWriter.Create("/dev/null", out b) == 0 ? 1 : 0) + (FileWriter.Create("/dev/null", out c) == 0 ? 1 : 0) +
            (FileWriter.Create("/dev/null", out d) == 0 ? 1 : 0) + (FileWriter.Create("/dev/null", out e) == 0 ? 1 : 0) +
            (FileWriter.Create("/dev/null", out f) == 0 ? 1 : 0) + (FileWriter.Create("/dev/null", out g) == 0 ? 1 : 0) +
            (FileWriter.Create("/dev/null", out h) == 0 ? 1 : 0);
        error = FileWriter.Create("/dev/null", out _);
        Check("file_slots_full", opened == FileWriter.Slots && error == FileWriter.EMFILE, opened);
        int closedCount = (a.Close() == 0 ? 1 : 0) + (b.Close() == 0 ? 1 : 0) + (c.Close() == 0 ? 1 : 0) +
            (d.Close() == 0 ? 1 : 0) + (e.Close() == 0 ? 1 : 0) + (f.Close() == 0 ? 1 : 0) +
            (g.Close() == 0 ? 1 : 0) + (h.Close() == 0 ? 1 : 0);
        error = FileWriter.Create("/dev/null", out var again);
        Check("file_slots_freed", closedCount == FileWriter.Slots && error == 0 && again.Close() == 0, closedCount);
    }

    [Allocates]
    static void NoDevice()
    {
        long start = Clock.MonotonicNanoseconds;
        var error = UvcCamera.Open(0, 2000, out var camera);
        long ms = (Clock.MonotonicNanoseconds - start) / 1000000;
        Check("nodevice_error", error == UvcError.NoDevice, (int)error);
        Check("nodevice_time", ms <= 3000, ms);
        camera.Dispose();
    }

    [Allocates]
    static void Camera()
    {
        Span<byte> all = storage;
        var error = UvcCamera.Open(0, 2000, out var camera);
        Check("camera_open", error == UvcError.Ok, (int)error);
        if (error != UvcError.Ok)
        {
            return;
        }

        error = camera.Start(320, 240, 15, out var stream);
        Check("camera_start_small", error == UvcError.Ok, (int)error);
        error = camera.Start(320, 240, 15, out var second);
        Check("camera_start_busy", error == UvcError.EBUSY && !second.IsOpen, (int)error);
        error = stream.Next(3000, all.Slice(0, 100), out _, out _);
        Check("camera_storage_small", error == UvcError.EINVAL, (int)error);

        // frames are spans of the caller's storage: one kept past the stream's end reads stale bytes, never faults
        ReadOnlySpan<byte> kept = default;
        int good = 0;
        for (int i = 0; i < 20; i++)
        {
            if (stream.Next(3000, all, out kept, out _) == UvcError.Ok && kept.Length == 320 * 240 * 2)
            {
                good++;
            }
        }

        Check("camera_frames_small", good == 20, good);

        // a copy shares the handle: disposing it stops the stream for both
        var copy = stream;
        copy.Dispose();
        error = stream.Next(3000, all, out _, out _);
        Check("camera_copy_disposed_next", error == UvcError.EBADF, (int)error);
        Check("camera_copy_disposed_stats", stream.GetStats(out _) == UvcError.EBADF);
        Check("camera_copy_disposed_stop", stream.Stop() == UvcError.EBADF && !stream.IsOpen);

        error = camera.Start(640, 480, 5, out var big);
        Check("camera_start_bigger", error == UvcError.Ok, (int)error);
        good = 0;
        for (int i = 0; i < 5; i++)
        {
            if (big.Next(3000, all, out var frame, out _) == UvcError.Ok && frame.Length == 640 * 480 * 2)
            {
                good++;
            }
        }

        Check("camera_frames_bigger", good == 5, good);
        Check("camera_kept_span", kept.Length == 320 * 240 * 2 && kept[0] + kept[kept.Length - 1] >= 0, kept.Length);
        error = big.Stop();
        Check("camera_stop", error == UvcError.Ok, (int)error);
        error = camera.Close();
        Check("camera_close", error == UvcError.Ok, (int)error);
        error = camera.Start(320, 240, 15, out _);
        Check("camera_start_closed", error == UvcError.EBADF, (int)error);
    }

    [Allocates]
    static void Busy(int priority, int frames, int workMs)
    {
        // 0: the library's default (what the load case must test)
        var error = priority == 0 ? UvcCamera.Open(0, 2000, out var camera) :
            UvcCamera.Open(0, 2000, out camera, priority);
        error.Check();
        using (camera)
        {
            camera.Start(320, 240, 15, out var stream).Check();
            using (stream)
            {
                Busy(stream, frames, workMs);
                stream.Stop().Check();
            }

            camera.Close().Check();
        }
    }

    // not [Allocates]: the steady state
    static void Busy(in UvcStream stream, int frames, int workMs)
    {
        uint dropped = 0;
        int errors = 0, gotten = 0;
        for (int i = 0; i < frames; i++)
        {
            var error = stream.Next(3000, storage, out _, out var info);
            if (error != UvcError.Ok)
            {
                errors++;
                continue;
            }

            gotten++;
            dropped += info.DroppedBefore;
            long until = Clock.MonotonicNanoseconds + workMs * 1000000L;
            while (Clock.MonotonicNanoseconds < until)
            {
            }
        }

        stream.GetStats(out var stats).Check();
        Runtime.Write("[UVC] busy frames=");
        Runtime.Write(gotten);
        Runtime.Write(" errors=");
        Runtime.Write(errors);
        Runtime.Write(" dropped=");
        Runtime.Write(dropped);
        Runtime.Write(" overruns=");
        Runtime.Write((long)stats.Overruns);
        Runtime.Write(" bus_losses=");
        Runtime.Write((long)stats.BusLosses);
        Runtime.Write(" errored_packets=");
        Runtime.Write((long)stats.ErroredPackets);
        Runtime.WriteLine("");
        Check("busy_frames", gotten == frames && errors == 0, gotten);
    }

    static void Check(string name, bool pass, long value = 0)
    {
        Runtime.Write("[UVC] check name=");
        Runtime.Write(name);
        Runtime.Write(pass ? " pass=1 value=" : " pass=0 value=");
        Runtime.Write(value);
        Runtime.WriteLine("");
        failures += pass ? 0 : 1;
    }

    // dir followed by name's ASCII characters, in buffer
    static ReadOnlySpan<byte> Join(ReadOnlySpan<byte> dir, string name, Span<byte> buffer)
    {
        dir.CopyTo(buffer);
        for (int i = 0; i < name.Length; i++)
        {
            buffer[dir.Length + i] = (byte)name[i];
        }

        return buffer.Slice(0, dir.Length + name.Length);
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
        if (text.Length == 0 || text.Length > 6)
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
        Runtime.WriteLine("usage: UvcChecks files <dir> | nodevice | camera | busy <evtprio> <frames> <workMs>");
        return 2;
    }
}
