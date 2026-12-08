using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace COTLOnlineCoop.Updater
{
    public enum UpdateState
    {
        Idle,
        Checking,
        UpToDate,
        UpdateAvailable,
        Downloading,
        InstalledRestartRequired,
        Error
    }

    /// <summary>
    /// Checks GitHub Releases for Tannenovitch13/CultOfTheLamb-OnlineCoop, downloads the latest
    /// ModOnly ZIP archive, extracts COTLOnlineCoop.dll, and safely swaps it on Windows NTFS
    /// (renaming the currently loaded DLL to .old so the new version activates on next launch).
    /// </summary>
    public sealed class AutoUpdater
    {
        public const string GitHubRepo = "Tannenovitch13/CultOfTheLamb-OnlineCoop";
        private const string LatestReleaseApiUrl = "https://api.github.com/repos/" + GitHubRepo + "/releases/latest";

        public static AutoUpdater Instance { get; } = new AutoUpdater();

        public UpdateState State { get; private set; } = UpdateState.Idle;
        public string LatestVersion { get; private set; } = "";
        public string DownloadUrl { get; private set; } = "";
        public string ReleasePageUrl { get; private set; } = "https://github.com/" + GitHubRepo + "/releases/latest";
        public string StatusMessage { get; private set; } = "";

        private volatile bool _busy;

        /// <summary>
        /// Cleans up leftover .old DLL from a previous auto-update on startup.
        /// </summary>
        public void CleanupPreviousBackup()
        {
            try
            {
                string dllPath = GetPluginDllPath();
                if (string.IsNullOrEmpty(dllPath)) return;
                string oldPath = dllPath + ".old";
                if (File.Exists(oldPath))
                {
                    File.Delete(oldPath);
                    Plugin.Log?.LogInfo("[AutoUpdater] Ancienne version (.old) nettoyée.");
                }
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[AutoUpdater] Cleanup warning: {ex.Message}");
            }
        }

        public void CheckForUpdatesAsync(bool autoInstall)
        {
            if (_busy) return;
            _busy = true;
            State = UpdateState.Checking;
            StatusMessage = "Vérification des mises à jour sur GitHub...";

            var thread = new Thread(() => CheckWorker(autoInstall))
            {
                IsBackground = true,
                Name = "COTLOnlineCoop-AutoUpdater"
            };
            thread.Start();
        }

        public void DownloadAndInstallAsync()
        {
            if (_busy || string.IsNullOrEmpty(DownloadUrl)) return;
            _busy = true;
            State = UpdateState.Downloading;
            StatusMessage = $"Téléchargement de la v{LatestVersion}...";

            var thread = new Thread(DownloadWorker)
            {
                IsBackground = true,
                Name = "COTLOnlineCoop-AutoUpdaterDL"
            };
            thread.Start();
        }

        private void CheckWorker(bool autoInstall)
        {
            try
            {
                EnableTls12();
                string json = HttpGetString(LatestReleaseApiUrl, timeoutMs: 7000);
                if (string.IsNullOrEmpty(json))
                {
                    SetError("Réponse vide de GitHub.");
                    return;
                }

                string tagName = ExtractJsonString(json, "tag_name");
                string htmlUrl = ExtractJsonString(json, "html_url");
                if (!string.IsNullOrEmpty(htmlUrl))
                    ReleasePageUrl = htmlUrl;

                if (string.IsNullOrEmpty(tagName))
                {
                    SetError("Impossible de lire la version sur GitHub.");
                    return;
                }

                string cleanRemote = tagName.Trim().TrimStart('v', 'V');
                LatestVersion = cleanRemote;

                if (!TryParseVersion(cleanRemote, out Version remoteVer) ||
                    !TryParseVersion(Plugin.PluginVersion, out Version localVer))
                {
                    SetError($"Format de version invalide ({cleanRemote}).");
                    return;
                }

                if (remoteVer <= localVer)
                {
                    State = UpdateState.UpToDate;
                    StatusMessage = $"À jour (v{Plugin.PluginVersion})";
                    Plugin.Log?.LogInfo($"[AutoUpdater] Mod à jour (locale v{Plugin.PluginVersion}, GitHub v{cleanRemote}).");
                    _busy = false;
                    return;
                }

                // Find ModOnly.zip asset download URL (fallback to Complete.zip or direct .dll)
                string assetUrl = FindBestAssetUrl(json);
                if (string.IsNullOrEmpty(assetUrl))
                {
                    State = UpdateState.UpdateAvailable;
                    StatusMessage = $"Nouvelle version v{cleanRemote} disponible sur GitHub !";
                    _busy = false;
                    return;
                }

                DownloadUrl = assetUrl;
                State = UpdateState.UpdateAvailable;
                StatusMessage = $"Nouvelle version v{cleanRemote} disponible !";
                Plugin.Log?.LogInfo($"[AutoUpdater] Mise à jour trouvée : v{Plugin.PluginVersion} -> v{cleanRemote} ({assetUrl})");

                if (autoInstall)
                {
                    State = UpdateState.Downloading;
                    StatusMessage = $"Téléchargement auto de v{cleanRemote}...";
                    DownloadAndReplaceInternal();
                }
                else
                {
                    _busy = false;
                }
            }
            catch (Exception ex)
            {
                SetError($"Vérification impossible : {ex.Message}");
            }
        }

        private void DownloadWorker()
        {
            try
            {
                EnableTls12();
                DownloadAndReplaceInternal();
            }
            catch (Exception ex)
            {
                SetError($"Échec téléchargement : {ex.Message}");
            }
        }

        private void DownloadAndReplaceInternal()
        {
            try
            {
                byte[] downloaded = HttpGetBytes(DownloadUrl, timeoutMs: 25000);
                if (downloaded == null || downloaded.Length < 4096)
                {
                    SetError("Archive téléchargée invalide ou trop petite.");
                    return;
                }

                byte[] newDllBytes;
                if (DownloadUrl.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    newDllBytes = downloaded;
                }
                else
                {
                    newDllBytes = ExtractDllFromZip(downloaded, "COTLOnlineCoop.dll");
                }

                if (newDllBytes == null || newDllBytes.Length < 10240 || newDllBytes[0] != (byte)'M' || newDllBytes[1] != (byte)'Z')
                {
                    SetError("COTLOnlineCoop.dll introuvable ou corrompu dans la release.");
                    return;
                }

                string dllPath = GetPluginDllPath();
                if (string.IsNullOrEmpty(dllPath))
                {
                    SetError("Chemin du plugin introuvable.");
                    return;
                }

                string dir = Path.GetDirectoryName(dllPath);
                string tempPath = Path.Combine(dir, "COTLOnlineCoop.dll.new");
                string oldPath = dllPath + ".old";

                // 1. Write new DLL to temp file first
                File.WriteAllBytes(tempPath, newDllBytes);

                // 2. Remove stale .old if possible
                if (File.Exists(oldPath))
                {
                    try { File.Delete(oldPath); } catch { }
                }

                // 3. On Windows NTFS, a loaded DLL can be renamed while running, freeing the original filename
                if (File.Exists(dllPath))
                {
                    File.Move(dllPath, oldPath);
                }

                // 4. Move new DLL into final slot
                File.Move(tempPath, dllPath);

                State = UpdateState.InstalledRestartRequired;
                StatusMessage = $"v{LatestVersion} installée ! Relancez le jeu pour l'activer.";
                Plugin.Log?.LogInfo($"[AutoUpdater] Mise à jour v{LatestVersion} installée avec succès dans {dllPath}. Relancez le jeu.");
            }
            catch (Exception ex)
            {
                SetError($"Erreur installation : {ex.Message}");
            }
            finally
            {
                _busy = false;
            }
        }

        public static byte[] ExtractDllFromZip(byte[] zipBytes, string targetFileName)
        {
            using var ms = new MemoryStream(zipBytes);
            using var archive = new ZipArchive(ms, ZipArchiveMode.Read);
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                if (entry.Name.Equals(targetFileName, StringComparison.OrdinalIgnoreCase))
                {
                    using Stream es = entry.Open();
                    using var outMs = new MemoryStream();
                    es.CopyTo(outMs);
                    return outMs.ToArray();
                }
            }
            return null;
        }

        private static string FindBestAssetUrl(string releaseJson)
        {
            // Match all "browser_download_url": "https://..."
            MatchCollection matches = Regex.Matches(releaseJson, "\"browser_download_url\"\\s*:\\s*\"([^\"]+)\"");
            string modOnly = null;
            string directDll = null;
            string completeZip = null;

            foreach (Match m in matches)
            {
                string url = m.Groups[1].Value.Replace("\\/", "/");
                if (url.IndexOf("ModOnly", StringComparison.OrdinalIgnoreCase) >= 0 && url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    modOnly = url;
                else if (url.EndsWith("COTLOnlineCoop.dll", StringComparison.OrdinalIgnoreCase))
                    directDll = url;
                else if (url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && completeZip == null)
                    completeZip = url;
            }

            return modOnly ?? directDll ?? completeZip;
        }

        private static string ExtractJsonString(string json, string key)
        {
            Match m = Regex.Match(json, $"\"{Regex.Escape(key)}\"\\s*:\\s*\"([^\"]+)\"");
            return m.Success ? m.Groups[1].Value.Replace("\\/", "/") : "";
        }

        private static bool TryParseVersion(string str, out Version ver)
        {
            // Strip any -beta/-rc suffix
            int dash = str.IndexOf('-');
            if (dash > 0) str = str.Substring(0, dash);
            return Version.TryParse(str, out ver);
        }

        private static string GetPluginDllPath()
        {
            try
            {
                string loc = Assembly.GetExecutingAssembly().Location;
                if (!string.IsNullOrEmpty(loc))
                    return loc;
            }
            catch { }
            return "";
        }

        private static void EnableTls12()
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            }
            catch { }
        }

        private static string HttpGetString(string url, int timeoutMs)
        {
            byte[] bytes = HttpGetBytes(url, timeoutMs);
            return bytes != null ? Encoding.UTF8.GetString(bytes) : "";
        }

        private static byte[] HttpGetBytes(string url, int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.AllowAutoRedirect = true;
            req.UserAgent = $"COTLOnlineCoop/{Plugin.PluginVersion}";
            req.Accept = "application/vnd.github+json, application/octet-stream, */*";

            using var resp = (HttpWebResponse)req.GetResponse();
            using Stream stream = resp.GetResponseStream();
            if (stream == null) return null;
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }

        private void SetError(string msg)
        {
            State = UpdateState.Error;
            StatusMessage = msg;
            Plugin.Log?.LogWarning($"[AutoUpdater] {msg}");
            _busy = false;
        }
    }
}
