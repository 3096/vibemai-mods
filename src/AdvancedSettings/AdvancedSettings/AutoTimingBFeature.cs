using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using AdvancedSettings.Core;
using DB;
using HarmonyLib;
using MAI2.Util;
using Manager;
using Manager.UserDatas;
using MelonLoader;
using Monitor;
using Process.SubSequence;

namespace AdvancedSettings
{
    internal sealed class AutoTimingBFeature
    {
        const int JudgeTimingOptionIndex = (int)OptionCateGameID.JudgeTiming; // 4
        const int StockJudgeTimingCount = (int)OptionJudgetimingID.End;       // 41 (0..40)
        const int AutoOptionValueIndex = StockJudgeTimingCount;               // 41
        const string AutoSpriteFile = "UI_OPT_B_07_02";
        const int ModTabCardSort = 56;

        sealed class BoxedPlayer
        {
            public int PlayerIndex;
            public BoxedPlayer(int playerIndex) { PlayerIndex = playerIndex; }
        }

        sealed class SlotState
        {
            public bool Tracked;
            public bool IsEntry;
            public bool IsGuest;
            public ulong UserId;
            public bool AutoEnabled;
            public bool GuestHasLastTiming;
            public float GuestLastTimingFrame;
            public readonly Dictionary<string, float> GuestChartTimings = new Dictionary<string, float>(StringComparer.Ordinal);
        }

        struct CapturedHit
        {
            public NoteRecordKind Kind;
            public JudgeTypeId JudgeType;
            public float RawDiffMs;
            public bool HeadWasPressed;
            public float HoldTimeMs;
            public float HoldReleaseTimeMs;
            public bool BodyOn;
            public bool IsTouchHold;
            public float SlideLastWaitTimeMs;
        }

        struct ScoredNoteEntry
        {
            public int NoteIndex;
            public ScoreTypeId ScoreType;
            public JudgeTimingId InitialTiming;
        }

        sealed class TrackCapture
        {
            public bool Active;
            public bool Finalized;
            public bool SawAutoPlay;
            public int MusicId;
            public int Difficulty;
            public float ActiveLiveFrame;
            public readonly Dictionary<int, CapturedHit> HitsByNoteIndex = new Dictionary<int, CapturedHit>(512);
            public readonly List<ScoredNoteEntry> ScoredOrder = new List<ScoredNoteEntry>(512);

            public void Reset()
            {
                Active = false;
                Finalized = false;
                SawAutoPlay = false;
                MusicId = 0;
                Difficulty = 0;
                ActiveLiveFrame = 0.0f;
                HitsByNoteIndex.Clear();
                ScoredOrder.Clear();
            }
        }

        struct CaptureScope
        {
            public bool Pushed;
            public bool PrevActive;
            public int PrevSide;
            public int PrevNoteIndex;
            public NoteRecordKind PrevKind;
            public bool PrevSawJudgeCall;
            public float PrevRawDiffMs;
            public JudgeTypeId PrevJudgeType;
            public float PrevSlideLastWait;
        }

        static AutoTimingBFeature _instance;

        readonly MelonLogger.Instance _log;
        readonly AutoTimingBStore _store = new AutoTimingBStore();
        readonly SlotState[] _slots = new SlotState[2] { new SlotState(), new SlotState() };
        readonly TrackCapture[] _tracks = new TrackCapture[2] { new TrackCapture(), new TrackCapture() };
        readonly ConditionalWeakTable<UserOption, BoxedPlayer> _optionOwners = new ConditionalWeakTable<UserOption, BoxedPlayer>();

        MelonPreferences_Entry<bool> _enable;
        MelonPreferences_Entry<bool> _defaultAuto1P;
        MelonPreferences_Entry<bool> _defaultAuto2P;
        MelonPreferences_Entry<float> _minFrame;
        MelonPreferences_Entry<float> _maxFrame;
        MelonPreferences_Entry<float> _stepFrame;

        string _storePath;
        bool _aquaMaiRegistered;

        // Cached reflection accessors
        static AccessTools.FieldRef<OptionSelectSequence, UserOption> _optionSeqUserOptionRef;
        static AccessTools.FieldRef<SequenceBase, int> _sequencePlayerIndexRef;
        static AccessTools.FieldRef<NoteBase, int> _noteIndexRef;
        static AccessTools.FieldRef<NoteBase, float> _noteAppearMsecRef;
        static AccessTools.FieldRef<NoteBase, float> _noteTailMsecRef;
        static AccessTools.FieldRef<HoldNote, double> _holdReleaseTimeRef;
        static AccessTools.FieldRef<HoldNote, bool> _holdBodyOnRef;
        static AccessTools.FieldRef<BreakHoldNote, double> _breakHoldReleaseTimeRef;
        static AccessTools.FieldRef<BreakHoldNote, bool> _breakHoldBodyOnRef;
        static AccessTools.FieldRef<TouchHoldC, double> _touchHoldReleaseTimeRef;
        static AccessTools.FieldRef<TouchHoldC, bool> _touchHoldBodyOnRef;
        static AccessTools.FieldRef<SlideRoot, int> _slideNoteIndexRef;
        static AccessTools.FieldRef<GameScoreList, int> _scoreMonitorIndexRef;
        static AccessTools.FieldRef<GameScoreList, JudgeResultSt[]> _scoreJudgeResultsRef;
        static MethodInfo _scoreSetCombo;
        static MethodInfo _scoreSetMaxCombo;
        static MethodInfo _scoreSetFast;
        static MethodInfo _scoreSetLate;

        // Thread-static capture state for NoteJudge calls inside Judge() / JudgeHoldHead()
        [ThreadStatic] static bool _capActive;
        [ThreadStatic] static int _capSide;
        [ThreadStatic] static int _capNoteIndex;
        [ThreadStatic] static NoteRecordKind _capKind;
        [ThreadStatic] static bool _capSawJudgeCall;
        [ThreadStatic] static float _capRawDiffMs;
        [ThreadStatic] static JudgeTypeId _capJudgeType;
        [ThreadStatic] static float _capSlideLastWait;

        public AutoTimingBFeature(MelonLogger.Instance log)
        {
            _log = log;
        }

        public void Initialize(MelonPreferences_Category prefs, string dataDir, HarmonyLib.Harmony harmony)
        {
            _instance = this;

            _enable = prefs.CreateEntry(
                "EnableAutoTimingB",
                true,
                "Enable Judgement Timing B - Auto",
                "Adds an AUTO option to Judgement Timing B that optimizes Timing B per chart for maximum 101% score.");
            _defaultAuto1P = prefs.CreateEntry(
                "DefaultAutoTimingB1P",
                false,
                "Default 1P Auto Timing B",
                "Default Auto Timing B state for 1P guests or first-time players.");
            _defaultAuto2P = prefs.CreateEntry(
                "DefaultAutoTimingB2P",
                false,
                "Default 2P Auto Timing B",
                "Default Auto Timing B state for 2P guests or first-time players.");
            _minFrame = prefs.CreateEntry(
                "AutoTimingBMinFrame",
                -2.0f,
                "Auto Timing B Min Frame",
                "Lower bound of candidate Timing B search range in 60 FPS frames (stock min: -2.0).");
            _maxFrame = prefs.CreateEntry(
                "AutoTimingBMaxFrame",
                2.0f,
                "Auto Timing B Max Frame",
                "Upper bound of candidate Timing B search range in 60 FPS frames (stock max: +2.0).");
            _stepFrame = prefs.CreateEntry(
                "AutoTimingBStepFrame",
                0.1f,
                "Auto Timing B Step Frame",
                "Step size of candidate Timing B search in 60 FPS frames (stock step: 0.1).");

            _storePath = Path.Combine(dataDir, "auto_timing_b.txt");
            LoadStoreSafe();

            InitAccessors();
            int patched = InstallPatches(harmony);

            _log.Msg(
                "[AutoTimingB] Ready (users=" + _store.UserCount
                + ", range=[" + AutoTimingBOptimizer.FormatTimingFrame(_minFrame.Value)
                + ", " + AutoTimingBOptimizer.FormatTimingFrame(_maxFrame.Value)
                + "] step " + _stepFrame.Value.ToString("0.###", CultureInfo.InvariantCulture)
                + ", hooks=" + patched + ").");
        }

