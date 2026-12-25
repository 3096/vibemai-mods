using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using DB;
using HarmonyLib;
using IO;
using Manager;
using MelonLoader;
using Monitor;
using PrecisionTiming.Core;
using UnityEngine;

namespace PrecisionTiming
{
    // Sub-millisecond input timestamping for locked 60 FPS judgment.
    //
    // Captures rising-edge timestamps against a monotonic QPC anchor updated
    // in NotesManager.UpdateTimer() postfix on three async input paths:
    //   1) AquaMai AdxHidInput (HidRawIO.Read + InputLatch.Update) -> ADX / NPro USB HID (1P & 2P)
    //   2) IO.NewTouchPanel (GetSwitchData)                        -> Serial COM3/COM4 touch panel
    //   3) Win32 Raw Input (WM_INPUT thread)                       -> Keyboard (DebugInput / KeyMap)
    //
    // Never synthesizes or suppresses inputs; only supplies exact arrival times
    // to NoteBase.Judge / HoldNote.JudgeHoldHead / BreakHoldNote.JudgeHoldHead /
    // TouchNoteB.Judge / TouchHoldC.JudgeHoldHead via a thread-local override of
    // NotesManager.GetCurrentMsec().
    internal static class PrecisionInput
    {
        static readonly InputTimestampTracker tracker = new InputTimestampTracker();

        static bool enabled = true;
        static float userOffsetMs;
        static HarmonyLib.Harmony harmony;

        [ThreadStatic] static bool overrideActive;
        [ThreadStatic] static float overrideMsec;
        static readonly InputTimestampSource[] lastHitSource = new InputTimestampSource[2];

        static readonly object clockGate = new object();
        static bool anchorValid;
        static float anchorSongMsec;
        static float prevAnchorSongMsec;
        static long anchorHostTicks;
        static float anchorSpeed = 1f;
        static int stalledFrames;
        static FieldInfo practiceSpeedField;

        static FieldInfo notesIsPlayingField;
        static FieldInfo inputGameButtonDownField;
        static FieldInfo inputGamePanelDownField;
        static FieldInfo noteMonitorIndexField;
        static PropertyInfo noteButtonIdProp;
        static FieldInfo touchNoteAreaField;
        static FieldInfo tpMonitorIndexField;
        static FieldInfo tpLastPanelDataField;

        static readonly ulong[] prevSerialTouch = new ulong[2];
        static bool serialTouchHooked;

        static bool aquaMaiChecked;
        static bool aquaMaiHooked;
        static int aquaMaiAttempts;
        static object adxBtnLatch0;
        static object adxBtnLatch1;
        static object adxTouchLatch0;
        static object adxTouchLatch1;
        static FieldInfo adxControllerArrayField;
        static FieldInfo adxUseNoronArrayField;
        static int[] adxButtonBitMap = new int[] { 5, 4, 3, 2, 9, 8, 7, 6 };
        static FieldInfo adxTdEnabledField;
        static FieldInfo adxTdArrayField;
        static readonly ulong[] prevLatchState = new ulong[4];
        static readonly object latchGate = new object();

        static Thread rawThread;
        static volatile bool rawStopRequested;
        static volatile bool rawActive;
        static volatile uint rawThreadId;
        static WndProcDelegate rawWndProcPin;
        static readonly byte[] rawBuf = new byte[128];
        static readonly bool[] rawVkDown = new bool[256];
        static readonly int[] vkToSideBtn = new int[256];
        static readonly object vkMapLock = new object();
        static bool keyMapLoaded;

        public static bool Enabled { get { return enabled; } }

        public static void Configure(bool isEnabled, float inputOffsetMs)
        {
            enabled = isEnabled;
            userOffsetMs = inputOffsetMs;
        }

        public static void SetEnabled(bool on)
        {
            if (enabled == on) return;
            enabled = on;
            Reset();
        }

        public static InputTimestampSource ConsumeLastHitSource(int side)
        {
            if (side < 0 || side > 1) return InputTimestampSource.None;
            InputTimestampSource s = lastHitSource[side];
            lastHitSource[side] = InputTimestampSource.None;
            return s;
        }

