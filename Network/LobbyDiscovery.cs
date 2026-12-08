using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Steamworks;
using UnityEngine;

namespace COTLOnlineCoop.Network
{
    public sealed class DiscoveredLobby
    {
        public string Id;
        public TransportKind Transport;
        public string TargetAddress;
        public string HostName;
        public string SceneName;
        public string Version;
        public bool IsFull;
        public string SourceLabel;
        public float LastSeenTime;
    }

    /// <summary>
    /// Automatic lobby discovery for both:
    /// 1) LAN & VPN (Radmin VPN / Hamachi / local Wi-Fi) via UDP beacons + active probes on port 17778.
    /// 2) Steam Friends P2P lobbies via SteamFriends.GetFriendGamePlayed + SteamMatchmaking.RequestLobbyData.
    /// </summary>
    public sealed class LobbyDiscovery : IDisposable
    {
        public const int DiscoveryPort = 17778;
        private const string BeaconPrefix = "COTLCOOP|1|";
        private const string ProbeMessage = "COTLCOOP_PROBE|1";

        private readonly string _instanceId = Guid.NewGuid().ToString("N").Substring(0, 8);
        private readonly Dictionary<string, DiscoveredLobby> _lobbyMap = new Dictionary<string, DiscoveredLobby>();
        private readonly List<DiscoveredLobby> _sortedLobbies = new List<DiscoveredLobby>();
        private readonly ConcurrentQueue<DiscoveredLobby> _incomingUdp = new ConcurrentQueue<DiscoveredLobby>();
        private readonly HashSet<ulong> _requestedSteamLobbies = new HashSet<ulong>();

        private UdpClient _udpSocket;
        private Thread _udpRecvThread;
        private volatile bool _udpRunning;
        private volatile bool _isAnnouncingHost;
        private volatile string _cachedHostBeacon = "";
        private readonly object _udpSendLock = new object();

        private Callback<LobbyDataUpdate_t> _cbLobbyDataUpdate;
        private bool _steamCallbacksRegistered;

        private float _announceTimer;
        private float _probeTimer;
        private float _steamScanTimer;
        private float _pruneTimer;
        private List<IPEndPoint> _cachedBroadcastTargets;
        private float _broadcastRefreshTime = -999f;