        public bool TryRegisterAquaMaiCard()
        {
            if (_aquaMaiRegistered) return true;
            var item = new AutoTimingBSettingItem(this);
            if (AquaMaiSettingsBridge.TryRegister(item, msg => _log.Warning(msg)))
            {
                _aquaMaiRegistered = true;
                _log.Msg("[AutoTimingB] Registered 'Judge Timing B Auto' quick-toggle card in AquaMai MOD tab.");
                return true;
            }
            return false;
        }

        public void OnDeinitialize()
        {
            _capActive = false;
            _tracks[0].Reset();
            _tracks[1].Reset();
            if (_instance == this) _instance = null;
        }

        void LoadStoreSafe()
        {
            try
            {
                _store.LoadFile(_storePath);
            }
            catch (Exception ex)
            {
                _log.Warning("[AutoTimingB] Failed to load store: " + ex.Message);
            }
        }

        void SaveStoreSafe()
        {
            try
            {
                _store.SaveFile(_storePath);
            }
            catch (Exception ex)
            {
                _log.Warning("[AutoTimingB] Failed to save store: " + ex.Message);
            }
        }

        bool IsFeatureEnabled()
        {
            return _enable != null && _enable.Value;
        }

        void SyncSlot(int player)
        {
            if (player < 0 || player > 1) return;

            bool isEntry;
            bool isGuest;
            ulong userId;
            if (!AdvancedSettingsMod.TryGetPlayerIdentity(player, out isEntry, out isGuest, out userId))
            {
                return;
            }

            SlotState slot = _slots[player];
            bool changed = !slot.Tracked
                || slot.IsEntry != isEntry
                || slot.IsGuest != isGuest
                || slot.UserId != userId;
            if (!changed) return;

            bool defaultAuto = player == 0
                ? (_defaultAuto1P != null && _defaultAuto1P.Value)
                : (_defaultAuto2P != null && _defaultAuto2P.Value);

            slot.Tracked = true;
            slot.IsEntry = isEntry;
            slot.IsGuest = isGuest;
            slot.UserId = userId;
            slot.GuestHasLastTiming = false;
            slot.GuestLastTimingFrame = 0.0f;
            slot.GuestChartTimings.Clear();

            if (isEntry && !isGuest && userId != 0UL)
            {
                slot.AutoEnabled = _store.GetAutoEnabled(userId, defaultAuto);
            }
            else
            {
                slot.AutoEnabled = defaultAuto;
            }
        }

        bool IsAutoEnabled(int player)
        {
            if (!IsFeatureEnabled() || player < 0 || player > 1) return false;
            SyncSlot(player);
            return _slots[player].AutoEnabled;
        }

        void SetAutoEnabled(int player, bool enabled)
        {
            if (player < 0 || player > 1) return;
            SyncSlot(player);
            SlotState slot = _slots[player];
            slot.AutoEnabled = enabled;

            if (slot.IsEntry && !slot.IsGuest && slot.UserId != 0UL)
            {
                _store.SetAutoEnabled(slot.UserId, enabled);
                SaveStoreSafe();
            }
        }

        float ResolveTimingForChart(int player, int musicId, int difficulty, out bool isChartSpecific)
        {
            isChartSpecific = false;
            if (player < 0 || player > 1) return 0.0f;
            SyncSlot(player);
            SlotState slot = _slots[player];

            if (slot.IsEntry && !slot.IsGuest && slot.UserId != 0UL)
            {
                return _store.ResolveTimingForChart(slot.UserId, musicId, difficulty, out isChartSpecific);
            }

            if (musicId > 0)
            {
                float saved;
                if (slot.GuestChartTimings.TryGetValue(AutoTimingBStore.MakeChartKey(musicId, difficulty), out saved))
                {
                    isChartSpecific = true;
                    return saved;
                }
            }
            return slot.GuestLastTimingFrame;
        }

        float ResolveTimingForSelectedChart(int player, out bool isChartSpecific)
        {
            int musicId = 0;
            int difficulty = 0;
            try
            {
                if (player >= 0 && player < GameManager.SelectMusicID.Length)
                {
                    musicId = GameManager.SelectMusicID[player];
                }
                if (player >= 0 && player < GameManager.SelectDifficultyID.Length)
                {
                    difficulty = GameManager.SelectDifficultyID[player];
                }
            }
            catch
            {
            }
            return ResolveTimingForChart(player, musicId, difficulty, out isChartSpecific);
        }

        bool TryGetLastSavedTiming(int player, out float frame)
        {
            frame = 0.0f;
            if (player < 0 || player > 1) return false;
            SyncSlot(player);
            SlotState slot = _slots[player];

            if (slot.IsEntry && !slot.IsGuest && slot.UserId != 0UL)
            {
                return _store.TryGetLastTiming(slot.UserId, out frame);
            }
            if (slot.GuestHasLastTiming)
            {
                frame = slot.GuestLastTimingFrame;
                return true;
            }
            return false;
        }

        void SaveTimingResult(int player, int musicId, int difficulty, float optimalFrame)
        {
            if (player < 0 || player > 1) return;
            SyncSlot(player);
            SlotState slot = _slots[player];

            if (slot.IsEntry && !slot.IsGuest && slot.UserId != 0UL)
            {
                _store.RecordChartResult(slot.UserId, musicId, difficulty, optimalFrame);
                SaveStoreSafe();
            }
            else
            {
                slot.GuestHasLastTiming = true;
                slot.GuestLastTimingFrame = optimalFrame;
                if (musicId > 0)
                {
                    slot.GuestChartTimings[AutoTimingBStore.MakeChartKey(musicId, difficulty)] = optimalFrame;
                }
            }
        }

        void TagOptionOwner(UserOption opt, int playerIndex)
        {
            if (opt == null || playerIndex < 0 || playerIndex > 1) return;
            BoxedPlayer existing;
            if (_optionOwners.TryGetValue(opt, out existing))
            {
                existing.PlayerIndex = playerIndex;
            }
            else
            {
                _optionOwners.Add(opt, new BoxedPlayer(playerIndex));
            }
        }

