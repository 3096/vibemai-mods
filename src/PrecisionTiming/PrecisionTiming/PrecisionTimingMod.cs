using System;
using System.Reflection;
using HarmonyLib;
using Manager;
using MelonLoader;
using Process;
using UnityEngine;

namespace PrecisionTiming
{
    public sealed class PrecisionTimingMod : MelonMod
    {
        const string PrefCategory = "PrecisionTiming";

        static bool enableAnswerSound = true;
        static float answerSoundOffsetMs;
        static float answerSoundGain = 1f;
        static string answerSoundWavPath = "";

        static bool enablePrecisionInput = true;
        static float inputOffsetMs;

        static bool enableHotkeys = true;
        static KeyCode toggleInputKey = KeyCode.F7;
        static KeyCode toggleAnswerSoundKey = KeyCode.F8;

        public override void OnInitializeMelon()
        {
            try
            {
                LoadPreferences();
                InstallLifecycleHooks(HarmonyInstance);
                PrecisionAnswerSound.Install(HarmonyInstance);
                PrecisionInput.Install(HarmonyInstance);

                MelonLogger.Msg(
                    "[PrecisionTiming] Enabled: answerSound=" + (enableAnswerSound ? "on" : "off")
                    + " (offset=" + FormatSignedMs(answerSoundOffsetMs) + ", gain=" + answerSoundGain.ToString("F2") + ")"
                    + ", precisionInput=" + PrecisionInput.StatusSummary()
                    + (enableHotkeys ? " [hotkeys: " + toggleInputKey + "=input, " + toggleAnswerSoundKey + "=answerSound]" : " [hotkeys: off]")
                    + ".");
            }
            catch (Exception e)
            {
                try { HarmonyInstance.UnpatchSelf(); } catch { }
                PrecisionInput.Shutdown();
                PrecisionAnswerSound.Shutdown();
                MelonLogger.Error("[PrecisionTiming] Disabled because initialization failed: " + e);
            }
        }

        static void LoadPreferences()
        {
            try
            {
                MelonPreferences.Load();
                MelonPreferences.CreateCategory(PrefCategory, "Precision Timing");

                var eAns = MelonPreferences.CreateEntry(PrefCategory, "EnablePrecisionAnswerSound", true,
                    "Replace 60fps/120Hz SE_GAME_ANSWER with sample-accurate 48 kHz CRIWARE AuxIn (pure native x64 ring callback)");
                var eAnsOff = MelonPreferences.CreateEntry(PrefCategory, "AnswerSoundOffsetMs", 0f,
                    "Fine timing offset for precision answer sound (ms)");
                var eAnsGain = MelonPreferences.CreateEntry(PrefCategory, "AnswerSoundGain", 1f,
                    "Gain multiplier for precision answer sound");
                var eAnsWav = MelonPreferences.CreateEntry(PrefCategory, "AnswerSoundWavPath", "",
                    "Optional custom 48 kHz 16-bit PCM WAV file path for answer sound (leave blank to capture native SE_GAME_ANSWER)");

                var eIn = MelonPreferences.CreateEntry(PrefCategory, "EnablePrecisionInput", true,
                    "Sub-millisecond async input timestamping for 60 FPS judgment (ADX HID, Serial Touch, Raw Keyboard)");
                var eInOff = MelonPreferences.CreateEntry(PrefCategory, "InputOffsetMs", 0f,
                    "Fine timing offset for precision input judgment (ms) relative to stock 60 FPS mean");

                var eKeys = MelonPreferences.CreateEntry(PrefCategory, "EnableHotkeys", true,
                    "Enable runtime A/B toggle hotkeys");
                var eKeyIn = MelonPreferences.CreateEntry(PrefCategory, "ToggleInputKey", "F7",
                    "Hotkey to toggle Precision Input live");
                var eKeyAns = MelonPreferences.CreateEntry(PrefCategory, "ToggleAnswerSoundKey", "F8",
                    "Hotkey to toggle Precision Answer Sound live");

                enableAnswerSound = eAns.Value;
                answerSoundOffsetMs = eAnsOff.Value;
                answerSoundGain = eAnsGain.Value;
                answerSoundWavPath = eAnsWav.Value ?? "";

                enablePrecisionInput = eIn.Value;
                inputOffsetMs = eInOff.Value;

                enableHotkeys = eKeys.Value;
                toggleInputKey = ParseKeyCode(eKeyIn.Value, KeyCode.F7);
                toggleAnswerSoundKey = ParseKeyCode(eKeyAns.Value, KeyCode.F8);

                PrecisionAnswerSound.Configure(enableAnswerSound, answerSoundOffsetMs, answerSoundGain, answerSoundWavPath);
                PrecisionInput.Configure(enablePrecisionInput, inputOffsetMs);
            }
            catch (Exception e)
            {
                MelonLogger.Warning("[PrecisionTiming] Preferences unavailable, using defaults: " + e.Message);
                PrecisionAnswerSound.Configure(enableAnswerSound, answerSoundOffsetMs, answerSoundGain, answerSoundWavPath);
                PrecisionInput.Configure(enablePrecisionInput, inputOffsetMs);
            }
        }

