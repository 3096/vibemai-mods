using System;

namespace PrecisionTiming.Core
{
    // Pure, allocation-free, 48 kHz sample-accurate answer-sound scheduler and
    // voice mixer. No Unity or CRIWARE dependencies so it runs directly under
    // xUnit for deterministic timing verification.
    //
    // Architecture:
    //   - RenderBlock() renders stereo 48 kHz blocks on a monotonic sample
    //     counter locked strictly to the DAC clock, completely bypassing Unity's
    //     60 FPS frame cadence and CRIWARE's 120 Hz (8.333 ms) Atom Server start
    //     queue.
    //   - SyncFromMainThread() runs once per Unity frame right after
    //     NotesManager.UpdateTimer(). It anchors song-time (msec) to the audio
    //     stream's sample counter with a two-stage PLL:
    //       * Acquire phase (first 60 frames, e.g. pre-roll): alpha = 0.08
    //         to average out OS callback jitter to < 0.3 ms before note 1.
    //       * Track phase: alpha = 0.002 so hit-to-hit spacing stays locked to
    //         the 48 kHz DAC crystal (< 0.02 ms jitter) while gently following
    //         QPC-vs-DAC crystal drift (~30 ppm).
    //       * Hard re-anchor whenever |error| > 25 ms (seek / practice loop).
    public sealed class AnswerSoundScheduler
    {
        public const int SampleRate = 48000;
        public const double SamplesPerMsec = 48.0;
        public const float StockAnswerLeadMs = 33.0f;
        public const int MaxVoices = 8;

        // Exact internal ACB/ACF gain of SE_GAME_ANSWER (CueId 88) in Mai2Cue.acb + Mai2.acf:
        //   Category "SE" (0x0047 = 0.71) * Sequence[40] (0x0062 = 0.98) * Track[50] (0x00EC = 2.36) = 1.642088.
        // CriAtomExOutputAnalyzer taps the raw decoded voice PCM (peak ~1.0) prior to these
        // multipliers. In stock Sinmai, default Guide Sound Volume 6 (0.6) plays at
        // 0.6 * 1.642088 = 0.985 (~0 dBFS), while Volume 7..10 boosts up to 1.642x (+4.31 dB).
        public const float NativeSeCategoryGain = 0.71f;
        public const float NativeAnswerSequenceGain = 0.98f;
        public const float NativeAnswerTrackGain = 2.36f;
        public const float NativeAnswerCueGain = NativeSeCategoryGain * NativeAnswerSequenceGain * NativeAnswerTrackGain;

        static readonly float[] HpCurveControls = new float[]
        {
            0.00f, 0.05f, 0.10f, 0.15f, 0.20f, 0.25f, 0.30f, 0.35f, 0.40f, 0.45f, 0.50f, 1.00f
        };

        // Mai2.acf Graph[0] (Options_HeadphoneVolume_L) & Graph[1] (Options_HeadphoneVolume_R)
        static readonly float[] HpCurveDestLeft = new float[]
        {
            0.0100f, 0.0200f, 0.0400f, 0.0600f, 0.0800f, 0.1139f, 0.1496f, 0.2000f, 0.2573f, 0.3200f, 0.3886f, 1.0000f
        };

        static readonly float[] HpCurveDestRight = new float[]
        {
            0.0100f, 0.0200f, 0.0400f, 0.0581f, 0.0756f, 0.1115f, 0.1522f, 0.2039f, 0.2635f, 0.3216f, 0.3933f, 1.0000f
        };

        const double ReanchorThresholdMs = 25.0;
        const double TrackDeadbandMs = 0.25;
        const int AcquireFrames = 45;
        const double AcquireAlpha = 0.12;
        const double TrackAlpha = 0.001;

        readonly object _sync = new object();

        float[] _pcmL;
        float[] _pcmR;
        int _pcmLength;

        double[] _triggerMsecs;
        int _cursor;