        int ResolvePlayerIndex(UserOption opt)
        {
            if (opt == null) return -1;

            BoxedPlayer tagged;
            if (_optionOwners.TryGetValue(opt, out tagged))
            {
                return tagged.PlayerIndex;
            }

            try
            {
                UserDataManager udm = Singleton<UserDataManager>.Instance;
                if (udm != null)
                {
                    for (int p = 0; p < 2; p++)
                    {
                        UserData ud = udm.GetUserData(p);
                        if (ud != null && ReferenceEquals(ud.Option, opt))
                        {
                            TagOptionOwner(opt, p);
                            return p;
                        }
                    }
                }
            }
            catch
            {
            }

            try
            {
                GamePlayManager gpm = Singleton<GamePlayManager>.Instance;
                if (gpm != null && !gpm.IsEmpty())
                {
                    for (int p = 0; p < 2; p++)
                    {
                        GameScoreList gs = gpm.GetGameScore(p);
                        if (gs != null && ReferenceEquals(gs.UserOption, opt))
                        {
                            TagOptionOwner(opt, p);
                            return p;
                        }
                    }
                }
            }
            catch
            {
            }

            return -1;
        }

        float GetActiveLiveFrame(int player)
        {
            if (player < 0 || player > 1) return 0.0f;
            if (_tracks[player].Active)
            {
                return _tracks[player].ActiveLiveFrame;
            }
            bool _;
            return ResolveTimingForSelectedChart(player, out _);
        }

        void OnSongStart()
        {
            _capActive = false;
            for (int p = 0; p < 2; p++)
            {
                TrackCapture tr = _tracks[p];
                tr.Reset();
                SyncSlot(p);

                if (!IsFeatureEnabled() || !_slots[p].IsEntry || !_slots[p].AutoEnabled)
                {
                    continue;
                }

                int musicId = 0;
                int difficulty = 0;
                try
                {
                    GameScoreList gs = Singleton<GamePlayManager>.Instance != null
                        ? Singleton<GamePlayManager>.Instance.GetGameScore(p)
                        : null;
                    if (gs != null && gs.IsEnable)
                    {
                        musicId = gs.SessionInfo.musicId;
                        difficulty = gs.SessionInfo.difficulty;
                        if (gs.UserOption != null)
                        {
                            TagOptionOwner(gs.UserOption, p);
                        }
                    }
                    else
                    {
                        musicId = GameManager.SelectMusicID[p];
                        difficulty = GameManager.SelectDifficultyID[p];
                    }
                }
                catch
                {
                }

                bool isChartSpecific;
                float startFrame = ResolveTimingForChart(p, musicId, difficulty, out isChartSpecific);

                tr.Active = true;
                tr.MusicId = musicId;
                tr.Difficulty = difficulty;
                tr.ActiveLiveFrame = startFrame;
                tr.SawAutoPlay = GameManager.IsAutoPlay();

                _log.Msg(
                    "[AutoTimingB] [" + (p + 1) + "P] Song start " + musicId + ":" + difficulty
                    + " using Timing B = " + AutoTimingBOptimizer.FormatTimingFrame(startFrame)
                    + (isChartSpecific ? " (chart saved)" : " (last played fallback)") + ".");
            }
        }

        void OnSongRelease()
        {
            _capActive = false;
        }

        void FinalizeAllSides()
        {
            if (!IsFeatureEnabled()) return;

            GamePlayManager gpm = Singleton<GamePlayManager>.Instance;
            if (gpm == null || gpm.IsEmpty()) return;
            if (gpm.IsQuickRetry()) return;

            bool anyUpdated = false;
            bool isUtageCoopDouble = false;

            for (int p = 0; p < 2; p++)
            {
                TrackCapture tr = _tracks[p];
                if (!tr.Active || tr.Finalized) continue;
                tr.Finalized = true;

                GameScoreList gs = gpm.GetGameScore(p);
                if (gs == null || !gs.IsEnable || !gs.IsHuman()) continue;
                if (gs.IsTrackSkip || tr.SawAutoPlay || GameManager.IsAutoPlay()) continue;

                if (gs.SessionInfo.isUtageCoop && Singleton<UserDataManager>.Instance.IsDoubleUser())
                {
                    isUtageCoopDouble = true;
                }

                if (OptimizeAndApplySide(p, tr, gs))
                {
                    anyUpdated = true;
                }
            }

            if (!anyUpdated) return;

            // If 2P Utage Coop, re-run combined 202% calculation after both sides' _judgeResultList updated.
            if (isUtageCoopDouble)
            {
                GameScoreList gs0 = gpm.GetGameScore(0);
                GameScoreList gs1 = gpm.GetGameScore(1);
                if (gs0 != null && gs1 != null && gs0.IsEnable && gs1.IsEnable)
                {
                    SafeCalcUpdateUtage(gs0, gs1);
                    SafeCalcUpdateUtage(gs1, gs0);
                }
            }

            // Recompute VsRank between 1P and 2P if both human non-trial players played the same music.
            RecomputeHumanVsRanks(gpm);
        }

