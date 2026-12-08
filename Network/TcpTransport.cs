using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace COTLOnlineCoop.Network
{
    /// <summary>
    /// Low-latency length-prefixed TCP transport (TCP_NODELAY) for LAN, localhost testing,
    /// VPN (Radmin/Hamachi/Tailscale), or direct IP:Port internet connections with automatic UPnP.
    /// </summary>
    public sealed class TcpTransport : INetworkTransport
    {
        private const int MaxPacketSize = 16 * 1024 * 1024; // 16 MB max (for save snapshots)

        private TcpListener _listener;
        private TcpClient _client;
        private NetworkStream _stream;
        private Thread _workerThread;
        private volatile bool _running;
        private readonly object _sendLock = new object();

        private string _upnpControlUrl;
        private string _upnpServiceType;
        private int _listeningPort = 7777;

        private readonly ConcurrentQueue<byte[]> _incomingPackets = new ConcurrentQueue<byte[]>();
        private readonly ConcurrentQueue<Action> _mainThreadEvents = new ConcurrentQueue<Action>();

        public TransportKind Kind => TransportKind.DirectTcp;
        public bool IsActive => _running;
        public bool IsConnected { get; private set; }
        public bool IsHost { get; private set; }
        public string StatusText { get; private set; } = "Déconnecté";
        public string SessionAddress { get; private set; } = "";
        public string PublicAddress { get; private set; } = "";
        public string LanAddress { get; private set; } = "";
        public List<DetectedAddress> DetectedAddresses { get; private set; } = new List<DetectedAddress>();
        public string UpnpStatus { get; private set; } = "";
        public bool UpnpSucceeded { get; private set; }
        public int ListeningPort => _listeningPort;
        public string RemotePlayerName { get; private set; } = "Joueur Distant";

        public event Action OnPeerConnected;
        public event Action<string> OnPeerDisconnected;
        public event Action<byte[]> OnPacketReceived;
        public event Action<string> OnStatusChanged;

        public void StartHost(string hostArg)
        {
            Disconnect();
            int port = 7777;
            if (!string.IsNullOrWhiteSpace(hostArg) && int.TryParse(hostArg.Trim(), out int parsed) && parsed > 0 && parsed < 65536)
            {
                port = parsed;
            }

            try
            {
                IsHost = true;
                _running = true;
                _listeningPort = port;
                PublicAddress = "";
                UpnpSucceeded = false;
                UpnpStatus = "Recherche UPnP & IP publique en cours...";

                // Bind on all IPv4 interfaces with ReuseAddress so quick restarts always succeed
                _listener = new TcpListener(IPAddress.Any, port);
                _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _listener.Start(4);

                // Detect real LAN / VPN IPv4 addresses immediately (never show 0.0.0.0!)
                string primaryLan = NetworkHelper.GetPrimaryLanIpv4();
                DetectedAddresses = NetworkHelper.GetAllConnectableIpv4();
                LanAddress = $"{primaryLan}:{port}";
                SessionAddress = LanAddress;

                SetStatus($"Hôte prêt sur le port {port} (LAN: {LanAddress})");

                // Start background UPnP port-forwarding + Public IP discovery so UI stays 100% responsive
                var netDiscoveryThread = new Thread(() => DiscoverPublicAndUpnp(port, primaryLan))
                {
                    IsBackground = true,
                    Name = "COTLOnlineCoop-UpnpDiscovery"
                };
                netDiscoveryThread.Start();

                _workerThread = new Thread(HostLoop)
                {
                    IsBackground = true,
                    Name = "COTLOnlineCoop-TcpHost"
                };
                _workerThread.Start();
            }
            catch (Exception ex)
            {
                _running = false;
                SetStatus($"Erreur démarrage serveur TCP (port {port}): {ex.Message}");
                Plugin.Log.LogError($"[TcpTransport] StartHost failed: {ex}");
            }
        }

        private void DiscoverPublicAndUpnp(int port, string primaryLan)
        {
            try
            {
                UpnpResult upnp = NetworkHelper.TryOpenUpnpTcpPort(port, primaryLan);
                if (!_running) return;

                string publicIp = !string.IsNullOrEmpty(upnp.ExternalIp)
                    ? upnp.ExternalIp
                    : NetworkHelper.FetchPublicIpv4();

                if (!_running) return;

                if (upnp.Success)
                {
                    _upnpControlUrl = upnp.ControlUrl;
                    _upnpServiceType = upnp.ServiceType;
                }

                EnqueueMain(() =>
                {
                    if (!_running) return;
                    UpnpSucceeded = upnp.Success;
                    UpnpStatus = upnp.Message;
                    if (!string.IsNullOrEmpty(publicIp))
                    {
                        PublicAddress = $"{publicIp}:{port}";
                        if (upnp.Success)
                        {
                            SessionAddress = PublicAddress;
                        }
                    }
                    Plugin.Log.LogInfo($"[TcpTransport] Public={PublicAddress}, LAN={LanAddress}, {UpnpStatus}");
                    OnStatusChanged?.Invoke(upnp.Success
                        ? $"Port {port} ouvert (UPnP ✓) — Internet: {PublicAddress} | LAN: {LanAddress}"
                        : $"Hôte port {port} — LAN: {LanAddress} ({UpnpStatus})");
                });
            }
            catch (Exception ex)
            {
                EnqueueMain(() =>
                {
                    UpnpStatus = $"Détection réseau: {ex.Message}";
                });
            }
        }

        public void Connect(string targetArg)
        {
            Disconnect();
            string host = "127.0.0.1";
            int port = 7777;

            if (!string.IsNullOrWhiteSpace(targetArg))
            {
                string trimmed = targetArg.Trim();
                // Clean common copy/paste mistakes
                trimmed = trimmed.Replace("http://", "").Replace("https://", "").TrimEnd('/');

                int colon = trimmed.LastIndexOf(':');
                if (colon > 0 && int.TryParse(trimmed.Substring(colon + 1), out int parsedPort) && parsedPort > 0 && parsedPort < 65536)
                {
                    host = trimmed.Substring(0, colon).Trim();
                    port = parsedPort;
                }
                else
                {
                    host = trimmed;
                }

                // 0.0.0.0 is never a connectable target; treat as localhost if entered
                if (host == "0.0.0.0" || host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
                {
                    host = "127.0.0.1";
                }
            }

            IsHost = false;
            _running = true;
            SessionAddress = $"{host}:{port}";
            SetStatus($"Connexion à {SessionAddress}...");

            _workerThread = new Thread(() => ClientLoop(host, port))
            {
                IsBackground = true,
                Name = "COTLOnlineCoop-TcpClient"
            };
            _workerThread.Start();
        }

        private void HostLoop()
        {
            while (_running)
            {
                try
                {
                    TcpClient incoming = _listener.AcceptTcpClient();
                    if (!_running)
                    {
                        incoming.Close();
                        break;
                    }

                    ConfigureClient(incoming);
                    _client = incoming;
                    _stream = incoming.GetStream();
                    string ep = incoming.Client.RemoteEndPoint?.ToString() ?? "Client";
                    RemotePlayerName = ep;
                    IsConnected = true;

                    EnqueueMain(() =>
                    {
                        SetStatus($"Client connecté ({ep})");
                        OnPeerConnected?.Invoke();
                    });

                    ReadLoop(_stream);

                    // Peer disconnected, clean up client and keep listening for reconnect
                    CloseClientOnly();
                    if (_running)
                    {
                        EnqueueMain(() =>
                        {
                            SetStatus($"Client déconnecté. En attente sur le port {_listeningPort}...");
                            OnPeerDisconnected?.Invoke("Client déconnecté");
                        });
                    }
                }
                catch (SocketException)
                {
                    if (!_running) break;
                    Thread.Sleep(200);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (_running)
                    {
                        Plugin.Log.LogWarning($"[TcpTransport] HostLoop error: {ex.Message}");
                        Thread.Sleep(250);
                    }
                }
            }
        }

        private void ClientLoop(string host, int port)
        {
            try
            {
                TcpClient client = new TcpClient(AddressFamily.InterNetwork);
                IAsyncResult ar = client.BeginConnect(host, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(8)))
                {
                    client.Close();
                    throw new TimeoutException($"Impossible de joindre {host}:{port} (délai 8s — vérifiez l'IP, le pare-feu Windows, ou utilisez Steam P2P / Radmin VPN).");
                }
                client.EndConnect(ar);

                if (!_running)
                {
                    client.Close();
                    return;
                }

                ConfigureClient(client);
                _client = client;
                _stream = client.GetStream();
                RemotePlayerName = $"{host}:{port}";
                IsConnected = true;

                EnqueueMain(() =>
                {
                    SetStatus($"Connecté à {host}:{port}");
                    OnPeerConnected?.Invoke();
                });

                ReadLoop(_stream);
            }
            catch (SocketException sex)
            {
                if (_running)
                {
                    string reason = sex.SocketErrorCode switch
                    {
                        SocketError.ConnectionRefused => $"Connexion refusée par {host}:{port} (l'hôte n'écoute pas ou le port est bloqué).",
                        SocketError.TimedOut => $"Délai dépassé vers {host}:{port} (pare-feu ou port non ouvert sur la box).",
                        SocketError.HostNotFound => $"Adresse introuvable : {host}",
                        _ => $"{sex.SocketErrorCode}: {sex.Message}"
                    };
                    EnqueueMain(() =>
                    {
                        SetStatus($"Erreur connexion : {reason}");
                        OnPeerDisconnected?.Invoke(reason);
                    });
                }
            }
            catch (Exception ex)
            {
                if (_running)
                {
                    string reason = ex.Message;
                    EnqueueMain(() =>
                    {
                        SetStatus($"Erreur connexion : {reason}");
                        OnPeerDisconnected?.Invoke(reason);
                    });
                }
            }
            finally
            {
                bool wasConnected = IsConnected;
                CloseClientOnly();
                if (_running && wasConnected)
                {
                    _running = false;
                    EnqueueMain(() =>
                    {
                        SetStatus("Déconnecté de l'hôte");
                        OnPeerDisconnected?.Invoke("Connexion fermée");
                    });
                }
                else
                {
                    _running = false;
                }
            }
        }

        private static void ConfigureClient(TcpClient client)
        {
            client.NoDelay = true;
            client.ReceiveBufferSize = 256 * 1024;
            client.SendBufferSize = 256 * 1024;
        }

        private void ReadLoop(NetworkStream stream)
        {
            byte[] header = new byte[4];
            while (_running && IsConnected)
            {
                if (!ReadExact(stream, header, 4))
                    break;

                int length = BitConverter.ToInt32(header, 0);
                if (length <= 0 || length > MaxPacketSize)
                {
                    Plugin.Log.LogWarning($"[TcpTransport] Invalid packet length: {length}");
                    break;
                }

                byte[] payload = new byte[length];
                if (!ReadExact(stream, payload, length))
                    break;

                _incomingPackets.Enqueue(payload);
            }
        }

        private static bool ReadExact(NetworkStream stream, byte[] buffer, int count)
        {
            int offset = 0;
            while (offset < count)
            {
                int read;
                try
                {
                    read = stream.Read(buffer, offset, count - offset);
                }
                catch
                {
                    return false;
                }

                if (read <= 0)
                    return false;

                offset += read;
            }
            return true;
        }

        public void Send(byte[] payload, bool reliable = true)
        {
            if (!IsConnected || payload == null || payload.Length == 0)
                return;

            NetworkStream stream = _stream;
            if (stream == null)
                return;

            lock (_sendLock)
            {
                try
                {
                    byte[] lengthPrefix = BitConverter.GetBytes(payload.Length);
                    stream.Write(lengthPrefix, 0, 4);
                    stream.Write(payload, 0, payload.Length);
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"[TcpTransport] Send error: {ex.Message}");
                    CloseClientOnly();
                }
            }
        }

        public void Poll()
        {
            while (_mainThreadEvents.TryDequeue(out Action evt))
            {
                try { evt?.Invoke(); }
                catch (Exception ex) { Plugin.Log.LogError($"[TcpTransport] Event error: {ex}"); }
            }

            while (_incomingPackets.TryDequeue(out byte[] packet))
            {
                try { OnPacketReceived?.Invoke(packet); }
                catch (Exception ex) { Plugin.Log.LogError($"[TcpTransport] Packet handler error: {ex}"); }
            }
        }

        private void CloseClientOnly()
        {
            IsConnected = false;
            try { _stream?.Close(); } catch { }
            try { _client?.Close(); } catch { }
            _stream = null;
            _client = null;
        }

        public void Disconnect()
        {
            bool wasActive = _running || IsConnected || _listener != null;
            _running = false;
            CloseClientOnly();
            try { _listener?.Stop(); } catch { }
            _listener = null;

            if (!string.IsNullOrEmpty(_upnpControlUrl))
            {
                string ctrl = _upnpControlUrl;
                string svc = _upnpServiceType;
                int p = _listeningPort;
                _upnpControlUrl = null;
                _upnpServiceType = null;
                ThreadPool.QueueUserWorkItem(_ => NetworkHelper.TryCloseUpnpTcpPort(ctrl, svc, p));
            }

            while (_incomingPackets.TryDequeue(out _)) { }
            while (_mainThreadEvents.TryDequeue(out _)) { }

            SessionAddress = "";
            PublicAddress = "";
            LanAddress = "";
            UpnpStatus = "";
            UpnpSucceeded = false;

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
        }

        private void EnqueueMain(Action action) => _mainThreadEvents.Enqueue(action);

        private void SetStatus(string text)
        {
            StatusText = text;
            OnStatusChanged?.Invoke(text);
        }
    }
}