        long _totalSamples;
        long _lastCbEndSample;
        long _lastCbHostTicks;
        long _cbCount;
        int _lastBlockSize;

        bool _playing;
        bool _anchored;
        double _anchorSample;
        int _syncFrames;
        double _lastAnchorErrorMs;
        long _firedCount;

        readonly bool[] _voiceActive = new bool[MaxVoices];
        readonly int[] _voicePos = new int[MaxVoices];
        readonly int[] _voiceStartOffset = new int[MaxVoices];

        public long CallbackCount { get { lock (_sync) return _cbCount; } }
        public int LastBlockSize { get { lock (_sync) return _lastBlockSize; } }
        public long FiredCount { get { lock (_sync) return _firedCount; } }
        public double LastAnchorErrorMs { get { lock (_sync) return _lastAnchorErrorMs; } }
        public bool HasWaveform { get { lock (_sync) return _pcmLength > 0; } }
        public int WaveformSamples { get { lock (_sync) return _pcmLength; } }

        public void SetWaveform(float[] left, float[] right)
        {
            if (left == null || left.Length == 0) return;
            float[] r = (right != null && right.Length == left.Length) ? right : left;
            lock (_sync)
            {
                _pcmL = left;
                _pcmR = r;
                _pcmLength = left.Length;
                for (int i = 0; i < MaxVoices; i++) _voiceActive[i] = false;
            }
        }

        public void SetChartTriggers(double[] sortedTriggerMsecs)
        {
            lock (_sync)
            {
                _triggerMsecs = sortedTriggerMsecs;
                _cursor = 0;
                _anchored = false;
                _syncFrames = 0;
                _lastAnchorErrorMs = 0.0;
            }
        }

        public void ForceReanchor()
        {
            lock (_sync)
            {
                _anchored = false;
                _syncFrames = 0;
                _lastAnchorErrorMs = 0.0;
            }
        }

        public void ResetChart()
        {
            lock (_sync)
            {
                _triggerMsecs = null;
                _cursor = 0;
                _playing = false;
                _anchored = false;
                _syncFrames = 0;
                _lastAnchorErrorMs = 0.0;
                _firedCount = 0;
                for (int i = 0; i < MaxVoices; i++) _voiceActive[i] = false;
            }
        }

        public void SyncFromMainThread(bool isPlaying, float songMsec, long hostTicksNow, long hostTicksPerSec)
        {
            lock (_sync)
            {
                if (!isPlaying)
                {
                    _playing = false;
                    _anchored = false;
                    _syncFrames = 0;
                    return;
                }

                _playing = true;
                if (_cbCount < 2 || hostTicksPerSec <= 0)
                {
                    return;
                }

                double dtSec = (hostTicksNow - _lastCbHostTicks) / (double)hostTicksPerSec;
                if (dtSec < -0.05) dtSec = -0.05;
                if (dtSec > 0.1) dtSec = 0.1;

                double estCurrentSample = _lastCbEndSample + dtSec * SampleRate;
                double observedAnchor = estCurrentSample - songMsec * SamplesPerMsec;

                if (!_anchored)
                {
                    _anchorSample = observedAnchor;
                    _anchored = true;
                    _syncFrames = 0;
                    _lastAnchorErrorMs = 0.0;
                    ResyncCursorLocked(_lastCbEndSample);
                    return;
                }

                double errSamples = observedAnchor - _anchorSample;
                double errMs = errSamples / SamplesPerMsec;
                _lastAnchorErrorMs = errMs;

                if (Math.Abs(errMs) > ReanchorThresholdMs)
                {
                    _anchorSample = observedAnchor;
                    _syncFrames = 0;
                    ResyncCursorLocked(_lastCbEndSample);
                    return;
                }

                _syncFrames++;
                if (_syncFrames <= AcquireFrames)
                {
                    // Zero deadband during initial pre-roll acquire so _anchorSample
                    // converges to < 0.05 ms before Note 1 arrives.
                    _anchorSample += errSamples * AcquireAlpha;
                }
                else if (Math.Abs(errMs) > TrackDeadbandMs)
                {
                    _anchorSample += errSamples * TrackAlpha;
                }
            }
        }