        bool OptimizeAndApplySide(int player, TrackCapture tr, GameScoreList gs)
        {
            if (tr.ScoredOrder.Count == 0) return false;
            if (_scoreJudgeResultsRef == null) return false;

            JudgeResultSt[] judgeResults = _scoreJudgeResultsRef(gs);
            if (judgeResults == null) return false;

            // Build the pure RecordedNoteJudge[] array in exact chronological SetResult order.
            var records = new RecordedNoteJudge[tr.ScoredOrder.Count];
            for (int i = 0; i < tr.ScoredOrder.Count; i++)
            {
                ScoredNoteEntry entry = tr.ScoredOrder[i];
                RecordedNoteJudge rec = default(RecordedNoteJudge);
                rec.NoteIndex = entry.NoteIndex;
                rec.ScoreType = entry.ScoreType;
                rec.InitialTiming = entry.InitialTiming;

                CapturedHit hit;
                if (tr.HitsByNoteIndex.TryGetValue(entry.NoteIndex, out hit))
                {
                    rec.Kind = hit.Kind;
                    rec.JudgeType = hit.JudgeType;
                    rec.RawDiffMs = hit.RawDiffMs;
                    rec.HeadWasPressed = hit.HeadWasPressed;
                    rec.HoldTimeMs = hit.HoldTimeMs;
                    rec.HoldReleaseTimeMs = hit.HoldReleaseTimeMs;
                    rec.BodyOn = hit.BodyOn;
                    rec.IsTouchHold = hit.IsTouchHold;
                    rec.SlideLastWaitTimeMs = hit.SlideLastWaitTimeMs;
                }
                else
                {
                    rec.Kind = NoteRecordKind.Fixed;
                }
                records[i] = rec;
            }

            FastLateRule fastLateRule = MapFastLateRule(gs.UserOption != null ? gs.UserOption.DispJudge : OptionDispjudgeID.Type1A);
            uint allPerfectScore = gs.ScoreTotal._allPerfectScore;
            uint breakBonusScore = gs.ScoreTotal._breakBonusScore;

            float minF = _minFrame != null ? _minFrame.Value : -2.0f;
            float maxF = _maxFrame != null ? _maxFrame.Value : 2.0f;
            float stepF = _stepFrame != null ? _stepFrame.Value : 0.1f;

            AutoTimingBResult opt = AutoTimingBOptimizer.FindOptimal(
                records,
                allPerfectScore,
                breakBonusScore,
                minF,
                maxF,
                stepF,
                tr.ActiveLiveFrame,
                fastLateRule);

            if (opt.OptimizableNoteCount <= 0)
            {
                _log.Msg("[AutoTimingB] [" + (player + 1) + "P] No pressed notes recorded; skipping optimization.");
                return false;
            }

            // Apply re-judged timings directly into GameScoreList._judgeResultList.
            for (int i = 0; i < records.Length; i++)
            {
                int noteIdx = records[i].NoteIndex;
                if (noteIdx < 0 || noteIdx >= judgeResults.Length) continue;
                if (records[i].ScoreType == ScoreTypeId.End) continue;

                NoteScore.EScoreType st = (NoteScore.EScoreType)records[i].ScoreType;
                NoteJudge.ETiming newTiming = (NoteJudge.ETiming)opt.RejudgedTimings[i];
                judgeResults[noteIdx].UpdateScore(player, st, newTiming);
            }

            // Update Combo, MaxCombo, Fast, Late to match the re-judged chronological play.
            SetScoreUint(_scoreSetCombo, gs, opt.Best.Combo);
            SetScoreUint(_scoreSetMaxCombo, gs, opt.Best.MaxCombo);
            SetScoreUint(_scoreSetFast, gs, opt.Best.Fast);
            SetScoreUint(_scoreSetLate, gs, opt.Best.Late);

            // Recompute Achivement, DxScore, per-type counts, ComboType, IsClear cleanly.
            SafeCalcUpdate(gs);

            // Persist chart-specific timing AND last-played timing across sessions.
            SaveTimingResult(player, tr.MusicId, tr.Difficulty, opt.BestFrame);

            decimal oldPct = GameManager.ConvAchiveIntToDecimal(opt.Baseline.AchievementInt);
            decimal newPct = GameManager.ConvAchiveIntToDecimal(opt.Best.AchievementInt);
            decimal deltaPct = newPct - oldPct;

            _log.Msg(
                "[AutoTimingB] [" + (player + 1) + "P] Chart " + tr.MusicId + ":" + tr.Difficulty
                + " | Timing B: " + AutoTimingBOptimizer.FormatTimingFrame(tr.ActiveLiveFrame)
                + " -> " + AutoTimingBOptimizer.FormatTimingFrame(opt.BestFrame)
                + " | Score: " + oldPct.ToString("0.0000", CultureInfo.InvariantCulture) + "%"
                + " -> " + newPct.ToString("0.0000", CultureInfo.InvariantCulture) + "%"
                + " (" + (deltaPct >= 0m ? "+" : "") + deltaPct.ToString("0.0000", CultureInfo.InvariantCulture) + "%)"
                + " | DX: " + opt.Baseline.DxScore + " -> " + opt.Best.DxScore
                + " | MaxCombo: " + opt.Best.MaxCombo
                + " | F/L: " + opt.Best.Fast + "/" + opt.Best.Late);

            return true;
        }

        static void SafeCalcUpdate(GameScoreList gs)
        {
            bool savedCourse = gs.IsCourse;
            bool savedChallenge = gs.IsChallenge;
            bool savedLifeSkip = gs.IsLifeTrackSkip;
            gs.IsCourse = false;
            gs.IsChallenge = false;
            gs.IsLifeTrackSkip = false;
            try
            {
                gs.CalcUpdate();
            }
            finally
            {
                gs.IsCourse = savedCourse;
                gs.IsChallenge = savedChallenge;
                gs.IsLifeTrackSkip = savedLifeSkip;
            }
        }

        static void SafeCalcUpdateUtage(GameScoreList gs, GameScoreList other)
        {
            bool savedCourse = gs.IsCourse;
            bool savedChallenge = gs.IsChallenge;
            bool savedLifeSkip = gs.IsLifeTrackSkip;
            gs.IsCourse = false;
            gs.IsChallenge = false;
            gs.IsLifeTrackSkip = false;
            try
            {
                gs.CalcUpdateUtageSpecial(other);
            }
            finally
            {
                gs.IsCourse = savedCourse;
                gs.IsChallenge = savedChallenge;
                gs.IsLifeTrackSkip = savedLifeSkip;
            }
        }

        static void RecomputeHumanVsRanks(GamePlayManager gpm)
        {
            try
            {
                UserDataManager udm = Singleton<UserDataManager>.Instance;
                if (udm == null) return;
                for (int l = 0; l < 2; l++)
                {
                    UserData udl = udm.GetUserData(l);
                    if (udl == null || !udl.IsEntry || !udl.IsHuman() || udl.IsTrial()) continue;
                    GameScoreList gsl = gpm.GetGameScore(l);
                    if (gsl == null || !gsl.IsEnable) continue;

                    uint rank = 1u;
                    int achL = GameManager.ConvAchiveDecimalToInt(gsl.GetAchivement());
                    for (int m = 0; m < 4; m++)
                    {
                        if (l == m) continue;
                        UserData udmOther = udm.GetUserData(m);
                        if (udmOther == null || !udmOther.IsEntry || !udmOther.IsHuman() || udmOther.IsTrial()) continue;
                        GameScoreList gsm = gpm.GetGameScore(m);
                        if (gsm == null || !gsm.IsEnable) continue;
                        if (gsl.SessionInfo.musicId == gsm.SessionInfo.musicId
                            && GameManager.ConvAchiveDecimalToInt(gsm.GetAchivement()) > achL)
                        {
                            rank++;
                        }
                    }
                    gsl.VsRank = rank;
                }
            }
            catch
            {
            }
        }

        static void SetScoreUint(MethodInfo setter, GameScoreList gs, uint value)
        {
            if (setter == null || gs == null) return;
            setter.Invoke(gs, new object[] { value });
        }

        static FastLateRule MapFastLateRule(OptionDispjudgeID dispJudge)
        {
            switch (dispJudge)
            {
                case OptionDispjudgeID.Type3B:
                case OptionDispjudgeID.Type3C:
                case OptionDispjudgeID.Type3D:
                    return FastLateRule.AllNonCritical;

                case OptionDispjudgeID.Type1E:
                case OptionDispjudgeID.Type2E:
                case OptionDispjudgeID.Type2F:
                    return FastLateRule.GreatGoodAndBreakPerfect;

                case OptionDispjudgeID.Type4E:
                    return FastLateRule.BreakOnlyNonCritical;

                default:
                    return FastLateRule.GreatAndGood;
            }
        }

