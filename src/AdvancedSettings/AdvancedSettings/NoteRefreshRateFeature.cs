using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using AdvancedSettings.Core;
using HarmonyLib;
using MAI2.Util;
using Manager;
using MelonLoader;
using MelonLoader.Utils;
using Monitor;
using UnityEngine;

namespace AdvancedSettings
{
    internal sealed class NoteRefreshRateFeature
    {
        const string OptionCardSprite = "UI_OPT_A_01_01";
        const int OptionCardSort = 55;

        struct SlotState
        {
            public bool Tracked;
            public bool IsEntry;
            public bool IsGuest;
            public ulong UserId;
            public double TargetHz; // 0.0 = Native
        }

        struct VisualScopeState
        {
            public bool Pushed;
            public float PrevMsec;
        }

        struct NoteCheckScaleState
        {
            public bool Saved;
            public bool RestoreEndPoint;
            public bool WasSuspended;
            public bool WasStarOverrideActive;
            public Vector3 PrevNoteScale;
            public Vector3 PrevEndPointScale;
        }

        static NoteRefreshRateFeature _instance;

        readonly MelonLogger.Instance _log;
        readonly RefreshProfileStore _profileStore = new RefreshProfileStore();
        readonly VisualClockThrottler _throttler = new VisualClockThrottler();
        readonly SlotState[] _slots = new SlotState[VisualClockThrottler.SideCount];

        MelonPreferences_Entry<bool> _enable;
        MelonPreferences_Entry<float> _minPersistedHz;
        MelonPreferences_Entry<float> _defaultTargetHz1P;
        MelonPreferences_Entry<float> _defaultTargetHz2P;
        MelonPreferences_Entry<float> _overrideNominalDisplayHz;

        FrameRateEstimator _fpsEstimator;
        RefreshRateOption[] _options;
        double _optionsNominalHz;
        string _profilesPath;
        bool _aquaMaiRegistered;

        static AccessTools.FieldRef<NoteBase, bool> _noteEndFlagRef;
        static AccessTools.FieldRef<NoteBase, GameObject> _noteObjRef;
        static AccessTools.FieldRef<HoldNote, GameObject> _holdEndPointObjRef;
        static AccessTools.FieldRef<BreakHoldNote, GameObject> _breakHoldEndPointObjRef;

        [ThreadStatic] static int _visualOverrideDepth;
        [ThreadStatic] static float _visualOverrideMsec;
        [ThreadStatic] static bool _visualOverrideSuspended;
        [ThreadStatic] static bool _starRotateOverrideActive;
        [ThreadStatic] static float _starRotateFrameAdd;

        public NoteRefreshRateFeature(MelonLogger.Instance log)
        {
            _log = log;
        }

        public void Initialize(MelonPreferences_Category prefs, string dataDir, HarmonyLib.Harmony harmony)
        {
            _instance = this;

            _enable = prefs.CreateEntry(
                "EnableNoteRefreshRate",
                true,
                "Enable Note Refresh Rate",
                "Allow independent per-player playfield note visual refresh rate limiting.");
            _minPersistedHz = prefs.CreateEntry(
                "MinPersistedRefreshHz",
                30f,
                "Min Persisted Refresh Hz",
                "Refresh rates below this Hz stay session-only and are not saved to player profiles (0 = persist all).");
            _defaultTargetHz1P = prefs.CreateEntry(
                "DefaultRefreshHz1P",
                0f,
                "Default 1P Refresh Hz",
                "Fallback 1P target Hz for guests or when AquaMai MOD tab is unavailable (0 = Native).");
            _defaultTargetHz2P = prefs.CreateEntry(
                "DefaultRefreshHz2P",
                0f,
                "Default 2P Refresh Hz",
                "Fallback 2P target Hz for guests or when AquaMai MOD tab is unavailable (0 = Native).");
            _overrideNominalDisplayHz = prefs.CreateEntry(
                "OverrideNominalDisplayHz",
                0f,
                "Override Display Hz",
                "Force a specific nominal display FPS instead of auto-detecting (0 = auto-detect).");

            _profilesPath = Path.Combine(dataDir, "note_refresh_rate.txt");
            LoadProfilesWithLegacyMigration();

            double initialHz = GetInitialDisplayHz();
            _fpsEstimator = new FrameRateEstimator(initialHz);
            RebuildOptions(initialHz);

            _slots[0].TargetHz = SanitizeTargetHz(_defaultTargetHz1P.Value);
            _slots[1].TargetHz = SanitizeTargetHz(_defaultTargetHz2P.Value);
            ApplySideStrides();

            InitFieldAccessors();
            int patched = InstallPatches(harmony);

            _log.Msg(
                "[NoteRefreshRate] Ready (base=" + FormatHz(_optionsNominalHz)
                + ", options=" + _options.Length
                + ", profiles=" + _profileStore.Count
                + ", hooks=" + patched + ").");
        }

