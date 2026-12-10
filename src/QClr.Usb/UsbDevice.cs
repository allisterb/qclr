using QClr.Rt;
using System;

namespace QClr.Usb
{
    /// <summary>A USB call's result: 0, an errno value (the named ones are the usual), or a USB condition.</summary>
    public enum UsbError
    {
        Ok = 0,
        EBADF = 9,
        ENOMEM = 12,
        EBUSY = 16,
        EINVAL = 22,
        EMFILE = 24,
        ETIMEDOUT = 260,

        /// <summary>No matching interface appeared in time.</summary>
        NoDevice = 0x2000,

        /// <summary>An isochronous stream stopped (its storm guard, or every URB failed).</summary>
        StreamFailed = 0x2003,
    }

    /// <summary>The interface a <see cref="UsbDevice"/> attached to.</summary>
    public struct UsbDeviceInfo
    {
        public ushort Vendor, Product;
        public byte Interface, Configuration;

        /// <summary>0 full, 1 low, 2 high, 3 super speed.</summary>
        public byte Speed;
    }

    /// <summary>
    /// One interface of a USB device, attached through libusbdi (task 0022): a shim handle (slot and generation), so a
    /// copy used after <see cref="Dispose"/> gets EBADF. The default value is closed. Only one client may attach to an
    /// interface at a time.
    /// </summary>
    // SAFETY: pointers are taken only of locals and of fixed spans passed with their own length (ClassRequest*). The
    // descriptor span wraps the shim's copy in its static slot table, of the length the shim reports: never freed, so a
    // span kept past Close reads stale bytes, not freed memory.
    public unsafe struct UsbDevice : IDisposable
    {
        #region Properties

        public readonly bool IsOpen => handle > 0;

        internal readonly int Handle => handle;

        #endregion

        #region Methods

        /// <summary>
        /// Attaches to the <paramref name="index"/>-th distinct interface of class <paramref name="cls"/> /
        /// <paramref name="subclass"/>, waiting up to <paramref name="timeoutMs"/> for it to appear.
        /// <paramref name="eventPriority"/> is libusbdi's event thread's (callbacks run on it, and the wait for the
        /// interface too): it must be above any priority that can occupy every core, or nothing arrives, the timeout
        /// included. NoDevice when none appears; EBUSY when another client holds it.
        /// </summary>
        [Allocates]
        public static UsbError OpenClass(int cls, int subclass, int index, int timeoutMs, out UsbDevice device,
            int eventPriority = DefaultEventPriority)
        {
            int h = 0;
            var error = (UsbError)UsbNative.OpenClass(cls, subclass, index, timeoutMs, eventPriority, &h);
            device = new UsbDevice { handle = error == UsbError.Ok ? h : 0 };
            return error;
        }

        public readonly UsbError GetInfo(out UsbDeviceInfo info)
        {
            uint vendor, product, iface, config, speed;
            var error = (UsbError)UsbNative.Info(handle, &vendor, &product, &iface, &config, &speed);
            info = error == UsbError.Ok
                ? new UsbDeviceInfo
                {
                    Vendor = (ushort)vendor, Product = (ushort)product, Interface = (byte)iface, Configuration = (byte)config,
                    Speed = (byte)speed,
                }
                : default;
            return error;
        }

        /// <summary>The raw configuration descriptor, read at open. Read-only; stale (never freed) after the device closes.</summary>
        public readonly UsbError GetConfigDescriptor(out ReadOnlySpan<byte> descriptor)
        {
            byte* data;
            uint length;
            var error = (UsbError)UsbNative.ConfigDescriptor(handle, &data, &length);
            descriptor = error == UsbError.Ok ? new ReadOnlySpan<byte>(data, (int)length) : default;
            return error;
        }

        /// <summary>A class request to the interface, device to host, filling <paramref name="data"/> (up to 256 bytes).</summary>
        public readonly UsbError ClassRequestIn(byte request, ushort value, ushort index, Span<byte> data, int timeoutMs = 2000)
        {
            fixed (byte* p = data)
            {
                return (UsbError)UsbNative.ClassRequest(handle, 1, request, value, index, p, (uint)data.Length, timeoutMs);
            }
        }

        /// <summary>A class request to the interface, host to device, sending <paramref name="data"/> (up to 256 bytes).</summary>
        public readonly UsbError ClassRequestOut(byte request, ushort value, ushort index, ReadOnlySpan<byte> data,
            int timeoutMs = 2000)
        {
            fixed (byte* p = data)
            {
                return (UsbError)UsbNative.ClassRequest(handle, 0, request, value, index, p, (uint)data.Length, timeoutMs);
            }
        }

        /// <summary>usbd_select_interface; EBUSY while a stream runs.</summary>
        public readonly UsbError SelectInterface(int iface, int alternate) =>
            (UsbError)UsbNative.Select(handle, iface, alternate);

        /// <summary>
        /// Stops any stream, detaches and disconnects. EBADF if already closed (by any copy); ETIMEDOUT if a stream
        /// couldn't stop, in which case everything is leaked rather than freed under a late callback.
        /// </summary>
        [Allocates]
        public UsbError Close()
        {
            var error = handle > 0 ? (UsbError)UsbNative.Close(handle) : UsbError.EBADF;
            handle = 0;
            return error;
        }

        [Allocates]
        public void Dispose() => Close();

        #endregion

        #region Fields

        /// <summary>
        /// libusbdi's event thread priority (task 0022, measured on the Pi 4): at 15 a camera streams cleanly under a
        /// priority-10 load on every core; at 9 the same load starves it, so Open blocks until the load stops.
        /// </summary>
        public const int DefaultEventPriority = 15;

        private int handle;

        #endregion
    }
}
