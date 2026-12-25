using System;
using System.Collections.Generic;
using System.IO;
using PrecisionTiming.Core;
using Xunit;

namespace PrecisionTiming.Tests
{
    public sealed class AnswerSoundSchedulerTests
    {
        [Fact]
        public void Scheduler_Locks500msBeats_Under2msCallbackJitter()
        {
            var scheduler = new AnswerSoundScheduler();
            // Short 16-sample impulse waveform so exact trigger sample indices are unambiguous.
            float[] impulse = new float[16];
            impulse[0] = 0.9f;
            scheduler.SetWaveform(impulse, impulse);

            // 120 BPM (500 ms spacing) starting at 3000 ms (after ~180 frames of 60 FPS pre-roll).
            var triggers = new double[20];
            for (int i = 0; i < triggers.Length; i++)
            {
                triggers[i] = 3000.0 + i * 500.0;
            }
            scheduler.SetChartTriggers(triggers);

            const long ticksPerSec = 10_000_000L;
            const int blockSize = 256; // 5.333 ms @ 48 kHz
            var outL = new float[blockSize];
            var outR = new float[blockSize];
            var rng = new Random(12345);

            double simTimeSec = 0.0;
            double nextAudioSec = 0.0;
            double nextFrameSec = 0.0;
            long totalSamples = 0;
            var hitSamples = new List<long>();

            while (simTimeSec < 14.0)
            {
                if (nextAudioSec <= nextFrameSec)
                {
                    simTimeSec = nextAudioSec;
                    nextAudioSec += blockSize / (double)AnswerSoundScheduler.SampleRate;

                    // +/-2 ms OS wake jitter on callback timestamp
                    double jitterSec = (rng.NextDouble() * 4.0 - 2.0) * 1e-3;
                    long cbTicks = (long)Math.Round((simTimeSec + jitterSec) * ticksPerSec);
                    scheduler.RenderBlock(outL, outR, blockSize, cbTicks, ticksPerSec);

                    for (int i = 0; i < blockSize; i++)
                    {
                        if (outL[i] > 0.5f)
                        {
                            hitSamples.Add(totalSamples + i);
                        }
                    }
                    totalSamples += blockSize;
                }
                else
                {
                    simTimeSec = nextFrameSec;
                    nextFrameSec += 1.0 / 60.0;

                    long frameTicks = (long)Math.Round(simTimeSec * ticksPerSec);
                    float songMsec = (float)(simTimeSec * 1000.0);
                    scheduler.SyncFromMainThread(true, songMsec, frameTicks, ticksPerSec);
                }
            }

            Assert.Equal(triggers.Length, hitSamples.Count);
            Assert.Equal(triggers.Length, scheduler.FiredCount);

            // Expected interval = 500 ms * 48 samples/ms = 24,000 samples.
            for (int i = 1; i < hitSamples.Count; i++)
            {
                long interval = hitSamples[i] - hitSamples[i - 1];
                Assert.InRange(interval, 24000 - 2, 24000 + 2);
            }
        }

        [Fact]
        public void Scheduler_DoesNotFireWhenPaused_AndReanchorsOnBackwardSeek()
        {
            var scheduler = new AnswerSoundScheduler();
            float[] impulse = new float[] { 0.8f };
            scheduler.SetWaveform(impulse, impulse);
            scheduler.SetChartTriggers(new double[] { 1000.0, 2000.0 });

            const long ticksPerSec = 10_000_000L;
            const int blockSize = 256;
            var outL = new float[blockSize];
            var outR = new float[blockSize];

            // Warm up two callbacks so scheduler accepts SyncFromMainThread.
            scheduler.RenderBlock(outL, outR, blockSize, 0, ticksPerSec);
            scheduler.RenderBlock(outL, outR, blockSize, 53_333, ticksPerSec);

            // While paused, no triggers fire even as audio blocks advance.
            scheduler.SyncFromMainThread(false, 995f, 53_333, ticksPerSec);
            for (int b = 0; b < 30; b++)
            {
                scheduler.RenderBlock(outL, outR, blockSize, 100_000 + b * 53_333L, ticksPerSec);
            }
            Assert.Equal(0, scheduler.FiredCount);

            // Resume at 990 ms and render past 1000 ms -> trigger 1 fires.
            long tNow = 100_000 + 30 * 53_333L;
            scheduler.SyncFromMainThread(true, 990f, tNow, ticksPerSec);
            for (int b = 1; b <= 6; b++)
            {
                scheduler.RenderBlock(outL, outR, blockSize, tNow + b * 53_333L, ticksPerSec);
            }
            Assert.Equal(1, scheduler.FiredCount);

            // Backward seek (e.g. practice loop) back to 990 ms (> 25 ms error -> hard re-anchor).
            tNow += 6 * 53_333L;
            scheduler.SyncFromMainThread(true, 990f, tNow, ticksPerSec);
            for (int b = 1; b <= 6; b++)
            {
                scheduler.RenderBlock(outL, outR, blockSize, tNow + b * 53_333L, ticksPerSec);
            }
            Assert.Equal(2, scheduler.FiredCount);
        }