        public static void Reset()
        {
            tracker.Reset();
            lastHitSource[0] = InputTimestampSource.None;
            lastHitSource[1] = InputTimestampSource.None;
            lock (clockGate)
            {
                anchorValid = false;
                anchorSongMsec = 0f;
                prevAnchorSongMsec = -1f;
                anchorHostTicks = 0L;
                anchorSpeed = 1f;
                stalledFrames = 0;
            }
            overrideActive = false;
        }

        public static string StatusSummary()
        {
            return (enabled ? "on" : "off")
                + " (ADX HID: " + (aquaMaiHooked ? "hooked" : "n/a")
                + ", SerialTouch: " + (serialTouchHooked ? "hooked" : "n/a")
                + ", RawKB: " + (rawActive ? "active" : "starting")
                + ", offset=" + (userOffsetMs >= 0f ? "+" : "") + userOffsetMs.ToString("F1") + "ms)";
        }

        public static void Install(HarmonyLib.Harmony h)
        {
            harmony = h;
            CacheReflection();

            var getCurMsec = AccessTools.Method(typeof(NotesManager), "GetCurrentMsec");
            if (getCurMsec != null)
            {
                h.Patch(getCurMsec, prefix: new HarmonyMethod(typeof(PrecisionInput), "GetCurrentMsecPrefix"));
            }
            var updateTimer = AccessTools.Method(typeof(NotesManager), "UpdateTimer");
            if (updateTimer != null)
            {
                h.Patch(updateTimer, postfix: new HarmonyMethod(typeof(PrecisionInput), "UpdateTimerPost"));
            }

            var updateAmInput = AccessTools.Method(typeof(InputManager), "UpdateAmInput");
            if (updateAmInput != null)
            {
                h.Patch(updateAmInput, postfix: new HarmonyMethod(typeof(PrecisionInput), "UpdateAmInputPost"));
            }

            var btnPre = new HarmonyMethod(typeof(PrecisionInput), "ButtonNoteJudgePre");
            var touchPre = new HarmonyMethod(typeof(PrecisionInput), "TouchNoteJudgePre");
            var fin = new HarmonyMethod(typeof(PrecisionInput), "JudgeFinalizer");

            PatchJudge(h, typeof(NoteBase), "Judge", btnPre, fin);
            PatchJudge(h, typeof(HoldNote), "JudgeHoldHead", btnPre, fin);
            PatchJudge(h, typeof(BreakHoldNote), "JudgeHoldHead", btnPre, fin);
            PatchJudge(h, typeof(TouchNoteB), "Judge", touchPre, fin);
            PatchJudge(h, typeof(TouchHoldC), "JudgeHoldHead", touchPre, fin);

            var getSwitchData = AccessTools.Method(typeof(NewTouchPanel), "GetSwitchData");
            if (getSwitchData != null && tpMonitorIndexField != null && tpLastPanelDataField != null)
            {
                h.Patch(getSwitchData, postfix: new HarmonyMethod(typeof(PrecisionInput), "NewTouchPanelSwitchDataPost"));
                serialTouchHooked = true;
            }

            TryHookAquaMai();

            ClearVkMap();
            StartRawKeyboardThread();
        }

        public static void Pump()
        {
            if (!aquaMaiChecked) TryHookAquaMai();
            if (!keyMapLoaded && MechaManager.IsInitialized)
            {
                RefreshKeyboardMap();
            }
        }

        public static void OnSongStart()
        {
            Reset();
            if (!aquaMaiChecked) TryHookAquaMai();
            RefreshKeyboardMap();
        }

        public static void Shutdown()
        {
            rawStopRequested = true;
            uint tid = rawThreadId;
            if (tid != 0)
            {
                try { PostThreadMessage(tid, WM_QUIT, IntPtr.Zero, IntPtr.Zero); } catch { }
            }
            if (rawThread != null && rawThread.IsAlive)
            {
                try { rawThread.Join(300); } catch { }
            }
            rawActive = false;
        }

