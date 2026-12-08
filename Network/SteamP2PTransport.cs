using System;
using System.Collections.Generic;
using Steamworks;

namespace COTLOnlineCoop.Network
{
    /// <summary>
    /// Steamworks P2P transport using the game's built-in com.steamworks.net.dll.
    /// Creates a 2-player Steam Lobby, supports Steam Friend Invites (Shift+Tab overlay),
    /// and chunks large messages (like MessagePack world snapshots) automatically.
    /// </summary>
    public sealed class SteamP2PTransport : INetworkTransport
    {
        private const int ChannelReliable = 0;
        private const int ChannelUnreliable = 1;
        private const int MaxChunkPayload = 50 * 1024; // 50 KB per P2P chunk

        // Wire frame header: [0]=flags (0=single, 1=chunk), [1..4]=msgId, [5..6]=chunkIdx, [7..8]=chunkCount
        private const byte FrameSingle = 0;
        private const byte FrameChunk = 1;

        private CSteamID _lobbyId = CSteamID.Nil;
        private CSteamID _remoteSteamId = CSteamID.Nil;
        private int _nextChunkMsgId = 1;

        private readonly Dictionary<int, ChunkAccumulator> _chunkBuffers = new Dictionary<int, ChunkAccumulator>();
        private readonly byte[] _recvBuffer = new byte[64 * 1024];

        private Callback<LobbyCreated_t> _cbLobbyCreated;
        private Callback<LobbyEnter_t> _cbLobbyEntered;
        private Callback<LobbyChatUpdate_t> _cbLobbyChatUpdate;
        private Callback<GameLobbyJoinRequested_t> _cbJoinRequested;
        private Callback<P2PSessionRequest_t> _cbP2PSessionRequest;
        private Callback<P2PSessionConnectFail_t> _cbP2PConnectFail;
        private bool _callbacksRegistered;

        public TransportKind Kind => TransportKind.SteamP2P;
        public bool IsActive { get; private set; }
        public bool IsConnected { get; private set; }
        public bool IsHost { get; private set; }
        public string StatusText { get; private set; } = "Déconnecté";
        public string SessionAddress => _lobbyId.IsValid() ? _lobbyId.m_SteamID.ToString() : "";
        public string RemotePlayerName { get; private set; } = "";
        public CSteamID LobbyId => _lobbyId;

        public event Action OnPeerConnected;
        public event Action<string> OnPeerDisconnected;
        public event Action<byte[]> OnPacketReceived;
        public event Action<string> OnStatusChanged;
        public event Action<ulong> OnSteamInviteAccepted;

        private sealed class ChunkAccumulator
        {
            public byte[][] Chunks;
            public int ReceivedCount;
            public int TotalBytes;
        }

        public SteamP2PTransport()
        {
            TryRegisterCallbacks();
        }

        public bool IsSteamAvailable()
        {
            try
            {
                return SteamManager.Initialized;
            }
            catch
            {
                return false;
            }
        }

        public void TryRegisterCallbacks()
        {
            if (_callbacksRegistered || !IsSteamAvailable())
                return;

            try
            {
                _cbLobbyCreated = Callback<LobbyCreated_t>.Create(OnLobbyCreated);
                _cbLobbyEntered = Callback<LobbyEnter_t>.Create(OnLobbyEntered);
                _cbLobbyChatUpdate = Callback<LobbyChatUpdate_t>.Create(OnLobbyChatUpdate);
                _cbJoinRequested = Callback<GameLobbyJoinRequested_t>.Create(OnGameLobbyJoinRequested);
                _cbP2PSessionRequest = Callback<P2PSessionRequest_t>.Create(OnP2PSessionRequest);
                _cbP2PConnectFail = Callback<P2PSessionConnectFail_t>.Create(OnP2PSessionConnectFail);
                SteamNetworking.AllowP2PPacketRelay(true);
                _callbacksRegistered = true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[SteamP2P] Could not register Steam callbacks: {ex.Message}");
            }
        }

        public void StartHost(string hostArg)
        {
            Disconnect();
            TryRegisterCallbacks();
            if (!IsSteamAvailable())
            {
                SetStatus("Steam non initialisé. Utilisez le mode IP Directe.");
                return;
            }

            IsHost = true;
            IsActive = true;
            SetStatus("Création du lobby Steam...");
            SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, 2);
        }

