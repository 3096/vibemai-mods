using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using DB;
using HarmonyLib;
using MAI2.Util;
using Mai2.Mai2Cue;
using Manager;
using MelonLoader;
using Monitor.Game;
using PrecisionTiming.Core;

namespace PrecisionTiming
{
    // Sample-accurate (48 kHz) SE_GAME_ANSWER replacement running natively inside
    // CRIWARE's 8-channel ASR mixer via CriAtomExAuxIn + pure native x64
    // CriAudioReadStream callback (NativeAudioRing).
    //
    // Routes side 0 -> Speaker_L + Headphone_L and side 1 -> Speaker_R + Headphone_R
    // (with MasterOut = 0) so 8-channel cabinet speaker/headphone isolation and
    // per-player Answer Sound volume / mute settings match stock identically.
    internal static class PrecisionAnswerSound
    {
        const float DedupeEpsilonMs = 0.5f;
        const int ProducerBlockSamples = 256;
        const int TargetLeadSamples = 768; // 16.0 ms (3 CRIWARE ASR blocks)
        const int CaptureBufferSamples = 96000; // 2.0 s contiguous snapshot (SE_GAME_ANSWER is 16,907 samples = 352.2 ms)
        const int FallbackCaptureBufferSamples = 32768; // 682.7 ms fallback
        const int MinValidAnswerSamples = 12000; // >= 250 ms ensures no middle chunk was dropped
        const int MaxCaptureAttempts = 4;
        const double AuxInBufferCompensationMs = 10.0;

        sealed class SideEngine
        {
            public readonly int Side;
            public readonly AnswerSoundScheduler Scheduler = new AnswerSoundScheduler();
            public readonly object RingGate = new object();
            public readonly float[] TmpL = new float[ProducerBlockSamples];
            public readonly float[] TmpR = new float[ProducerBlockSamples];
            public NativeAudioRing Ring;
            public CriAtomExAuxIn AuxIn;
            public CriAudioReadStream ReadStream;
            public bool AuxInRunning;
            public long StartCallbackCount;
            public bool ChartIndexed;
            public float LastVoiceVolume = -1f;
            public float LastSpeakerSend = -1f;
            public float LastHeadphoneSend = -1f;

            public SideEngine(int side)
            {
                Side = side;
            }
        }

        static readonly SideEngine[] sides = { new SideEngine(0), new SideEngine(1) };

        static readonly object producerGate = new object();
        static Thread producerThread;
        static volatile bool producerRunning;

        static bool enabled = true;
        static float visualOffsetMs;
        static float offsetMs;
        static float gain = 1f;
        static string customWavPath = "";

        static bool initialized;
        static bool waveformReady;
        static bool captureStarted;
        static int captureAttempts;
        static int activeCaptureBufferSamples;
        static bool loggedInitFailure;

        static CriAtomExPlayer capturePlayer;
        static CriAtomExOutputAnalyzer captureAnalyzer;
        static float[] captureBufL;
        static float[] captureBufR;
        static long captureStartTicks;

        static FieldInfo soundCtrlAcbsField;
        static FieldInfo soundCtrlHpVolField;
        static FieldInfo acbObjAcbField;
        static FieldInfo notesMgrStopwatchField;

        public static bool Enabled { get { return enabled; } }

        public static bool IsAnyAuxInActive()
        {
            for (int i = 0; i < sides.Length; i++)
            {
                if (sides[i].AuxInRunning || sides[i].AuxIn != null || sides[i].Ring != null) return true;
            }
            return false;
        }

        public static void Configure(bool isEnabled, float visualOffset, float answerOffsetMs, float answerGain, string wavPath)
        {
            enabled = isEnabled;
            visualOffsetMs = visualOffset;
            offsetMs = answerOffsetMs;
            gain = answerGain > 0f ? answerGain : 1f;
            customWavPath = wavPath ?? "";
        }

