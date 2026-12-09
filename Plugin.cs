using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using COTLOnlineCoop.Sync;
using COTLOnlineCoop.Testing;
using COTLOnlineCoop.UI;
using COTLOnlineCoop.Updater;
using HarmonyLib;
using UnityEngine;

namespace COTLOnlineCoop
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.cotl.onlinecoop";
        public const string PluginName = "Cult of the Lamb Online Co-op";
        public const string PluginVersion = "2.6.0";

        public static ManualLogSource Log { get; private set; }
        public static ConfigEntry<KeyCode> ToggleMenuKey { get; private set; }
        public static ConfigEntry<bool> AutoCheckUpdates { get; private set; }
        public static ConfigEntry<bool> AutoInstallUpdates { get; private set; }

        private Harmony _harmony;

        private void Awake()
        {
            Log = Logger;
            ToggleMenuKey = Config.Bind(
                "Interface",
                "ToggleMenuKey",
                KeyCode.F8,
                "Touche pour ouvrir ou fermer le menu Co-op En Ligne.");

            AutoCheckUpdates = Config.Bind(
                "MisesAJour",
                "AutoCheckUpdates",
                true,
                "Vérifier automatiquement les nouvelles versions sur GitHub au lancement du jeu.");

            AutoInstallUpdates = Config.Bind(
                "MisesAJour",
                "AutoInstallUpdates",
                true,
                "Télécharger et installer automatiquement les mises à jour (activées au prochain lancement).");

            AutoUpdater.Instance.CleanupPreviousBackup();

            _harmony = new Harmony(PluginGuid);
            _harmony.PatchAll();

            var hostObj = new GameObject("COTLOnlineCoop_Manager");
            DontDestroyOnLoad(hostObj);
            hostObj.hideFlags = HideFlags.HideAndDontSave;
            hostObj.AddComponent<MultiplayerManager>();
            hostObj.AddComponent<MultiplayerUI>();
            AutoTestBot.TryAttach(hostObj);

            if (AutoCheckUpdates.Value && !AutoTestBot.IsRunning)
            {
                AutoUpdater.Instance.CheckForUpdatesAsync(AutoInstallUpdates.Value);
            }

            Log.LogInfo($"{PluginName} v{PluginVersion} chargé avec succès ! Appuyez sur {ToggleMenuKey.Value} en jeu.");
        }

        private void OnDestroy()
        {
            _harmony?.UnpatchSelf();
        }
    }
}