        void InitAccessors()
        {
            try
            {
                _optionSeqUserOptionRef = AccessTools.FieldRefAccess<OptionSelectSequence, UserOption>("_userOption");
                _sequencePlayerIndexRef = AccessTools.FieldRefAccess<SequenceBase, int>("PlayerIndex");
                _noteIndexRef = AccessTools.FieldRefAccess<NoteBase, int>("NoteIndex");
                _noteAppearMsecRef = AccessTools.FieldRefAccess<NoteBase, float>("AppearMsec");
                _noteTailMsecRef = AccessTools.FieldRefAccess<NoteBase, float>("TailMsec");
                _holdReleaseTimeRef = AccessTools.FieldRefAccess<HoldNote, double>("HoldReleaseTime");
                _holdBodyOnRef = AccessTools.FieldRefAccess<HoldNote, bool>("BodyOn");
                _breakHoldReleaseTimeRef = AccessTools.FieldRefAccess<BreakHoldNote, double>("HoldReleaseTime");
                _breakHoldBodyOnRef = AccessTools.FieldRefAccess<BreakHoldNote, bool>("BodyOn");
                _touchHoldReleaseTimeRef = AccessTools.FieldRefAccess<TouchHoldC, double>("HoldReleaseTime");
                _touchHoldBodyOnRef = AccessTools.FieldRefAccess<TouchHoldC, bool>("BodyOn");
                _slideNoteIndexRef = AccessTools.FieldRefAccess<SlideRoot, int>("NoteIndex");
                _scoreMonitorIndexRef = AccessTools.FieldRefAccess<GameScoreList, int>("_monitorIndex");
                _scoreJudgeResultsRef = AccessTools.FieldRefAccess<GameScoreList, JudgeResultSt[]>("_judgeResultList");
                _scoreSetCombo = AccessTools.PropertySetter(typeof(GameScoreList), "Combo");
                _scoreSetMaxCombo = AccessTools.PropertySetter(typeof(GameScoreList), "MaxCombo");
                _scoreSetFast = AccessTools.PropertySetter(typeof(GameScoreList), "Fast");
                _scoreSetLate = AccessTools.PropertySetter(typeof(GameScoreList), "Late");
            }
            catch (Exception ex)
            {
                _log.Warning("[AutoTimingB] Failed to bind one or more field accessors: " + ex.Message);
            }
        }

        int InstallPatches(HarmonyLib.Harmony harmony)
        {
            int patched = 0;

            // UserOption ownership tracking
            ConstructorInfo copyCtor = AccessTools.Constructor(typeof(UserOption), new[] { typeof(UserOption) });
            if (copyCtor != null)
            {
                harmony.Patch(copyCtor, postfix: new HarmonyMethod(typeof(AutoTimingBFeature), nameof(UserOptionCopyCtorPostfix)));
                patched++;
            }
            patched += PatchPostfix(harmony, typeof(OptionSelectSequence), "OnStartSequence", System.Type.EmptyTypes, nameof(OptionSelectOnStartPostfix));

            // Native Judgement Timing B option card + live GetJudgeTimingFrame
            patched += PatchPostfix(harmony, typeof(UserOption), "GetOptionMax", new[] { typeof(OptionCategoryID), typeof(int) }, nameof(UserOptionGetOptionMaxPostfix));
            patched += PatchPostfix(harmony, typeof(UserOption), "GetOptionValueIndex", new[] { typeof(OptionCategoryID), typeof(int) }, nameof(UserOptionGetOptionValueIndexPostfix));
            patched += PatchPostfix(harmony, typeof(UserOption), "GetOptionValue", new[] { typeof(OptionCategoryID), typeof(int) }, nameof(UserOptionGetOptionValuePostfix));
            patched += PatchPostfix(harmony, typeof(UserOption), "GetValueDetails", new[] { typeof(OptionCategoryID), typeof(int) }, nameof(UserOptionGetValueDetailsPostfix));
            patched += PatchPostfix(harmony, typeof(UserOption), "GetFilePath", new[] { typeof(OptionCategoryID), typeof(int) }, nameof(UserOptionGetFilePathPostfix));
            patched += PatchPrefix(harmony, typeof(UserOption), "AddOption", new[] { typeof(OptionCategoryID), typeof(int) }, nameof(UserOptionAddOptionPrefix), Priority.Normal);
            patched += PatchPrefix(harmony, typeof(UserOption), "SubOption", new[] { typeof(OptionCategoryID), typeof(int) }, nameof(UserOptionSubOptionPrefix), Priority.Normal);
            patched += PatchPrefix(harmony, typeof(UserOption), "GetJudgeTimingFrame", System.Type.EmptyTypes, nameof(UserOptionGetJudgeTimingFramePrefix), Priority.Normal);

            // Song lifecycle & finalization (before PlayResult, ResultProcess, local save, Ghost, and AquaMai ImmediateSave)
            patched += PatchPostfix(harmony, typeof(global::Process.GameProcess), "OnStart", System.Type.EmptyTypes, nameof(GameProcessOnStartPostfix));
            patched += PatchPostfix(harmony, typeof(global::Process.GameProcess), "OnRelease", System.Type.EmptyTypes, nameof(GameProcessOnReleasePostfix));
            patched += PatchPrefix(harmony, typeof(GamePlayManager), "SetSyncResult", new[] { typeof(int), typeof(int) }, nameof(BeforeResultsFinalizePrefix), Priority.First);
            patched += PatchPostfix(harmony, typeof(GameScoreList), "FinishPlay", new[] { typeof(GameScoreList) }, nameof(AfterFinishPlayFinalizePostfix));
            patched += PatchPrefix(harmony, typeof(global::Process.ResultProcess), "OnStart", System.Type.EmptyTypes, nameof(BeforeResultsFinalizePrefix), Priority.First);

            // Note timing capture hooks
            patched += PatchPrefix(
                harmony,
                typeof(NoteJudge),
                "GetJudgeTiming",
                new[] { typeof(float).MakeByRefType(), typeof(float), typeof(NoteJudge.EJudgeType) },
                nameof(NoteJudgeGetJudgeTimingPrefix),
                Priority.First);
            patched += PatchPrefix(
                harmony,
                typeof(NoteJudge),
                "GetSlideJudgeTiming",
                new[] { typeof(float).MakeByRefType(), typeof(float), typeof(NoteJudge.EJudgeType), typeof(float) },
                nameof(NoteJudgeGetSlideJudgeTimingPrefix),
                Priority.First);

            patched += PatchScope(harmony, typeof(NoteBase), "Judge", System.Type.EmptyTypes, nameof(NoteBaseJudgePrefix), nameof(NoteBaseJudgeFinalizer));
            patched += PatchScope(harmony, typeof(TouchNoteB), "Judge", System.Type.EmptyTypes, nameof(NoteBaseJudgePrefix), nameof(NoteBaseJudgeFinalizer));
            patched += PatchScope(harmony, typeof(HoldNote), "JudgeHoldHead", System.Type.EmptyTypes, nameof(HoldHeadJudgePrefix), nameof(HoldHeadJudgeFinalizer));
            patched += PatchScope(harmony, typeof(BreakHoldNote), "JudgeHoldHead", System.Type.EmptyTypes, nameof(HoldHeadJudgePrefix), nameof(HoldHeadJudgeFinalizer));
            patched += PatchScope(harmony, typeof(TouchHoldC), "JudgeHoldHead", System.Type.EmptyTypes, nameof(HoldHeadJudgePrefix), nameof(HoldHeadJudgeFinalizer));
            patched += PatchScope(harmony, typeof(SlideRoot), "Judge", System.Type.EmptyTypes, nameof(SlideRootJudgePrefix), nameof(SlideRootJudgeFinalizer));

            patched += PatchPrefix(harmony, typeof(HoldNote), "EndNote", System.Type.EmptyTypes, nameof(HoldEndNotePrefix), Priority.First);
            patched += PatchPrefix(harmony, typeof(BreakHoldNote), "EndNote", System.Type.EmptyTypes, nameof(BreakHoldEndNotePrefix), Priority.First);
            patched += PatchPrefix(harmony, typeof(TouchHoldC), "EndNote", System.Type.EmptyTypes, nameof(TouchHoldEndNotePrefix), Priority.First);

            patched += PatchPrefix(
                harmony,
                typeof(GameScoreList),
                "SetResult",
                new[] { typeof(int), typeof(NoteScore.EScoreType), typeof(NoteJudge.ETiming) },
                nameof(GameScoreListSetResultPrefix),
                Priority.First);

            return patched;
        }