        public static void SetEnabled(bool on)
        {
            if (enabled == on) return;
            enabled = on;
            if (!on) OnSongEnd();
            else Reset();
        }

        public static void NotifyChartClockSnapped()
        {
            for (int i = 0; i < sides.Length; i++)
            {
                sides[i].Scheduler.ForceReanchor();
            }
        }

        public static void Install(HarmonyLib.Harmony h)
        {
            var reserve = AccessTools.Method(typeof(GameSingleCueCtrl), "ReserveAnswerSe", new System.Type[] { typeof(int) });
            if (reserve != null)
            {
                h.Patch(reserve, prefix: new HarmonyMethod(typeof(PrecisionAnswerSound), "ReserveAnswerSePrefix"));
            }
            else
            {
                MelonLogger.Warning("[PrecisionTiming] GameSingleCueCtrl.ReserveAnswerSe not found; answer sound replacement inactive.");
            }
        }

        public static bool ReserveAnswerSePrefix(int index)
        {
            if (!enabled || !initialized || !waveformReady) return true;
            if (index < 0 || index >= sides.Length) return true;
            var eng = sides[index];
            if (!eng.AuxInRunning || eng.Ring == null) return true;
            if (eng.Ring.CallbackCount < 2 || (eng.Scheduler.CallbackCount - eng.StartCallbackCount) < 2) return true;
            return false;
        }

        static void StartAuxIn(SideEngine eng)
        {
            if (eng.AuxInRunning && eng.AuxIn != null && eng.Ring != null) return;
            IntPtr nativeCb = NativeAudioRing.CallbackFunctionPtr;
            if (nativeCb == IntPtr.Zero)
            {
                if (!loggedInitFailure)
                {
                    loggedInitFailure = true;
                    MelonLogger.Warning("[PrecisionTiming] Failed to allocate native x64 ring callback; falling back to stock SE_GAME_ANSWER.");
                }
                return;
            }
            try
            {
                lock (eng.RingGate)
                {
                    if (eng.AuxInRunning && eng.AuxIn != null && eng.Ring != null) return;

                    var cfg = CriAtomExAuxIn.Config.Default;
                    cfg.maxChannels = 2;
                    cfg.maxSamplingRate = AnswerSoundScheduler.SampleRate;
                    cfg.soundRendererType = CriAtomEx.SoundRendererType.Asr;

                    eng.Ring = new NativeAudioRing();
                    eng.ReadStream = new CriAudioReadStream(nativeCb, eng.Ring.ControlPtr);

                    float voiceVol = AnswerSoundScheduler.NativeAnswerCueGain * gain;
                    eng.AuxIn = new CriAtomExAuxIn(cfg);
                    eng.AuxIn.SetFormat(2, AnswerSoundScheduler.SampleRate);
                    eng.AuxIn.SetVolume(voiceVol);
                    eng.AuxIn.SetBusSendLevel("MasterOut", 0f);
                    eng.AuxIn.SetBusSendLevel(eng.Side == 0 ? "Speaker_L" : "Speaker_R", 0f);
                    eng.AuxIn.SetBusSendLevel(eng.Side == 0 ? "Headphone_L" : "Headphone_R", 0f);
                    eng.AuxIn.SetInputReadStream(eng.ReadStream);
                    eng.LastVoiceVolume = voiceVol;
                    eng.LastSpeakerSend = 0f;
                    eng.LastHeadphoneSend = 0f;

                    long nowTicks = Stopwatch.GetTimestamp();
                    long freq = Stopwatch.Frequency;
                    eng.StartCallbackCount = eng.Scheduler.CallbackCount;
                    while (eng.Ring.QueuedSamples < TargetLeadSamples)
                    {
                        uint queuedAfter = eng.Ring.QueuedSamples + ProducerBlockSamples;
                        long effTicks = nowTicks + (long)Math.Round((double)queuedAfter * (double)freq / (double)AnswerSoundScheduler.SampleRate);
                        int n = eng.Scheduler.RenderBlock(eng.TmpL, eng.TmpR, ProducerBlockSamples, effTicks, freq);
                        eng.Ring.WriteBlock(eng.TmpL, eng.TmpR, n);
                    }

                    eng.AuxIn.Start();
                    eng.AuxInRunning = true;
                }
                EnsureProducerStarted();
            }
            catch (Exception e)
            {
                if (!loggedInitFailure)
                {
                    loggedInitFailure = true;
                    MelonLogger.Warning("[PrecisionTiming] AuxIn start failed: " + e.Message);
                }
                StopAuxIn(eng);
            }
        }