        public void Connect(string targetArg)
        {
            Disconnect();
            TryRegisterCallbacks();
            if (!IsSteamAvailable())
            {
                SetStatus("Steam non initialisé. Utilisez le mode IP Directe.");
                return;
            }

            if (string.IsNullOrWhiteSpace(targetArg) || !ulong.TryParse(targetArg.Trim(), out ulong lobbyRaw))
            {
                SetStatus("ID de Lobby Steam invalide.");
                return;
            }

            IsHost = false;
            IsActive = true;
            SetStatus($"Connexion au lobby Steam {lobbyRaw}...");
            SteamMatchmaking.JoinLobby(new CSteamID(lobbyRaw));
        }

        public void OpenSteamInviteOverlay()
        {
            if (IsSteamAvailable() && _lobbyId.IsValid())
            {
                SteamFriends.ActivateGameOverlayInviteDialog(_lobbyId);
            }
        }

        private void OnLobbyCreated(LobbyCreated_t param)
        {
            if (!IsActive || !IsHost)
                return;

            if (param.m_eResult != EResult.k_EResultOK)
            {
                IsActive = false;
                SetStatus($"Échec création lobby Steam ({param.m_eResult})");
                return;
            }

            _lobbyId = new CSteamID(param.m_ulSteamIDLobby);
            SteamMatchmaking.SetLobbyData(_lobbyId, "cotl_coop_mod", Plugin.PluginVersion);
            SteamMatchmaking.SetLobbyData(_lobbyId, "host_name", SteamFriends.GetPersonaName());
            SteamMatchmaking.SetLobbyData(_lobbyId, "scene", UnityEngine.SceneManagement.SceneManager.GetActiveScene().name ?? "");
            SteamMatchmaking.SetLobbyData(_lobbyId, "is_full", "0");
            SetStatus($"Lobby Steam prêt ! ID: {_lobbyId.m_SteamID}");
            Plugin.Log.LogInfo($"[SteamP2P] Created lobby {_lobbyId.m_SteamID}");
        }

        public void UpdateLobbyMetadata(string sceneName, bool isFull)
        {
            if (!IsActive || !IsHost || !_lobbyId.IsValid() || !IsSteamAvailable())
                return;

            try
            {
                if (!string.IsNullOrEmpty(sceneName))
                    SteamMatchmaking.SetLobbyData(_lobbyId, "scene", sceneName);
                SteamMatchmaking.SetLobbyData(_lobbyId, "is_full", isFull ? "1" : "0");
            }
            catch { }
        }

        private void OnLobbyEntered(LobbyEnter_t param)
        {
            if (!IsActive)
                return;

            _lobbyId = new CSteamID(param.m_ulSteamIDLobby);

            if (!IsHost)
            {
                CSteamID owner = SteamMatchmaking.GetLobbyOwner(_lobbyId);
                if (!owner.IsValid() || owner == SteamUser.GetSteamID())
                {
                    SetStatus("Impossible de trouver l'hôte du lobby.");
                    Disconnect();
                    return;
                }

                _remoteSteamId = owner;
                RemotePlayerName = SteamFriends.GetFriendPersonaName(owner);
                SteamNetworking.AcceptP2PSessionWithUser(_remoteSteamId);
                IsConnected = true;
                SetStatus($"Connecté à {RemotePlayerName} (Steam P2P)");
                OnPeerConnected?.Invoke();
            }
        }

        private void OnLobbyChatUpdate(LobbyChatUpdate_t param)
        {
            if (!IsActive || !_lobbyId.IsValid() || param.m_ulSteamIDLobby != _lobbyId.m_SteamID)
                return;

            CSteamID changedUser = new CSteamID(param.m_ulSteamIDUserChanged);
            if (changedUser == SteamUser.GetSteamID())
                return;

            uint stateChange = param.m_rgfChatMemberStateChange;
            if ((stateChange & (uint)EChatMemberStateChange.k_EChatMemberStateChangeEntered) != 0)
            {
                if (IsHost && !IsConnected)
                {
                    _remoteSteamId = changedUser;
                    RemotePlayerName = SteamFriends.GetFriendPersonaName(changedUser);
                    SteamNetworking.AcceptP2PSessionWithUser(_remoteSteamId);
                    IsConnected = true;
                    SetStatus($"Ami connecté: {RemotePlayerName}");
                    OnPeerConnected?.Invoke();
                }
            }
            else if ((stateChange & ((uint)EChatMemberStateChange.k_EChatMemberStateChangeLeft |
                                     (uint)EChatMemberStateChange.k_EChatMemberStateChangeDisconnected |
                                     (uint)EChatMemberStateChange.k_EChatMemberStateChangeKicked |
                                     (uint)EChatMemberStateChange.k_EChatMemberStateChangeBanned)) != 0)
            {
                if (changedUser == _remoteSteamId)
                {
                    string name = RemotePlayerName;
                    CloseRemotePeer();
                    SetStatus(IsHost
                        ? $"{name} a quitté. Lobby toujours ouvert ({_lobbyId.m_SteamID})"
                        : "L'hôte a fermé la partie.");
                    OnPeerDisconnected?.Invoke($"{name} déconnecté");
                    if (!IsHost)
                    {
                        Disconnect();
                    }
                }
            }
        }

