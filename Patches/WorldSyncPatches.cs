using System;
using COTLOnlineCoop.Protocol;
using COTLOnlineCoop.Sync;
using HarmonyLib;
using MMBiomeGeneration;
using MMTools;
using UnityEngine;

namespace COTLOnlineCoop.Patches
{
    /// <summary>
    /// Harmony patches synchronizing world state, save protection, scene transitions,
    /// deterministic dungeon generation seeds, dungeon room changes, coop revives, and camera.
    /// </summary>
    [HarmonyPatch]
    public static class WorldSyncPatches
    {
        private static MultiplayerManager Mgr => MultiplayerManager.Instance;
        private static bool IsClient => Mgr != null && Mgr.IsConnectedSession && Mgr.Role == NetRole.Client;
        private static bool IsHost => Mgr != null && Mgr.IsConnectedSession && Mgr.Role == NetRole.Host;

        #region Save Protection on Client

        [HarmonyPrefix]
        [HarmonyPatch(typeof(SaveAndLoad), nameof(SaveAndLoad.Save), new Type[0])]
        private static bool Prefix_SaveNoArgs()
        {
            // Never overwrite Client's local save files with Host's cult data!
            if (IsClient)
                return false;
            return true;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(SaveAndLoad), nameof(SaveAndLoad.Save), new Type[] { typeof(string) })]
        private static bool Prefix_SaveWithFilename()
        {
            if (IsClient)
                return false;
            return true;
        }

        #endregion