        static void StopAuxIn(SideEngine eng)
        {
            bool hadHandle = eng.AuxIn != null || eng.AuxInRunning || eng.Ring != null;
            if (!hadHandle) return;
            lock (eng.RingGate)
            {
                eng.AuxInRunning = false;
                try
                {
                    if (eng.AuxIn != null)
                    {
                        SetVoiceAndSends(eng, 0f, 0f, 0f);
                        eng.AuxIn.Stop();
                        eng.AuxIn.Dispose();
                    }
                }
                catch { }
                eng.AuxIn = null;
                eng.ReadStream = null;
                try
                {
                    if (eng.Ring != null) eng.Ring.Dispose();
                }
                catch { }
                eng.Ring = null;
                eng.LastVoiceVolume = -1f;
                eng.LastSpeakerSend = -1f;
                eng.LastHeadphoneSend = -1f;
            }
            StopProducerIfIdle();
        }

        static void EnsureProducerStarted()
        {
            lock (producerGate)
            {
                if (producerRunning && producerThread != null && producerThread.IsAlive) return;
                producerRunning = true;
                producerThread = new Thread(ProducerLoop);
                producerThread.IsBackground = true;
                producerThread.Name = "PrecisionTiming.AudioProducer";
                producerThread.Priority = System.Threading.ThreadPriority.Highest;
                producerThread.Start();
            }
        }

        static void StopProducerIfIdle()
        {
            if (IsAnyAuxInActive()) return;
            Thread toJoin = null;
            lock (producerGate)
            {
                if (IsAnyAuxInActive()) return;
                producerRunning = false;
                toJoin = producerThread;
                producerThread = null;
            }
            if (toJoin != null && toJoin.IsAlive && toJoin != Thread.CurrentThread)
            {
                try { toJoin.Join(200); } catch { }
            }
        }

        static void ProducerLoop()
        {
            bool timerBoosted = false;
            try { timerBoosted = (timeBeginPeriod(1u) == 0u); } catch { }

            try
            {
                long freq = Stopwatch.Frequency;
                while (producerRunning)
                {
                    for (int i = 0; i < sides.Length; i++)
                    {
                        var eng = sides[i];
                        if (!eng.AuxInRunning) continue;
                        lock (eng.RingGate)
                        {
                            if (!eng.AuxInRunning || eng.Ring == null) continue;
                            int blocks = 0;
                            while (eng.Ring.QueuedSamples < TargetLeadSamples && blocks < 4)
                            {
                                long effTicks;
                                long cbCount;
                                uint cbReadIdx;
                                int cbBlock;
                                ulong cbTsc;
                                long cbQpcTicks;
                                if (eng.Ring.TryGetCallbackClock(out cbCount, out cbReadIdx, out cbBlock, out cbTsc, out cbQpcTicks))
                                {
                                    uint aheadSamples = unchecked((eng.Ring.WriteIndex + ProducerBlockSamples) - cbReadIdx);
                                    effTicks = cbQpcTicks + (long)Math.Round((double)aheadSamples * (double)freq / (double)AnswerSoundScheduler.SampleRate);
                                }
                                else
                                {
                                    long nowTicks = Stopwatch.GetTimestamp();
                                    uint queuedAfter = eng.Ring.QueuedSamples + ProducerBlockSamples;
                                    effTicks = nowTicks + (long)Math.Round((double)queuedAfter * (double)freq / (double)AnswerSoundScheduler.SampleRate);
                                }
                                int n = eng.Scheduler.RenderBlock(eng.TmpL, eng.TmpR, ProducerBlockSamples, effTicks, freq);
                                if (n <= 0) break;
                                if (eng.Ring.WriteBlock(eng.TmpL, eng.TmpR, n) <= 0) break;
                                blocks++;
                            }
                        }
                    }
                    Thread.Sleep(1);
                }
            }
            catch { }
            finally
            {
                if (timerBoosted)
                {
                    try { timeEndPeriod(1u); } catch { }
                }
            }
        }

