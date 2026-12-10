using QClr.Rt;
using System.Runtime.InteropServices;

namespace QClr.Usb
{
    /// <summary>
    /// The shim, native/qclr_usbdi.c: linked into a Tier 0 program from its QClrNativeSource item (module
    /// "qclr_usbdi"). Results are errno values or <see cref="UsbError"/> codes.
    /// </summary>
    // SAFETY: internal: only UsbDevice, UvcCamera and UvcStream call these, each passing the address of a local or a
    // fixed span with its real length. The shim validates every handle (slot and generation: stale is EBADF), checks
    // lengths against its own buffers, and writes only through the out-pointers it is given. Pointers it returns (the
    // configuration descriptor, a stream's state block and buffers) point into its static slot tables or its DMA pool,
    // which live until Close; buffers are read only between StreamTake and StreamRelease.
    internal static unsafe class UsbNative
    {
        #region Methods

        [Allocates]
        [DllImport(Module, EntryPoint = "qclr_usb_open_class")]
        public static extern int OpenClass(int cls, int subclass, int index, int timeoutMs, int eventPriority, int* handle);

        [DllImport(Module, EntryPoint = "qclr_usb_info")]
        public static extern int Info(int handle, uint* vendor, uint* product, uint* iface, uint* config, uint* speed);

        [DllImport(Module, EntryPoint = "qclr_usb_config_descriptor")]
        public static extern int ConfigDescriptor(int handle, byte** data, uint* length);

        [DllImport(Module, EntryPoint = "qclr_usb_class_request")]
        public static extern int ClassRequest(int handle, int input, int request, int value, int index, byte* data,
            uint length, int timeoutMs);

        [DllImport(Module, EntryPoint = "qclr_usb_select")]
        public static extern int Select(int handle, int iface, int alternate);

        [Allocates]
        [DllImport(Module, EntryPoint = "qclr_usb_close")]
        public static extern int Close(int handle);

        [Allocates]
        [DllImport(Module, EntryPoint = "qclr_usb_reserve")]
        public static extern int Reserve(int device, uint poolBytes, int buffers, uint maxPackets);

        [Allocates]
        [DllImport(Module, EntryPoint = "qclr_usb_stream_start")]
        public static extern int StreamStart(int device, int iface, int alternate, int endpoint, uint packetSize,
            uint packetsPerUrb, int buffers, long urbNs, int* stream, int* chid);

        [DllImport(Module, EntryPoint = "qclr_usb_stream_take")]
        public static extern int StreamTake(int stream, int* index, ulong* sequence, long* completedNs, int* afterGap,
            long* retryNs);

        [DllImport(Module, EntryPoint = "qclr_usb_stream_buffer")]
        public static extern int StreamBuffer(int stream, int index, byte** data, uint* length, void** packets,
            uint* packetCount);

        [DllImport(Module, EntryPoint = "qclr_usb_stream_release")]
        public static extern int StreamRelease(int stream, int index);

        [DllImport(Module, EntryPoint = "qclr_usb_stream_stats")]
        public static extern int StreamStats(int stream, void* stats);

        [DllImport(Module, EntryPoint = "qclr_usb_stream_state")]
        public static extern int StreamState(int stream, void** state, int* size);

        [Allocates]
        [DllImport(Module, EntryPoint = "qclr_usb_stream_stop")]
        public static extern int StreamStop(int stream);

        #endregion

        #region Fields

        public const string Module = "qclr_usbdi";

        #endregion

        #region Child types

        /// <summary>qclr_usb_stats_t.</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct Stats
        {
            public ulong Urbs, Packets, ErroredPackets, Overruns, StormStops, BusLosses, SubmitErrors, ReorderLosses;
            public uint MaxDepth, InFlight;
        }

        #endregion
    }
}
