using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using COTLOnlineCoop.Protocol;
using Data.Serialization;
using HarmonyLib;
using Map;
using MessagePack;
using MMBiomeGeneration;
using MMTools;
using Spine.Unity;
using UnityEngine;

namespace COTLOnlineCoop.Sync
{
    /// <summary>
    /// Comprehensive authoritative synchronization engine (v2.6.0 — Opus audited):
    /// - Room-tagged enemy sync (Health-keyed smoothing, strict TypeHash, no false kills)
    /// - Enemy/boss projectiles (deduplicated async spawns, no double player shots)
    /// - Deferred LateUpdate pickup sync (ghost recycle on Client so chests NEVER NRE, full velocity + FoundItemPickUp sync!)
    /// - Dungeon reward chests (Interaction_Chest / Interaction_ChestBossRoom visual reveal & open sync)
    /// - Weapon / Curse / Relic podium sync (exact Type, WeaponLevel, Relic, icon without re-rolling)
    /// - Base structure inventory sync (Resource Collection Chests, Silos, Refineries, Offering Chests at 2 Hz)
    /// - Single-authority shared interactions (Goat requests -> Host executes once -> Client replays)
    /// - Reliable room-packet queue so loot/chests arriving mid-ChangeRoomRoutine are never lost!
    /// </summary>
    public sealed class FullWorldSync
    {
        private sealed class NetIdBox
        {
            public int Id;
        }

        private sealed class PendingPickup
        {
            public InventoryItem.ITEM_TYPE Type;
            public float Speed;
            public float Dir;
            public bool HasDir;
        }

        private sealed class QueuedRoomPacket
        {
            public PacketType Type;
            public int Seed;
            public int RoomX;
            public int RoomY;
            public byte[] Body;
        }

        private readonly MultiplayerManager _mgr;

        // Guard flags to prevent feedback loops when applying remote Host events on Client
        public bool IsApplyingRemoteDamage { get; private set; }
        public bool IsApplyingRemoteCombatAction { get; private set; }
        public bool IsApplyingRemotePickup { get; private set; }
        public bool IsApplyingRemoteProjectile { get; private set; }
        public bool IsApplyingRemoteStructure { get; private set; }
        public bool IsApplyingRemoteInteraction { get; private set; }
        public bool IsApplyingRemoteConversation { get; private set; }
        public bool IsApplyingRemoteMapNode { get; private set; }
        public bool IsApplyingRemoteTrinket { get; private set; }
        public bool IsApplyingRemoteUpgrade { get; private set; }

        // Live sync stats for UI
        public int SyncedEnemiesCount { get; private set; }
        public int SyncedProjectilesCount { get; private set; }
        public int SyncedPickupsCount { get; private set; }
        public int SyncedFollowersCount { get; private set; }

        // Host-side ID assignment & deferred spawn queues (Opus P0-1/P0-2/P0-3)
        private int _nextProjectileId = 1;
        private int _nextPickupId = 1;
        private readonly ConditionalWeakTable<Projectile, NetIdBox> _hostProjIds = new ConditionalWeakTable<Projectile, NetIdBox>();
        private readonly ConditionalWeakTable<PickUp, NetIdBox> _hostPickupIds = new ConditionalWeakTable<PickUp, NetIdBox>();
        private readonly Dictionary<PickUp, PendingPickup> _pendingHostPickups = new Dictionary<PickUp, PendingPickup>();
        private readonly HashSet<PickUp> _clientGhostPickups = new HashSet<PickUp>();
        private readonly Dictionary<int, float> _deathSent = new Dictionary<int, float>();
        private readonly Dictionary<int, float> _interactionThrottle = new Dictionary<int, float>();
        private readonly Dictionary<int, int> _structureInvHashes = new Dictionary<int, int>();

        // Client-side tracked remote objects (Opus P1-1: Health-keyed smoothing & anim cache!)
        private readonly Dictionary<int, Projectile> _clientProjectiles = new Dictionary<int, Projectile>();
        private readonly HashSet<int> _pendingProjIds = new HashSet<int>();
        private readonly Dictionary<int, PickUp> _clientPickups = new Dictionary<int, PickUp>();
        private readonly HashSet<int> _collectedEarlyPickups = new HashSet<int>();
        private readonly Dictionary<Health, string> _lastEnemyAnim = new Dictionary<Health, string>();
        private readonly Dictionary<Health, Vector3> _enemyTargetPos = new Dictionary<Health, Vector3>();
        private readonly List<Health> _deadEnemyKeysScratch = new List<Health>();
        private readonly Dictionary<int, string> _lastFollowerAnim = new Dictionary<int, string>();
        private readonly HashSet<int> _seenProjIdsScratch = new HashSet<int>();
        private readonly List<int> _toRemoveProjScratch = new List<int>();
        private readonly List<QueuedRoomPacket> _queuedRoomPackets = new List<QueuedRoomPacket>();

        // Cached component lookups
        private readonly ConditionalWeakTable<Health, SkeletonAnimation> _enemySpineCache = new ConditionalWeakTable<Health, SkeletonAnimation>();
        private readonly ConditionalWeakTable<Health, UnitObject> _enemyUnitCache = new ConditionalWeakTable<Health, UnitObject>();
        private readonly ConditionalWeakTable<Health, StateMachine> _enemyStateCache = new ConditionalWeakTable<Health, StateMachine>();

        private static readonly AccessTools.FieldRef<Interaction_WeaponSelectionPodium, int> PodiumWeaponLevelRef =
            AccessTools.FieldRefAccess<Interaction_WeaponSelectionPodium, int>("WeaponLevel");
        private static readonly AccessTools.FieldRef<Interaction_WeaponSelectionPodium, Material> PodiumWeaponMatRef =
            AccessTools.FieldRefAccess<Interaction_WeaponSelectionPodium, Material>("WeaponMaterial");
        private static readonly AccessTools.FieldRef<Interaction_WeaponSelectionPodium, Material> PodiumCurseMatRef =
            AccessTools.FieldRefAccess<Interaction_WeaponSelectionPodium, Material>("CurseMaterial");

        private float _enemyTickTimer;
        private float _projectileTickTimer;
        private float _followerTickTimer;
        private float _podiumTickTimer;
        private float _structureInvTimer;

        private const float EnemyTickInterval = 1f / 20f;      // 20 Hz
        private const float ProjectileTickInterval = 1f / 20f; // 20 Hz
        private const float FollowerTickInterval = 1f / 10f;   // 10 Hz
        private const float PodiumTickInterval = 1.0f;         // 1 Hz
        private const float StructureInvInterval = 0.5f;       // 2 Hz

        private bool _structureEventsWired;

        public FullWorldSync(MultiplayerManager mgr)
        {
            _mgr = mgr;
        }

        public void WireStaticEvents()
        {
            if (_structureEventsWired) return;
            _structureEventsWired = true;
            StructureManager.OnStructureAdded = (StructureManager.StructureChanged)Delegate.Combine(StructureManager.OnStructureAdded, new StructureManager.StructureChanged(OnStructureAdded));
            StructureManager.OnStructureRemoved = (StructureManager.StructureChanged)Delegate.Combine(StructureManager.OnStructureRemoved, new StructureManager.StructureChanged(OnStructureRemoved));
            StructureManager.OnStructureMoved = (StructureManager.StructureChanged)Delegate.Combine(StructureManager.OnStructureMoved, new StructureManager.StructureChanged(OnStructureMoved));
            StructureManager.OnStructureUpgraded = (StructureManager.StructureChanged)Delegate.Combine(StructureManager.OnStructureUpgraded, new StructureManager.StructureChanged(OnStructureUpgraded));
        }

        public void UnwireStaticEvents()
        {
            if (!_structureEventsWired) return;
            _structureEventsWired = false;
            StructureManager.OnStructureAdded = (StructureManager.StructureChanged)Delegate.Remove(StructureManager.OnStructureAdded, new StructureManager.StructureChanged(OnStructureAdded));
            StructureManager.OnStructureRemoved = (StructureManager.StructureChanged)Delegate.Remove(StructureManager.OnStructureRemoved, new StructureManager.StructureChanged(OnStructureRemoved));
            StructureManager.OnStructureMoved = (StructureManager.StructureChanged)Delegate.Remove(StructureManager.OnStructureMoved, new StructureManager.StructureChanged(OnStructureMoved));
            StructureManager.OnStructureUpgraded = (StructureManager.StructureChanged)Delegate.Remove(StructureManager.OnStructureUpgraded, new StructureManager.StructureChanged(OnStructureUpgraded));
        }

        public void ResetSceneCaches(bool clearQueuedPackets = true)
        {
            _clientProjectiles.Clear();
            _pendingProjIds.Clear();
            _clientPickups.Clear();
            _pendingHostPickups.Clear();
            _clientGhostPickups.Clear();
            _lastEnemyAnim.Clear();
            _enemyTargetPos.Clear();
            _lastFollowerAnim.Clear();
            _deathSent.Clear();
            _interactionThrottle.Clear();
            _structureInvHashes.Clear();
            if (clearQueuedPackets)
            {
                _queuedRoomPackets.Clear();
                _collectedEarlyPickups.Clear();
            }
            SyncedEnemiesCount = 0;
            SyncedProjectilesCount = 0;
            SyncedPickupsCount = 0;
            SyncedFollowersCount = 0;
        }

        #region Room Tagging & Reliable Room Queue (Opus B #7)

