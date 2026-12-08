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
    /// Full-world authoritative synchronization patches:
    /// - Health.DealDamage & Health.Kill (enemies, bosses, players, destructibles: trees/rocks/pots/grass)
    /// - PlayerWeapon.DoAttack, PlayerSpells.CastSpell, PlayerRelic.UseRelic (all player attacks & abilities)
    /// - Projectile.CreateProjectiles / CreatePlayerProjectiles (1:1 synced projectiles)
    /// - InventoryItem.Spawn & PickUp.PickMeUp (1:1 synced loot & drops)
    /// - Interactor.Interact (all world interactions: chests, shrines, podiums, crops, followers)
    /// - MMConversation.HandleNextClicked & Close (dialogue lockstep)
    /// - MapManager.EnterNode (crusade map lockstep)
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

            // On Client, Host is authoritative for all damage (enemies, players, destructibles).
            // Only apply damage when triggered by Host's authoritative DamageEvent packet!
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
        private static bool Prefix_CreateProjectilesShort()
        {
            if (IsClient && Sync != null && Mgr.SyncProjectiles && !Sync.IsApplyingRemoteProjectile)
                return false;
            return true;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Projectile), nameof(Projectile.CreateProjectiles), new Type[] { typeof(int), typeof(Health), typeof(Vector3), typeof(float), typeof(float), typeof(float), typeof(bool), typeof(Action<List<Projectile>>) })]
        private static bool Prefix_CreateProjectilesFull()
        {
            if (IsClient && Sync != null && Mgr.SyncProjectiles && !Sync.IsApplyingRemoteProjectile)
                return false;
            return true;
        }

        #endregion

        #region 4. Authoritative Pickups & Loot Drops (InventoryItem.Spawn & PickUp.PickMeUp)

        [HarmonyPrefix]
        [HarmonyPatch(typeof(InventoryItem), nameof(InventoryItem.Spawn), new Type[] { typeof(InventoryItem.ITEM_TYPE), typeof(int), typeof(Vector3), typeof(float), typeof(Action<PickUp>) })]
        private static bool Prefix_InventoryItemSpawn(ref PickUp __result)
        {
            if (IsClient && Sync != null && Mgr.SyncPickups && !Sync.IsApplyingRemotePickup)
            {
                // Suppress local random loot drops on Client; Host broadcasts every real spawn 1:1
                __result = null;
                return false;
            }
            return true;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(InventoryItem), nameof(InventoryItem.Spawn), new Type[] { typeof(InventoryItem.ITEM_TYPE), typeof(int), typeof(Vector3), typeof(float), typeof(Action<PickUp>) })]
        private static void Postfix_InventoryItemSpawn(
            InventoryItem.ITEM_TYPE type,
            int quantity,
            Vector3 position,
            float StartSpeed,
            PickUp __result)
        {
            if (IsHost && Sync != null && Mgr.SyncPickups && __result != null)
            {
                Sync.RegisterHostPickup(__result, type, quantity, position, StartSpeed);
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

        #endregion

        #region 5. World Interactions (Chests, Shrines, Trees, Rocks, Crops, Podiums, Followers)

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Interactor), "Interact", new Type[] { typeof(Interaction) })]
        private static bool Prefix_InteractorInteract(Interactor __instance, Interaction interaction)
        {
            if (interaction == null || Sync == null || !Mgr.SyncInteractions || Sync.IsApplyingRemoteInteraction)
                return true;

            StateMachine sm = __instance != null ? __instance.GetComponent<StateMachine>() : null;
            PlayerFarming pf = sm != null ? sm.GetComponent<PlayerFarming>() : null;

            // CRITICAL: Never let the REMOTE player's character open a personal menu (build, kitchen,
            // follower wheel, shop, wardrobe, etc.) on the LOCAL player's screen!
            if (pf != null && Input.VirtualInputManager.IsRemoteControlledPlayer(pf) && FullWorldSync.IsPersonalMenuInteraction(interaction))
            {
                return false;
            }

            if (IsHost)
            {
                // Host broadcasts Lamb's important/shared interactions (player 0) to Client.
                if (pf == null || pf.isLamb)
                {
                    Sync.BroadcastInteraction(interaction, sm);
                }
                return true;
            }

            if (IsClient)
            {
                // Allow Client's local Goat (players[1]) to chop trees, mine rocks, open personal menus locally, and interact.
                // Relay only important/shared interactions to Host (personal menus stay local; results sync via StructureEvent).
                if (pf != null && !pf.isLamb)
                {
                    Sync.BroadcastInteraction(interaction, sm);
                    return true;
                }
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

        #region 7. Tarot Cards & Cult Upgrades Sync

        [HarmonyPostfix]
        [HarmonyPatch(typeof(TrinketManager), nameof(TrinketManager.AddTrinket))]
        private static void Postfix_AddTrinket(TarotCards.TarotCard card, PlayerFarming playerFarming)
        {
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