        int PatchPrefix(HarmonyLib.Harmony harmony, System.Type targetType, string methodName, System.Type[] argTypes, string prefixName, int priority)
        {
            MethodInfo m = AccessTools.Method(targetType, methodName, argTypes);
            if (m == null)
            {
                _log.Warning("[AutoTimingB] Skipping missing method: " + targetType.FullName + "." + methodName);
                return 0;
            }
            var hm = new HarmonyMethod(typeof(AutoTimingBFeature), prefixName);
            hm.priority = priority;
            harmony.Patch(m, prefix: hm);
            return 1;
        }

        int PatchPostfix(HarmonyLib.Harmony harmony, System.Type targetType, string methodName, System.Type[] argTypes, string postfixName)
        {
            MethodInfo m = AccessTools.Method(targetType, methodName, argTypes);
            if (m == null)
            {
                _log.Warning("[AutoTimingB] Skipping missing method: " + targetType.FullName + "." + methodName);
                return 0;
            }
            harmony.Patch(m, postfix: new HarmonyMethod(typeof(AutoTimingBFeature), postfixName));
            return 1;
        }

        int PatchScope(HarmonyLib.Harmony harmony, System.Type targetType, string methodName, System.Type[] argTypes, string prefixName, string finalizerName)
        {
            MethodInfo m = AccessTools.Method(targetType, methodName, argTypes);
            if (m == null)
            {
                _log.Warning("[AutoTimingB] Skipping missing method: " + targetType.FullName + "." + methodName);
                return 0;
            }
            harmony.Patch(
                m,
                prefix: new HarmonyMethod(typeof(AutoTimingBFeature), prefixName),
                finalizer: new HarmonyMethod(typeof(AutoTimingBFeature), finalizerName));
            return 1;
        }

        // --- Option Ownership & Native Option Select Hooks ---

        static void UserOptionCopyCtorPostfix(UserOption __instance, UserOption option)
        {
            AutoTimingBFeature f = _instance;
            if (f == null || __instance == null || option == null) return;
            int owner = f.ResolvePlayerIndex(option);
            if (owner >= 0)
            {
                f.TagOptionOwner(__instance, owner);
            }
        }

        static void OptionSelectOnStartPostfix(OptionSelectSequence __instance)
        {
            AutoTimingBFeature f = _instance;
            if (f == null || __instance == null || _optionSeqUserOptionRef == null || _sequencePlayerIndexRef == null) return;
            UserOption opt = _optionSeqUserOptionRef(__instance);
            if (opt != null)
            {
                f.TagOptionOwner(opt, _sequencePlayerIndexRef(__instance));
            }
        }

        static void UserOptionGetOptionMaxPostfix(OptionCategoryID category, int currentOptionIndex, ref int __result)
        {
            AutoTimingBFeature f = _instance;
            if (f == null || !f.IsFeatureEnabled()) return;
            if (category == OptionCategoryID.GameSetting && currentOptionIndex == JudgeTimingOptionIndex)
            {
                __result = StockJudgeTimingCount + 1;
            }
        }

        static void UserOptionGetOptionValueIndexPostfix(UserOption __instance, OptionCategoryID category, int currentOptionIndex, ref int __result)
        {
            AutoTimingBFeature f = _instance;
            if (f == null || !f.IsFeatureEnabled()) return;
            if (category != OptionCategoryID.GameSetting || currentOptionIndex != JudgeTimingOptionIndex) return;

            int player = f.ResolvePlayerIndex(__instance);
            if (player >= 0 && f.IsAutoEnabled(player))
            {
                __result = AutoOptionValueIndex;
            }
        }

        static void UserOptionGetOptionValuePostfix(UserOption __instance, OptionCategoryID category, int optionIndex, ref string __result)
        {
            AutoTimingBFeature f = _instance;
            if (f == null || !f.IsFeatureEnabled()) return;
            if (category != OptionCategoryID.GameSetting || optionIndex != JudgeTimingOptionIndex) return;

            int player = f.ResolvePlayerIndex(__instance);
            if (player >= 0 && f.IsAutoEnabled(player))
            {
                bool isChartSpecific;
                float activeFrame = f.ResolveTimingForSelectedChart(player, out isChartSpecific);
                float lastFrame;
                bool hasLast = f.TryGetLastSavedTiming(player, out lastFrame);

                string label;
                if (isChartSpecific)
                {
                    label = "AUTO (" + AutoTimingBOptimizer.FormatTimingFrame(activeFrame) + ")";
                }
                else if (hasLast)
                {
                    label = "AUTO (Last " + AutoTimingBOptimizer.FormatTimingFrame(lastFrame) + ")";
                }
                else
                {
                    label = "AUTO (--)";
                }
                __result = OptionRootID.NormalColorTag.GetName() + label;
            }
        }

        static void UserOptionGetValueDetailsPostfix(UserOption __instance, OptionCategoryID category, int currentOptionIndex, ref string __result)
        {
            AutoTimingBFeature f = _instance;
            if (f == null || !f.IsFeatureEnabled()) return;
            if (category != OptionCategoryID.GameSetting || currentOptionIndex != JudgeTimingOptionIndex) return;

            int player = f.ResolvePlayerIndex(__instance);
            if (player >= 0 && f.IsAutoEnabled(player))
            {
                bool isChartSpecific;
                float activeFrame = f.ResolveTimingForSelectedChart(player, out isChartSpecific);
                float lastFrame;
                bool hasLast = f.TryGetLastSavedTiming(player, out lastFrame);
                string lastStr = hasLast ? AutoTimingBOptimizer.FormatTimingFrame(lastFrame) : "--";

                if (isChartSpecific)
                {
                    __result = "Chart saved: " + AutoTimingBOptimizer.FormatTimingFrame(activeFrame)
                        + " | Last auto: " + lastStr;
                }
                else if (hasLast)
                {
                    __result = "Unplayed chart (using last auto)\nLast auto saved: " + lastStr;
                }
                else
                {
                    __result = "Auto-optimizes Timing B for max score.\nLast auto saved: -- (default 0.0)";
                }
            }
        }

        static void UserOptionGetFilePathPostfix(UserOption __instance, OptionCategoryID category, int currentOptionIndex, ref string __result)
        {
            AutoTimingBFeature f = _instance;
            if (f == null || !f.IsFeatureEnabled()) return;
            if (category != OptionCategoryID.GameSetting || currentOptionIndex != JudgeTimingOptionIndex) return;

            int player = f.ResolvePlayerIndex(__instance);
            if (player >= 0 && f.IsAutoEnabled(player))
            {
                __result = AutoSpriteFile;
            }
        }

        static bool UserOptionAddOptionPrefix(UserOption __instance, OptionCategoryID category, int currentOptionIndex)
        {
            AutoTimingBFeature f = _instance;
            if (f == null || !f.IsFeatureEnabled()) return true;
            if (category != OptionCategoryID.GameSetting || currentOptionIndex != JudgeTimingOptionIndex) return true;

            int player = f.ResolvePlayerIndex(__instance);
            if (player < 0) return true;

            if (f.IsAutoEnabled(player))
            {
                return false;
            }
            if (__instance.JudgeTiming == OptionJudgetimingID.Late2_0)
            {
                f.SetAutoEnabled(player, true);
                return false;
            }
            return true;
        }