        [DllImport("winmm.dll")]
        static extern uint timeBeginPeriod(uint uPeriod);

        [DllImport("winmm.dll")]
        static extern uint timeEndPeriod(uint uPeriod);

        public static void OnSongStart()
        {
            Reset();
            if (!enabled) return;
            if (!initialized) TryInitializeAuxIn();
            if (!initialized) return;

            for (int i = 0; i < sides.Length; i++)
            {
                bool shouldRun = true;
                try
                {
                    var ud = Singleton<UserDataManager>.Instance.GetUserData(i);
                    if (ud != null) shouldRun = ud.IsEntry;
                }
                catch { }
                if (shouldRun) StartAuxIn(sides[i]);
                else StopAuxIn(sides[i]);
            }
        }

        public static void OnSongEnd()
        {
            bool wasActive = IsAnyAuxInActive();
            Reset();
            for (int i = 0; i < sides.Length; i++)
            {
                StopAuxIn(sides[i]);
            }
            if (wasActive)
            {
                MelonLogger.Msg("[PrecisionTiming] AnswerSound AuxIn torn down (native ring freed, producer stopped).");
            }
        }

        public static void Reset()
        {
            for (int i = 0; i < sides.Length; i++)
            {
                if (sides[i].ChartIndexed && sides[i].Scheduler.FiredCount > 0)
                {
                    MelonLogger.Msg("[PrecisionTiming] AnswerSound side " + i
                        + " summary: fired=" + sides[i].Scheduler.FiredCount
                        + ", lastAnchorErr=" + sides[i].Scheduler.LastAnchorErrorMs.ToString("F2") + "ms.");
                }
                sides[i].ChartIndexed = false;
                sides[i].Scheduler.ResetChart();
            }
        }

        public static void PumpCapture()
        {
            if (!enabled) return;
            if (!initialized) TryInitializeAuxIn();
            if (!initialized || waveformReady) return;

            if (!string.IsNullOrEmpty(customWavPath))
            {
                if (TryLoadCustomWav(customWavPath)) return;
                customWavPath = "";
            }

            if (!captureStarted)
            {
                TryStartStockCapture();
                return;
            }

            double elapsedMs = (Stopwatch.GetTimestamp() - captureStartTicks) * 1000.0 / Stopwatch.Frequency;
            bool playEnded = (capturePlayer == null
                || capturePlayer.GetStatus() == CriAtomExPlayer.Status.PlayEnd
                || capturePlayer.GetStatus() == CriAtomExPlayer.Status.Stop);

            // Once SE_GAME_ANSWER (352.2 ms = 16,907 samples) reaches PlayEnd, the voice stops
            // writing into CRIWARE's 96,000-sample PcmCapturer buffer, so all 16,907 samples remain
            // intact in the buffer even across multi-second Unity boot stalls.
            if ((playEnded && elapsedMs >= 370.0) || elapsedMs >= 600.0)
            {
                FinishStockCapture();
            }
        }

