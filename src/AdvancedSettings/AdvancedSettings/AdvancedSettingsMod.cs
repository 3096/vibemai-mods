using System;
using System.IO;
using MAI2.Util;
using Manager;
using MelonLoader;
using MelonLoader.Utils;

namespace AdvancedSettings
{
    public sealed class AdvancedSettingsMod : MelonMod
    {
        const string ModCategoryName = "AdvancedSettings";

        MelonPreferences_Category _prefs;
        NoteRefreshRateFeature _noteRefreshRate;
        AutoTimingBFeature _autoTimingB;
        bool _aquaMaiRegisteredAll;

        public override void OnInitializeMelon()
        {
            _prefs = MelonPreferences.CreateCategory(ModCategoryName, "Advanced Settings");
            string dataDir = Path.Combine(MelonEnvironment.UserDataDirectory, ModCategoryName);

            _noteRefreshRate = new NoteRefreshRateFeature(LoggerInstance);
            _autoTimingB = new AutoTimingBFeature(LoggerInstance);

            try
            {
                _noteRefreshRate.Initialize(_prefs, dataDir, HarmonyInstance);
                _autoTimingB.Initialize(_prefs, dataDir, HarmonyInstance);
            }
            catch (Exception ex)
            {
                LoggerInstance.Error("Initialization failed; rolling back Harmony patches: " + ex);
                HarmonyInstance.UnpatchSelf();
                return;
            }

            TryRegisterAquaMaiCards(false);
        }

        public override void OnLateInitializeMelon()
        {
            if (!_aquaMaiRegisteredAll)
            {
                TryRegisterAquaMaiCards(true);
            }
        }

        public override void OnUpdate()
        {
            if (_noteRefreshRate != null)
            {
                _noteRefreshRate.OnUpdate();
            }
        }

        public override void OnDeinitializeMelon()
        {
            if (_noteRefreshRate != null) _noteRefreshRate.OnDeinitialize();
            if (_autoTimingB != null) _autoTimingB.OnDeinitialize();
        }

        void TryRegisterAquaMaiCards(bool logIfMissing)
        {
            bool r1 = _noteRefreshRate != null && _noteRefreshRate.TryRegisterAquaMaiCard();
            bool r2 = _autoTimingB != null && _autoTimingB.TryRegisterAquaMaiCard();
            _aquaMaiRegisteredAll = r1 && r2;

            if (r1 || r2)
            {
                AquaMaiSettingsBridge.TryEnsureAsciiModTabLabel(HarmonyInstance);
            }
            else if (logIfMissing)
            {
                LoggerInstance.Msg(
                    "AquaMai GameSettingsManager not detected; MOD tab cards skipped (native Timing B AUTO & MelonPreferences still active).");
            }
        }

        internal static bool TryGetPlayerIdentity(int player, out bool isEntry, out bool isGuest, out ulong userId)
        {
            isEntry = false;
            isGuest = true;
            userId = 0UL;

            try
            {
                UserDataManager udm = Singleton<UserDataManager>.Instance;
                if (udm == null) return false;

                UserData ud = udm.GetUserData(player);
                if (ud == null) return false;

                isEntry = ud.IsEntry;
                isGuest = ud.IsGuest();
                if (!isGuest && ud.Detail != null)
                {
                    userId = ud.Detail.UserID;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
