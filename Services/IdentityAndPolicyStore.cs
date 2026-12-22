using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pulse.Models;

namespace Pulse.Services;

public sealed class IdentityAndPolicyStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private static readonly char[] IdChars = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ".ToCharArray();

    private readonly string _dataDir;
    private readonly string _identityPath;
    private readonly string _policyPath;
    private readonly string _auditPath;

    public IdentityAndPolicyStore()
    {
        _dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Pulse");
        Directory.CreateDirectory(_dataDir);
        _identityPath = Path.Combine(_dataDir, "identity.json");
        _policyPath = Path.Combine(_dataDir, "policy.json");
        _auditPath = Path.Combine(_dataDir, "audit.json");
    }

    public static string GeneratePulseId()
    {
        Span<byte> bytes = stackalloc byte[6];
        RandomNumberGenerator.Fill(bytes);
        var chars = new char[6];
        for (int i = 0; i < 6; i++)
            chars[i] = IdChars[bytes[i] % IdChars.Length];
        return new string(chars);
    }

    public LocalIdentity LoadOrCreateIdentity()
    {
        if (File.Exists(_identityPath))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<LocalIdentity>(File.ReadAllText(_identityPath), JsonOptions);
                if (loaded is not null && !string.IsNullOrWhiteSpace(loaded.PulseId))
                {
                    if (string.IsNullOrWhiteSpace(loaded.DownloadDirectory))
                    {
                        loaded.DownloadDirectory = Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                            "Downloads",
                            "Pulse Received");
                    }
                    Directory.CreateDirectory(loaded.DownloadDirectory);
                    return loaded;
                }
            }
            catch
            {
                // Fall through and recreate cleanly
            }
        }

        var identity = new LocalIdentity
        {
            PulseId = GeneratePulseId(),
            DisplayName = Environment.MachineName
        };
        Directory.CreateDirectory(identity.DownloadDirectory);
        SaveIdentity(identity);
        return identity;
    }

    public void SaveIdentity(LocalIdentity identity)
    {
        File.WriteAllText(_identityPath, JsonSerializer.Serialize(identity, JsonOptions));
    }

    public AdminPolicy LoadOrCreatePolicy()
    {
        if (File.Exists(_policyPath))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<AdminPolicy>(File.ReadAllText(_policyPath), JsonOptions);
                if (loaded is not null)
                {
                    loaded.SubnetRules ??= new();
                    loaded.SsidRules ??= new();
                    loaded.BlockedExtensions ??= new();
                    return loaded;
                }
            }
            catch
            {
                // Fall through to default
            }
        }

        var policy = new AdminPolicy();
        SavePolicy(policy);
        return policy;
    }

    public void SavePolicy(AdminPolicy policy)
    {
        policy.UpdatedAtUtc = DateTime.UtcNow;
        File.WriteAllText(_policyPath, JsonSerializer.Serialize(policy, JsonOptions));
    }

    public List<AuditLogEntry> LoadAuditLog()
    {
        if (!File.Exists(_auditPath)) return new();
        try
        {
            return JsonSerializer.Deserialize<List<AuditLogEntry>>(File.ReadAllText(_auditPath), JsonOptions) ?? new();
        }
        catch
        {
            return new();
        }
    }

    public void SaveAuditLog(IEnumerable<AuditLogEntry> entries)
    {
        try
        {
            var trimmed = entries.Take(120).ToList();
            File.WriteAllText(_auditPath, JsonSerializer.Serialize(trimmed, JsonOptions));
        }
        catch
        {
            // Ignore transient audit persistence errors
        }
    }

    public static void SetAdminPin(AdminPolicy policy, string pin)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] hash = HashPin(pin, salt);
        policy.AdminPinSaltBase64 = Convert.ToBase64String(salt);
        policy.AdminPinHashBase64 = Convert.ToBase64String(hash);
    }

    public static bool VerifyAdminPin(AdminPolicy policy, string pin)
    {
        if (!policy.HasAdminPin) return true;
        try
        {
            byte[] salt = Convert.FromBase64String(policy.AdminPinSaltBase64!);
            byte[] expected = Convert.FromBase64String(policy.AdminPinHashBase64!);
            byte[] actual = HashPin(pin, salt);
            return CryptographicOperations.FixedTimeEquals(expected, actual);
        }
        catch
        {
            return false;
        }
    }

    private static byte[] HashPin(string pin, byte[] salt)
    {
        return Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(pin),
            salt,
            100_000,
            HashAlgorithmName.SHA256,
            32);
    }
}