        public static void OnGameProcessUpdate()
        {
            if (!enabled) return;
            if (!GameManager.IsInGame)
            {
                if (IsAnyAuxInActive()) OnSongEnd();
                return;
            }
            if (!initialized) TryInitializeAuxIn();
            if (!initialized) return;

            long nowTicks = Stopwatch.GetTimestamp();
            long freq = Stopwatch.Frequency;

            for (int side = 0; side < sides.Length; side++)
            {
                UpdateSide(sides[side], nowTicks, freq);
            }
        }

        static void UpdateSide(SideEngine eng, long nowTicks, long freq)
        {
            try
            {
                var mgr = NotesManager.Instance(eng.Side);
                bool isPlaying = mgr != null && mgr.IsPlaying() && IsStopwatchRunning();
                float songMsec = isPlaying ? NotesManager.GetCurrentMsec() : 0f;

                var score = Singleton<GamePlayManager>.Instance.GetGameScore(eng.Side);
                bool trackSkip = (score != null && score.IsTrackSkip);
                if (trackSkip) isPlaying = false;

                if (isPlaying && !eng.AuxInRunning)
                {
                    StartAuxIn(eng);
                }

                if (isPlaying && !eng.ChartIndexed)
                {
                    TryIndexChart(eng);
                }

                float masterVol = Singleton<SoundCtrl>.Instance._masterVolume;
                float hpVol = GetHeadphoneVolume(eng.Side);
                float ansVol = GetAnswerSoundVolume(score);
                float spkSend;
                float hpSend;
                AnswerSoundScheduler.ComputeStockBusSends(masterVol, hpVol, ansVol, eng.Side, out spkSend, out hpSend);
                SetVoiceAndSends(eng, AnswerSoundScheduler.NativeAnswerCueGain * gain, spkSend, hpSend);

                eng.Scheduler.SyncFromMainThread(isPlaying && eng.ChartIndexed && ansVol > 0f, songMsec, nowTicks, freq);
            }
            catch { }
        }

        static void TryIndexChart(SideEngine eng)
        {
            var mgr = NotesManager.Instance(eng.Side);
            if (mgr == null) return;
            var reader = mgr.getReader();
            if (reader == null) return;
            var list = reader.GetNoteList();
            if (list == null || list.Count == 0) return;

            var raw = new List<float>(list.Count + 64);
            for (int i = 0; i < list.Count; i++)
            {
                var n = list[i];
                if (n == null) continue;
                // Avoid calling isAllSlide() because AquaMai's MoveAnswerSound patches it to always return true.
                if (n.type.isSlide() || n.type.isConnectSlide()) continue;
                raw.Add(n.time.msec);
                if (n.type.isHold())
                {
                    raw.Add(n.end.msec);
                }
            }

            raw.Sort();
            float[] deduped = AnswerSoundScheduler.DeduplicateSortedMsec(raw.ToArray(), DedupeEpsilonMs);
            var triggers = new double[deduped.Length];
            double totalShift = AnswerSoundScheduler.ComputeTriggerShiftMs(AuxInBufferCompensationMs, visualOffsetMs, offsetMs);
            for (int i = 0; i < deduped.Length; i++)
            {
                triggers[i] = deduped[i] + totalShift;
            }

            eng.Scheduler.SetChartTriggers(triggers);
            eng.ChartIndexed = true;
            long nativeCb = (eng.Ring != null) ? eng.Ring.CallbackCount : 0L;
            int nativeBlk = (eng.Ring != null) ? eng.Ring.LastBlockSize : 0;
            MelonLogger.Msg("[PrecisionTiming] AnswerSound side " + eng.Side
                + " indexed " + triggers.Length + " clicks (shift=" + totalShift.ToString("F1")
                + "ms, offset=" + offsetMs.ToString("F1")
                + "ms, nativeCb=" + nativeCb + ", block=" + nativeBlk + ").");
        }