        void ResyncCursorLocked(long fromSample)
        {
            _cursor = 0;
            if (_triggerMsecs == null) return;
            while (_cursor < _triggerMsecs.Length)
            {
                long fireSample = (long)Math.Round(_anchorSample + _triggerMsecs[_cursor] * SamplesPerMsec);
                if (fireSample >= fromSample) break;
                _cursor++;
            }
        }

        public int RenderBlock(float[] outL, float[] outR, int numSamples, long hostTicksNow, long hostTicksPerSec)
        {
            if (numSamples <= 0 || outL == null || outR == null) return 0;
            if (numSamples > outL.Length) numSamples = outL.Length;
            if (numSamples > outR.Length) numSamples = outR.Length;

            for (int i = 0; i < numSamples; i++)
            {
                outL[i] = 0f;
                outR[i] = 0f;
            }

            float[] pcmL;
            float[] pcmR;
            int pcmLen;

            lock (_sync)
            {
                long blockStart = _totalSamples;
                long blockEnd = blockStart + numSamples;
                _totalSamples = blockEnd;
                _lastCbEndSample = blockEnd;
                _lastCbHostTicks = hostTicksNow;
                _cbCount++;
                _lastBlockSize = numSamples;

                pcmL = _pcmL;
                pcmR = _pcmR;
                pcmLen = _pcmLength;

                if (_playing && _anchored && _triggerMsecs != null && pcmLen > 0)
                {
                    while (_cursor < _triggerMsecs.Length)
                    {
                        long fireSample = (long)Math.Round(_anchorSample + _triggerMsecs[_cursor] * SamplesPerMsec);
                        if (fireSample >= blockEnd) break;
                        if (fireSample >= blockStart)
                        {
                            SpawnVoiceLocked((int)(fireSample - blockStart));
                            _firedCount++;
                        }
                        _cursor++;
                    }
                }

                if (pcmLen > 0)
                {
                    for (int v = 0; v < MaxVoices; v++)
                    {
                        if (!_voiceActive[v]) continue;
                        int startOff = _voiceStartOffset[v];
                        int pos = _voicePos[v];
                        for (int i = startOff; i < numSamples; i++)
                        {
                            if (pos >= pcmLen)
                            {
                                _voiceActive[v] = false;
                                break;
                            }
                            outL[i] += pcmL[pos];
                            outR[i] += pcmR[pos];
                            pos++;
                        }
                        if (_voiceActive[v])
                        {
                            _voicePos[v] = pos;
                            _voiceStartOffset[v] = 0;
                            if (pos >= pcmLen) _voiceActive[v] = false;
                        }
                    }
                }
            }

            for (int i = 0; i < numSamples; i++)
            {
                if (outL[i] > 1f) outL[i] = 1f;
                else if (outL[i] < -1f) outL[i] = -1f;
                if (outR[i] > 1f) outR[i] = 1f;
                else if (outR[i] < -1f) outR[i] = -1f;
            }

            return numSamples;
        }

        void SpawnVoiceLocked(int startOffset)
        {
            int slot = -1;
            int oldestPos = -1;
            for (int v = 0; v < MaxVoices; v++)
            {
                if (!_voiceActive[v]) { slot = v; break; }
                if (_voicePos[v] > oldestPos) { oldestPos = _voicePos[v]; slot = v; }
            }
            if (slot < 0) slot = 0;
            _voiceActive[slot] = true;
            _voicePos[slot] = 0;
            _voiceStartOffset[slot] = startOffset;
        }