        #region Scene Transitions (MMTransition)

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MMTransition), nameof(MMTransition.Play))]
        private static bool Prefix_MMTransitionPlay(
            MMTransition.TransitionType transitionType,
            MMTransition.Effect effect,
            string SceneToLoad,
            float Duration,
            string Title,
            Action CallBack,
            Action OnSceneLoadedCallBack)
        {
            if (Mgr == null || !Mgr.IsConnectedSession)
                return true;

            if (string.IsNullOrEmpty(SceneToLoad) || SceneToLoad == MMTransition.NO_SCENE)
                return true;

            if (IsClient)
            {
                // Allow only transitions authorized by Host (or returning to Main Menu if disconnecting)
                if (Mgr.IsApplyingRemoteTransition)
                    return true;

                if (SceneToLoad.Equals("Main Menu", StringComparison.OrdinalIgnoreCase))
                {
                    Mgr.StopSession();
                    return true;
                }

                // Ignore local client scene triggers so Host stays authoritative
                return false;
            }

            if (IsHost)
            {
                // Keep CoopActive true across transitions
                CoopManager.CoopActive = true;
                Mgr.BroadcastSceneTransition(SceneToLoad, transitionType, effect);
            }

            return true;
        }

        #endregion

        #region Deterministic Dungeon Generation & Room Sync (BiomeGenerator)

        [HarmonyPrefix]
        [HarmonyPatch(typeof(BiomeGenerator), nameof(BiomeGenerator.RandomiseSeed))]
        private static bool Prefix_RandomiseSeed(BiomeGenerator __instance)
        {
            // Apply pre-agreed seed on BOTH Host and Client so dungeons are 100% identical with zero race condition!
            if (Mgr != null && Mgr.IsConnectedSession && Mgr.PendingDungeonSeed.HasValue)
            {
                __instance.Seed = Mgr.PendingDungeonSeed.Value;
                return false;
            }
            return true;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(BiomeGenerator), nameof(BiomeGenerator.Generate))]
        private static void Prefix_BiomeGenerate(BiomeGenerator __instance)
        {
            if (Mgr != null && Mgr.IsConnectedSession && Mgr.PendingDungeonSeed.HasValue)
            {
                __instance.Seed = Mgr.PendingDungeonSeed.Value;
                Plugin.Log.LogInfo($"[WorldSync] Applied synchronized dungeon seed: {__instance.Seed}");
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(BiomeGenerator), nameof(BiomeGenerator.Generate))]
        private static void Postfix_BiomeGenerate(BiomeGenerator __instance)
        {
            if (IsHost && __instance != null)
            {
                // Broadcast generated seed + starting room to Client
                Mgr.BroadcastRoomChange(__instance.CurrentX, __instance.CurrentY, __instance.Seed);
            }
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(BiomeGenerator), nameof(BiomeGenerator.ChangeRoom), new Type[] { typeof(int), typeof(int) })]
        private static bool Prefix_ChangeRoomXY(int X, int Y)
        {
            if (IsClient && !Mgr.IsApplyingRemoteRoomChange)
            {
                return false;
            }
            return true;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(BiomeGenerator), nameof(BiomeGenerator.ChangeRoom), new Type[] { typeof(int), typeof(int) })]
        private static void Postfix_ChangeRoomXY(int X, int Y)
        {
            if (IsHost && BiomeGenerator.Instance != null)
            {
                Mgr.BroadcastRoomChange(BiomeGenerator.Instance.CurrentX, BiomeGenerator.Instance.CurrentY, BiomeGenerator.Instance.Seed);
            }
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(BiomeGenerator), nameof(BiomeGenerator.ChangeRoom), new Type[] { typeof(Vector2Int) })]
        private static bool Prefix_ChangeRoomDir(Vector2Int Direction)
        {
            if (IsClient && !Mgr.IsApplyingRemoteRoomChange)
            {
                return false;
            }
            return true;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(BiomeGenerator), nameof(BiomeGenerator.ChangeRoom), new Type[] { typeof(Vector2Int) })]
        private static void Postfix_ChangeRoomDir(Vector2Int Direction)
        {
            if (IsHost && BiomeGenerator.Instance != null)
            {
                Mgr.BroadcastRoomChange(BiomeGenerator.Instance.CurrentX, BiomeGenerator.Instance.CurrentY, BiomeGenerator.Instance.Seed);
            }
        }

        #endregion

        #region Co-op KnockOut & Revive Sync

        [HarmonyPostfix]
        [HarmonyPatch(typeof(CoopManager), nameof(CoopManager.KnockOutPlayer))]
        private static void Postfix_KnockOutPlayer(PlayerFarming playerFarming)
        {
            if (IsHost && playerFarming != null)
            {
                int idx = playerFarming.isLamb ? 0 : 1;
                Mgr.SendCoopLifecycle(CoopLifecycleEvent.KnockOut, idx, 0f);
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(CoopManager), nameof(CoopManager.WakeKnockedOutPlayer))]
        private static void Postfix_WakeKnockedOutPlayer(PlayerFarming playerFarming, float wakeUpHealth)
        {
            if (IsHost && playerFarming != null)
            {
                int idx = playerFarming.isLamb ? 0 : 1;
                Mgr.SendCoopLifecycle(CoopLifecycleEvent.WakeUp, idx, wakeUpHealth);
            }
        }

        #endregion

        #region Optional Free Camera for Client in Cult Base

        [HarmonyPrefix]
        [HarmonyPatch(typeof(CameraFollowTarget), nameof(CameraFollowTarget.GetCentrePoint))]
        private static bool Prefix_GetCentrePoint(CameraFollowTarget __instance, ref Vector3 __result)
        {
            if (!IsClient || !Mgr.FreeCameraInBase)
                return true;

            // Only allow independent camera outside dungeons and outside conversations
            if (MMConversation.isPlaying || LocationManager.LocationIsDungeon(PlayerFarming.Location))
                return true;

            if (PlayerFarming.players != null && PlayerFarming.players.Count > 1)
            {
                PlayerFarming goat = PlayerFarming.players[1];
                if (goat != null && goat.gameObject.activeInHierarchy)
                {
                    Vector3 pos = goat.CameraBone != null ? goat.CameraBone.transform.position : goat.transform.position;
                    __instance.bounds = new Bounds(pos, Vector3.zero);
                    __result = pos;
                    return false;
                }
            }

            return true;
        }

        #endregion
    }
}