        public IReadOnlyList<DiscoveredLobby> Lobbies => _sortedLobbies;
        public int OpenLobbyCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < _sortedLobbies.Count; i++)
                {
                    if (!_sortedLobbies[i].IsFull) count++;
                }
                return count;
            }
        }

        public LobbyDiscovery()
        {
            StartUdpSocket();
            TryRegisterSteamCallbacks();
        }

        private void StartUdpSocket()
        {
            if (_udpRunning) return;

            try
            {
                _udpSocket = new UdpClient(AddressFamily.InterNetwork);
                _udpSocket.EnableBroadcast = true;
                try
                {
                    _udpSocket.ExclusiveAddressUse = false;
                    _udpSocket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    _udpSocket.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
                }
                catch
                {
                    // Fallback: bind to ephemeral port so active probes + unicast replies still work!
                    try { _udpSocket.Close(); } catch { }
                    _udpSocket = new UdpClient(0, AddressFamily.InterNetwork);
                    _udpSocket.EnableBroadcast = true;
                }

                _udpRunning = true;
                _udpRecvThread = new Thread(UdpReceiveLoop)
                {
                    IsBackground = true,
                    Name = "COTLOnlineCoop-Discovery"
                };
                _udpRecvThread.Start();
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[LobbyDiscovery] UDP init warning: {ex.Message}");
            }
        }

        private void TryRegisterSteamCallbacks()
        {
            if (_steamCallbacksRegistered) return;
            try
            {
                if (!SteamManager.Initialized) return;
                _cbLobbyDataUpdate = Callback<LobbyDataUpdate_t>.Create(OnSteamLobbyDataUpdate);
                _steamCallbacksRegistered = true;
            }
            catch { }
        }

        /// <summary>
        /// Updates whether this instance is currently hosting a DirectTcp session (and broadcasts UDP beacons).
        /// </summary>
        public void SetHostAnnounceState(bool active, string hostName, int tcpPort, string sceneName, bool isFull)
        {
            _isAnnouncingHost = active;
            if (active)
            {
                string safeName = SanitizeField(string.IsNullOrWhiteSpace(hostName) ? "Hôte" : hostName);
                string safeScene = SanitizeField(string.IsNullOrWhiteSpace(sceneName) ? "Menu" : sceneName);
                string safeVer = SanitizeField(Plugin.PluginVersion);
                _cachedHostBeacon = $"{BeaconPrefix}{_instanceId}|{safeName}|{tcpPort}|{safeScene}|{safeVer}|{(isFull ? "1" : "0")}";
            }
            else
            {
                _cachedHostBeacon = "";
            }
        }

        /// <summary>
        /// Triggers an immediate LAN/VPN UDP probe + Steam Friends lobby scan.
        /// </summary>
        public void RefreshNow(CSteamID ownSteamLobby)
        {
            SendUdpProbe();
            ScanSteamFriends(ownSteamLobby);
            _probeTimer = 0f;
            _steamScanTimer = 0f;
        }

        /// <summary>
        /// Main-thread tick called from MultiplayerManager.Update().
        /// </summary>
        public void Poll(float dt, bool isSessionActive, bool scanActively, CSteamID ownSteamLobby)
        {
            TryRegisterSteamCallbacks();

            // 1. Drain discovered UDP beacons onto main thread
            bool dirty = false;
            float now = Time.realtimeSinceStartup;
            while (_incomingUdp.TryDequeue(out DiscoveredLobby lobby))
            {
                lobby.LastSeenTime = now;
                _lobbyMap[lobby.Id] = lobby;
                dirty = true;
            }

            // 2. Host periodic UDP broadcast (1.2s)
            if (_isAnnouncingHost && !string.IsNullOrEmpty(_cachedHostBeacon))
            {
                _announceTimer += dt;
                if (_announceTimer >= 1.2f)
                {
                    _announceTimer = 0f;
                    BroadcastHostBeacon();
                }
            }
            else
            {
                _announceTimer = 1.2f; // Send immediately when host starts
            }

            // 3. Client active discovery (probes + Steam Friends scan) when not in a session
            if (!isSessionActive)
            {
                float probeInterval = scanActively ? 3.0f : 6.0f;
                _probeTimer += dt;
                if (_probeTimer >= probeInterval)
                {
                    _probeTimer = 0f;
                    SendUdpProbe();
                }

                float steamInterval = scanActively ? 2.5f : 5.0f;
                _steamScanTimer += dt;
                if (_steamScanTimer >= steamInterval)
                {
                    _steamScanTimer = 0f;
                    if (ScanSteamFriends(ownSteamLobby))
                    {
                        dirty = true;
                    }
                }
            }

            // 4. Expire stale lobbies
            _pruneTimer += dt;
            if (_pruneTimer >= 1.0f)
            {
                _pruneTimer = 0f;
                List<string> toRemove = null;
                foreach (var kv in _lobbyMap)
                {
                    float timeout = kv.Value.Transport == TransportKind.SteamP2P ? 9.0f : 6.0f;
                    if (now - kv.Value.LastSeenTime > timeout)
                    {
                        toRemove ??= new List<string>();
                        toRemove.Add(kv.Key);
                    }
                }
                if (toRemove != null)
                {
                    for (int i = 0; i < toRemove.Count; i++)
                    {
                        _lobbyMap.Remove(toRemove[i]);
                    }
                    dirty = true;
                }
            }

            if (dirty)
            {
                RebuildSortedList();
            }
        }

        private void RebuildSortedList()
        {
            _sortedLobbies.Clear();
            foreach (var kv in _lobbyMap)
            {
                _sortedLobbies.Add(kv.Value);
            }
            _sortedLobbies.Sort((a, b) =>
            {
                int fullCmp = a.IsFull.CompareTo(b.IsFull);
                if (fullCmp != 0) return fullCmp;
                int transCmp = a.Transport.CompareTo(b.Transport);
                if (transCmp != 0) return transCmp;
                return string.Compare(a.HostName, b.HostName, StringComparison.OrdinalIgnoreCase);
            });
        }

        private List<IPEndPoint> GetBroadcastTargets()
        {
            float now = Time.realtimeSinceStartup;
            if (_cachedBroadcastTargets == null || now - _broadcastRefreshTime > 15f)
            {
                _broadcastRefreshTime = now;
                _cachedBroadcastTargets = NetworkHelper.GetBroadcastEndpoints(DiscoveryPort);
            }
            return _cachedBroadcastTargets;
        }

        private void BroadcastHostBeacon()
        {
            string msg = _cachedHostBeacon;
            if (!_udpRunning || _udpSocket == null || string.IsNullOrEmpty(msg))
                return;

            byte[] bytes = Encoding.UTF8.GetBytes(msg);
            var targets = GetBroadcastTargets();
            lock (_udpSendLock)
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    try { _udpSocket.Send(bytes, bytes.Length, targets[i]); } catch { }
                }
                // Also send to loopback so same-PC 2-client testing discovers the Host cleanly
                try { _udpSocket.Send(bytes, bytes.Length, new IPEndPoint(IPAddress.Loopback, DiscoveryPort)); } catch { }
            }
        }

        private void SendUdpProbe()
        {
            if (!_udpRunning || _udpSocket == null)
                return;

            byte[] bytes = Encoding.UTF8.GetBytes(ProbeMessage);
            var targets = GetBroadcastTargets();
            lock (_udpSendLock)
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    try { _udpSocket.Send(bytes, bytes.Length, targets[i]); } catch { }
                }
                try { _udpSocket.Send(bytes, bytes.Length, new IPEndPoint(IPAddress.Loopback, DiscoveryPort)); } catch { }
            }
        }

        private void UdpReceiveLoop()
        {
            while (_udpRunning)
            {
                try
                {
                    IPEndPoint remoteEp = new IPEndPoint(IPAddress.Any, 0);
                    byte[] data = _udpSocket.Receive(ref remoteEp);
                    if (data == null || data.Length == 0 || remoteEp == null)
                        continue;

                    string text = Encoding.UTF8.GetString(data);

                    // Active probe from a discovering Client -> reply directly unicast if we are hosting!
                    if (text == ProbeMessage)
                    {
                        if (_isAnnouncingHost)
                        {
                            string beacon = _cachedHostBeacon;
                            if (!string.IsNullOrEmpty(beacon))
                            {
                                byte[] reply = Encoding.UTF8.GetBytes(beacon);
                                lock (_udpSendLock)
                                {
                                    try { _udpSocket.Send(reply, reply.Length, remoteEp); } catch { }
                                }
                            }
                        }
                        continue;
                    }

                    // Parse host beacon: COTLCOOP|1|<instanceId>|<hostName>|<tcpPort>|<sceneName>|<version>|<isFull>
                    if (text.StartsWith(BeaconPrefix, StringComparison.Ordinal))
                    {
                        string[] parts = text.Split('|');
                        if (parts.Length < 8)
                            continue;

                        string senderInstId = parts[2];
                        if (senderInstId == _instanceId)
                            continue; // Ignore our own broadcast!

                        string hostName = parts[3];
                        if (!int.TryParse(parts[4], out int tcpPort) || tcpPort <= 0 || tcpPort >= 65536)
                            continue;

                        string sceneName = parts[5];
                        string version = parts[6];
                        bool isFull = parts[7] == "1";

                        string senderIp = remoteEp.Address.ToString();
                        string sourceLabel = senderIp == "127.0.0.1"
                            ? "Local"
                            : (senderIp.StartsWith("26.") || senderIp.StartsWith("25.") || senderIp.StartsWith("100.")
                                ? "VPN"
                                : "LAN");

                        _incomingUdp.Enqueue(new DiscoveredLobby
                        {
                            Id = $"tcp:{senderIp}:{tcpPort}",
                            Transport = TransportKind.DirectTcp,
                            TargetAddress = $"{senderIp}:{tcpPort}",
                            HostName = hostName,
                            SceneName = sceneName,
                            Version = version,
                            IsFull = isFull,
                            SourceLabel = sourceLabel
                        });
                    }
                }
                catch (SocketException)
                {
                    if (!_udpRunning) break;
                    Thread.Sleep(50);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch
                {
                    if (!_udpRunning) break;
                    Thread.Sleep(50);
                }
            }
        }

        private bool ScanSteamFriends(CSteamID ownSteamLobby)
        {
            bool changed = false;
            try
            {
                if (!SteamManager.Initialized)
                    return false;

                AppId_t myAppId = SteamUtils.GetAppID();
                int friendCount = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate);
                float now = Time.realtimeSinceStartup;

                for (int i = 0; i < friendCount; i++)
                {
                    CSteamID friendId = SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate);
                    if (!SteamFriends.GetFriendGamePlayed(friendId, out FriendGameInfo_t info))
                        continue;
                    if (info.m_gameID.AppID() != myAppId || !info.m_steamIDLobby.IsValid())
                        continue;
                    if (ownSteamLobby.IsValid() && info.m_steamIDLobby == ownSteamLobby)
                        continue;

                    CSteamID lobbyId = info.m_steamIDLobby;
                    if (_requestedSteamLobbies.Add(lobbyId.m_SteamID))
                    {
                        SteamMatchmaking.RequestLobbyData(lobbyId);
                    }
                    else
                    {
                        // Refresh metadata periodically so scene & is_full stay up-to-date
                        SteamMatchmaking.RequestLobbyData(lobbyId);
                    }

                    string friendName = SteamFriends.GetFriendPersonaName(friendId);
                    if (UpsertSteamLobby(lobbyId, friendName, now))
                    {
                        changed = true;
                    }
                }
            }
            catch { }

            return changed;
        }

        private void OnSteamLobbyDataUpdate(LobbyDataUpdate_t param)
        {
            if (param.m_bSuccess == 0)
                return;

            CSteamID lobbyId = new CSteamID(param.m_ulSteamIDLobby);
            if (!lobbyId.IsValid())
                return;

            // Only track lobbies that carry our mod marker (or were already discovered from a friend)
            string modVer = SteamMatchmaking.GetLobbyData(lobbyId, "cotl_coop_mod");
            string key = $"steam:{lobbyId.m_SteamID}";
            if (string.IsNullOrEmpty(modVer) && !_lobbyMap.ContainsKey(key))
                return;

            if (UpsertSteamLobby(lobbyId, null, Time.realtimeSinceStartup))
            {
                RebuildSortedList();
            }
        }

        private bool UpsertSteamLobby(CSteamID lobbyId, string fallbackHostName, float now)
        {
            string key = $"steam:{lobbyId.m_SteamID}";
            string modVer = SteamMatchmaking.GetLobbyData(lobbyId, "cotl_coop_mod");
            string hostName = SteamMatchmaking.GetLobbyData(lobbyId, "host_name");
            string sceneName = SteamMatchmaking.GetLobbyData(lobbyId, "scene");
            string isFullStr = SteamMatchmaking.GetLobbyData(lobbyId, "is_full");
            int members = SteamMatchmaking.GetNumLobbyMembers(lobbyId);

            if (string.IsNullOrWhiteSpace(hostName))
                hostName = !string.IsNullOrWhiteSpace(fallbackHostName) ? fallbackHostName : $"Lobby {lobbyId.m_SteamID}";

            bool isFull = isFullStr == "1" || members >= 2;

            _lobbyMap[key] = new DiscoveredLobby
            {
                Id = key,
                Transport = TransportKind.SteamP2P,
                TargetAddress = lobbyId.m_SteamID.ToString(),
                HostName = hostName,
                SceneName = string.IsNullOrWhiteSpace(sceneName) ? "En jeu" : sceneName,
                Version = string.IsNullOrWhiteSpace(modVer) ? "?" : modVer,
                IsFull = isFull,
                SourceLabel = "Steam Ami",
                LastSeenTime = now
            };
            return true;
        }

        private static string SanitizeField(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            return value.Replace("|", "/").Replace("\r", "").Replace("\n", "").Trim();
        }

        public void Dispose()
        {
            _udpRunning = false;
            try { _udpSocket?.Close(); } catch { }
            _udpSocket = null;
            _cbLobbyDataUpdate?.Dispose();
            _cbLobbyDataUpdate = null;
        }
    }
}
