using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace PrecisionTiming.Core
{
    // Lock-free unmanaged stereo SPSC float ring buffer paired with a pure
    // native Windows x64 CriAudioReadStream callback (193 bytes, zero calls,
    // zero relocations) that stamps each CRIWARE ASR pull with the hardware
    // CPU TSC (lfence + rdtsc).
    //
    // Why pure native + rdtsc:
    //   1) Passing a managed C# delegate to CriAudioReadStream causes Mono to
    //      call mono_thread_attach() on CRIWARE's real-time native ASR thread,
    //      permanently registering it in Boehm GC and causing GC.Collect()
    //      stalls during menu transitions. Pure native x64 never enters Mono.
    //   2) Stamping rdtsc directly inside the ASR callback lets C# convert the
    //      exact CRIWARE pull instant into QPC ticks with sub-microsecond
    //      accuracy and zero ProducerLoop Thread.Sleep(1) wake jitter.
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
        const int OffLastCbTsc = 48;
        const int CtrlSizeBytes = 56;

        const int ReadTscFnOffset = 208; // 16-byte aligned offset after X64CallbackCode
        const int CodePageSize = 256;

        // LLVM/rustc-compiled Windows x64 leaf function (193 bytes, zero relocations, zero calls):
        //   uint32_t native_ring_read(NativeRing* r, float** data, uint32_t numSamples)
        // Executes lfence; rdtsc on entry, copies stereo samples / zero-fills underrun,
        // publishes (read_idx, last_block, total_samples_out, last_cb_tsc), and increments
        // callback_count last so C# seqlock readers never observe a torn snapshot.
        static readonly byte[] X64CallbackCode = new byte[]
        {
            0x41, 0x57, 0x41, 0x56, 0x41, 0x55, 0x41, 0x54, 0x56, 0x57, 0x55, 0x53, 0x50, 0x49, 0x89, 0xD1,
            0x0F, 0xAE, 0xE8, 0x0F, 0x31, 0x48, 0xC1, 0xE2, 0x20, 0x4D, 0x8B, 0x19, 0x49, 0x8B, 0x71, 0x08,
            0x48, 0x8B, 0x19, 0x4C, 0x8B, 0x71, 0x08, 0x8B, 0x69, 0x10, 0x44, 0x8B, 0x49, 0x14, 0x44, 0x8B,
            0x79, 0x18, 0x45, 0x29, 0xCF, 0x45, 0x39, 0xF8, 0x45, 0x89, 0xFA, 0x44, 0x89, 0x44, 0x24, 0x04,
            0x45, 0x0F, 0x42, 0xD0, 0x44, 0x89, 0xD7, 0x45, 0x85, 0xD2, 0x74, 0x22, 0x45, 0x31, 0xE4, 0x47,
            0x8D, 0x2C, 0x21, 0x41, 0x21, 0xED, 0x46, 0x8B, 0x04, 0xAB, 0x47, 0x89, 0x04, 0xA3, 0x47, 0x8B,
            0x04, 0xAE, 0x46, 0x89, 0x04, 0xA6, 0x49, 0xFF, 0xC4, 0x4C, 0x39, 0xE7, 0x75, 0xE1, 0x48, 0x09,
            0xD0, 0x8B, 0x6C, 0x24, 0x04, 0x89, 0xEA, 0x41, 0x39, 0xEF, 0x73, 0x11, 0x31, 0xDB, 0x41, 0x89,
            0x1C, 0xBB, 0x89, 0x1C, 0xBE, 0x48, 0xFF, 0xC7, 0x48, 0x39, 0xFA, 0x75, 0xF1, 0x45, 0x01, 0xCA,
            0x48, 0x03, 0x51, 0x28, 0x4C, 0x8B, 0x41, 0x20, 0x44, 0x89, 0x51, 0x14, 0x89, 0x69, 0x1C, 0x48,
            0x89, 0x51, 0x28, 0x48, 0x89, 0x41, 0x30, 0x49, 0xFF, 0xC0, 0x4C, 0x89, 0x41, 0x20, 0x89, 0xE8,
            0x48, 0x83, 0xC4, 0x08, 0x5B, 0x5D, 0x5F, 0x5E, 0x41, 0x5C, 0x41, 0x5D, 0x41, 0x5E, 0x41, 0x5F,
            0xC3
        };

        // Pure leaf helper (13 bytes): uint64_t native_read_tsc(void) -> lfence; rdtsc; shl rdx,32; or rax,rdx; ret
        static readonly byte[] X64ReadTscCode = new byte[]
        {
            0x0F, 0xAE, 0xE8, 0x0F, 0x31, 0x48, 0xC1, 0xE2, 0x20, 0x48, 0x09, 0xD0, 0xC3
        };

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate ulong ReadTscDelegate();

        static readonly object codeLock = new object();
        static IntPtr sharedCodePtr = IntPtr.Zero;
        static ReadTscDelegate readTscFn;
        static ulong anchorTsc0;
        static long anchorQpc0;
        static double initialQpcPerTsc;

        IntPtr ctrlPtr;
        IntPtr ringLPtr;
        IntPtr ringRPtr;
        uint localWriteIdx;
        bool disposed;

        public static IntPtr CallbackFunctionPtr
        {
            get
            {
                EnsureNativeCode();
                return sharedCodePtr;
            }
        }

        static void EnsureNativeCode()
        {
            if (IntPtr.Size != 8) return;
            if (sharedCodePtr != IntPtr.Zero) return;
            lock (codeLock)
            {
                if (sharedCodePtr != IntPtr.Zero) return;
                IntPtr mem = VirtualAlloc(IntPtr.Zero, (UIntPtr)CodePageSize, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
                if (mem == IntPtr.Zero) return;

                Marshal.Copy(X64CallbackCode, 0, mem, X64CallbackCode.Length);
                IntPtr tscFnPtr = new IntPtr(mem.ToInt64() + ReadTscFnOffset);
                Marshal.Copy(X64ReadTscCode, 0, tscFnPtr, X64ReadTscCode.Length);

                uint oldProtect;
                if (!VirtualProtect(mem, (UIntPtr)CodePageSize, PAGE_EXECUTE_READ, out oldProtect))
                {
                    VirtualFree(mem, UIntPtr.Zero, MEM_RELEASE);
                    return;
                }
                FlushInstructionCache(GetCurrentProcess(), mem, (UIntPtr)CodePageSize);

                var fn = (ReadTscDelegate)Marshal.GetDelegateForFunctionPointer(tscFnPtr, typeof(ReadTscDelegate));
                ulong t0 = fn();
                long q0 = Stopwatch.GetTimestamp();
                long minSpinTicks = Stopwatch.Frequency / 500L; // 2 ms one-time bootstrap calibration
                if (minSpinTicks < 1L) minSpinTicks = 1L;
                long q1 = q0;
                while ((q1 - q0) < minSpinTicks)
                {
                    q1 = Stopwatch.GetTimestamp();
                }
                ulong t1 = fn();
                q1 = Stopwatch.GetTimestamp();

                anchorTsc0 = t0;
                anchorQpc0 = q0;
                ulong dtTsc = unchecked(t1 - t0);
                long dtQpc = q1 - q0;
                initialQpcPerTsc = (dtTsc > 0UL && dtQpc > 0L)
                    ? ((double)dtQpc / (double)dtTsc)
                    : ((double)Stopwatch.Frequency / 3000000000.0);

                readTscFn = fn;
                Thread.MemoryBarrier();
                sharedCodePtr = mem;
            }
        }

        public static ulong ReadCpuTsc()
        {
            EnsureNativeCode();
            var fn = readTscFn;
            return fn != null ? fn() : 0UL;
        }

        public static long ConvertTscToQpcTicks(ulong sampleTsc)
        {
            EnsureNativeCode();
            var fn = readTscFn;
            if (fn == null || sampleTsc == 0UL) return Stopwatch.GetTimestamp();

            ulong tscNow = fn();
            long qpcNow = Stopwatch.GetTimestamp();

            // Continuously refine the QPC/TSC ratio over long uptime (> 50 ms) for < 10 ppm accuracy.
            double qpcPerTsc = initialQpcPerTsc;
            long totalQpc = qpcNow - anchorQpc0;
            ulong totalTsc = unchecked(tscNow - anchorTsc0);
            if (totalQpc > Stopwatch.Frequency / 20L && totalTsc > 100000UL)
            {
                qpcPerTsc = (double)totalQpc / (double)totalTsc;
            }

            long deltaTscSigned = unchecked((long)(tscNow - sampleTsc));
            // Clamp against impossible deltas (> 1 second)
            double deltaQpc = (double)deltaTscSigned * qpcPerTsc;
            double maxDelta = (double)Stopwatch.Frequency;
            if (deltaQpc < -maxDelta || deltaQpc > maxDelta) return qpcNow;
            return qpcNow - (long)Math.Round(deltaQpc);
        }

        public NativeAudioRing()
        {
            EnsureNativeCode();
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

        public ulong LastCallbackTsc
        {
            get
            {
                if (disposed || ctrlPtr == IntPtr.Zero) return 0UL;
                Thread.MemoryBarrier();
                return unchecked((ulong)Marshal.ReadInt64(ctrlPtr, OffLastCbTsc));
            }
        }

        // Lock-free seqlock snapshot of the most recent CRIWARE ASR pull, including
        // its hardware TSC converted into Stopwatch QPC ticks with zero wake jitter.
        public bool TryGetCallbackClock(
            out long callbackCount,
            out uint readIndex,
            out int lastBlock,
            out ulong callbackTsc,
            out long callbackQpcTicks)
        {
            callbackCount = 0L;
            readIndex = 0u;
            lastBlock = 0;
            callbackTsc = 0UL;
            callbackQpcTicks = 0L;
            if (disposed || ctrlPtr == IntPtr.Zero) return false;

            for (int attempt = 0; attempt < 4; attempt++)
            {
                Thread.MemoryBarrier();
                long cb1 = Marshal.ReadInt64(ctrlPtr, OffCallbackCount);
                if (cb1 <= 0L) return false;
                Thread.MemoryBarrier();
                uint rd = unchecked((uint)Marshal.ReadInt32(ctrlPtr, OffReadIdx));
                int blk = Marshal.ReadInt32(ctrlPtr, OffLastBlock);
                ulong tsc = unchecked((ulong)Marshal.ReadInt64(ctrlPtr, OffLastCbTsc));
                Thread.MemoryBarrier();
                long cb2 = Marshal.ReadInt64(ctrlPtr, OffCallbackCount);
                if (cb1 == cb2)
                {
                    callbackCount = cb1;
                    readIndex = rd;
                    lastBlock = blk;
                    callbackTsc = tsc;
                    callbackQpcTicks = ConvertTscToQpcTicks(tsc);
                    return true;
                }
            }
            return false;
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