        public bool TryRegisterAquaMaiCard()
        {
            if (_aquaMaiRegistered) return true;
            var item = new NoteRefreshRateSettingItem(this);
            if (AquaMaiSettingsBridge.TryRegister(item, msg => _log.Warning(msg)))
            {
                _aquaMaiRegistered = true;
                _log.Msg("[NoteRefreshRate] Registered 'Note Refresh Rate' card in AquaMai MOD tab.");
                return true;
            }
            return false;
        }

        public void OnUpdate()
        {
            double overrideHz = _overrideNominalDisplayHz != null ? (double)_overrideNominalDisplayHz.Value : 0.0;
            if (overrideHz > 0.0)
            {
                double snapped = RefreshRateLadder.SnapNominalRefreshRate(overrideHz);
                if (Math.Abs(snapped - _optionsNominalHz) > 0.01)
                {
                    RebuildOptions(snapped);
                    ApplySideStrides();
                }
                return;
            }

            if (_fpsEstimator != null)
            {
                _fpsEstimator.RecordFrame(Stopwatch.GetTimestamp(), Stopwatch.Frequency);
                double measured = _fpsEstimator.NominalHz;
                if (Math.Abs(measured - _optionsNominalHz) > 0.01)
                {
                    RebuildOptions(measured);
                    ApplySideStrides();
                    _log.Msg(
                        "[NoteRefreshRate] Display refresh rate updated to "
                        + FormatHz(_optionsNominalHz) + " (" + _options.Length + " options).");
                }
            }
        }

        public void OnDeinitialize()
        {
            _visualOverrideDepth = 0;
            _visualOverrideSuspended = false;
            _starRotateOverrideActive = false;
            if (_instance == this) _instance = null;
        }

        double GetInitialDisplayHz()
        {
            double overrideHz = _overrideNominalDisplayHz != null ? (double)_overrideNominalDisplayHz.Value : 0.0;
            if (overrideHz > 0.0)
            {
                return RefreshRateLadder.SnapNominalRefreshRate(overrideHz);
            }
            try
            {
                int rr = Screen.currentResolution.refreshRate;
                if (rr >= 30 && rr <= 2000)
                {
                    return RefreshRateLadder.SnapNominalRefreshRate((double)rr);
                }
            }
            catch
            {
            }
            return 60.0;
        }

        double GetMinPersistedHz()
        {
            if (_minPersistedHz == null) return 30.0;
            double v = _minPersistedHz.Value;
            return (double.IsNaN(v) || double.IsInfinity(v) || v < 0.0) ? 0.0 : v;
        }

        static double SanitizeTargetHz(float raw)
        {
            if (float.IsNaN(raw) || float.IsInfinity(raw) || raw <= 0f) return 0.0;
            return (double)raw;
        }

        static string FormatHz(double hz)
        {
            double rounded = Math.Round(hz, 3);
            if (Math.Abs(rounded - Math.Round(rounded)) < 0.001)
            {
                return ((int)Math.Round(rounded)).ToString(CultureInfo.InvariantCulture) + "Hz";
            }
            return rounded.ToString("0.###", CultureInfo.InvariantCulture) + "Hz";
        }

        void RebuildOptions(double nominalHz)
        {
            double snapped = RefreshRateLadder.SnapNominalRefreshRate(nominalHz);
            _options = RefreshRateLadder.BuildOptions(snapped);
            _optionsNominalHz = _options.Length > 0 ? _options[0].EffectiveHz : 60.0;
        }

