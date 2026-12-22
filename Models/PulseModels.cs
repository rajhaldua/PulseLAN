using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace Pulse.Models;

public sealed class LocalIdentity
{
    public string PulseId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = Environment.MachineName;
    public string DownloadDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Downloads",
        "Pulse Received");
    public bool AutoAcceptTrusted { get; set; } = false;
    public int TcpPort { get; set; } = 47822;
}

public sealed class PeerDevice : INotifyPropertyChanged
{
    private string _pulseId = string.Empty;
    private string _hostname = string.Empty;
    private string _ipAddress = string.Empty;
    private string _subnetCidr = string.Empty;
    private int _tcpPort = 47822;
    private bool _isLockedByAdmin;
    private bool _isSelected;
    private DateTime _lastSeenUtc = DateTime.UtcNow;

    public string PulseId
    {
        get => _pulseId;
        set => SetField(ref _pulseId, value);
    }

    public string Hostname
    {
        get => _hostname;
        set => SetField(ref _hostname, value);
    }

    public string IpAddress
    {
        get => _ipAddress;
        set => SetField(ref _ipAddress, value);
    }

    public string SubnetCidr
    {
        get => _subnetCidr;
        set => SetField(ref _subnetCidr, value);
    }

    public int TcpPort
    {
        get => _tcpPort;
        set => SetField(ref _tcpPort, value);
    }

    public bool IsLockedByAdmin
    {
        get => _isLockedByAdmin;
        set
        {
            if (SetField(ref _isLockedByAdmin, value))
            {
                OnPropertyChanged(nameof(StatusLabel));
            }
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetField(ref _isSelected, value);
    }

    public DateTime LastSeenUtc
    {
        get => _lastSeenUtc;
        set => SetField(ref _lastSeenUtc, value);
    }

    public string EndpointLabel => $"{IpAddress}:{TcpPort}";
    public string StatusLabel => IsLockedByAdmin ? "Locked" : "Ready";

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class DiscoveryBeacon
{
    public string Type { get; set; } = "PULSE_BEACON";
    public string PulseId { get; set; } = string.Empty;
    public string Hostname { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public string SubnetCidr { get; set; } = string.Empty;
    public int TcpPort { get; set; } = 47822;
    public bool IsLocked { get; set; }
    public string Version { get; set; } = "1.0.0";
}

public sealed class TransferHeader
{
    public string TransferId { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string SenderPulseId { get; set; } = string.Empty;
    public string SenderName { get; set; } = string.Empty;
    public string TargetPulseId { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public long FileSize { get; set; }
    public string Sha256 { get; set; } = string.Empty;
}

public sealed class TransferResponse
{
    public bool Accepted { get; set; }
    public string Reason { get; set; } = string.Empty;
}

public enum TransferDirection
{
    Send,
    Receive
}

public enum TransferStatus
{
    PendingApproval,
    Transferring,
    Completed,
    Declined,
    Blocked,
    Failed,
    Cancelled
}

public sealed class TransferItem : INotifyPropertyChanged
{
    private double _progressPercent;
    private string _speedLabel = "—";
    private TransferStatus _status = TransferStatus.Transferring;
    private string _statusMessage = "Starting...";

    public string TransferId { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public long FileSize { get; set; }
    public string PeerId { get; set; } = string.Empty;
    public string PeerName { get; set; } = string.Empty;
    public string SavedPath { get; set; } = string.Empty;
    public TransferDirection Direction { get; set; }
    public DateTime Timestamp { get; set; } = DateTime.Now;

    public double ProgressPercent
    {
        get => _progressPercent;
        set => SetField(ref _progressPercent, value);
    }

    public string SpeedLabel
    {
        get => _speedLabel;
        set => SetField(ref _speedLabel, value);
    }

    public TransferStatus Status
    {
        get => _status;
        set
        {
            if (SetField(ref _status, value))
            {
                OnPropertyChanged(nameof(IsActive));
            }
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set => SetField(ref _statusMessage, value);
    }

    public bool IsActive => Status == TransferStatus.Transferring || Status == TransferStatus.PendingApproval;
    public string DirectionLabel => Direction == TransferDirection.Send ? "SENT" : "RECV";
    public string FileSizeLabel => FormatBytes(FileSize);
    public string TimeLabel => Timestamp.ToString("HH:mm");

    public static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = Math.Max(0, bytes);
        int idx = 0;
        while (value >= 1024 && idx < units.Length - 1)
        {
            value /= 1024;
            idx++;
        }
        return idx == 0 ? $"{value:0} {units[idx]}" : $"{value:0.0} {units[idx]}";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class IncomingOffer
{
    public TransferHeader Header { get; init; } = new();
    public string RemoteIp { get; init; } = string.Empty;
    public TaskCompletionSource<bool> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public enum NetworkPolicyMode
{
    Open,
    Blocklist,
    Allowlist
}

public sealed class NetworkRule
{
    public string Label { get; set; } = string.Empty;
    public string Cidr { get; set; } = string.Empty;
    public bool IsAllow { get; set; } = false; // true = Allow, false = Block
}

public sealed class AdminPolicy
{
    public bool GlobalLockEnabled { get; set; }
    public bool DisableSending { get; set; }
    public bool DisableReceiving { get; set; }
    public bool DisableDiscoveryBroadcast { get; set; }
    public NetworkPolicyMode PolicyMode { get; set; } = NetworkPolicyMode.Open;
    public List<NetworkRule> NetworkRules { get; set; } = new();
    public List<string> SubnetRules { get; set; } = new();
    public List<string> SsidRules { get; set; } = new();
    public List<string> AllowedPeerIds { get; set; } = new();
    public List<string> BlockedPeerIds { get; set; } = new();
    public List<string> BlockedExtensions { get; set; } = new() { ".exe", ".bat", ".ps1", ".cmd" };
    public int MaxFileSizeMb { get; set; } = 0; // 0 = unlimited
    public string? AdminPinSaltBase64 { get; set; }
    public string? AdminPinHashBase64 { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    [JsonIgnore]
    public bool HasAdminPin => !string.IsNullOrEmpty(AdminPinHashBase64) && !string.IsNullOrEmpty(AdminPinSaltBase64);
}

public sealed class NetworkSnapshot
{
    public string LocalIp { get; set; } = "127.0.0.1";
    public string SubnetCidr { get; set; } = "127.0.0.0/8";
    public string InterfaceName { get; set; } = "Local Loopback";
    public string WifiSsid { get; set; } = "Not connected / Wired";
    public bool IsBlocked { get; set; }
    public string BlockReason { get; set; } = string.Empty;
}

public sealed class AuditLogEntry
{
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string Category { get; set; } = "SYSTEM";
    public string Message { get; set; } = string.Empty;
    public bool IsAlert { get; set; }
    public string TimeLabel => Timestamp.ToString("HH:mm:ss");
}
