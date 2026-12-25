using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using PrecisionTiming.Core;
using Xunit;

namespace PrecisionTiming.Tests
{
    public sealed class NativeAudioRingTests
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate uint NativeReadCallback(IntPtr obj, IntPtr dataPtrs, uint numSamples);

        static NativeReadCallback GetNativeCallback()
        {
            Assert.True(IntPtr.Size == 8, "NativeAudioRing x64 tests require a 64-bit process.");
            IntPtr fnPtr = NativeAudioRing.CallbackFunctionPtr;
            Assert.NotEqual(IntPtr.Zero, fnPtr);
            return Marshal.GetDelegateForFunctionPointer<NativeReadCallback>(fnPtr);
        }

        static uint InvokeNativeRead(NativeReadCallback cb, NativeAudioRing ring, float[] outL, float[] outR, uint numSamples)
        {
            GCHandle hL = GCHandle.Alloc(outL, GCHandleType.Pinned);
            GCHandle hR = GCHandle.Alloc(outR, GCHandleType.Pinned);
            IntPtr ptrArray = Marshal.AllocHGlobal(IntPtr.Size * 2);
            try
            {
                Marshal.WriteIntPtr(ptrArray, 0, hL.AddrOfPinnedObject());
                Marshal.WriteIntPtr(ptrArray, IntPtr.Size, hR.AddrOfPinnedObject());
                return cb(ring.ControlPtr, ptrArray, numSamples);
            }
            finally
            {
                Marshal.FreeHGlobal(ptrArray);
                hR.Free();
                hL.Free();
            }
        }

        [Fact]
        public void NativeCallback_FullBlockCopy_MatchesWrittenStereoSamples()
        {
            var cb = GetNativeCallback();
            using var ring = new NativeAudioRing();

            const int n = 256;
            var srcL = new float[n];
            var srcR = new float[n];
            for (int i = 0; i < n; i++)
            {
                srcL[i] = (i + 1) * 0.001f;
                srcR[i] = -(i + 1) * 0.002f;
            }

            Assert.Equal(n, ring.WriteBlock(srcL, srcR, n));
            Assert.Equal((uint)n, ring.QueuedSamples);

            var outL = new float[n];
            var outR = new float[n];
            uint ret = InvokeNativeRead(cb, ring, outL, outR, n);

            Assert.Equal((uint)n, ret);
            Assert.Equal(0u, ring.QueuedSamples);
            Assert.Equal(1L, ring.CallbackCount);
            Assert.Equal(n, ring.LastBlockSize);
            Assert.Equal((long)n, ring.TotalSamplesOut);
            for (int i = 0; i < n; i++)
            {
                Assert.Equal(srcL[i], outL[i]);
                Assert.Equal(srcR[i], outR[i]);
            }
        }

        [Fact]
        public void NativeCallback_PartialAndEmptyUnderrun_ZeroFillsRemainder()
        {
            var cb = GetNativeCallback();
            using var ring = new NativeAudioRing();

            var srcL = new float[64];
            var srcR = new float[64];
            for (int i = 0; i < 64; i++)
            {
                srcL[i] = 0.25f;
                srcR[i] = -0.75f;
            }
            Assert.Equal(64, ring.WriteBlock(srcL, srcR, 64));

            var outL = new float[256];
            var outR = new float[256];
            for (int i = 0; i < 256; i++) { outL[i] = 99f; outR[i] = -99f; }

            uint ret = InvokeNativeRead(cb, ring, outL, outR, 256);
            Assert.Equal(256u, ret);
            for (int i = 0; i < 64; i++)
            {
                Assert.Equal(0.25f, outL[i]);
                Assert.Equal(-0.75f, outR[i]);
            }
            for (int i = 64; i < 256; i++)
            {
                Assert.Equal(0f, outL[i]);
                Assert.Equal(0f, outR[i]);
            }

            // Second read while completely empty must zero-fill all 256 samples.
            for (int i = 0; i < 256; i++) { outL[i] = 1f; outR[i] = 1f; }
            ret = InvokeNativeRead(cb, ring, outL, outR, 256);
            Assert.Equal(256u, ret);
            Assert.Equal(2L, ring.CallbackCount);
            Assert.Equal(512L, ring.TotalSamplesOut);
            for (int i = 0; i < 256; i++)
            {
                Assert.Equal(0f, outL[i]);
                Assert.Equal(0f, outR[i]);
            }
        }

        [Fact]
        public void NativeCallback_WrapAroundPastCapacity_PreservesExactData()
        {
            var cb = GetNativeCallback();
            using var ring = new NativeAudioRing();

            const int block = 256;
            const int blocks = 24; // 6144 samples > 4096 capacity
            var srcL = new float[block];
            var srcR = new float[block];
            var outL = new float[block];
            var outR = new float[block];

            // Pre-fill 1 block so read and write indices are staggered across the wrap boundary.
            for (int i = 0; i < block; i++) { srcL[i] = -1f; srcR[i] = -2f; }
            Assert.Equal(block, ring.WriteBlock(srcL, srcR, block));
            InvokeNativeRead(cb, ring, outL, outR, block);

            for (int b = 0; b < blocks; b++)
            {
                for (int i = 0; i < block; i++)
                {
                    srcL[i] = b * 1000f + i;
                    srcR[i] = -(b * 1000f + i);
                }
                Assert.Equal(block, ring.WriteBlock(srcL, srcR, block));

                uint ret = InvokeNativeRead(cb, ring, outL, outR, block);
                Assert.Equal((uint)block, ret);
                for (int i = 0; i < block; i++)
                {
                    Assert.Equal(srcL[i], outL[i]);
                    Assert.Equal(srcR[i], outR[i]);
                }
            }

            Assert.Equal(1L + blocks, ring.CallbackCount);
            Assert.Equal((1L + blocks) * block, ring.TotalSamplesOut);
        }

