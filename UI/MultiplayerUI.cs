using System;
using COTLOnlineCoop.Network;
using COTLOnlineCoop.Sync;
using COTLOnlineCoop.Updater;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace COTLOnlineCoop.UI
{
    public sealed class MultiplayerUI : MonoBehaviour
    {
        private bool _menuOpen;
        private Rect _windowRect = new Rect(40f, 25f, 510f, 725f);
        private Vector2 _logScroll = Vector2.zero;
        private Vector2 _lobbyScroll = Vector2.zero;

        private string _steamLobbyInput = "";
        private string _tcpPortInput = "7777";
        private string _tcpTargetInput = "127.0.0.1:7777";
        private string _chatInput = "";

        private GUIStyle _windowStyle;
        private GUIStyle _headerStyle;
        private GUIStyle _badgeStyle;
        private GUIStyle _boxStyle;
        private Texture2D _bgTex;
        private Texture2D _boxTex;
        private Texture2D _badgeTex;
        private bool _stylesInit;
        private float _nextInjectorScanTime;

        private void Update()
        {
            KeyCode toggleKey = Plugin.ToggleMenuKey != null ? Plugin.ToggleMenuKey.Value : KeyCode.F8;
            if (UnityEngine.Input.GetKeyDown(toggleKey))
            {
                _menuOpen = !_menuOpen;
                if (_menuOpen)
                {
                    Cursor.visible = true;
                    Cursor.lockState = CursorLockMode.None;
                    MultiplayerManager.Instance?.RefreshDiscoveredLobbies();
                    Plugin.RefreshInjectorConflictCheck();
                }
            }

            if (!Plugin.WeModDetected && Time.realtimeSinceStartup >= _nextInjectorScanTime)
            {
                _nextInjectorScanTime = Time.realtimeSinceStartup + 10f;
                Plugin.RefreshInjectorConflictCheck();
            }

            if (MultiplayerManager.Instance != null)
            {
                MultiplayerManager.Instance.IsOverlayBlockingGameplay = _menuOpen;
            }
        }

        private void InitStyles()
        {
            if (_stylesInit && _bgTex != null && _boxTex != null && _badgeTex != null) return;
            _stylesInit = true;

            _bgTex = MakeTex(2, 2, new Color(0.09f, 0.07f, 0.09f, 0.94f));
            _boxTex = MakeTex(2, 2, new Color(0.15f, 0.11f, 0.14f, 0.90f));
            _badgeTex = MakeTex(2, 2, new Color(0.10f, 0.06f, 0.08f, 0.80f));

            _windowStyle = new GUIStyle(GUI.skin.window)
            {
                fontSize = 14,
                fontStyle = FontStyle.Bold,
                normal = { background = _bgTex, textColor = new Color(0.95f, 0.80f, 0.45f) },
                onNormal = { background = _bgTex, textColor = new Color(0.95f, 0.80f, 0.45f) }
            };

            _headerStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 13,
                fontStyle = FontStyle.Bold,
                normal = { textColor = new Color(0.95f, 0.78f, 0.42f) }
            };

            _boxStyle = new GUIStyle(GUI.skin.box)
            {
                normal = { background = _boxTex, textColor = Color.white },
                padding = new RectOffset(8, 8, 6, 6)
            };

            _badgeStyle = new GUIStyle(GUI.skin.box)
            {
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft,
                normal = { background = _badgeTex, textColor = new Color(0.95f, 0.85f, 0.65f) },
                padding = new RectOffset(8, 8, 4, 4)
            };
        }

        private static Texture2D MakeTex(int width, int height, Color col)
        {
            var pix = new Color[width * height];
            for (int i = 0; i < pix.Length; i++) pix[i] = col;
            var result = new Texture2D(width, height);
            result.hideFlags = HideFlags.HideAndDontSave;
            result.SetPixels(pix);
            result.Apply();
            return result;
        }

        private void OnGUI()
        {
            var mgr = MultiplayerManager.Instance;
            if (mgr == null) return;

            InitStyles();

            // Always show compact top-left badge
            string keyName = Plugin.ToggleMenuKey != null ? Plugin.ToggleMenuKey.Value.ToString() : "F8";
            string badgeText;
            if (mgr.IsConnectedSession)
            {
                string roleLabel = mgr.Role == NetRole.Host ? "Hôte (Agneau)" : "Client (Chèvre)";
                badgeText = $"Co-op En Ligne | {roleLabel} | {mgr.RemoteName} | {mgr.PingMs} ms | [{keyName}]";
            }
            else if (mgr.IsSessionActive)
            {
                badgeText = $"Co-op En Ligne | {mgr.LastStatus} | [{keyName}]";
            }
            else
            {
                badgeText = $"Co-op En Ligne v{Plugin.PluginVersion} [{keyName}]";
                int openLobbies = mgr.Discovery != null ? mgr.Discovery.OpenLobbyCount : 0;
                if (openLobbies > 0)
                {
                    badgeText += openLobbies == 1
                        ? " | 1 salon détecté !"
                        : $" | {openLobbies} salons détectés !";
                }
                else if (mgr.AutoJoinDiscoveredLobby)
                {
                    badgeText += " | Auto-Join actif...";
                }
            }

            var updater = AutoUpdater.Instance;
            if (updater.State == UpdateState.InstalledRestartRequired)
            {
                badgeText += $" | MAJ v{updater.LatestVersion} prête (relancer)";
            }
            else if (updater.State == UpdateState.UpdateAvailable)
            {
                badgeText += $" | MAJ v{updater.LatestVersion} dispo !";
            }

            if (Plugin.WeModDetected)
            {
                badgeText += " | ! WeMod détecté (risque crash)";
            }

            GUI.Box(new Rect(10f, 10f, Mathf.Min(720f, badgeText.Length * 7.6f + 24f), 26f), badgeText, _badgeStyle);

            if (!_menuOpen)
                return;

            _windowRect = GUI.Window(
                1313140,
                _windowRect,
                DrawWindow,
                $"Cult of the Lamb — Co-op En Ligne v{Plugin.PluginVersion}",
                _windowStyle);
        }

        private void DrawWindow(int id)
        {
            var mgr = MultiplayerManager.Instance;

            GUILayout.Space(4);

            if (Plugin.WeModDetected)
            {
                GUILayout.BeginVertical(_boxStyle);
                Color prevCol = GUI.color;
                GUI.color = new Color(1f, 0.35f, 0.35f);
                GUILayout.Label("ALERTE COMPATIBILITÉ : WeMod est injecté dans le jeu !");
                GUI.color = new Color(1f, 0.78f, 0.55f);
                GUILayout.Label("WeMod modifie la mémoire JIT en conflit avec BepInEx/Harmony (crash 0xc0000005). Fermez WeMod puis relancez Cult of the Lamb.");
                GUI.color = prevCol;
                GUILayout.EndVertical();
                GUILayout.Space(4);
            }

            // Transport selector
            GUILayout.BeginHorizontal();
            GUI.enabled = !mgr.IsSessionActive;
            bool steamAvailable = mgr.SteamTransport != null && mgr.SteamTransport.IsSteamAvailable();
            GUI.backgroundColor = mgr.SelectedTransport == TransportKind.SteamP2P ? new Color(0.85f, 0.25f, 0.25f) : Color.gray;
            if (GUILayout.Button(steamAvailable ? "Steam P2P (Amis)" : "Steam P2P (Indispo)", GUILayout.Height(28)))
            {
                mgr.SelectedTransport = TransportKind.SteamP2P;
            }
            GUI.backgroundColor = mgr.SelectedTransport == TransportKind.DirectTcp ? new Color(0.85f, 0.25f, 0.25f) : Color.gray;
            if (GUILayout.Button("IP Directe / LAN", GUILayout.Height(28)))
            {
                mgr.SelectedTransport = TransportKind.DirectTcp;
            }
            GUI.backgroundColor = Color.white;
            GUI.enabled = true;
            GUILayout.EndHorizontal();

            GUILayout.Space(6);

            // Status panel
            GUILayout.BeginVertical(_boxStyle);
            string roleStr = mgr.Role switch
            {
                NetRole.Host => "Hôte (vous jouez l'Agneau)",
                NetRole.Client => "Client (vous jouez la Chèvre)",
                _ => "Hors ligne"
            };
            GUILayout.Label($"Statut : {mgr.LastStatus}");
            GUILayout.Label($"Rôle : {roleStr}  |  Scène : {SceneManager.GetActiveScene().name}");
            if (mgr.IsConnectedSession)
            {
                GUILayout.Label($"Partenaire : {mgr.RemoteName}  |  Ping : {mgr.PingMs} ms  |  Joueurs : {PlayerFarming.playersCount}");
                if (mgr.FullSync != null)
                {
                    GUILayout.Label($"Sync — Ennemis: {mgr.FullSync.SyncedEnemiesCount} | Proj: {mgr.FullSync.SyncedProjectilesCount} | Loot: {mgr.FullSync.SyncedPickupsCount} | Adeptes: {mgr.FullSync.SyncedFollowersCount}");
                }
                var rem = mgr.InputManager.Remote;
                GUILayout.Label($"Entrées distantes : ({rem.Horizontal:F2}, {rem.Vertical:F2}) | Souris: {(rem.UsingMouse ? "Oui" : "Manette")}");
            }
            GUILayout.EndVertical();

            GUILayout.Space(6);

            if (!mgr.IsSessionActive)
            {
                DrawDisconnectedControls(mgr);
            }
            else
            {
                DrawActiveSessionControls(mgr);
            }

            GUILayout.Space(6);

            // Options
            GUILayout.BeginVertical(_boxStyle);
            GUILayout.Label("Synchronisation complète (tout activé par défaut)", _headerStyle);
            GUILayout.BeginHorizontal();
            mgr.SyncEnemies = GUILayout.Toggle(mgr.SyncEnemies, " Ennemis & Boss");
            mgr.SyncCombatAndDamage = GUILayout.Toggle(mgr.SyncCombatAndDamage, " Attaques, Sorts & Dégâts");
            GUILayout.EndHorizontal();
            GUILayout.BeginHorizontal();
            mgr.SyncProjectiles = GUILayout.Toggle(mgr.SyncProjectiles, " Projectiles");
            mgr.SyncPickups = GUILayout.Toggle(mgr.SyncPickups, " Loot & Objets");
            GUILayout.EndHorizontal();
            GUILayout.BeginHorizontal();
            mgr.SyncFollowers = GUILayout.Toggle(mgr.SyncFollowers, " Adeptes & Foi");
            mgr.SyncInteractions = GUILayout.Toggle(mgr.SyncInteractions, " Interactions & Coffres");
            GUILayout.EndHorizontal();
            mgr.IndependentCamera = GUILayout.Toggle(mgr.IndependentCamera, " Caméra indépendante sur mon personnage (recommandé en ligne)");
            GUILayout.EndVertical();

            GUILayout.Space(6);

            // Chat / Event Log
            GUILayout.BeginVertical(_boxStyle);
            GUILayout.Label("Journal & Chat", _headerStyle);
            _logScroll = GUILayout.BeginScrollView(_logScroll, GUILayout.Height(115));
            for (int i = 0; i < mgr.EventLog.Count; i++)
            {
                GUILayout.Label(mgr.EventLog[i]);
            }
            GUILayout.EndScrollView();

            GUILayout.BeginHorizontal();
            _chatInput = GUILayout.TextField(_chatInput, 140);
            if (GUILayout.Button("Envoyer", GUILayout.Width(80)))
            {
                if (!string.IsNullOrWhiteSpace(_chatInput))
                {
                    mgr.SendChat(_chatInput.Trim());
                    _chatInput = "";
                }
            }
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();

            GUILayout.Space(6);
            DrawUpdaterPanel();

            GUILayout.Space(4);
            if (GUILayout.Button("Fermer le menu (F8)", GUILayout.Height(24)))
            {
                _menuOpen = false;
            }

            GUI.DragWindow(new Rect(0, 0, 10000, 24));
        }

        private void DrawDisconnectedControls(MultiplayerManager mgr)
        {
            // Auto-Discovery panel (Steam Friends + LAN / VPN UDP)
            DrawAutoDiscoveryPanel(mgr);
            GUILayout.Space(4);

            if (mgr.SelectedTransport == TransportKind.SteamP2P)
            {
                // Host Steam
                GUILayout.BeginVertical(_boxStyle);
                GUILayout.Label("Héberger via Steam (vous = Agneau)", _headerStyle);
                if (GUILayout.Button("Créer un Lobby Steam P2P", GUILayout.Height(30)))
                {
                    mgr.StartHost(TransportKind.SteamP2P, "");
                }
                GUILayout.EndVertical();

                GUILayout.Space(4);

                // Join Steam
                GUILayout.BeginVertical(_boxStyle);
                GUILayout.Label("Rejoindre un ami Steam (vous = Chèvre)", _headerStyle);
                GUILayout.BeginHorizontal();
                GUILayout.Label("ID Lobby:", GUILayout.Width(68));
                _steamLobbyInput = GUILayout.TextField(_steamLobbyInput, 32);
                GUILayout.EndHorizontal();
                if (GUILayout.Button("Rejoindre le Lobby Steam", GUILayout.Height(28)))
                {
                    mgr.JoinGame(TransportKind.SteamP2P, _steamLobbyInput);
                }
                GUILayout.EndVertical();
            }
            else
            {
                // Host TCP
                GUILayout.BeginVertical(_boxStyle);
                GUILayout.Label("Héberger en LAN / IP Directe (vous = Agneau)", _headerStyle);
                GUILayout.BeginHorizontal();
                GUILayout.Label("Port TCP:", GUILayout.Width(68));
                _tcpPortInput = GUILayout.TextField(_tcpPortInput, 10);
                if (GUILayout.Button("Héberger", GUILayout.Width(120), GUILayout.Height(26)))
                {
                    mgr.StartHost(TransportKind.DirectTcp, _tcpPortInput);
                }
                GUILayout.EndHorizontal();
                GUILayout.EndVertical();

                GUILayout.Space(4);

                // Join TCP
                GUILayout.BeginVertical(_boxStyle);
                GUILayout.Label("Rejoindre par IP:Port (vous = Chèvre)", _headerStyle);
                GUILayout.BeginHorizontal();
                GUILayout.Label("Adresse:", GUILayout.Width(68));
                _tcpTargetInput = GUILayout.TextField(_tcpTargetInput, 64);
                if (GUILayout.Button("Rejoindre", GUILayout.Width(120), GUILayout.Height(26)))
                {
                    mgr.JoinGame(TransportKind.DirectTcp, _tcpTargetInput);
                }
                GUILayout.EndHorizontal();
                GUILayout.EndVertical();
            }
        }

        private void DrawAutoDiscoveryPanel(MultiplayerManager mgr)
        {
            GUILayout.BeginVertical(_boxStyle);
            GUILayout.BeginHorizontal();
            int count = mgr.Discovery != null ? mgr.Discovery.Lobbies.Count : 0;
            GUILayout.Label($"Salons détectés (Auto-Discovery) — {count}", _headerStyle);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Actualiser", GUILayout.Width(84), GUILayout.Height(22)))
            {
                mgr.RefreshDiscoveredLobbies();
            }
            GUILayout.EndHorizontal();

            mgr.AutoJoinDiscoveredLobby = GUILayout.Toggle(
                mgr.AutoJoinDiscoveredLobby,
                " Rejoindre automatiquement le 1er salon ouvert (Auto-Join)");

            if (mgr.Discovery == null || mgr.Discovery.Lobbies.Count == 0)
            {
                Color prev = GUI.color;
                GUI.color = new Color(0.8f, 0.8f, 0.8f);
                GUILayout.Label("Recherche auto sur Steam (Amis) & LAN / Radmin / Hamachi (UDP 17778)...");
                GUI.color = prev;
            }
            else
            {
                _lobbyScroll = GUILayout.BeginScrollView(_lobbyScroll, GUILayout.Height(Mathf.Min(100f, count * 34f + 8f)));
                for (int i = 0; i < mgr.Discovery.Lobbies.Count; i++)
                {
                    var lobby = mgr.Discovery.Lobbies[i];
                    GUILayout.BeginHorizontal();
                    string info = $"[{lobby.SourceLabel}] {lobby.HostName} — {lobby.SceneName} (v{lobby.Version})";
                    GUILayout.Label(info);
                    GUILayout.FlexibleSpace();

                    if (lobby.IsFull)
                    {
                        GUI.enabled = false;
                        GUILayout.Button("Complet (2/2)", GUILayout.Width(96), GUILayout.Height(24));
                        GUI.enabled = true;
                    }
                    else
                    {
                        GUI.backgroundColor = new Color(0.25f, 0.78f, 0.35f);
                        if (GUILayout.Button("Rejoindre", GUILayout.Width(96), GUILayout.Height(24)))
                        {
                            mgr.JoinDiscoveredLobby(lobby);
                        }
                        GUI.backgroundColor = Color.white;
                    }
                    GUILayout.EndHorizontal();
                }
                GUILayout.EndScrollView();
            }

            GUILayout.EndVertical();
        }

        private void DrawActiveSessionControls(MultiplayerManager mgr)
        {
            GUILayout.BeginVertical(_boxStyle);
            GUILayout.Label("Session active", _headerStyle);

            if (mgr.Role == NetRole.Host)
            {
                if (mgr.SelectedTransport == TransportKind.SteamP2P)
                {
                    if (!string.IsNullOrEmpty(mgr.ActiveTransport.SessionAddress))
                    {
                        GUILayout.BeginHorizontal();
                        GUILayout.Label("Lobby ID:", GUILayout.Width(82));
                        GUILayout.TextField(mgr.ActiveTransport.SessionAddress);
                        if (GUILayout.Button("Copier", GUILayout.Width(65)))
                        {
                            GUIUtility.systemCopyBuffer = mgr.ActiveTransport.SessionAddress;
                            mgr.AddLog("Lobby ID copié dans le presse-papiers !");
                        }
                        GUILayout.EndHorizontal();
                    }
                }
                else if (mgr.TcpTransport != null)
                {
                    var tcp = mgr.TcpTransport;

                    // Public Internet IP
                    GUILayout.BeginHorizontal();
                    GUILayout.Label("IP Internet:", GUILayout.Width(82));
                    string pubDisplay = !string.IsNullOrEmpty(tcp.PublicAddress) ? tcp.PublicAddress : "Détection en cours...";
                    GUILayout.TextField(pubDisplay);
                    GUI.enabled = !string.IsNullOrEmpty(tcp.PublicAddress);
                    if (GUILayout.Button("Copier", GUILayout.Width(65)))
                    {
                        GUIUtility.systemCopyBuffer = tcp.PublicAddress;
                        mgr.AddLog($"IP Internet copiée : {tcp.PublicAddress}");
                    }
                    GUI.enabled = true;
                    GUILayout.EndHorizontal();

                    // LAN / VPN IPs
                    if (tcp.DetectedAddresses != null && tcp.DetectedAddresses.Count > 0)
                    {
                        foreach (var addr in tcp.DetectedAddresses)
                        {
                            string full = $"{addr.Ip}:{tcp.ListeningPort}";
                            GUILayout.BeginHorizontal();
                            GUILayout.Label(addr.Label + ":", GUILayout.Width(115));
                            GUILayout.TextField(full);
                            if (GUILayout.Button("Copier", GUILayout.Width(65)))
                            {
                                GUIUtility.systemCopyBuffer = full;
                                mgr.AddLog($"Adresse copiée : {full}");
                            }
                            GUILayout.EndHorizontal();
                        }
                    }
                    else if (!string.IsNullOrEmpty(tcp.LanAddress))
                    {
                        GUILayout.BeginHorizontal();
                        GUILayout.Label("IP LAN:", GUILayout.Width(82));
                        GUILayout.TextField(tcp.LanAddress);
                        if (GUILayout.Button("Copier", GUILayout.Width(65)))
                        {
                            GUIUtility.systemCopyBuffer = tcp.LanAddress;
                            mgr.AddLog($"IP LAN copiée : {tcp.LanAddress}");
                        }
                        GUILayout.EndHorizontal();
                    }

                    if (!string.IsNullOrEmpty(tcp.UpnpStatus))
                    {
                        Color prev = GUI.color;
                        GUI.color = tcp.UpnpSucceeded ? new Color(0.55f, 1f, 0.6f) : new Color(1f, 0.85f, 0.45f);
                        GUILayout.Label(tcp.UpnpStatus);
                        GUI.color = prev;
                    }
                }

                GUILayout.BeginHorizontal();
                if (mgr.SelectedTransport == TransportKind.SteamP2P && mgr.SteamTransport.LobbyId.IsValid())
                {
                    if (GUILayout.Button("Inviter un ami Steam", GUILayout.Height(28)))
                    {
                        mgr.SteamTransport.OpenSteamInviteOverlay();
                    }
                }
                if (GUILayout.Button("Invoquer la Chèvre", GUILayout.Height(28)))
                {
                    mgr.SpawnGoatManually();
                }
                if (mgr.IsConnectedSession && GUILayout.Button("Resynchroniser monde", GUILayout.Height(28)))
                {
                    mgr.SendWorldSnapshot(SceneManager.GetActiveScene().name);
                }
                GUILayout.EndHorizontal();
            }
            else if (mgr.Role == NetRole.Client)
            {
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Forcer apparition Chèvre", GUILayout.Height(26)))
                {
                    mgr.EnsureGoatSpawned(playEffects: false);
                }
                if (GUILayout.Button("Resynchroniser monde", GUILayout.Height(26)))
                {
                    mgr.RequestResyncFromHost();
                }
                GUILayout.EndHorizontal();
            }

            if (GUILayout.Button("Débloquer mon personnage (Anti-Softlock / TP partenaire)", GUILayout.Height(25)))
            {
                mgr.EmergencyUnstickLocalPlayer();
            }

            GUILayout.Space(4);
            GUI.backgroundColor = new Color(0.85f, 0.22f, 0.22f);
            if (GUILayout.Button(mgr.Role == NetRole.Host ? "Arrêter l'hébergement" : "Se déconnecter", GUILayout.Height(28)))
            {
                mgr.StopSession();
            }
            GUI.backgroundColor = Color.white;
            GUILayout.EndVertical();
        }

        private void DrawUpdaterPanel()
        {
            var updater = AutoUpdater.Instance;
            GUILayout.BeginVertical(_boxStyle);

            GUILayout.BeginHorizontal();
            GUILayout.Label($"Auto-Updater (v{Plugin.PluginVersion})", _headerStyle);
            GUILayout.FlexibleSpace();
            if (Plugin.AutoInstallUpdates != null)
            {
                bool autoInst = GUILayout.Toggle(Plugin.AutoInstallUpdates.Value, " Auto-install");
                if (autoInst != Plugin.AutoInstallUpdates.Value)
                {
                    Plugin.AutoInstallUpdates.Value = autoInst;
                }
            }
            GUILayout.EndHorizontal();

            Color prevColor = GUI.color;
            if (updater.State == UpdateState.InstalledRestartRequired || updater.State == UpdateState.UpToDate)
                GUI.color = new Color(0.55f, 1f, 0.6f);
            else if (updater.State == UpdateState.UpdateAvailable || updater.State == UpdateState.Downloading)
                GUI.color = new Color(1f, 0.88f, 0.45f);
            else if (updater.State == UpdateState.Error)
                GUI.color = new Color(1f, 0.55f, 0.55f);

            string status = string.IsNullOrEmpty(updater.StatusMessage) ? "Prêt" : updater.StatusMessage;
            GUILayout.Label(status);
            GUI.color = prevColor;

            GUILayout.BeginHorizontal();
            GUI.enabled = updater.State != UpdateState.Checking && updater.State != UpdateState.Downloading;
            if (GUILayout.Button("Vérifier MAJ", GUILayout.Height(24)))
            {
                updater.CheckForUpdatesAsync(Plugin.AutoInstallUpdates != null && Plugin.AutoInstallUpdates.Value);
            }
            GUI.enabled = true;

            if (updater.State == UpdateState.UpdateAvailable && !string.IsNullOrEmpty(updater.DownloadUrl))
            {
                GUI.backgroundColor = new Color(0.25f, 0.75f, 0.35f);
                if (GUILayout.Button($"Installer v{updater.LatestVersion}", GUILayout.Height(24)))
                {
                    updater.DownloadAndInstallAsync();
                }
                GUI.backgroundColor = Color.white;
            }
            else if (updater.State == UpdateState.InstalledRestartRequired)
            {
                GUI.backgroundColor = new Color(0.25f, 0.75f, 0.35f);
                if (GUILayout.Button("Quitter pour appliquer", GUILayout.Height(24)))
                {
                    Application.Quit();
                }
                GUI.backgroundColor = Color.white;
            }

            if (GUILayout.Button("GitHub", GUILayout.Width(72), GUILayout.Height(24)))
            {
                Application.OpenURL(updater.ReleasePageUrl);
            }
            GUILayout.EndHorizontal();

            GUILayout.EndVertical();
        }
    }
}