        static KeyCode ParseKeyCode(string value, KeyCode fallback)
        {
            if (string.IsNullOrEmpty(value)) return fallback;
            try { return (KeyCode)Enum.Parse(typeof(KeyCode), value.Trim(), true); }
            catch { return fallback; }
        }

        static void InstallLifecycleHooks(HarmonyLib.Harmony h)
        {
            PatchIfFound(h, typeof(GameProcess), "OnStart", null, "GameProcessStartPost");
            PatchIfFound(h, typeof(GameProcess), "OnUpdate", null, "GameProcessUpdatePost");
            PatchIfFound(h, typeof(GameProcess), "SetRelease", null, "GameProcessSetReleasePost");
            PatchIfFound(h, typeof(GameProcess), "OnRelease", "GameProcessReleasePre", "GameProcessReleasePost");
        }

        static void PatchIfFound(HarmonyLib.Harmony h, System.Type targetType, string methodName, string prefixName, string postfixName)
        {
            MethodInfo m = AccessTools.Method(targetType, methodName);
            if (m == null)
            {
                MelonLogger.Warning("[PrecisionTiming] Target method not found: " + targetType.FullName + "." + methodName);
                return;
            }
            HarmonyMethod pre = prefixName != null ? new HarmonyMethod(typeof(PrecisionTimingMod), prefixName) : null;
            HarmonyMethod post = postfixName != null ? new HarmonyMethod(typeof(PrecisionTimingMod), postfixName) : null;
            h.Patch(m, prefix: pre, postfix: post);
        }

        public static void GameProcessStartPost()
        {
            PrecisionAnswerSound.OnSongStart();
            PrecisionInput.OnSongStart();
        }

        public static void GameProcessUpdatePost()
        {
            PrecisionAnswerSound.OnGameProcessUpdate();
        }

        public static void GameProcessSetReleasePost()
        {
            PrecisionAnswerSound.OnSongEnd();
        }

        public static void GameProcessReleasePre()
        {
            PrecisionAnswerSound.OnSongEnd();
        }

        public static void GameProcessReleasePost()
        {
            PrecisionAnswerSound.OnSongEnd();
            PrecisionInput.Reset();
        }

        public override void OnUpdate()
        {
            if (enableHotkeys)
            {
                if (toggleInputKey != KeyCode.None && Input.GetKeyDown(toggleInputKey))
                {
                    enablePrecisionInput = !enablePrecisionInput;
                    PrecisionInput.SetEnabled(enablePrecisionInput);
                    MelonLogger.Msg("[PrecisionTiming] Precision input " + PrecisionInput.StatusSummary());
                }
                if (toggleAnswerSoundKey != KeyCode.None && Input.GetKeyDown(toggleAnswerSoundKey))
                {
                    enableAnswerSound = !enableAnswerSound;
                    PrecisionAnswerSound.SetEnabled(enableAnswerSound);
                    MelonLogger.Msg("[PrecisionTiming] Precision answer sound " + (enableAnswerSound ? "on (48 kHz CRIWARE AuxIn)" : "off (stock SE_GAME_ANSWER)"));
                }
            }

            PrecisionAnswerSound.PumpCapture();
            if (!GameManager.IsInGame && PrecisionAnswerSound.IsAnyAuxInActive())
            {
                PrecisionAnswerSound.OnSongEnd();
            }
            PrecisionInput.Pump();
        }

        public override void OnDeinitializeMelon()
        {
            PrecisionInput.Shutdown();
            PrecisionAnswerSound.Shutdown();
        }

        static string FormatSignedMs(float ms)
        {
            return (ms >= 0f ? "+" : "") + ms.ToString("F1") + "ms";
        }
    }
}