        static void PatchJudge(HarmonyLib.Harmony h, System.Type t, string methodName, HarmonyMethod pre, HarmonyMethod fin)
        {
            var m = AccessTools.Method(t, methodName);
            if (m != null)
            {
                h.Patch(m, prefix: pre, finalizer: fin);
            }
        }

        static void CacheReflection()
        {
            notesIsPlayingField = AccessTools.Field(typeof(NotesManager), "_isPlaying");
            inputGameButtonDownField = AccessTools.Field(typeof(InputManager), "GameButtonDown");
            inputGamePanelDownField = AccessTools.Field(typeof(InputManager), "GamePanelDown");

            noteMonitorIndexField = AccessTools.Field(typeof(NoteBase), "MonitorIndex");
            noteButtonIdProp = AccessTools.Property(typeof(NoteBase), "ButtonId");
            touchNoteAreaField = AccessTools.Field(typeof(TouchNoteB), "TouchArea");

            tpMonitorIndexField = AccessTools.Field(typeof(NewTouchPanel), "_monitorIndex");
            tpLastPanelDataField = AccessTools.Field(typeof(NewTouchPanel), "_lastPanelData");
        }

        public static void UpdateTimerPost()
        {
            PrecisionTimingMod.OnBeforeUpdateTimerAnchor();
            try
            {
                bool playing = notesIsPlayingField != null && (bool)notesIsPlayingField.GetValue(null);
                long nowTicks = Stopwatch.GetTimestamp();
                float curMsec = NotesManager.GetCurrentMsec();
                float spd = ReadPracticeSpeed();

                lock (clockGate)
                {
                    if (!playing)
                    {
                        anchorValid = false;
                        stalledFrames = 0;
                        return;
                    }
                    if (anchorValid && curMsec == prevAnchorSongMsec) stalledFrames++;
                    else stalledFrames = 0;
                    prevAnchorSongMsec = curMsec;
                    anchorSongMsec = curMsec;
                    anchorHostTicks = nowTicks;
                    anchorSpeed = (stalledFrames >= 2) ? 0f : spd;
                    anchorValid = true;
                }
            }
            catch { }
        }

        static float ReadPracticeSpeed()
        {
            try
            {
                if (practiceSpeedField != null)
                {
                    float s = (float)practiceSpeedField.GetValue(null);
                    if (s > 0.05f && s < 4.0f) return s;
                }
            }
            catch { }
            return 1f;
        }

        static bool TryReadLiveSongMsec(out float songMsec)
        {
            songMsec = 0f;
            long nowTicks = Stopwatch.GetTimestamp();
            lock (clockGate)
            {
                if (!anchorValid) return false;
                double dtMs = (double)(nowTicks - anchorHostTicks) * 1000.0 / (double)Stopwatch.Frequency;
                if (dtMs < -5.0 || dtMs > 250.0) return false;
                songMsec = anchorSongMsec + (float)(dtMs * (double)anchorSpeed);
                return true;
            }
        }

        public static bool GetCurrentMsecPrefix(ref float __result)
        {
            if (!overrideActive) return true;
            __result = overrideMsec;
            return false;
        }

        public static void UpdateAmInputPost()
        {
            if (!enabled) return;
            float nowMsec;
            if (!TryReadLiveSongMsec(out nowMsec)) return;
            try
            {
                bool[,,] btnDown = (bool[,,])inputGameButtonDownField.GetValue(null);
                bool[,,] pnlDown = (bool[,,])inputGamePanelDownField.GetValue(null);
                tracker.OnFrameShift(nowMsec, btnDown, pnlDown);
            }
            catch { }
        }