        static void TryInitializeAuxIn()
        {
            try
            {
                if (Singleton<SoundCtrl>.Instance == null) return;
                if (GetDefaultAcb() == null) return;

                initialized = true;
                MelonLogger.Msg("[PrecisionTiming] AnswerSound ready (pure native x64 ring callback, zero Mono audio-thread attach).");
            }
            catch (Exception e)
            {
                if (!loggedInitFailure)
                {
                    loggedInitFailure = true;
                    MelonLogger.Warning("[PrecisionTiming] AnswerSound init failed: " + e.Message);
                }
            }
        }

        static bool TryLoadCustomWav(string path)
        {
            try
            {
                if (!File.Exists(path)) return false;
                byte[] bytes = File.ReadAllBytes(path);
                float[] l, r;
                int sr;
                if (!AnswerSoundScheduler.ParseWav16(bytes, out l, out r, out sr))
                {
                    MelonLogger.Warning("[PrecisionTiming] Unsupported WAV format at " + path);
                    return false;
                }
                float[] tl, tr;
                float peak;
                if (!AnswerSoundScheduler.TrimWaveform(l, r, l.Length, 0.002f, 0.0005f, out tl, out tr, out peak))
                {
                    tl = l; tr = r;
                }
                ApplyWaveformToBothSides(tl, tr);
                MelonLogger.Msg("[PrecisionTiming] Loaded custom answer WAV (" + tl.Length + " samples @ " + sr + " Hz, peak=" + peak.ToString("F3") + "): " + path);
                return true;
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[PrecisionTiming] Custom WAV load failed: " + e.Message);
                return false;
            }
        }

        // Captures SE_GAME_ANSWER using CRIWARE's contiguous ring-buffer snapshot
        // (GetPcmData with enablePcmCaptureCallback = false and a 2.0-second buffer).
        //
        // Avoids ExecutePcmCaptureCallback(): cri_ware_unity.dll allocates only 10
        // callback slots (~83 ms) for queued callbacks, so any >83 ms Unity frame stall
        // during boot silently drops a chunk out of the middle of the 352 ms waveform.
        static void TryStartStockCapture()
        {
            try
            {
                var acb = GetDefaultAcb();
                if (acb == null) return;

                DisposeCaptureObjects();
                captureAttempts++;

                capturePlayer = new CriAtomExPlayer();
                captureAnalyzer = CreateCaptureAnalyzer(out activeCaptureBufferSamples);
                if (captureAnalyzer == null || activeCaptureBufferSamples <= 0)
                {
                    MelonLogger.Warning("[PrecisionTiming] CriAtomExOutputAnalyzer create failed; using synthetic fallback click.");
                    UseFallbackClick();
                    return;
                }

                captureBufL = new float[activeCaptureBufferSamples];
                captureBufR = new float[activeCaptureBufferSamples];

                if (!captureAnalyzer.AttachExPlayer(capturePlayer))
                {
                    MelonLogger.Warning("[PrecisionTiming] AttachExPlayer failed; using synthetic fallback click.");
                    UseFallbackClick();
                    return;
                }

                capturePlayer.SetCue(acb, (int)Cue.SE_GAME_ANSWER);
                capturePlayer.SetVolume(1f);
                capturePlayer.SetBusSendLevel("MasterOut", 0f);
                capturePlayer.SetBusSendLevel("Speaker_L", 0f);
                capturePlayer.SetBusSendLevel("Speaker_R", 0f);
                capturePlayer.SetBusSendLevel("Headphone_L", 0f);
                capturePlayer.SetBusSendLevel("Headphone_R", 0f);
                capturePlayer.SetAisacControl(4u, 1f);
                capturePlayer.SetAisacControl(5u, 0f);
                capturePlayer.SetAisacControl(2u, 0f);
                capturePlayer.SetAisacControl(3u, 0f);

                captureStartTicks = Stopwatch.GetTimestamp();
                capturePlayer.Start();
                captureStarted = true;
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[PrecisionTiming] SE_GAME_ANSWER capture start error: " + e.Message);
                UseFallbackClick();
            }
        }