        void LoadProfilesWithLegacyMigration()
        {
            try
            {
                if (File.Exists(_profilesPath))
                {
                    _profileStore.LoadFile(_profilesPath);
                    return;
                }

                string legacyPath = Path.Combine(
                    Path.Combine(MelonEnvironment.UserDataDirectory, "NoteRefreshRate"),
                    "profiles.txt");
                if (File.Exists(legacyPath))
                {
                    _profileStore.LoadFile(legacyPath);
                    _profileStore.SaveFile(_profilesPath);
                    _log.Msg("[NoteRefreshRate] Migrated legacy profiles from " + legacyPath);
                }
            }
            catch (Exception ex)
            {
                _log.Warning("[NoteRefreshRate] Failed to load profiles: " + ex.Message);
            }
        }

        void SaveProfilesSafe()
        {
            try
            {
                _profileStore.SaveFile(_profilesPath);
            }
            catch (Exception ex)
            {
                _log.Warning("[NoteRefreshRate] Failed to save profiles: " + ex.Message);
            }
        }

        void SyncSlotWithUserData(int player)
        {
            if (player < 0 || player >= VisualClockThrottler.SideCount) return;

            bool isEntry;
            bool isGuest;
            ulong userId;
            if (!AdvancedSettingsMod.TryGetPlayerIdentity(player, out isEntry, out isGuest, out userId))
            {
                return;
            }

            SlotState prev = _slots[player];
            bool sessionChanged = !prev.Tracked
                || prev.IsEntry != isEntry
                || prev.IsGuest != isGuest
                || prev.UserId != userId;
            if (!sessionChanged) return;

            double nextTargetHz;
            if (isEntry && !isGuest && userId != 0UL)
            {
                nextTargetHz = _profileStore.GetOrNative(userId);
            }
            else
            {
                nextTargetHz = player == 0
                    ? SanitizeTargetHz(_defaultTargetHz1P != null ? _defaultTargetHz1P.Value : 0f)
                    : SanitizeTargetHz(_defaultTargetHz2P != null ? _defaultTargetHz2P.Value : 0f);
            }

            _slots[player].Tracked = true;
            _slots[player].IsEntry = isEntry;
            _slots[player].IsGuest = isGuest;
            _slots[player].UserId = userId;
            _slots[player].TargetHz = nextTargetHz;

            ApplySideStride(player);
        }

        int GetLadderIndex(int player)
        {
            if (player < 0 || player >= VisualClockThrottler.SideCount) return 0;
            SyncSlotWithUserData(player);
            return RefreshRateLadder.ResolveOptionIndex(_options, _slots[player].TargetHz);
        }

        void SetLadderIndex(int player, int ladderIdx)
        {
            if (player < 0 || player >= VisualClockThrottler.SideCount) return;
            if (_options == null || _options.Length == 0) return;
            if (ladderIdx < 0) ladderIdx = 0;
            if (ladderIdx >= _options.Length) ladderIdx = _options.Length - 1;

            SyncSlotWithUserData(player);

            RefreshRateOption opt = _options[ladderIdx];
            _slots[player].TargetHz = opt.TargetHzKey;
            ApplySideStride(player);

            double minPersisted = GetMinPersistedHz();
            bool shouldPersist = RefreshProfileStore.ShouldPersist(opt.TargetHzKey, minPersisted);
            if (_slots[player].IsEntry && !_slots[player].IsGuest && _slots[player].UserId != 0UL)
            {
                if (shouldPersist)
                {
                    _profileStore.Set(_slots[player].UserId, opt.TargetHzKey);
                    SaveProfilesSafe();
                }
            }
            else if (!_aquaMaiRegistered)
            {
                if (player == 0 && _defaultTargetHz1P != null) _defaultTargetHz1P.Value = (float)opt.TargetHzKey;
                if (player == 1 && _defaultTargetHz2P != null) _defaultTargetHz2P.Value = (float)opt.TargetHzKey;
            }
        }

        void ApplySideStrides()
        {
            for (int s = 0; s < VisualClockThrottler.SideCount; s++)
            {
                ApplySideStride(s);
            }
        }

        void ApplySideStride(int side)
        {
            if (side < 0 || side >= VisualClockThrottler.SideCount) return;
            if (_enable == null || !_enable.Value || _options == null || _options.Length == 0)
            {
                _throttler.SetSideStride(side, 1);
                return;
            }

            int idx = RefreshRateLadder.ResolveOptionIndex(_options, _slots[side].TargetHz);
            _throttler.SetSideStride(side, _options[idx].Stride);
        }

