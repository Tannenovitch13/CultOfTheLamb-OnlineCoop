using System;
using System.Collections.Generic;
using COTLOnlineCoop.Protocol;
using COTLOnlineCoop.Sync;
using HarmonyLib;
using Map;
using MMTools;
using UnityEngine;

namespace COTLOnlineCoop.Patches
{
    /// <summary>
    /// Full-world authoritative synchronization patches (v2.6.0 — Opus audited):
    /// - Health.DealDamage & Health.Kill (enemies, bosses, players, destructibles)
    /// - PlayerWeapon.DoAttack, PlayerSpells.CastSpell, PlayerRelic.UseRelic
    /// - Projectile.CreateProjectiles (enemy/boss shots)
    /// - InventoryItem.Spawn (ghost-recycle on Client so chest coroutines NEVER NRE + deferred LateUpdate Host broadcast!)
    /// - PickUp.SetInitialSpeedAndDiraction & PickUp.PickMeUp
    /// - Interaction_Chest.Reveal / RevealBossReward & Interaction_ChestBossRoom.Reveal
    /// - Interactor.Interact (single-authority Goat request -> Host execute -> Client replay; personal menus stay local)
    /// - MMConversation.HandleNextClicked & Close
    /// - MapManager.EnterNode
    /// - TrinketManager.AddTrinket (owner-only grant to prevent duplicate/divergent tarot rolls)
    /// - UpgradeSystem.UnlockAbility
    /// </summary>
    [HarmonyPatch]
    public static class FullSyncPatches
    {
        private static MultiplayerManager Mgr => MultiplayerManager.Instance;
        private static FullWorldSync Sync => Mgr?.FullSync;
        private static bool IsHost => Mgr != null && Mgr.IsConnectedSession && Mgr.Role == NetRole.Host;
        private static bool IsClient => Mgr != null && Mgr.IsConnectedSession && Mgr.Role == NetRole.Client;