        static bool UserOptionSubOptionPrefix(UserOption __instance, OptionCategoryID category, int currentOptionIndex)
        {
            AutoTimingBFeature f = _instance;
            if (f == null || !f.IsFeatureEnabled()) return true;
            if (category != OptionCategoryID.GameSetting || currentOptionIndex != JudgeTimingOptionIndex) return true;

            int player = f.ResolvePlayerIndex(__instance);
            if (player < 0) return true;

            if (f.IsAutoEnabled(player))
            {
                f.SetAutoEnabled(player, false);
                __instance.JudgeTiming = OptionJudgetimingID.Late2_0;
                return false;
            }
            return true;
        }

        static bool UserOptionGetJudgeTimingFramePrefix(UserOption __instance, ref float __result)
        {
            AutoTimingBFeature f = _instance;
            if (f == null || !f.IsFeatureEnabled()) return true;

            int player = f.ResolvePlayerIndex(__instance);
            if (player >= 0 && f.IsAutoEnabled(player))
            {
                __result = f.GetActiveLiveFrame(player);
                return false;
            }
            return true;
        }

        // --- Lifecycle & Finalization Hooks ---

        static void GameProcessOnStartPostfix()
        {
            AutoTimingBFeature f = _instance;
            if (f != null) f.OnSongStart();
        }

        static void GameProcessOnReleasePostfix()
        {
            AutoTimingBFeature f = _instance;
            if (f != null) f.OnSongRelease();
        }

        static void BeforeResultsFinalizePrefix()
        {
            AutoTimingBFeature f = _instance;
            if (f != null) f.FinalizeAllSides();
        }

        static void AfterFinishPlayFinalizePostfix()
        {
            AutoTimingBFeature f = _instance;
            if (f != null) f.FinalizeAllSides();
        }

        // --- Per-Note Timing Capture Hooks ---

        static CaptureScope PushCaptureScope(int side, int noteIndex, NoteRecordKind kind)
        {
            CaptureScope prev = new CaptureScope
            {
                Pushed = true,
                PrevActive = _capActive,
                PrevSide = _capSide,
                PrevNoteIndex = _capNoteIndex,
                PrevKind = _capKind,
                PrevSawJudgeCall = _capSawJudgeCall,
                PrevRawDiffMs = _capRawDiffMs,
                PrevJudgeType = _capJudgeType,
                PrevSlideLastWait = _capSlideLastWait
            };
            _capActive = true;
            _capSide = side;
            _capNoteIndex = noteIndex;
            _capKind = kind;
            _capSawJudgeCall = false;
            _capRawDiffMs = 0f;
            _capJudgeType = JudgeTypeId.Tap;
            _capSlideLastWait = 0f;
            return prev;
        }

        static void PopCaptureScope(CaptureScope prev)
        {
            _capActive = prev.PrevActive;
            _capSide = prev.PrevSide;
            _capNoteIndex = prev.PrevNoteIndex;
            _capKind = prev.PrevKind;
            _capSawJudgeCall = prev.PrevSawJudgeCall;
            _capRawDiffMs = prev.PrevRawDiffMs;
            _capJudgeType = prev.PrevJudgeType;
            _capSlideLastWait = prev.PrevSlideLastWait;
        }

        static void NoteJudgeGetJudgeTimingPrefix(ref float _fMsec, NoteJudge.EJudgeType type)
        {
            if (!_capActive || _capSawJudgeCall) return;
            _capRawDiffMs = _fMsec;
            _capJudgeType = (JudgeTypeId)type;
            _capSawJudgeCall = true;
        }

        static void NoteJudgeGetSlideJudgeTimingPrefix(ref float _fMsec, NoteJudge.EJudgeType type, float lastWaitTime)
        {
            if (!_capActive || _capSawJudgeCall) return;
            _capRawDiffMs = _fMsec;
            _capJudgeType = (JudgeTypeId)type;
            _capSlideLastWait = lastWaitTime;
            _capSawJudgeCall = true;
        }

        static void NoteBaseJudgePrefix(NoteBase __instance, out CaptureScope __state)
        {
            AutoTimingBFeature f = _instance;
            if (f == null || __instance == null || _noteIndexRef == null)
            {
                __state = default(CaptureScope);
                return;
            }
            int side = __instance.MonitorId;
            if (side < 0 || side > 1 || !f._tracks[side].Active)
            {
                __state = default(CaptureScope);
                return;
            }
            __state = PushCaptureScope(side, _noteIndexRef(__instance), NoteRecordKind.Standard);
        }

        static void NoteBaseJudgeFinalizer(NoteBase __instance, bool __result, CaptureScope __state)
        {
            if (!__state.Pushed) return;
            AutoTimingBFeature f = _instance;
            try
            {
                if (f != null && __instance != null && __result && _capSawJudgeCall && _capSide >= 0 && _capSide <= 1)
                {
                    TrackCapture tr = f._tracks[_capSide];
                    if (tr.Active && !tr.Finalized)
                    {
                        tr.HitsByNoteIndex[_capNoteIndex] = new CapturedHit
                        {
                            Kind = NoteRecordKind.Standard,
                            JudgeType = _capJudgeType,
                            RawDiffMs = _capRawDiffMs
                        };
                    }
                }
            }
            finally
            {
                PopCaptureScope(__state);
            }
        }

        static void HoldHeadJudgePrefix(NoteBase __instance, out CaptureScope __state)
        {
            AutoTimingBFeature f = _instance;
            if (f == null || __instance == null || _noteIndexRef == null)
            {
                __state = default(CaptureScope);
                return;
            }
            int side = __instance.MonitorId;
            if (side < 0 || side > 1 || !f._tracks[side].Active)
            {
                __state = default(CaptureScope);
                return;
            }
            __state = PushCaptureScope(side, _noteIndexRef(__instance), NoteRecordKind.Hold);
        }

        static void HoldHeadJudgeFinalizer(NoteBase __instance, bool __result, CaptureScope __state)
        {
            if (!__state.Pushed) return;
            AutoTimingBFeature f = _instance;
            try
            {
                if (f != null && __instance != null && __result && _capSawJudgeCall && _capSide >= 0 && _capSide <= 1)
                {
                    TrackCapture tr = f._tracks[_capSide];
                    if (tr.Active && !tr.Finalized)
                    {
                        tr.HitsByNoteIndex[_capNoteIndex] = new CapturedHit
                        {
                            Kind = NoteRecordKind.Hold,
                            JudgeType = _capJudgeType,
                            RawDiffMs = _capRawDiffMs,
                            HeadWasPressed = true
                        };
                    }
                }
            }
            finally
            {
                PopCaptureScope(__state);
            }
        }