        public static void ButtonNoteJudgePre(object __instance)
        {
            overrideActive = false;
            if (!enabled || __instance == null) return;
            try
            {
                if (GameManager.IsAutoPlay()) return;
                int side = (int)noteMonitorIndexField.GetValue(__instance);
                int btn = (int)noteButtonIdProp.GetValue(__instance, null);
                if (side < 0 || side > 1 || btn < 0 || btn >= 8) return;
                lastHitSource[side] = InputTimestampSource.None;

                bool btnDown = InputManager.InGameButtonDown(side, (InputManager.ButtonSetting)btn);
                bool touchADown = InputManager.InGameTouchPanelAreaDown(side, (InputManager.ButtonSetting)btn);

                float eff;
                InputTimestampSource src;
                if (tracker.TryResolveButtonNote(side, btn, btnDown, touchADown, userOffsetMs, out eff, out src))
                {
                    float frameMsec = NotesManager.GetCurrentMsec();
                    if (Math.Abs(eff - frameMsec) <= 80f)
                    {
                        overrideMsec = eff;
                        overrideActive = true;
                        lastHitSource[side] = src;
                    }
                }
            }
            catch
            {
                overrideActive = false;
            }
        }

        public static void TouchNoteJudgePre(object __instance)
        {
            overrideActive = false;
            if (!enabled || __instance == null) return;
            try
            {
                if (GameManager.IsAutoPlay()) return;
                int side = (int)noteMonitorIndexField.GetValue(__instance);
                int btn = (int)noteButtonIdProp.GetValue(__instance, null);
                if (side < 0 || side > 1) return;
                lastHitSource[side] = InputTimestampSource.None;

                TouchSensorType sensorType = (TouchSensorType)touchNoteAreaField.GetValue(__instance);
                int area = -1;
                bool isAreaC = false;
                if (sensorType == TouchSensorType.A) area = btn;
                else if (sensorType == TouchSensorType.B) area = 8 + btn;
                else if (sensorType == TouchSensorType.C) isAreaC = true;
                else if (sensorType == TouchSensorType.D) area = 18 + btn;
                else if (sensorType == TouchSensorType.E) area = 26 + btn;
                else return;

                float eff;
                InputTimestampSource src;
                if (tracker.TryResolveTouchNote(side, area, isAreaC, userOffsetMs, out eff, out src))
                {
                    float frameMsec = NotesManager.GetCurrentMsec();
                    if (Math.Abs(eff - frameMsec) <= 80f)
                    {
                        overrideMsec = eff;
                        overrideActive = true;
                        lastHitSource[side] = src;
                    }
                }
            }
            catch
            {
                overrideActive = false;
            }
        }

        public static Exception JudgeFinalizer(Exception __exception)
        {
            overrideActive = false;
            return __exception;
        }

        public static void NewTouchPanelSwitchDataPost(object __instance)
        {
            if (!enabled || __instance == null) return;
            try
            {
                int side = (int)(uint)tpMonitorIndexField.GetValue(__instance);
                if (side < 0 || side > 1) return;
                ulong data = (ulong)tpLastPanelDataField.GetValue(__instance);
                ulong prev = prevSerialTouch[side];
                prevSerialTouch[side] = data;
                ulong rising = data & ~prev;
                if (rising == 0UL) return;

                float songMsec;
                if (!TryReadLiveSongMsec(out songMsec)) return;
                float stamped = songMsec + ReadAdxTouchDelayMs(side);
                for (int a = 0; a < InputTimestampTracker.TouchAreaCount; a++)
                {
                    if ((rising & (1UL << a)) != 0UL)
                    {
                        tracker.RecordTouchEdge(side, a, stamped, InputTimestampSource.SerialTouch);
                    }
                }
            }
            catch { }
        }

        static float ReadAdxTouchDelayMs(int side)
        {
            try
            {
                if (adxTdEnabledField == null || adxTdArrayField == null) return 0f;
                if (!(bool)adxTdEnabledField.GetValue(null)) return 0f;
                double[] arr = (double[])adxTdArrayField.GetValue(null);
                if (arr != null && side >= 0 && side < arr.Length && arr[side] > 0.0)
                    return (float)arr[side];
            }
            catch { }
            return 0f;
        }