        private void OnGameLobbyJoinRequested(GameLobbyJoinRequested_t param)
        {
            Plugin.Log.LogInfo($"[SteamP2P] Steam invite accepted for lobby {param.m_steamIDLobby.m_SteamID}");
            OnSteamInviteAccepted?.Invoke(param.m_steamIDLobby.m_SteamID);
        }

        private void OnP2PSessionRequest(P2PSessionRequest_t param)
        {
            if (IsActive && _lobbyId.IsValid())
            {
                // Verify sender is a member of our lobby
                int count = SteamMatchmaking.GetNumLobbyMembers(_lobbyId);
                for (int i = 0; i < count; i++)
                {
                    if (SteamMatchmaking.GetLobbyMemberByIndex(_lobbyId, i) == param.m_steamIDRemote)
                    {
                        SteamNetworking.AcceptP2PSessionWithUser(param.m_steamIDRemote);
                        if (IsHost && !IsConnected && param.m_steamIDRemote != SteamUser.GetSteamID())
                        {
                            _remoteSteamId = param.m_steamIDRemote;
                            RemotePlayerName = SteamFriends.GetFriendPersonaName(_remoteSteamId);
                            IsConnected = true;
                            SetStatus($"Ami connecté: {RemotePlayerName}");
                            OnPeerConnected?.Invoke();
                        }
                        return;
                    }
                }
            }
        }

        private void OnP2PSessionConnectFail(P2PSessionConnectFail_t param)
        {
            if (param.m_steamIDRemote == _remoteSteamId)
            {
                Plugin.Log.LogWarning($"[SteamP2P] P2P session failed: {(EP2PSessionError)param.m_eP2PSessionError}");
                CloseRemotePeer();
                OnPeerDisconnected?.Invoke($"Erreur Steam P2P ({(EP2PSessionError)param.m_eP2PSessionError})");
            }
        }

        public void Send(byte[] payload, bool reliable = true)
        {
            if (!IsConnected || !_remoteSteamId.IsValid() || payload == null || payload.Length == 0)
                return;

            EP2PSend sendType = reliable ? EP2PSend.k_EP2PSendReliable : EP2PSend.k_EP2PSendUnreliableNoDelay;
            int channel = reliable ? ChannelReliable : ChannelUnreliable;

            if (payload.Length <= MaxChunkPayload)
            {
                byte[] frame = new byte[1 + payload.Length];
                frame[0] = FrameSingle;
                Buffer.BlockCopy(payload, 0, frame, 1, payload.Length);
                SteamNetworking.SendP2PPacket(_remoteSteamId, frame, (uint)frame.Length, sendType, channel);
            }
            else
            {
                // Large message (e.g. world snapshot) - always send reliable in chunks
                int msgId = _nextChunkMsgId++;
                int chunkCount = (payload.Length + MaxChunkPayload - 1) / MaxChunkPayload;
                for (int i = 0; i < chunkCount; i++)
                {
                    int offset = i * MaxChunkPayload;
                    int size = Math.Min(MaxChunkPayload, payload.Length - offset);
                    byte[] frame = new byte[9 + size];
                    frame[0] = FrameChunk;
                    Buffer.BlockCopy(BitConverter.GetBytes(msgId), 0, frame, 1, 4);
                    Buffer.BlockCopy(BitConverter.GetBytes((ushort)i), 0, frame, 5, 2);
                    Buffer.BlockCopy(BitConverter.GetBytes((ushort)chunkCount), 0, frame, 7, 2);
                    Buffer.BlockCopy(payload, offset, frame, 9, size);
                    SteamNetworking.SendP2PPacket(_remoteSteamId, frame, (uint)frame.Length, EP2PSend.k_EP2PSendReliable, ChannelReliable);
                }
            }
        }

