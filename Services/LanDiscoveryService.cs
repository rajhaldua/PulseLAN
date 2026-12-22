using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Pulse.Models;

namespace Pulse.Services;

public sealed class LanDiscoveryService : IDisposable
{
    public const int DiscoveryPort = 47821;

    private readonly LocalIdentity _identity;
    private readonly Func<AdminPolicy> _getPolicy;
    private readonly NetworkPolicyEngine _policyEngine;
    private readonly CancellationTokenSource _cts = new();

    private UdpClient? _udpClient;

    public event Action<PeerDevice>? PeerDiscovered;
    public event Action<string>? PeerExpired;

    private readonly Dictionary<string, DateTime> _seenPeers = new(StringComparer.OrdinalIgnoreCase);

    public LanDiscoveryService(
        LocalIdentity identity,
        Func<AdminPolicy> getPolicy,
        NetworkPolicyEngine policyEngine)
    {
        _identity = identity;
        _getPolicy = getPolicy;
        _policyEngine = policyEngine;
    }

    public void Start()
    {
        try
        {
            _udpClient = new UdpClient();
            _udpClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _udpClient.EnableBroadcast = true;
            _udpClient.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));

            _ = Task.Run(() => ListenLoopAsync(_cts.Token));
            _ = Task.Run(() => BroadcastLoopAsync(_cts.Token));
        }
        catch
        {
            // UDP discovery unavailable; user can still connect via direct IP:Port
        }
    }

    public async Task BroadcastOnceAsync()
    {
        if (_udpClient is null) return;

        var policy = _getPolicy();
        if (policy.DisableDiscoveryBroadcast) return;

        var snapshot = _policyEngine.GetCurrentSnapshot(policy);
        var beacon = new DiscoveryBeacon
        {
            PulseId = _identity.PulseId,
            Hostname = _identity.DisplayName,
            IpAddress = snapshot.LocalIp,
            SubnetCidr = snapshot.SubnetCidr,
            TcpPort = _identity.TcpPort,
            IsLocked = snapshot.IsBlocked
        };

        var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(beacon));
        var broadcastEndpoint = new IPEndPoint(IPAddress.Broadcast, DiscoveryPort);

        try
        {
            await _udpClient.SendAsync(payload, payload.Length, broadcastEndpoint);
        }
        catch
        {
            // Ignore transient network send errors
        }
    }

    private async Task BroadcastLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await BroadcastOnceAsync();
            PruneStalePeers();

            try
            {
                await Task.Delay(2500, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        if (_udpClient is null) return;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await _udpClient.ReceiveAsync(ct);
                var json = Encoding.UTF8.GetString(result.Buffer);
                var beacon = JsonSerializer.Deserialize<DiscoveryBeacon>(json);
                if (beacon is null || beacon.Type != "PULSE_BEACON") continue;
                if (string.IsNullOrWhiteSpace(beacon.PulseId)) continue;
                if (string.Equals(beacon.PulseId, _identity.PulseId, StringComparison.OrdinalIgnoreCase)) continue;

                var ip = !string.IsNullOrWhiteSpace(beacon.IpAddress) && beacon.IpAddress != "127.0.0.1"
                    ? beacon.IpAddress
                    : result.RemoteEndPoint.Address.ToString();

                var peer = new PeerDevice
                {
                    PulseId = beacon.PulseId.ToUpperInvariant(),
                    Hostname = string.IsNullOrWhiteSpace(beacon.Hostname) ? ip : beacon.Hostname,
                    IpAddress = ip,
                    SubnetCidr = beacon.SubnetCidr,
                    TcpPort = beacon.TcpPort > 0 ? beacon.TcpPort : 47822,
                    IsLockedByAdmin = beacon.IsLocked,
                    LastSeenUtc = DateTime.UtcNow
                };

                lock (_seenPeers)
                {
                    _seenPeers[peer.PulseId] = DateTime.UtcNow;
                }

                PeerDiscovered?.Invoke(peer);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Skip malformed packets
            }
        }
    }

    private void PruneStalePeers()
    {
        List<string> expired = new();
        var cutoff = DateTime.UtcNow.AddSeconds(-14);

        lock (_seenPeers)
        {
            foreach (var kv in _seenPeers)
            {
                if (kv.Value < cutoff) expired.Add(kv.Key);
            }
            foreach (var id in expired) _seenPeers.Remove(id);
        }

        foreach (var id in expired)
        {
            PeerExpired?.Invoke(id);
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _udpClient?.Close(); } catch { }
        _udpClient?.Dispose();
        _cts.Dispose();
    }
}