        static void TryHookAquaMai()
        {
            if (aquaMaiHooked || harmony == null) return;
            aquaMaiAttempts++;
            try
            {
                Assembly modsAsm = null;
                Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < loaded.Length; i++)
                {
                    if (loaded[i].GetName().Name == "AquaMai.Mods") { modsAsm = loaded[i]; break; }
                }
                if (modsAsm == null)
                {
                    if (aquaMaiAttempts > 300) aquaMaiChecked = true;
                    return;
                }

                aquaMaiChecked = true;
                System.Type practiceType = modsAsm.GetType("AquaMai.Mods.UX.PracticeMode.PracticeMode");
                if (practiceType != null) practiceSpeedField = AccessTools.Field(practiceType, "speed");

                System.Type adxType = modsAsm.GetType("AquaMai.Mods.GameSystem.AdxHidInput.AdxHidInput");
                System.Type latchType = modsAsm.GetType("AquaMai.Mods.GameSystem.InputLatch");
                System.Type hidRawIoType = modsAsm.GetType("AquaMai.Mods.GameSystem.Lib.HidRawIO");
                if (adxType == null || latchType == null) return;

                FieldInfo inputLatchField = AccessTools.Field(adxType, "inputLatch");
                FieldInfo touchLatchField = AccessTools.Field(adxType, "touchLatch");
                FieldInfo btnMapField = AccessTools.Field(adxType, "buttonBitMap");
                adxControllerArrayField = AccessTools.Field(adxType, "adxController");
                adxUseNoronArrayField = AccessTools.Field(adxType, "useNoronDxProtocol");
                adxTdEnabledField = AccessTools.Field(adxType, "tdEnabled");
                adxTdArrayField = AccessTools.Field(adxType, "td");

                if (inputLatchField != null)
                {
                    Array arr = inputLatchField.GetValue(null) as Array;
                    if (arr != null && arr.Length >= 2)
                    {
                        adxBtnLatch0 = arr.GetValue(0);
                        adxBtnLatch1 = arr.GetValue(1);
                    }
                }
                if (touchLatchField != null)
                {
                    Array arr = touchLatchField.GetValue(null) as Array;
                    if (arr != null && arr.Length >= 2)
                    {
                        adxTouchLatch0 = arr.GetValue(0);
                        adxTouchLatch1 = arr.GetValue(1);
                    }
                }
                if (btnMapField != null)
                {
                    int[] map = btnMapField.GetValue(null) as int[];
                    if (map != null && map.Length == 8) adxButtonBitMap = map;
                }

                if (adxBtnLatch0 == null && adxBtnLatch1 == null && adxTouchLatch0 == null && adxTouchLatch1 == null)
                    return;

                bool hookedAny = false;
                if (hidRawIoType != null)
                {
                    MethodInfo readMethod = AccessTools.Method(hidRawIoType, "Read");
                    if (readMethod != null)
                    {
                        harmony.Patch(readMethod, postfix: new HarmonyMethod(typeof(PrecisionInput), "HidRawIoReadPost"));
                        hookedAny = true;
                    }
                }
                MethodInfo updateMethod = AccessTools.Method(latchType, "Update", new System.Type[] { typeof(ulong) });
                MethodInfo clearMethod = AccessTools.Method(latchType, "Clear");
                if (updateMethod != null)
                {
                    harmony.Patch(updateMethod, prefix: new HarmonyMethod(typeof(PrecisionInput), "InputLatchUpdatePre"));
                    if (clearMethod != null)
                        harmony.Patch(clearMethod, postfix: new HarmonyMethod(typeof(PrecisionInput), "InputLatchClearPost"));
                    hookedAny = true;
                }
                if (hookedAny)
                {
                    aquaMaiHooked = true;
                    MelonLogger.Msg("[PrecisionTiming] Hooked AquaMai AdxHidInput (HidRawIO.Read + InputLatch.Update).");
                }
            }
            catch (Exception e)
            {
                aquaMaiChecked = true;
                MelonLogger.Msg("[PrecisionTiming] AquaMai AdxHidInput hook skipped: " + e.Message);
            }
        }

