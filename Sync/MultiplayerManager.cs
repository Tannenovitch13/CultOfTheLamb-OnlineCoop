using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using COTLOnlineCoop.Input;
using COTLOnlineCoop.Network;
using COTLOnlineCoop.Protocol;
using Data.Serialization;
using MessagePack;
using MMBiomeGeneration;
using MMTools;
using src.UINavigator;
using Steamworks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace COTLOnlineCoop.Sync
{
    public enum NetRole
    {
        None,
        Host,
        Client
    }

    public sealed class MultiplayerManager : MonoBehaviour
    {
        public static MultiplayerManager Instance { get; private set; }

        public NetRole Role { get; private set; } = NetRole.None;
        public TransportKind SelectedTransport { get; set; } = TransportKind.SteamP2P;

        public SteamP2PTransport SteamTransport { get; private set; }
        public TcpTransport TcpTransport { get; private set; }
        public LobbyDiscovery Discovery { get; private set; }
        public INetworkTransport ActiveTransport => SelectedTransport == TransportKind.SteamP2P
            ? (INetworkTransport)SteamTransport
            : TcpTransport;

        public VirtualInputManager InputManager { get; } = new VirtualInputManager();
        public FullWorldSync FullSync { get; private set; }

        public bool IsSessionActive => ActiveTransport != null && ActiveTransport.IsActive && Role != NetRole.None;
        public bool IsConnectedSession => ActiveTransport != null && ActiveTransport.IsConnected && Role != NetRole.None;
        public bool IsOverlayBlockingGameplay { get; set; }
        public bool AutoJoinDiscoveredLobby { get; set; }
        private float _autoJoinCooldownUntil;
        private string _lastLobbyMetaScene = "";
        private bool _lastLobbyMetaFull;

        public bool IndependentCamera { get; set; } = true;
        public bool SyncEnemies { get; set; } = true;
        public bool SyncCombatAndDamage { get; set; } = true;
        public bool SyncProjectiles { get; set; } = true;
        public bool SyncPickups { get; set; } = true;
        public bool SyncFollowers { get; set; } = true;
        public bool SyncInteractions { get; set; } = true;
        public int PingMs { get; private set; }
        public string RemoteName { get; private set; } = "";
        public string LastStatus { get; private set; } = "Hors ligne";

        // Sync coordination flags
        public int? PendingDungeonSeed { get; set; }
        public int? PendingRoomX { get; set; }
        public int? PendingRoomY { get; set; }
        public FollowerLocation? PendingLocation { get; set; }
        public bool IsApplyingRemoteTransition { get; private set; }
        public bool IsApplyingRemoteRoomChange { get; private set; }
        public bool IsApplyingRemoteCoopLifecycle { get; private set; }
        public bool IsApplyingRemoteLocation { get; private set; }
        public bool IsApplyingRemoteRegenerate { get; private set; }
        public bool ClientWorldLoaded { get; private set; }
        private bool _clientHasCompletedInitialLoad;

        // Latest Host scene/room context & cutscene/room-change state (Opus Audits A & B)
        private string _lastHostScene = "";
        private bool _lastHostHasBiome;
        private int _lastHostRoomX;
        private int _lastHostRoomY;
        private float _lambStateMismatch;
        private float _goatStateMismatch;
        private float _remoteGoToSince = -1f;
        private uint _tickSeq;
        private uint _lastTickSeq;

        public static bool InCinematic => MMConversation.isPlaying || LetterBox.IsPlaying;

        // Prepared transition metadata on Host (captured in MMTransition.Play, sent in LoadScene AFTER CallBack!)
        private MMTransition.TransitionType _preparedTransitionType = MMTransition.TransitionType.ChangeRoomWaitToResume;
        private string _preparedTransitionScene = "";

        // Anti-softlock drift watchdogs (Opus B #3, #4, #5, #6, #8: wall-clock Persisted timers & single room queue)
        private float _sceneMismatchSince = -1f;
        private float _roomMismatchSince = -1f;
        private float _doorMismatchSince = -1f;
        private bool _sharedCine;
        private float _cineEndedAt = -1f;
        private float _roomChangeStarted = -1f;
        private float _lastRemoteRoomApply = -99f;
        private bool _isRegenerating;
        private bool _pendingTransitionResume;
        private bool _pendingIndoorGoatSnap;
        private int _transitionWatchdogId;
        private float _lastKnockoutSyncTime = -99f;
        private float _lastResyncRequestTime;
        private float _lastRoomOrSceneEnterTime;
        private float _transitionSince = -1f;
        private float _oobTimer;
        private float _goatBlockedTimer;
        private Vector3? _sceneSafePos;
        private string _lastBroadcastScene = "";
        private float _lastBroadcastSceneTime;
        private Coroutine _transitionSafetyCoroutine;
        private Coroutine _queuedRemoteLoadCoroutine;
        private Coroutine _suppressedRoomCoroutine;

        public bool RoomChanging => _roomChangeStarted >= 0f && Time.realtimeSinceStartup - _roomChangeStarted < 6.0f;

        // Cached exact room polygon outlines (Opus fix #1: handles concave, L-shaped & donut rooms)
        private static readonly List<List<Vector2[]>> _roomOutlines = new List<List<Vector2[]>>();
        private static MMRoomGeneration.GenerateRoom _outlineRoom;
        private static float _outlineCacheTime;
        private static readonly HarmonyLib.AccessTools.FieldRef<Door, bool> DoorUsedRef =
            HarmonyLib.AccessTools.FieldRefAccess<Door, bool>("Used");

        public List<string> EventLog { get; } = new List<string>();
        private const int MaxLogEntries = 30;

        // Tick accumulators
        private float _inputSendTimer;
        private float _worldStateTimer;
        private float _inventorySyncTimer;
        private float _pingTimer;
        private float _goatWatchdogTimer;
        private float _lastPingSentTime;

        private const float InputSendInterval = 1f / 30f;    // 30 Hz
        private const float WorldStateInterval = 1f / 20f;   // 20 Hz
        private const float InventorySyncInterval = 2.0f;    // 0.5 Hz
        private const float PingInterval = 2.0f;

        private PlayerSyncData _latestLambState;
        private PlayerSyncData _latestGoatState;
        private bool _hasWorldState;
        private string _lastLambAnim = "";

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(this);
                return;
            }
            Instance = this;

            SteamTransport = new SteamP2PTransport();
            TcpTransport = new TcpTransport();
            Discovery = new LobbyDiscovery();
            FullSync = new FullWorldSync(this);
            FullSync.WireStaticEvents();

            WireTransport(SteamTransport);
            WireTransport(TcpTransport);

            SteamTransport.OnSteamInviteAccepted += HandleSteamInviteAccepted;
            SceneManager.sceneLoaded += OnSceneLoaded;
            BiomeGenerator.OnBiomeLeftRoom += OnBiomeLeftRoom;
            BiomeGenerator.OnBiomeChangeRoom += OnBiomeRoomChanged;

            // Default to DirectTcp if Steam isn't available
            if (!SteamTransport.IsSteamAvailable())
            {
                SelectedTransport = TransportKind.DirectTcp;
            }

            AddLog("Mod Co-op En Ligne prêt. Appuyez sur F8 pour ouvrir le menu.");
        }

        private void OnDestroy()
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
            BiomeGenerator.OnBiomeLeftRoom -= OnBiomeLeftRoom;
            BiomeGenerator.OnBiomeChangeRoom -= OnBiomeRoomChanged;
            FullSync?.UnwireStaticEvents();
            Discovery?.Dispose();
            SteamTransport?.Dispose();
            TcpTransport?.Dispose();
        }

        private void OnBiomeLeftRoom()
        {
            // Opus B #7: Clear old-room enemy/pickup/projectile caches BEFORE new room activates!
            FullSync?.ResetSceneCaches(clearQueuedPackets: false);
            _roomChangeStarted = Time.realtimeSinceStartup;
            _sceneSafePos = null;
            _hasWorldState = false;
            _outlineRoom = null;
        }

        private void OnBiomeRoomChanged()
        {
            _roomChangeStarted = -1f;
            _isRegenerating = false;
            _sceneSafePos = null;
            _hasWorldState = false;
            _lambStateMismatch = 0f;
            _goatStateMismatch = 0f;
            _lastLambAnim = "";
            _remoteGoToSince = -1f;
            _doorMismatchSince = -1f;
            _lastRoomOrSceneEnterTime = Time.realtimeSinceStartup;
            _oobTimer = 0f;
            _goatBlockedTimer = 0f;
            _outlineRoom = null;

            if (_pendingTransitionResume && MMTransition.IsPlaying)
            {
                _pendingTransitionResume = false;
                try { MMTransition.CanResume = true; MMTransition.ResumePlay(); } catch { }
            }

            if (IsConnectedSession)
            {
                if (Role == NetRole.Client)
                {
                    StartCoroutine(DrainRoomPacketsAfterInitRoutine());
                }
                else if (Role == NetRole.Host)
                {
                    StartCoroutine(SendInitialRoomPodiumsRoutine());
                }
            }
        }

        private IEnumerator DrainRoomPacketsAfterInitRoutine()
        {
            // Drain immediately and once more after 0.35s so async Addressable chests/podiums are initialized!
            FullSync?.DrainQueuedRoomPackets();
            yield return new WaitForSecondsRealtime(0.35f);
            FullSync?.DrainQueuedRoomPackets();
        }

        private IEnumerator SendInitialRoomPodiumsRoutine()
        {
            yield return new WaitForSecondsRealtime(0.45f);
            if (IsConnectedSession && Role == NetRole.Host)
            {
                FullSync?.SendPodiumsSync();
            }
        }

        private static bool Persisted(ref float since, bool condition, float seconds)
        {
            if (!condition)
            {
                since = -1f;
                return false;
            }
            float now = Time.realtimeSinceStartup;
            if (since < 0f) since = now;
            if (now - since < seconds) return false;
            since = -1f;
            return true;
        }

        /// <summary>
        /// Opus fix #1: Exact even-odd point-in-polygon check against GenerateRoom's Island CompositeCollider2D outlines.
        /// Returns null in Base/Hub or when no outline exists (callers must NOT block or rescue when null).
        /// </summary>
        public static bool? IsInsideRoom(Vector2 p, float tolerance = 0f)
        {
            var room = MMRoomGeneration.GenerateRoom.Instance;
            if (BiomeGenerator.Instance == null || BiomeGenerator.Instance.CurrentRoom == null || room == null)
                return null;

            if (room != _outlineRoom || Time.realtimeSinceStartup - _outlineCacheTime > 1f)
            {
                _outlineRoom = room;
                _outlineCacheTime = Time.realtimeSinceStartup;
                _roomOutlines.Clear();
                int islandLayer = LayerMask.NameToLayer("Island");
                var seen = new HashSet<CompositeCollider2D>();

                if (room.RoomTransform != null && !room.RoomTransform.isTrigger && room.RoomTransform.pathCount > 0)
                {
                    AddCompositeOutline(room.RoomTransform, seen);
                }

                foreach (var c in room.GetComponentsInChildren<CompositeCollider2D>())
                {
                    if (c == null || c.gameObject.layer != islandLayer || c.isTrigger || c.pathCount == 0) continue;
                    AddCompositeOutline(c, seen);
                }
            }

            if (_roomOutlines.Count == 0) return null;

            float tolSq = tolerance * tolerance;
            foreach (var paths in _roomOutlines)
            {
                bool inside = false; // even-odd across all paths, so holes/L-shapes work accurately
                foreach (var pts in paths)
                {
                    for (int i = 0, j = pts.Length - 1; i < pts.Length; j = i++)
                    {
                        Vector2 a = pts[i], b = pts[j];
                        if ((a.y > p.y) != (b.y > p.y) &&
                            p.x < (b.x - a.x) * (p.y - a.y) / (b.y - a.y) + a.x)
                        {
                            inside = !inside;
                        }
                        if (tolerance > 0f)
                        {
                            Vector2 ab = b - a;
                            float t = Mathf.Clamp01(Vector2.Dot(p - a, ab) / Mathf.Max(ab.sqrMagnitude, 1e-6f));
                            if ((a + ab * t - p).sqrMagnitude <= tolSq) return true;
                        }
                    }
                }
                if (inside) return true;
            }
            return false;
        }

        private static void AddCompositeOutline(CompositeCollider2D c, HashSet<CompositeCollider2D> seen)
        {
            if (!seen.Add(c)) return;
            var paths = new List<Vector2[]>();
            for (int i = 0; i < c.pathCount; i++)
            {
                int count = c.GetPathPointCount(i);
                if (count < 3) continue;
                var pts = new Vector2[count];
                c.GetPath(i, pts);
                for (int k = 0; k < pts.Length; k++)
                {
                    pts[k] = c.transform.TransformPoint(pts[k]);
                }
                paths.Add(pts);
            }
            if (paths.Count > 0) _roomOutlines.Add(paths);
        }

        /// <summary>
        /// Opus fix #3: Continuously monitors the locally owned character (Host=Lamb, Client=Goat)
        /// and rescues it safely inside the dungeon room if it ever stays outside the polygon for 1.5s.
        /// </summary>
        private void TickLocalOutOfBounds(float dt)
        {
            int idx = Role == NetRole.Client ? 1 : 0;
            if (PlayerFarming.players == null || PlayerFarming.players.Count <= idx)
            {
                _oobTimer = 0f;
                return;
            }

            PlayerFarming me = PlayerFarming.players[idx];
            bool entering = me != null && me.GoToAndStopping &&
                            Time.realtimeSinceStartup - _lastRoomOrSceneEnterTime < 8f;

            if (me == null || !me.gameObject.activeInHierarchy || entering || Time.timeScale <= 0f ||
                MMTransition.IsPlaying || MMConversation.isPlaying || LetterBox.IsPlaying ||
                IsInsideRoom(me.transform.position, 0.75f) != false)
            {
                _oobTimer = 0f;
                return;
            }

            _oobTimer += dt;
            if (_oobTimer < 1.5f) return;

            _oobTimer = 0f;
            if (TryGetRescuePosition(idx, out Vector3 pos))
            {
                PlacePlayer(me, pos, snapCamera: true);
                AddLog("Hors-limites détecté -> personnage replacé dans la salle.");
            }
        }

        private void RecordSceneSafePos()
        {
            int idx = Role == NetRole.Client ? 1 : 0;
            if (_sceneSafePos.HasValue || MMTransition.IsPlaying || PlayerFarming.players == null ||
                PlayerFarming.players.Count <= idx ||
                Time.realtimeSinceStartup - _lastRoomOrSceneEnterTime < 2.5f)
            {
                return;
            }

            var me = PlayerFarming.players[idx];
            if (me != null && me.state != null && !me.GoToAndStopping && IsLocomotionState(me.state.CURRENT_STATE))
            {
                _sceneSafePos = me.transform.position;
            }
        }

        private bool TryGetRescuePosition(int idx, out Vector3 pos)
        {
            int other = 1 - idx;
            if (PlayerFarming.players != null && PlayerFarming.players.Count > other &&
                PlayerFarming.players[other] != null &&
                PlayerFarming.players[other].gameObject.activeInHierarchy)
            {
                Vector3 o = PlayerFarming.players[other].transform.position;
                if (IsInsideRoom(o) != false && TryFindSpot(o, 2.5f, true, out pos))
                    return true;
            }

            var room = MMRoomGeneration.GenerateRoom.Instance;
            if (room != null && IsInsideRoom(room.transform.position).HasValue)
            {
                if (TryFindSpot(room.transform.position, 15f, false, out pos))
                    return true;
            }

            pos = _sceneSafePos ?? Vector3.zero;
            return _sceneSafePos.HasValue;
        }

        private static bool TryFindSpot(Vector3 origin, float maxRadius, bool needLineOfSight, out Vector3 pos)
        {
            int obstacles = LayerMask.GetMask("Obstacles");
            int walls = LayerMask.GetMask("Island", "Obstacles");
            for (float r = needLineOfSight ? 1.2f : 0f; r <= maxRadius; r += 0.8f)
            {
                int steps = r == 0f ? 1 : 12;
                for (int i = 0; i < steps; i++)
                {
                    float a = i * Mathf.PI / 6f;
                    Vector3 c = origin + new Vector3(Mathf.Cos(a), Mathf.Sin(a), 0f) * r;
                    if (IsInsideRoom(c) == false) continue;
                    if (Physics2D.OverlapCircle(c, 0.35f, obstacles) != null) continue;
                    if (needLineOfSight && Physics2D.Linecast(origin, c, walls).collider != null) continue;
                    pos = c;
                    return true;
                }
            }
            pos = origin;
            return false;
        }

        private static void PlacePlayer(PlayerFarming p, Vector3 pos, bool snapCamera)
        {
            if (p == null) return;
            p.AbortGoTo();
            p.transform.position = pos;
            if (p.unitObject != null)
            {
                p.unitObject.vx = 0f;
                p.unitObject.vy = 0f;
            }
            if (p.state != null && !p.IsKnockedOut)
            {
                p.state.LockStateChanges = false;
                p.state.CURRENT_STATE = StateMachine.State.Idle;
            }
            if (snapCamera && CameraFollowTarget.Instance != null)
            {
                CameraFollowTarget.Instance.SnapTo(pos);
            }
        }

        /// <summary>
        /// Opus fix #4: When the Client walks into a dungeon door alone and ChangeRoom is suppressed,
        /// wait 2s for Host to follow; if Host stayed in the same room, clear the transition, reset Door.Used,
        /// re-enable colliders, and pull Goat safely back inside the room.
        /// </summary>
        public void OnClientRoomChangeSuppressed()
        {
            // Opus B #4/#5 + diff review #4: Ignore late local door callbacks if a remote room change just ran or is running,
            // and safely clear any stray local fade/colliders if we aren't actively inside ChangeRoomRoutine!
            if (RoomChanging)
                return;

            if (Time.realtimeSinceStartup - _lastRemoteRoomApply < 3.0f)
            {
                if (MMTransition.IsPlaying) SafeResetTransition();
                PlayerFarming.SetCollidersActive(true);
                return;
            }

            if (_suppressedRoomCoroutine == null)
            {
                _suppressedRoomCoroutine = StartCoroutine(SuppressedRoomRoutine());
            }
        }

        private IEnumerator SuppressedRoomRoutine()
        {
            var bg = BiomeGenerator.Instance;
            int x = bg != null ? bg.CurrentX : 0;
            int y = bg != null ? bg.CurrentY : 0;
            yield return new WaitForSecondsRealtime(2.0f);
            _suppressedRoomCoroutine = null;

            if (!IsConnectedSession || Role != NetRole.Client || bg == null || bg != BiomeGenerator.Instance ||
                bg.CurrentX != x || bg.CurrentY != y)
            {
                yield break;
            }

            // Opus B #5: If a Host room change is already queued, just clear the local fade & let TickPendingRoom() execute it!
            if (PendingRoomX.HasValue)
            {
                if (MMTransition.IsPlaying) SafeResetTransition();
                PlayerFarming.SetCollidersActive(true);
                yield break;
            }

            if (MMTransition.IsPlaying) SafeResetTransition();
            if (Door.Doors != null)
            {
                for (int i = 0; i < Door.Doors.Count; i++)
                {
                    if (Door.Doors[i] != null) DoorUsedRef(Door.Doors[i]) = false;
                }
            }
            PlayerFarming.SetCollidersActive(true);

            if (PlayerFarming.players != null && PlayerFarming.players.Count > 1 && PlayerFarming.players[1] != null)
            {
                bool found = TryGetRescuePosition(1, out Vector3 pos);
                PlacePlayer(PlayerFarming.players[1], found ? pos : PlayerFarming.players[1].transform.position, snapCamera: true);
            }
        }

        private void WireTransport(INetworkTransport transport)
        {
            transport.OnPeerConnected += () => HandlePeerConnected(transport);
            transport.OnPeerDisconnected += reason => HandlePeerDisconnected(transport, reason);
            transport.OnPacketReceived += data => HandlePacketReceived(data);
            transport.OnStatusChanged += status =>
            {
                LastStatus = status;
                AddLog($"[Réseau] {status}");
            };
        }

        public void AddLog(string msg)
        {
            string entry = $"[{DateTime.Now:HH:mm:ss}] {msg}";
            EventLog.Add(entry);
            while (EventLog.Count > MaxLogEntries)
                EventLog.RemoveAt(0);
            Plugin.Log.LogInfo(msg);
        }

        public string GetLocalPlayerName()
        {
            try
            {
                if (SteamManager.Initialized)
                {
                    string name = SteamFriends.GetPersonaName();
                    if (!string.IsNullOrWhiteSpace(name)) return name;
                }
            }
            catch { }
            return Environment.UserName ?? "Joueur";
        }

        #region Public Host / Client Controls

        public void StartHost(TransportKind kind, string hostArg)
        {
            StopSession();
            SelectedTransport = kind;
            Role = NetRole.Host;
            ClientWorldLoaded = false;
            _tickSeq = 0;
            Application.runInBackground = true;
            ActiveTransport.StartHost(hostArg);
            AddLog($"Hébergement démarré ({kind}).");
        }

        public void JoinGame(TransportKind kind, string targetArg)
        {
            StopSession();
            SelectedTransport = kind;
            Role = NetRole.Client;
            ClientWorldLoaded = false;
            _hasWorldState = false;
            _lastTickSeq = 0;
            Application.runInBackground = true;
            ActiveTransport.Connect(targetArg);
            AddLog($"Tentative de connexion ({kind}) vers {targetArg}...");
        }

        public void JoinDiscoveredLobby(DiscoveredLobby lobby)
        {
            if (lobby == null) return;
            AutoJoinDiscoveredLobby = false;
            AddLog($"Auto-Discovery : connexion au salon de {lobby.HostName} ({lobby.SourceLabel})...");
            JoinGame(lobby.Transport, lobby.TargetAddress);
        }

        public void RefreshDiscoveredLobbies()
        {
            Discovery?.RefreshNow(SteamTransport != null ? SteamTransport.LobbyId : CSteamID.Nil);
        }

        public void StopSession()
        {
            NetRole previousRole = Role;
            Role = NetRole.None;
            AutoJoinDiscoveredLobby = false;
            _autoJoinCooldownUntil = Time.realtimeSinceStartup + 5.0f;
            ClientWorldLoaded = false;
            _clientHasCompletedInitialLoad = false;
            _hasWorldState = false;
            _lastHostScene = "";
            _lambStateMismatch = 0f;
            _goatStateMismatch = 0f;
            _remoteGoToSince = -1f;
            _sceneMismatchSince = -1f;
            _roomMismatchSince = -1f;
            _doorMismatchSince = -1f;
            _sharedCine = false;
            _cineEndedAt = -1f;
            _roomChangeStarted = -1f;
            _isRegenerating = false;
            _pendingTransitionResume = false;
            _pendingIndoorGoatSnap = false;
            _tickSeq = 0;
            _lastTickSeq = 0;
            PendingDungeonSeed = null;
            PendingRoomX = null;
            PendingRoomY = null;
            PendingLocation = null;
            RemoteName = "";
            PingMs = 0;

            InputManager.Remote.Clear();
            FullSync?.ResetSceneCaches();
            SteamTransport?.Disconnect();
            TcpTransport?.Disconnect();

            if (CoopManager.Instance != null)
            {
                CoopManager.Instance.temporaryDisableRemoval = false;
            }

            if (previousRole == NetRole.Host && CoopManager.CoopActive && PlayerFarming.playersCount > 1)
            {
                AddLog("Session arrêtée. La Chèvre reste locale ou peut être retirée via le menu.");
            }
            LastStatus = "Hors ligne";
        }

        public void SpawnGoatManually()
        {
            EnsureGoatSpawned(playEffects: false);
            if (IsConnectedSession && Role == NetRole.Host)
            {
                SendCoopLifecycle(CoopLifecycleEvent.SpawnGoat, 1, -1f);
            }
        }

        public void RequestResyncFromHost()
        {
            if (!IsConnectedSession || Role != NetRole.Client) return;
            if (Time.realtimeSinceStartup - _lastResyncRequestTime < 3f) return;
            _lastResyncRequestTime = Time.realtimeSinceStartup;
            byte[] pkt = PacketCodec.Build(PacketType.RequestResync, null);
            ActiveTransport.Send(pkt, reliable: true);
            AddLog("Demande de resynchronisation envoyée à l'hôte...");
        }

        /// <summary>
        /// Emergency anti-softlock recovery: unlocks movement/state, closes stuck letterbox/conversation,
        /// restores Time.timeScale, and teleports to a GUARANTEED walkable interior position (never into the void!).
        /// </summary>
        public void EmergencyUnstickLocalPlayer()
        {
            try
            {
                // Opus fix #7: Never abort a legitimate in-progress scene load!
                if (!IsPlayableScene(SceneManager.GetActiveScene().name) ||
                    (MMTransition.IsPlaying && (_transitionSince < 0f || Time.realtimeSinceStartup - _transitionSince < 8f)))
                {
                    AddLog("Chargement en cours, réessayez dans quelques secondes.");
                    return;
                }

                Time.timeScale = 1f;
                PlayerFarming.SetCollidersActive(true);
                if (MonoSingleton<UINavigatorNew>.Instance != null)
                {
                    MonoSingleton<UINavigatorNew>.Instance.LockInput = false;
                    MonoSingleton<UINavigatorNew>.Instance.LockNavigation = false;
                    MonoSingleton<UINavigatorNew>.Instance.AllowInputOnlyFromPlayer = null;
                }

                if (MMConversation.isPlaying && MMConversation.mmConversation != null)
                {
                    MMConversation.mmConversation.Close(resetAnimation: true);
                }
                if (LetterBox.IsPlaying)
                {
                    LetterBox.Hide();
                }
                if (MMTransition.IsPlaying)
                {
                    SafeResetTransition();
                }

                // Opus fix #6: Safe shared rescue resolver (never teleports to arbitrary (0,0,0) or knocks out of KnockedOut state)
                int localIdx = Role == NetRole.Client ? 1 : 0;
                if (PlayerFarming.players == null || PlayerFarming.players.Count <= localIdx ||
                    PlayerFarming.players[localIdx] == null)
                {
                    if (IsConnectedSession) EnsureGoatSpawned(playEffects: false);
                    AddLog("Personnage absent : réapparition demandée.");
                    return;
                }

                PlayerFarming me = PlayerFarming.players[localIdx];
                bool found = TryGetRescuePosition(localIdx, out Vector3 dest);
                PlacePlayer(me, found ? dest : me.transform.position, snapCamera: true);
                AddLog(found ? "Personnage replacé en sécurité." : "Contrôles débloqués, aucune position sûre trouvée.");
            }
            catch (Exception ex)
            {
                AddLog($"Erreur déblocage : {ex.Message}");
            }
        }

        public void SendChat(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            string sender = GetLocalPlayerName();
            AddLog($"{sender}: {text}");
            if (IsConnectedSession)
            {
                byte[] pkt = PacketCodec.Build(PacketType.ChatMessage, w =>
                {
                    w.Write(sender);
                    w.Write(text);
                });
                ActiveTransport.Send(pkt, reliable: true);
            }
        }

        #endregion

        #region Connection Events

        private void HandleSteamInviteAccepted(ulong lobbyId)
        {
            AddLog($"Invitation Steam reçue ! Connexion au lobby {lobbyId}...");
            JoinGame(TransportKind.SteamP2P, lobbyId.ToString());
        }

        private void HandlePeerConnected(INetworkTransport transport)
        {
            if (transport != ActiveTransport) return;

            RemoteName = transport.RemotePlayerName;
            InputManager.Remote.Clear();

            // Send Hello
            byte[] hello = PacketCodec.Build(PacketType.Hello, w =>
            {
                w.Write(Plugin.PluginVersion);
                w.Write(GetLocalPlayerName());
            });
            transport.Send(hello, reliable: true);

            if (Role == NetRole.Host)
            {
                string activeScene = SceneManager.GetActiveScene().name;
                if (IsPlayableScene(activeScene))
                {
                    AddLog($"Synchronisation du monde vers {RemoteName} ({activeScene})...");
                    EnsureGoatSpawned(playEffects: false);
                    StartCoroutine(SendWorldSnapshotDelayed(0.45f));
                }
                else
                {
                    AddLog($"{RemoteName} a rejoint ! Chargez une sauvegarde pour démarrer ensemble.");
                    SendChat("En attente que l'hôte charge sa sauvegarde...");
                }
            }
        }

        private void HandlePeerDisconnected(INetworkTransport transport, string reason)
        {
            if (transport != ActiveTransport) return;

            InputManager.Remote.Clear();
            ClientWorldLoaded = false;
            _hasWorldState = false;
            PingMs = 0;

            AddLog($"Déconnexion: {reason}");
            if (Role == NetRole.Client)
            {
                StopSession();
            }
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            // Opus fix: ignore additive scene loads so watchdogs & state aren't clobbered
            if (mode == LoadSceneMode.Additive) return;

            FullSync?.ResetSceneCaches();
            _lastLambAnim = "";
            _hasWorldState = false;
            _lambStateMismatch = 0f;
            _oobTimer = 0f;
            _goatBlockedTimer = 0f;
            _sceneSafePos = null;
            _outlineRoom = null;
            _lastRoomOrSceneEnterTime = Time.realtimeSinceStartup;
            InputManager.Remote.Clear();

            if (!IsConnectedSession) return;

            if (Role == NetRole.Client && IsPlayableScene(scene.name))
            {
                StartCoroutine(FinalizeClientSceneJoinRoutine(scene.name));
            }
            else if (Role == NetRole.Host && IsPlayableScene(scene.name))
            {
                StartCoroutine(EnsureHostGoatAfterSceneLoad());
            }
        }

        private IEnumerator EnsureHostGoatAfterSceneLoad()
        {
            yield return new WaitForSecondsRealtime(0.4f);
            if (IsConnectedSession && Role == NetRole.Host)
            {
                EnsureGoatSpawned(playEffects: false);
            }
        }

        private IEnumerator FinalizeClientSceneJoinRoutine(string sceneName)
        {
            // Wait for LocationManager initialization before spawning Goat so we don't race PlacePlayer
            float locWait = 8f;
            while (LocationManager._Instance != null && !LocationManager._Instance.IsInitialized && locWait > 0f)
            {
                locWait -= Time.unscaledDeltaTime;
                yield return null;
            }

            // Wait until PlayerFarming Lamb exists
            float timeout = 12f;
            while (PlayerFarming.playersCount < 1 && timeout > 0f)
            {
                timeout -= Time.unscaledDeltaTime;
                yield return null;
            }

            if (!IsConnectedSession || Role != NetRole.Client)
                yield break;

            CoopManager.CoopActive = true;
            yield return new WaitForSecondsRealtime(0.25f);
            EnsureGoatSpawned(playEffects: false);

            // Wait for Goat to finish spawning (even during territory entrance walks)
            float goatWait = 10f;
            while (PlayerFarming.playersCount < 2 && goatWait > 0f)
            {
                goatWait -= Time.unscaledDeltaTime;
                yield return null;
            }

            CoopManager.RefreshCoopPlayerRewired();

            // Snap Client camera directly onto Goat so it never pans wildly from Lamb
            if (IndependentCamera && CameraFollowTarget.Instance != null && PlayerFarming.players.Count > 1 && PlayerFarming.players[1] != null)
            {
                CameraFollowTarget.Instance.SnapTo(PlayerFarming.players[1].transform.position);
            }

            // Opus fix #6: Apply pending indoor sub-location (e.g. Church/Temple, Ratau Inside) after init
            if (PendingLocation.HasValue)
            {
                FollowerLocation targetLoc = PendingLocation.Value;
                PendingLocation = null;
                if (targetLoc != FollowerLocation.None && PlayerFarming.Location != targetLoc)
                {
                    HandleRemoteLocationActivate(targetLoc);
                }
            }

            // Guarantee loading screen always clears even on territories that don't invoke ResumePlay
            StartTransitionSafetyWatchdog(sceneName);

            // Opus B #5: PendingRoomX/Y is now applied uniformly by TickPendingRoom() in Update()!
            ClientWorldLoaded = true;
            byte[] ready = PacketCodec.Build(PacketType.ClientReady, w => w.Write(sceneName));
            ActiveTransport.Send(ready, reliable: true);
            AddLog($"Monde chargé ({sceneName}). Vous contrôlez la Chèvre !");
        }

        #endregion

        #region Update Loop

        private void Update()
        {
            // Opus fix #7: Track how long MMTransition has been playing so Unstick never kills a live load
            if (!MMTransition.IsPlaying) _transitionSince = -1f;
            else if (_transitionSince < 0f) _transitionSince = Time.realtimeSinceStartup;

            // Always poll Steam transport so invites work even before hosting/joining
            SteamTransport?.Poll();
            if (SelectedTransport == TransportKind.DirectTcp)
            {
                TcpTransport?.Poll();
            }

            // Lobby Auto-Discovery: Host announces LAN/VPN UDP & updates Steam metadata; Client scans Steam Friends + LAN/VPN
            if (Discovery != null)
            {
                string curScene = SceneManager.GetActiveScene().name ?? "";
                bool isHostTcp = Role == NetRole.Host && SelectedTransport == TransportKind.DirectTcp && TcpTransport != null && TcpTransport.IsActive;
                Discovery.SetHostAnnounceState(
                    isHostTcp,
                    GetLocalPlayerName(),
                    TcpTransport != null ? TcpTransport.ListeningPort : 7777,
                    curScene,
                    IsConnectedSession);

                if (Role == NetRole.Host && SelectedTransport == TransportKind.SteamP2P && SteamTransport != null && SteamTransport.IsActive)
                {
                    if (curScene != _lastLobbyMetaScene || IsConnectedSession != _lastLobbyMetaFull)
                    {
                        _lastLobbyMetaScene = curScene;
                        _lastLobbyMetaFull = IsConnectedSession;
                        SteamTransport.UpdateLobbyMetadata(curScene, IsConnectedSession);
                    }
                }

                CSteamID ownLobby = SteamTransport != null ? SteamTransport.LobbyId : CSteamID.Nil;
                Discovery.Poll(
                    Time.unscaledDeltaTime,
                    IsSessionActive,
                    IsOverlayBlockingGameplay || AutoJoinDiscoveredLobby,
                    ownLobby);

                if (AutoJoinDiscoveredLobby && !IsSessionActive && Time.realtimeSinceStartup >= _autoJoinCooldownUntil)
                {
                    TryAutoJoinDiscoveredLobby();
                }
            }

            if (!IsConnectedSession)
                return;

            // Always keep game running when Alt-Tabbed during multiplayer so network never stalls!
            if (!Application.runInBackground)
            {
                Application.runInBackground = true;
            }

            // Keep CoopManager from ever auto-removing the remote Goat when no 2nd local gamepad is connected
            if (CoopManager.Instance != null)
            {
                CoopManager.Instance.temporaryDisableRemoval = true;
            }

            // On Client, never let UI menus lock out the Client's local controller
            if (Role == NetRole.Client && MonoSingleton<UINavigatorNew>.Instance != null)
            {
                if (MonoSingleton<UINavigatorNew>.Instance.AllowInputOnlyFromPlayer != null &&
                    MonoSingleton<UINavigatorNew>.Instance.AllowInputOnlyFromPlayer.isLamb)
                {
                    MonoSingleton<UINavigatorNew>.Instance.AllowInputOnlyFromPlayer = null;
                }
            }

            // Advance remote edge triggers once per Unity frame
            InputManager.Remote.BeginFrame();

            // Capture local Rewired Player 0 inputs (pause inputs while game is paused locally or overlay open)
            bool blockLocalCapture = IsOverlayBlockingGameplay || (Time.timeScale <= 0.01f && !MMConversation.isPlaying);
            InputManager.CaptureLocalFrame(blockLocalCapture);

            // Keep remote player's keyboard/mouse flag updated for aiming
            UpdatePlayerKeyboardFlags();

            float dt = Time.unscaledDeltaTime;

            // Opus fixes #3 & #6: Record safe fallback spawn & continuously rescue locally owned player if outside dungeon polygon
            RecordSceneSafePos();
            TickLocalOutOfBounds(dt);

            // Watchdog: ensure Goat stays alive & visible (Opus B P1: never disturb cutscenes/transitions/room changes!)
            _goatWatchdogTimer += dt;
            if (_goatWatchdogTimer >= 1.5f)
            {
                _goatWatchdogTimer = 0f;
                if (!InCinematic && !MMTransition.IsPlaying && !RoomChanging &&
                    IsPlayableScene(SceneManager.GetActiveScene().name) && PlayerFarming.playersCount >= 1)
                {
                    EnsureGoatSpawned(playEffects: false);
                }
            }

            // Send local input frame at 30 Hz OR immediately on any button edge for ultra-crisp attacks/dodges
            _inputSendTimer += dt;
            if (_inputSendTimer >= InputSendInterval || InputManager.HasPendingEdge)
            {
                _inputSendTimer = 0f;
                SendLocalInput();
            }

            // Ping every 2s
            _pingTimer += dt;
            if (_pingTimer >= PingInterval)
            {
                _pingTimer = 0f;
                SendPing();
            }

            if (Role == NetRole.Host)
            {
                _worldStateTimer += dt;
                if (_worldStateTimer >= WorldStateInterval)
                {
                    _worldStateTimer = 0f;
                    SendWorldStateTick();
                }

                if (IsPlayableScene(SceneManager.GetActiveScene().name))
                {
                    FullSync?.TickHost(dt);
                }

                _inventorySyncTimer += dt;
                if (_inventorySyncTimer >= InventorySyncInterval)
                {
                    _inventorySyncTimer = 0f;
                    SendInventorySync();
                }
            }
            else if (Role == NetRole.Client)
            {
                TickPendingRoom();
                if (_hasWorldState)
                {
                    SmoothReconcileLocalGoatOnClient(Time.deltaTime);
                }
                FullSync?.TickClientSmooth(Time.deltaTime);
            }
        }

        private void LateUpdate()
        {
            // Opus A P0-1/P0-2/P0-3: Recycle Client ghost pickups & broadcast Host pickups AFTER chest/item configuration!
            FullSync?.FlushSpawns();
        }

        /// <summary>
        /// Opus B #5: Single serialized queue for Client dungeon room changes (handles late loads, Regenerate & Watchdog 2).
        /// </summary>
        private void TickPendingRoom()
        {
            if (!PendingRoomX.HasValue || !PendingRoomY.HasValue)
                return;

            var bg = BiomeGenerator.Instance;
            if (!ClientWorldLoaded || RoomChanging || _isRegenerating || MMTransition.IsPlaying ||
                bg == null || bg.CurrentRoom == null ||
                (PendingDungeonSeed.HasValue && bg.Seed != PendingDungeonSeed.Value))
            {
                return;
            }

            int x = PendingRoomX.Value;
            int y = PendingRoomY.Value;
            PendingRoomX = null;
            PendingRoomY = null;
            if (bg.CurrentX == x && bg.CurrentY == y)
                return;

            if (_suppressedRoomCoroutine != null)
            {
                StopCoroutine(_suppressedRoomCoroutine);
                _suppressedRoomCoroutine = null;
            }

            _roomChangeStarted = Time.realtimeSinceStartup;
            _lastRemoteRoomApply = _roomChangeStarted;
            ExecuteRemoteRoomChange(x, y);
        }

        /// <summary>
        /// P0 ZERO-SLIDING FIX: Called from Harmony Postfix on PlayerController.Update() —
        /// runs AFTER PlayerController.Update() and BEFORE SimpleSpineAnimator.Update().
        /// Drives smooth position catch-up, StateMachine.CURRENT_STATE, normalized facingAngle,
        /// speed, and Spine.AnimationState.TimeScale = 1f so remote players NEVER ice-skate!
        /// </summary>
        public void ApplyRemoteLocomotionPostUpdate(PlayerController pc, PlayerFarming pf)
        {
            if (Time.timeScale <= 0f || MMTransition.IsPlaying)
                return;

            // Opus B #2: Time-limit remote GoToAndStopping to 5s outside cinematics so an interrupted cutscene walk never freezes an avatar!
            if (pf.GoToAndStopping)
            {
                float now = Time.realtimeSinceStartup;
                if (_remoteGoToSince < 0f || InCinematic) _remoteGoToSince = now;
                if (now - _remoteGoToSince < 5.0f) return;
                pf.AbortGoTo();
            }
            _remoteGoToSince = -1f;

            // P0 OUT-OF-BOUNDS FIX: Never override player positions during the first 2.5s after entering a scene/room,
            // or while Lamb is executing BiomeGenerator's entrance GoToAndStop walk (Opus fix #8: limited to first 8s after room entry!)
            if (Time.realtimeSinceStartup - _lastRoomOrSceneEnterTime < 2.5f)
                return;
            if (Time.realtimeSinceStartup - _lastRoomOrSceneEnterTime < 8.0f &&
                PlayerFarming.players != null && PlayerFarming.players.Count > 0 &&
                PlayerFarming.players[0] != null && PlayerFarming.players[0].GoToAndStopping)
                return;

            float dt = Time.deltaTime;
            if (dt <= 0f) return;

            if (Role == NetRole.Host && !pf.isLamb)
            {
                // Host driving Client's Goat
                var rem = InputManager.Remote;
                if (!rem.HasPlayerPos || Time.realtimeSinceStartup - rem.LastReceivedTime > 0.8f)
                    return;

                // Opus fix #5: Do not apply Goat positions from a different scene or dungeon room!
                string myScene = SceneManager.GetActiveScene().name ?? "";
                if (rem.SceneHash != 0 && rem.SceneHash != myScene.GetHashCode())
                    return;
                bool myHasRoom = BiomeGenerator.Instance != null && BiomeGenerator.Instance.CurrentRoom != null;
                if (myHasRoom && rem.HasRoom &&
                    (BiomeGenerator.Instance.CurrentX != rem.RoomX || BiomeGenerator.Instance.CurrentY != rem.RoomY))
                    return;

                StateMachine.State curSm = pf.state != null ? pf.state.CURRENT_STATE : StateMachine.State.Idle;
                StateMachine.State remSm = (StateMachine.State)rem.PlayerState;
                bool inLocomotion = IsLocomotionState(curSm);

                // Opus B #1: Recover Host's Goat if a cutscene left it stuck in InActive / CustomAnimation!
                bool stuckAfterCinematic = !inLocomotion && IsLocomotionState(remSm) && !InCinematic && !pf.IsKnockedOut;
                _goatStateMismatch = stuckAfterCinematic ? (_goatStateMismatch + dt) : 0f;
                if (_goatStateMismatch > 0.6f && pf.state != null)
                {
                    pf.state.LockStateChanges = false;
                    pf.state.CURRENT_STATE = remSm;
                    _goatStateMismatch = 0f;
                    inLocomotion = true;
                }

                if (inLocomotion)
                {
                    Vector3 oldPos = pf.transform.position;
                    Vector3 target = new Vector3(rem.PlayerPos.x, rem.PlayerPos.y, oldPos.z);
                    float dist = Vector3.Distance(oldPos, target);

                    // Opus fixes #1 & #2: Exact polygon check + wall blocks sliding, NEVER blocks rescuing a stuck/out-of-bounds copy!
                    bool targetOk = IsInsideRoom(target, 0.6f) != false;
                    bool selfOut = IsInsideRoom(oldPos, 0.6f) == false;
                    bool crossesWall = dist > 0.25f &&
                        Physics2D.Linecast(oldPos, target, LayerMask.GetMask("Island", "Obstacles")).collider != null;
                    _goatBlockedTimer = crossesWall ? _goatBlockedTimer + dt : 0f;

                    if (targetOk && dist < 35.0f)
                    {
                        if (dist > 6.0f || (selfOut && dist > 0.25f) || _goatBlockedTimer > 0.5f)
                        {
                            pf.transform.position = target;
                            _goatBlockedTimer = 0f;
                        }
                        else if (dist > 0.25f && !crossesWall)
                        {
                            float catchup = Mathf.Lerp(pc.RunSpeed * 0.9f, pc.RunSpeed * 2.2f, Mathf.Clamp01((dist - 0.25f) / 2.5f));
                            pf.transform.position = Vector3.MoveTowards(oldPos, target, dt * catchup);
                        }
                    }

                    Vector3 delta = pf.transform.position - oldPos;
                    bool wantsMove = IsMovingState(remSm) ||
                                     (rem.Horizontal * rem.Horizontal + rem.Vertical * rem.Vertical) > 0.02f ||
                                     (dist > 0.25f && delta.sqrMagnitude > 0.0001f);

                    ApplyCleanLocomotionAnimation(pc, pf, wantsMove, remSm, delta, rem.PlayerFacingAngle);
                }
            }
            else if (Role == NetRole.Client && pf.isLamb && _hasWorldState && _latestLambState.Exists)
            {
                // Opus fix #5: Do not apply Lamb positions from a different scene or dungeon room!
                string myScene = SceneManager.GetActiveScene().name ?? "";
                if (!string.IsNullOrEmpty(_lastHostScene) && _lastHostScene != myScene)
                    return;
                bool myHasRoom = BiomeGenerator.Instance != null && BiomeGenerator.Instance.CurrentRoom != null;
                if (myHasRoom && _lastHostHasBiome &&
                    (BiomeGenerator.Instance.CurrentX != _lastHostRoomX || BiomeGenerator.Instance.CurrentY != _lastHostRoomY))
                    return;

                // Client mirroring Host's Lamb
                Vector3 oldPos = pf.transform.position;
                Vector3 target = new Vector3(_latestLambState.PosX, _latestLambState.PosY, _latestLambState.PosZ);
                float dist = Vector3.Distance(oldPos, target);

                // Opus fix #1: Exact polygon check so Lamb is never pulled into void nor rejected in L-shaped rooms
                if (IsInsideRoom(target, 0.6f) != false)
                {
                    if (dist >= 4.5f)
                    {
                        pf.transform.position = target;
                    }
                    else if (dist >= 0.05f)
                    {
                        float speed = Mathf.Lerp(pc.RunSpeed * 1.1f, pc.RunSpeed * 2.5f, Mathf.Clamp01(dist / 2.5f));
                        pf.transform.position = Vector3.MoveTowards(oldPos, target, dt * speed);
                    }
                }

                // Prevent double-movement from UnitObject physics on mirrored remote Lamb
                if (pf.unitObject != null)
                {
                    pf.unitObject.vx = 0f;
                    pf.unitObject.vy = 0f;
                }

                StateMachine.State hostSm = (StateMachine.State)_latestLambState.State;
                StateMachine.State localSm = pf.state != null ? pf.state.CURRENT_STATE : StateMachine.State.Idle;
                _lambStateMismatch = (localSm == hostSm) ? 0f : (_lambStateMismatch + dt);

                if (IsLocomotionState(hostSm) && IsLocomotionState(localSm))
                {
                    Vector3 delta = pf.transform.position - oldPos;
                    bool wantsMove = IsMovingState(hostSm) || (dist >= 0.05f && delta.sqrMagnitude > 0.0001f);
                    ApplyCleanLocomotionAnimation(pc, pf, wantsMove, hostSm, delta, _latestLambState.FacingAngle);
                }
                else if (pf.state != null)
                {
                    float normAngle = Utils.Repeat(_latestLambState.FacingAngle, 360f);
                    pf.state.facingAngle = normAngle;
                    pf.state.LookAngle = normAngle;

                    // Opus fix #2: Require state mismatch to persist > 0.3s so fresh attacks/dodges are never cancelled by a stale 20 Hz tick,
                    // and include winter states via IsLocomotionState(hostSm)!
                    if (_lambStateMismatch > 0.3f &&
                        (IsLocomotionState(hostSm) ||
                         hostSm == StateMachine.State.Idle_CarryingBody ||
                         hostSm == StateMachine.State.Moving_CarryingBody ||
                         hostSm == StateMachine.State.Meditate))
                    {
                        bool wasLocked = pf.state.LockStateChanges;
                        pf.state.LockStateChanges = false;
                        pf.state.CURRENT_STATE = hostSm;
                        pf.state.LockStateChanges = wasLocked;
                        _lambStateMismatch = 0f;
                    }
                }
            }
        }

        private static void ApplyCleanLocomotionAnimation(
            PlayerController pc,
            PlayerFarming pf,
            bool wantsMove,
            StateMachine.State remoteSm,
            Vector3 moveDelta,
            float remoteFacingAngle)
        {
            if (pf.state == null) return;

            if (wantsMove)
            {
                float rawAngle = moveDelta.sqrMagnitude > 0.0004f
                    ? Utils.GetAngle(Vector3.zero, moveDelta)
                    : remoteFacingAngle;
                float angle = Utils.Repeat(rawAngle, 360f);
                pf.state.facingAngle = angle;
                pf.state.LookAngle = angle;

                StateMachine.State targetMoveState = (remoteSm == StateMachine.State.Moving_Winter || pc.BlizzardAnims)
                    ? StateMachine.State.Moving_Winter
                    : StateMachine.State.Moving;

                if (pf.state.CURRENT_STATE != targetMoveState)
                {
                    pf.state.CURRENT_STATE = targetMoveState;
                }

                pc.speed = pc.RunSpeed;
                if (pf.Spine != null && pf.Spine.AnimationState != null)
                {
                    pf.Spine.AnimationState.TimeScale = 1f;
                }
            }
            else
            {
                float angle = Utils.Repeat(remoteFacingAngle, 360f);
                pf.state.facingAngle = angle;
                pf.state.LookAngle = angle;

                StateMachine.State targetIdleState = (remoteSm == StateMachine.State.Idle_Winter || pc.BlizzardAnims)
                    ? StateMachine.State.Idle_Winter
                    : StateMachine.State.Idle;

                if (pf.state.CURRENT_STATE != targetIdleState)
                {
                    pf.state.CURRENT_STATE = targetIdleState;
                }

                pc.speed = 0f;
                if (pf.Spine != null && pf.Spine.AnimationState != null)
                {
                    pf.Spine.AnimationState.TimeScale = 1f;
                }
            }
        }

        private static bool IsLocomotionState(StateMachine.State s)
        {
            return s == StateMachine.State.Idle ||
                   s == StateMachine.State.Moving ||
                   s == StateMachine.State.Idle_Winter ||
                   s == StateMachine.State.Moving_Winter;
        }

        private static bool IsMovingState(StateMachine.State s)
        {
            return s == StateMachine.State.Moving ||
                   s == StateMachine.State.Moving_Winter ||
                   s == StateMachine.State.Moving_CarryingBody;
        }

        private void TryAutoJoinDiscoveredLobby()
        {
            if (Discovery == null || Discovery.Lobbies.Count == 0)
                return;

            DiscoveredLobby best = null;
            for (int i = 0; i < Discovery.Lobbies.Count; i++)
            {
                DiscoveredLobby candidate = Discovery.Lobbies[i];
                if (candidate == null || candidate.IsFull) continue;
                if (candidate.Transport == SelectedTransport)
                {
                    best = candidate;
                    break;
                }
                if (best == null)
                {
                    best = candidate;
                }
            }

            if (best != null)
            {
                JoinDiscoveredLobby(best);
            }
        }

        private void UpdatePlayerKeyboardFlags()
        {
            if (PlayerFarming.players == null) return;
            for (int i = 0; i < PlayerFarming.players.Count; i++)
            {
                PlayerFarming pf = PlayerFarming.players[i];
                if (pf == null) continue;
                if (VirtualInputManager.IsRemoteControlledPlayer(pf))
                {
                    pf.canUseKeyboard = InputManager.Remote.UsingMouse;
                }
            }
        }

        #endregion

        #region Packet Senders

        private void SendLocalInput()
        {
            InputFramePacket pkt = InputManager.ConsumeLocalPacket();
            byte[] bytes = PacketCodec.Build(PacketType.PlayerInput, w => pkt.Write(w));
            ActiveTransport.Send(bytes, reliable: false);
        }

        private void SendPing()
        {
            _lastPingSentTime = Time.realtimeSinceStartup;
            byte[] bytes = PacketCodec.Build(PacketType.Ping, w => w.Write(_lastPingSentTime));
            ActiveTransport.Send(bytes, reliable: false);
        }

        private IEnumerator SendWorldSnapshotDelayed(float delay)
        {
            yield return new WaitForSecondsRealtime(delay);
            string cur = SceneManager.GetActiveScene().name;
            if (IsConnectedSession && Role == NetRole.Host && IsPlayableScene(cur))
            {
                SendWorldSnapshot(cur);
            }
        }

        public void SendWorldSnapshot(string targetScene)
        {
            if (!IsConnectedSession || Role != NetRole.Host || DataManager.Instance == null)
                return;

            try
            {
                byte[] saveBytes = MessagePackSerializer.Serialize(DataManager.Instance, MPSerialization.options);
                bool hasBiome = BiomeGenerator.Instance != null;
                int seed = hasBiome ? BiomeGenerator.Instance.Seed : 0;
                int roomX = hasBiome ? BiomeGenerator.Instance.CurrentX : 0;
                int roomY = hasBiome ? BiomeGenerator.Instance.CurrentY : 0;

                PlayerSyncData lamb = CapturePlayerState(0);
                PlayerSyncData goat = CapturePlayerState(1);

                byte[] packet = PacketCodec.Build(PacketType.WorldSnapshot, w =>
                {
                    w.Write(targetScene ?? "Base Biome 1");
                    w.Write(hasBiome);
                    w.Write(seed);
                    w.Write(roomX);
                    w.Write(roomY);
                    w.Write(GameManager.CurrentDungeonFloor);
                    w.Write(GameManager.CurrentDungeonLayer);
                    w.Write(GameManager.Layer2);
                    w.Write(GameManager.DungeonUseAllLayers);
                    w.Write((int)PlayerFarming.Location);
                    w.Write((int)PlayerFarming.LastLocation);
                    w.Write(saveBytes.Length);
                    w.Write(saveBytes);
                    lamb.Write(w);
                    goat.Write(w);
                });

                ActiveTransport.Send(packet, reliable: true);
                AddLog($"Snapshot envoyé ({saveBytes.Length / 1024} Ko, scène={targetScene}).");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[MultiplayerManager] Failed to serialize WorldSnapshot: {ex}");
                AddLog($"Erreur sérialisation monde: {ex.Message}");
            }
        }

        public void PrepareHostSceneTransition(string sceneName, MMTransition.TransitionType transitionType, MMTransition.Effect effect)
        {
            _preparedTransitionScene = sceneName ?? "";
            _preparedTransitionType = transitionType;
            if (IsDungeonSceneName(sceneName))
            {
                PendingDungeonSeed = UnityEngine.Random.Range(10000, int.MaxValue - 1);
            }
            else
            {
                PendingDungeonSeed = null;
            }
        }

        public void BroadcastHostReturnedToMenu()
        {
            if (!IsConnectedSession || Role != NetRole.Host) return;
            SendChat("L'hôte retourne au menu principal.");
        }

        public void BroadcastPreparedSceneTransition(string sceneName, MMTransition.Effect effect)
        {
            MMTransition.TransitionType transType = (sceneName == _preparedTransitionScene)
                ? _preparedTransitionType
                : MMTransition.TransitionType.ChangeRoomWaitToResume;
            BroadcastSceneTransition(sceneName, transType, effect);
        }

        public void BroadcastSceneTransition(string sceneName, MMTransition.TransitionType transitionType, MMTransition.Effect effect)
        {
            if (!IsConnectedSession || Role != NetRole.Host)
                return;

            if (string.IsNullOrEmpty(sceneName) || sceneName == MMTransition.NO_SCENE || sceneName.IndexOf("Buffer", StringComparison.OrdinalIgnoreCase) >= 0)
                return;

            if (sceneName == _lastBroadcastScene && Time.realtimeSinceStartup - _lastBroadcastSceneTime < 1.0f)
                return;
            _lastBroadcastScene = sceneName;
            _lastBroadcastSceneTime = Time.realtimeSinceStartup;

            try
            {
                bool isDungeonScene = IsDungeonSceneName(sceneName);
                int agreedSeed = 0;
                if (isDungeonScene)
                {
                    if (!PendingDungeonSeed.HasValue)
                        PendingDungeonSeed = UnityEngine.Random.Range(10000, int.MaxValue - 1);
                    agreedSeed = PendingDungeonSeed.Value;
                }
                else
                {
                    PendingDungeonSeed = null;
                }

                byte[] saveBytes = DataManager.Instance != null
                    ? MessagePackSerializer.Serialize(DataManager.Instance, MPSerialization.options)
                    : Array.Empty<byte>();

                byte[] packet = PacketCodec.Build(PacketType.SceneTransition, w =>
                {
                    w.Write(sceneName);
                    w.Write((int)transitionType);
                    w.Write((int)effect);
                    w.Write(GameManager.CurrentDungeonFloor);
                    w.Write(GameManager.CurrentDungeonLayer);
                    w.Write(GameManager.Layer2);
                    w.Write(GameManager.DungeonUseAllLayers);
                    w.Write((int)PlayerFarming.Location);
                    w.Write((int)PlayerFarming.LastLocation);
                    w.Write(isDungeonScene);
                    w.Write(agreedSeed);
                    w.Write(saveBytes.Length);
                    if (saveBytes.Length > 0) w.Write(saveBytes);
                });

                ActiveTransport.Send(packet, reliable: true);
                AddLog($"Transition scène -> {sceneName}" + (isDungeonScene ? $" (seed={agreedSeed})" : ""));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[MultiplayerManager] BroadcastSceneTransition error: {ex}");
            }
        }

        public void BroadcastLocationActivate(FollowerLocation location)
        {
            if (!IsConnectedSession || Role != NetRole.Host)
                return;

            byte[] packet = PacketCodec.Build(PacketType.LocationActivate, w => w.Write((int)location));
            ActiveTransport.Send(packet, reliable: true);
        }

        public void BroadcastDungeonRegenerate(int newSeed)
        {
            if (!IsConnectedSession || Role != NetRole.Host)
                return;

            byte[] packet = PacketCodec.Build(PacketType.DungeonRegenerate, w =>
            {
                w.Write(newSeed);
                w.Write(GameManager.CurrentDungeonFloor);
                w.Write(GameManager.CurrentDungeonLayer);
            });
            ActiveTransport.Send(packet, reliable: true);
            AddLog($"Nouvel étage de donjon (seed={newSeed})");
        }

        public void BroadcastTransitionResume()
        {
            if (!IsConnectedSession || Role != NetRole.Host)
                return;

            byte[] packet = PacketCodec.Build(PacketType.TransitionResume, w => w.Write(SceneManager.GetActiveScene().name));
            ActiveTransport.Send(packet, reliable: true);
        }

        private static bool IsDungeonSceneName(string sceneName)
        {
            if (string.IsNullOrEmpty(sceneName)) return false;
            if (sceneName.Equals("Dungeon Ratau Home", StringComparison.OrdinalIgnoreCase))
                return false;
            return sceneName.IndexOf("Dungeon", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static MMTransition.TransitionType GetSafeTransitionTypeForScene(string sceneName, MMTransition.TransitionType requested)
        {
            if (string.IsNullOrEmpty(sceneName)) return MMTransition.TransitionType.ChangeSceneAutoResume;
            if (sceneName.Equals("Base Biome 1", StringComparison.OrdinalIgnoreCase) || IsDungeonSceneName(sceneName))
            {
                return requested == MMTransition.TransitionType.ChangeSceneAutoResume
                    ? MMTransition.TransitionType.ChangeSceneAutoResume
                    : MMTransition.TransitionType.ChangeRoomWaitToResume;
            }
            return MMTransition.TransitionType.ChangeSceneAutoResume;
        }

        /// <summary>
        /// P0 FIX: Safely resets MMTransition without NRE or leaving cFadeOut non-null permanently!
        /// </summary>
        private static void SafeResetTransition()
        {
            try
            {
                var inst = MMTransition.Instance;
                if (inst != null)
                {
                    inst.StopAllCoroutines();
                    var tr = HarmonyLib.Traverse.Create(inst);
                    tr.Field("cFadeOut").SetValue(null);
                    tr.Field("currentTransition").SetValue(null);
                    if (inst.Images != null)
                    {
                        foreach (var img in inst.Images)
                        {
                            if (img != null && img.Image != null) img.Alpha = 0f;
                        }
                    }
                    if (inst.loadingIcon != null) inst.loadingIcon.gameObject.SetActive(false);
                    if (inst.LoadingText != null) inst.LoadingText.text = "";
                    if (inst.pentagramImage != null) inst.pentagramImage.enabled = false;
                    inst.gameObject.SetActive(false);
                }
                MMTransition.IsPlaying = false;
                MMTransition.CanResume = true;
                Time.timeScale = 1f;
                try { SimulationManager.UnPause(); } catch { }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[MultiplayerManager] SafeResetTransition warning: {ex.Message}");
            }
        }

        private static void CloseAllOpenClientMenus()
        {
            try
            {
                if (Lamb.UI.UIMenuBase.ActiveMenus != null)
                {
                    var copy = new List<Lamb.UI.UIMenuBase>(Lamb.UI.UIMenuBase.ActiveMenus);
                    foreach (var menu in copy)
                    {
                        if (menu != null)
                        {
                            try { menu.Hide(immediate: true); } catch { }
                        }
                    }
                }
                if (MonoSingleton<UINavigatorNew>.Instance != null)
                {
                    MonoSingleton<UINavigatorNew>.Instance.Clear();
                    MonoSingleton<UINavigatorNew>.Instance.LockInput = false;
                    MonoSingleton<UINavigatorNew>.Instance.LockNavigation = false;
                    MonoSingleton<UINavigatorNew>.Instance.AllowInputOnlyFromPlayer = null;
                }
            }
            catch { }
        }

        private void StartRemoteSceneLoadWhenSafe(string sceneName, MMTransition.TransitionType safeType, MMTransition.Effect effect, Action callback)
        {
            if (_queuedRemoteLoadCoroutine != null)
            {
                StopCoroutine(_queuedRemoteLoadCoroutine);
            }
            _queuedRemoteLoadCoroutine = StartCoroutine(RemoteSceneLoadRoutine(sceneName, safeType, effect, callback));
        }

        private IEnumerator RemoteSceneLoadRoutine(string sceneName, MMTransition.TransitionType safeType, MMTransition.Effect effect, Action callback)
        {
            // If Unity is mid-BufferScene Addressables load, wait up to 4s for it to finish instead of aborting Addressables!
            float wait = 4.0f;
            while (SceneManager.GetActiveScene().name.IndexOf("Buffer", StringComparison.OrdinalIgnoreCase) >= 0 && wait > 0f)
            {
                wait -= Time.unscaledDeltaTime;
                yield return null;
            }

            CloseAllOpenClientMenus();
            if (MMTransition.IsPlaying)
            {
                SafeResetTransition();
                yield return null;
            }

            IsApplyingRemoteTransition = true;
            try
            {
                MMTransition.Play(safeType, effect, sceneName, 1.2f, "", callback);
            }
            finally
            {
                IsApplyingRemoteTransition = false;
                _queuedRemoteLoadCoroutine = null;
            }
        }

        public void StartCurrentSceneTransitionWatchdog()
        {
            StartTransitionSafetyWatchdog(SceneManager.GetActiveScene().name);
        }

        private void StartTransitionSafetyWatchdog(string expectedScene)
        {
            if (_transitionSafetyCoroutine != null)
            {
                StopCoroutine(_transitionSafetyCoroutine);
            }
            int watchdogId = ++_transitionWatchdogId;
            _transitionSafetyCoroutine = StartCoroutine(EnsureTransitionResumesRoutine(expectedScene, watchdogId));
        }

        private IEnumerator EnsureTransitionResumesRoutine(string expectedScene, int watchdogId)
        {
            // Give dungeon generation & location init enough time (5.5s) before nudging ResumePlay
            yield return new WaitForSecondsRealtime(5.5f);
            if (watchdogId != _transitionWatchdogId) yield break;
            if (MMTransition.IsPlaying && SceneManager.GetActiveScene().name == expectedScene)
            {
                Plugin.Log.LogInfo($"[MultiplayerManager] Auto-resuming loading screen for {expectedScene}");
                try { MMTransition.CanResume = true; MMTransition.ResumePlay(); } catch { }
                yield return new WaitForSecondsRealtime(2.5f);
                if (watchdogId != _transitionWatchdogId) yield break;
                if (MMTransition.IsPlaying && SceneManager.GetActiveScene().name == expectedScene)
                {
                    Plugin.Log.LogWarning($"[MultiplayerManager] SafeResetTransition for stuck loading screen on {expectedScene}");
                    SafeResetTransition();
                }
            }
            _transitionSafetyCoroutine = null;
        }

        public void BroadcastRoomChange(int x, int y, int seed)
        {
            if (!IsConnectedSession || Role != NetRole.Host)
                return;

            byte[] packet = PacketCodec.Build(PacketType.RoomChange, w =>
            {
                w.Write(x);
                w.Write(y);
                w.Write(seed);
            });
            ActiveTransport.Send(packet, reliable: true);
        }

        public void SendCoopLifecycle(CoopLifecycleEvent evt, int playerIndex, float value)
        {
            if (!IsConnectedSession || Role != NetRole.Host)
                return;

            byte[] packet = PacketCodec.Build(PacketType.CoopLifecycle, w =>
            {
                w.Write((byte)evt);
                w.Write(playerIndex);
                w.Write(value);
            });
            ActiveTransport.Send(packet, reliable: true);
        }

        private void SendWorldStateTick()
        {
            string sceneName = SceneManager.GetActiveScene().name;
            if (!IsPlayableScene(sceneName))
                return;

            PlayerSyncData lamb = CapturePlayerState(0);
            PlayerSyncData goat = CapturePlayerState(1);

            float gameTime = DataManager.Instance != null ? DataManager.Instance.CurrentGameTime : 0f;
            int dayIndex = DataManager.Instance != null ? DataManager.Instance.CurrentDayIndex : 0;
            bool doorsOpen = RoomLockController.DoorsOpen;
            bool hasBiome = BiomeGenerator.Instance != null && BiomeGenerator.Instance.CurrentRoom != null;
            int roomX = hasBiome ? BiomeGenerator.Instance.CurrentX : 0;
            int roomY = hasBiome ? BiomeGenerator.Instance.CurrentY : 0;
            // Opus B #3: Include LetterBox-only cinematics (boss intros, rituals, tutorials) so Client recovers cleanly!
            bool inConv = InCinematic;

            byte[] packet = PacketCodec.Build(PacketType.WorldStateTick, w =>
            {
                // Opus B #8: Sequence number so stale/out-of-order unreliable ticks are rejected!
                w.Write(++_tickSeq);
                lamb.Write(w);
                goat.Write(w);
                w.Write(gameTime);
                w.Write(dayIndex);
                w.Write(Time.timeScale);
                w.Write(doorsOpen);
                w.Write(sceneName);
                w.Write(hasBiome);
                w.Write(roomX);
                w.Write(roomY);
                w.Write(inConv);
            });

            ActiveTransport.Send(packet, reliable: false);
        }

        private void SendInventorySync()
        {
            if (DataManager.Instance?.items == null || !IsPlayableScene(SceneManager.GetActiveScene().name))
                return;

            try
            {
                byte[] itemsBytes = MessagePackSerializer.Serialize(DataManager.Instance.items, MPSerialization.options);
                byte[] packet = PacketCodec.Build(PacketType.InventorySync, w =>
                {
                    w.Write(itemsBytes.Length);
                    w.Write(itemsBytes);
                });
                ActiveTransport.Send(packet, reliable: true);
            }
            catch { }
        }

        #endregion

        #region Packet Receivers

        private void HandlePacketReceived(byte[] data)
        {
            if (data == null || data.Length < 1)
                return;

            PacketType type = (PacketType)data[0];
            try
            {
                using var ms = new MemoryStream(data);
                using var r = new BinaryReader(ms, Encoding.UTF8);
                type = (PacketType)r.ReadByte();
                DispatchPacketBody(type, r);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[MultiplayerManager] HandlePacketReceived({type}) exception: {ex}");
            }
        }

        private void DispatchPacketBody(PacketType type, BinaryReader r)
        {
            switch (type)
            {
                case PacketType.Hello:
                {
                    string version = r.ReadString();
                    string name = r.ReadString();
                    RemoteName = name;
                    AddLog($"Handshake reçu de {name} (v{version}).");
                    if (version != Plugin.PluginVersion)
                    {
                        AddLog($"ATTENTION : version différente ({name}=v{version}, moi=v{Plugin.PluginVersion}) ! Mettez à jour les 2 PC.");
                    }
                    if (Role == NetRole.Host)
                    {
                        byte[] welcome = PacketCodec.Build(PacketType.Welcome, w =>
                        {
                            w.Write(Plugin.PluginVersion);
                            w.Write(GetLocalPlayerName());
                        });
                        ActiveTransport.Send(welcome, reliable: true);
                    }
                    break;
                }
                case PacketType.Welcome:
                {
                    string version = r.ReadString();
                    string name = r.ReadString();
                    RemoteName = name;
                    AddLog($"Connecté à l'hôte {name} (v{version}). En attente du monde...");
                    if (version != Plugin.PluginVersion)
                    {
                        AddLog($"ATTENTION : version différente (Hôte=v{version}, moi=v{Plugin.PluginVersion}) ! Mettez à jour les 2 PC.");
                    }
                    break;
                }
                case PacketType.Ping:
                {
                    float ts = r.ReadSingle();
                    byte[] pong = PacketCodec.Build(PacketType.Pong, w => w.Write(ts));
                    ActiveTransport.Send(pong, reliable: false);
                    break;
                }
                case PacketType.Pong:
                {
                    float ts = r.ReadSingle();
                    PingMs = Mathf.Clamp(Mathf.RoundToInt((Time.realtimeSinceStartup - ts) * 1000f), 0, 9999);
                    break;
                }
                case PacketType.PlayerInput:
                {
                    InputFramePacket input = InputFramePacket.Read(r);
                    InputManager.Remote.ApplyPacket(in input);
                    break;
                }
                case PacketType.WorldSnapshot:
                {
                    if (Role == NetRole.Client)
                        HandleWorldSnapshot(r);
                    break;
                }
                case PacketType.ClientReady:
                {
                    string sceneName = r.ReadString();
                    AddLog($"{RemoteName} est prêt dans {sceneName} !");
                    break;
                }
                case PacketType.RequestResync:
                {
                    if (Role == NetRole.Host)
                    {
                        string curScene = SceneManager.GetActiveScene().name;
                        if (IsPlayableScene(curScene))
                        {
                            AddLog($"Resynchronisation demandée par {RemoteName}...");
                            SendWorldSnapshot(curScene);
                        }
                    }
                    break;
                }
                case PacketType.WorldStateTick:
                {
                    if (Role == NetRole.Client)
                        HandleWorldStateTick(r);
                    break;
                }
                case PacketType.EnemiesStateTick:
                {
                    if (Role == NetRole.Client && SyncEnemies)
                        FullSync?.HandleEnemiesFullTick(r);
                    break;
                }
                case PacketType.ProjectilesStateTick:
                {
                    if (Role == NetRole.Client && SyncProjectiles)
                        FullSync?.HandleProjectilesTick(r);
                    break;
                }
                case PacketType.FollowersStateTick:
                {
                    if (Role == NetRole.Client && SyncFollowers)
                        FullSync?.HandleFollowersTick(r);
                    break;
                }
                case PacketType.CombatAction:
                {
                    if (Role == NetRole.Client && SyncCombatAndDamage)
                        FullSync?.HandleCombatAction(r);
                    break;
                }
                case PacketType.DamageEvent:
                {
                    if (Role == NetRole.Client && SyncCombatAndDamage)
                        FullSync?.HandleDamageEvent(r);
                    break;
                }
                case PacketType.PickupSpawn:
                {
                    if (Role == NetRole.Client && SyncPickups)
                        FullSync?.HandlePickupSpawn(r);
                    break;
                }
                case PacketType.PickupCollect:
                {
                    if (Role == NetRole.Client && SyncPickups)
                        FullSync?.HandlePickupCollect(r);
                    break;
                }
                case PacketType.StructureEvent:
                {
                    // Bidirectional: both Host and Client can build, chop trees, mine rocks, and move structures!
                    FullSync?.HandleStructureEvent(r);
                    break;
                }
                case PacketType.InteractionEvent:
                {
                    if (SyncInteractions)
                        FullSync?.HandleInteraction(r);
                    break;
                }
                case PacketType.ConversationEvent:
                {
                    if (Role == NetRole.Client)
                        FullSync?.HandleConversationEvent(r);
                    break;
                }
                case PacketType.CrusadeMapNode:
                {
                    if (Role == NetRole.Client)
                        FullSync?.HandleCrusadeMapNode(r);
                    break;
                }
                case PacketType.LocationActivate:
                {
                    if (Role == NetRole.Client)
                    {
                        FollowerLocation loc = (FollowerLocation)r.ReadInt32();
                        HandleRemoteLocationActivate(loc);
                    }
                    break;
                }
                case PacketType.DungeonRegenerate:
                {
                    if (Role == NetRole.Client)
                    {
                        int seed = r.ReadInt32();
                        GameManager.CurrentDungeonFloor = r.ReadInt32();
                        GameManager.CurrentDungeonLayer = r.ReadInt32();
                        PendingDungeonSeed = seed;
                        PendingRoomX = null;
                        PendingRoomY = null;
                        _isRegenerating = true;
                        _pendingTransitionResume = false;
                        if (BiomeGenerator.Instance != null)
                        {
                            IsApplyingRemoteRegenerate = true;
                            try
                            {
                                BiomeGenerator.Instance.Seed = seed;
                                BiomeGenerator.Instance.Regenerate(null);
                            }
                            finally
                            {
                                IsApplyingRemoteRegenerate = false;
                            }
                        }
                    }
                    break;
                }
                case PacketType.TransitionResume:
                {
                    if (Role == NetRole.Client)
                    {
                        string hostScene = r.ReadString();
                        bool dungeonReady = !_isRegenerating && (BiomeGenerator.Instance == null || BiomeGenerator.Instance.CurrentRoom != null);
                        if (MMTransition.IsPlaying && SceneManager.GetActiveScene().name == hostScene)
                        {
                            if (dungeonReady)
                            {
                                try { MMTransition.CanResume = true; MMTransition.ResumePlay(); } catch { }
                            }
                            else
                            {
                                _pendingTransitionResume = true;
                            }
                        }
                    }
                    break;
                }
                case PacketType.TrinketSync:
                {
                    FullSync?.HandleTrinketSync(r);
                    break;
                }
                case PacketType.UpgradeUnlock:
                {
                    FullSync?.HandleUpgradeUnlock(r);
                    break;
                }
                case PacketType.StructureInventory:
                {
                    if (Role == NetRole.Client)
                        FullSync?.HandleStructureInventory(r);
                    break;
                }
                case PacketType.PodiumSync:
                {
                    if (Role == NetRole.Client)
                        FullSync?.HandlePodiumSync(r);
                    break;
                }
                case PacketType.ChestSync:
                {
                    if (Role == NetRole.Client)
                        FullSync?.HandleChestState(r);
                    break;
                }
                case PacketType.SceneTransition:
                {
                    if (Role == NetRole.Client)
                        HandleSceneTransition(r);
                    break;
                }
                case PacketType.RoomChange:
                {
                    if (Role == NetRole.Client)
                    {
                        int x = r.ReadInt32();
                        int y = r.ReadInt32();
                        int seed = r.ReadInt32();
                        // Opus B #5: Route ALL remote room changes through the single TickPendingRoom() queue!
                        PendingDungeonSeed = seed;
                        PendingRoomX = x;
                        PendingRoomY = y;
                    }
                    break;
                }
                case PacketType.CoopLifecycle:
                {
                    if (Role == NetRole.Client)
                        HandleCoopLifecycle(r);
                    break;
                }
                case PacketType.InventorySync:
                {
                    if (Role == NetRole.Client)
                        HandleInventorySync(r);
                    break;
                }
                case PacketType.ChatMessage:
                {
                    string sender = r.ReadString();
                    string msg = r.ReadString();
                    AddLog($"{sender}: {msg}");
                    break;
                }
            }
        }

        private void HandleRemoteLocationActivate(FollowerLocation targetLoc)
        {
            if (targetLoc == FollowerLocation.None || PlayerFarming.Location == targetLoc)
                return;

            IsApplyingRemoteLocation = true;
            try
            {
                if (LocationManager.LocationManagers != null &&
                    LocationManager.LocationManagers.TryGetValue(targetLoc, out LocationManager targetMgr) &&
                    targetMgr != null)
                {
                    FollowerLocation prev = PlayerFarming.Location;
                    if (prev != FollowerLocation.None && prev != targetLoc)
                    {
                        try { LocationManager.DeactivateLocation(prev); } catch { }
                    }
                    targetMgr.gameObject.SetActive(true);
                    LocationManager.ActivateLocation(targetLoc);
                    PlayerFarming.Location = targetLoc;
                    _sceneSafePos = null;
                    _lastRoomOrSceneEnterTime = Time.realtimeSinceStartup;
                    // Opus B P1: Defer snapping Goat until a fresh post-location Host tick arrives (so we use Lamb's NEW indoor pos!)
                    _pendingIndoorGoatSnap = true;
                    AddLog($"Sous-territoire synchronisé -> {targetLoc}");
                }
                else
                {
                    // Opus fix #6: Manager not registered yet — defer until scene init finishes
                    PendingLocation = targetLoc;
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[MultiplayerManager] HandleRemoteLocationActivate({targetLoc}) error: {ex.Message}");
            }
            finally
            {
                IsApplyingRemoteLocation = false;
            }
        }

        private void HandleWorldSnapshot(BinaryReader r)
        {
            try
            {
                string sceneName = r.ReadString();
                bool hasBiome = r.ReadBoolean();
                int seed = r.ReadInt32();
                int roomX = r.ReadInt32();
                int roomY = r.ReadInt32();
                int floor = r.ReadInt32();
                int layer = r.ReadInt32();
                bool layer2 = r.ReadBoolean();
                bool useAllLayers = r.ReadBoolean();
                FollowerLocation curLoc = (FollowerLocation)r.ReadInt32();
                FollowerLocation lastLoc = (FollowerLocation)r.ReadInt32();
                int saveLen = r.ReadInt32();
                byte[] saveBytes = r.ReadBytes(saveLen);
                _latestLambState = PlayerSyncData.Read(r);
                _latestGoatState = PlayerSyncData.Read(r);
                _hasWorldState = true;

                DataManager deserialized = MessagePackSerializer.Deserialize<DataManager>(saveBytes, MPSerialization.options);
                if (deserialized == null)
                {
                    AddLog("Erreur: snapshot vide.");
                    return;
                }

                PendingDungeonSeed = hasBiome ? seed : (int?)null;
                PendingRoomX = hasBiome ? roomX : (int?)null;
                PendingRoomY = hasBiome ? roomY : (int?)null;
                PendingLocation = curLoc != FollowerLocation.None ? curLoc : (FollowerLocation?)null;
                GameManager.CurrentDungeonFloor = floor;
                GameManager.CurrentDungeonLayer = layer;
                GameManager.DungeonUseAllLayers = useAllLayers;
                PlayerFarming.LastLocation = lastLoc;
                CoopManager.CoopActive = true;
                ClientWorldLoaded = false;

                AddLog($"Snapshot reçu ({saveLen / 1024} Ko). Chargement de {sceneName}...");

                MMTransition.TransitionType safeType = GetSafeTransitionTypeForScene(sceneName, MMTransition.TransitionType.ChangeRoomWaitToResume);
                StartRemoteSceneLoadWhenSafe(sceneName, safeType, MMTransition.Effect.BlackFade, delegate
                {
                    DataManager.Instance = deserialized;
                    SaveAndLoad.Loaded = true;
                    _clientHasCompletedInitialLoad = true;
                    SaveAndLoad.OnLoadComplete?.Invoke();
                    DifficultyManager.ForceDifficulty(DataManager.Instance.MetaData.Difficulty);
                    if (MonoSingleton<UINavigatorNew>.Instance != null)
                    {
                        MonoSingleton<UINavigatorNew>.Instance.LockInput = false;
                        MonoSingleton<UINavigatorNew>.Instance.LockNavigation = false;
                    }
                });
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[MultiplayerManager] HandleWorldSnapshot error: {ex}");
                AddLog($"Erreur chargement snapshot: {ex.Message}");
            }
        }

        private void HandleSceneTransition(BinaryReader r)
        {
            string sceneName = r.ReadString();
            MMTransition.TransitionType transType = (MMTransition.TransitionType)r.ReadInt32();
            MMTransition.Effect effect = (MMTransition.Effect)r.ReadInt32();
            int floor = r.ReadInt32();
            int layer = r.ReadInt32();
            bool layer2 = r.ReadBoolean();
            bool useAllLayers = r.ReadBoolean();
            FollowerLocation curLoc = (FollowerLocation)r.ReadInt32();
            FollowerLocation lastLoc = (FollowerLocation)r.ReadInt32();
            bool hasSeed = r.ReadBoolean();
            int seed = r.ReadInt32();
            int saveLen = r.ReadInt32();
            byte[] saveBytes = saveLen > 0 ? r.ReadBytes(saveLen) : null;

            GameManager.CurrentDungeonFloor = floor;
            GameManager.CurrentDungeonLayer = layer;
            GameManager.DungeonUseAllLayers = useAllLayers;
            PlayerFarming.LastLocation = lastLoc;
            PendingDungeonSeed = hasSeed ? seed : (int?)null;
            PendingRoomX = null;
            PendingRoomY = null;
            PendingLocation = null;
            ClientWorldLoaded = false;
            _isRegenerating = false;
            _pendingTransitionResume = false;
            CoopManager.CoopActive = true;

            DataManager updatedSave = null;
            if (saveBytes != null && saveBytes.Length > 0)
            {
                try
                {
                    updatedSave = MessagePackSerializer.Deserialize<DataManager>(saveBytes, MPSerialization.options);
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"[MultiplayerManager] SceneTransition save decode warning: {ex.Message}");
                }
            }

            AddLog($"Suivi de l'hôte vers {sceneName}...");
            MMTransition.TransitionType safeType = GetSafeTransitionTypeForScene(sceneName, transType);
            StartRemoteSceneLoadWhenSafe(sceneName, safeType, effect, delegate
            {
                if (updatedSave != null)
                {
                    // Opus fix #7: Initialize save callbacks & difficulty when first world arrives via SceneTransition
                    bool firstLoad = !_clientHasCompletedInitialLoad;
                    DataManager.Instance = updatedSave;
                    SaveAndLoad.Loaded = true;
                    _clientHasCompletedInitialLoad = true;
                    if (firstLoad) SaveAndLoad.OnLoadComplete?.Invoke();
                    DifficultyManager.ForceDifficulty(DataManager.Instance.MetaData.Difficulty);
                }
            });
        }

        private void HandleWorldStateTick(BinaryReader r)
        {
            // Opus B #8: Reject out-of-order/stale unreliable ticks!
            uint seq = r.ReadUInt32();
            if (seq <= _lastTickSeq)
                return;
            _lastTickSeq = seq;

            _latestLambState = PlayerSyncData.Read(r);
            _latestGoatState = PlayerSyncData.Read(r);
            float gameTime = r.ReadSingle();
            int dayIndex = r.ReadInt32();
            float timeScale = r.ReadSingle();
            bool hostDoorsOpen = r.ReadBoolean();
            string hostScene = r.ReadString();
            bool hostHasBiome = r.ReadBoolean();
            int hostRoomX = r.ReadInt32();
            int hostRoomY = r.ReadInt32();
            bool hostInCine = r.ReadBoolean();
            _lastHostScene = hostScene;
            _lastHostHasBiome = hostHasBiome;
            _lastHostRoomX = hostRoomX;
            _lastHostRoomY = hostRoomY;
            _hasWorldState = true;

            if (DataManager.Instance != null)
            {
                if (Mathf.Abs(DataManager.Instance.CurrentGameTime - gameTime) > 1.0f)
                {
                    DataManager.Instance.CurrentGameTime = gameTime;
                }
                DataManager.Instance.CurrentDayIndex = dayIndex;
            }

            // Opus B P1: If we just activated an indoor sub-location (Temple, Ratau Inside), snap Goat next to Lamb's fresh indoor position!
            if (_pendingIndoorGoatSnap && _latestLambState.Exists && Time.realtimeSinceStartup - _lastRoomOrSceneEnterTime > 0.25f)
            {
                _pendingIndoorGoatSnap = false;
                if (PlayerFarming.players != null && PlayerFarming.players.Count >= 2 && PlayerFarming.players[1] != null)
                {
                    Vector3 lambPos = new Vector3(_latestLambState.PosX, _latestLambState.PosY, _latestLambState.PosZ);
                    if (Vector3.Distance(lambPos, PlayerFarming.players[1].transform.position) > 6.0f)
                    {
                        TryFindSpot(lambPos, 2.5f, true, out Vector3 insidePos);
                        PlacePlayer(PlayerFarming.players[1], insidePos, snapCamera: IndependentCamera);
                    }
                }
            }

            // Opus B #8: Real wall-clock Watchdog 1 (Scene mismatch auto-recovery; skip while Host is in a cinematic!)
            string myScene = SceneManager.GetActiveScene().name;
            bool sceneMismatch = !MMTransition.IsPlaying && !hostInCine && !string.IsNullOrEmpty(hostScene) &&
                                 myScene != hostScene && IsPlayableScene(hostScene);
            if (Persisted(ref _sceneMismatchSince, sceneMismatch, 4.5f))
            {
                AddLog($"Désync de scène détectée (moi={myScene}, hôte={hostScene}) -> Resync auto !");
                RequestResyncFromHost();
            }

            // Opus B #5 & #8: Real wall-clock Watchdog 2 (Dungeon room mismatch -> enqueue into single TickPendingRoom queue!)
            var bg = BiomeGenerator.Instance;
            bool roomMismatch = hostHasBiome && hostScene == myScene && !MMTransition.IsPlaying && !RoomChanging && !_isRegenerating &&
                                bg != null && bg.CurrentRoom != null &&
                                (bg.CurrentX != hostRoomX || bg.CurrentY != hostRoomY);
            if (Persisted(ref _roomMismatchSince, roomMismatch, 2.0f))
            {
                PendingDungeonSeed = bg.Seed;
                PendingRoomX = hostRoomX;
                PendingRoomY = hostRoomY;
            }

            // Opus B #3: Cinematic & cutscene end recovery (recovers LetterBox, MMConversation, Camera & stuck player states!)
            TickCinematicRecovery(hostInCine);

            // Opus B #6: Room door lock/open sync — ONLY when in the EXACT same room & persisted 1s!
            bool sameRoom = hostScene == myScene && hostHasBiome && bg != null && bg.CurrentRoom != null &&
                            bg.CurrentX == hostRoomX && bg.CurrentY == hostRoomY &&
                            !RoomChanging && !_isRegenerating && !MMTransition.IsPlaying && !InCinematic &&
                            Time.realtimeSinceStartup - _lastRoomOrSceneEnterTime > 2.5f &&
                            LocationManager.LocationIsDungeon(PlayerFarming.Location);
            if (Persisted(ref _doorMismatchSince, sameRoom && hostDoorsOpen != RoomLockController.DoorsOpen, 1.0f))
            {
                try
                {
                    if (hostDoorsOpen) RoomLockController.RoomCompleted();
                    else RoomLockController.CloseAll(checkUnitsPlacement: false);
                }
                catch { }
            }

            // Sync authoritative vitals, equipment, and knockout state immediately
            ApplyAuthoritativeVitals(0, _latestLambState);
            ApplyAuthoritativeVitals(1, _latestGoatState);
        }

        /// <summary>
        /// Opus B #3 & P1: Recovers cleanly after shared cinematics (LetterBox, MMConversation, boss intros, rituals).
        /// Never kills Client-only personal dialogue; restores camera targets & stuck InActive/CustomAnimation states!
        /// </summary>
        private void TickCinematicRecovery(bool hostInCine)
        {
            float now = Time.realtimeSinceStartup;
            if (hostInCine)
            {
                if (InCinematic) _sharedCine = true;
                _cineEndedAt = -1f;
                return;
            }

            if (!_sharedCine) return;
            if (_cineEndedAt < 0f) _cineEndedAt = now;
            if (now - _cineEndedAt < (InCinematic ? 6.0f : 1.0f)) return;

            _sharedCine = false;
            _cineEndedAt = -1f;

            if (InCinematic)
            {
                if (MMConversation.isPlaying && MMConversation.mmConversation != null)
                {
                    try { MMConversation.mmConversation.Close(resetAnimation: true); } catch { }
                }
                if (LetterBox.IsPlaying)
                {
                    try { LetterBox.Hide(); } catch { }
                }
                try { GameManager.GetInstance()?.OnConversationEnd(); } catch { }
            }

            // Restore camera cleanly onto local player (clear any leftover cutscene targets!)
            if (IndependentCamera && CameraFollowTarget.Instance != null && PlayerFarming.players != null)
            {
                int localIdx = Role == NetRole.Client ? 1 : 0;
                if (localIdx < PlayerFarming.players.Count && PlayerFarming.players[localIdx] != null)
                {
                    var me = PlayerFarming.players[localIdx];
                    try
                    {
                        CameraFollowTarget.Instance.ClearAllTargets();
                        if (me.CameraBone != null) CameraFollowTarget.Instance.AddTarget(me.CameraBone, 1f);
                        CameraFollowTarget.Instance.SnapTo(me.transform.position);
                    }
                    catch { }
                }
            }

            if (PlayerFarming.players != null)
            {
                for (int i = 0; i < PlayerFarming.players.Count; i++)
                {
                    var p = PlayerFarming.players[i];
                    if (p == null || p.state == null || p.IsKnockedOut) continue;
                    var s = p.state.CURRENT_STATE;
                    if (s != StateMachine.State.InActive && s != StateMachine.State.CustomAnimation) continue;
                    p.AbortGoTo();
                    p.state.LockStateChanges = false;
                    p.state.CURRENT_STATE = StateMachine.State.Idle;
                }
            }
        }

        private void HandleCoopLifecycle(BinaryReader r)
        {
            CoopLifecycleEvent evt = (CoopLifecycleEvent)r.ReadByte();
            int playerIdx = r.ReadInt32();
            float value = r.ReadSingle();

            IsApplyingRemoteCoopLifecycle = true;
            try
            {
                switch (evt)
                {
                    case CoopLifecycleEvent.SpawnGoat:
                        EnsureGoatSpawned(playEffects: true);
                        break;
                    case CoopLifecycleEvent.KnockOut:
                        if (playerIdx >= 0 && playerIdx < PlayerFarming.playersCount)
                        {
                            PlayerFarming pf = PlayerFarming.players[playerIdx];
                            if (pf != null && !pf.IsKnockedOut)
                                CoopManager.KnockOutPlayer(pf);
                        }
                        break;
                    case CoopLifecycleEvent.WakeUp:
                        if (playerIdx >= 0 && playerIdx < PlayerFarming.playersCount)
                        {
                            PlayerFarming pf = PlayerFarming.players[playerIdx];
                            if (pf != null && pf.IsKnockedOut)
                                CoopManager.WakeKnockedOutPlayer(pf, value > 0f ? value : 2f);
                        }
                        break;
                }
            }
            finally
            {
                IsApplyingRemoteCoopLifecycle = false;
            }
        }

        private void HandleInventorySync(BinaryReader r)
        {
            int len = r.ReadInt32();
            byte[] bytes = r.ReadBytes(len);
            if (DataManager.Instance == null || bytes.Length == 0)
                return;

            try
            {
                var items = MessagePackSerializer.Deserialize<List<InventoryItem>>(bytes, MPSerialization.options);
                if (items != null)
                {
                    DataManager.Instance.items = items;
                }
            }
            catch { }
        }

        #endregion

        #region Player State Capture & Reconciliation

        private PlayerSyncData CapturePlayerState(int index)
        {
            if (PlayerFarming.players == null || index >= PlayerFarming.players.Count)
                return new PlayerSyncData { Exists = false };

            PlayerFarming pf = PlayerFarming.players[index];
            if (pf == null || !pf.gameObject.activeInHierarchy)
                return new PlayerSyncData { Exists = false };

            Vector3 pos = pf.transform.position;
            HealthPlayer hp = pf.health;
            StateMachine sm = pf.state;
            string animName = "";
            bool animLoop = true;
            float scaleX = 1f;

            if (pf.Spine != null && pf.Spine.AnimationState != null)
            {
                var track = pf.Spine.AnimationState.GetCurrent(0);
                if (track != null && track.Animation != null)
                {
                    animName = track.Animation.Name;
                    animLoop = track.Loop;
                }
                if (pf.Spine.skeleton != null)
                {
                    scaleX = pf.Spine.skeleton.ScaleX;
                }
            }

            float fervor = 0f;
            float maxFervor = 0f;
            try
            {
                if (pf.hudHearts != null && pf.hudHearts.faithAmmo != null)
                {
                    fervor = pf.hudHearts.faithAmmo.Ammo;
                    maxFervor = pf.hudHearts.faithAmmo.Total;
                }
            }
            catch { }

            float relicCharge = 0f;
            try
            {
                if (pf.playerRelic != null) relicCharge = pf.playerRelic.ChargedAmount;
            }
            catch { }

            int weaponType = 0, weaponLevel = 1, curseType = 0, curseLevel = 1, relicType = 0;
            bool isKnockedOut = false;
            try
            {
                weaponType = (int)pf.currentWeapon;
                weaponLevel = pf.currentWeaponLevel;
                curseType = (int)pf.currentCurse;
                curseLevel = pf.currentCurseLevel;
                relicType = (int)pf.currentRelicType;
                isKnockedOut = pf.IsKnockedOut;
            }
            catch { }

            return new PlayerSyncData
            {
                Exists = true,
                PosX = pos.x,
                PosY = pos.y,
                PosZ = pos.z,
                FacingAngle = sm != null ? sm.facingAngle : 0f,
                LookAngle = sm != null ? sm.LookAngle : 0f,
                State = sm != null ? (int)sm.CURRENT_STATE : 0,
                HP = hp != null ? hp.HP : 0f,
                TotalHP = hp != null ? hp.totalHP : 6f,
                BlueHearts = hp != null ? hp.BlueHearts : 0f,
                BlackHearts = hp != null ? hp.BlackHearts : 0f,
                SpiritHearts = hp != null ? hp.SpiritHearts : 0f,
                TotalSpiritHearts = hp != null ? hp.TotalSpiritHearts : 0f,
                FireHearts = hp != null ? hp.FireHearts : 0f,
                IceHearts = hp != null ? hp.IceHearts : 0f,
                Fervor = fervor,
                MaxFervor = maxFervor,
                WeaponType = weaponType,
                WeaponLevel = weaponLevel,
                CurseType = curseType,
                CurseLevel = curseLevel,
                RelicType = relicType,
                RelicCharge = relicCharge,
                IsKnockedOut = isKnockedOut,
                AnimName = animName,
                AnimLoop = animLoop,
                SkeletonScaleX = scaleX
            };
        }

        private void SmoothReconcileLocalGoatOnClient(float dt)
        {
            if (PlayerFarming.players == null || !_latestGoatState.Exists || PlayerFarming.players.Count < 2)
                return;

            // Opus fix #9: Guard 35-unit snap by transition, grace period, scene, room, AND room polygon!
            if (MMTransition.IsPlaying || Time.realtimeSinceStartup - _lastRoomOrSceneEnterTime < 2.5f)
                return;

            string myScene = SceneManager.GetActiveScene().name ?? "";
            if (!string.IsNullOrEmpty(_lastHostScene) && _lastHostScene != myScene)
                return;

            var bg = BiomeGenerator.Instance;
            if (bg != null && bg.CurrentRoom != null && _lastHostHasBiome &&
                (bg.CurrentX != _lastHostRoomX || bg.CurrentY != _lastHostRoomY))
                return;

            PlayerFarming goat = PlayerFarming.players[1];
            if (goat == null || !goat.gameObject.activeInHierarchy)
                return;

            Vector3 target = new Vector3(_latestGoatState.PosX, _latestGoatState.PosY, _latestGoatState.PosZ);
            if (IsInsideRoom(target, 0.6f) == false)
                return;

            float dist = Vector3.Distance(goat.transform.position, target);

            // Opus fix #1: Client is sole authority for local Goat locomotion; only snap beyond the Host's 35-unit follow range!
            if (dist >= 35.0f)
            {
                goat.transform.position = target;
            }
        }

        private void ApplyAuthoritativeVitals(int index, in PlayerSyncData data)
        {
            if (!data.Exists || PlayerFarming.players == null || index >= PlayerFarming.players.Count)
                return;

            PlayerFarming pf = PlayerFarming.players[index];
            if (pf == null || !pf.gameObject.activeInHierarchy)
                return;

            HealthPlayer hp = pf.health;
            if (hp != null)
            {
                if (!Mathf.Approximately(hp.totalHP, data.TotalHP)) hp.totalHP = data.TotalHP;
                if (!Mathf.Approximately(hp.HP, data.HP)) hp.HP = data.HP;
                if (!Mathf.Approximately(hp.BlueHearts, data.BlueHearts)) hp.BlueHearts = data.BlueHearts;
                if (!Mathf.Approximately(hp.BlackHearts, data.BlackHearts)) hp.BlackHearts = data.BlackHearts;
                if (!Mathf.Approximately(hp.TotalSpiritHearts, data.TotalSpiritHearts)) hp.TotalSpiritHearts = data.TotalSpiritHearts;
                if (!Mathf.Approximately(hp.SpiritHearts, data.SpiritHearts)) hp.SpiritHearts = data.SpiritHearts;
                if (!Mathf.Approximately(hp.FireHearts, data.FireHearts)) hp.FireHearts = data.FireHearts;
                if (!Mathf.Approximately(hp.IceHearts, data.IceHearts)) hp.IceHearts = data.IceHearts;
            }

            // Sync Fervor (Curse Ammo)
            if (pf.hudHearts != null && pf.hudHearts.faithAmmo != null && data.MaxFervor > 0f)
            {
                if (Mathf.Abs(pf.hudHearts.faithAmmo.Ammo - data.Fervor) > 0.5f)
                {
                    pf.hudHearts.faithAmmo.Ammo = data.Fervor;
                }
            }

            // Only override raw Spine animation on Host (Lamb) for special non-locomotion states;
            // let SimpleSpineAnimator natively drive directional Idle/Moving animations without fighting!
            StateMachine.State hostSm = (StateMachine.State)data.State;
            bool isBasicLocomotion = hostSm == StateMachine.State.Idle || hostSm == StateMachine.State.Moving ||
                                     hostSm == StateMachine.State.Idle_Winter || hostSm == StateMachine.State.Moving_Winter;
            if (index == 0 && !isBasicLocomotion && !string.IsNullOrEmpty(data.AnimName) && pf.Spine != null && pf.Spine.AnimationState != null)
            {
                if (pf.Spine.skeleton != null && Mathf.Abs(data.SkeletonScaleX) > 0.01f)
                {
                    pf.Spine.skeleton.ScaleX = data.SkeletonScaleX;
                }

                var currentTrack = pf.Spine.AnimationState.GetCurrent(0);
                string curAnim = currentTrack?.Animation?.Name ?? "";
                if (_lastLambAnim != data.AnimName && curAnim != data.AnimName && pf.Spine.skeleton?.Data?.FindAnimation(data.AnimName) != null)
                {
                    pf.Spine.AnimationState.SetAnimation(0, data.AnimName, data.AnimLoop);
                    _lastLambAnim = data.AnimName;
                }
            }
            else if (index == 0 && isBasicLocomotion)
            {
                // Opus fix #3: Restore locomotion Spine animation once when returning from a special animation!
                if (_lastLambAnim != "" && !string.IsNullOrEmpty(data.AnimName) &&
                    pf.Spine != null && pf.Spine.AnimationState != null &&
                    pf.Spine.skeleton?.Data?.FindAnimation(data.AnimName) != null)
                {
                    pf.Spine.AnimationState.SetAnimation(0, data.AnimName, data.AnimLoop);
                }
                _lastLambAnim = "";
            }

            // Weapon / Curse / Relic sync
            EquipmentType targetWeapon = (EquipmentType)data.WeaponType;
            if (targetWeapon != EquipmentType.None && (pf.currentWeapon != targetWeapon || pf.currentWeaponLevel != data.WeaponLevel))
            {
                try { pf.playerWeapon?.SetWeapon(targetWeapon, data.WeaponLevel); } catch { }
            }

            EquipmentType targetCurse = (EquipmentType)data.CurseType;
            if (targetCurse != EquipmentType.None && (pf.currentCurse != targetCurse || pf.currentCurseLevel != data.CurseLevel))
            {
                try { pf.playerSpells?.SetSpell(targetCurse, data.CurseLevel); } catch { }
            }

            RelicType targetRelic = (RelicType)data.RelicType;
            if (targetRelic != RelicType.None && pf.currentRelicType != targetRelic && pf.playerRelic != null)
            {
                try
                {
                    var relicData = EquipmentManager.GetRelicData(targetRelic);
                    if (relicData != null)
                    {
                        pf.playerRelic.EquipRelic(relicData, fullyCharge: false);
                        pf.playerRelic.ChargedAmount = data.RelicCharge;
                    }
                }
                catch { }
            }
            else if (pf.playerRelic != null && pf.currentRelicType == targetRelic)
            {
                pf.playerRelic.ChargedAmount = data.RelicCharge;
            }

            // Reconcile KnockOut / Revive state (Opus B P1: skip during cinematics + 1s cooldown so we don't retry at 20 Hz!)
            if (data.IsKnockedOut != pf.IsKnockedOut && !IsApplyingRemoteCoopLifecycle && !InCinematic &&
                Time.realtimeSinceStartup - _lastKnockoutSyncTime > 1.0f)
            {
                _lastKnockoutSyncTime = Time.realtimeSinceStartup;
                IsApplyingRemoteCoopLifecycle = true;
                try
                {
                    if (data.IsKnockedOut)
                        CoopManager.KnockOutPlayer(pf);
                    else
                        CoopManager.WakeKnockedOutPlayer(pf, Mathf.Max(2f, data.HP));
                }
                catch { }
                finally
                {
                    IsApplyingRemoteCoopLifecycle = false;
                }
            }
        }

        public void ExecuteRemoteRoomChange(int x, int y)
        {
            // Opus fix #8: Defer if BiomeGenerator isn't generated yet, and skip duplicate room entries
            var bg = BiomeGenerator.Instance;
            if (bg == null || bg.CurrentRoom == null)
            {
                PendingRoomX = x;
                PendingRoomY = y;
                return;
            }
            if (bg.CurrentX == x && bg.CurrentY == y)
                return;

            IsApplyingRemoteRoomChange = true;
            try
            {
                int dx = x - bg.CurrentX;
                int dy = y - bg.CurrentY;
                if (Mathf.Abs(dx) + Mathf.Abs(dy) == 1)
                {
                    BiomeGenerator.ChangeRoom(new Vector2Int(dx, dy));
                }
                else
                {
                    BiomeGenerator.ChangeRoom(x, y);
                }
            }
            catch (Exception ex)
            {
                _roomChangeStarted = -1f;
                Plugin.Log.LogWarning($"[MultiplayerManager] ExecuteRemoteRoomChange({x},{y}) failed: {ex.Message}");
            }
            finally
            {
                IsApplyingRemoteRoomChange = false;
            }
        }

        public void EnsureGoatSpawned(bool playEffects)
        {
            if (CoopManager.Instance == null) return;
            CoopManager.Instance.temporaryDisableRemoval = true;

            if (PlayerFarming.players != null && PlayerFarming.players.Count >= 2 && PlayerFarming.players[1] != null)
            {
                PlayerFarming goat = PlayerFarming.players[1];
                CoopManager.CoopActive = true;
                if (!goat.gameObject.activeSelf && !CoopManager.Instance.IsSpawningPlayer)
                {
                    goat.gameObject.SetActive(true);
                    if (goat.Spine != null)
                    {
                        var mr = goat.Spine.GetComponent<MeshRenderer>();
                        if (mr != null) mr.enabled = true;
                    }
                    PlayerFarming.RefreshPlayersCount(initPlayers: false);
                    CoopManager.RefreshCoopPlayerRewired();
                }
                return;
            }

            if (CoopManager.Instance.IsSpawningPlayer)
                return;

            CoopManager.CoopActive = true;
            CoopManager.Instance.SpawnCoopPlayer(1, playEffects: playEffects);
        }

        public static bool IsPlayableScene(string sceneName)
        {
            if (string.IsNullOrEmpty(sceneName)) return false;
            string lower = sceneName.ToLowerInvariant();
            return !lower.Contains("main menu")
                && !lower.Contains("load")
                && !lower.Contains("splash")
                && !lower.Contains("quote")
                && !lower.Contains("buffer");
        }

        #endregion
    }
}
