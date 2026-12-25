using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using HarmonyLib;
using MAI2.Util;
using Manager;
using MelonLoader;
using MelonLoader.Utils;
using Monitor;
using NoteRefreshRate.Core;
using UnityEngine;

namespace NoteRefreshRate
{
    public sealed class NoteRefreshRateMod : MelonMod
    {
        const string ModCategoryName = "NoteRefreshRate";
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

        static NoteRefreshRateMod _instance;

        MelonPreferences_Category _prefs;
        MelonPreferences_Entry<bool> _enableMod;
        MelonPreferences_Entry<float> _minPersistedHz;
        MelonPreferences_Entry<float> _defaultTargetHz1P;
        MelonPreferences_Entry<float> _defaultTargetHz2P;
        MelonPreferences_Entry<float> _overrideNominalDisplayHz;

        readonly RefreshProfileStore _profileStore = new RefreshProfileStore();
        readonly VisualClockThrottler _throttler = new VisualClockThrottler();
        readonly SlotState[] _slots = new SlotState[VisualClockThrottler.SideCount];

        FrameRateEstimator _fpsEstimator;
        RefreshRateOption[] _options;
        double _optionsNominalHz;
        string _profilesPath;
        bool _aquaMaiRegistered;
        bool _localePatched;

        // Cached fast field accessors for scale-freezing during NoteCheck on hold frames.
        static AccessTools.FieldRef<NoteBase, bool> _noteEndFlagRef;
        static AccessTools.FieldRef<NoteBase, GameObject> _noteObjRef;
        static AccessTools.FieldRef<HoldNote, GameObject> _holdEndPointObjRef;
        static AccessTools.FieldRef<BreakHoldNote, GameObject> _breakHoldEndPointObjRef;

        // Thread-static visual clock override state (100% disjoint from PrecisionInput's Judge* scope).
        [ThreadStatic] static int _visualOverrideDepth;
        [ThreadStatic] static float _visualOverrideMsec;
        [ThreadStatic] static bool _visualOverrideSuspended;
        [ThreadStatic] static bool _starRotateOverrideActive;
        [ThreadStatic] static float _starRotateFrameAdd;

        public override void OnInitializeMelon()
        {
            _instance = this;

            _prefs = MelonPreferences.CreateCategory(ModCategoryName, "Note Refresh Rate");
            _enableMod = _prefs.CreateEntry(
                "EnableMod",
                true,
                "Enable Note Refresh Rate",
                "Master switch for per-player playfield note visual refresh rate limiting.");
            _minPersistedHz = _prefs.CreateEntry(
                "MinPersistedHz",
                30f,
                "Min Persisted Hz",
                "Selections below this Hz stay session-only and are not saved to player profiles (0 = persist all).");
            _defaultTargetHz1P = _prefs.CreateEntry(
                "DefaultTargetHz1P",
                0f,
                "Default 1P Target Hz",
                "Fallback 1P target Hz for guests or when AquaMai MOD tab is unavailable (0 = Native).");
            _defaultTargetHz2P = _prefs.CreateEntry(
                "DefaultTargetHz2P",
                0f,
                "Default 2P Target Hz",
                "Fallback 2P target Hz for guests or when AquaMai MOD tab is unavailable (0 = Native).");
            _overrideNominalDisplayHz = _prefs.CreateEntry(
                "OverrideNominalDisplayHz",
                0f,
                "Override Display Hz",
                "Force a specific nominal display FPS instead of auto-detecting (0 = auto-detect).");

            _profilesPath = Path.Combine(
                Path.Combine(MelonEnvironment.UserDataDirectory, ModCategoryName),
                "profiles.txt");
            LoadProfilesSafe();

            double initialHz = GetInitialDisplayHz();
            _fpsEstimator = new FrameRateEstimator(initialHz);
            RebuildOptions(initialHz);

            _slots[0].TargetHz = SanitizeTargetHz(_defaultTargetHz1P.Value);
            _slots[1].TargetHz = SanitizeTargetHz(_defaultTargetHz2P.Value);
            ApplySideStrides();

            InitFieldAccessors();
            InstallPatches();

            TryRegisterAquaMaiSetting(false);

            LoggerInstance.Msg(
                "Initialized (detected base=" + FormatHz(_optionsNominalHz)
                + ", options=" + _options.Length
                + ", persistedProfiles=" + _profileStore.Count
                + ", minPersistedHz=" + FormatHz(GetMinPersistedHz()) + ").");
        }