        private static void WriteCurrentRoomTag(BinaryWriter w)
        {
            var bg = BiomeGenerator.Instance;
            if (bg != null && bg.CurrentRoom != null)
            {
                w.Write(bg.Seed);
                w.Write(bg.CurrentX);
                w.Write(bg.CurrentY);
            }
            else
            {
                w.Write(0);
                w.Write(0);
                w.Write(0);
            }
        }

        private bool ReadRoomTagMatches(BinaryReader r, out int seed, out int x, out int y)
        {
            seed = r.ReadInt32();
            x = r.ReadInt32();
            y = r.ReadInt32();
            var bg = BiomeGenerator.Instance;
            if (bg == null || bg.CurrentRoom == null)
            {
                return seed == 0;
            }
            return !_mgr.RoomChanging && bg.Seed == seed && bg.CurrentX == x && bg.CurrentY == y;
        }

        private void QueueReliableRoomPacket(PacketType type, int seed, int x, int y, BinaryReader r)
        {
            if (seed == 0) return; // Don't queue non-dungeon packets
            if (_queuedRoomPackets.Count >= 96) _queuedRoomPackets.RemoveAt(0);
            int remaining = (int)(r.BaseStream.Length - r.BaseStream.Position);
            if (remaining < 0) return;
            byte[] body = r.ReadBytes(remaining);
            _queuedRoomPackets.Add(new QueuedRoomPacket
            {
                Type = type,
                Seed = seed,
                RoomX = x,
                RoomY = y,
                Body = body
            });
        }

        public void DrainQueuedRoomPackets()
        {
            if (_queuedRoomPackets.Count == 0) return;
            var bg = BiomeGenerator.Instance;
            if (bg == null || bg.CurrentRoom == null || _mgr.RoomChanging) return;

            int curSeed = bg.Seed;
            int curX = bg.CurrentX;
            int curY = bg.CurrentY;

            var snapshot = new List<QueuedRoomPacket>(_queuedRoomPackets);
            _queuedRoomPackets.Clear();

            for (int i = 0; i < snapshot.Count; i++)
            {
                var q = snapshot[i];
                if (q.Seed != curSeed) continue; // Old dungeon
                if (q.RoomX != curX || q.RoomY != curY)
                {
                    // Still waiting for a later room in the same dungeon
                    _queuedRoomPackets.Add(q);
                    continue;
                }

                try
                {
                    using var ms = new MemoryStream(q.Body);
                    using var r = new BinaryReader(ms);
                    switch (q.Type)
                    {
                        case PacketType.PickupSpawn:
                            ApplyPickupSpawnBody(r);
                            break;
                        case PacketType.ChestSync:
                            ApplyChestStateBody(r);
                            break;
                        case PacketType.PodiumSync:
                            ApplyPodiumSyncBody(r);
                            break;
                        case PacketType.DamageEvent:
                            ApplyDamageEventBody(r);
                            break;
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"[FullWorldSync] DrainQueuedRoomPackets({q.Type}) error: {ex.Message}");
                }
            }
        }

        #endregion

        public void TickClientSmooth(float dt)
        {
            if (!_mgr.SyncEnemies || _enemyTargetPos.Count == 0)
                return;

            float t = Mathf.Clamp01(dt * 18f);
            _deadEnemyKeysScratch.Clear();

            foreach (var kv in _enemyTargetPos)
            {
                Health h = kv.Key;
                if (h == null || h.gameObject == null || !h.gameObject.activeInHierarchy || h.HP <= 0f)
                {
                    _deadEnemyKeysScratch.Add(h);
                    continue;
                }

                Vector3 target = kv.Value;
                float dist = Vector3.Distance(h.transform.position, target);
                if (dist > 3.5f)
                    h.transform.position = target;
                else if (dist > 0.04f)
                    h.transform.position = Vector3.Lerp(h.transform.position, target, t);
            }

            for (int i = 0; i < _deadEnemyKeysScratch.Count; i++)
            {
                Health dead = _deadEnemyKeysScratch[i];
                _enemyTargetPos.Remove(dead);
                _lastEnemyAnim.Remove(dead);
            }
        }

        public void TickHost(float dt)
        {
            if (_mgr.SyncEnemies)
            {
                _enemyTickTimer += dt;
                if (_enemyTickTimer >= EnemyTickInterval)
                {
                    _enemyTickTimer = 0f;
                    SendEnemiesFullTick();
                }
            }

            if (_mgr.SyncProjectiles)
            {
                _projectileTickTimer += dt;
                if (_projectileTickTimer >= ProjectileTickInterval)
                {
                    _projectileTickTimer = 0f;
                    SendProjectilesTick();
                }
            }

            if (_mgr.SyncFollowers && !LocationManager.LocationIsDungeon(PlayerFarming.Location))
            {
                _followerTickTimer += dt;
                if (_followerTickTimer >= FollowerTickInterval)
                {
                    _followerTickTimer = 0f;
                    SendFollowersTick();
                }
            }

            // Opus P0-4: Periodically sync active weapon/curse/relic podiums so Client never shows different rolls
            if (LocationManager.LocationIsDungeon(PlayerFarming.Location))
            {
                _podiumTickTimer += dt;
                if (_podiumTickTimer >= PodiumTickInterval)
                {
                    _podiumTickTimer = 0f;
                    SendPodiumsSync();
                }
            }
            else
            {
                // Opus P0-5: Periodically sync Base structure inventories (Resource Collection Chests, Silos, Refineries, Offering Chests!)
                _structureInvTimer += dt;
                if (_structureInvTimer >= StructureInvInterval)
                {
                    _structureInvTimer = 0f;
                    TickHostStructureInventories();
                }
            }
        }

        #region 1. Enemies & Bosses (Opus P0-8 & P1-1 Fixed)

        private void SendEnemiesFullTick()
        {
            List<Health> enemies = Health.team2;
            if (enemies == null || enemies.Count == 0)
            {
                SyncedEnemiesCount = 0;
                return;
            }

            // Filter to live active enemies first so we never send TypeHash=0 / (0,0) ghost entries!
            int validCount = 0;
            for (int i = 0; i < enemies.Count && validCount < 64; i++)
            {
                Health h = enemies[i];
                if (h != null && h.gameObject != null && h.gameObject.activeInHierarchy && h.HP > 0f)
                    validCount++;
            }

            SyncedEnemiesCount = validCount;
            if (validCount == 0) return;

            byte[] packet = PacketCodec.Build(PacketType.EnemiesStateTick, w =>
            {
                WriteCurrentRoomTag(w);
                w.Write(validCount);
                int written = 0;
                for (int i = 0; i < enemies.Count && written < validCount; i++)
                {
                    Health h = enemies[i];
                    if (h == null || h.gameObject == null || !h.gameObject.activeInHierarchy || h.HP <= 0f)
                        continue;

                    UnitObject unit = GetCachedUnit(h);
                    StateMachine sm = GetCachedState(h);
                    SkeletonAnimation spine = GetCachedSpine(h);

                    string animName = "";
                    bool animLoop = true;
                    float animTimeScale = 1f;
                    float scaleX = 1f;

                    if (spine != null && spine.AnimationState != null)
                    {
                        var track = spine.AnimationState.GetCurrent(0);
                        if (track != null && track.Animation != null)
                        {
                            animName = track.Animation.Name;
                            animLoop = track.Loop;
                            animTimeScale = track.TimeScale;
                        }
                        if (spine.skeleton != null)
                        {
                            scaleX = spine.skeleton.ScaleX;
                        }
                    }

                    Vector3 pos = h.transform.position;
                    var data = new EnemySyncData
                    {
                        Index = i,
                        TypeHash = h.gameObject.name.GetHashCode(),
                        PosX = pos.x,
                        PosY = pos.y,
                        PosZ = pos.z,
                        Vx = unit != null ? unit.vx : 0f,
                        Vy = unit != null ? unit.vy : 0f,
                        HP = h.HP,
                        TotalHP = h.totalHP,
                        FacingAngle = sm != null ? sm.facingAngle : 0f,
                        State = sm != null ? (int)sm.CURRENT_STATE : 0,
                        Alive = true,
                        Invincible = h.invincible,
                        AnimName = animName,
                        AnimLoop = animLoop,
                        AnimTimeScale = animTimeScale,
                        SkeletonScaleX = scaleX
                    };
                    data.Write(w);
                    written++;
                }
            });

            _mgr.ActiveTransport.Send(packet, reliable: false);
        }