        void OnSongStart()
        {
            for (int s = 0; s < VisualClockThrottler.SideCount; s++)
            {
                SyncSlotWithUserData(s);
                ApplySideStride(s);
            }
            _throttler.ResetSong();
            _visualOverrideDepth = 0;
            _visualOverrideSuspended = false;
            _starRotateOverrideActive = false;

            if (_enable != null && _enable.Value && _throttler.IsAnyThrottled())
            {
                _log.Msg(
                    "[NoteRefreshRate] Song start: 1P=" + DescribeActiveSide(0)
                    + ", 2P=" + DescribeActiveSide(1)
                    + " (base=" + FormatHz(_optionsNominalHz) + ").");
            }
        }

        void OnSongEnd()
        {
            _throttler.ResetSong();
            _visualOverrideDepth = 0;
            _visualOverrideSuspended = false;
            _starRotateOverrideActive = false;
        }

        string DescribeActiveSide(int side)
        {
            int idx = RefreshRateLadder.ResolveOptionIndex(_options, _slots[side].TargetHz);
            RefreshRateOption opt = _options[idx];
            return opt.FormatHz() + " (stride " + opt.Stride + ")";
        }

        void InitFieldAccessors()
        {
            try
            {
                _noteEndFlagRef = AccessTools.FieldRefAccess<NoteBase, bool>("EndFlag");
                _noteObjRef = AccessTools.FieldRefAccess<NoteBase, GameObject>("NoteObj");
                _holdEndPointObjRef = AccessTools.FieldRefAccess<HoldNote, GameObject>("EndPointObj");
                _breakHoldEndPointObjRef = AccessTools.FieldRefAccess<BreakHoldNote, GameObject>("EndPointObj");
            }
            catch (Exception ex)
            {
                _log.Warning("[NoteRefreshRate] Failed to bind note scale field accessors: " + ex.Message);
            }
        }

        int InstallPatches(HarmonyLib.Harmony harmony)
        {
            int patched = 0;
            patched += PatchPostfix(harmony, typeof(global::Process.GameProcess), "OnStart", nameof(GameProcessOnStartPostfix));
            patched += PatchPostfix(harmony, typeof(global::Process.GameProcess), "OnRelease", nameof(GameProcessOnReleasePostfix));
            patched += PatchPostfix(harmony, typeof(NotesManager), "UpdateTimer", nameof(NotesManagerUpdateTimerPostfix));

            patched += PatchPrefix(harmony, typeof(NotesManager), "GetCurrentMsec", nameof(NotesManagerGetCurrentMsecPrefix));
            patched += PatchPrefix(harmony, typeof(GameManager), "GetGameFrameAdd", nameof(GameManagerGetGameFrameAddPrefix));

            patched += PatchScope(harmony, typeof(NoteBase), "GetNoteYPosition", nameof(NoteBaseVisualPrefix), nameof(VisualScopeFinalizer));
            patched += PatchScope(harmony, typeof(TouchNoteB), "GetNoteYPosition", nameof(NoteBaseVisualPrefix), nameof(VisualScopeFinalizer));
            patched += PatchScope(harmony, typeof(TouchHoldC), "GetHoldAmount", nameof(NoteBaseVisualPrefix), nameof(VisualScopeFinalizer));
            patched += PatchScope(harmony, typeof(HoldNote), "Execute", nameof(NoteBaseVisualPrefix), nameof(VisualScopeFinalizer));
            patched += PatchScope(harmony, typeof(BreakHoldNote), "Execute", nameof(NoteBaseVisualPrefix), nameof(VisualScopeFinalizer));

            patched += PatchScope(harmony, typeof(SlideRoot), "UpdateAlpha", nameof(SlideRootVisualPrefix), nameof(VisualScopeFinalizer));
            patched += PatchScope(harmony, typeof(SlideRoot), "MoveStarLane", nameof(SlideRootVisualPrefix), nameof(VisualScopeFinalizer));
            patched += PatchScope(harmony, typeof(SlideFan), "UpdateAlpha", nameof(SlideRootVisualPrefix), nameof(VisualScopeFinalizer));
            patched += PatchScope(harmony, typeof(SlideFan), "MoveStarLane", nameof(SlideRootVisualPrefix), nameof(VisualScopeFinalizer));

            patched += PatchScope(harmony, typeof(BarGuide), "CheckEnd", nameof(BarGuideVisualPrefix), nameof(VisualScopeFinalizer));

            patched += PatchScope(harmony, typeof(StarNote), "Execute", nameof(StarRotatePrefix), nameof(StarRotateFinalizer));
            patched += PatchScope(harmony, typeof(BreakStarNote), "Execute", nameof(StarRotatePrefix), nameof(StarRotateFinalizer));

            patched += PatchScope(harmony, typeof(NoteBase), "NoteCheck", nameof(NoteCheckPrefix), nameof(NoteCheckFinalizer));
            patched += PatchScope(harmony, typeof(BreakNote), "NoteCheck", nameof(NoteCheckPrefix), nameof(NoteCheckFinalizer));
            patched += PatchScope(harmony, typeof(HoldNote), "NoteCheck", nameof(HoldNoteCheckPrefix), nameof(HoldNoteCheckFinalizer));
            patched += PatchScope(harmony, typeof(BreakHoldNote), "NoteCheck", nameof(BreakHoldNoteCheckPrefix), nameof(BreakHoldNoteCheckFinalizer));
            return patched;
        }