        public override void OnLateInitializeMelon()
        {
            if (!_aquaMaiRegistered)
            {
                TryRegisterAquaMaiSetting(true);
            }
            if (!_localePatched)
            {
                TryPatchAquaMaiModTabLabel();
            }
        }

        public override void OnDeinitializeMelon()
        {
            _visualOverrideDepth = 0;
            _visualOverrideSuspended = false;
            _starRotateOverrideActive = false;
            if (_instance == this)
            {
                _instance = null;
            }
        }

        public override void OnUpdate()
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
                    LoggerInstance.Msg(
                        "Display refresh rate updated to " + FormatHz(_optionsNominalHz)
                        + " (" + _options.Length + " options).");
                }
            }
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

        void LoadProfilesSafe()
        {
            try
            {
                _profileStore.LoadFile(_profilesPath);
            }
            catch (Exception ex)
            {
                LoggerInstance.Warning("Failed to load player profiles from " + _profilesPath + ": " + ex.Message);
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
                LoggerInstance.Warning("Failed to save player profiles to " + _profilesPath + ": " + ex.Message);
            }
        }

        void SyncSlotWithUserData(int player)
        {
            if (player < 0 || player >= VisualClockThrottler.SideCount) return;

            bool isEntry = false;
            bool isGuest = true;
            ulong userId = 0UL;

            try
            {
                UserDataManager udm = Singleton<UserDataManager>.Instance;
                if (udm != null)
                {
                    UserData ud = udm.GetUserData(player);
                    if (ud != null)
                    {
                        isEntry = ud.IsEntry;
                        isGuest = ud.IsGuest();
                        if (!isGuest && ud.Detail != null)
                        {
                            userId = ud.Detail.UserID;
                        }
                    }
                }
            }
            catch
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
            if (_enableMod == null || !_enableMod.Value || _options == null || _options.Length == 0)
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

            if (_enableMod != null && _enableMod.Value && _throttler.IsAnyThrottled())
            {
                LoggerInstance.Msg(
                    "Song start: 1P=" + DescribeActiveSide(0)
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

        void TryRegisterAquaMaiSetting(bool logIfMissing)
        {
            if (_aquaMaiRegistered) return;
            var item = new NoteRefreshRateSettingItem(this);
            if (AquaMaiSettingsBridge.TryRegister(item, msg => LoggerInstance.Warning(msg)))
            {
                _aquaMaiRegistered = true;
                LoggerInstance.Msg("Registered 'Note Refresh Rate' card in AquaMai Option Select MOD tab.");
                TryPatchAquaMaiModTabLabel();
            }
            else if (logIfMissing)
            {
                LoggerInstance.Msg(
                    "AquaMai GameSettingsManager not detected; running in standalone config mode (MelonPreferences.cfg).");
            }
        }

        void TryPatchAquaMaiModTabLabel()
        {
            if (_localePatched) return;
            try
            {
                System.Type localeType = AquaMaiSettingsBridge.FindType("AquaMai.Core.Resources.Locale");
                if (localeType == null) return;
                MethodInfo getter = AccessTools.PropertyGetter(localeType, "GameSettingsMod");
                if (getter == null) return;
                HarmonyInstance.Patch(
                    getter,
                    postfix: new HarmonyMethod(typeof(NoteRefreshRateMod), nameof(LocaleGameSettingsModPostfix)));
                _localePatched = true;
            }
            catch
            {
            }
        }

        static void LocaleGameSettingsModPostfix(ref string __result)
        {
            if (string.IsNullOrEmpty(__result))
            {
                __result = "MOD";
                return;
            }
            for (int i = 0; i < __result.Length; i++)
            {
                if (__result[i] > 127)
                {
                    __result = "MOD";
                    return;
                }
            }
        }

        static void InitFieldAccessors()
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
                if (_instance != null)
                {
                    _instance.LoggerInstance.Warning("Failed to bind note scale field accessors: " + ex.Message);
                }
            }
        }

        void InstallPatches()
        {
            int patched = 0;
            try
            {
                patched += PatchPostfix(typeof(global::Process.GameProcess), "OnStart", nameof(GameProcessOnStartPostfix));
                patched += PatchPostfix(typeof(global::Process.GameProcess), "OnRelease", nameof(GameProcessOnReleasePostfix));
                patched += PatchPostfix(typeof(NotesManager), "UpdateTimer", nameof(NotesManagerUpdateTimerPostfix));

                patched += PatchPrefix(typeof(NotesManager), "GetCurrentMsec", nameof(NotesManagerGetCurrentMsecPrefix));
                patched += PatchPrefix(typeof(GameManager), "GetGameFrameAdd", nameof(GameManagerGetGameFrameAddPrefix));

                // Moving playfield guidance visuals (NoteBase / Tap / Break / Hold / BreakHold / Star / BreakStar / Touch / TouchHold)
                patched += PatchScope(typeof(NoteBase), "GetNoteYPosition", nameof(NoteBaseVisualPrefix), nameof(VisualScopeFinalizer));
                patched += PatchScope(typeof(TouchNoteB), "GetNoteYPosition", nameof(NoteBaseVisualPrefix), nameof(VisualScopeFinalizer));
                patched += PatchScope(typeof(TouchHoldC), "GetHoldAmount", nameof(NoteBaseVisualPrefix), nameof(VisualScopeFinalizer));
                patched += PatchScope(typeof(HoldNote), "Execute", nameof(NoteBaseVisualPrefix), nameof(VisualScopeFinalizer));
                patched += PatchScope(typeof(BreakHoldNote), "Execute", nameof(NoteBaseVisualPrefix), nameof(VisualScopeFinalizer));

                // Slides & SlideFans (fade-in + guiding star motion along lane)
                patched += PatchScope(typeof(SlideRoot), "UpdateAlpha", nameof(SlideRootVisualPrefix), nameof(VisualScopeFinalizer));
                patched += PatchScope(typeof(SlideRoot), "MoveStarLane", nameof(SlideRootVisualPrefix), nameof(VisualScopeFinalizer));
                patched += PatchScope(typeof(SlideFan), "UpdateAlpha", nameof(SlideRootVisualPrefix), nameof(VisualScopeFinalizer));
                patched += PatchScope(typeof(SlideFan), "MoveStarLane", nameof(SlideRootVisualPrefix), nameof(VisualScopeFinalizer));

                // Measure bar guides
                patched += PatchScope(typeof(BarGuide), "CheckEnd", nameof(BarGuideVisualPrefix), nameof(VisualScopeFinalizer));

                // Star rotation speed (accumulated across skipped frames so spin rate stays exact)
                patched += PatchScope(typeof(StarNote), "Execute", nameof(StarRotatePrefix), nameof(StarRotateFinalizer));
                patched += PatchScope(typeof(BreakStarNote), "Execute", nameof(StarRotatePrefix), nameof(StarRotateFinalizer));

                // Judgment stays strictly at native real-time clock, while spawn-in localScale stays latched on hold frames
                patched += PatchScope(typeof(NoteBase), "NoteCheck", nameof(NoteCheckPrefix), nameof(NoteCheckFinalizer));
                patched += PatchScope(typeof(BreakNote), "NoteCheck", nameof(NoteCheckPrefix), nameof(NoteCheckFinalizer));
                patched += PatchScope(typeof(HoldNote), "NoteCheck", nameof(HoldNoteCheckPrefix), nameof(HoldNoteCheckFinalizer));
                patched += PatchScope(typeof(BreakHoldNote), "NoteCheck", nameof(BreakHoldNoteCheckPrefix), nameof(BreakHoldNoteCheckFinalizer));

                LoggerInstance.Msg("Installed " + patched + " Harmony hooks.");
            }
            catch (Exception ex)
            {
                LoggerInstance.Error("Patch installation failed; rolling back patches: " + ex);
                HarmonyInstance.UnpatchSelf();
            }
        }

        int PatchPrefix(System.Type targetType, string methodName, string prefixName)
        {
            MethodInfo m = AccessTools.Method(targetType, methodName, System.Type.EmptyTypes);
            if (m == null)
            {
                LoggerInstance.Warning("Skipping missing method: " + targetType.FullName + "." + methodName);
                return 0;
            }
            HarmonyInstance.Patch(
                m,
                prefix: new HarmonyMethod(typeof(NoteRefreshRateMod), prefixName));
            return 1;
        }

        int PatchPostfix(System.Type targetType, string methodName, string postfixName)
        {
            MethodInfo m = AccessTools.Method(targetType, methodName, System.Type.EmptyTypes);
            if (m == null)
            {
                LoggerInstance.Warning("Skipping missing method: " + targetType.FullName + "." + methodName);
                return 0;
            }
            HarmonyInstance.Patch(
                m,
                postfix: new HarmonyMethod(typeof(NoteRefreshRateMod), postfixName));
            return 1;
        }

        int PatchScope(System.Type targetType, string methodName, string prefixName, string finalizerName)
        {
            MethodInfo m = AccessTools.Method(targetType, methodName, System.Type.EmptyTypes);
            if (m == null)
            {
                LoggerInstance.Warning("Skipping missing method: " + targetType.FullName + "." + methodName);
                return 0;
            }
            HarmonyInstance.Patch(
                m,
                prefix: new HarmonyMethod(typeof(NoteRefreshRateMod), prefixName),
                finalizer: new HarmonyMethod(typeof(NoteRefreshRateMod), finalizerName));
            return 1;
        }

        // --- Harmony Hooks ---

        static void GameProcessOnStartPostfix()
        {
            NoteRefreshRateMod mod = _instance;
            if (mod != null) mod.OnSongStart();
        }

        static void GameProcessOnReleasePostfix()
        {
            NoteRefreshRateMod mod = _instance;
            if (mod != null) mod.OnSongEnd();
        }

        static void NotesManagerUpdateTimerPostfix()
        {
            NoteRefreshRateMod mod = _instance;
            if (mod == null || mod._enableMod == null || !mod._enableMod.Value) return;
            if (!GameManager.IsInGame) return;

            // Read the real un-overridden chart clock and native GameFrameAdd once per frame.
            int savedDepth = _visualOverrideDepth;
            bool savedStar = _starRotateOverrideActive;
            _visualOverrideDepth = 0;
            _starRotateOverrideActive = false;
            try
            {
                float realMsec = NotesManager.GetCurrentMsec();
                float frameAdd = GameManager.GetGameFrameAdd();
                mod._throttler.OnFrameAdvance(realMsec, frameAdd);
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
            NoteRefreshRateMod mod = _instance;
            if (mod == null || mod._enableMod == null || !mod._enableMod.Value) return;

            float latched;
            if (!mod._throttler.TryGetLatchedMsec(side, out latched)) return;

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
            NoteRefreshRateMod mod = _instance;
            if (__instance == null || mod == null || mod._enableMod == null || !mod._enableMod.Value) return;

            float frameAdd;
            if (!mod._throttler.TryGetStarFrameAdd(__instance.MonitorId, out frameAdd)) return;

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

            NoteRefreshRateMod mod = _instance;
            if (__instance == null || mod == null || mod._enableMod == null || !mod._enableMod.Value) return;
            int side = __instance.MonitorId;
            if (!mod._throttler.IsSideThrottled(side) || mod._throttler.IsUpdateFrame(side)) return;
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
            readonly NoteRefreshRateMod _mod;

            public NoteRefreshRateSettingItem(NoteRefreshRateMod mod)
            {
                _mod = mod;
            }

            public int Sort { get { return OptionCardSort; } }
            public string Name { get { return "Note Refresh Rate"; } }

            public string Detail
            {
                get
                {
                    double minPersist = _mod.GetMinPersistedHz();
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
                RefreshRateOption[] opts = _mod._options;
                if (opts == null || opts.Length == 0) return "Native";

                int ladderIdx = _mod.GetLadderIndex(player);
                RefreshRateOption opt = opts[ladderIdx];
                bool sessionOnly = !opt.IsNative
                    && !RefreshProfileStore.ShouldPersist(opt.TargetHzKey, _mod.GetMinPersistedHz());
                return opt.FormatLabel(sessionOnly);
            }

            // UI order: lowest Hz on the left (index 0) -> Native on the right (max - 1).
            public void AddOption(int player)
            {
                int ladderIdx = _mod.GetLadderIndex(player);
                if (ladderIdx > 0)
                {
                    _mod.SetLadderIndex(player, ladderIdx - 1);
                }
            }

            public void SubOption(int player)
            {
                RefreshRateOption[] opts = _mod._options;
                if (opts == null || opts.Length == 0) return;

                int ladderIdx = _mod.GetLadderIndex(player);
                if (ladderIdx + 1 < opts.Length)
                {
                    _mod.SetLadderIndex(player, ladderIdx + 1);
                }
            }

            public string GetSpriteFile(int player)
            {
                return OptionCardSprite;
            }

            public bool GetIsLeftButtonActive(int player)
            {
                return GetOptionValueIndex(player) > 0;
            }

            public bool GetIsRightButtonActive(int player)
            {
                return GetOptionValueIndex(player) < GetOptionMax(player) - 1;
            }

            public int GetOptionValueIndex(int player)
            {
                RefreshRateOption[] opts = _mod._options;
                if (opts == null || opts.Length == 0) return 0;
                int ladderIdx = _mod.GetLadderIndex(player);
                return (opts.Length - 1) - ladderIdx;
            }

            public int GetOptionMax(int player)
            {
                RefreshRateOption[] opts = _mod._options;
                return (opts != null && opts.Length > 0) ? opts.Length : 1;
            }
        }
    }
}
