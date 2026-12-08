using System;
using COTLOnlineCoop.Input;
using COTLOnlineCoop.Protocol;
using COTLOnlineCoop.Sync;
using HarmonyLib;
using MMBiomeGeneration;
using MMTools;
using UnityEngine;

namespace COTLOnlineCoop.Patches
{
    /// <summary>
    /// Harmony patches synchronizing world state, save protection, scene & territory transitions,
    /// deterministic dungeon generation seeds (GenerateRoutine + Regenerate), indoor sub-locations,
    /// coop revives, independent online camera (Host=Lamb, Client=Goat), and zero-sliding remote locomotion.
    /// </summary>
    [HarmonyPatch]
    public static class WorldSyncPatches
    {
        private static MultiplayerManager Mgr => MultiplayerManager.Instance;
        private static bool IsClient => Mgr != null && Mgr.IsConnectedSession && Mgr.Role == NetRole.Client;
        private static bool IsHost => Mgr != null && Mgr.IsConnectedSession && Mgr.Role == NetRole.Host;

        private static readonly AccessTools.FieldRef<CameraFollowTarget, StateMachine> CameraPlayerStateRef =
            AccessTools.FieldRefAccess<CameraFollowTarget, StateMachine>("PlayerState");

        private static readonly AccessTools.FieldRef<MMTransition, string> TransitionSceneToLoadRef =
            AccessTools.FieldRefAccess<MMTransition, string>("SceneToLoad");

        private static readonly AccessTools.FieldRef<MMTransition, MMTransition.Effect> TransitionEffectRef =
            AccessTools.FieldRefAccess<MMTransition, MMTransition.Effect>("CurrentEffect");

        private static readonly AccessTools.FieldRef<PlayerController, PlayerFarming> PlayerControllerFarmingRef =
            AccessTools.FieldRefAccess<PlayerController, PlayerFarming>("playerFarming");

        private static bool _updatingRemoteSpells;

        #region Save Protection on Client

        [HarmonyPrefix]
        [HarmonyPatch(typeof(SaveAndLoad), nameof(SaveAndLoad.Save), new Type[0])]
        private static bool Prefix_SaveNoArgs()
        {
            if (IsClient || Testing.AutoTestBot.IsRunning) return false;
            return true;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(SaveAndLoad), nameof(SaveAndLoad.Save), new Type[] { typeof(string) })]
        private static bool Prefix_SaveWithFilename()
        {
            if (IsClient || Testing.AutoTestBot.IsRunning) return false;
            return true;
        }

        #endregion

