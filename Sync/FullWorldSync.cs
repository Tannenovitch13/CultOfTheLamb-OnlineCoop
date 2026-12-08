using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using COTLOnlineCoop.Protocol;
using Data.Serialization;
using Map;
using MessagePack;
using MMTools;
using Spine.Unity;
using UnityEngine;

namespace COTLOnlineCoop.Sync
{
    /// <summary>
    /// Comprehensive authoritative synchronization engine for all Cult of the Lamb world elements:
    /// enemies & bosses (position, velocity, HP, Spine animations), projectiles, attacks/curses/relics,
    /// damage & destructibles (trees/rocks/pots/bushes), pickups/loot, followers, structures,
    /// world interactions, conversations, and crusade map nodes.
    /// </summary>
    public sealed class FullWorldSync
    {
        private sealed class NetIdBox
        {
            public int Id;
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

        // Host-side ID assignment tables
        private int _nextProjectileId = 1;
        private int _nextPickupId = 1;
        private readonly ConditionalWeakTable<Projectile, NetIdBox> _hostProjIds = new ConditionalWeakTable<Projectile, NetIdBox>();
        private readonly ConditionalWeakTable<PickUp, NetIdBox> _hostPickupIds = new ConditionalWeakTable<PickUp, NetIdBox>();

        // Client-side tracked remote objects
        private readonly Dictionary<int, Projectile> _clientProjectiles = new Dictionary<int, Projectile>();
        private readonly Dictionary<int, PickUp> _clientPickups = new Dictionary<int, PickUp>();
        private readonly Dictionary<int, string> _lastEnemyAnim = new Dictionary<int, string>();
        private readonly Dictionary<int, Vector3> _enemyTargetPos = new Dictionary<int, Vector3>();
        private readonly Dictionary<int, string> _lastFollowerAnim = new Dictionary<int, string>();
        private readonly HashSet<int> _seenProjIdsScratch = new HashSet<int>();
        private readonly List<int> _toRemoveProjScratch = new List<int>();

        // Cached component lookups to avoid per-frame GetComponentInChildren overhead
        private readonly ConditionalWeakTable<Health, SkeletonAnimation> _enemySpineCache = new ConditionalWeakTable<Health, SkeletonAnimation>();
        private readonly ConditionalWeakTable<Health, UnitObject> _enemyUnitCache = new ConditionalWeakTable<Health, UnitObject>();
        private readonly ConditionalWeakTable<Health, StateMachine> _enemyStateCache = new ConditionalWeakTable<Health, StateMachine>();

        private float _enemyTickTimer;
        private float _projectileTickTimer;
        private float _followerTickTimer;

        private const float EnemyTickInterval = 1f / 20f;      // 20 Hz
        private const float ProjectileTickInterval = 1f / 20f; // 20 Hz
        private const float FollowerTickInterval = 1f / 10f;   // 10 Hz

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

        public void ResetSceneCaches()
        {
            _clientProjectiles.Clear();
            _clientPickups.Clear();
            _lastEnemyAnim.Clear();
            _enemyTargetPos.Clear();
            _lastFollowerAnim.Clear();
            SyncedEnemiesCount = 0;
            SyncedProjectilesCount = 0;
            SyncedPickupsCount = 0;
            SyncedFollowersCount = 0;
        }

