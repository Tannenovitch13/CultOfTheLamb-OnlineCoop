using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace COTLOnlineCoop.Protocol
{
    public enum PacketType : byte
    {
        Hello = 1,
        Welcome = 2,
        Ping = 3,
        Pong = 4,

        WorldSnapshot = 10,
        ClientReady = 11,
        RequestResync = 12,

        PlayerInput = 20,
        WorldStateTick = 21,
        EnemiesStateTick = 22,
        ProjectilesStateTick = 23,
        FollowersStateTick = 24,

        SceneTransition = 30,
        RoomChange = 31,
        CrusadeMapNode = 32,
        LocationActivate = 33,
        DungeonRegenerate = 34,
        TransitionResume = 35,

        CoopLifecycle = 40,
        CombatAction = 41,
        DamageEvent = 42,
        DestructibleEvent = 43,

        PickupSpawn = 45,
        PickupCollect = 46,
        ProjectileDestroy = 47,

        InventorySync = 50,
        StructureEvent = 51,
        InteractionEvent = 52,
        ConversationEvent = 53,
        TrinketSync = 54,
        UpgradeUnlock = 55,
        StructureInventory = 56,
        PodiumSync = 57,
        ChestSync = 58,

        ChatMessage = 60
    }

    public enum CoopLifecycleEvent : byte
    {
        SpawnGoat = 1,
        DespawnGoat = 2,
        KnockOut = 3,
        WakeUp = 4
    }

    public enum CombatActionKind : byte
    {
        MeleeAttack = 1,
        CastSpell = 2,
        UseRelic = 3
    }

    public enum StructureEventKind : byte
    {
        Added = 1,
        Removed = 2,
        Moved = 3,
        Upgraded = 4
    }

    public enum ConversationEventKind : byte
    {
        NextLine = 1,
        Close = 2
    }

    /// <summary>
    /// Maps Cult of the Lamb RewiredConsts.Action IDs into a compact 32-bit bitmask.
    /// </summary>
    public static class InputActionMap
    {
        public static readonly int[] TrackedButtons = new int[]
        {
            2,   // 0: Attack
            9,   // 1: Interact
            68,  // 2: Interact_2
            67,  // 3: Interact_3
            66,  // 4: Interact_4
            13,  // 5: Shoot (Curse)
            16,  // 6: Dodge
            23,  // 7: Ability / ReturnToBase
            31,  // 8: TrackQuest
            58,  // 9: Bleat
            59,  // 10: Meditate
            64,  // 11: AdvanceDialogue
            69,  // 12: PlaceMoveUpgrade
            70,  // 13: RemoveFlip
            71,  // 14: Relic
            73,  // 15: CancelFishing
            93,  // 16: FleeceAbility
            94,  // 17: HeavyAttack
            98,  // 18: Drum1
            99,  // 19: Drum2
            100, // 20: Drum3
            38,  // 21: UI Confirm
            39,  // 22: UI Cancel
            43,  // 23: UI PageLeft
            44,  // 24: UI PageRight
            51,  // 25: UI EditBuildings
            56   // 26: UI Cook
        };

        private static readonly Dictionary<int, int> ActionToBit = BuildLookup();

        private static Dictionary<int, int> BuildLookup()
        {
            var dict = new Dictionary<int, int>(TrackedButtons.Length);
            for (int i = 0; i < TrackedButtons.Length; i++)
            {
                dict[TrackedButtons[i]] = i;
            }
            return dict;
        }

        public static bool TryGetBit(int rewiredActionId, out int bitIndex)
        {
            return ActionToBit.TryGetValue(rewiredActionId, out bitIndex);
        }
    }

    public struct InputFramePacket
    {
        public uint Sequence;
        public uint HeldMask;
        public uint DownMask;
        public uint UpMask;
        public float Horizontal;
        public float Vertical;
        public float SecondaryHorizontal;
        public float SecondaryVertical;
        public float UiHorizontal;
        public float UiVertical;
        public bool UsingMouse;
        public float AimWorldX;
        public float AimWorldY;
        public bool HasPlayerPos;
        public float PlayerPosX;
        public float PlayerPosY;
        public float PlayerFacingAngle;
        public int PlayerState;
        public int SceneHash;
        public bool HasRoom;
        public int RoomX;
        public int RoomY;

        public void Write(BinaryWriter w)
        {
            w.Write(Sequence);
            w.Write(HeldMask);
            w.Write(DownMask);
            w.Write(UpMask);
            w.Write(Horizontal);
            w.Write(Vertical);
            w.Write(SecondaryHorizontal);
            w.Write(SecondaryVertical);
            w.Write(UiHorizontal);
            w.Write(UiVertical);
            w.Write(UsingMouse);
            w.Write(AimWorldX);
            w.Write(AimWorldY);
            w.Write(HasPlayerPos);
            w.Write(PlayerPosX);
            w.Write(PlayerPosY);
            w.Write(PlayerFacingAngle);
            w.Write(PlayerState);
            w.Write(SceneHash);
            w.Write(HasRoom);
            w.Write(RoomX);
            w.Write(RoomY);
        }

        public static InputFramePacket Read(BinaryReader r)
        {
            return new InputFramePacket
            {
                Sequence = r.ReadUInt32(),
                HeldMask = r.ReadUInt32(),
                DownMask = r.ReadUInt32(),
                UpMask = r.ReadUInt32(),
                Horizontal = r.ReadSingle(),
                Vertical = r.ReadSingle(),
                SecondaryHorizontal = r.ReadSingle(),
                SecondaryVertical = r.ReadSingle(),
                UiHorizontal = r.ReadSingle(),
                UiVertical = r.ReadSingle(),
                UsingMouse = r.ReadBoolean(),
                AimWorldX = r.ReadSingle(),
                AimWorldY = r.ReadSingle(),
                HasPlayerPos = r.ReadBoolean(),
                PlayerPosX = r.ReadSingle(),
                PlayerPosY = r.ReadSingle(),
                PlayerFacingAngle = r.ReadSingle(),
                PlayerState = r.ReadInt32(),
                SceneHash = r.ReadInt32(),
                HasRoom = r.ReadBoolean(),
                RoomX = r.ReadInt32(),
                RoomY = r.ReadInt32()
            };
        }
    }

    public struct PlayerSyncData
    {
        public bool Exists;
        public float PosX;
        public float PosY;
        public float PosZ;
        public float FacingAngle;
        public float LookAngle;
        public int State;
        public float HP;
        public float TotalHP;
        public float BlueHearts;
        public float BlackHearts;
        public float SpiritHearts;
        public float TotalSpiritHearts;
        public float FireHearts;
        public float IceHearts;
        public float Fervor;
        public float MaxFervor;
        public int WeaponType;
        public int WeaponLevel;
        public int CurseType;
        public int CurseLevel;
        public int RelicType;
        public float RelicCharge;
        public bool IsKnockedOut;
        public string AnimName;
        public bool AnimLoop;
        public float SkeletonScaleX;

        public void Write(BinaryWriter w)
        {
            w.Write(Exists);
            if (!Exists) return;
            w.Write(PosX);
            w.Write(PosY);
            w.Write(PosZ);
            w.Write(FacingAngle);
            w.Write(LookAngle);
            w.Write(State);
            w.Write(HP);
            w.Write(TotalHP);
            w.Write(BlueHearts);
            w.Write(BlackHearts);
            w.Write(SpiritHearts);
            w.Write(TotalSpiritHearts);
            w.Write(FireHearts);
            w.Write(IceHearts);
            w.Write(Fervor);
            w.Write(MaxFervor);
            w.Write(WeaponType);
            w.Write(WeaponLevel);
            w.Write(CurseType);
            w.Write(CurseLevel);
            w.Write(RelicType);
            w.Write(RelicCharge);
            w.Write(IsKnockedOut);
            w.Write(AnimName ?? "");
            w.Write(AnimLoop);
            w.Write(SkeletonScaleX);
        }

        public static PlayerSyncData Read(BinaryReader r)
        {
            var data = new PlayerSyncData { Exists = r.ReadBoolean() };
            if (!data.Exists) return data;
            data.PosX = r.ReadSingle();
            data.PosY = r.ReadSingle();
            data.PosZ = r.ReadSingle();
            data.FacingAngle = r.ReadSingle();
            data.LookAngle = r.ReadSingle();
            data.State = r.ReadInt32();
            data.HP = r.ReadSingle();
            data.TotalHP = r.ReadSingle();
            data.BlueHearts = r.ReadSingle();
            data.BlackHearts = r.ReadSingle();
            data.SpiritHearts = r.ReadSingle();
            data.TotalSpiritHearts = r.ReadSingle();
            data.FireHearts = r.ReadSingle();
            data.IceHearts = r.ReadSingle();
            data.Fervor = r.ReadSingle();
            data.MaxFervor = r.ReadSingle();
            data.WeaponType = r.ReadInt32();
            data.WeaponLevel = r.ReadInt32();
            data.CurseType = r.ReadInt32();
            data.CurseLevel = r.ReadInt32();
            data.RelicType = r.ReadInt32();
            data.RelicCharge = r.ReadSingle();
            data.IsKnockedOut = r.ReadBoolean();
            data.AnimName = r.ReadString();
            data.AnimLoop = r.ReadBoolean();
            data.SkeletonScaleX = r.ReadSingle();
            return data;
        }
    }

    public struct EnemySyncData
    {
        public int Index;
        public int TypeHash;
        public float PosX;
        public float PosY;
        public float PosZ;
        public float Vx;
        public float Vy;
        public float HP;
        public float TotalHP;
        public float FacingAngle;
        public int State;
        public bool Alive;
        public bool Invincible;
        public string AnimName;
        public bool AnimLoop;
        public float AnimTimeScale;
        public float SkeletonScaleX;

        public void Write(BinaryWriter w)
        {
            w.Write(Index);
            w.Write(TypeHash);
            w.Write(PosX);
            w.Write(PosY);
            w.Write(PosZ);
            w.Write(Vx);
            w.Write(Vy);
            w.Write(HP);
            w.Write(TotalHP);
            w.Write(FacingAngle);
            w.Write(State);
            w.Write(Alive);
            w.Write(Invincible);
            w.Write(AnimName ?? "");
            w.Write(AnimLoop);
            w.Write(AnimTimeScale);
            w.Write(SkeletonScaleX);
        }

        public static EnemySyncData Read(BinaryReader r)
        {
            return new EnemySyncData
            {
                Index = r.ReadInt32(),
                TypeHash = r.ReadInt32(),
                PosX = r.ReadSingle(),
                PosY = r.ReadSingle(),
                PosZ = r.ReadSingle(),
                Vx = r.ReadSingle(),
                Vy = r.ReadSingle(),
                HP = r.ReadSingle(),
                TotalHP = r.ReadSingle(),
                FacingAngle = r.ReadSingle(),
                State = r.ReadInt32(),
                Alive = r.ReadBoolean(),
                Invincible = r.ReadBoolean(),
                AnimName = r.ReadString(),
                AnimLoop = r.ReadBoolean(),
                AnimTimeScale = r.ReadSingle(),
                SkeletonScaleX = r.ReadSingle()
            };
        }
    }

    public struct ProjectileSyncData
    {
        public int NetId;
        public byte Team;
        public float PosX;
        public float PosY;
        public float Angle;
        public float Speed;
        public float SpeedMultiplier;
        public float TurningSpeed;

        public void Write(BinaryWriter w)
        {
            w.Write(NetId);
            w.Write(Team);
            w.Write(PosX);
            w.Write(PosY);
            w.Write(Angle);
            w.Write(Speed);
            w.Write(SpeedMultiplier);
            w.Write(TurningSpeed);
        }

        public static ProjectileSyncData Read(BinaryReader r)
        {
            return new ProjectileSyncData
            {
                NetId = r.ReadInt32(),
                Team = r.ReadByte(),
                PosX = r.ReadSingle(),
                PosY = r.ReadSingle(),
                Angle = r.ReadSingle(),
                Speed = r.ReadSingle(),
                SpeedMultiplier = r.ReadSingle(),
                TurningSpeed = r.ReadSingle()
            };
        }
    }

    public struct FollowerSyncData
    {
        public int FollowerId;
        public float PosX;
        public float PosY;
        public float FacingAngle;
        public int State;
        public string AnimName;
        public bool AnimLoop;
        public float SkeletonScaleX;

        public void Write(BinaryWriter w)
        {
            w.Write(FollowerId);
            w.Write(PosX);
            w.Write(PosY);
            w.Write(FacingAngle);
            w.Write(State);
            w.Write(AnimName ?? "");
            w.Write(AnimLoop);
            w.Write(SkeletonScaleX);
        }

        public static FollowerSyncData Read(BinaryReader r)
        {
            return new FollowerSyncData
            {
                FollowerId = r.ReadInt32(),
                PosX = r.ReadSingle(),
                PosY = r.ReadSingle(),
                FacingAngle = r.ReadSingle(),
                State = r.ReadInt32(),
                AnimName = r.ReadString(),
                AnimLoop = r.ReadBoolean(),
                SkeletonScaleX = r.ReadSingle()
            };
        }
    }

    public struct DamageEventPacket
    {
        public byte Team;
        public int TeamIndex;
        public int NameHash;
        public float PosX;
        public float PosY;
        public float Damage;
        public float AttackLocX;
        public float AttackLocY;
        public int AttackType;
        public int AttackFlags;
        public bool BreakBlocking;
        public int AttackerPlayerIdx; // -1 if enemy/environment, 0 = Lamb, 1 = Goat
        public float ResultingHP;
        public bool Killed;

        public void Write(BinaryWriter w)
        {
            w.Write(Team);
            w.Write(TeamIndex);
            w.Write(NameHash);
            w.Write(PosX);
            w.Write(PosY);
            w.Write(Damage);
            w.Write(AttackLocX);
            w.Write(AttackLocY);
            w.Write(AttackType);
            w.Write(AttackFlags);
            w.Write(BreakBlocking);
            w.Write(AttackerPlayerIdx);
            w.Write(ResultingHP);
            w.Write(Killed);
        }

        public static DamageEventPacket Read(BinaryReader r)
        {
            return new DamageEventPacket
            {
                Team = r.ReadByte(),
                TeamIndex = r.ReadInt32(),
                NameHash = r.ReadInt32(),
                PosX = r.ReadSingle(),
                PosY = r.ReadSingle(),
                Damage = r.ReadSingle(),
                AttackLocX = r.ReadSingle(),
                AttackLocY = r.ReadSingle(),
                AttackType = r.ReadInt32(),
                AttackFlags = r.ReadInt32(),
                BreakBlocking = r.ReadBoolean(),
                AttackerPlayerIdx = r.ReadInt32(),
                ResultingHP = r.ReadSingle(),
                Killed = r.ReadBoolean()
            };
        }
    }

    public struct CombatActionPacket
    {
        public byte PlayerIndex; // 0 = Lamb, 1 = Goat
        public CombatActionKind Kind;
        public int EquipmentId;
        public float PosX;
        public float PosY;
        public float FacingAngle;
        public float AimAngle;

        public void Write(BinaryWriter w)
        {
            w.Write(PlayerIndex);
            w.Write((byte)Kind);
            w.Write(EquipmentId);
            w.Write(PosX);
            w.Write(PosY);
            w.Write(FacingAngle);
            w.Write(AimAngle);
        }

        public static CombatActionPacket Read(BinaryReader r)
        {
            return new CombatActionPacket
            {
                PlayerIndex = r.ReadByte(),
                Kind = (CombatActionKind)r.ReadByte(),
                EquipmentId = r.ReadInt32(),
                PosX = r.ReadSingle(),
                PosY = r.ReadSingle(),
                FacingAngle = r.ReadSingle(),
                AimAngle = r.ReadSingle()
            };
        }
    }

    public static class PacketCodec
    {
        public static byte[] Build(PacketType type, Action<BinaryWriter> writeBody)
        {
            using var ms = new MemoryStream(128);
            using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            w.Write((byte)type);
            writeBody?.Invoke(w);
            w.Flush();
            return ms.ToArray();
        }
    }
}