        int PatchPrefix(HarmonyLib.Harmony harmony, System.Type targetType, string methodName, string prefixName)
        {
            MethodInfo m = AccessTools.Method(targetType, methodName, System.Type.EmptyTypes);
            if (m == null)
            {
                _log.Warning("[NoteRefreshRate] Skipping missing method: " + targetType.FullName + "." + methodName);
                return 0;
            }
            harmony.Patch(m, prefix: new HarmonyMethod(typeof(NoteRefreshRateFeature), prefixName));
            return 1;
        }

        int PatchPostfix(HarmonyLib.Harmony harmony, System.Type targetType, string methodName, string postfixName)
        {
            MethodInfo m = AccessTools.Method(targetType, methodName, System.Type.EmptyTypes);
            if (m == null)
            {
                _log.Warning("[NoteRefreshRate] Skipping missing method: " + targetType.FullName + "." + methodName);
                return 0;
            }
            harmony.Patch(m, postfix: new HarmonyMethod(typeof(NoteRefreshRateFeature), postfixName));
            return 1;
        }

        int PatchScope(HarmonyLib.Harmony harmony, System.Type targetType, string methodName, string prefixName, string finalizerName)
        {
            MethodInfo m = AccessTools.Method(targetType, methodName, System.Type.EmptyTypes);
            if (m == null)
            {
                _log.Warning("[NoteRefreshRate] Skipping missing method: " + targetType.FullName + "." + methodName);
                return 0;
            }
            harmony.Patch(
                m,
                prefix: new HarmonyMethod(typeof(NoteRefreshRateFeature), prefixName),
                finalizer: new HarmonyMethod(typeof(NoteRefreshRateFeature), finalizerName));
            return 1;
        }

        // --- Harmony Hooks ---

        static void GameProcessOnStartPostfix()
        {
            NoteRefreshRateFeature f = _instance;
            if (f != null) f.OnSongStart();
        }

        static void GameProcessOnReleasePostfix()
        {
            NoteRefreshRateFeature f = _instance;
            if (f != null) f.OnSongEnd();
        }

        static void NotesManagerUpdateTimerPostfix()
        {
            NoteRefreshRateFeature f = _instance;
            if (f == null || f._enable == null || !f._enable.Value) return;
            if (!GameManager.IsInGame) return;

            int savedDepth = _visualOverrideDepth;
            bool savedStar = _starRotateOverrideActive;
            _visualOverrideDepth = 0;
            _starRotateOverrideActive = false;
            try
            {
                float realMsec = NotesManager.GetCurrentMsec();
                float frameAdd = GameManager.GetGameFrameAdd();
                f._throttler.OnFrameAdvance(realMsec, frameAdd);
            }
            finally
            {
                _visualOverrideDepth = savedDepth;
                _starRotateOverrideActive = savedStar;
            }
        }

        static bool NotesManagerGetCurrentMsecPrefix(ref float __result)
        {
            if (_visualOverrideDepth > 0 && !_visualOverrideSuspended)
            {
                __result = _visualOverrideMsec;
                return false;
            }
            return true;
        }

