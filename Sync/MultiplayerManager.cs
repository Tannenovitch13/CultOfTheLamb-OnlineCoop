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
        public INetworkTransport ActiveTransport => SelectedTransport == TransportKind.SteamP2P
            ? (INetworkTransport)SteamTransport
            : TcpTransport;

        public VirtualInputManager InputManager { get; } = new VirtualInputManager();
        public FullWorldSync FullSync { get; private set; }

        public bool IsSessionActive => ActiveTransport != null && ActiveTransport.IsActive && Role != NetRole.None;
        public bool IsConnectedSession => ActiveTransport != null && ActiveTransport.IsConnected && Role != NetRole.None;
        public bool IsOverlayBlockingGameplay { get; set; }

        public bool FreeCameraInBase { get; set; } = false;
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
        public bool IsApplyingRemoteTransition { get; private set; }
        public bool IsApplyingRemoteRoomChange { get; private set; }
        public bool IsApplyingRemoteCoopLifecycle { get; private set; }
        public bool ClientWorldLoaded { get; private set; }

        // Anti-softlock drift watchdogs
        private float _sceneMismatchTimer;
        private float _roomMismatchTimer;
        private float _convStuckTimer;
        private float _lastResyncRequestTime;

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
            FullSync = new FullWorldSync(this);
            FullSync.WireStaticEvents();

            WireTransport(SteamTransport);
            WireTransport(TcpTransport);

            SteamTransport.OnSteamInviteAccepted += HandleSteamInviteAccepted;
            SceneManager.sceneLoaded += OnSceneLoaded;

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
            FullSync?.UnwireStaticEvents();
            SteamTransport?.Dispose();
            TcpTransport?.Dispose();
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
            Application.runInBackground = true;
            ActiveTransport.Connect(targetArg);
            AddLog($"Tentative de connexion ({kind}) vers {targetArg}...");
        }

        public void StopSession()
        {
            NetRole previousRole = Role;
            Role = NetRole.None;
            ClientWorldLoaded = false;
            _hasWorldState = false;
            PendingDungeonSeed = null;
            PendingRoomX = null;
            PendingRoomY = null;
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
        /// restores Time.timeScale, and teleports local player next to partner if needed.
        /// </summary>
        public void EmergencyUnstickLocalPlayer()
        {
            try
            {
                Time.timeScale = 1f;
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

                if (PlayerFarming.players != null && PlayerFarming.players.Count > 0)
                {
                    int localIdx = Role == NetRole.Client ? 1 : 0;
                    int otherIdx = localIdx == 0 ? 1 : 0;
                    if (localIdx < PlayerFarming.players.Count && PlayerFarming.players[localIdx] != null)
                    {
                        PlayerFarming me = PlayerFarming.players[localIdx];
                        me.AbortGoTo();
                        if (me.state != null)
                        {
                            me.state.LockStateChanges = false;
                            me.state.CURRENT_STATE = StateMachine.State.Idle;
                        }
                        if (otherIdx < PlayerFarming.players.Count && PlayerFarming.players[otherIdx] != null && PlayerFarming.players[otherIdx].gameObject.activeInHierarchy)
                        {
                            me.transform.position = PlayerFarming.players[otherIdx].transform.position + new Vector3(1.2f, 0f, 0f);
                        }
                    }
                }
                AddLog("Personnage débloqué !");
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
                Role = NetRole.None;
            }
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            FullSync?.ResetSceneCaches();
            _lastLambAnim = "";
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
            // Wait until PlayerFarming Lamb exists
            float timeout = 15f;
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

            // Wait briefly for Goat to finish spawning
            float goatWait = 5f;
            while (PlayerFarming.playersCount < 2 && goatWait > 0f)
            {
                goatWait -= Time.unscaledDeltaTime;
                yield return null;
            }

            CoopManager.RefreshCoopPlayerRewired();

            // If Host was in a specific dungeon room, jump to that room
            if (PendingRoomX.HasValue && PendingRoomY.HasValue && BiomeGenerator.Instance != null)
            {
                int targetX = PendingRoomX.Value;
                int targetY = PendingRoomY.Value;
                PendingRoomX = null;
                PendingRoomY = null;

                float roomWait = 6f;
                while (BiomeGenerator.Instance != null && BiomeGenerator.Instance.CurrentRoom == null && roomWait > 0f)
                {
                    roomWait -= Time.unscaledDeltaTime;
                    yield return null;
                }

                if (BiomeGenerator.Instance != null &&
                    (BiomeGenerator.Instance.CurrentX != targetX || BiomeGenerator.Instance.CurrentY != targetY))
                {
                    ExecuteRemoteRoomChange(targetX, targetY);
                }
            }

            ClientWorldLoaded = true;
            byte[] ready = PacketCodec.Build(PacketType.ClientReady, w => w.Write(sceneName));
            ActiveTransport.Send(ready, reliable: true);
            AddLog($"Monde chargé ({sceneName}). Vous contrôlez la Chèvre !");
        }

        #endregion

        #region Update Loop

        private void Update()
        {
            // Always poll Steam transport so invites work even before hosting/joining
            SteamTransport?.Poll();
            if (SelectedTransport == TransportKind.DirectTcp)
            {
                TcpTransport?.Poll();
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

            // Watchdog: ensure Goat stays alive & visible on both Host and Client in playable scenes
            _goatWatchdogTimer += dt;
            if (_goatWatchdogTimer >= 1.5f)
            {
                _goatWatchdogTimer = 0f;
                if (IsPlayableScene(SceneManager.GetActiveScene().name) && PlayerFarming.playersCount >= 1)
                {
                    EnsureGoatSpawned(playEffects: false);
                }
            }

            // Send local input frame at 30 Hz (or immediately on button edge)
            _inputSendTimer += dt;
            if (_inputSendTimer >= InputSendInterval)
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
                    AssistHostGoatPositionIfSnagged(Time.deltaTime);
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
                if (_hasWorldState)
                {
                    SmoothReconcilePlayersOnClient(Time.deltaTime);
                }
                FullSync?.TickClientSmooth(Time.deltaTime);
            }
        }

        /// <summary>
        /// If Host's Goat gets caught on a rock/fence corner while Client walked cleanly past it,
        /// gently guide Host's Goat toward Client's reported position so the friend never gets snagged!
        /// </summary>
        private void AssistHostGoatPositionIfSnagged(float dt)
        {
            var rem = InputManager.Remote;
            if (!rem.HasPlayerPos || Time.realtimeSinceStartup - rem.LastReceivedTime > 0.5f)
                return;

            if (PlayerFarming.players == null || PlayerFarming.players.Count < 2)
                return;

            PlayerFarming goat = PlayerFarming.players[1];
            if (goat == null || !goat.gameObject.activeInHierarchy || goat.GoToAndStopping)
                return;

            if (goat.state != null && (goat.state.CURRENT_STATE == StateMachine.State.InActive ||
                                       goat.state.CURRENT_STATE == StateMachine.State.CustomAnimation))
                return;

            Vector3 clientPos = new Vector3(rem.PlayerPos.x, rem.PlayerPos.y, goat.transform.position.z);
            float dist = Vector3.Distance(goat.transform.position, clientPos);
            if (dist > 6.0f && dist < 25.0f)
            {
                goat.transform.position = clientPos;
            }
            else if (dist > 2.2f && dist <= 6.0f)
            {
                goat.transform.position = Vector3.MoveTowards(goat.transform.position, clientPos, dt * 8f);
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
            if (IsConnectedSession && Role == NetRole.Host)
            {
                SendWorldSnapshot(SceneManager.GetActiveScene().name);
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

        public void BroadcastSceneTransition(string sceneName, MMTransition.TransitionType transitionType, MMTransition.Effect effect)
        {
            if (!IsConnectedSession || Role != NetRole.Host)
                return;

            if (string.IsNullOrEmpty(sceneName) || sceneName == MMTransition.NO_SCENE)
                return;

            try
            {
                // Pre-agree on deterministic dungeon seed BEFORE entering any dungeon scene!
                bool isDungeonScene = sceneName.IndexOf("Dungeon", StringComparison.OrdinalIgnoreCase) >= 0;
                int agreedSeed = 0;
                if (isDungeonScene)
                {
                    agreedSeed = UnityEngine.Random.Range(10000, int.MaxValue - 1);
                    PendingDungeonSeed = agreedSeed;
                }
                else if (BiomeGenerator.Instance != null)
                {
                    agreedSeed = BiomeGenerator.Instance.Seed;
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
                    w.Write(isDungeonScene || BiomeGenerator.Instance != null);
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
            bool inConv = MMConversation.isPlaying;

            byte[] packet = PacketCodec.Build(PacketType.WorldStateTick, w =>
            {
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

            using var ms = new MemoryStream(data);
            using var r = new BinaryReader(ms, Encoding.UTF8);

            PacketType type = (PacketType)r.ReadByte();
            switch (type)
            {
                case PacketType.Hello:
                {
                    string version = r.ReadString();
                    string name = r.ReadString();
                    RemoteName = name;
                    AddLog($"Handshake reçu de {name} (v{version}).");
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
                        PendingDungeonSeed = seed;
                        ExecuteRemoteRoomChange(x, y);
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
                GameManager.CurrentDungeonFloor = floor;
                GameManager.CurrentDungeonLayer = layer;
                CoopManager.CoopActive = true;
                ClientWorldLoaded = false;

                AddLog($"Snapshot reçu ({saveLen / 1024} Ko). Chargement de {sceneName}...");

                IsApplyingRemoteTransition = true;
                try
                {
                    if (MonoSingleton<UINavigatorNew>.Instance != null)
                    {
                        MonoSingleton<UINavigatorNew>.Instance.Clear();
                    }
                    MMTransition.Play(
                        MMTransition.TransitionType.ChangeRoomWaitToResume,
                        MMTransition.Effect.BlackFade,
                        sceneName,
                        1.5f,
                        "",
                        delegate
                        {
                            DataManager.Instance = deserialized;
                            SaveAndLoad.Loaded = true;
                            SaveAndLoad.OnLoadComplete?.Invoke();
                            DifficultyManager.ForceDifficulty(DataManager.Instance.MetaData.Difficulty);
                            if (MonoSingleton<UINavigatorNew>.Instance != null)
                            {
                                MonoSingleton<UINavigatorNew>.Instance.LockInput = false;
                                MonoSingleton<UINavigatorNew>.Instance.LockNavigation = false;
                            }
                        });
                }
                finally
                {
                    IsApplyingRemoteTransition = false;
                }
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
            bool hasSeed = r.ReadBoolean();
            int seed = r.ReadInt32();
            int saveLen = r.ReadInt32();
            byte[] saveBytes = saveLen > 0 ? r.ReadBytes(saveLen) : null;

            GameManager.CurrentDungeonFloor = floor;
            GameManager.CurrentDungeonLayer = layer;
            PendingDungeonSeed = hasSeed ? seed : (int?)null;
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
            IsApplyingRemoteTransition = true;
            try
            {
                MMTransition.Play(transType, effect, sceneName, 1.5f, "", delegate
                {
                    if (updatedSave != null)
                    {
                        DataManager.Instance = updatedSave;
                        SaveAndLoad.Loaded = true;
                    }
                });
            }
            finally
            {
                IsApplyingRemoteTransition = false;
            }
        }

        private void HandleWorldStateTick(BinaryReader r)
        {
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
            bool hostInConv = r.ReadBoolean();
            _hasWorldState = true;

            if (DataManager.Instance != null)
            {
                if (Mathf.Abs(DataManager.Instance.CurrentGameTime - gameTime) > 1.0f)
                {
                    DataManager.Instance.CurrentGameTime = gameTime;
                }
                DataManager.Instance.CurrentDayIndex = dayIndex;
            }

            // Anti-softlock Watchdog 1: Scene mismatch auto-recovery
            string myScene = SceneManager.GetActiveScene().name;
            if (!MMTransition.IsPlaying && !string.IsNullOrEmpty(hostScene) && myScene != hostScene && IsPlayableScene(hostScene))
            {
                _sceneMismatchTimer += WorldStateInterval;
                if (_sceneMismatchTimer > 4.0f)
                {
                    _sceneMismatchTimer = 0f;
                    AddLog($"Désync de scène détectée (moi={myScene}, hôte={hostScene}) -> Resync auto !");
                    RequestResyncFromHost();
                }
            }
            else
            {
                _sceneMismatchTimer = 0f;
            }

            // Anti-softlock Watchdog 2: Dungeon room mismatch auto-recovery
            if (hostHasBiome && !MMTransition.IsPlaying && BiomeGenerator.Instance != null && BiomeGenerator.Instance.CurrentRoom != null)
            {
                if (BiomeGenerator.Instance.CurrentX != hostRoomX || BiomeGenerator.Instance.CurrentY != hostRoomY)
                {
                    _roomMismatchTimer += WorldStateInterval;
                    if (_roomMismatchTimer > 0.75f)
                    {
                        _roomMismatchTimer = 0f;
                        ExecuteRemoteRoomChange(hostRoomX, hostRoomY);
                    }
                }
                else
                {
                    _roomMismatchTimer = 0f;
                }
            }
            else
            {
                _roomMismatchTimer = 0f;
            }

            // Anti-softlock Watchdog 3: Stuck conversation auto-close if Host already finished it
            if (!hostInConv && MMConversation.isPlaying && MMConversation.mmConversation != null)
            {
                _convStuckTimer += WorldStateInterval;
                if (_convStuckTimer > 2.0f)
                {
                    _convStuckTimer = 0f;
                    try { MMConversation.mmConversation.Close(resetAnimation: true); } catch { }
                }
            }
            else
            {
                _convStuckTimer = 0f;
            }

            // Sync room completion doors on client if host cleared the room
            if (hostDoorsOpen && !RoomLockController.DoorsOpen && LocationManager.LocationIsDungeon(PlayerFarming.Location))
            {
                try { RoomLockController.RoomCompleted(); } catch { }
            }

            // Sync authoritative vitals, equipment, and knockout state immediately
            ApplyAuthoritativeVitals(0, _latestLambState);
            ApplyAuthoritativeVitals(1, _latestGoatState);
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

            float fervor = pf.hudHearts != null && pf.hudHearts.faithAmmo != null ? pf.hudHearts.faithAmmo.Ammo : 0f;
            float maxFervor = pf.hudHearts != null && pf.hudHearts.faithAmmo != null ? pf.hudHearts.faithAmmo.Total : 0f;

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
                WeaponType = (int)pf.currentWeapon,
                WeaponLevel = pf.currentWeaponLevel,
                CurseType = (int)pf.currentCurse,
                CurseLevel = pf.currentCurseLevel,
                RelicType = (int)pf.currentRelicType,
                RelicCharge = pf.playerRelic != null ? pf.playerRelic.ChargedAmount : 0f,
                IsKnockedOut = pf.IsKnockedOut,
                AnimName = animName,
                AnimLoop = animLoop,
                SkeletonScaleX = scaleX
            };
        }

        private void SmoothReconcilePlayersOnClient(float dt)
        {
            if (PlayerFarming.players == null) return;

            // Player 0 (Lamb = Host): tighter interpolation since Lamb is driven remotely
            if (_latestLambState.Exists && PlayerFarming.players.Count > 0)
            {
                PlayerFarming lamb = PlayerFarming.players[0];
                if (lamb != null && lamb.gameObject.activeInHierarchy)
                {
                    ReconcileTransform(lamb, _latestLambState, dt, snapThreshold: 4.0f, deadzone: 0.08f, lerpSpeed: 16f, syncFacing: true);
                }
            }

            // Player 1 (Goat = Local Client): gentle reconciliation to preserve crisp local prediction
            if (_latestGoatState.Exists && PlayerFarming.players.Count > 1)
            {
                PlayerFarming goat = PlayerFarming.players[1];
                if (goat != null && goat.gameObject.activeInHierarchy)
                {
                    ReconcileTransform(goat, _latestGoatState, dt, snapThreshold: 4.5f, deadzone: 0.85f, lerpSpeed: 6f, syncFacing: false);
                }
            }
        }

        private static void ReconcileTransform(PlayerFarming pf, in PlayerSyncData state, float dt, float snapThreshold, float deadzone, float lerpSpeed, bool syncFacing)
        {
            Vector3 target = new Vector3(state.PosX, state.PosY, state.PosZ);
            Vector3 current = pf.transform.position;
            float dist = Vector3.Distance(current, target);

            if (dist >= snapThreshold)
            {
                pf.transform.position = target;
            }
            else if (dist >= deadzone)
            {
                pf.transform.position = Vector3.Lerp(current, target, Mathf.Clamp01(dt * lerpSpeed));
            }

            if (syncFacing && pf.state != null)
            {
                pf.state.facingAngle = state.FacingAngle;
                pf.state.LookAngle = state.LookAngle;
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

            // Sync Host (Lamb) Spine animation & flip on Client so attacks/rolls/emotes look identical
            if (index == 0 && !string.IsNullOrEmpty(data.AnimName) && pf.Spine != null && pf.Spine.AnimationState != null)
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

            // Reconcile KnockOut / Revive state so a player never stays stuck downed or ghosted
            if (data.IsKnockedOut != pf.IsKnockedOut && !IsApplyingRemoteCoopLifecycle)
            {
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
            if (BiomeGenerator.Instance == null) return;
            IsApplyingRemoteRoomChange = true;
            try
            {
                BiomeGenerator.ChangeRoom(x, y);
            }
            catch (Exception ex)
            {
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
                }
                CoopManager.RefreshCoopPlayerRewired();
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