        [Fact]
        public void NativeCallback_ZeroSamplesRequest_IsNoOpForBuffers()
        {
            var cb = GetNativeCallback();
            using var ring = new NativeAudioRing();

            var outL = new float[] { 42f };
            var outR = new float[] { -42f };
            uint ret = InvokeNativeRead(cb, ring, outL, outR, 0);

            Assert.Equal(0u, ret);
            Assert.Equal(42f, outL[0]);
            Assert.Equal(-42f, outR[0]);
            Assert.Equal(1L, ring.CallbackCount);
            Assert.Equal(0L, ring.TotalSamplesOut);
        }

        [Fact]
        public void NativeCallback_StampsHardwareTscAndConvertsToAccurateQpc()
        {
            var cb = GetNativeCallback();
            using var ring = new NativeAudioRing();

            Assert.False(ring.TryGetCallbackClock(out _, out _, out _, out _, out _));

            var src = new float[256];
            var dstL = new float[256];
            var dstR = new float[256];
            ring.WriteBlock(src, src, 256);

            ulong tscBefore = NativeAudioRing.ReadCpuTsc();
            long qpcBefore = System.Diagnostics.Stopwatch.GetTimestamp();

            InvokeNativeRead(cb, ring, dstL, dstR, 256);

            long qpcAfter = System.Diagnostics.Stopwatch.GetTimestamp();
            ulong tscAfter = NativeAudioRing.ReadCpuTsc();

            // Simulate a 2 ms delayed producer wakeup after CRIWARE's callback.
            System.Threading.Thread.Sleep(2);

            Assert.True(ring.TryGetCallbackClock(
                out long cbCount,
                out uint rdIdx,
                out int lastBlk,
                out ulong cbTsc,
                out long cbQpc));

            Assert.Equal(1L, cbCount);
            Assert.Equal(256u, rdIdx);
            Assert.Equal(256, lastBlk);
            Assert.True(cbTsc >= tscBefore && cbTsc <= tscAfter, "Callback TSC must lie within [tscBefore, tscAfter].");

            double toleranceTicks = System.Diagnostics.Stopwatch.Frequency * 0.0005; // 0.5 ms tolerance
            Assert.InRange((double)cbQpc, qpcBefore - toleranceTicks, qpcAfter + toleranceTicks);
        }

        [Fact]
        public void EndToEnd_SchedulerThroughNativeAudioRing_LocksBeatsTo24000Samples()
        {
            var cb = GetNativeCallback();
            using var ring = new NativeAudioRing();
            var scheduler = new AnswerSoundScheduler();

            float[] impulse = new float[] { 0.9f };
            scheduler.SetWaveform(impulse, impulse);

            var triggers = new double[16];
            for (int i = 0; i < triggers.Length; i++) triggers[i] = 3000.0 + i * 500.0;
            scheduler.SetChartTriggers(triggers);

            const long ticksPerSec = 10_000_000L;
            const int block = 256;
            const int cushion = 768; // 16 ms cushion matching PrecisionAnswerSound
            var prodL = new float[block];
            var prodR = new float[block];
            var dacL = new float[block];
            var dacR = new float[block];
            var rng = new Random(99);

            double simSec = 0.0;
            double nextDacSec = 0.0;
            double nextFrameSec = 0.0;
            long dacSample = 0;
            var hitDacSamples = new List<long>();

            // Pre-fill cushion before DAC starts.
            while (ring.QueuedSamples < cushion)
            {
                scheduler.RenderBlock(prodL, prodR, block, 0, ticksPerSec);
                ring.WriteBlock(prodL, prodR, block);
            }

            while (simSec < 12.0)
            {
                if (nextDacSec <= nextFrameSec)
                {
                    simSec = nextDacSec;
                    nextDacSec += block / (double)AnswerSoundScheduler.SampleRate;

                    InvokeNativeRead(cb, ring, dacL, dacR, block);
                    for (int i = 0; i < block; i++)
                    {
                        if (dacL[i] > 0.5f) hitDacSamples.Add(dacSample + i);
                    }
                    dacSample += block;

                    // Producer wakes with +/-1.5 ms OS jitter and refills ring to cushion.
                    double wakeJitter = (rng.NextDouble() * 3.0 - 1.5) * 1e-3;
                    long wakeTicks = (long)Math.Round((simSec + wakeJitter) * ticksPerSec);
                    while (ring.QueuedSamples < cushion)
                    {
                        uint queuedAfter = ring.QueuedSamples + block;
                        long playoutTicks = wakeTicks + (long)Math.Round((queuedAfter / (double)AnswerSoundScheduler.SampleRate) * ticksPerSec);
                        scheduler.RenderBlock(prodL, prodR, block, playoutTicks, ticksPerSec);
                        ring.WriteBlock(prodL, prodR, block);
                    }
                }
                else
                {
                    simSec = nextFrameSec;
                    nextFrameSec += 1.0 / 60.0;
                    long frameTicks = (long)Math.Round(simSec * ticksPerSec);
                    scheduler.SyncFromMainThread(true, (float)(simSec * 1000.0), frameTicks, ticksPerSec);
                }
            }

            Assert.Equal(triggers.Length, hitDacSamples.Count);
            for (int i = 1; i < hitDacSamples.Count; i++)
            {
                long interval = hitDacSamples[i] - hitDacSamples[i - 1];
                Assert.InRange(interval, 24000 - 2, 24000 + 2);
            }
        }
    }
}