        static int LatchSlot(object instance)
        {
            if (object.ReferenceEquals(instance, adxBtnLatch0)) return 0;
            if (object.ReferenceEquals(instance, adxBtnLatch1)) return 1;
            if (object.ReferenceEquals(instance, adxTouchLatch0)) return 2;
            if (object.ReferenceEquals(instance, adxTouchLatch1)) return 3;
            return -1;
        }

        public static void HidRawIoReadPost(object device, byte[] buffer, int bytesRead, bool __result)
        {
            if (!__result || !enabled || device == null || buffer == null || bytesRead <= 0) return;
            try
            {
                if (adxControllerArrayField == null) return;
                Array ctrls = adxControllerArrayField.GetValue(null) as Array;
                if (ctrls == null || ctrls.Length < 2) return;
                int p = -1;
                if (object.ReferenceEquals(device, ctrls.GetValue(0))) p = 0;
                else if (object.ReferenceEquals(device, ctrls.GetValue(1))) p = 1;
                if (p < 0) return;

                bool isNoron = false;
                if (adxUseNoronArrayField != null)
                {
                    bool[] flags = adxUseNoronArrayField.GetValue(null) as bool[];
                    if (flags != null && p < flags.Length) isNoron = flags[p];
                }

                if (isNoron)
                {
                    if (bytesRead < 8) return;
                    int off = (bytesRead >= 9 && buffer[0] == 0) ? 1 : 0;
                    if (bytesRead < off + 8) return;
                    ulong touch = 0UL;
                    for (int i = 0; i < 6; i++) touch |= ((ulong)buffer[off + i]) << (i * 8);
                    ProcessAdxLatchBits(2 + p, touch & 0x3FFFFFFFFUL);

                    ulong btnBits = 0UL;
                    byte b = buffer[off + 6];
                    int[] map = adxButtonBitMap;
                    for (int j = 0; j < 8; j++)
                    {
                        if ((b & (1 << j)) != 0) btnBits |= (1UL << map[j]);
                    }
                    ProcessAdxLatchBits(p, btnBits);
                }
                else
                {
                    if (bytesRead <= 13) return;
                    ulong state = 0UL;
                    for (int i = 0; i < 14; i++)
                    {
                        if (buffer[i] == 1) state |= (1UL << i);
                    }
                    ProcessAdxLatchBits(p, state);
                }
            }
            catch { }
        }

        public static void InputLatchUpdatePre(object __instance, ulong state)
        {
            int slot = LatchSlot(__instance);
            if (slot < 0) return;
            ProcessAdxLatchBits(slot, state);
        }

        static void ProcessAdxLatchBits(int slot, ulong state)
        {
            ulong rising;
            lock (latchGate)
            {
                ulong prev = prevLatchState[slot];
                prevLatchState[slot] = state;
                rising = state & ~prev;
            }
            if (!enabled || rising == 0UL) return;

            float songMsec;
            if (!TryReadLiveSongMsec(out songMsec)) return;

            if (slot <= 1)
            {
                int side = slot;
                int[] map = adxButtonBitMap;
                for (int b = 0; b < 8; b++)
                {
                    if ((rising & (1UL << map[b])) != 0UL)
                    {
                        tracker.RecordButtonEdge(side, b, songMsec, InputTimestampSource.AdxHid);
                    }
                }
            }
            else
            {
                int side = slot - 2;
                for (int a = 0; a < InputTimestampTracker.TouchAreaCount; a++)
                {
                    if ((rising & (1UL << a)) != 0UL)
                    {
                        tracker.RecordTouchEdge(side, a, songMsec, InputTimestampSource.AdxHid);
                    }
                }
            }
        }

        public static void InputLatchClearPost(object __instance)
        {
            int slot = LatchSlot(__instance);
            if (slot >= 0)
            {
                lock (latchGate) { prevLatchState[slot] = 0UL; }
            }
        }

        static void ClearVkMap()
        {
            lock (vkMapLock)
            {
                for (int i = 0; i < vkToSideBtn.Length; i++) vkToSideBtn[i] = -1;
            }
        }

