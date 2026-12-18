using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace PrecisionTiming.Core
{
    // Lock-free unmanaged stereo SPSC float ring buffer paired with a pure
    // native Windows x64 CriAudioReadStream callback (143 bytes, zero calls,
    // zero relocations).
    //
    // Passing a managed C# delegate to CriAudioReadStream causes Mono to call
    // mono_thread_attach() on CRIWARE's real-time native ASR audio thread on
    // the very first callback, permanently registering it in Boehm GC's thread
    // list and causing GC.Collect() pauses during menus/transitions to suspend
    // audio output. A pure native callback never enters Mono, keeping CRIWARE's
    // audio thread completely invisible to Boehm GC for the entire session.
    public sealed class NativeAudioRing : IDisposable
    {
        public const int Capacity = 4096; // 85.33 ms @ 48 kHz (must be power of 2)
        public const uint Mask = (uint)(Capacity - 1);

        const int OffRingL = 0;
        const int OffRingR = 8;
        const int OffMask = 16;
        const int OffReadIdx = 20;
        const int OffWriteIdx = 24;
        const int OffLastBlock = 28;
        const int OffCallbackCount = 32;
        const int OffTotalSamplesOut = 40;
        const int CtrlSizeBytes = 48;

        // LLVM/rustc-compiled Windows x64 leaf function (zero relocations, zero calls):
        //   uint32_t native_ring_read(NativeRing* r, float** data, uint32_t numSamples)
        static readonly byte[] X64CallbackCode = new byte[]
        {
            0x41, 0x57, 0x41, 0x56, 0x41, 0x54, 0x56, 0x57, 0x55, 0x53, 0x44, 0x89, 0xC0, 0x4C, 0x8B, 0x0A,
            0x4C, 0x8B, 0x52, 0x08, 0x48, 0x8B, 0x31, 0x48, 0x8B, 0x79, 0x08, 0x8B, 0x59, 0x10, 0x8B, 0x51,
            0x14, 0x8B, 0x69, 0x18, 0x29, 0xD5, 0x41, 0x39, 0xE8, 0x41, 0x89, 0xE8, 0x44, 0x0F, 0x42, 0xC0,
            0x45, 0x89, 0xC3, 0x45, 0x85, 0xC0, 0x74, 0x22, 0x45, 0x31, 0xF6, 0x46, 0x8D, 0x3C, 0x32, 0x41,
            0x21, 0xDF, 0x46, 0x8B, 0x24, 0xBE, 0x47, 0x89, 0x24, 0xB1, 0x46, 0x8B, 0x3C, 0xBF, 0x47, 0x89,
            0x3C, 0xB2, 0x49, 0xFF, 0xC6, 0x4D, 0x39, 0xF3, 0x75, 0xE1, 0x89, 0xC6, 0x39, 0xC5, 0x73, 0x12,
            0x31, 0xFF, 0x43, 0x89, 0x3C, 0x99, 0x43, 0x89, 0x3C, 0x9A, 0x49, 0xFF, 0xC3, 0x4C, 0x39, 0xDE,
            0x75, 0xF0, 0x41, 0x01, 0xD0, 0x44, 0x89, 0x41, 0x14, 0x89, 0x41, 0x1C, 0x48, 0xFF, 0x41, 0x20,
            0x48, 0x01, 0x71, 0x28, 0x5B, 0x5D, 0x5F, 0x5E, 0x41, 0x5C, 0x41, 0x5E, 0x41, 0x5F, 0xC3
        };

        static readonly object codeLock = new object();
        static IntPtr sharedCodePtr = IntPtr.Zero;

        IntPtr ctrlPtr;
        IntPtr ringLPtr;
        IntPtr ringRPtr;
        uint localWriteIdx;
        bool disposed;

        public static IntPtr CallbackFunctionPtr
        {
            get
            {
                if (IntPtr.Size != 8) return IntPtr.Zero;
                IntPtr ptr = sharedCodePtr;
                if (ptr != IntPtr.Zero) return ptr;
                lock (codeLock)
                {
                    if (sharedCodePtr != IntPtr.Zero) return sharedCodePtr;
                    IntPtr mem = VirtualAlloc(IntPtr.Zero, (UIntPtr)X64CallbackCode.Length, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
                    if (mem == IntPtr.Zero) return IntPtr.Zero;
                    Marshal.Copy(X64CallbackCode, 0, mem, X64CallbackCode.Length);
                    uint oldProtect;
                    if (!VirtualProtect(mem, (UIntPtr)X64CallbackCode.Length, PAGE_EXECUTE_READ, out oldProtect))
                    {
                        VirtualFree(mem, UIntPtr.Zero, MEM_RELEASE);
                        return IntPtr.Zero;
                    }
                    FlushInstructionCache(GetCurrentProcess(), mem, (UIntPtr)X64CallbackCode.Length);
                    sharedCodePtr = mem;
                    return sharedCodePtr;
                }
            }
        }

        public NativeAudioRing()
        {
            int byteSize = Capacity * sizeof(float);
            ringLPtr = Marshal.AllocHGlobal(byteSize);
            ringRPtr = Marshal.AllocHGlobal(byteSize);
            ctrlPtr = Marshal.AllocHGlobal(CtrlSizeBytes);

            byte[] zeros = new byte[byteSize];
            Marshal.Copy(zeros, 0, ringLPtr, byteSize);
            Marshal.Copy(zeros, 0, ringRPtr, byteSize);
            Marshal.Copy(zeros, 0, ctrlPtr, CtrlSizeBytes);

            Marshal.WriteIntPtr(ctrlPtr, OffRingL, ringLPtr);
            Marshal.WriteIntPtr(ctrlPtr, OffRingR, ringRPtr);
            Marshal.WriteInt32(ctrlPtr, OffMask, unchecked((int)Mask));
            localWriteIdx = 0u;
        }

        public IntPtr ControlPtr { get { return ctrlPtr; } }

        public uint ReadIndex
        {
            get
            {
                if (disposed || ctrlPtr == IntPtr.Zero) return 0u;
                Thread.MemoryBarrier();
                return unchecked((uint)Marshal.ReadInt32(ctrlPtr, OffReadIdx));
            }
        }

        public uint WriteIndex { get { return localWriteIdx; } }

        public uint QueuedSamples
        {
            get
            {
                if (disposed || ctrlPtr == IntPtr.Zero) return 0u;
                return unchecked(localWriteIdx - ReadIndex);
            }
        }

        public int LastBlockSize
        {
            get
            {
                if (disposed || ctrlPtr == IntPtr.Zero) return 0;
                Thread.MemoryBarrier();
                return Marshal.ReadInt32(ctrlPtr, OffLastBlock);
            }
        }

        public long CallbackCount
        {
            get
            {
                if (disposed || ctrlPtr == IntPtr.Zero) return 0L;
                Thread.MemoryBarrier();
                return Marshal.ReadInt64(ctrlPtr, OffCallbackCount);
            }
        }

        public long TotalSamplesOut
        {
            get
            {
                if (disposed || ctrlPtr == IntPtr.Zero) return 0L;
                Thread.MemoryBarrier();
                return Marshal.ReadInt64(ctrlPtr, OffTotalSamplesOut);
            }
        }

        public int WriteBlock(float[] srcL, float[] srcR, int count)
        {
            if (disposed || ctrlPtr == IntPtr.Zero || count <= 0) return 0;
            uint rd = ReadIndex;
            uint queued = unchecked(localWriteIdx - rd);
            int freeSpace = Capacity - (int)queued;
            if (freeSpace <= 0) return 0;
            if (count > freeSpace) count = freeSpace;

            int pos = (int)(localWriteIdx & Mask);
            int first = Capacity - pos;
            if (first > count) first = count;

            Marshal.Copy(srcL, 0, new IntPtr(ringLPtr.ToInt64() + (long)pos * 4L), first);
            Marshal.Copy(srcR, 0, new IntPtr(ringRPtr.ToInt64() + (long)pos * 4L), first);

            int rem = count - first;
            if (rem > 0)
            {
                Marshal.Copy(srcL, first, ringLPtr, rem);
                Marshal.Copy(srcR, first, ringRPtr, rem);
            }

            localWriteIdx = unchecked(localWriteIdx + (uint)count);
            Thread.MemoryBarrier();
            Marshal.WriteInt32(ctrlPtr, OffWriteIdx, unchecked((int)localWriteIdx));
            return count;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (ctrlPtr != IntPtr.Zero) { Marshal.FreeHGlobal(ctrlPtr); ctrlPtr = IntPtr.Zero; }
            if (ringLPtr != IntPtr.Zero) { Marshal.FreeHGlobal(ringLPtr); ringLPtr = IntPtr.Zero; }
            if (ringRPtr != IntPtr.Zero) { Marshal.FreeHGlobal(ringRPtr); ringRPtr = IntPtr.Zero; }
        }

        const uint MEM_COMMIT = 0x1000;
        const uint MEM_RESERVE = 0x2000;
        const uint MEM_RELEASE = 0x8000;
        const uint PAGE_READWRITE = 0x04;
        const uint PAGE_EXECUTE_READ = 0x20;

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr VirtualAlloc(IntPtr lpAddress, UIntPtr dwSize, uint flAllocationType, uint flProtect);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool VirtualProtect(IntPtr lpAddress, UIntPtr dwSize, uint flNewProtect, out uint lpflOldProtect);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool VirtualFree(IntPtr lpAddress, UIntPtr dwSize, uint dwFreeType);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool FlushInstructionCache(IntPtr hProcess, IntPtr lpBaseAddress, UIntPtr dwSize);

        [DllImport("kernel32.dll")]
        static extern IntPtr GetCurrentProcess();
    }
}
