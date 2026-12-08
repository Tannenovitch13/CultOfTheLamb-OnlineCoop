using System;
using COTLOnlineCoop.Input;
using COTLOnlineCoop.Sync;
using HarmonyLib;
using Lamb.UI;
using Rewired;
using UnityEngine;

namespace COTLOnlineCoop.Patches
{
    /// <summary>
    /// Harmony patches hooking Cult of the Lamb's native local co-op input pipeline (InputSource,
    /// RewiredGameplayInputSource, GeneralInputSource, CoopManager, UICoopAssignController) so:
    /// - Host controls Lamb (players[0]) locally and injects Client's remote inputs into Goat (players[1]).
    /// - Client controls Goat (players[1]) locally using Rewired Player 0 and injects Host's inputs into Lamb (players[0]).
    /// </summary>
    [HarmonyPatch]
    public static class InputPatches
    {
        private static bool IsActiveSession => MultiplayerManager.Instance != null && MultiplayerManager.Instance.IsConnectedSession;
        private static bool IsUiBlockingInput => MultiplayerManager.Instance != null && MultiplayerManager.Instance.IsOverlayBlockingGameplay;

        private static bool IsMenuOnlyAction(int actionId)
        {
            // Never let the remote player open Pause, Inventory/Cult Menu, Quest tracker, or hijack UI menus!
            return actionId == 17 || actionId == 26 || actionId == 31 ||
                   actionId == 34 || actionId == 35 || actionId == 38 || actionId == 39 ||
                   actionId == 43 || actionId == 44 || actionId == 51 || actionId == 56 ||
                   actionId == 69 || actionId == 70;
        }

