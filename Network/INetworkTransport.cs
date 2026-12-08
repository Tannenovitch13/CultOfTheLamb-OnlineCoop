using System;

namespace COTLOnlineCoop.Network
{
    public enum TransportKind
    {
        SteamP2P,
        DirectTcp
    }

    public interface INetworkTransport : IDisposable
    {
        TransportKind Kind { get; }
        bool IsActive { get; }
        bool IsConnected { get; }
        bool IsHost { get; }
        string StatusText { get; }
        string SessionAddress { get; }
        string RemotePlayerName { get; }

        event Action OnPeerConnected;
        event Action<string> OnPeerDisconnected;
        event Action<byte[]> OnPacketReceived;
        event Action<string> OnStatusChanged;

        void StartHost(string hostArg);
        void Connect(string targetArg);
        void Send(byte[] payload, bool reliable = true);
        void Poll();
        void Disconnect();
    }
}