        public void HandleEnemiesFullTick(BinaryReader r)
        {
            if (!ReadRoomTagMatches(r, out _, out _, out _))
                return; // Drop stale unreliable ticks from previous room!

            int count = r.ReadInt32();
            SyncedEnemiesCount = count;
            List<Health> localEnemies = Health.team2;

            for (int i = 0; i < count; i++)
            {
                EnemySyncData e = EnemySyncData.Read(r);
                // Opus P0-8: Ignore invalid/dead entries in unreliable tick (reliable DamageEvent owns kills!)
                if (e.TypeHash == 0 || !e.Alive || localEnemies == null || localEnemies.Count == 0)
                    continue;

                Health h = null;
                if (e.Index >= 0 && e.Index < localEnemies.Count)
                {
                    Health candidate = localEnemies[e.Index];
                    if (candidate != null && candidate.gameObject != null && candidate.gameObject.activeInHierarchy &&
                        candidate.HP > 0f && candidate.gameObject.name.GetHashCode() == e.TypeHash)
                    {
                        h = candidate;
                    }
                }

                if (h == null)
                {
                    h = FindClosestHealth(localEnemies, new Vector2(e.PosX, e.PosY), e.TypeHash, maxDist: 6.0f);
                }

                if (h == null || h.gameObject == null || h.HP <= 0f)
                    continue;

                // Opus P1-1: Key smoothing & anim cache by Health reference (never index!)
                Vector3 hostPos = new Vector3(e.PosX, e.PosY, e.PosZ);
                _enemyTargetPos[h] = hostPos;
                float dist = Vector3.Distance(h.transform.position, hostPos);
                if (dist > 3.5f)
                {
                    h.transform.position = hostPos;
                }

                UnitObject unit = GetCachedUnit(h);
                if (unit != null)
                {
                    unit.vx = e.Vx;
                    unit.vy = e.Vy;
                }

                if (!Mathf.Approximately(h.totalHP, e.TotalHP) && e.TotalHP > 0f)
                    h.totalHP = e.TotalHP;
                if (Mathf.Abs(h.HP - e.HP) > 0.05f && e.HP > 0f)
                    h.HP = e.HP;
                h.invincible = e.Invincible;

                StateMachine sm = GetCachedState(h);
                if (sm != null)
                {
                    sm.facingAngle = e.FacingAngle;
                    sm.LookAngle = e.FacingAngle;
                }

                if (!string.IsNullOrEmpty(e.AnimName))
                {
                    SkeletonAnimation spine = GetCachedSpine(h);
                    if (spine != null && spine.AnimationState != null)
                    {
                        if (spine.skeleton != null && Mathf.Abs(e.SkeletonScaleX) > 0.01f)
                        {
                            spine.skeleton.ScaleX = e.SkeletonScaleX;
                        }

                        _lastEnemyAnim.TryGetValue(h, out string prevAnim);
                        var currentTrack = spine.AnimationState.GetCurrent(0);
                        string currentAnimName = currentTrack?.Animation?.Name ?? "";

                        if (prevAnim != e.AnimName || currentAnimName != e.AnimName)
                        {
                            if (spine.skeleton?.Data?.FindAnimation(e.AnimName) != null)
                            {
                                var track = spine.AnimationState.SetAnimation(0, e.AnimName, e.AnimLoop);
                                if (track != null) track.TimeScale = e.AnimTimeScale;
                                _lastEnemyAnim[h] = e.AnimName;
                            }
                        }
                    }
                }
            }
        }

        private UnitObject GetCachedUnit(Health h)
        {
            if (!_enemyUnitCache.TryGetValue(h, out UnitObject unit))
            {
                unit = h.GetComponent<UnitObject>();
                if (unit != null) _enemyUnitCache.Add(h, unit);
            }
            return unit;
        }

        private StateMachine GetCachedState(Health h)
        {
            if (!_enemyStateCache.TryGetValue(h, out StateMachine sm))
            {
                sm = h.GetComponent<StateMachine>();
                if (sm != null) _enemyStateCache.Add(h, sm);
            }
            return sm;
        }

        private SkeletonAnimation GetCachedSpine(Health h)
        {
            if (!_enemySpineCache.TryGetValue(h, out SkeletonAnimation spine))
            {
                spine = h.GetComponentInChildren<SkeletonAnimation>();
                if (spine != null) _enemySpineCache.Add(h, spine);
            }
            return spine;
        }

        #endregion

        #region 2. Authoritative Combat Actions (Opus P0-7 Fixed)

        public void BroadcastCombatAction(PlayerFarming pf, CombatActionKind kind, int equipmentId, float aimAngle)
        {
            if (pf == null || !_mgr.IsConnectedSession || _mgr.Role != NetRole.Host)
                return;

            var pkt = new CombatActionPacket
            {
                PlayerIndex = (byte)(pf.isLamb ? 0 : 1),
                Kind = kind,
                EquipmentId = equipmentId,
                PosX = pf.transform.position.x,
                PosY = pf.transform.position.y,
                FacingAngle = pf.state != null ? pf.state.facingAngle : 0f,
                AimAngle = aimAngle
            };

            byte[] bytes = PacketCodec.Build(PacketType.CombatAction, w => pkt.Write(w));
            _mgr.ActiveTransport.Send(bytes, reliable: true);
        }