        private static bool IsLocalUiAction(int actionId)
        {
            if (actionId == 51 || actionId == 69 || actionId == 70)
                return true;

            if (actionId == 34 || actionId == 35 || actionId == 38 || actionId == 39 ||
                actionId == 43 || actionId == 44 || actionId == 56)
            {
                if (UIMenuBase.ActiveMenus != null && UIMenuBase.ActiveMenus.Count > 0)
                    return true;
                if (PlacementRegion.Instance != null && PlacementRegion.Instance.PlacementGameObject != null)
                    return true;
            }
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(InputSource), "GetButtonDown", new Type[] { typeof(int), typeof(PlayerFarming) })]
        private static bool Prefix_GetButtonDown(int button, PlayerFarming playerFarming, ref bool __result)
        {
            if (!IsActiveSession) return true;

            var vim = MultiplayerManager.Instance.InputManager;
            if (playerFarming == null)
            {
                Player p0 = VirtualInputManager.GetLocalRewiredPlayer();
                bool local = !IsUiBlockingInput && p0 != null && p0.GetButtonDown(button);
                // Only allow shared AdvanceDialogue (64) from remote on global queries, never while local menus are open
                bool remote = button == 64 && (UIMenuBase.ActiveMenus == null || UIMenuBase.ActiveMenus.Count == 0) && vim.Remote.GetButtonDown(button);
                __result = local || remote;
                return false;
            }

            if (!IsLocalUiAction(button) && VirtualInputManager.IsRemoteControlledPlayer(playerFarming))
            {
                __result = !IsMenuOnlyAction(button) && vim.Remote.GetButtonDown(button);
                return false;
            }

            if (IsUiBlockingInput)
            {
                __result = false;
                return false;
            }

            // Local controlled player (Host -> Lamb, Client -> Goat): always read local Rewired Player 0
            Player localPlayer = VirtualInputManager.GetLocalRewiredPlayer();
            __result = localPlayer != null && localPlayer.GetButtonDown(button);
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(InputSource), "GetButtonHeld", new Type[] { typeof(int), typeof(PlayerFarming) })]
        private static bool Prefix_GetButtonHeld(int button, PlayerFarming playerFarming, ref bool __result)
        {
            if (!IsActiveSession) return true;

            var vim = MultiplayerManager.Instance.InputManager;
            if (playerFarming == null)
            {
                Player p0 = VirtualInputManager.GetLocalRewiredPlayer();
                bool local = !IsUiBlockingInput && p0 != null && p0.GetButton(button);
                bool remote = button == 64 && (UIMenuBase.ActiveMenus == null || UIMenuBase.ActiveMenus.Count == 0) && vim.Remote.GetButtonHeld(button);
                __result = local || remote;
                return false;
            }

            if (!IsLocalUiAction(button) && VirtualInputManager.IsRemoteControlledPlayer(playerFarming))
            {
                __result = !IsMenuOnlyAction(button) && vim.Remote.GetButtonHeld(button);
                return false;
            }

            if (IsUiBlockingInput)
            {
                __result = false;
                return false;
            }

            Player localPlayer = VirtualInputManager.GetLocalRewiredPlayer();
            __result = localPlayer != null && localPlayer.GetButton(button);
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(InputSource), "GetButtonUp", new Type[] { typeof(int), typeof(PlayerFarming) })]
        private static bool Prefix_GetButtonUp(int button, PlayerFarming playerFarming, ref bool __result)
        {
            if (!IsActiveSession) return true;

            var vim = MultiplayerManager.Instance.InputManager;
            if (playerFarming == null)
            {
                Player p0 = VirtualInputManager.GetLocalRewiredPlayer();
                bool local = !IsUiBlockingInput && p0 != null && p0.GetButtonUp(button);
                bool remote = button == 64 && (UIMenuBase.ActiveMenus == null || UIMenuBase.ActiveMenus.Count == 0) && vim.Remote.GetButtonUp(button);
                __result = local || remote;
                return false;
            }

            if (!IsLocalUiAction(button) && VirtualInputManager.IsRemoteControlledPlayer(playerFarming))
            {
                __result = !IsMenuOnlyAction(button) && vim.Remote.GetButtonUp(button);
                return false;
            }

            if (IsUiBlockingInput)
            {
                __result = false;
                return false;
            }

            Player localPlayer = VirtualInputManager.GetLocalRewiredPlayer();
            __result = localPlayer != null && localPlayer.GetButtonUp(button);
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(InputSource), "GetAxis", new Type[] { typeof(int), typeof(PlayerFarming) })]
        private static bool Prefix_GetAxis(int axis, PlayerFarming playerFarming, ref float __result)
        {
            if (!IsActiveSession) return true;

            var vim = MultiplayerManager.Instance.InputManager;
            if (playerFarming == null)
            {
                Player p0 = VirtualInputManager.GetLocalRewiredPlayer();
                __result = (!IsUiBlockingInput && p0 != null) ? p0.GetAxis(axis) : 0f;
                return false;
            }

            if (!IsLocalUiAction(axis) && VirtualInputManager.IsRemoteControlledPlayer(playerFarming))
            {
                __result = IsMenuOnlyAction(axis) ? 0f : vim.Remote.GetAxis(axis);
                return false;
            }

            if (IsUiBlockingInput)
            {
                __result = 0f;
                return false;
            }

            if (Testing.AutoTestBot.IsRunning)
            {
                if (axis == 1) { __result = Testing.AutoTestBot.BotSyntheticAxis.x; return false; }
                if (axis == 0) { __result = Testing.AutoTestBot.BotSyntheticAxis.y; return false; }
            }

            Player localPlayer = VirtualInputManager.GetLocalRewiredPlayer();
            __result = localPlayer != null ? localPlayer.GetAxis(axis) : 0f;
            return false;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(GeneralInputSource), nameof(GeneralInputSource.GetMousePosition))]
        private static bool Prefix_GetMousePosition(PlayerFarming playerFarming, ref Vector2 __result)
        {
            if (!IsActiveSession) return true;

            var vim = MultiplayerManager.Instance.InputManager;
            if (playerFarming != null && VirtualInputManager.IsRemoteControlledPlayer(playerFarming))
            {
                __result = vim.GetRemoteAimScreenPosition(playerFarming);
                return false;
            }

            Player localPlayer = VirtualInputManager.GetLocalRewiredPlayer();
            if (localPlayer != null && localPlayer.controllers.Mouse != null)
            {
                __result = localPlayer.controllers.Mouse.screenPosition;
                return false;
            }

            __result = UnityEngine.Input.mousePosition;
            return false;
        }

        /// <summary>
        /// P0 FIX: PlayerSpells.Update/CastSpell calls GetLastActiveController(playerFarming).type without null check!
        /// On Host, Goat's Rewired Player 1 has 0 controllers attached -> NRE when aiming/casting curses.
        /// Return a valid local controller matching remote player's UsingMouse flag so it NEVER returns null.
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(GeneralInputSource), nameof(GeneralInputSource.GetLastActiveController))]
        private static bool Prefix_GetLastActiveController(PlayerFarming playerFarming, ref Controller __result)
        {
            if (!IsActiveSession || playerFarming == null) return true;

            Player p0 = VirtualInputManager.GetLocalRewiredPlayer();
            if (p0 == null) return true;

            if (VirtualInputManager.IsRemoteControlledPlayer(playerFarming))
            {
                var vim = MultiplayerManager.Instance.InputManager;
                if (!vim.Remote.UsingMouse && p0.controllers.joystickCount > 0)
                {
                    __result = p0.controllers.Joysticks[0];
                }
                else
                {
                    __result = (Controller)p0.controllers.Keyboard ?? p0.controllers.Mouse ?? p0.controllers.GetLastActiveController();
                }
                return false;
            }

            Controller localCtrl = p0.controllers.GetLastActiveController();
            if (localCtrl != null)
            {
                __result = localCtrl;
                return false;
            }
            return true;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(GeneralInputSource), nameof(GeneralInputSource.InputIsController), new Type[] { typeof(PlayerFarming) })]
        private static bool Prefix_InputIsController(PlayerFarming playerFarming, ref bool __result)
        {
            if (!IsActiveSession) return true;

            var vim = MultiplayerManager.Instance.InputManager;
            if (playerFarming != null && VirtualInputManager.IsRemoteControlledPlayer(playerFarming))
            {
                __result = !vim.Remote.UsingMouse;
                return false;
            }

            Player localPlayer = VirtualInputManager.GetLocalRewiredPlayer();
            if (localPlayer != null)
            {
                Controller last = localPlayer.controllers.GetLastActiveController();
                __result = last != null && last.type == ControllerType.Joystick;
                return false;
            }

            return true;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(GeneralInputSource), nameof(GeneralInputSource.GetAnyButton))]
        private static bool Prefix_GetAnyButton(PlayerFarming playerFarming, ref bool __result)
        {
            if (!IsActiveSession) return true;

            var vim = MultiplayerManager.Instance.InputManager;
            if (playerFarming != null && VirtualInputManager.IsRemoteControlledPlayer(playerFarming))
            {
                __result = vim.Remote.GetAnyButtonHeld();
                return false;
            }

            return true;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(RewiredGameplayInputSource), nameof(RewiredGameplayInputSource.GetAnyButtonDownExcludingMouse))]
        private static bool Prefix_GetAnyButtonDownExcludingMouse(PlayerFarming playerFarming, ref bool __result)
        {
            if (!IsActiveSession) return true;

            var vim = MultiplayerManager.Instance.InputManager;
            if (playerFarming != null && VirtualInputManager.IsRemoteControlledPlayer(playerFarming))
            {
                __result = vim.Remote.GetAnyButtonDown();
                return false;
            }

            return true;
        }

        /// <summary>
        /// Prevent binding-overlap checks from blocking remote player attacks/dodges
        /// because remote players use logical action IDs, not local controller bindings.
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(RewiredGameplayInputSource), "OverlapsWithBinding")]
        private static bool Prefix_OverlapsWithBinding(PlayerFarming playerFarming, ref bool __result)
        {
            if (!IsActiveSession) return true;

            if (playerFarming != null && VirtualInputManager.IsRemoteControlledPlayer(playerFarming))
            {
                __result = false;
                return false;
            }

            return true;
        }

        /// <summary>
        /// Ensure both Lamb and Goat have valid keyboard/mouse aiming flags and Rewired players
        /// even when neither PC has 2 physical controllers plugged in!
        /// </summary>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(CoopManager), nameof(CoopManager.RefreshCoopPlayerRewired))]
        private static void Postfix_RefreshCoopPlayerRewired()
        {
            if (!IsActiveSession) return;

            Player p0 = VirtualInputManager.GetLocalRewiredPlayer();
            if (p0 == null) return;

            var vim = MultiplayerManager.Instance.InputManager;
            for (int i = 0; i < PlayerFarming.playersCount; i++)
            {
                PlayerFarming pf = PlayerFarming.players[i];
                if (pf == null || !pf.gameObject.activeSelf) continue;

                if (VirtualInputManager.IsLocalControlledPlayer(pf))
                {
                    pf.rewiredPlayer = p0;
                    pf.canUseKeyboard = p0.controllers.hasKeyboard;
                }
                else
                {
                    pf.canUseKeyboard = vim.Remote.UsingMouse;
                }
            }
        }

        /// <summary>
        /// Prevent the game from resetting Rewired back to solo play while an online session is active.
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(UICoopAssignController), nameof(UICoopAssignController.SetInputForSoloPlay))]
        private static bool Prefix_SetInputForSoloPlay()
        {
            if (IsActiveSession)
            {
                return false;
            }
            return true;
        }

        /// <summary>
        /// CRITICAL FIX: PlayerFarming.Update() automatically calls CoopManager.RemovePlayerFromMenu()
        /// whenever Player 2 (Goat) has 0 local physical joysticks and no local keyboard!
        /// Block automatic removal while an online co-op session is active so the remote Goat stays spawned.
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(CoopManager), nameof(CoopManager.RemovePlayerFromMenu))]
        private static bool Prefix_RemovePlayerFromMenu()
        {
            if (IsActiveSession)
            {
                return false;
            }
            return true;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(CoopManager), nameof(CoopManager.RemoveCoopPlayer))]
        private static bool Prefix_RemoveCoopPlayer()
        {
            if (IsActiveSession)
            {
                return false;
            }
            return true;
        }
    }
}
