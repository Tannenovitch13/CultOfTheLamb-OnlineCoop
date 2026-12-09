using System;
using System.Diagnostics;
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
        public const string PluginVersion = "2.6.1";

        public static ManualLogSource Log { get; private set; }
        public static ConfigEntry<KeyCode> ToggleMenuKey { get; private set; }
        public static ConfigEntry<bool> AutoCheckUpdates { get; private set; }
        public static ConfigEntry<bool> AutoInstallUpdates { get; private set; }
        public static bool WeModDetected { get; private set; }

        private Harmony _harmony;
        private bool _isQuitting;
        private static bool _weModLogged;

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
            RefreshInjectorConflictCheck();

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

        /// <summary>
        /// Checks whether WeMod trainer DLLs are injected into the game process.
        /// WeMod patches Mono JIT methods natively (e.g. PickUp:FixedUpdate) which conflicts
        /// with BepInEx/HarmonyX trampolines and causes 0xc0000005 native crashes.
        /// </summary>
        public static bool RefreshInjectorConflictCheck()
        {
            try
            {
                using Process proc = Process.GetCurrentProcess();
                foreach (ProcessModule mod in proc.Modules)
                {
                    string name = mod?.ModuleName;
                    if (string.IsNullOrEmpty(name)) continue;
                    if (name.IndexOf("TrainerLibPlugin", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.IndexOf("tophat_service", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.StartsWith("Trainer_", StringComparison.OrdinalIgnoreCase))
                    {
                        WeModDetected = true;
                        if (!_weModLogged)
                        {
                            _weModLogged = true;
                            Log?.LogWarning($"[Compatibilité] WeMod détecté dans le processus ({name}) ! WeMod modifie la mémoire Mono JIT et provoque des crashs 0xc0000005 avec BepInEx/Harmony. Fermez WeMod avant de lancer le jeu.");
                        }
                        return true;
                    }
                }
            }
            catch { }
            return WeModDetected;
        }

        private void OnApplicationQuit()
        {
            _isQuitting = true;
        }

        private void OnDestroy()
        {
            // Never unpatch Harmony during native process exit (avoids Mono JIT teardown races)
            if (!_isQuitting)
            {
                _harmony?.UnpatchSelf();
            }
        }
    }
}