        // Computes the trigger shift (in ms) added to NotesReader's note.time.msec.
        // Because VisualOffsetMs is added to UserOption.GetAdjustMSec() (and therefore
        // baked into every note.time.msec), subtracting visualOffsetMs here keeps
        // Answer Sound strictly locked to BGM while shifting AUD - VIS by -visualOffsetMs.
        public static double ComputeTriggerShiftMs(double auxInBufferCompensationMs, float visualOffsetMs, float answerSoundOffsetMs)
        {
            return StockAnswerLeadMs - auxInBufferCompensationMs - visualOffsetMs + answerSoundOffsetMs;
        }

        public static float EvaluateStockHeadphoneAisac(float hpVolume, int side)
        {
            float[] dest = (side == 1) ? HpCurveDestRight : HpCurveDestLeft;
            if (float.IsNaN(hpVolume) || hpVolume <= HpCurveControls[0]) return dest[0];
            int last = HpCurveControls.Length - 1;
            if (hpVolume >= HpCurveControls[last]) return dest[last];

            for (int i = 0; i < last; i++)
            {
                float x0 = HpCurveControls[i];
                float x1 = HpCurveControls[i + 1];
                if (hpVolume <= x1)
                {
                    float t = (hpVolume - x0) / (x1 - x0);
                    return dest[i] + (dest[i + 1] - dest[i]) * t;
                }
            }
            return dest[last];
        }

        // Reproduces SoundCtrl.Play() + Mai2.acf GlobalAisac bus sends for SE_GAME_ANSWER.
        public static void ComputeStockBusSends(
            float masterVolume,
            float headphoneVolume,
            float answerVolume,
            int side,
            out float speakerSend,
            out float headphoneSend)
        {
            if (answerVolume <= 0f || masterVolume <= 0f || float.IsNaN(answerVolume) || float.IsNaN(masterVolume))
            {
                speakerSend = 0f;
                headphoneSend = 0f;
                return;
            }
            float volAisac = masterVolume * answerVolume;
            if (volAisac < 0f) volAisac = 0f;
            else if (volAisac > 1f) volAisac = 1f;

            speakerSend = volAisac;
            headphoneSend = EvaluateStockHeadphoneAisac(headphoneVolume, side) * volAisac;
        }

        // Collapses simultaneous chart timestamps (Each pairs, Star+Slide heads)
        // within epsilonMs of the previous kept timestamp into a single trigger.
        public static float[] DeduplicateSortedMsec(float[] sortedMsec, float epsilonMs)
        {
            if (sortedMsec == null || sortedMsec.Length == 0) return new float[0];
            float eps = epsilonMs < 0f ? 0f : epsilonMs;
            float[] tmp = new float[sortedMsec.Length];
            int count = 0;
            for (int i = 0; i < sortedMsec.Length; i++)
            {
                float t = sortedMsec[i];
                if (float.IsNaN(t) || float.IsInfinity(t)) continue;
                if (count == 0 || (t - tmp[count - 1]) > eps)
                {
                    tmp[count++] = t;
                }
            }
            if (count == sortedMsec.Length) return tmp;
            float[] result = new float[count];
            Array.Copy(tmp, result, count);
            return result;
        }

        public static bool TrimWaveform(
            float[] rawL, float[] rawR, int count,
            float startThreshold, float endThreshold,
            out float[] trimmedL, out float[] trimmedR, out float peak)
        {
            trimmedL = null;
            trimmedR = null;
            peak = 0f;
            if (rawL == null || count <= 0) return false;
            if (count > rawL.Length) count = rawL.Length;
            float[] srcR = (rawR != null && rawR.Length >= count) ? rawR : rawL;

            int first = -1;
            int last = -1;
            for (int i = 0; i < count; i++)
            {
                float a = Math.Abs(rawL[i]);
                float b = Math.Abs(srcR[i]);
                float m = a > b ? a : b;
                if (m > peak) peak = m;
                if (first < 0 && m >= startThreshold) first = i;
                if (m >= endThreshold) last = i;
            }

            if (first < 0 || last < first) return false;
            first = first > 4 ? first - 4 : 0;
            int len = last - first + 1;
            trimmedL = new float[len];
            trimmedR = new float[len];
            Array.Copy(rawL, first, trimmedL, 0, len);
            Array.Copy(srcR, first, trimmedR, 0, len);
            return true;
        }