        #region Scene & Territory Transitions (MMTransition + LocationManager)

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MMTransition), nameof(MMTransition.Play))]
        private static bool Prefix_MMTransitionPlay(
            MMTransition.TransitionType transitionType,
            MMTransition.Effect effect,
            string SceneToLoad)
        {
            if (Mgr == null || !Mgr.IsConnectedSession)
                return true;

            if (string.IsNullOrEmpty(SceneToLoad))
                return true;

            if (SceneToLoad == MMTransition.NO_SCENE)
            {
                if (IsClient && !Mgr.IsApplyingRemoteTransition && transitionType == MMTransition.TransitionType.ChangeRoom)
                {
                    Mgr.StartCurrentSceneTransitionWatchdog();
                }
                return true;
            }

            if (IsClient)
            {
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
                if (MMTransition.IsPlaying)
                    return true;

                if (SceneToLoad.Equals("Main Menu", StringComparison.OrdinalIgnoreCase))
                {
                    Mgr.BroadcastHostReturnedToMenu();
                    return true;
                }

                if (SceneToLoad.Equals("QuoteScreen", StringComparison.OrdinalIgnoreCase))
                    return true;

                CoopManager.CoopActive = true;
                Mgr.PrepareHostSceneTransition(SceneToLoad, transitionType, effect);
            }

            return true;
        }

        /// <summary>
        /// P0 FIX: Broadcast SceneTransition inside LoadScene() which runs AFTER MMTransition.CallBack
        /// (so SaveAndLoad.Load / NewGame / territory state mutations have ALREADY populated DataManager!).
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(MMTransition), "LoadScene")]
        private static void Prefix_MMTransitionLoadScene(MMTransition __instance)
        {
            if (!IsHost || __instance == null)
                return;

            string sceneName = TransitionSceneToLoadRef(__instance);
            if (string.IsNullOrEmpty(sceneName) || sceneName == MMTransition.NO_SCENE)
                return;
            if (sceneName.Equals("Main Menu", StringComparison.OrdinalIgnoreCase) ||
                sceneName.Equals("QuoteScreen", StringComparison.OrdinalIgnoreCase))
                return;

            MMTransition.Effect effect = TransitionEffectRef(__instance);
            Mgr.BroadcastPreparedSceneTransition(sceneName, effect);
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(MMTransition), nameof(MMTransition.ResumePlay), new Type[] { typeof(Action), typeof(bool), typeof(bool) })]
        private static void Postfix_MMTransitionResumePlay()
        {
            if (IsHost)
            {
                Mgr.BroadcastTransitionResume();
            }
        }

        /// <summary>
        /// P0 FIX: Indoor sub-territories (Temple Church, Ratau Inside, Lighthouse, Woolhaven shops)
        /// activate sibling LocationManager GameObjects without loading a new Unity scene.
        /// </summary>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(LocationManager), nameof(LocationManager.ActivateLocation))]
        private static void Postfix_ActivateLocation(FollowerLocation location)
        {
            if (IsHost && !Mgr.IsApplyingRemoteLocation)
            {
                Mgr.BroadcastLocationActivate(location);
            }
        }

        #endregion

        #region Deterministic Dungeon Generation & Room Sync (BiomeGenerator)

        [HarmonyPrefix]
        [HarmonyPatch(typeof(BiomeGenerator), nameof(BiomeGenerator.RandomiseSeed))]
        private static bool Prefix_RandomiseSeed(BiomeGenerator __instance)
        {
            if (Mgr != null && Mgr.IsConnectedSession && Mgr.PendingDungeonSeed.HasValue)
            {
                __instance.Seed = Mgr.PendingDungeonSeed.Value;
                return false;
            }
            return true;
        }

        /// <summary>
        /// P0 FIX: BiomeGenerator.Start() calls GenerateRoutine() directly (not Generate() or RandomiseSeed()!).
        /// Setting Seed here guarantees BOTH Host and Client build the 100% identical dungeon graph!
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(BiomeGenerator), "GenerateRoutine")]
        private static void Prefix_GenerateRoutine(BiomeGenerator __instance)
        {
            if (Mgr != null && Mgr.IsConnectedSession && Mgr.PendingDungeonSeed.HasValue && __instance != null)
            {
                __instance.Seed = Mgr.PendingDungeonSeed.Value;
                Plugin.Log.LogInfo($"[WorldSync] Applied synchronized dungeon seed in GenerateRoutine: {__instance.Seed}");
            }
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(BiomeGenerator), nameof(BiomeGenerator.Generate))]
        private static void Prefix_BiomeGenerate(BiomeGenerator __instance)
        {
            if (Mgr != null && Mgr.IsConnectedSession && Mgr.PendingDungeonSeed.HasValue && __instance != null)
            {
                __instance.Seed = Mgr.PendingDungeonSeed.Value;
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(BiomeGenerator), nameof(BiomeGenerator.Generate))]
        private static void Postfix_BiomeGenerate(BiomeGenerator __instance)
        {
            if (IsHost && __instance != null)
            {
                Mgr.BroadcastRoomChange(__instance.CurrentX, __instance.CurrentY, __instance.Seed);
            }
        }

        /// <summary>
        /// P0 FIX: Multi-floor dungeon progression calls BiomeGenerator.Regenerate() (which uses NO_SCENE).
        /// Host pre-agrees on a new Seed and broadcasts DungeonRegenerate to Client!
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(BiomeGenerator), nameof(BiomeGenerator.Regenerate))]
        private static bool Prefix_BiomeRegenerate(BiomeGenerator __instance)
        {
            if (Mgr == null || !Mgr.IsConnectedSession)
                return true;

            if (IsClient && !Mgr.IsApplyingRemoteRegenerate)
            {
                return false;
            }

            if (IsHost && __instance != null)
            {
                int nextSeed = UnityEngine.Random.Range(10000, int.MaxValue - 1);
                Mgr.PendingDungeonSeed = nextSeed;
                __instance.Seed = nextSeed;
                Mgr.BroadcastDungeonRegenerate(nextSeed);
            }

            return true;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(BiomeGenerator), nameof(BiomeGenerator.ChangeRoom), new Type[] { typeof(int), typeof(int) })]
        private static bool Prefix_ChangeRoomXY(int X, int Y)
        {
            if (IsClient && !Mgr.IsApplyingRemoteRoomChange)
            {
                Mgr.OnClientRoomChangeSuppressed();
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
                Mgr.OnClientRoomChangeSuppressed();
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

        #region Zero-Sliding Remote Locomotion (Runs AFTER PlayerController.Update, BEFORE SimpleSpineAnimator)

        [HarmonyPostfix]
        [HarmonyPatch(typeof(PlayerController), "Update")]
        private static void Postfix_PlayerControllerUpdate(PlayerController __instance)
        {
            if (Mgr == null || !Mgr.IsConnectedSession || __instance == null)
                return;

            PlayerFarming pf = PlayerControllerFarmingRef(__instance);
            if (pf == null || !VirtualInputManager.IsRemoteControlledPlayer(pf))
                return;

            Mgr.ApplyRemoteLocomotionPostUpdate(__instance, pf);
        }

        #endregion

        #region Independent Online Camera (Host = Lamb, Client = Goat) & No Couch-Coop Blockers

        [HarmonyPrefix]
        [HarmonyPatch(typeof(CoopManager), nameof(CoopManager.EnableCoopBlockers))]
        private static bool Prefix_EnableCoopBlockers(ref bool enabled)
        {
            if (Mgr != null && Mgr.IsConnectedSession && Mgr.IndependentCamera && enabled)
            {
                enabled = false;
            }
            return true;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(PlayerSpells), "Update")]
        private static void Prefix_PlayerSpellsUpdate(PlayerSpells __instance)
        {
            if (Mgr == null || !Mgr.IsConnectedSession || !Mgr.IndependentCamera || __instance == null)
                return;

            PlayerFarming pf = __instance.GetComponent<PlayerFarming>();
            if (pf != null && VirtualInputManager.IsRemoteControlledPlayer(pf))
            {
                _updatingRemoteSpells = true;
            }
        }

        [HarmonyFinalizer]
        [HarmonyPatch(typeof(PlayerSpells), "Update")]
        private static void Finalizer_PlayerSpellsUpdate()
        {
            _updatingRemoteSpells = false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(CameraFollowTarget), nameof(CameraFollowTarget.SetOffset))]
        private static bool Prefix_CameraSetOffset()
        {
            // Prevent remote player's PlayerSpells.Update from zeroing or yanking local camera offset!
            if (_updatingRemoteSpells)
                return false;
            return true;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(CameraFollowTarget), nameof(CameraFollowTarget.AddTarget))]
        private static bool Prefix_CameraAddTarget(GameObject g)
        {
            if (Mgr == null || !Mgr.IsConnectedSession || !Mgr.IndependentCamera || g == null)
                return true;

            if (MMConversation.isPlaying || LetterBox.IsPlaying)
                return true;

            if (PlayerFarming.players != null && PlayerFarming.players.Count >= 2)
            {
                int otherIdx = Mgr.Role == NetRole.Client ? 0 : 1;
                PlayerFarming other = PlayerFarming.players[otherIdx];
                if (other != null && other.CameraBone == g)
                {
                    return false;
                }
            }
            return true;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(CameraFollowTarget), "LateUpdate")]
        private static void Prefix_CameraLateUpdate(CameraFollowTarget __instance)
        {
            if (Mgr == null || !Mgr.IsConnectedSession || !Mgr.IndependentCamera || __instance == null)
                return;

            // Keep normal boss zoom-out working when tracking [me, boss]
            PlayerFarming.AllCoopPlayersInCamera = false;

            if (MMConversation.isPlaying || LetterBox.IsPlaying || __instance.TargetCamera != null)
                return;

            if (PlayerFarming.players == null || PlayerFarming.players.Count < 2)
                return;

            int myIdx = Mgr.Role == NetRole.Client ? 1 : 0;
            int otherIdx = myIdx == 0 ? 1 : 0;

            PlayerFarming me = PlayerFarming.players[myIdx];
            PlayerFarming other = PlayerFarming.players[otherIdx];
            if (me == null || !me.gameObject.activeInHierarchy || me.CameraBone == null)
                return;

            // P0 FIX: Update private PlayerState field so Camera Look pans toward MY character (Goat on Client), not Lamb!
            if (me.state != null)
            {
                CameraPlayerStateRef(__instance) = me.state;
            }

            if (other != null && other.CameraBone != null && __instance.targets != null)
            {
                for (int i = __instance.targets.Count - 1; i >= 0; i--)
                {
                    var t = __instance.targets[i];
                    if (t == null || t.gameObject == null || t.gameObject == other.CameraBone)
                    {
                        __instance.targets.RemoveAt(i);
                    }
                }
            }

            if (!__instance.Contains(me.CameraBone))
            {
                __instance.AddTarget(me.CameraBone, 1f);
            }
            else if (__instance.targets != null)
            {
                for (int i = 0; i < __instance.targets.Count; i++)
                {
                    if (__instance.targets[i].gameObject == me.CameraBone)
                    {
                        __instance.targets[i].Weight = 1f;
                    }
                }
            }
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(CameraFollowTarget), nameof(CameraFollowTarget.GetCentrePoint))]
        private static bool Prefix_GetCentrePoint(CameraFollowTarget __instance, ref Vector3 __result)
        {
            if (Mgr == null || !Mgr.IsConnectedSession || !Mgr.IndependentCamera || __instance == null)
                return true;

            if (MMConversation.isPlaying || LetterBox.IsPlaying || __instance.TargetCamera != null)
                return true;

            if (PlayerFarming.players == null || PlayerFarming.players.Count < 2)
                return true;

            int myIdx = Mgr.Role == NetRole.Client ? 1 : 0;
            PlayerFarming me = PlayerFarming.players[myIdx];
            if (me == null || !me.gameObject.activeInHierarchy)
                return true;

            if (__instance.targets != null && __instance.targets.Count <= 1)
            {
                Vector3 pos = (me.CameraBone != null ? me.CameraBone.transform.position : me.transform.position) + Vector3.back * 0.5f;
                if (__instance.UseCameraLimit)
                {
                    Bounds lim = __instance.CameraLimitBounds;
                    float minX = lim.center.x - lim.extents.x;
                    float maxX = lim.center.x + lim.extents.x;
                    float minY = lim.center.y - lim.extents.y;
                    float maxY = lim.center.y + lim.extents.y;

                    if (pos.x >= maxX || pos.x <= minX || pos.y >= maxY || pos.y <= minY)
                    {
                        __instance.Look = Vector3.zero;
                    }
                    pos.x = Mathf.Clamp(pos.x, minX, maxX);
                    pos.y = Mathf.Clamp(pos.y, minY, maxY);
                }
                __instance.bounds = new Bounds(pos, Vector3.zero);
                __result = pos;
                return false;
            }

            return true;
        }

        #endregion
    }
}