        public void TickClientSmooth(float dt)
        {
            if (!_mgr.SyncEnemies || _enemyTargetPos.Count == 0 || Health.team2 == null)
                return;

            List<Health> enemies = Health.team2;
            float t = Mathf.Clamp01(dt * 18f);
            foreach (var kv in _enemyTargetPos)
            {
                int idx = kv.Key;
                if (idx < 0 || idx >= enemies.Count) continue;
                Health h = enemies[idx];
                if (h == null || h.gameObject == null || !h.gameObject.activeInHierarchy || h.HP <= 0f) continue;

                Vector3 target = kv.Value;
                float dist = Vector3.Distance(h.transform.position, target);
                if (dist > 3.5f)
                    h.transform.position = target;
                else if (dist > 0.04f)
                    h.transform.position = Vector3.Lerp(h.transform.position, target, t);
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
        }

        #region 1. Enemies & Bosses (Full Transform, Velocity, HP, Spine Animation Sync)

        private void SendEnemiesFullTick()
        {
            List<Health> enemies = Health.team2;
            if (enemies == null || enemies.Count == 0)
            {
                SyncedEnemiesCount = 0;
                return;
            }

            int count = Math.Min(enemies.Count, 64);
            SyncedEnemiesCount = count;

            byte[] packet = PacketCodec.Build(PacketType.EnemiesStateTick, w =>
            {
                w.Write(count);
                for (int i = 0; i < count; i++)
                {
                    Health h = enemies[i];
                    bool valid = h != null && h.gameObject != null && h.gameObject.activeInHierarchy;

                    UnitObject unit = valid ? GetCachedUnit(h) : null;
                    StateMachine sm = valid ? GetCachedState(h) : null;
                    SkeletonAnimation spine = valid ? GetCachedSpine(h) : null;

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

                    Vector3 pos = valid ? h.transform.position : Vector3.zero;
                    var data = new EnemySyncData
                    {
                        Index = i,
                        TypeHash = valid ? h.gameObject.name.GetHashCode() : 0,
                        PosX = pos.x,
                        PosY = pos.y,
                        PosZ = pos.z,
                        Vx = unit != null ? unit.vx : 0f,
                        Vy = unit != null ? unit.vy : 0f,
                        HP = valid ? h.HP : 0f,
                        TotalHP = valid ? h.totalHP : 0f,
                        FacingAngle = sm != null ? sm.facingAngle : 0f,
                        State = sm != null ? (int)sm.CURRENT_STATE : 0,
                        Alive = valid && h.HP > 0f,
                        Invincible = valid && h.invincible,
                        AnimName = animName,
                        AnimLoop = animLoop,
                        AnimTimeScale = animTimeScale,
                        SkeletonScaleX = scaleX
                    };
                    data.Write(w);
                }
            });

            _mgr.ActiveTransport.Send(packet, reliable: false);
        }

        public void HandleEnemiesFullTick(BinaryReader r)
        {
            int count = r.ReadInt32();
            SyncedEnemiesCount = count;
            List<Health> localEnemies = Health.team2;

            for (int i = 0; i < count; i++)
            {
                EnemySyncData e = EnemySyncData.Read(r);
                if (localEnemies == null || localEnemies.Count == 0)
                    continue;

                Health h = null;
                if (e.Index >= 0 && e.Index < localEnemies.Count)
                {
                    Health candidate = localEnemies[e.Index];
                    if (candidate != null && candidate.gameObject != null && candidate.gameObject.name.GetHashCode() == e.TypeHash)
                    {
                        h = candidate;
                    }
                }

                // Fallback if Health.team2.Shuffle() reordered indices mid-combat: match nearest enemy with same TypeHash
                if (h == null)
                {
                    h = FindClosestHealth(localEnemies, new Vector2(e.PosX, e.PosY), e.TypeHash, maxDist: 6.0f);
                }

                if (h == null || h.gameObject == null)
                    continue;

                if (!e.Alive)
                {
                    if (h.HP > 0f && h.gameObject.activeInHierarchy)
                    {
                        ForceKillOnClient(h, h.transform.position);
                    }
                    continue;
                }

                // Store authoritative target for smooth 60+ FPS per-frame interpolation
                Vector3 hostPos = new Vector3(e.PosX, e.PosY, e.PosZ);
                _enemyTargetPos[e.Index] = hostPos;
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

                // HP & invincibility
                if (!Mathf.Approximately(h.totalHP, e.TotalHP) && e.TotalHP > 0f)
                    h.totalHP = e.TotalHP;
                if (Mathf.Abs(h.HP - e.HP) > 0.05f)
                    h.HP = e.HP;
                h.invincible = e.Invincible;

                // Facing & StateMachine
                StateMachine sm = GetCachedState(h);
                if (sm != null)
                {
                    sm.facingAngle = e.FacingAngle;
                    sm.LookAngle = e.FacingAngle;
                }

                // Spine animation + facing flip (makes enemy attack telegraphs, boss moves & windups match 1:1!)
                if (!string.IsNullOrEmpty(e.AnimName))
                {
                    SkeletonAnimation spine = GetCachedSpine(h);
                    if (spine != null && spine.AnimationState != null)
                    {
                        if (spine.skeleton != null && Mathf.Abs(e.SkeletonScaleX) > 0.01f)
                        {
                            spine.skeleton.ScaleX = e.SkeletonScaleX;
                        }

                        _lastEnemyAnim.TryGetValue(e.Index, out string prevAnim);
                        var currentTrack = spine.AnimationState.GetCurrent(0);
                        string currentAnimName = currentTrack?.Animation?.Name ?? "";

                        if (prevAnim != e.AnimName || currentAnimName != e.AnimName)
                        {
                            if (spine.skeleton?.Data?.FindAnimation(e.AnimName) != null)
                            {
                                var track = spine.AnimationState.SetAnimation(0, e.AnimName, e.AnimLoop);
                                if (track != null) track.TimeScale = e.AnimTimeScale;
                                _lastEnemyAnim[e.Index] = e.AnimName;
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

        #region 2. Authoritative Combat Actions (Attacks, Curses/Spells, Relics)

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
            if (PlayerFarming.players == null || pkt.PlayerIndex >= PlayerFarming.players.Count)
                return;

            PlayerFarming pf = PlayerFarming.players[pkt.PlayerIndex];
            if (pf == null || !pf.gameObject.activeInHierarchy)
                return;

            // For Goat (local client player = 1), inputs already played locally; only force-sync Lamb (0)
            // OR sync spells/relics when Client didn't trigger them locally
            if (pkt.PlayerIndex == 1 && pkt.Kind == CombatActionKind.MeleeAttack)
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

        #region 3. Authoritative Damage & Destructibles (Enemies, Players, Trees, Rocks, Pots, Bushes)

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
                Killed = killed || target.HP <= 0f
            };

            byte[] bytes = PacketCodec.Build(PacketType.DamageEvent, w => pkt.Write(w));
            _mgr.ActiveTransport.Send(bytes, reliable: true);
        }

        public void HandleDamageEvent(BinaryReader r)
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
                    // Replay hit flash, sound, knockback & exact damage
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
                    if (byIdx != null && byIdx.gameObject != null && byIdx.gameObject.name.GetHashCode() == pkt.NameHash)
                        return byIdx;
                }
                return FindClosestHealth(Health.team2, hostPos, pkt.NameHash, maxDist: 4.0f);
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
                if (h == null || h.gameObject == null || !h.gameObject.activeInHierarchy) continue;
                Vector3 p = h.transform.position;
                float dx = p.x - pos.x;
                float dy = p.y - pos.y;
                float dSq = dx * dx + dy * dy;
                if (dSq < bestDistSq)
                {
                    // Prefer exact name hash match
                    if (h.gameObject.name.GetHashCode() == nameHash || best == null)
                    {
                        bestDistSq = dSq;
                        best = h;
                    }
                }
            }
            return best;
        }

        private void ForceKillOnClient(Health h, Vector3 pos)
        {
            IsApplyingRemoteDamage = true;
            try
            {
                h.invincible = false;
                h.DealDamage(99999f, h.gameObject, pos, BreakBlocking: true, Health.AttackTypes.Melee, dealDamageImmediately: true);
            }
            catch { }
            finally
            {
                IsApplyingRemoteDamage = false;
            }
        }

        #endregion

        #region 4. Projectiles Sync (Bosses, Enemies, Curses)

        private void SendProjectilesTick()
        {
            List<Projectile> projs = Projectile.Projectiles;
            if (projs == null || projs.Count == 0)
            {
                if (SyncedProjectilesCount > 0)
                {
                    SyncedProjectilesCount = 0;
                    // Send empty tick so Client cleans up any leftover projectiles
                    byte[] empty = PacketCodec.Build(PacketType.ProjectilesStateTick, w => w.Write(0));
                    _mgr.ActiveTransport.Send(empty, reliable: false);
                }
                return;
            }

            int validCount = 0;
            for (int i = 0; i < projs.Count; i++)
            {
                if (projs[i] != null && projs[i].gameObject != null && projs[i].gameObject.activeInHierarchy)
                    validCount++;
            }

            int sendCount = Math.Min(validCount, 96);
            SyncedProjectilesCount = sendCount;

            byte[] packet = PacketCodec.Build(PacketType.ProjectilesStateTick, w =>
            {
                w.Write(sendCount);
                int written = 0;
                for (int i = 0; i < projs.Count && written < sendCount; i++)
                {
                    Projectile p = projs[i];
                    if (p == null || p.gameObject == null || !p.gameObject.activeInHierarchy)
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
                else
                {
                    // Spawn synced projectile on Client!
                    SpawnSyncedProjectileOnClient(data);
                }
            }

            // Destroy client projectiles that no longer exist on Host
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
            }
        }

        private void SpawnSyncedProjectileOnClient(ProjectileSyncData data)
        {
            Health owner = null;
            Health.Team team = (Health.Team)data.Team;
            if (team == Health.Team.PlayerTeam && PlayerFarming.playersCount > 0)
            {
                owner = PlayerFarming.players[0]?.health;
            }
            else if (Health.team2 != null && Health.team2.Count > 0)
            {
                owner = Health.team2[0];
            }

            if (owner == null) return;

            int netId = data.NetId;
            Vector3 spawnPos = new Vector3(data.PosX, data.PosY, 0f);

            IsApplyingRemoteProjectile = true;
            try
            {
                Action<List<Projectile>> cb = list =>
                {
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

                if (team == Health.Team.PlayerTeam)
                {
                    Projectile.CreatePlayerProjectiles(1, owner, spawnPos, data.Speed, 0f, data.Angle, explosive: false, callback: cb);
                }
                else
                {
                    Projectile.CreateProjectiles(1, owner, spawnPos, data.Speed, 0f, data.Angle, explosive: false, callback: cb);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[FullWorldSync] SpawnSyncedProjectileOnClient failed: {ex.Message}");
            }
            finally
            {
                IsApplyingRemoteProjectile = false;
            }
        }

        #endregion

        #region 5. Pickups & Loot Sync (Coins, Hearts, Wood, Stone, Bones, Souls, Food)

        public void RegisterHostPickup(PickUp pickup, InventoryItem.ITEM_TYPE type, int quantity, Vector3 pos, float startSpeed)
        {
            if (pickup == null || !_mgr.IsConnectedSession || _mgr.Role != NetRole.Host)
                return;

            if (!_hostPickupIds.TryGetValue(pickup, out NetIdBox box))
            {
                box = new NetIdBox { Id = _nextPickupId++ };
                _hostPickupIds.Add(pickup, box);
            }

            SyncedPickupsCount = PickUp.PickUps != null ? PickUp.PickUps.Count : 0;

            byte[] packet = PacketCodec.Build(PacketType.PickupSpawn, w =>
            {
                w.Write(box.Id);
                w.Write((int)type);
                w.Write(quantity);
                w.Write(pos.x);
                w.Write(pos.y);
                w.Write(pos.z);
                w.Write(startSpeed);
            });
            _mgr.ActiveTransport.Send(packet, reliable: true);
        }

        public void BroadcastHostPickupCollected(PickUp pickup)
        {
            if (pickup == null || !_mgr.IsConnectedSession || _mgr.Role != NetRole.Host)
                return;

            if (_hostPickupIds.TryGetValue(pickup, out NetIdBox box))
            {
                byte[] packet = PacketCodec.Build(PacketType.PickupCollect, w => w.Write(box.Id));
                _mgr.ActiveTransport.Send(packet, reliable: true);
            }
        }

        public void HandlePickupSpawn(BinaryReader r)
        {
            int netId = r.ReadInt32();
            InventoryItem.ITEM_TYPE type = (InventoryItem.ITEM_TYPE)r.ReadInt32();
            int qty = r.ReadInt32();
            Vector3 pos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            float startSpeed = r.ReadSingle();

            if (_clientPickups.ContainsKey(netId))
                return;

            IsApplyingRemotePickup = true;
            try
            {
                PickUp p = InventoryItem.Spawn(type, qty, pos, startSpeed);
                if (p != null)
                {
                    _clientPickups[netId] = p;
                    SyncedPickupsCount = _clientPickups.Count;
                }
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
            if (_clientPickups.TryGetValue(netId, out PickUp p))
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
                        try { UnityEngine.Object.Destroy(p.gameObject); } catch { }
                    }
                    finally
                    {
                        IsApplyingRemotePickup = false;
                    }
                }
            }
        }

        #endregion

        #region 6. Cult Base: Followers, Faith & Structures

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

        #region 7. World Interactions, Conversations & Crusade Map

        /// <summary>
        /// Returns true for personal/UI-menu interactions (build menu, cooking, follower wheel,
        /// shops, wardrobe, refinery, missionary, etc.) that should NEVER pop open a menu on
        /// the other player's screen. Important shared interactions (doors, portals, chests,
        /// revives, bosses, temple rituals, woodcutting, mining, combat loot) return false.
        /// </summary>
        public static bool IsPersonalMenuInteraction(Interaction interaction)
        {
            if (interaction == null) return false;
            string name = interaction.GetType().Name;

            // Always allow important shared world/combat/story interactions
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

            // Personal / menu-opening interactions (keep local to the player who triggered them!)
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

        public void BroadcastInteraction(Interaction interaction, StateMachine state)
        {
            if (interaction == null || !_mgr.IsConnectedSession || IsApplyingRemoteInteraction)
                return;

            // Never pop personal menus (build, cook, follower wheel, shops, etc.) on the other player's screen!
            if (IsPersonalMenuInteraction(interaction))
                return;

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
                    HarmonyLib.Traverse.Create(MMConversation.mmConversation).Method("HandleNextClicked").GetValue();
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