        #region 1. Authoritative Damage & Destructibles (Health.DealDamage / Kill)

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Health), nameof(Health.DealDamage))]
        private static bool Prefix_HealthDealDamage(Health __instance, ref bool __result)
        {
            if (!IsClient || Sync == null || !Mgr.SyncCombatAndDamage)
                return true;

            if (Sync.IsApplyingRemoteDamage)
                return true;

            __result = false;
            return false;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(Health), nameof(Health.DealDamage))]
        private static void Postfix_HealthDealDamage(
            Health __instance,
            float Damage,
            GameObject Attacker,
            Vector3 AttackLocation,
            bool BreakBlocking,
            Health.AttackTypes AttackType,
            Health.AttackFlags AttackFlags,
            bool __result)
        {
            if (!IsHost || Sync == null || !Mgr.SyncCombatAndDamage)
                return;

            if (!__result || __instance == null)
                return;

            Sync.BroadcastDamageEvent(
                __instance,
                Damage,
                Attacker,
                AttackLocation,
                BreakBlocking,
                AttackType,
                AttackFlags,
                killed: __instance.HP <= 0f);
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Health), nameof(Health.Kill))]
        private static bool Prefix_HealthKill(Health __instance)
        {
            if (!IsClient || Sync == null || !Mgr.SyncCombatAndDamage)
                return true;

            return Sync.IsApplyingRemoteDamage;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(Health), nameof(Health.Kill))]
        private static void Postfix_HealthKill(Health __instance)
        {
            if (!IsHost || Sync == null || !Mgr.SyncCombatAndDamage || __instance == null)
                return;

            Sync.BroadcastDamageEvent(
                __instance,
                99999f,
                __instance.gameObject,
                __instance.transform.position,
                breakBlocking: true,
                Health.AttackTypes.Melee,
                (Health.AttackFlags)0,
                killed: true);
        }

        #endregion

        #region 2. Player Combat Actions (Melee Attacks, Spells/Curses, Relics)

        [HarmonyPostfix]
        [HarmonyPatch(typeof(PlayerWeapon), nameof(PlayerWeapon.DoAttack))]
        private static void Postfix_PlayerWeaponDoAttack(PlayerWeapon __instance)
        {
            if (!IsHost || Sync == null || !Mgr.SyncCombatAndDamage || __instance == null)
                return;

            PlayerFarming pf = __instance.GetComponent<PlayerFarming>();
            if (pf != null)
            {
                Sync.BroadcastCombatAction(pf, CombatActionKind.MeleeAttack, (int)pf.currentWeapon, pf.state != null ? pf.state.facingAngle : 0f);
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(PlayerSpells), nameof(PlayerSpells.CastSpell))]
        private static void Postfix_PlayerSpellsCastSpell(PlayerSpells __instance, EquipmentType curseType)
        {
            if (!IsHost || Sync == null || !Mgr.SyncCombatAndDamage || __instance == null)
                return;

            PlayerFarming pf = __instance.GetComponent<PlayerFarming>();
            if (pf != null)
            {
                Sync.BroadcastCombatAction(pf, CombatActionKind.CastSpell, (int)curseType, __instance.AimAngle);
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(PlayerRelic), nameof(PlayerRelic.UseRelic))]
        private static void Postfix_PlayerRelicUseRelic(PlayerRelic __instance, RelicType relicType)
        {
            if (!IsHost || Sync == null || !Mgr.SyncCombatAndDamage || __instance == null)
                return;

            PlayerFarming pf = __instance.GetComponent<PlayerFarming>();
            if (pf != null)
            {
                Sync.BroadcastCombatAction(pf, CombatActionKind.UseRelic, (int)relicType, pf.state != null ? pf.state.facingAngle : 0f);
            }
        }

        #endregion

        #region 3. Authoritative Projectiles (Prevent Desynced Local Enemy Shots on Client)

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Projectile), nameof(Projectile.CreateProjectiles), new Type[] { typeof(int), typeof(Health), typeof(Vector3), typeof(bool) })]
        private static bool Prefix_CreateProjectilesShort(Health owner)
        {
            if (owner != null && owner.team == Health.Team.PlayerTeam)
                return true;
            if (IsClient && Sync != null && Mgr.SyncProjectiles && !Sync.IsApplyingRemoteProjectile)
                return false;
            return true;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Projectile), nameof(Projectile.CreateProjectiles), new Type[] { typeof(int), typeof(Health), typeof(Vector3), typeof(float), typeof(float), typeof(float), typeof(bool), typeof(Action<List<Projectile>>) })]
        private static bool Prefix_CreateProjectilesFull(Health owner)
        {
            if (owner != null && owner.team == Health.Team.PlayerTeam)
                return true;
            if (IsClient && Sync != null && Mgr.SyncProjectiles && !Sync.IsApplyingRemoteProjectile)
                return false;
            return true;
        }

        #endregion

        #region 4. Authoritative Pickups, Chests & Loot Drops (Opus P0-1/P0-2/P0-3 Fixes!)

        /// <summary>
        /// Opus P0-1/P0-2/P0-3 FIX:
        /// - Never return null on Client (Interaction_Chest calls .SetInitialSpeedAndDiraction() & .GetComponent() directly on the result!).
        ///   Instead, let Client spawn a temporary pickup and queue it as a ghost recycled cleanly in LateUpdate().
        /// - On Host, wrap the Action&lt;PickUp&gt; callback so EVERY item in quantity loops (sync & async ObjectPool.Spawn)
        ///   is queued and broadcast in LateUpdate() AFTER chests configure velocity, MagnetDistance, and FoundItemPickUp fields!
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(InventoryItem), nameof(InventoryItem.Spawn), new Type[] { typeof(InventoryItem.ITEM_TYPE), typeof(int), typeof(Vector3), typeof(float), typeof(Action<PickUp>) })]
        private static void Prefix_InventoryItemSpawn(
            InventoryItem.ITEM_TYPE __0,
            float __3,
            ref Action<PickUp> __4,
            out Action<PickUp> __state)
        {
            __state = null;
            if (Sync == null || !Mgr.SyncPickups) return;

            FullWorldSync sync = Sync;
            InventoryItem.ITEM_TYPE type = __0;
            float speed = __3;
            Action<PickUp> track = null;

            if (IsHost)
            {
                track = p => sync.QueueHostPickup(p, type, speed);
            }
            else if (IsClient && !sync.IsApplyingRemotePickup)
            {
                track = sync.QueueClientGhostPickup;
            }

            if (track == null) return;

            Action<PickUp> original = __4;
            __4 = p =>
            {
                // Opus diff review #2: Track BEFORE original callback so velocity set inside original is captured!
                track(p);
                original?.Invoke(p);
            };
            __state = track;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(InventoryItem), nameof(InventoryItem.Spawn), new Type[] { typeof(InventoryItem.ITEM_TYPE), typeof(int), typeof(Vector3), typeof(float), typeof(Action<PickUp>) })]
        private static void Postfix_InventoryItemSpawn(PickUp __result, Action<PickUp> __state)
        {
            if (__result != null)
            {
                __state?.Invoke(__result);
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(PickUp), nameof(PickUp.SetInitialSpeedAndDiraction))]
        private static void Postfix_PickUpSetSpeedDir(PickUp __instance, float __0, float __1)
        {
            if (IsHost && Sync != null && __instance != null)
            {
                Sync.SetQueuedPickupVelocity(__instance, __0, __1);
            }
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(PickUp), nameof(PickUp.PickMeUp))]
        private static bool Prefix_PickUpPickMeUp(PickUp __instance)
        {
            if (IsHost && Sync != null && Mgr.SyncPickups && __instance != null)
            {
                Sync.BroadcastHostPickupCollected(__instance);
                return true;
            }

            if (IsClient && Sync != null && Mgr.SyncPickups && !Sync.IsApplyingRemotePickup)
            {
                // Let Host confirm pickup collection so both players stay 100% synced
                return false;
            }

            return true;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(Interaction_Chest), nameof(Interaction_Chest.Reveal))]
        private static void Postfix_ChestReveal(Interaction_Chest __instance)
        {
            if (IsHost && Sync != null && __instance != null)
            {
                Sync.BroadcastChestState(__instance, opened: true);
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(Interaction_Chest), nameof(Interaction_Chest.RevealBossReward))]
        private static void Postfix_ChestRevealBossReward(Interaction_Chest __instance)
        {
            if (IsHost && Sync != null && __instance != null)
            {
                Sync.BroadcastChestState(__instance, opened: true);
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(Interaction_ChestBossRoom), nameof(Interaction_ChestBossRoom.Reveal))]
        private static void Postfix_BossRoomChestReveal(Interaction_ChestBossRoom __instance)
        {
            if (IsHost && Sync != null && __instance != null)
            {
                Sync.BroadcastBossRoomChestState(__instance);
            }
        }

        #endregion

        #region 5. World Interactions (Single-Authority Shared Interactions; Personal Menus Local)

        /// <summary>
        /// Opus P0-6 FIX:
        /// - Personal menus (build, cooking, follower wheel, shops, wardrobe, etc.) stay strictly local on whoever opened them.
        /// - Shared interactions (chests, shrines, podiums, doors, revives, trees, rocks, bosses):
        ///   * On Host: Goat (players[1]) acts ONLY via InteractionEvent packets (never double-fires from simulated input!).
        ///   * On Client: Client requests shared interactions via InteractionEvent (throttled) and waits for Host replay so
        ///     nothing executes twice or diverges!
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(Interactor), "Interact", new Type[] { typeof(Interaction) })]
        private static bool Prefix_InteractorInteract(Interactor __instance, Interaction interaction)
        {
            if (interaction == null || Sync == null || !Mgr.SyncInteractions || Sync.IsApplyingRemoteInteraction)
                return true;

            StateMachine sm = __instance != null ? __instance.GetComponent<StateMachine>() : null;
            PlayerFarming pf = sm != null ? sm.GetComponent<PlayerFarming>() : null;

            if (pf != null && Input.VirtualInputManager.IsRemoteControlledPlayer(pf) && FullWorldSync.IsPersonalMenuInteraction(interaction))
            {
                return false;
            }

            if (IsHost)
            {
                // Goat's shared interactions are driven strictly by Client's InteractionEvent request (zero double-fire!)
                if (pf != null && !pf.isLamb)
                {
                    return false;
                }
                Sync.BroadcastInteraction(interaction, sm);
                return true;
            }

            if (IsClient)
            {
                if (pf == null || pf.isLamb)
                {
                    return false;
                }
                if (FullWorldSync.IsPersonalMenuInteraction(interaction))
                {
                    return true;
                }

                // Request Host to execute this shared interaction once & echo back
                Sync.RequestSharedInteractionFromClient(interaction, sm);
                return false;
            }

            return true;
        }

        #endregion

        #region 6. Conversations & Crusade Map Lockstep

        [HarmonyPostfix]
        [HarmonyPatch(typeof(MMConversation), "HandleNextClicked")]
        private static void Postfix_ConversationNext()
        {
            if (IsHost && Sync != null)
            {
                Sync.BroadcastConversationEvent(ConversationEventKind.NextLine);
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(MMConversation), nameof(MMConversation.Close))]
        private static void Postfix_ConversationClose()
        {
            if (IsHost && Sync != null)
            {
                Sync.BroadcastConversationEvent(ConversationEventKind.Close);
            }
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MapManager), nameof(MapManager.EnterNode))]
        private static bool Prefix_MapEnterNode(Node mapNode)
        {
            if (IsClient && Sync != null && !Sync.IsApplyingRemoteMapNode)
            {
                return false;
            }
            return true;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(MapManager), nameof(MapManager.EnterNode))]
        private static void Postfix_MapEnterNode(Node mapNode)
        {
            if (IsHost && Sync != null && mapNode != null)
            {
                Sync.BroadcastCrusadeMapNode(mapNode);
            }
        }

        #endregion

        #region 7. Tarot Cards & Cult Upgrades Sync (Opus P1-4: Owner-Only Grant)

        [HarmonyPrefix]
        [HarmonyPatch(typeof(TrinketManager), nameof(TrinketManager.AddTrinket))]
        private static bool Prefix_AddTrinket(PlayerFarming playerFarming)
        {
            if (Mgr == null || !Mgr.IsConnectedSession || Sync == null || Sync.IsApplyingRemoteTrinket || playerFarming == null)
                return true;

            // Only the machine that owns this player rolls/grants the tarot card; the other machine receives TrinketSync!
            return !Input.VirtualInputManager.IsRemoteControlledPlayer(playerFarming);
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(TrinketManager), nameof(TrinketManager.AddTrinket))]
        private static void Postfix_AddTrinket(TarotCards.TarotCard card, PlayerFarming playerFarming, bool __runOriginal)
        {
            if (!__runOriginal) return;
            if (Mgr != null && Mgr.IsConnectedSession && Sync != null && !Sync.IsApplyingRemoteTrinket && card != null)
            {
                Sync.BroadcastTrinketAdded(card, playerFarming);
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(UpgradeSystem), nameof(UpgradeSystem.UnlockAbility))]
        private static void Postfix_UnlockAbility(UpgradeSystem.Type Type, bool __result)
        {
            if (__result && Mgr != null && Mgr.IsConnectedSession && Sync != null && !Sync.IsApplyingRemoteUpgrade)
            {
                Sync.BroadcastUpgradeUnlocked(Type);
            }
        }

        #endregion
    }
}