        static void RefreshKeyboardMap()
        {
            try
            {
                int[] next = new int[256];
                for (int i = 0; i < next.Length; i++) next[i] = -1;
                int mapped = 0;
                for (int side = 0; side < 2; side++)
                {
                    for (int btn = 0; btn < 8; btn++)
                    {
                        JvsButtonID jvsId = InputManager.InputPlayerTable[side, btn];
                        KeyCode kc = (KeyCode)jvsId.GetSubstituteKey().GetValue();
                        int vk = UnityKeyCodeToVk(kc);
                        if (vk > 0 && vk < next.Length)
                        {
                            next[vk] = side * 8 + btn;
                            mapped++;
                        }
                    }
                }
                lock (vkMapLock) { Array.Copy(next, vkToSideBtn, next.Length); }
                keyMapLoaded = mapped > 0;
            }
            catch { }
        }

        public static int UnityKeyCodeToVk(KeyCode kc)
        {
            if (kc >= KeyCode.A && kc <= KeyCode.Z) return 0x41 + (int)(kc - KeyCode.A);
            if (kc >= KeyCode.Alpha0 && kc <= KeyCode.Alpha9) return 0x30 + (int)(kc - KeyCode.Alpha0);
            if (kc >= KeyCode.Keypad0 && kc <= KeyCode.Keypad9) return 0x60 + (int)(kc - KeyCode.Keypad0);
            if (kc >= KeyCode.F1 && kc <= KeyCode.F12) return 0x70 + (int)(kc - KeyCode.F1);
            switch (kc)
            {
                case KeyCode.Space: return 0x20;
                case KeyCode.Return: return 0x0D;
                case KeyCode.Tab: return 0x09;
                case KeyCode.Backspace: return 0x08;
                case KeyCode.Semicolon: return 0xBA;
                case KeyCode.Equals: return 0xBB;
                case KeyCode.Comma: return 0xBC;
                case KeyCode.Minus: return 0xBD;
                case KeyCode.Period: return 0xBE;
                case KeyCode.Slash: return 0xBF;
                case KeyCode.BackQuote: return 0xC0;
                case KeyCode.LeftBracket: return 0xDB;
                case KeyCode.Backslash: return 0xDC;
                case KeyCode.RightBracket: return 0xDD;
                case KeyCode.Quote: return 0xDE;
                case KeyCode.LeftArrow: return 0x25;
                case KeyCode.UpArrow: return 0x26;
                case KeyCode.RightArrow: return 0x27;
                case KeyCode.DownArrow: return 0x28;
                case KeyCode.KeypadMultiply: return 0x6A;
                case KeyCode.KeypadPlus: return 0x6B;
                case KeyCode.KeypadMinus: return 0x6D;
                case KeyCode.KeypadPeriod: return 0x6E;
                case KeyCode.KeypadDivide: return 0x6F;
                default: return -1;
            }
        }

        static void StartRawKeyboardThread()
        {
            rawStopRequested = false;
            rawThread = new Thread(RawKeyboardThreadMain);
            rawThread.IsBackground = true;
            rawThread.Name = "PrecisionTiming.RawInput";
            rawThread.Priority = System.Threading.ThreadPriority.AboveNormal;
            rawThread.Start();
        }

        static void RawKeyboardThreadMain()
        {
            rawThreadId = GetCurrentThreadId();
            IntPtr hwnd = IntPtr.Zero;
            string className = "PT_RawKB_" + System.Diagnostics.Process.GetCurrentProcess().Id + "_" + rawThreadId;
            try
            {
                rawWndProcPin = new WndProcDelegate(RawWndProc);
                WNDCLASSEX wc = new WNDCLASSEX();
                wc.cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEX));
                wc.lpfnWndProc = rawWndProcPin;
                wc.hInstance = GetModuleHandle(null);
                wc.lpszClassName = className;
                if (RegisterClassEx(ref wc) == 0) return;