        static bool GameManagerGetGameFrameAddPrefix(ref float __result)
        {
            if (_starRotateOverrideActive)
            {
                __result = _starRotateFrameAdd;
                return false;
            }
            return true;
        }

        static void PushVisualScope(int side, out VisualScopeState __state)
        {
            __state = default(VisualScopeState);
            NoteRefreshRateFeature f = _instance;
            if (f == null || f._enable == null || !f._enable.Value) return;

            float latched;
            if (!f._throttler.TryGetLatchedMsec(side, out latched)) return;

            __state.Pushed = true;
            __state.PrevMsec = _visualOverrideMsec;
            _visualOverrideMsec = latched;
            _visualOverrideDepth++;
        }

        static void VisualScopeFinalizer(VisualScopeState __state)
        {
            if (!__state.Pushed) return;
            if (_visualOverrideDepth > 0) _visualOverrideDepth--;
            _visualOverrideMsec = __state.PrevMsec;
        }

        static void NoteBaseVisualPrefix(NoteBase __instance, out VisualScopeState __state)
        {
            if (__instance == null)
            {
                __state = default(VisualScopeState);
                return;
            }
            PushVisualScope(__instance.MonitorId, out __state);
        }

        static void SlideRootVisualPrefix(SlideRoot __instance, out VisualScopeState __state)
        {
            if (__instance == null)
            {
                __state = default(VisualScopeState);
                return;
            }
            PushVisualScope(__instance.MonitorId, out __state);
        }

        static void BarGuideVisualPrefix(BarGuide __instance, out VisualScopeState __state)
        {
            if (__instance == null)
            {
                __state = default(VisualScopeState);
                return;
            }
            PushVisualScope(__instance.MonitorId, out __state);
        }

        static void StarRotatePrefix(NoteBase __instance, out bool __state)
        {
            __state = false;
            NoteRefreshRateFeature f = _instance;
            if (__instance == null || f == null || f._enable == null || !f._enable.Value) return;

            float frameAdd;
            if (!f._throttler.TryGetStarFrameAdd(__instance.MonitorId, out frameAdd)) return;

            _starRotateFrameAdd = frameAdd;
            _starRotateOverrideActive = true;
            __state = true;
        }

        static void StarRotateFinalizer(bool __state)
        {
            if (__state)
            {
                _starRotateOverrideActive = false;
            }
        }

        static void NoteCheckPrefix(NoteBase __instance, out NoteCheckScaleState __state)
        {
            __state = default(NoteCheckScaleState);
            __state.WasSuspended = _visualOverrideSuspended;
            __state.WasStarOverrideActive = _starRotateOverrideActive;
            _visualOverrideSuspended = true;
            _starRotateOverrideActive = false;

            NoteRefreshRateFeature f = _instance;
            if (__instance == null || f == null || f._enable == null || !f._enable.Value) return;
            int side = __instance.MonitorId;
            if (!f._throttler.IsSideThrottled(side) || f._throttler.IsUpdateFrame(side)) return;
            if (_noteObjRef == null) return;

            GameObject noteObj = _noteObjRef(__instance);
            if (noteObj == null) return;

            __state.Saved = true;
            __state.PrevNoteScale = noteObj.transform.localScale;
        }

        static void NoteCheckFinalizer(NoteBase __instance, NoteCheckScaleState __state)
        {
            _visualOverrideSuspended = __state.WasSuspended;
            _starRotateOverrideActive = __state.WasStarOverrideActive;
            if (!__state.Saved || __instance == null) return;
            if (_noteEndFlagRef != null && _noteEndFlagRef(__instance)) return;

            GameObject noteObj = _noteObjRef != null ? _noteObjRef(__instance) : null;
            if (noteObj != null)
            {
                noteObj.transform.localScale = __state.PrevNoteScale;
            }
        }

        static void HoldNoteCheckPrefix(HoldNote __instance, out NoteCheckScaleState __state)
        {
            NoteCheckPrefix(__instance, out __state);
            if (__state.Saved && _holdEndPointObjRef != null)
            {
                GameObject endObj = _holdEndPointObjRef(__instance);
                if (endObj != null)
                {
                    __state.RestoreEndPoint = true;
                    __state.PrevEndPointScale = endObj.transform.localScale;
                }
            }
        }