        [Fact]
        public void StockGainAndBusCurves_MatchMai2AcbAndAcf()
        {
            // Default Vol 6 (0.6) * 1.642088 = 0.98525 (~1.0 full-scale); Vol 10 (1.0) = 1.642088 (+4.31 dB).
            Assert.Equal(0.71f * 0.98f * 2.36f, AnswerSoundScheduler.NativeAnswerCueGain, 5);
            Assert.InRange(0.6f * AnswerSoundScheduler.NativeAnswerCueGain, 0.98f, 0.99f);

            // Vol 10 (1.0), Master 1.0, HP 0.5 (10/20) -> spk=1.0, hp=0.3886 (1P) / 0.3933 (2P)
            AnswerSoundScheduler.ComputeStockBusSends(1.0f, 0.5f, 1.0f, 0, out float spk1P, out float hp1P);
            Assert.Equal(1.0f, spk1P, 4);
            Assert.Equal(0.3886f, hp1P, 4);

            AnswerSoundScheduler.ComputeStockBusSends(1.0f, 0.5f, 0.6f, 1, out float spk2P, out float hp2P);
            Assert.Equal(0.6f, spk2P, 4);
            Assert.Equal(0.3933f * 0.6f, hp2P, 4);

            // Mute -> 0 on both buses
            AnswerSoundScheduler.ComputeStockBusSends(1.0f, 1.0f, 0.0f, 0, out float spkMute, out float hpMute);
            Assert.Equal(0f, spkMute);
            Assert.Equal(0f, hpMute);
        }

        [Fact]
        public void ComputeTriggerShiftMs_CounterShiftsVisualOffsetWhilePreservingAnswerOffset()
        {
            const double auxComp = 10.0;

            // Baseline: 33.0 - 10.0 = 23.0 ms.
            Assert.Equal(23.0, AnswerSoundScheduler.ComputeTriggerShiftMs(auxComp, 0f, 0f), 6);

            // VisualOffsetMs = +33.8 ms shifts note.time.msec by +33.8 ms, so
            // answer sound trigger shift drops by -33.8 ms -> ANS stays locked to BGM
            // while AUD - VIS shifts by -33.8 ms.
            double baseNoteMsec = 1000.0;
            double shiftedNoteMsec = baseNoteMsec + 33.8;
            double ansWithoutVisOffset = baseNoteMsec + AnswerSoundScheduler.ComputeTriggerShiftMs(auxComp, 0f, 0f);
            double ansWithVisOffset = shiftedNoteMsec + AnswerSoundScheduler.ComputeTriggerShiftMs(auxComp, 33.8f, 0f);
            Assert.Equal(ansWithoutVisOffset, ansWithVisOffset, 4);
            Assert.Equal(-33.8, (ansWithVisOffset - shiftedNoteMsec) - (ansWithoutVisOffset - baseNoteMsec), 4);

            // AnswerSoundOffsetMs still trims ANS independently (+2.5 ms later).
            double ansTrimmed = shiftedNoteMsec + AnswerSoundScheduler.ComputeTriggerShiftMs(auxComp, 33.8f, 2.5f);
            Assert.Equal(2.5, ansTrimmed - ansWithVisOffset, 4);
        }

