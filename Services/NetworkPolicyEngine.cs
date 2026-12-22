using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Pulse.Models;

namespace Pulse.Services;

public sealed class NetworkPolicyEngine
{
    private string _cachedSsid = "Not connected / Wired";
    private DateTime _ssidCachedAtUtc = DateTime.MinValue;

    public NetworkSnapshot GetCurrentSnapshot(AdminPolicy policy)
    {
        var snapshot = new NetworkSnapshot();

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                var ipProps = ni.GetIPProperties();
                var unicast = ipProps.UnicastAddresses
                    .FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(u.Address));

                if (unicast is null) continue;

                snapshot.LocalIp = unicast.Address.ToString();
                snapshot.InterfaceName = ni.Name;
                int prefix = unicast.PrefixLength > 0 ? unicast.PrefixLength : GetPrefixLength(unicast.IPv4Mask);
                snapshot.SubnetCidr = ComputeNetworkCidr(unicast.Address, prefix);
                break;
            }
        }
        catch
        {
            snapshot.LocalIp = "127.0.0.1";
            snapshot.SubnetCidr = "127.0.0.0/8";
        }

        snapshot.WifiSsid = GetWifiSsidCached();

        var (blocked, reason) = EvaluateNetworkLock(policy, snapshot.LocalIp, snapshot.WifiSsid);
        snapshot.IsBlocked = blocked;
        snapshot.BlockReason = reason;
        return snapshot;
    }

    public (bool IsBlocked, string Reason) EvaluateNetworkLock(AdminPolicy policy, string ipAddress, string? ssid)
    {
        if (policy.GlobalLockEnabled)
            return (true, "Global Admin Lock is enabled on this network.");

        // Evaluate structured NetworkRules (Allow / Block) first
        if (policy.NetworkRules is { Count: > 0 })
        {
            var matchedBlock = policy.NetworkRules.FirstOrDefault(r => !r.IsAllow && MatchesAnySubnetRule(ipAddress, new[] { r.Cidr }));
            if (matchedBlock is not null)
                return (true, $"Blocked by rule \"{matchedBlock.Label}\" ({matchedBlock.Cidr}).");

            var allowRules = policy.NetworkRules.Where(r => r.IsAllow).ToList();
            if (allowRules.Count > 0 && policy.PolicyMode == NetworkPolicyMode.Allowlist)
            {
                bool allowed = allowRules.Any(r => MatchesAnySubnetRule(ipAddress, new[] { r.Cidr }));
                if (!allowed)
                    return (true, $"Current network ({ipAddress}) is not on the admin Allow list.");
            }
        }

        bool subnetMatches = MatchesAnySubnetRule(ipAddress, policy.SubnetRules);
        bool ssidMatches = !string.IsNullOrWhiteSpace(ssid)
                           && policy.SsidRules.Any(r =>
                               !string.IsNullOrWhiteSpace(r) &&
                               string.Equals(r.Trim(), ssid.Trim(), StringComparison.OrdinalIgnoreCase));

        switch (policy.PolicyMode)
        {
            case NetworkPolicyMode.Blocklist:
                if (subnetMatches)
                    return (true, $"Subnet or IP ({ipAddress}) is blocked by company admin policy.");
                if (ssidMatches)
                    return (true, $"Wi-Fi network \"{ssid}\" is blocked by company admin policy.");
                break;

            case NetworkPolicyMode.Allowlist:
                if (policy.SubnetRules.Count > 0 || policy.SsidRules.Count > 0)
                {
                    if (!subnetMatches && !ssidMatches)
                        return (true, $"Current network ({ipAddress}) is not on the admin allowlist.");
                }
                break;
        }

        return (false, string.Empty);
    }

    public (bool Allowed, string Reason) EvaluateOutgoingFile(AdminPolicy policy, string filePath, string targetIp)
    {
        var snapshot = GetCurrentSnapshot(policy);
        if (snapshot.IsBlocked) return (false, snapshot.BlockReason);
        if (policy.DisableSending) return (false, "Sending is disabled by company admin policy.");

        var (targetBlocked, targetReason) = EvaluateNetworkLock(policy, targetIp, snapshot.WifiSsid);
        if (targetBlocked)
        {
            bool isLoopback = IPAddress.TryParse(targetIp, out var parsedIp) && IPAddress.IsLoopback(parsedIp);
            if (!isLoopback)
                return (false, targetReason);
        }

        var fileInfo = new FileInfo(filePath);
        if (!fileInfo.Exists) return (false, "File no longer exists.");

        if (policy.MaxFileSizeMb > 0 && fileInfo.Length > (long)policy.MaxFileSizeMb * 1024 * 1024)
            return (false, $"File exceeds admin limit of {policy.MaxFileSizeMb} MB.");

        string ext = fileInfo.Extension.ToLowerInvariant();
        if (!string.IsNullOrEmpty(ext) && policy.BlockedExtensions.Any(e =>
                string.Equals(NormalizeExtension(e), ext, StringComparison.OrdinalIgnoreCase)))
        {
            return (false, $"File type \"{ext}\" is blocked by admin policy.");
        }

        return (true, string.Empty);
    }

    public (bool Allowed, string Reason) EvaluateIncomingFile(AdminPolicy policy, TransferHeader header, string remoteIp)
    {
        var snapshot = GetCurrentSnapshot(policy);
        if (snapshot.IsBlocked) return (false, snapshot.BlockReason);
        if (policy.DisableReceiving) return (false, "Receiving is disabled by company admin policy.");

        var (remoteBlocked, remoteReason) = EvaluateNetworkLock(policy, remoteIp, snapshot.WifiSsid);
        if (remoteBlocked) return (false, remoteReason);

        if (policy.BlockedPeerIds is { Count: > 0 } &&
            policy.BlockedPeerIds.Any(id => string.Equals(id, header.SenderPulseId, StringComparison.OrdinalIgnoreCase)))
        {
            return (false, $"Device ID {header.SenderPulseId} is blocked by admin policy.");
        }

        if (policy.AllowedPeerIds is { Count: > 0 } &&
            !policy.AllowedPeerIds.Any(id => string.Equals(id, header.SenderPulseId, StringComparison.OrdinalIgnoreCase)))
        {
            return (false, $"Device ID {header.SenderPulseId} is not in the admin allowlist.");
        }

        if (policy.MaxFileSizeMb > 0 && header.FileSize > (long)policy.MaxFileSizeMb * 1024 * 1024)
            return (false, $"File exceeds receiver limit of {policy.MaxFileSizeMb} MB.");

        string ext = Path.GetExtension(header.FileName).ToLowerInvariant();
        if (!string.IsNullOrEmpty(ext) && policy.BlockedExtensions.Any(e =>
                string.Equals(NormalizeExtension(e), ext, StringComparison.OrdinalIgnoreCase)))
        {
            return (false, $"File type \"{ext}\" is blocked by receiver policy.");
        }

        return (true, string.Empty);
    }

    public static bool IsValidRule(string rule)
    {
        var trimmed = rule.Trim();
        if (string.IsNullOrEmpty(trimmed)) return false;

        if (trimmed.Contains('/'))
        {
            var parts = trimmed.Split('/');
            return parts.Length == 2
                   && IPAddress.TryParse(parts[0], out var ip)
                   && ip.AddressFamily == AddressFamily.InterNetwork
                   && int.TryParse(parts[1], out int prefix)
                   && prefix >= 0 && prefix <= 32;
        }

        return IPAddress.TryParse(trimmed, out var single) && single.AddressFamily == AddressFamily.InterNetwork;
    }

    public static bool MatchesAnySubnetRule(string ipString, IEnumerable<string> rules)
    {
        if (!IPAddress.TryParse(ipString, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            return false;

        uint target = IpToUInt32(ip);

        foreach (var raw in rules)
        {
            var rule = raw.Trim();
            if (string.IsNullOrEmpty(rule)) continue;

            if (rule.Contains('/'))
            {
                var parts = rule.Split('/');
                if (parts.Length != 2) continue;
                if (!IPAddress.TryParse(parts[0], out var netIp) || netIp.AddressFamily != AddressFamily.InterNetwork) continue;
                if (!int.TryParse(parts[1], out int prefix) || prefix < 0 || prefix > 32) continue;

                uint mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
                if ((target & mask) == (IpToUInt32(netIp) & mask))
                    return true;
            }
            else if (IPAddress.TryParse(rule, out var single) && single.AddressFamily == AddressFamily.InterNetwork)
            {
                if (IpToUInt32(single) == target)
                    return true;
            }
        }

        return false;
    }

    public static string NormalizeExtension(string ext)
    {
        var trimmed = ext.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(trimmed)) return string.Empty;
        return trimmed.StartsWith('.') ? trimmed : "." + trimmed;
    }

    private string GetWifiSsidCached()
    {
        if ((DateTime.UtcNow - _ssidCachedAtUtc).TotalSeconds < 15)
            return _cachedSsid;

        _ssidCachedAtUtc = DateTime.UtcNow;
        try
        {
            var psi = new ProcessStartInfo("netsh", "wlan show interfaces")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return _cachedSsid;
            if (!proc.WaitForExit(1500))
            {
                proc.Kill(true);
                return _cachedSsid;
            }

            string output = proc.StandardOutput.ReadToEnd();
            var match = Regex.Match(output, @"^\s*SSID\s*:\s*(.+)$", RegexOptions.Multiline);
            _cachedSsid = match.Success ? match.Groups[1].Value.Trim() : "Not connected / Wired";
        }
        catch
        {
            _cachedSsid = "Not connected / Wired";
        }

        return _cachedSsid;
    }

    private static string ComputeNetworkCidr(IPAddress ip, int prefix)
    {
        uint addr = IpToUInt32(ip);
        uint mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
        uint net = addr & mask;
        var netBytes = BitConverter.GetBytes(net);
        if (BitConverter.IsLittleEndian) Array.Reverse(netBytes);
        return $"{new IPAddress(netBytes)}/{prefix}";
    }

    private static int GetPrefixLength(IPAddress? mask)
    {
        if (mask is null) return 24;
        uint m = IpToUInt32(mask);
        int bits = 0;
        for (int i = 31; i >= 0; i--)
        {
            if (((m >> i) & 1) == 1) bits++;
            else break;
        }
        return bits;
    }

    private static uint IpToUInt32(IPAddress ip)
    {
        var bytes = ip.GetAddressBytes();
        if (BitConverter.IsLittleEndian) Array.Reverse(bytes);
        return BitConverter.ToUInt32(bytes, 0);
    }
}