        public void HandleCombatAction(BinaryReader r)
        {
            CombatActionPacket pkt = CombatActionPacket.Read(r);
            // Opus P0-7: Client already executes Goat's melee, spells, and relics locally!
            if (pkt.PlayerIndex == 1)
                return;

            if (PlayerFarming.players == null || pkt.PlayerIndex >= PlayerFarming.players.Count)
                return;

            PlayerFarming pf = PlayerFarming.players[pkt.PlayerIndex];
            if (pf == null || !pf.gameObject.activeInHierarchy)
                return;

            IsApplyingRemoteCombatAction = true;
            try
            {
                if (pf.state != null)
                {
                    pf.state.facingAngle = pkt.FacingAngle;
                    pf.state.LookAngle = pkt.FacingAngle;
                }

                switch (pkt.Kind)
                {
                    case CombatActionKind.MeleeAttack:
                        if (pf.playerWeapon != null && pf.state != null && pf.state.CURRENT_STATE != StateMachine.State.Attacking)
                        {
                            pf.playerWeapon.DoAttack();
                        }
                        break;

                    case CombatActionKind.CastSpell:
                        if (pf.playerSpells != null)
                        {
                            pf.playerSpells.AimAngle = pkt.AimAngle;
                            EquipmentType curse = (EquipmentType)pkt.EquipmentId;
                            if (curse != EquipmentType.None)
                            {
                                pf.playerSpells.CastSpell(curse, autoAim: false, consumeAmmo: false, wasSpell: true);
                            }
                        }
                        break;

                    case CombatActionKind.UseRelic:
                        if (pf.playerRelic != null)
                        {
                            RelicType relic = (RelicType)pkt.EquipmentId;
                            if (relic != RelicType.None)
                            {
                                pf.playerRelic.UseRelic(relic, forceConsumableAnimation: false);
                            }
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[FullWorldSync] HandleCombatAction({pkt.Kind}) error: {ex.Message}");
            }
            finally
            {
                IsApplyingRemoteCombatAction = false;
            }
        }

        #endregion

        #region 3. Authoritative Damage & Destructibles (Opus P0-8 Fixed)

        public void BroadcastDamageEvent(
            Health target,
            float damage,
            GameObject attacker,
            Vector3 attackLocation,
            bool breakBlocking,
            Health.AttackTypes attackType,
            Health.AttackFlags attackFlags,
            bool killed)
        {
            if (target == null || !_mgr.IsConnectedSession || _mgr.Role != NetRole.Host)
                return;

            bool isKill = killed || target.HP <= 0f;
            if (isKill)
            {
                // Opus P0-8: Deduplicate deaths (DealDamage + Kill firing together) so Client never kills a neighbour!
                int instId = target.GetInstanceID();
                float now = Time.unscaledTime;
                if (_deathSent.TryGetValue(instId, out float prevTime) && now - prevTime < 1.0f)
                    return;
                _deathSent[instId] = now;
            }

            int teamIdx = -1;
            if (target.team == Health.Team.Team2 && Health.team2 != null)
            {
                teamIdx = Health.team2.IndexOf(target);
            }
            else if (target.team == Health.Team.PlayerTeam)
            {
                PlayerFarming victimPf = target.GetComponent<PlayerFarming>();
                if (victimPf != null) teamIdx = victimPf.isLamb ? 0 : 1;
            }

            int attackerPlayerIdx = -1;
            if (attacker != null)
            {
                PlayerFarming apf = attacker.GetComponentInParent<PlayerFarming>();
                if (apf != null) attackerPlayerIdx = apf.isLamb ? 0 : 1;
            }

            Vector3 pos = target.transform.position;
            var pkt = new DamageEventPacket
            {
                Team = (byte)target.team,
                TeamIndex = teamIdx,
                NameHash = target.gameObject.name.GetHashCode(),
                PosX = pos.x,
                PosY = pos.y,
                Damage = damage,
                AttackLocX = attackLocation.x,
                AttackLocY = attackLocation.y,
                AttackType = (int)attackType,
                AttackFlags = (int)attackFlags,
                BreakBlocking = breakBlocking,
                AttackerPlayerIdx = attackerPlayerIdx,
                ResultingHP = target.HP,
                Killed = isKill
            };

            byte[] bytes = PacketCodec.Build(PacketType.DamageEvent, w =>
            {
                WriteCurrentRoomTag(w);
                pkt.Write(w);
            });
            _mgr.ActiveTransport.Send(bytes, reliable: true);
        }

        public void HandleDamageEvent(BinaryReader r)
        {
            if (!ReadRoomTagMatches(r, out int seed, out int x, out int y))
            {
                QueueReliableRoomPacket(PacketType.DamageEvent, seed, x, y, r);
                return;
            }
            ApplyDamageEventBody(r);
        }

        private void ApplyDamageEventBody(BinaryReader r)
        {
            DamageEventPacket pkt = DamageEventPacket.Read(r);
            Health target = ResolveHealthTarget(pkt);
            if (target == null || target.gameObject == null || !target.gameObject.activeInHierarchy)
                return;

            GameObject attackerObj = null;
            if (pkt.AttackerPlayerIdx >= 0 && PlayerFarming.players != null && pkt.AttackerPlayerIdx < PlayerFarming.players.Count)
            {
                attackerObj = PlayerFarming.players[pkt.AttackerPlayerIdx]?.gameObject;
            }
            if (attackerObj == null) attackerObj = target.gameObject;

            Vector3 attackLoc = new Vector3(pkt.AttackLocX, pkt.AttackLocY, target.transform.position.z);

            IsApplyingRemoteDamage = true;
            try
            {
                if (pkt.Killed)
                {
                    target.invincible = false;
                    target.HP = Mathf.Min(target.HP, Mathf.Max(0.1f, pkt.Damage));
                    target.DealDamage(
                        Mathf.Max(pkt.Damage, target.HP + 10f),
                        attackerObj,
                        attackLoc,
                        pkt.BreakBlocking,
                        (Health.AttackTypes)pkt.AttackType,
                        dealDamageImmediately: true,
                        (Health.AttackFlags)pkt.AttackFlags);
                }
                else
                {
                    target.DealDamage(
                        pkt.Damage,
                        attackerObj,
                        attackLoc,
                        pkt.BreakBlocking,
                        (Health.AttackTypes)pkt.AttackType,
                        dealDamageImmediately: true,
                        (Health.AttackFlags)pkt.AttackFlags);
                    target.HP = pkt.ResultingHP;
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[FullWorldSync] HandleDamageEvent error: {ex.Message}");
            }
            finally
            {
                IsApplyingRemoteDamage = false;
            }
        }

        private static Health ResolveHealthTarget(in DamageEventPacket pkt)
        {
            Health.Team team = (Health.Team)pkt.Team;
            Vector2 hostPos = new Vector2(pkt.PosX, pkt.PosY);

            if (team == Health.Team.PlayerTeam)
            {
                if (pkt.TeamIndex >= 0 && PlayerFarming.players != null && pkt.TeamIndex < PlayerFarming.players.Count)
                    return PlayerFarming.players[pkt.TeamIndex]?.health;
                return null;
            }

            if (team == Health.Team.Team2 && Health.team2 != null)
            {
                if (pkt.TeamIndex >= 0 && pkt.TeamIndex < Health.team2.Count)
                {
                    Health byIdx = Health.team2[pkt.TeamIndex];
                    if (byIdx != null && byIdx.gameObject != null && byIdx.HP > 0f &&
                        byIdx.gameObject.name.GetHashCode() == pkt.NameHash)
                        return byIdx;
                }
                return FindClosestHealth(Health.team2, hostPos, pkt.NameHash, maxDist: 4.5f);
            }

            if (team == Health.Team.Neutral && Health.neutralTeam != null)
            {
                return FindClosestHealth(Health.neutralTeam, hostPos, pkt.NameHash, maxDist: 1.5f);
            }

            return FindClosestHealth(Health.allUnits, hostPos, pkt.NameHash, maxDist: 2.0f);
        }

        private static Health FindClosestHealth(List<Health> list, Vector2 pos, int nameHash, float maxDist)
        {
            if (list == null) return null;
            Health best = null;
            float bestDistSq = maxDist * maxDist;

            for (int i = 0; i < list.Count; i++)
            {
                Health h = list[i];
                // Opus P0-8: Strict nameHash + alive check so we NEVER match/kill the wrong enemy type!
                if (h == null || h.gameObject == null || !h.gameObject.activeInHierarchy || h.HP <= 0f)
                    continue;
                if (h.gameObject.name.GetHashCode() != nameHash)
                    continue;

                Vector3 p = h.transform.position;
                float dx = p.x - pos.x;
                float dy = p.y - pos.y;
                float dSq = dx * dx + dy * dy;
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    best = h;
                }
            }
            return best;
        }

        #endregion

        #region 4. Projectiles Sync (Opus P1-5: Skip Player Shots & Deduplicate Async Spawns)

        private void SendProjectilesTick()
        {
            List<Projectile> projs = Projectile.Projectiles;
            int validCount = 0;
            if (projs != null)
            {
                for (int i = 0; i < projs.Count; i++)
                {
                    Projectile p = projs[i];
                    // Opus P1-5: Player shots run natively on Client (CombatAction / local input); sync enemy/boss shots!
                    if (p != null && p.gameObject != null && p.gameObject.activeInHierarchy && p.team != Health.Team.PlayerTeam)
                        validCount++;
                }
            }

            if (validCount == 0)
            {
                if (SyncedProjectilesCount > 0)
                {
                    SyncedProjectilesCount = 0;
                    byte[] empty = PacketCodec.Build(PacketType.ProjectilesStateTick, w =>
                    {
                        WriteCurrentRoomTag(w);
                        w.Write(0);
                    });
                    _mgr.ActiveTransport.Send(empty, reliable: false);
                }
                return;
            }

            int sendCount = Math.Min(validCount, 96);
            SyncedProjectilesCount = sendCount;

            byte[] packet = PacketCodec.Build(PacketType.ProjectilesStateTick, w =>
            {
                WriteCurrentRoomTag(w);
                w.Write(sendCount);
                int written = 0;
                for (int i = 0; i < projs.Count && written < sendCount; i++)
                {
                    Projectile p = projs[i];
                    if (p == null || p.gameObject == null || !p.gameObject.activeInHierarchy || p.team == Health.Team.PlayerTeam)
                        continue;

                    if (!_hostProjIds.TryGetValue(p, out NetIdBox box))
                    {
                        box = new NetIdBox { Id = _nextProjectileId++ };
                        _hostProjIds.Add(p, box);
                    }

                    Vector3 pos = p.transform.position;
                    var data = new ProjectileSyncData
                    {
                        NetId = box.Id,
                        Team = (byte)p.team,
                        PosX = pos.x,
                        PosY = pos.y,
                        Angle = p.Angle,
                        Speed = p.Speed,
                        SpeedMultiplier = p.SpeedMultiplier,
                        TurningSpeed = p.turningSpeed
                    };
                    data.Write(w);
                    written++;
                }
            });

            _mgr.ActiveTransport.Send(packet, reliable: false);
        }

        public void HandleProjectilesTick(BinaryReader r)
        {
            if (!ReadRoomTagMatches(r, out _, out _, out _))
                return;

            int count = r.ReadInt32();
            SyncedProjectilesCount = count;
            _seenProjIdsScratch.Clear();

            for (int i = 0; i < count; i++)
            {
                ProjectileSyncData data = ProjectileSyncData.Read(r);
                _seenProjIdsScratch.Add(data.NetId);

                if (_clientProjectiles.TryGetValue(data.NetId, out Projectile existing) &&
                    existing != null && existing.gameObject != null && existing.gameObject.activeInHierarchy)
                {
                    Vector3 target = new Vector3(data.PosX, data.PosY, existing.transform.position.z);
                    if (Vector3.Distance(existing.transform.position, target) > 2.5f)
                        existing.transform.position = target;
                    else
                        existing.transform.position = Vector3.Lerp(existing.transform.position, target, 0.6f);

                    existing.Angle = data.Angle;
                    existing.Speed = data.Speed;
                    existing.SpeedMultiplier = data.SpeedMultiplier;
                    existing.turningSpeed = data.TurningSpeed;
                }
                else if (!_pendingProjIds.Contains(data.NetId))
                {
                    SpawnSyncedProjectileOnClient(data);
                }
            }

            _toRemoveProjScratch.Clear();
            foreach (var kv in _clientProjectiles)
            {
                if (!_seenProjIdsScratch.Contains(kv.Key))
                {
                    _toRemoveProjScratch.Add(kv.Key);
                }
            }

            for (int i = 0; i < _toRemoveProjScratch.Count; i++)
            {
                int id = _toRemoveProjScratch[i];
                if (_clientProjectiles.TryGetValue(id, out Projectile p) && p != null && p.gameObject != null)
                {
                    try { p.DestroyProjectile(forced: true); } catch { }
                }
                _clientProjectiles.Remove(id);
                _pendingProjIds.Remove(id);
            }
        }

        private void SpawnSyncedProjectileOnClient(ProjectileSyncData data)
        {
            Health owner = null;
            Health.Team team = (Health.Team)data.Team;
            if (Health.team2 != null && Health.team2.Count > 0)
            {
                owner = Health.team2[0];
            }
            if (owner == null) return;

            int netId = data.NetId;
            _pendingProjIds.Add(netId);
            Vector3 spawnPos = new Vector3(data.PosX, data.PosY, 0f);

            IsApplyingRemoteProjectile = true;
            try
            {
                Action<List<Projectile>> cb = list =>
                {
                    _pendingProjIds.Remove(netId);
                    if (list == null || list.Count == 0) return;
                    Projectile p = list[0];
                    if (p == null) return;
                    p.team = team;
                    p.Angle = data.Angle;
                    p.Speed = data.Speed;
                    p.SpeedMultiplier = data.SpeedMultiplier;
                    p.turningSpeed = data.TurningSpeed;
                    p.transform.position = spawnPos;
                    _clientProjectiles[netId] = p;
                };

                Projectile.CreateProjectiles(1, owner, spawnPos, data.Speed, 0f, data.Angle, explosive: false, callback: cb);
            }
            catch (Exception ex)
            {
                _pendingProjIds.Remove(netId);
                Plugin.Log.LogWarning($"[FullWorldSync] SpawnSyncedProjectileOnClient failed: {ex.Message}");
            }
            finally
            {
                IsApplyingRemoteProjectile = false;
            }
        }

        #endregion

        #region 5. Pickups, Chests & Podiums (Opus P0-1/P0-2/P0-3/P0-4 Fixed!)

        public void QueueClientGhostPickup(PickUp p)
        {
            if (p != null) _clientGhostPickups.Add(p);
        }

        public void QueueHostPickup(PickUp p, InventoryItem.ITEM_TYPE type, float startSpeed)
        {
            if (p == null || !_mgr.IsConnectedSession || _mgr.Role != NetRole.Host)
                return;
            if (!_pendingHostPickups.ContainsKey(p))
            {
                _pendingHostPickups[p] = new PendingPickup
                {
                    Type = type,
                    Speed = startSpeed,
                    HasDir = false
                };
            }
        }

        public void SetQueuedPickupVelocity(PickUp p, float speed, float dir)
        {
            if (p != null && _pendingHostPickups.TryGetValue(p, out PendingPickup d))
            {
                d.Speed = speed;
                d.Dir = dir;
                d.HasDir = true;
            }
        }

        /// <summary>
        /// Called from MultiplayerManager.LateUpdate():
        /// 1. Recycles temporary Client ghost pickups so chest coroutines NEVER NRE while preventing duplicate local drops.
        /// 2. Broadcasts Host's newly spawned pickups AFTER chests set SetInitialSpeedAndDiraction, MagnetDistance, Quantity,
        ///    and FoundItemPickUp (DecorationType, clothingType, SkinToForce, Weapon/Curse/Relic)!
        /// </summary>
        public void FlushSpawns()
        {
            if (_clientGhostPickups.Count > 0)
            {
                foreach (PickUp g in _clientGhostPickups)
                {
                    if (g != null && g.gameObject != null && g.gameObject.activeInHierarchy)
                    {
                        try { ObjectPool.Recycle(g.gameObject); }
                        catch { try { UnityEngine.Object.Destroy(g.gameObject); } catch { } }
                    }
                }
                _clientGhostPickups.Clear();
            }

            if (_pendingHostPickups.Count == 0) return;

            if (!_mgr.IsConnectedSession || _mgr.Role != NetRole.Host)
            {
                _pendingHostPickups.Clear();
                return;
            }

            foreach (var kv in _pendingHostPickups)
            {
                PickUp p = kv.Key;
                PendingPickup d = kv.Value;
                if (p == null || p.gameObject == null || !p.gameObject.activeInHierarchy)
                    continue;

                // Opus P0-3: Always assign a fresh ID even when ObjectPool recycles a PickUp instance!
                _hostPickupIds.Remove(p);
                var box = new NetIdBox { Id = _nextPickupId++ };
                _hostPickupIds.Add(p, box);

                Vector3 pos = p.transform.position;
                int qty = Mathf.Max(1, p.Quantity);
                float magnetDist = p.MagnetDistance;
                bool canStopFollow = p.CanStopFollowingPlayer;
                FoundItemPickUp found = p.GetComponent<FoundItemPickUp>();

                byte[] packet = PacketCodec.Build(PacketType.PickupSpawn, w =>
                {
                    WriteCurrentRoomTag(w);
                    w.Write(box.Id);
                    w.Write((int)d.Type);
                    w.Write(qty);
                    w.Write(pos.x);
                    w.Write(pos.y);
                    w.Write(pos.z);
                    w.Write(d.Speed);
                    w.Write(d.HasDir);
                    w.Write(d.Dir);
                    w.Write(magnetDist);
                    w.Write(canStopFollow);
                    WriteFoundItemData(w, found);
                });
                _mgr.ActiveTransport.Send(packet, reliable: true);
            }

            SyncedPickupsCount = PickUp.PickUps != null ? PickUp.PickUps.Count : 0;
            _pendingHostPickups.Clear();
        }

        private static void WriteFoundItemData(BinaryWriter w, FoundItemPickUp f)
        {
            if (f == null)
            {
                w.Write(false);
                return;
            }
            w.Write(true);
            w.Write((int)f.DecorationType);
            w.Write((int)f.clothingType);
            w.Write(f.SkinToForce ?? "");
            w.Write((int)f.TypeOfWeapon);
            w.Write((int)f.TypeOfCurse);
            w.Write((int)f.TypeOfRelic);
            w.Write(f.WeaponLevel);
            w.Write(f.AutomaticallyInteract);
        }

        private static void ApplyFoundItemData(BinaryReader r, PickUp p)
        {
            bool hasFound = r.ReadBoolean();
            if (!hasFound) return;

            var decoType = (StructureBrain.TYPES)r.ReadInt32();
            var clothType = (FollowerClothingType)r.ReadInt32();
            string skinToForce = r.ReadString();
            var weaponType = (EquipmentType)r.ReadInt32();
            var curseType = (EquipmentType)r.ReadInt32();
            var relicType = (RelicType)r.ReadInt32();
            int weaponLvl = r.ReadInt32();
            bool autoInteract = r.ReadBoolean();

            if (p == null) return;
            FoundItemPickUp f = p.GetComponent<FoundItemPickUp>();
            if (f == null) return;

            f.DecorationType = decoType;
            f.clothingType = clothType;
            if (!string.IsNullOrEmpty(skinToForce)) f.SkinToForce = skinToForce;
            f.TypeOfWeapon = weaponType;
            f.TypeOfCurse = curseType;
            f.TypeOfRelic = relicType;
            f.WeaponLevel = weaponLvl;
            f.AutomaticallyInteract = autoInteract;
        }

        public void BroadcastHostPickupCollected(PickUp pickup)
        {
            if (pickup == null || !_mgr.IsConnectedSession || _mgr.Role != NetRole.Host)
                return;

            if (_hostPickupIds.TryGetValue(pickup, out NetIdBox box))
            {
                _hostPickupIds.Remove(pickup);
                byte[] packet = PacketCodec.Build(PacketType.PickupCollect, w => w.Write(box.Id));
                _mgr.ActiveTransport.Send(packet, reliable: true);
            }
        }

        public void HandlePickupSpawn(BinaryReader r)
        {
            if (!ReadRoomTagMatches(r, out int seed, out int x, out int y))
            {
                // Queue reliable chest/loot spawn until Client finishes entering this room!
                QueueReliableRoomPacket(PacketType.PickupSpawn, seed, x, y, r);
                return;
            }
            ApplyPickupSpawnBody(r);
        }

        private void ApplyPickupSpawnBody(BinaryReader r)
        {
            int netId = r.ReadInt32();
            InventoryItem.ITEM_TYPE type = (InventoryItem.ITEM_TYPE)r.ReadInt32();
            int qty = r.ReadInt32();
            Vector3 pos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            float speed = r.ReadSingle();
            bool hasDir = r.ReadBoolean();
            float dir = r.ReadSingle();
            float magnetDist = r.ReadSingle();
            bool canStopFollow = r.ReadBoolean();

            // Read found-item tail into memory so callback can safely apply it even if async!
            int tailLen = (int)(r.BaseStream.Length - r.BaseStream.Position);
            byte[] foundBytes = tailLen > 0 ? r.ReadBytes(tailLen) : Array.Empty<byte>();

            if (_clientPickups.TryGetValue(netId, out PickUp existing) && existing != null && existing.gameObject.activeInHierarchy)
                return;

            IsApplyingRemotePickup = true;
            try
            {
                Action<PickUp> onSpawned = p =>
                {
                    if (p == null) return;
                    // Opus diff review #1: If Host already collected this loot while Client was changing rooms, recycle immediately!
                    if (_collectedEarlyPickups.Remove(netId))
                    {
                        try { ObjectPool.Recycle(p.gameObject); } catch { }
                        return;
                    }
                    p.Quantity = qty;
                    p.MagnetDistance = magnetDist;
                    p.CanStopFollowingPlayer = canStopFollow;
                    if (hasDir)
                    {
                        p.SetInitialSpeedAndDiraction(speed, dir);
                    }
                    if (foundBytes.Length > 0)
                    {
                        try
                        {
                            using var fms = new MemoryStream(foundBytes);
                            using var fr = new BinaryReader(fms);
                            ApplyFoundItemData(fr, p);
                        }
                        catch { }
                    }
                    _clientPickups[netId] = p;
                    SyncedPickupsCount = _clientPickups.Count;
                };

                // Spawn 1 physical PickUp with p.Quantity = qty (matches Host 1:1!)
                InventoryItem.Spawn(type, 1, pos, speed, onSpawned);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[FullWorldSync] HandlePickupSpawn({type}) error: {ex.Message}");
            }
            finally
            {
                IsApplyingRemotePickup = false;
            }
        }

        public void HandlePickupCollect(BinaryReader r)
        {
            int netId = r.ReadInt32();
            if (!_clientPickups.TryGetValue(netId, out PickUp p))
            {
                // Opus diff review #1: Remember early collect so queued/async PickupSpawn won't leave stale loot!
                _collectedEarlyPickups.Add(netId);
                return;
            }
            {
                _clientPickups.Remove(netId);
                SyncedPickupsCount = _clientPickups.Count;
                if (p != null && p.gameObject != null && p.gameObject.activeInHierarchy)
                {
                    IsApplyingRemotePickup = true;
                    try
                    {
                        p.PickMeUp();
                    }
                    catch
                    {
                        try { ObjectPool.Recycle(p.gameObject); } catch { }
                    }
                    finally
                    {
                        IsApplyingRemotePickup = false;
                    }
                }
            }
        }

        /// <summary>
        /// Broadcasts dungeon chest reveal/open visuals so Client ALWAYS sees the chest appear and open!
        /// </summary>
        public void BroadcastChestState(Interaction_Chest chest, bool opened)
        {
            if (chest == null || !_mgr.IsConnectedSession || _mgr.Role != NetRole.Host)
                return;

            Vector3 pos = chest.transform.position;
            byte[] packet = PacketCodec.Build(PacketType.ChestSync, w =>
            {
                WriteCurrentRoomTag(w);
                w.Write(false); // isBossRoomChest
                w.Write(pos.x);
                w.Write(pos.y);
                w.Write((int)chest.TypeOfChest);
                w.Write(opened);
            });
            _mgr.ActiveTransport.Send(packet, reliable: true);
        }

        public void BroadcastBossRoomChestState(Interaction_ChestBossRoom chest)
        {
            if (chest == null || !_mgr.IsConnectedSession || _mgr.Role != NetRole.Host)
                return;

            Vector3 pos = chest.transform.position;
            byte[] packet = PacketCodec.Build(PacketType.ChestSync, w =>
            {
                WriteCurrentRoomTag(w);
                w.Write(true); // isBossRoomChest
                w.Write(pos.x);
                w.Write(pos.y);
                w.Write(0);
                w.Write(true);
            });
            _mgr.ActiveTransport.Send(packet, reliable: true);
        }

        public void HandleChestState(BinaryReader r)
        {
            if (!ReadRoomTagMatches(r, out int seed, out int x, out int y))
            {
                QueueReliableRoomPacket(PacketType.ChestSync, seed, x, y, r);
                return;
            }
            ApplyChestStateBody(r);
        }

        private void ApplyChestStateBody(BinaryReader r)
        {
            bool isBossRoomChest = r.ReadBoolean();
            Vector2 pos = new Vector2(r.ReadSingle(), r.ReadSingle());
            Interaction_Chest.ChestType chestType = (Interaction_Chest.ChestType)r.ReadInt32();
            bool opened = r.ReadBoolean();

            if (isBossRoomChest)
            {
                var bossChests = UnityEngine.Object.FindObjectsOfType<Interaction_ChestBossRoom>();
                foreach (var bc in bossChests)
                {
                    if (bc != null && Vector2.Distance(bc.transform.position, pos) < 3.0f)
                    {
                        try { bc.Reveal(); } catch { }
                        break;
                    }
                }
                return;
            }

            Interaction_Chest chest = Interaction_Chest.Instance;
            if (chest == null || Vector2.Distance(chest.transform.position, pos) > 3.5f)
            {
                var all = UnityEngine.Object.FindObjectsOfType<Interaction_Chest>();
                float bestD = 3.5f;
                chest = null;
                foreach (var c in all)
                {
                    if (c == null) continue;
                    float d = Vector2.Distance(c.transform.position, pos);
                    if (d < bestD) { bestD = d; chest = c; }
                }
            }

            if (chest == null) return;

            try
            {
                chest.TypeOfChest = chestType;
                if (chest.Spine != null && chest.Spine.skeleton != null)
                {
                    string skin = chestType == Interaction_Chest.ChestType.Gold ? "Gold"
                                : (chestType == Interaction_Chest.ChestType.Silver ? "Silver" : "Wooden");
                    try { chest.Spine.skeleton.SetSkin(skin); } catch { }
                }

                // If Client's chest hasn't revealed yet (e.g. DeathCount desync or boss chest), visually reveal & open it
                // without rolling Client-side random rewards (Host sends exact PickupSpawn packets)!
                if (chest.MyState == Interaction_Chest.State.Hidden)
                {
                    if (chest.Shadow != null) chest.Shadow.SetActive(true);
                    if (chest.Lighting != null) chest.Lighting.SetActive(true);
                    if (chest.Spine != null && chest.Spine.AnimationState != null)
                    {
                        chest.Spine.AnimationState.SetAnimation(0, "reveal", false);
                        if (opened)
                        {
                            chest.Spine.AnimationState.AddAnimation(0, "open", false, 0f);
                            chest.Spine.AnimationState.AddAnimation(0, "opened", true, 0f);
                        }
                        else
                        {
                            chest.Spine.AnimationState.AddAnimation(0, "closed", true, 0f);
                        }
                    }
                    Traverse.Create(chest).Field("givenReward").SetValue(true);
                    Traverse.Create(chest).Field("_roomCompleted").SetValue(true);
                    Traverse.Create(chest).Property("MyState").SetValue(opened ? Interaction_Chest.State.Open : Interaction_Chest.State.Closed);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[FullWorldSync] ApplyChestStateBody error: {ex.Message}");
            }
        }

        /// <summary>
        /// Opus P0-4: Syncs Weapon/Curse/Relic podiums so Client sees the exact same gear on every podium!
        /// </summary>
        public void SendPodiumsSync()
        {
            if (!_mgr.IsConnectedSession || _mgr.Role != NetRole.Host)
                return;

            var podiums = Interaction_WeaponSelectionPodium.Podiums;
            if (podiums == null || podiums.Count == 0)
                return;

            int valid = 0;
            for (int i = 0; i < podiums.Count; i++)
            {
                if (podiums[i] != null && podiums[i].gameObject != null && podiums[i].gameObject.activeInHierarchy)
                    valid++;
            }
            if (valid == 0) return;

            byte[] packet = PacketCodec.Build(PacketType.PodiumSync, w =>
            {
                WriteCurrentRoomTag(w);
                w.Write(valid);
                for (int i = 0; i < podiums.Count; i++)
                {
                    var p = podiums[i];
                    if (p == null || p.gameObject == null || !p.gameObject.activeInHierarchy) continue;
                    Vector3 pos = p.transform.position;
                    w.Write(pos.x);
                    w.Write(pos.y);
                    w.Write((int)p.Type);
                    w.Write((int)p.TypeOfWeapon);
                    w.Write(PodiumWeaponLevelRef(p));
                    w.Write((int)p.TypeOfRelic);
                    w.Write(p.WeaponTaken);
                    w.Write(p.Interactable);
                }
            });
            _mgr.ActiveTransport.Send(packet, reliable: true);
        }

        public void HandlePodiumSync(BinaryReader r)
        {
            if (!ReadRoomTagMatches(r, out int seed, out int x, out int y))
            {
                QueueReliableRoomPacket(PacketType.PodiumSync, seed, x, y, r);
                return;
            }
            ApplyPodiumSyncBody(r);
        }

        private static void ApplyPodiumSyncBody(BinaryReader r)
        {
            int count = r.ReadInt32();
            var podiums = Interaction_WeaponSelectionPodium.Podiums;

            for (int i = 0; i < count; i++)
            {
                Vector2 pos = new Vector2(r.ReadSingle(), r.ReadSingle());
                var type = (Interaction_WeaponSelectionPodium.Types)r.ReadInt32();
                var weapon = (EquipmentType)r.ReadInt32();
                int lvl = r.ReadInt32();
                var relic = (RelicType)r.ReadInt32();
                bool taken = r.ReadBoolean();
                bool interactable = r.ReadBoolean();

                if (podiums == null || podiums.Count == 0) continue;

                Interaction_WeaponSelectionPodium best = null;
                float bestD = 1.6f;
                for (int k = 0; k < podiums.Count; k++)
                {
                    var p = podiums[k];
                    if (p == null || p.gameObject == null || !p.gameObject.activeInHierarchy) continue;
                    float d = Vector2.Distance(p.transform.position, pos);
                    if (d < bestD) { bestD = d; best = p; }
                }

                if (best == null) continue;

                try
                {
                    bool changed = best.Type != type || best.TypeOfWeapon != weapon ||
                                   best.TypeOfRelic != relic || PodiumWeaponLevelRef(best) != lvl;

                    if (changed)
                    {
                        var tr = Traverse.Create(best);
                        best.Type = type;
                        tr.Property("TypeOfWeapon").SetValue(weapon);
                        tr.Property("TypeOfRelic").SetValue(relic);
                        PodiumWeaponLevelRef(best) = lvl;

                        if (best.IconSpriteRenderer != null)
                        {
                            if (type == Interaction_WeaponSelectionPodium.Types.Curse)
                            {
                                Material cm = PodiumCurseMatRef(best);
                                if (cm != null) best.IconSpriteRenderer.material = cm;
                            }
                            else
                            {
                                Material wm = PodiumWeaponMatRef(best);
                                if (wm != null) best.IconSpriteRenderer.material = wm;
                            }

                            Sprite icon = null;
                            if (relic != RelicType.None)
                                icon = EquipmentManager.GetRelicData(relic)?.Sprite;
                            else if (weapon != EquipmentType.None)
                                icon = EquipmentManager.GetEquipmentData(weapon)?.WorldSprite;

                            if (icon != null) best.IconSpriteRenderer.sprite = icon;
                        }
                    }

                    if (taken && !best.WeaponTaken)
                    {
                        Traverse.Create(best).Property("WeaponTaken").SetValue(true);
                        best.Interactable = false;
                        if (best.IconSpriteRenderer != null) best.IconSpriteRenderer.enabled = false;
                        if (best.Lighting != null) best.Lighting.SetActive(false);
                        if (best.podiumOn != null) best.podiumOn.SetActive(false);
                        if (best.podiumOff != null) best.podiumOff.SetActive(true);
                        if (best.particleEffect != null) best.particleEffect.Stop();
                    }
                    else if (!taken)
                    {
                        best.Interactable = interactable;
                    }
                }
                catch { }
            }
        }

        #endregion

        #region 6. Cult Base: Followers, Faith, Structures & Base Chest Inventories (Opus P0-5)

        private void TickHostStructureInventories()
        {
            var brains = StructureBrain.AllBrains;
            if (brains == null || brains.Count == 0) return;

            for (int i = 0; i < brains.Count; i++)
            {
                StructureBrain b = brains[i];
                if (b == null || b.Data == null || b.Data.Inventory == null) continue;
                if (b.Data.Location != PlayerFarming.Location) continue;

                int hash = ComputeInventoryHash(b.Data.Inventory);
                if (!_structureInvHashes.TryGetValue(b.Data.ID, out int prev) || prev != hash)
                {
                    _structureInvHashes[b.Data.ID] = hash;
                    SendStructureInventory(b);
                }
            }
        }

        private static int ComputeInventoryHash(List<InventoryItem> inv)
        {
            unchecked
            {
                int h = 17 + inv.Count * 31;
                for (int i = 0; i < inv.Count; i++)
                {
                    h = h * 31 + inv[i].type;
                    h = h * 31 + inv[i].quantity;
                }
                return h;
            }
        }

        public void SendStructureInventory(StructureBrain b)
        {
            if (b == null || b.Data == null || b.Data.Inventory == null || !_mgr.IsConnectedSession || _mgr.Role != NetRole.Host)
                return;

            var inv = b.Data.Inventory;
            byte[] packet = PacketCodec.Build(PacketType.StructureInventory, w =>
            {
                w.Write(b.Data.ID);
                w.Write(inv.Count);
                for (int i = 0; i < inv.Count; i++)
                {
                    w.Write(inv[i].type);
                    w.Write(inv[i].quantity);
                }
            });
            _mgr.ActiveTransport.Send(packet, reliable: true);
        }

        public void HandleStructureInventory(BinaryReader r)
        {
            int structureId = r.ReadInt32();
            int count = r.ReadInt32();
            var items = new List<InventoryItem>(count);
            for (int i = 0; i < count; i++)
            {
                int itemType = r.ReadInt32();
                int qty = r.ReadInt32();
                items.Add(new InventoryItem((InventoryItem.ITEM_TYPE)itemType, qty));
            }

            if (StructureBrain.TryFindBrainByID(structureId, out StructureBrain brain) && brain != null && brain.Data != null)
            {
                brain.Data.Inventory.Clear();
                brain.Data.Inventory.AddRange(items);

                // Refresh any Interaction_CollectResourceChest visuals in Base immediately!
                var chests = Interaction_CollectResourceChest.Chests;
                if (chests != null)
                {
                    for (int i = 0; i < chests.Count; i++)
                    {
                        var ch = chests[i];
                        if (ch != null && ch.StructureBrain != null && ch.StructureBrain.Data != null && ch.StructureBrain.Data.ID == structureId)
                        {
                            try { ch.UpdateChest(); } catch { }
                        }
                    }
                }
            }
        }

        private void SendFollowersTick()
        {
            List<Follower> followers = Follower.Followers;
            if (followers == null || followers.Count == 0)
            {
                SyncedFollowersCount = 0;
                return;
            }

            int count = Math.Min(followers.Count, 60);
            SyncedFollowersCount = count;
            float cultFaith = CultFaithManager.CurrentFaith;

            byte[] packet = PacketCodec.Build(PacketType.FollowersStateTick, w =>
            {
                w.Write(cultFaith);
                w.Write(count);
                for (int i = 0; i < count; i++)
                {
                    Follower f = followers[i];
                    bool valid = f != null && f.gameObject != null && f.Brain?.Info != null;
                    string animName = "";
                    bool animLoop = true;
                    float scaleX = 1f;

                    if (valid && f.Spine != null && f.Spine.AnimationState != null)
                    {
                        var track = f.Spine.AnimationState.GetCurrent(0);
                        if (track != null && track.Animation != null)
                        {
                            animName = track.Animation.Name;
                            animLoop = track.Loop;
                        }
                        if (f.Spine.skeleton != null)
                        {
                            scaleX = f.Spine.skeleton.ScaleX;
                        }
                    }

                    var data = new FollowerSyncData
                    {
                        FollowerId = valid ? f.Brain.Info.ID : -1,
                        PosX = valid ? f.transform.position.x : 0f,
                        PosY = valid ? f.transform.position.y : 0f,
                        FacingAngle = (valid && f.State != null) ? f.State.facingAngle : 0f,
                        State = (valid && f.State != null) ? (int)f.State.CURRENT_STATE : 0,
                        AnimName = animName,
                        AnimLoop = animLoop,
                        SkeletonScaleX = scaleX
                    };
                    data.Write(w);
                }
            });

            _mgr.ActiveTransport.Send(packet, reliable: false);
        }

        public void HandleFollowersTick(BinaryReader r)
        {
            float cultFaith = r.ReadSingle();
            int count = r.ReadInt32();
            SyncedFollowersCount = count;

            if (Mathf.Abs(CultFaithManager.CurrentFaith - cultFaith) > 0.5f)
            {
                CultFaithManager.CurrentFaith = cultFaith;
            }

            for (int i = 0; i < count; i++)
            {
                FollowerSyncData data = FollowerSyncData.Read(r);
                if (data.FollowerId < 0) continue;

                Follower f = FollowerManager.FindFollowerByID(data.FollowerId);
                if (f == null || !f.gameObject.activeInHierarchy) continue;

                Vector3 hostPos = new Vector3(data.PosX, data.PosY, f.transform.position.z);
                float dist = Vector3.Distance(f.transform.position, hostPos);
                if (dist > 3.5f)
                    f.transform.position = hostPos;
                else if (dist > 0.15f)
                    f.transform.position = Vector3.Lerp(f.transform.position, hostPos, 0.45f);

                if (f.State != null)
                {
                    f.State.facingAngle = data.FacingAngle;
                }

                if (!string.IsNullOrEmpty(data.AnimName) && f.Spine != null && f.Spine.AnimationState != null)
                {
                    if (f.Spine.skeleton != null && Mathf.Abs(data.SkeletonScaleX) > 0.01f)
                        f.Spine.skeleton.ScaleX = data.SkeletonScaleX;

                    _lastFollowerAnim.TryGetValue(data.FollowerId, out string prev);
                    if (prev != data.AnimName && f.Spine.skeleton?.Data?.FindAnimation(data.AnimName) != null)
                    {
                        f.Spine.AnimationState.SetAnimation(0, data.AnimName, data.AnimLoop);
                        _lastFollowerAnim[data.FollowerId] = data.AnimName;
                    }
                }
            }
        }

        private void OnStructureAdded(StructuresData data) => BroadcastStructureEvent(StructureEventKind.Added, data);
        private void OnStructureRemoved(StructuresData data) => BroadcastStructureEvent(StructureEventKind.Removed, data);
        private void OnStructureMoved(StructuresData data) => BroadcastStructureEvent(StructureEventKind.Moved, data);
        private void OnStructureUpgraded(StructuresData data) => BroadcastStructureEvent(StructureEventKind.Upgraded, data);

        private void BroadcastStructureEvent(StructureEventKind kind, StructuresData data)
        {
            if (data == null || !_mgr.IsConnectedSession || IsApplyingRemoteStructure)
                return;

            try
            {
                byte[] serialized = MessagePackSerializer.Serialize(data, MPSerialization.options);
                byte[] packet = PacketCodec.Build(PacketType.StructureEvent, w =>
                {
                    w.Write((byte)kind);
                    w.Write(data.ID);
                    w.Write((int)data.Location);
                    w.Write(serialized.Length);
                    w.Write(serialized);
                });
                _mgr.ActiveTransport.Send(packet, reliable: true);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[FullWorldSync] BroadcastStructureEvent({kind}) failed: {ex.Message}");
            }
        }

        public void HandleStructureEvent(BinaryReader r)
        {
            StructureEventKind kind = (StructureEventKind)r.ReadByte();
            int structureId = r.ReadInt32();
            FollowerLocation location = (FollowerLocation)r.ReadInt32();
            int len = r.ReadInt32();
            byte[] bytes = r.ReadBytes(len);

            StructuresData data = null;
            if (bytes.Length > 0)
            {
                try { data = MessagePackSerializer.Deserialize<StructuresData>(bytes, MPSerialization.options); }
                catch { }
            }

            IsApplyingRemoteStructure = true;
            try
            {
                switch (kind)
                {
                    case StructureEventKind.Added:
                        if (data != null && !StructureBrain.TryFindBrainByID(structureId, out StructureBrain _))
                        {
                            StructureManager.BuildStructure(location, data, data.Position, data.Bounds, animateIn: true);
                        }
                        break;

                    case StructureEventKind.Removed:
                        if (StructureBrain.TryFindBrainByID(structureId, out StructureBrain brainToRemove) && brainToRemove != null)
                        {
                            StructureManager.RemoveStructure(brainToRemove);
                        }
                        break;

                    case StructureEventKind.Moved:
                    case StructureEventKind.Upgraded:
                        if (data != null)
                        {
                            if (StructureBrain.TryFindBrainByID(structureId, out StructureBrain existing) && existing != null)
                            {
                                StructureManager.RemoveStructure(existing);
                            }
                            StructureManager.BuildStructure(location, data, data.Position, data.Bounds, animateIn: false);
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[FullWorldSync] HandleStructureEvent({kind}) error: {ex.Message}");
            }
            finally
            {
                IsApplyingRemoteStructure = false;
            }
        }

        #endregion

        #region 7. World Interactions, Conversations & Crusade Map (Opus P0-6 Fixed!)

        public static bool IsPersonalMenuInteraction(Interaction interaction)
        {
            if (interaction == null) return false;
            string name = interaction.GetType().Name;

            if (name.IndexOf("Door", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Portal", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Teleport", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Elevator", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("CoopRevive", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Chest", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Weapon", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Curse", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Relic", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Tarot", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Heart", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Woodcutting", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Berries", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Weed", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Poop", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("Stump", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("TempleAltar", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("FinalBoss", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("DeathCat", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("DungeonKey", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("EntranceShrine", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("EndlessMode", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("SimpleConversation", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            string[] personalKeywords = new[]
            {
                "PlacementRegion", "UpgradeBuilding", "Builder", "ChangeTool",
                "Cook", "Cauldron", "Kitchen", "Pub", "Brew", "Refinery", "Tailor",
                "Wardrobe", "Outfit", "Apothecary", "Furnace", "Silo", "FoodStorage",
                "Compost", "Outhouse", "FarmPlotSign", "FollowerInteraction", "Follower",
                "DwellingAssign", "Bed", "Grave", "Crypt", "Morgue", "Confession",
                "Missionary", "HealingBay", "Mating", "Daycare", "DemonSummoner",
                "Reindoctrinate", "DevotionShop", "CrownShrine", "CrownStatue",
                "Shop", "Ranch", "Drum", "Flockade", "Knucklebones", "Fishing",
                "Book", "CatLore", "SignPost", "DonationBox", "Doctrine"
            };

            for (int i = 0; i < personalKeywords.Length; i++)
            {
                if (name.IndexOf(personalKeywords[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }

            return false;
        }

        public void RequestSharedInteractionFromClient(Interaction interaction, StateMachine state)
        {
            if (interaction == null || !_mgr.IsConnectedSession || _mgr.Role != NetRole.Client)
                return;

            // Throttle requests per target (0.25s) so holding Interact doesn't spam packets
            int key = interaction.GetInstanceID();
            float now = Time.unscaledTime;
            if (_interactionThrottle.TryGetValue(key, out float prev) && now - prev < 0.25f)
                return;
            _interactionThrottle[key] = now;

            BroadcastInteraction(interaction, state);
        }

        public void BroadcastInteraction(Interaction interaction, StateMachine state)
        {
            if (interaction == null || !_mgr.IsConnectedSession || IsApplyingRemoteInteraction)
                return;

            if (IsPersonalMenuInteraction(interaction))
                return;

            // If Host is about to interact with a Base resource chest, sync its inventory immediately BEFORE!
            if (_mgr.Role == NetRole.Host && interaction is Interaction_CollectResourceChest resChest && resChest.StructureBrain != null)
            {
                SendStructureInventory(resChest.StructureBrain);
            }

            PlayerFarming pf = state != null ? state.GetComponent<PlayerFarming>() : null;
            int playerIdx = pf != null ? (pf.isLamb ? 0 : 1) : 0;
            Vector3 pos = interaction.transform.position;

            byte[] packet = PacketCodec.Build(PacketType.InteractionEvent, w =>
            {
                w.Write(playerIdx);
                w.Write(pos.x);
                w.Write(pos.y);
                w.Write(interaction.GetType().FullName.GetHashCode());
            });
            _mgr.ActiveTransport.Send(packet, reliable: true);
        }

        public void HandleInteraction(BinaryReader r)
        {
            int playerIdx = r.ReadInt32();
            Vector2 pos = new Vector2(r.ReadSingle(), r.ReadSingle());
            int typeHash = r.ReadInt32();

            if (Interaction.interactions == null || PlayerFarming.players == null || playerIdx >= PlayerFarming.players.Count)
                return;

            PlayerFarming pf = PlayerFarming.players[playerIdx];
            if (pf == null || pf.state == null) return;

            Interaction best = null;
            float bestDistSq = 2.5f * 2.5f;
            for (int i = 0; i < Interaction.interactions.Count; i++)
            {
                Interaction inter = Interaction.interactions[i];
                if (inter == null || !inter.gameObject.activeInHierarchy) continue;
                if (inter.GetType().FullName.GetHashCode() != typeHash) continue;

                Vector3 p = inter.transform.position;
                float dx = p.x - pos.x;
                float dy = p.y - pos.y;
                float dSq = dx * dx + dy * dy;
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    best = inter;
                }
            }

            if (best == null) return;

            // Opus P0-6: Host receives Goat's shared interaction request -> validates -> echoes back to Client -> runs ONCE!
            if (_mgr.Role == NetRole.Host)
            {
                if (playerIdx != 1 || IsPersonalMenuInteraction(best) || !best.Interactable)
                    return;

                if (best is Interaction_CollectResourceChest resChest && resChest.StructureBrain != null)
                {
                    SendStructureInventory(resChest.StructureBrain);
                }

                // Echo back to Client BEFORE setting IsApplyingRemoteInteraction so Client replays it cleanly!
                BroadcastInteraction(best, pf.state);
            }

            IsApplyingRemoteInteraction = true;
            try
            {
                best.OnInteract(pf.state);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[FullWorldSync] HandleInteraction error: {ex.Message}");
            }
            finally
            {
                IsApplyingRemoteInteraction = false;
            }
        }

        public void BroadcastConversationEvent(ConversationEventKind kind)
        {
            if (!_mgr.IsConnectedSession || _mgr.Role != NetRole.Host)
                return;

            byte[] packet = PacketCodec.Build(PacketType.ConversationEvent, w => w.Write((byte)kind));
            _mgr.ActiveTransport.Send(packet, reliable: true);
        }

        public void HandleConversationEvent(BinaryReader r)
        {
            ConversationEventKind kind = (ConversationEventKind)r.ReadByte();
            if (!MMConversation.isPlaying || MMConversation.mmConversation == null)
                return;

            IsApplyingRemoteConversation = true;
            try
            {
                if (kind == ConversationEventKind.NextLine)
                {
                    Traverse.Create(MMConversation.mmConversation).Method("HandleNextClicked").GetValue();
                }
                else if (kind == ConversationEventKind.Close)
                {
                    MMConversation.mmConversation.Close(resetAnimation: true);
                }
            }
            catch { }
            finally
            {
                IsApplyingRemoteConversation = false;
            }
        }

        public void BroadcastCrusadeMapNode(Node node)
        {
            if (node == null || !_mgr.IsConnectedSession || _mgr.Role != NetRole.Host)
                return;

            byte[] packet = PacketCodec.Build(PacketType.CrusadeMapNode, w =>
            {
                w.Write(node.point.x);
                w.Write(node.point.y);
            });
            _mgr.ActiveTransport.Send(packet, reliable: true);
        }

        public void HandleCrusadeMapNode(BinaryReader r)
        {
            int x = r.ReadInt32();
            int y = r.ReadInt32();

            if (MapManager.Instance == null || MapManager.Instance.CurrentMap == null)
                return;

            Node target = MapManager.Instance.CurrentMap.GetNode(new Point(x, y));
            if (target == null) return;

            IsApplyingRemoteMapNode = true;
            try
            {
                MapManager.Instance.EnterNode(target);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[FullWorldSync] HandleCrusadeMapNode error: {ex.Message}");
            }
            finally
            {
                IsApplyingRemoteMapNode = false;
            }
        }

        #endregion

        #region 8. Tarot Cards & Cult Upgrades Sync

        public void BroadcastTrinketAdded(TarotCards.TarotCard card, PlayerFarming playerFarming)
        {
            if (card == null || !_mgr.IsConnectedSession || IsApplyingRemoteTrinket)
                return;

            int playerIdx = playerFarming != null ? (playerFarming.isLamb ? 0 : 1) : 0;
            byte[] packet = PacketCodec.Build(PacketType.TrinketSync, w =>
            {
                w.Write(playerIdx);
                w.Write((int)card.CardType);
                w.Write(card.UpgradeIndex);
            });
            _mgr.ActiveTransport.Send(packet, reliable: true);
        }

        public void HandleTrinketSync(BinaryReader r)
        {
            int playerIdx = r.ReadInt32();
            TarotCards.Card cardType = (TarotCards.Card)r.ReadInt32();
            int upgradeIdx = r.ReadInt32();

            if (PlayerFarming.players == null || playerIdx < 0 || playerIdx >= PlayerFarming.players.Count)
                return;

            PlayerFarming pf = PlayerFarming.players[playerIdx];
            if (pf == null) return;

            IsApplyingRemoteTrinket = true;
            try
            {
                if (!TrinketManager.HasTrinket(cardType, pf))
                {
                    TrinketManager.AddTrinket(new TarotCards.TarotCard(cardType, upgradeIdx), pf);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[FullWorldSync] HandleTrinketSync error: {ex.Message}");
            }
            finally
            {
                IsApplyingRemoteTrinket = false;
            }
        }

        public void BroadcastUpgradeUnlocked(UpgradeSystem.Type upgradeType)
        {
            if (!_mgr.IsConnectedSession || IsApplyingRemoteUpgrade)
                return;

            byte[] packet = PacketCodec.Build(PacketType.UpgradeUnlock, w => w.Write((int)upgradeType));
            _mgr.ActiveTransport.Send(packet, reliable: true);
        }

        public void HandleUpgradeUnlock(BinaryReader r)
        {
            UpgradeSystem.Type upgradeType = (UpgradeSystem.Type)r.ReadInt32();
            IsApplyingRemoteUpgrade = true;
            try
            {
                if (!UpgradeSystem.GetUnlocked(upgradeType))
                {
                    UpgradeSystem.UnlockAbility(upgradeType, instant: true);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[FullWorldSync] HandleUpgradeUnlock error: {ex.Message}");
            }
            finally
            {
                IsApplyingRemoteUpgrade = false;
            }
        }

        #endregion
    }
}