        static void HoldNoteCheckFinalizer(HoldNote __instance, NoteCheckScaleState __state)
        {
            NoteCheckFinalizer(__instance, __state);
            if (!__state.RestoreEndPoint || __instance == null) return;
            if (_noteEndFlagRef != null && _noteEndFlagRef(__instance)) return;

            GameObject endObj = _holdEndPointObjRef != null ? _holdEndPointObjRef(__instance) : null;
            if (endObj != null)
            {
                endObj.transform.localScale = __state.PrevEndPointScale;
            }
        }

        static void BreakHoldNoteCheckPrefix(BreakHoldNote __instance, out NoteCheckScaleState __state)
        {
            NoteCheckPrefix(__instance, out __state);
            if (__state.Saved && _breakHoldEndPointObjRef != null)
            {
                GameObject endObj = _breakHoldEndPointObjRef(__instance);
                if (endObj != null)
                {
                    __state.RestoreEndPoint = true;
                    __state.PrevEndPointScale = endObj.transform.localScale;
                }
            }
        }

        static void BreakHoldNoteCheckFinalizer(BreakHoldNote __instance, NoteCheckScaleState __state)
        {
            NoteCheckFinalizer(__instance, __state);
            if (!__state.RestoreEndPoint || __instance == null) return;
            if (_noteEndFlagRef != null && _noteEndFlagRef(__instance)) return;

            GameObject endObj = _breakHoldEndPointObjRef != null ? _breakHoldEndPointObjRef(__instance) : null;
            if (endObj != null)
            {
                endObj.transform.localScale = __state.PrevEndPointScale;
            }
        }

        // --- AquaMai Option Select MOD Tab Card ---

        sealed class NoteRefreshRateSettingItem : IModSettingItem
        {
            readonly NoteRefreshRateFeature _feature;

            public NoteRefreshRateSettingItem(NoteRefreshRateFeature feature)
            {
                _feature = feature;
            }

            public int Sort { get { return OptionCardSort; } }
            public string Name { get { return "Note Refresh Rate"; } }

            public string Detail
            {
                get
                {
                    double minPersist = _feature.GetMinPersistedHz();
                    if (minPersist > 0.0)
                    {
                        return "Limit playfield note visual FPS.\nAudio & judgment stay native.\nBelow "
                            + FormatHz(minPersist) + " is session-only.";
                    }
                    return "Limit playfield note visual FPS.\nAudio & judgment stay native.";
                }
            }

            public string GetOptionValue(int player)
            {
                RefreshRateOption[] opts = _feature._options;
                if (opts == null || opts.Length == 0) return "Native";

                int ladderIdx = _feature.GetLadderIndex(player);
                RefreshRateOption opt = opts[ladderIdx];
                bool sessionOnly = !opt.IsNative
                    && !RefreshProfileStore.ShouldPersist(opt.TargetHzKey, _feature.GetMinPersistedHz());
                return opt.FormatLabel(sessionOnly);
            }

            public void AddOption(int player)
            {
                int ladderIdx = _feature.GetLadderIndex(player);
                if (ladderIdx > 0)
                {
                    _feature.SetLadderIndex(player, ladderIdx - 1);
                }
            }

            public void SubOption(int player)
            {
                RefreshRateOption[] opts = _feature._options;
                if (opts == null || opts.Length == 0) return;

                int ladderIdx = _feature.GetLadderIndex(player);
                if (ladderIdx + 1 < opts.Length)
                {
                    _feature.SetLadderIndex(player, ladderIdx + 1);
                }
            }

            public string GetSpriteFile(int player) { return OptionCardSprite; }
            public bool GetIsLeftButtonActive(int player) { return GetOptionValueIndex(player) > 0; }
            public bool GetIsRightButtonActive(int player) { return GetOptionValueIndex(player) < GetOptionMax(player) - 1; }

            public int GetOptionValueIndex(int player)
            {
                RefreshRateOption[] opts = _feature._options;
                if (opts == null || opts.Length == 0) return 0;
                int ladderIdx = _feature.GetLadderIndex(player);
                return (opts.Length - 1) - ladderIdx;
            }

            public int GetOptionMax(int player)
            {
                RefreshRateOption[] opts = _feature._options;
                return (opts != null && opts.Length > 0) ? opts.Length : 1;
            }
        }
    }
}