        static void RecordHoldBodyStats(int side, int noteIndex, float holdTimeMs, float holdReleaseTimeMs, bool bodyOn, bool isTouchHold)
        {
            AutoTimingBFeature f = _instance;
            if (f == null || side < 0 || side > 1) return;
            TrackCapture tr = f._tracks[side];
            if (!tr.Active || tr.Finalized) return;

            CapturedHit hit;
            if (!tr.HitsByNoteIndex.TryGetValue(noteIndex, out hit))
            {
                hit = new CapturedHit
                {
                    Kind = NoteRecordKind.Hold,
                    HeadWasPressed = false
                };
            }
            hit.Kind = NoteRecordKind.Hold;
            hit.HoldTimeMs = holdTimeMs;
            hit.HoldReleaseTimeMs = holdReleaseTimeMs;
            hit.BodyOn = bodyOn;
            hit.IsTouchHold = isTouchHold;
            tr.HitsByNoteIndex[noteIndex] = hit;
        }

        static void HoldEndNotePrefix(HoldNote __instance)
        {
            if (__instance == null || _noteIndexRef == null || _noteAppearMsecRef == null || _noteTailMsecRef == null
                || _holdReleaseTimeRef == null || _holdBodyOnRef == null) return;
            RecordHoldBodyStats(
                __instance.MonitorId,
                _noteIndexRef(__instance),
                _noteTailMsecRef(__instance) - _noteAppearMsecRef(__instance),
                (float)_holdReleaseTimeRef(__instance),
                _holdBodyOnRef(__instance),
                false);
        }

        static void BreakHoldEndNotePrefix(BreakHoldNote __instance)
        {
            if (__instance == null || _noteIndexRef == null || _noteAppearMsecRef == null || _noteTailMsecRef == null
                || _breakHoldReleaseTimeRef == null || _breakHoldBodyOnRef == null) return;
            RecordHoldBodyStats(
                __instance.MonitorId,
                _noteIndexRef(__instance),
                _noteTailMsecRef(__instance) - _noteAppearMsecRef(__instance),
                (float)_breakHoldReleaseTimeRef(__instance),
                _breakHoldBodyOnRef(__instance),
                false);
        }

        static void TouchHoldEndNotePrefix(TouchHoldC __instance)
        {
            if (__instance == null || _noteIndexRef == null || _noteAppearMsecRef == null || _noteTailMsecRef == null
                || _touchHoldReleaseTimeRef == null || _touchHoldBodyOnRef == null) return;
            RecordHoldBodyStats(
                __instance.MonitorId,
                _noteIndexRef(__instance),
                _noteTailMsecRef(__instance) - _noteAppearMsecRef(__instance),
                (float)_touchHoldReleaseTimeRef(__instance),
                _touchHoldBodyOnRef(__instance),
                true);
        }

        static void SlideRootJudgePrefix(SlideRoot __instance, out CaptureScope __state)
        {
            AutoTimingBFeature f = _instance;
            if (f == null || __instance == null || _slideNoteIndexRef == null)
            {
                __state = default(CaptureScope);
                return;
            }
            int side = __instance.MonitorId;
            if (side < 0 || side > 1 || !f._tracks[side].Active)
            {
                __state = default(CaptureScope);
                return;
            }
            __state = PushCaptureScope(side, _slideNoteIndexRef(__instance), NoteRecordKind.Slide);
        }

        static void SlideRootJudgeFinalizer(SlideRoot __instance, bool __result, CaptureScope __state)
        {
            if (!__state.Pushed) return;
            AutoTimingBFeature f = _instance;
            try
            {
                if (f != null && __instance != null && __result && _capSawJudgeCall && _capSide >= 0 && _capSide <= 1)
                {
                    TrackCapture tr = f._tracks[_capSide];
                    if (tr.Active && !tr.Finalized)
                    {
                        tr.HitsByNoteIndex[_capNoteIndex] = new CapturedHit
                        {
                            Kind = NoteRecordKind.Slide,
                            JudgeType = _capJudgeType,
                            RawDiffMs = _capRawDiffMs,
                            SlideLastWaitTimeMs = _capSlideLastWait
                        };
                    }
                }
            }
            finally
            {
                PopCaptureScope(__state);
            }
        }

        static void GameScoreListSetResultPrefix(GameScoreList __instance, int index, NoteScore.EScoreType kind, NoteJudge.ETiming timing)
        {
            AutoTimingBFeature f = _instance;
            if (f == null || __instance == null || !__instance.IsEnable || _scoreMonitorIndexRef == null) return;

            int side = _scoreMonitorIndexRef(__instance);
            if (side < 0 || side > 1) return;

            TrackCapture tr = f._tracks[side];
            if (!tr.Active || tr.Finalized) return;

            if (GameManager.IsAutoPlay())
            {
                tr.SawAutoPlay = true;
            }

            try
            {
                NotesManager nm = NotesManager.Instance(side);
                if (nm == null) return;
                NotesReader reader = nm.getReader();
                if (reader == null) return;
                NoteDataList list = reader.GetNoteList();
                if (list == null || index < 0 || index >= list.Count) return;
                if (list[index].isJudged) return; // Duplicate call ignored by SetResult
            }
            catch
            {
                return;
            }

            NoteJudge.ETiming effectiveTiming = __instance.IsTrackSkip ? NoteJudge.ETiming.TooLate : timing;
            tr.ScoredOrder.Add(new ScoredNoteEntry
            {
                NoteIndex = index,
                ScoreType = (ScoreTypeId)kind,
                InitialTiming = (JudgeTimingId)effectiveTiming
            });
        }

        // --- AquaMai MOD Tab Quick-Toggle Card ---

        sealed class AutoTimingBSettingItem : IModSettingItem
        {
            readonly AutoTimingBFeature _feature;

            public AutoTimingBSettingItem(AutoTimingBFeature feature)
            {
                _feature = feature;
            }

            public int Sort { get { return ModTabCardSort; } }
            public string Name { get { return "Judge Timing B Auto"; } }

            public string Detail
            {
                get
                {
                    return "Auto-calc optimal Timing B per chart\nfor max 101% score & update result.\nAlso on Timing B card (+2.0 -> AUTO).";
                }
            }

            public string GetOptionValue(int player)
            {
                float lastFrame;
                bool hasLast = _feature.TryGetLastSavedTiming(player, out lastFrame);
                string lastStr = hasLast ? AutoTimingBOptimizer.FormatTimingFrame(lastFrame) : "--";

                if (!_feature.IsAutoEnabled(player))
                {
                    return hasLast ? ("OFF (Last " + lastStr + ")") : "OFF";
                }

                bool isChartSpecific;
                float activeFrame = _feature.ResolveTimingForSelectedChart(player, out isChartSpecific);
                if (isChartSpecific)
                {
                    return "AUTO " + AutoTimingBOptimizer.FormatTimingFrame(activeFrame)
                        + " (Last " + lastStr + ")";
                }
                return "AUTO (Last " + lastStr + ")";
            }

            public void AddOption(int player) { _feature.SetAutoEnabled(player, true); }
            public void SubOption(int player) { _feature.SetAutoEnabled(player, false); }
            public string GetSpriteFile(int player) { return AutoSpriteFile; }
            public bool GetIsLeftButtonActive(int player) { return _feature.IsAutoEnabled(player); }
            public bool GetIsRightButtonActive(int player) { return !_feature.IsAutoEnabled(player); }
            public int GetOptionValueIndex(int player) { return _feature.IsAutoEnabled(player) ? 1 : 0; }
            public int GetOptionMax(int player) { return 2; }
        }
    }
}
