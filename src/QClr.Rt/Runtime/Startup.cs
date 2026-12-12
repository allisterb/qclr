// SAFETY MODULE: start-up: reading ILCompiler's ReadyToRun module headers to set up static bases and run eager static
// constructors.
// Preconditions: the headers are ILCompiler 10's (version 16, checked), in the image's __modules section; relative
// pointers in them point within the image.
// Tests: tools/qclr_tier0_test.py:eager_cctor, tools/qclr_tier0_test.py:eager_cctor_reference, tools/qclr_tier0_test.py:preinit_array
// Mitigations: an unexpected header (signature, major version, entry size) or an exhausted static arena fails fast
// (ReasonStartup) before anything is misread.
using System;
using System.Runtime.InteropServices;

namespace Internal.Runtime.CompilerHelpers
{
    /// <summary>
    /// Start-up, before Main. The native layer's main() calls ILCompiler's __managed__Main, which calls
    /// <see cref="InitializeCommandLineArgs"/> first and then the program's Main. That first call also initializes the
    /// modules, from the ReadyToRun headers ILCompiler put in the image (the ELF __modules section).
    /// </summary>
    // SAFETY: every pointer read comes from a header whose signature, major version and row size were checked, or from
    // its rows' start and end; a static base's object gets BaseSize bytes from the arena (null fails fast), and the
    // pre-initialized data copied into it is BaseSize minus the header and MethodTable pointer, which the arena block
    // holds. Eager constructors are ILCompiler's function pointers.
    internal static unsafe class StartupCodeHelpers
    {
        #region Methods

        /// <summary>Called by __managed__Main with main()'s arguments, before anything else.</summary>
        internal static void InitializeCommandLineArgs(int argc, byte** argv)
        {
            QClr.Rt.Runtime.argumentCount = argc;
            QClr.Rt.Runtime.arguments = argv;

            int count;
            void** headers = QClr.Rt.Native.Modules(&count);
            Initialize(headers, count);
        }

        // Each module: point its type-manager slot at its header, give each GC static base an object from the static
        // arena (with the data ILCompiler pre-initialized copied in), then run its eager static constructors. Every
        // module's statics are ready before any constructor runs, as a constructor may use another module's.
        private static void Initialize(void** headers, int count)
        {
            for (int i = 0; i < count; i++)
            {
                if (headers[i] != null)
                {
                    InitializeModule((ReadyToRunHeader*)headers[i], i);
                }
            }

            for (int i = 0; i < count; i++)
            {
                if (headers[i] != null)
                {
                    RunEagerConstructors((ReadyToRunHeader*)headers[i]);
                }
            }
        }

        private static void InitializeModule(ReadyToRunHeader* header, int index)
        {
            // A different major version can lay the tables out differently: stop rather than misread them.
            if (header->Signature != ReadyToRunSignature || header->MajorVersion != ReadyToRunMajorVersion ||
                header->EntrySize != sizeof(ModuleInfoRow))
            {
                QClr.Rt.Runtime.Fail(QClr.Rt.Runtime.ReasonStartup, "unexpected module header");
            }

            byte* slot = Section(header, SectionTypeManagerIndirection, out int length);
            if (slot != null)
            {
                *(void**)slot = header;
                *(int*)(slot + sizeof(void*)) = index;
            }

            // Thread statics are not supported: the section is always present, but using one needs core-library helpers
            // QClr.Rt does not define, so such a program fails to build.
            byte* statics = Section(header, SectionGCStaticRegion, out length);
            for (int offset = 0; statics != null && offset < length; offset += sizeof(int))
            {
                // A relative pointer to the static base's cell. The cell holds, until set here, a relative pointer to the
                // base's MethodTable with flag bits, then (with HasPreInitializedData) one to the pre-initialized data.
                byte* cell = ReadRelative(statics + offset);
                nint mtAndFlags = (nint)ReadRelative(cell);
                if ((mtAndFlags & Uninitialized) == 0)
                {
                    continue;
                }

                byte* methodTable = (byte*)(mtAndFlags & ~FlagMask);
                byte* preinitialized = (mtAndFlags & HasPreInitializedData) != 0 ? ReadRelative(cell + sizeof(int)) : null;

                // BaseSize (offset 4) counts the object header before the object and the MethodTable pointer.
                uint baseSize = *(uint*)(methodTable + 4);
                byte* memory = QClr.Rt.Native.StaticArenaAllocate(baseSize);
                if (memory == null)
                {
                    QClr.Rt.Runtime.Fail(QClr.Rt.Runtime.ReasonStartup, "static arena exhausted");
                }

                byte* obj = memory + sizeof(void*);
                *(void**)obj = methodTable;
                if (preinitialized != null)
                {
                    QClr.Rt.Native.Memmove(obj + sizeof(void*), preinitialized, baseSize - 2 * (uint)sizeof(void*));
                }

                *(byte**)cell = obj;
            }
        }

        private static void RunEagerConstructors(ReadyToRunHeader* header)
        {
            byte* constructors = Section(header, SectionEagerCctor, out int length);
            for (int offset = 0; constructors != null && offset < length; offset += sizeof(int))
            {
                ((delegate*<void>)ReadRelative(constructors + offset))();
            }
        }

        private static byte* Section(ReadyToRunHeader* header, int id, out int length)
        {
            ModuleInfoRow* rows = (ModuleInfoRow*)(header + 1);
            for (int i = 0; i < header->NumberOfSections; i++)
            {
                if (rows[i].SectionId == id)
                {
                    length = (rows[i].Flags & HasEndPointer) != 0 ? (int)((byte*)rows[i].End - (byte*)rows[i].Start) : sizeof(void*);
                    return (byte*)rows[i].Start;
                }
            }

            length = 0;
            return null;
        }

        private static byte* ReadRelative(byte* address) => address + *(int*)address;

        #endregion

        #region Fields

        private const uint ReadyToRunSignature = 0x00525452; // "RTR"
        private const ushort ReadyToRunMajorVersion = 16; // ILCompiler 10 (ModuleHeaders.h)
        private const int SectionGCStaticRegion = 201;
        private const int SectionTypeManagerIndirection = 204;
        private const int SectionEagerCctor = 205;
        private const int HasEndPointer = 1;
        private const nint Uninitialized = 1;
        private const nint HasPreInitializedData = 2;
        private const nint FlagMask = 3;

        #endregion

        #region Child types

        [StructLayout(LayoutKind.Sequential)]
        private struct ReadyToRunHeader
        {
            public uint Signature;
            public ushort MajorVersion;
            public ushort MinorVersion;
            public uint Flags;
            public ushort NumberOfSections;
            public byte EntrySize;
            public byte EntryType;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ModuleInfoRow
        {
            public int SectionId;
            public int Flags;
            public void* Start;
            public void* End;
        }

        #endregion
    }
}