                hwnd = CreateWindowEx(0, className, "", 0, 0, 0, 0, 0, new IntPtr(-3), IntPtr.Zero, wc.hInstance, IntPtr.Zero);
                if (hwnd == IntPtr.Zero) return;

                RAWINPUTDEVICE[] rid = new RAWINPUTDEVICE[1];
                rid[0].usUsagePage = 0x01;
                rid[0].usUsage = 0x06;
                rid[0].dwFlags = RIDEV_INPUTSINK;
                rid[0].hwndTarget = hwnd;
                if (!RegisterRawInputDevices(rid, 1, (uint)Marshal.SizeOf(typeof(RAWINPUTDEVICE))))
                    return;

                rawActive = true;
                MSG msg;
                while (!rawStopRequested && GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }
            }
            catch { }
            finally
            {
                rawActive = false;
                if (hwnd != IntPtr.Zero)
                {
                    try { DestroyWindow(hwnd); } catch { }
                }
                try { UnregisterClass(className, GetModuleHandle(null)); } catch { }
            }
        }

        static IntPtr RawWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == WM_INPUT && enabled) HandleRawInput(lParam);
            return DefWindowProc(hwnd, msg, wParam, lParam);
        }

        static void HandleRawInput(IntPtr hRawInput)
        {
            uint headerSize = (uint)Marshal.SizeOf(typeof(RAWINPUTHEADER));
            uint size = (uint)rawBuf.Length;
            uint res = GetRawInputData(hRawInput, RID_INPUT, rawBuf, ref size, headerSize);
            if (res == 0xFFFFFFFFu || res < headerSize + 8) return;

            uint dwType = BitConverter.ToUInt32(rawBuf, 0);
            if (dwType != RIM_TYPEKEYBOARD) return;

            ushort flags = BitConverter.ToUInt16(rawBuf, (int)headerSize + 2);
            ushort vkey = BitConverter.ToUInt16(rawBuf, (int)headerSize + 6);
            if (vkey >= 256) return;

            bool isBreak = (flags & RI_KEY_BREAK) != 0;
            if (isBreak)
            {
                rawVkDown[vkey] = false;
                return;
            }
            if (rawVkDown[vkey]) return;
            rawVkDown[vkey] = true;

            int mapped;
            lock (vkMapLock) { mapped = vkToSideBtn[vkey]; }
            if (mapped < 0) return;

            float songMsec;
            if (!TryReadLiveSongMsec(out songMsec)) return;
            tracker.RecordButtonEdge(mapped / 8, mapped % 8, songMsec, InputTimestampSource.RawKeyboard);
        }

        const uint WM_INPUT = 0x00FF;
        const uint WM_QUIT = 0x0012;
        const uint RID_INPUT = 0x10000003;
        const uint RIM_TYPEKEYBOARD = 1;
        const uint RIDEV_INPUTSINK = 0x00000100;
        const ushort RI_KEY_BREAK = 0x0001;

        delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WNDCLASSEX
        {
            public uint cbSize;
            public uint style;
            public WndProcDelegate lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct RAWINPUTDEVICE
        {
            public ushort usUsagePage;
            public ushort usUsage;
            public uint dwFlags;
            public IntPtr hwndTarget;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct RAWINPUTHEADER
        {
            public uint dwType;
            public uint dwSize;
            public IntPtr hDevice;
            public IntPtr wParam;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int ptX;
            public int ptY;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool UnregisterClass(string lpClassName, IntPtr hInstance);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateWindowEx(
            uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
            int x, int y, int nWidth, int nHeight,
            IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

        [DllImport("user32.dll")]
        static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        static extern IntPtr DefWindowProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, uint cbSize);

        [DllImport("user32.dll")]
        static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, [Out] byte[] pData, ref uint pcbSize, uint cbSizeHeader);

        [DllImport("user32.dll")]
        static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        static extern IntPtr DispatchMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        static extern bool PostThreadMessage(uint idThread, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("kernel32.dll")]
        static extern uint GetCurrentThreadId();
    }
}