        [Fact]
        public void DeduplicateSortedMsec_CollapsesEachPairsAndFiltersNonFinite()
        {
            float[] input = new float[]
            {
                float.NaN,
                100.0f,
                100.0f,
                100.4f,
                250.0f,
                float.PositiveInfinity,
                250.5f,
                251.5f
            };

            float[] dedup = AnswerSoundScheduler.DeduplicateSortedMsec(input, 0.5f);

            Assert.Equal(new float[] { 100.0f, 250.0f, 251.5f }, dedup);
        }

        [Fact]
        public void TrimWaveform_StripsLeadingAndTrailingSilenceWithLeadInMargin()
        {
            float[] rawL = new float[40];
            float[] rawR = new float[40];
            rawL[12] = 0.05f;
            rawR[15] = -0.8f;
            rawL[25] = 0.02f;

            bool ok = AnswerSoundScheduler.TrimWaveform(
                rawL, rawR, rawL.Length,
                startThreshold: 0.01f, endThreshold: 0.01f,
                out float[] trimmedL, out float[] trimmedR, out float peak);

            Assert.True(ok);
            Assert.Equal(0.8f, peak, 4);
            // first=12 with 4-sample lead-in => starts at index 8, ends at index 25 => 18 samples.
            Assert.Equal(18, trimmedL.Length);
            Assert.Equal(18, trimmedR.Length);
            Assert.Equal(0.05f, trimmedL[4], 4);
            Assert.Equal(-0.8f, trimmedR[7], 4);
            Assert.Equal(0.02f, trimmedL[17], 4);

            float rms = AnswerSoundScheduler.ComputeWindowRms(trimmedL, trimmedR, 0, trimmedL.Length);
            Assert.True(rms > 0.1f);
            Assert.Equal(0f, AnswerSoundScheduler.ComputeWindowRms(trimmedL, trimmedR, 10, 10));
        }

        [Fact]
        public void BuildFallbackClick_Produces68msStereoWaveform()
        {
            AnswerSoundScheduler.BuildFallbackClick(out float[] left, out float[] right);

            Assert.Equal((int)(AnswerSoundScheduler.SampleRate * 0.068), left.Length);
            Assert.Equal(left.Length, right.Length);
            float peak = 0f;
            for (int i = 0; i < left.Length; i++)
            {
                Assert.Equal(left[i], right[i]);
                if (Math.Abs(left[i]) > peak) peak = Math.Abs(left[i]);
            }
            Assert.InRange(peak, 0.4f, 1.0f);
        }

        [Fact]
        public void ParseWav16_ParsesValidStereoPcmAndRejectsInvalidHeaders()
        {
            byte[] wav = BuildPcm16Wav(48000, 2, new short[] { 16384, -16384, 32767, -32768 });

            bool ok = AnswerSoundScheduler.ParseWav16(wav, out float[] left, out float[] right, out int sampleRate);

            Assert.True(ok);
            Assert.Equal(48000, sampleRate);
            Assert.Equal(2, left.Length);
            Assert.Equal(2, right.Length);
            Assert.Equal(0.5f, left[0], 4);
            Assert.Equal(-0.5f, right[0], 4);
            Assert.Equal(32767f / 32768f, left[1], 4);
            Assert.Equal(-1.0f, right[1], 4);

            Assert.False(AnswerSoundScheduler.ParseWav16(new byte[10], out _, out _, out _));
            wav[0] = (byte)'X';
            Assert.False(AnswerSoundScheduler.ParseWav16(wav, out _, out _, out _));
        }

        static byte[] BuildPcm16Wav(int sampleRate, short channels, short[] interleavedSamples)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            int dataBytes = interleavedSamples.Length * 2;
            bw.Write(new[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F' });
            bw.Write(36 + dataBytes);
            bw.Write(new[] { (byte)'W', (byte)'A', (byte)'V', (byte)'E' });
            bw.Write(new[] { (byte)'f', (byte)'m', (byte)'t', (byte)' ' });
            bw.Write(16);
            bw.Write((short)1); // PCM
            bw.Write(channels);
            bw.Write(sampleRate);
            bw.Write(sampleRate * channels * 2);
            bw.Write((short)(channels * 2));
            bw.Write((short)16);
            bw.Write(new[] { (byte)'d', (byte)'a', (byte)'t', (byte)'a' });
            bw.Write(dataBytes);
            for (int i = 0; i < interleavedSamples.Length; i++)
            {
                bw.Write(interleavedSamples[i]);
            }
            return ms.ToArray();
        }
    }
}
