using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Lagrange.Core.Common;
using Lagrange.Core.Internal.Network;
using Lagrange.Core.Internal.Logic;

namespace Lagrange.Core.Internal.Context;

internal class SocketContext : IClientListener, IDisposable
{
    private const string Tag = nameof(SocketContext);
    
    public uint HeaderSize => 4;
    
    public bool Connected => _client.Connected;
    
    private readonly ClientListener _client;
    
    private readonly BotConfig _config;
    
    private readonly BotContext _context;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    
    public SocketContext(BotContext context)
    {
        _client = new CallbackClientListener(this);
        _config = context.Config;
        _context = context;
    }

    public uint GetPacketLength(ReadOnlySpan<byte> header) => BinaryPrimitives.ReadUInt32BigEndian(header);

    public void OnRecvPacket(ReadOnlySpan<byte> packet) => _context.PacketContext.DispatchPacket(packet);

    public void OnDisconnect()
    {
        _context.PacketContext.StopRawRequests();
        _context.EventContext.GetLogic<WtExchangeLogic>().TransportDisconnected();
    }

    public void OnSocketError(Exception e, ReadOnlyMemory<byte> data)
    {
        _context.PacketContext.StopRawRequests();
    }
    
    public async Task<bool> Connect()
    {
        if (_client.Connected) return true;
        
        var servers = await ResolveDns();
        if (_config.GetOptimumServer) await SortServers(servers);
        bool connected = await _client.Connect(servers[0]);
        
        if (connected) _context.LogInfo(Tag, "Connected to the server {0}", servers[0]);
        else _context.LogError(Tag, "Failed to connect to the server {0}", null,servers[0]);
        
        return connected;
    }
    
    public void Disconnect() => _client.Disconnect();
    
    public async ValueTask<int> Send(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default)
    {
        await _sendGate.WaitAsync(cancellationToken);
        try
        {
            int offset = 0;
            while (offset < packet.Length)
            {
                int sent = await _client.Send(packet[offset..], cancellationToken: cancellationToken);
                if (sent <= 0) throw new IOException("SSO_SOCKET_SEND_FAILED");
                offset += sent;
            }
            return offset;
        }
        finally { _sendGate.Release(); }
    }
    
    private async Task SortServers(string[] servers)
    {
        using var ping = new Ping();
        var sorted = new List<(long, string)>(servers.Length);
        
        foreach (var server in servers)
        {
            var latency = await ping.SendPingAsync(server, 1000);
            if (latency.Status == IPStatus.Success)
            {
                sorted.Add((latency.RoundtripTime, server));
                _context.LogDebug(Tag, "Server: {0} Latency: {1}ms", server, latency.RoundtripTime);
            }
        }
        
        sorted.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        for (int i = 0; i < sorted.Count; i++) servers[i] = sorted[i].Item2;
    }
    
    private async Task<string[]> ResolveDns()
    {
        string host = _config.UseIPv6Network ? "msfwifiv6.3g.qq.com" : "msfwifi.3g.qq.com";
        var entry = await Dns.GetHostEntryAsync(host, _config.UseIPv6Network ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork);
        var result = new string[entry.AddressList.Length];

        for (int i = 0; i < entry.AddressList.Length; i++) result[i] = entry.AddressList[i].ToString();

        return result;
    }
    
    public void Dispose()
    {
        _client.Disconnect();
    }
}