        public static float ComputeWindowRms(float[] left, float[] right, int startSample, int endSample)
        {
            if (left == null || left.Length == 0) return 0f;
            float[] r = (right != null && right.Length == left.Length) ? right : left;
            if (startSample < 0) startSample = 0;
            if (endSample > left.Length) endSample = left.Length;
            int count = endSample - startSample;
            if (count <= 0) return 0f;

            double sumSq = 0.0;
            for (int i = startSample; i < endSample; i++)
            {
                double m = 0.5 * ((double)left[i] + (double)r[i]);
                double e = 0.5 * ((double)left[i] * left[i] + (double)r[i] * r[i]);
                sumSq += e > m * m ? e : m * m;
            }
            return (float)Math.Sqrt(sumSq / count);
        }

        public static void BuildFallbackClick(out float[] left, out float[] right)
        {
            int len = (int)(SampleRate * 0.068);
            left = new float[len];
            right = new float[len];
            for (int i = 0; i < len; i++)
            {
                double t = i / (double)SampleRate;
                double click = Math.Sin(2.0 * Math.PI * 1950.0 * t) * Math.Exp(-t / 0.0035) * 0.55;
                double body = Math.Sin(2.0 * Math.PI * 175.0 * t) * Math.Exp(-t / 0.014) * 0.45;
                float s = (float)(click + body);
                left[i] = s;
                right[i] = s;
            }
        }

        public static bool ParseWav16(byte[] wav, out float[] left, out float[] right, out int sampleRate)
        {
            left = null;
            right = null;
            sampleRate = 0;
            if (wav == null || wav.Length < 44) return false;
            if (wav[0] != 'R' || wav[1] != 'I' || wav[2] != 'F' || wav[3] != 'F') return false;
            if (wav[8] != 'W' || wav[9] != 'A' || wav[10] != 'V' || wav[11] != 'E') return false;

            int channels = 0;
            int bitsPerSample = 0;
            int audioFormat = 0;
            int dataOffset = -1;
            int dataSize = 0;

            int pos = 12;
            while (pos + 8 <= wav.Length)
            {
                int chunkSize = BitConverter.ToInt32(wav, pos + 4);
                if (chunkSize < 0 || pos + 8 + chunkSize > wav.Length) break;
                if (wav[pos] == 'f' && wav[pos + 1] == 'm' && wav[pos + 2] == 't' && wav[pos + 3] == ' ' && chunkSize >= 16)
                {
                    audioFormat = BitConverter.ToInt16(wav, pos + 8);
                    channels = BitConverter.ToInt16(wav, pos + 10);
                    sampleRate = BitConverter.ToInt32(wav, pos + 12);
                    bitsPerSample = BitConverter.ToInt16(wav, pos + 22);
                }
                else if (wav[pos] == 'd' && wav[pos + 1] == 'a' && wav[pos + 2] == 't' && wav[pos + 3] == 'a')
                {
                    dataOffset = pos + 8;
                    dataSize = chunkSize;
                    break;
                }
                pos += 8 + chunkSize + (chunkSize & 1);
            }

            if (audioFormat != 1 || bitsPerSample != 16 || (channels != 1 && channels != 2) || dataOffset < 0 || sampleRate <= 0)
                return false;

            int bytesPerFrame = channels * 2;
            int frames = dataSize / bytesPerFrame;
            if (frames <= 0) return false;

            left = new float[frames];
            right = new float[frames];
            const float inv = 1f / 32768f;
            for (int i = 0; i < frames; i++)
            {
                int o = dataOffset + i * bytesPerFrame;
                float l = BitConverter.ToInt16(wav, o) * inv;
                float r = (channels == 2) ? BitConverter.ToInt16(wav, o + 2) * inv : l;
                left[i] = l;
                right[i] = r;
            }
            return true;
        }
    }
}