        public void Poll()
        {
            if (!IsSteamAvailable())
                return;

            TryRegisterCallbacks();
            if (!IsActive)
                return;

            PollChannel(ChannelReliable);
            PollChannel(ChannelUnreliable);
        }

        private void PollChannel(int channel)
        {
            while (SteamNetworking.IsP2PPacketAvailable(out uint msgSize, channel))
            {
                if (msgSize == 0)
                    break;

                byte[] buf = msgSize <= _recvBuffer.Length ? _recvBuffer : new byte[msgSize];
                if (!SteamNetworking.ReadP2PPacket(buf, msgSize, out uint bytesRead, out CSteamID sender, channel))
                    break;

                if (bytesRead < 2)
                    continue;

                if (!_remoteSteamId.IsValid() && sender != SteamUser.GetSteamID())
                {
                    _remoteSteamId = sender;
                    RemotePlayerName = SteamFriends.GetFriendPersonaName(sender);
                    IsConnected = true;
                    OnPeerConnected?.Invoke();
                }

                if (sender != _remoteSteamId)
                    continue;

                byte frameType = buf[0];
                if (frameType == FrameSingle)
                {
                    byte[] payload = new byte[bytesRead - 1];
                    Buffer.BlockCopy(buf, 1, payload, 0, payload.Length);
                    DispatchPacket(payload);
                }
                else if (frameType == FrameChunk && bytesRead >= 9)
                {
                    int msgId = BitConverter.ToInt32(buf, 1);
                    ushort chunkIdx = BitConverter.ToUInt16(buf, 5);
                    ushort chunkCount = BitConverter.ToUInt16(buf, 7);
                    if (chunkCount == 0 || chunkIdx >= chunkCount)
                        continue;

                    if (!_chunkBuffers.TryGetValue(msgId, out ChunkAccumulator acc))
                    {
                        acc = new ChunkAccumulator { Chunks = new byte[chunkCount][] };
                        _chunkBuffers[msgId] = acc;
                    }

                    if (acc.Chunks[chunkIdx] == null)
                    {
                        int dataLen = (int)bytesRead - 9;
                        byte[] chunk = new byte[dataLen];
                        Buffer.BlockCopy(buf, 9, chunk, 0, dataLen);
                        acc.Chunks[chunkIdx] = chunk;
                        acc.ReceivedCount++;
                        acc.TotalBytes += dataLen;
                    }

                    if (acc.ReceivedCount == acc.Chunks.Length)
                    {
                        _chunkBuffers.Remove(msgId);
                        byte[] full = new byte[acc.TotalBytes];
                        int pos = 0;
                        for (int i = 0; i < acc.Chunks.Length; i++)
                        {
                            Buffer.BlockCopy(acc.Chunks[i], 0, full, pos, acc.Chunks[i].Length);
                            pos += acc.Chunks[i].Length;
                        }
                        DispatchPacket(full);
                    }
                }
            }
        }

        private void DispatchPacket(byte[] payload)
        {
            try { OnPacketReceived?.Invoke(payload); }
            catch (Exception ex) { Plugin.Log.LogError($"[SteamP2P] Packet handler error: {ex}"); }
        }

        private void CloseRemotePeer()
        {
            if (_remoteSteamId.IsValid() && IsSteamAvailable())
            {
                try { SteamNetworking.CloseP2PSessionWithUser(_remoteSteamId); } catch { }
            }
            _remoteSteamId = CSteamID.Nil;
            IsConnected = false;
            RemotePlayerName = "";
            _chunkBuffers.Clear();
        }

        public void Disconnect()
        {
            bool wasActive = IsActive || IsConnected || _lobbyId.IsValid();
            CloseRemotePeer();
            if (_lobbyId.IsValid() && IsSteamAvailable())
            {
                try { SteamMatchmaking.LeaveLobby(_lobbyId); } catch { }
            }
            _lobbyId = CSteamID.Nil;
            IsActive = false;
            if (wasActive)
            {
                SetStatus("Déconnecté");
            }
            else
            {
                StatusText = "Déconnecté";
            }
        }

        public void Dispose()
        {
            Disconnect();
            _cbLobbyCreated?.Dispose();
            _cbLobbyEntered?.Dispose();
            _cbLobbyChatUpdate?.Dispose();
            _cbJoinRequested?.Dispose();
            _cbP2PSessionRequest?.Dispose();
            _cbP2PConnectFail?.Dispose();
        }

        private void SetStatus(string text)
        {
            StatusText = text;
            OnStatusChanged?.Invoke(text);
        }
    }
}
