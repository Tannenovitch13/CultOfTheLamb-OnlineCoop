using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace COTLOnlineCoop.Network
{
    public sealed class DetectedAddress
    {
        public string Label;
        public string Ip;
    }

    public sealed class UpnpResult
    {
        public bool Success;
        public string ExternalIp;
        public string Message;
        public string ControlUrl;
        public string ServiceType;
    }

    /// <summary>
    /// Detects real connectable LAN/VPN IPv4 addresses, fetches Public IPv4,
    /// and attempts automatic UPnP IGD port forwarding on home routers/boxes.
    /// </summary>
    public static class NetworkHelper
    {
        /// <summary>
        /// Gets the primary outbound LAN IPv4 address using a non-sending UDP route lookup.
        /// </summary>
        public static string GetPrimaryLanIpv4()
        {
            try
            {
                using var socket = new System.Net.Sockets.Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                socket.Connect("8.8.8.8", 65530);
                if (socket.LocalEndPoint is IPEndPoint ep && !IPAddress.IsLoopback(ep.Address))
                {
                    return ep.Address.ToString();
                }
            }
            catch { }

            var list = GetAllConnectableIpv4();
            return list.Count > 0 ? list[0].Ip : "127.0.0.1";
        }

        /// <summary>
        /// Enumerates real LAN and VPN (Radmin, Hamachi, Tailscale, ZeroTier) IPv4 addresses.
        /// Filters out loopback, APIPA (169.254.x.x), and virtual VM/WSL/Docker switches.
        /// </summary>
        public static List<DetectedAddress> GetAllConnectableIpv4()
        {
            var results = new List<DetectedAddress>();
            var seen = new HashSet<string>();

            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up)
                        continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                        continue;

                    string nameLower = (ni.Name + " " + ni.Description).ToLowerInvariant();
                    bool isKnownVpn = nameLower.Contains("radmin") || nameLower.Contains("hamachi") ||
                                      nameLower.Contains("tailscale") || nameLower.Contains("zerotier") ||
                                      nameLower.Contains("wireguard") || nameLower.Contains("openvpn");

                    if (!isKnownVpn && (nameLower.Contains("vethernet") || nameLower.Contains("wsl") ||
                                        nameLower.Contains("hyper-v") || nameLower.Contains("docker") ||
                                        nameLower.Contains("virtualbox") || nameLower.Contains("vmware")))
                    {
                        continue;
                    }

                    IPInterfaceProperties props = ni.GetIPProperties();
                    bool hasGateway = props.GatewayAddresses != null && props.GatewayAddresses.Count > 0;

                    foreach (UnicastIPAddressInformation uni in props.UnicastAddresses)
                    {
                        if (uni.Address.AddressFamily != AddressFamily.InterNetwork)
                            continue;
                        if (IPAddress.IsLoopback(uni.Address))
                            continue;

                        string ip = uni.Address.ToString();
                        if (ip.StartsWith("169.254."))
                            continue;
                        if (!hasGateway && !isKnownVpn && !ip.StartsWith("26.") && !ip.StartsWith("25.") && !ip.StartsWith("100."))
                            continue;

                        if (seen.Add(ip))
                        {
                            string tag = isKnownVpn || ip.StartsWith("26.") || ip.StartsWith("25.") || ip.StartsWith("100.")
                                ? $"VPN ({ni.Name})"
                                : $"LAN ({ni.Name})";
                            results.Add(new DetectedAddress { Label = tag, Ip = ip });
                        }
                    }
                }
            }
            catch { }

            return results;
        }

        /// <summary>
        /// Computes directed IPv4 broadcast endpoints for all active LAN & VPN interfaces
        /// (plus 255.255.255.255) so UDP auto-discovery reaches LAN, Radmin VPN, Hamachi, etc.
        /// </summary>
        public static List<IPEndPoint> GetBroadcastEndpoints(int port)
        {
            var endpoints = new List<IPEndPoint>();
            var seen = new HashSet<string>();

            void TryAdd(IPAddress addr)
            {
                if (addr == null) return;
                string key = addr.ToString();
                if (seen.Add(key))
                {
                    endpoints.Add(new IPEndPoint(addr, port));
                }
            }

            TryAdd(IPAddress.Broadcast);

            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up)
                        continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                        continue;

                    string nameLower = (ni.Name + " " + ni.Description).ToLowerInvariant();
                    bool isKnownVpn = nameLower.Contains("radmin") || nameLower.Contains("hamachi") ||
                                      nameLower.Contains("tailscale") || nameLower.Contains("zerotier") ||
                                      nameLower.Contains("wireguard") || nameLower.Contains("openvpn");
                    if (!isKnownVpn && (nameLower.Contains("vethernet") || nameLower.Contains("wsl") ||
                                        nameLower.Contains("hyper-v") || nameLower.Contains("docker") ||
                                        nameLower.Contains("virtualbox") || nameLower.Contains("vmware")))
                    {
                        continue;
                    }

                    foreach (UnicastIPAddressInformation uni in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (uni.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(uni.Address))
                            continue;
                        if (uni.Address.ToString().StartsWith("169.254."))
                            continue;

                        try
                        {
                            byte[] ipBytes = uni.Address.GetAddressBytes();
                            byte[] maskBytes = uni.IPv4Mask?.GetAddressBytes();
                            if (ipBytes.Length == 4 && maskBytes != null && maskBytes.Length == 4)
                            {
                                byte[] bcast = new byte[4];
                                for (int i = 0; i < 4; i++)
                                {
                                    bcast[i] = (byte)(ipBytes[i] | ~maskBytes[i]);
                                }
                                TryAdd(new IPAddress(bcast));
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }

            return endpoints;
        }

        /// <summary>
        /// Fetches the host's public IPv4 address via lightweight plain-text HTTP endpoints.
        /// </summary>
        public static string FetchPublicIpv4()
        {
            string[] urls = new[]
            {
                "https://api.ipify.org",
                "https://ipv4.icanhazip.com",
                "https://checkip.amazonaws.com"
            };

            foreach (string url in urls)
            {
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create(url);
                    req.Timeout = 4000;
                    req.ReadWriteTimeout = 4000;
                    req.UserAgent = "COTLOnlineCoop";
                    using var resp = (HttpWebResponse)req.GetResponse();
                    using var stream = resp.GetResponseStream();
                    if (stream == null) continue;
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    string text = reader.ReadToEnd().Trim();
                    if (IPAddress.TryParse(text, out IPAddress parsed) && parsed.AddressFamily == AddressFamily.InterNetwork)
                    {
                        return parsed.ToString();
                    }
                }
                catch { }
            }

            return "";
        }

        /// <summary>
        /// Attempts to discover a UPnP IGD router on the local network and open TCP port forwarding.
        /// </summary>
        public static UpnpResult TryOpenUpnpTcpPort(int port, string localIp)
        {
            try
            {
                string[] searchTargets = new[]
                {
                    "urn:schemas-upnp-org:device:InternetGatewayDevice:1",
                    "urn:schemas-upnp-org:service:WANIPConnection:1",
                    "urn:schemas-upnp-org:service:WANPPPConnection:1"
                };

                string locationUrl = null;
                foreach (string st in searchTargets)
                {
                    locationUrl = DiscoverGatewayLocation(st);
                    if (!string.IsNullOrEmpty(locationUrl))
                        break;
                }

                if (string.IsNullOrEmpty(locationUrl))
                {
                    return new UpnpResult
                    {
                        Success = false,
                        Message = "UPnP non détecté sur votre box (utilisez Steam P2P, Radmin VPN, ou ouvrez le port TCP " + port + ")."
                    };
                }

                if (!TryFindControlUrl(locationUrl, out string controlUrl, out string serviceType))
                {
                    return new UpnpResult
                    {
                        Success = false,
                        Message = "Routeur UPnP trouvé mais service WANIPConnection indisponible."
                    };
                }

                // Call AddPortMapping
                string addBody =
                    $"<u:AddPortMapping xmlns:u=\"{serviceType}\">" +
                    "<NewRemoteHost></NewRemoteHost>" +
                    $"<NewExternalPort>{port}</NewExternalPort>" +
                    "<NewProtocol>TCP</NewProtocol>" +
                    $"<NewInternalPort>{port}</NewInternalPort>" +
                    $"<NewInternalClient>{localIp}</NewInternalClient>" +
                    "<NewEnabled>1</NewEnabled>" +
                    "<NewPortMappingDescription>CultOfTheLambOnlineCoop</NewPortMappingDescription>" +
                    "<NewLeaseDuration>0</NewLeaseDuration>" +
                    "</u:AddPortMapping>";

                SendSoapAction(controlUrl, serviceType, "AddPortMapping", addBody);

                // Try fetching external IP from router
                string externalIp = "";
                try
                {
                    string ipBody = $"<u:GetExternalIPAddress xmlns:u=\"{serviceType}\"></u:GetExternalIPAddress>";
                    string ipResp = SendSoapAction(controlUrl, serviceType, "GetExternalIPAddress", ipBody);
                    Match m = Regex.Match(ipResp, @"<NewExternalIPAddress>([^<]+)</NewExternalIPAddress>", RegexOptions.IgnoreCase);
                    if (m.Success && IPAddress.TryParse(m.Groups[1].Value.Trim(), out IPAddress parsed))
                    {
                        externalIp = parsed.ToString();
                    }
                }
                catch { }

                return new UpnpResult
                {
                    Success = true,
                    ExternalIp = externalIp,
                    ControlUrl = controlUrl,
                    ServiceType = serviceType,
                    Message = $"UPnP OK : Port TCP {port} ouvert automatiquement vers {localIp} !"
                };
            }
            catch (Exception ex)
            {
                return new UpnpResult
                {
                    Success = false,
                    Message = $"UPnP échoué ({ex.Message}) — utilisez Steam P2P, Radmin VPN, ou ouvrez TCP {port} sur votre box."
                };
            }
        }

        public static void TryCloseUpnpTcpPort(string controlUrl, string serviceType, int port)
        {
            if (string.IsNullOrEmpty(controlUrl) || string.IsNullOrEmpty(serviceType))
                return;

            try
            {
                string body =
                    $"<u:DeletePortMapping xmlns:u=\"{serviceType}\">" +
                    "<NewRemoteHost></NewRemoteHost>" +
                    $"<NewExternalPort>{port}</NewExternalPort>" +
                    "<NewProtocol>TCP</NewProtocol>" +
                    "</u:DeletePortMapping>";
                SendSoapAction(controlUrl, serviceType, "DeletePortMapping", body);
            }
            catch { }
        }

        private static string DiscoverGatewayLocation(string searchTarget)
        {
            try
            {
                using var udp = new UdpClient();
                udp.Client.ReceiveTimeout = 1800;
                udp.Client.SendTimeout = 1500;

                string request =
                    "M-SEARCH * HTTP/1.1\r\n" +
                    "HOST: 239.255.255.250:1900\r\n" +
                    "MAN: \"ssdp:discover\"\r\n" +
                    "MX: 2\r\n" +
                    $"ST: {searchTarget}\r\n\r\n";

                byte[] bytes = Encoding.ASCII.GetBytes(request);
                var multicastEp = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
                udp.Send(bytes, bytes.Length, multicastEp);

                IPEndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                byte[] respBytes = udp.Receive(ref remote);
                string resp = Encoding.ASCII.GetString(respBytes);
                Match m = Regex.Match(resp, @"LOCATION:\s*(\S+)", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    return m.Groups[1].Value.Trim();
                }
            }
            catch { }
            return null;
        }

        private static bool TryFindControlUrl(string descriptionUrl, out string controlUrl, out string serviceType)
        {
            controlUrl = null;
            serviceType = null;

            var req = (HttpWebRequest)WebRequest.Create(descriptionUrl);
            req.Timeout = 3000;
            using var resp = (HttpWebResponse)req.GetResponse();
            using var stream = resp.GetResponseStream();
            if (stream == null) return false;

            var doc = new XmlDocument();
            doc.Load(stream);

            XmlNodeList services = doc.GetElementsByTagName("service");
            foreach (XmlNode svc in services)
            {
                string st = svc["serviceType"]?.InnerText?.Trim() ?? "";
                string ctrl = svc["controlURL"]?.InnerText?.Trim() ?? "";
                if ((st.IndexOf("WANIPConnection", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     st.IndexOf("WANPPPConnection", StringComparison.OrdinalIgnoreCase) >= 0) &&
                    !string.IsNullOrEmpty(ctrl))
                {
                    Uri baseUri = new Uri(descriptionUrl);
                    Uri fullUri = new Uri(baseUri, ctrl);
                    controlUrl = fullUri.ToString();
                    serviceType = st;
                    return true;
                }
            }
            return false;
        }

        private static string SendSoapAction(string controlUrl, string serviceType, string action, string bodyInnerXml)
        {
            string envelope =
                "<?xml version=\"1.0\"?>" +
                "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
                "<s:Body>" + bodyInnerXml + "</s:Body>" +
                "</s:Envelope>";

            byte[] data = Encoding.UTF8.GetBytes(envelope);
            var req = (HttpWebRequest)WebRequest.Create(controlUrl);
            req.Method = "POST";
            req.Timeout = 4000;
            req.ContentType = "text/xml; charset=\"utf-8\"";
            req.Headers.Add("SOAPAction", $"\"{serviceType}#{action}\"");
            req.ContentLength = data.Length;

            using (Stream s = req.GetRequestStream())
            {
                s.Write(data, 0, data.Length);
            }

            using var resp = (HttpWebResponse)req.GetResponse();
            using var rs = resp.GetResponseStream();
            if (rs == null) return "";
            using var reader = new StreamReader(rs, Encoding.UTF8);
            return reader.ReadToEnd();
        }
    }
}