        static CriAtomExOutputAnalyzer CreateCaptureAnalyzer(out int bufferSamples)
        {
            int[] sizes = new int[] { CaptureBufferSamples, FallbackCaptureBufferSamples };
            for (int i = 0; i < sizes.Length; i++)
            {
                try
                {
                    var cfg = new CriAtomExOutputAnalyzer.Config();
                    cfg.enablePcmCapture = true;
                    cfg.enablePcmCaptureCallback = false;
                    cfg.numSpectrumAnalyzerBands = 8;
                    cfg.numCapturedPcmSamples = sizes[i];
                    var analyzer = new CriAtomExOutputAnalyzer(cfg);
                    bufferSamples = sizes[i];
                    return analyzer;
                }
                catch { }
            }

            bufferSamples = 0;
            return null;
        }

        static void FinishStockCapture()
        {
            captureStarted = false;
            try
            {
                if (captureAnalyzer != null)
                {
                    captureAnalyzer.GetPcmData(ref captureBufL, 0);
                    captureAnalyzer.GetPcmData(ref captureBufR, 1);
                }
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[PrecisionTiming] GetPcmData failed: " + e.Message);
            }

            int capturedLen = captureBufL != null ? captureBufL.Length : 0;
            float[] tl, tr;
            float peak;
            bool ok = AnswerSoundScheduler.TrimWaveform(
                captureBufL, captureBufR, capturedLen,
                0.001f, 0.0002f, out tl, out tr, out peak);
            DisposeCaptureObjects();

            if (ok && peak > 0.05f && tl.Length >= MinValidAnswerSamples)
            {
                // Verify resonant body (20..70 ms = samples 960..3360) was not hollowed out.
                float bodyRms = AnswerSoundScheduler.ComputeWindowRms(tl, tr, 960, 3360);
                if (bodyRms >= 0.08f || captureAttempts >= MaxCaptureAttempts)
                {
                    ApplyWaveformToBothSides(tl, tr);
                    MelonLogger.Msg("[PrecisionTiming] Captured intact native SE_GAME_ANSWER (" + tl.Length
                        + " samples / " + (tl.Length / 48.0).ToString("F1")
                        + " ms, peak=" + peak.ToString("F3")
                        + ", bodyRms=" + bodyRms.ToString("F3")
                        + ", attempt=" + captureAttempts + ").");
                    return;
                }
                MelonLogger.Warning("[PrecisionTiming] Captured SE_GAME_ANSWER bodyRms too low (" + bodyRms.ToString("F3") + "); retrying.");
                return;
            }

            if (captureAttempts < MaxCaptureAttempts)
            {
                int len = (ok && tl != null) ? tl.Length : 0;
                MelonLogger.Msg("[PrecisionTiming] Capture incomplete (trimmedSamples=" + len + ", peak=" + peak.ToString("F4") + "); retrying (attempt " + captureAttempts + "/" + MaxCaptureAttempts + ").");
                return;
            }

            MelonLogger.Warning("[PrecisionTiming] Native capture failed after " + captureAttempts + " attempts; using synthetic fallback click.");
            UseFallbackClick();
        }

        static void UseFallbackClick()
        {
            DisposeCaptureObjects();
            float[] l, r;
            AnswerSoundScheduler.BuildFallbackClick(out l, out r);
            ApplyWaveformToBothSides(l, r);
        }

        static void ApplyWaveformToBothSides(float[] l, float[] r)
        {
            for (int i = 0; i < sides.Length; i++)
            {
                sides[i].Scheduler.SetWaveform(l, r);
            }
            waveformReady = true;
        }

        static void DisposeCaptureObjects()
        {
            try { if (captureAnalyzer != null) captureAnalyzer.Dispose(); } catch { }
            try { if (capturePlayer != null) capturePlayer.Dispose(); } catch { }
            captureAnalyzer = null;
            capturePlayer = null;
            captureBufL = null;
            captureBufR = null;
        }

        static void SetVoiceAndSends(SideEngine eng, float voiceVolume, float speakerSend, float headphoneSend)
        {
            if (eng.AuxIn == null) return;
            if (voiceVolume < 0f) voiceVolume = 0f;
            if (speakerSend < 0f) speakerSend = 0f;
            if (headphoneSend < 0f) headphoneSend = 0f;
            if (Math.Abs(voiceVolume - eng.LastVoiceVolume) > 0.001f)
            {
                eng.LastVoiceVolume = voiceVolume;
                eng.AuxIn.SetVolume(voiceVolume);
            }
            if (Math.Abs(speakerSend - eng.LastSpeakerSend) > 0.001f)
            {
                eng.LastSpeakerSend = speakerSend;
                eng.AuxIn.SetBusSendLevel(eng.Side == 0 ? "Speaker_L" : "Speaker_R", speakerSend);
            }
            if (Math.Abs(headphoneSend - eng.LastHeadphoneSend) > 0.001f)
            {
                eng.LastHeadphoneSend = headphoneSend;
                eng.AuxIn.SetBusSendLevel(eng.Side == 0 ? "Headphone_L" : "Headphone_R", headphoneSend);
            }
        }

        static CriAtomExAcb GetDefaultAcb()
        {
            try
            {
                var ctrl = Singleton<SoundCtrl>.Instance;
                if (ctrl == null) return null;
                if (soundCtrlAcbsField == null)
                    soundCtrlAcbsField = AccessTools.Field(typeof(SoundCtrl), "_acbs");
                if (soundCtrlAcbsField == null) return null;
                var dict = soundCtrlAcbsField.GetValue(ctrl) as System.Collections.IDictionary;
                if (dict == null || !dict.Contains((int)SoundManager.AcbID.Default)) return null;
                object acbObj = dict[(int)SoundManager.AcbID.Default];
                if (acbObj == null) return null;
                if (acbObjAcbField == null)
                    acbObjAcbField = AccessTools.Field(acbObj.GetType(), "Acb");
                return acbObjAcbField != null ? acbObjAcbField.GetValue(acbObj) as CriAtomExAcb : null;
            }
            catch { return null; }
        }

        static float GetHeadphoneVolume(int side)
        {
            try
            {
                var ctrl = Singleton<SoundCtrl>.Instance;
                if (ctrl == null) return 0f;
                if (soundCtrlHpVolField == null)
                    soundCtrlHpVolField = AccessTools.Field(typeof(SoundCtrl), "_headPhoneVolume");
                if (soundCtrlHpVolField == null) return 0f;
                var arr = soundCtrlHpVolField.GetValue(ctrl) as float[];
                if (arr != null && side >= 0 && side < arr.Length) return arr[side];
            }
            catch { }
            return 0f;
        }

        static float GetAnswerSoundVolume(GameScoreList score)
        {
            try
            {
                if (score == null || score.UserOption == null) return 0f;
                var opt = score.UserOption.AnsVolume;
                if (opt == OptionVolumeAnswerSoundID.Mute) return 0f;
                return opt.GetValue();
            }
            catch { return 0f; }
        }

        static bool IsStopwatchRunning()
        {
            try
            {
                if (notesMgrStopwatchField == null)
                    notesMgrStopwatchField = AccessTools.Field(typeof(NotesManager), "_stopwatch");
                if (notesMgrStopwatchField != null)
                {
                    var sw = notesMgrStopwatchField.GetValue(null) as Stopwatch;
                    return sw != null && sw.IsRunning;
                }
            }
            catch { }
            return NotesManager.GetAddMSec() > 0f;
        }

        public static void Shutdown()
        {
            DisposeCaptureObjects();
            for (int i = 0; i < sides.Length; i++)
            {
                StopAuxIn(sides[i]);
            }
            initialized = false;
            waveformReady = false;
        }
    }
}
