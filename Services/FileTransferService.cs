using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pulse.Models;

namespace Pulse.Services;

public sealed class FileTransferService : IDisposable
{
    private const int BufferSize = 64 * 1024;

    private readonly LocalIdentity _identity;
    private readonly Func<AdminPolicy> _getPolicy;
    private readonly NetworkPolicyEngine _policyEngine;
    private readonly CancellationTokenSource _cts = new();

    private TcpListener? _listener;
    private Task? _acceptLoop;

    public int ListeningPort { get; private set; }

    public event Action<IncomingOffer>? IncomingOfferReceived;
    public event Action<TransferItem>? TransferCreated;
    public event Action<TransferItem>? TransferUpdated;
    public event Action<string, string, bool>? AuditEvent;

    public FileTransferService(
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
        int preferred = _identity.TcpPort > 0 ? _identity.TcpPort : 47822;
        for (int offset = 0; offset < 10; offset++)
        {
            try
            {
                int port = preferred + offset;
                _listener = new TcpListener(IPAddress.Any, port);
                _listener.Start();
                ListeningPort = port;
                _identity.TcpPort = port;
                _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
                AuditEvent?.Invoke("SYSTEM", $"Transfer listener ready on TCP :{port}", false);
                return;
            }
            catch
            {
                // Try next port
            }
        }
        AuditEvent?.Invoke("ERROR", "Unable to bind TCP transfer port (47822–47831).", true);
    }

    public async Task<TransferItem> SendFileAsync(
        string filePath,
        string targetIp,
        int targetPort,
        string targetPulseId,
        string targetName,
        CancellationToken ct = default)
    {
        var fileInfo = new FileInfo(filePath);
        var item = new TransferItem
        {
            TransferId = Guid.NewGuid().ToString("N")[..12],
            FileName = fileInfo.Exists ? fileInfo.Name : Path.GetFileName(filePath),
            FileSize = fileInfo.Exists ? fileInfo.Length : 0,
            PeerId = targetPulseId,
            PeerName = string.IsNullOrWhiteSpace(targetName) ? targetIp : targetName,
            Direction = TransferDirection.Send,
            Status = TransferStatus.Transferring,
            StatusMessage = "Checking admin policy..."
        };

        TransferCreated?.Invoke(item);

        var policy = _getPolicy();
        var (allowed, reason) = _policyEngine.EvaluateOutgoingFile(policy, filePath, targetIp);
        if (!allowed)
        {
            item.Status = TransferStatus.Blocked;
            item.StatusMessage = reason;
            TransferUpdated?.Invoke(item);
            AuditEvent?.Invoke("BLOCKED", $"Send blocked ({item.FileName}): {reason}", true);
            return item;
        }

        try
        {
            item.StatusMessage = "Computing SHA-256...";
            TransferUpdated?.Invoke(item);
            string hash = await ComputeSha256Async(filePath, ct);

            item.StatusMessage = $"Connecting to {targetPulseId}...";
            TransferUpdated?.Invoke(item);

            using var client = new TcpClient();
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(8));
            await client.ConnectAsync(targetIp, targetPort, connectCts.Token);

            using var stream = client.GetStream();
            var header = new TransferHeader
            {
                TransferId = item.TransferId,
                SenderPulseId = _identity.PulseId,
                SenderName = _identity.DisplayName,
                TargetPulseId = targetPulseId,
                FileName = fileInfo.Name,
                FileSize = fileInfo.Length,
                Sha256 = hash
            };

            await WriteJsonFrameAsync(stream, header, ct);
            item.StatusMessage = "Waiting for recipient approval...";
            TransferUpdated?.Invoke(item);

            var response = await ReadJsonFrameAsync<TransferResponse>(stream, ct);
            if (response is null || !response.Accepted)
            {
                bool blocked = response?.Reason?.Contains("blocked", StringComparison.OrdinalIgnoreCase) == true
                               || response?.Reason?.Contains("disabled", StringComparison.OrdinalIgnoreCase) == true;
                item.Status = blocked ? TransferStatus.Blocked : TransferStatus.Declined;
                item.StatusMessage = string.IsNullOrWhiteSpace(response?.Reason) ? "Declined by recipient." : response.Reason;
                TransferUpdated?.Invoke(item);
                AuditEvent?.Invoke(blocked ? "BLOCKED" : "DECLINED", $"{item.FileName} → {targetPulseId}: {item.StatusMessage}", blocked);
                return item;
            }

            item.StatusMessage = "Sending...";
            TransferUpdated?.Invoke(item);

            await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, true);
            byte[] buffer = new byte[BufferSize];
            long totalSent = 0;
            var sw = Stopwatch.StartNew();
            var lastUi = TimeSpan.Zero;

            int read;
            while ((read = await fs.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
            {
                await stream.WriteAsync(buffer.AsMemory(0, read), ct);
                totalSent += read;

                if (sw.Elapsed - lastUi >= TimeSpan.FromMilliseconds(100) || totalSent == fileInfo.Length)
                {
                    lastUi = sw.Elapsed;
                    double pct = fileInfo.Length == 0 ? 100 : (double)totalSent / fileInfo.Length * 100;
                    double mbps = sw.Elapsed.TotalSeconds > 0.05 ? totalSent / (1024.0 * 1024.0) / sw.Elapsed.TotalSeconds : 0;
                    item.ProgressPercent = pct;
                    item.SpeedLabel = $"{mbps:0.0} MB/s";
                    item.StatusMessage = $"{TransferItem.FormatBytes(totalSent)} / {TransferItem.FormatBytes(fileInfo.Length)}";
                    TransferUpdated?.Invoke(item);
                }
            }

            await stream.FlushAsync(ct);

            var ack = await ReadJsonFrameAsync<TransferResponse>(stream, ct);
            if (ack is { Accepted: true })
            {
                item.ProgressPercent = 100;
                item.Status = TransferStatus.Completed;
                item.StatusMessage = "Sent · SHA-256 verified";
                AuditEvent?.Invoke("SENT", $"{item.FileName} ({item.FileSizeLabel}) → {targetPulseId}", false);
            }
            else
            {
                item.Status = TransferStatus.Failed;
                item.StatusMessage = ack?.Reason ?? "Integrity check failed.";
                AuditEvent?.Invoke("ERROR", $"Send failed ({item.FileName}): {item.StatusMessage}", true);
            }

            TransferUpdated?.Invoke(item);
        }
        catch (OperationCanceledException)
        {
            item.Status = TransferStatus.Cancelled;
            item.StatusMessage = "Cancelled";
            TransferUpdated?.Invoke(item);
        }
        catch (Exception ex)
        {
            item.Status = TransferStatus.Failed;
            item.StatusMessage = ex.Message;
            TransferUpdated?.Invoke(item);
            AuditEvent?.Invoke("ERROR", $"Send failed ({item.FileName}): {ex.Message}", true);
        }

        return item;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        if (_listener is null) return;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleIncomingClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Keep listening
            }
        }
    }

    private async Task HandleIncomingClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";
            try
            {
                using var stream = client.GetStream();
                var header = await ReadJsonFrameAsync<TransferHeader>(stream, ct);
                if (header is null || string.IsNullOrWhiteSpace(header.FileName))
                    return;

                var policy = _getPolicy();
                var (allowed, reason) = _policyEngine.EvaluateIncomingFile(policy, header, remoteIp);
                if (!allowed)
                {
                    await WriteJsonFrameAsync(stream, new TransferResponse { Accepted = false, Reason = reason }, ct);
                    AuditEvent?.Invoke("BLOCKED", $"Incoming from {header.SenderPulseId} ({remoteIp}) blocked: {reason}", true);
                    return;
                }

                bool accepted;
                if (_identity.AutoAcceptTrusted)
                {
                    accepted = true;
                }
                else
                {
                    var offer = new IncomingOffer { Header = header, RemoteIp = remoteIp };
                    IncomingOfferReceived?.Invoke(offer);

                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));
                    try
                    {
                        accepted = await offer.Decision.Task.WaitAsync(timeoutCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        accepted = false;
                    }
                }

                if (!accepted)
                {
                    await WriteJsonFrameAsync(stream, new TransferResponse { Accepted = false, Reason = "Declined by recipient." }, ct);
                    AuditEvent?.Invoke("DECLINED", $"Declined {header.FileName} from {header.SenderPulseId}", false);
                    return;
                }

                await WriteJsonFrameAsync(stream, new TransferResponse { Accepted = true, Reason = "Accepted" }, ct);

                Directory.CreateDirectory(_identity.DownloadDirectory);
                string safeName = SanitizeFileName(header.FileName);
                string destPath = GetUniquePath(Path.Combine(_identity.DownloadDirectory, safeName));

                var item = new TransferItem
                {
                    TransferId = header.TransferId,
                    FileName = safeName,
                    FileSize = header.FileSize,
                    PeerId = header.SenderPulseId,
                    PeerName = header.SenderName,
                    SavedPath = destPath,
                    Direction = TransferDirection.Receive,
                    Status = TransferStatus.Transferring,
                    StatusMessage = "Receiving..."
                };
                TransferCreated?.Invoke(item);

                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using (var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, true))
                {
                    byte[] buffer = new byte[BufferSize];
                    long remaining = header.FileSize;
                    long received = 0;
                    var sw = Stopwatch.StartNew();
                    var lastUi = TimeSpan.Zero;

                    while (remaining > 0)
                    {
                        int toRead = (int)Math.Min(buffer.Length, remaining);
                        int read = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct);
                        if (read == 0) break;

                        await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                        sha.AppendData(buffer, 0, read);
                        remaining -= read;
                        received += read;

                        if (sw.Elapsed - lastUi >= TimeSpan.FromMilliseconds(100) || remaining == 0)
                        {
                            lastUi = sw.Elapsed;
                            double pct = header.FileSize == 0 ? 100 : (double)received / header.FileSize * 100;
                            double mbps = sw.Elapsed.TotalSeconds > 0.05 ? received / (1024.0 * 1024.0) / sw.Elapsed.TotalSeconds : 0;
                            item.ProgressPercent = pct;
                            item.SpeedLabel = $"{mbps:0.0} MB/s";
                            item.StatusMessage = $"{TransferItem.FormatBytes(received)} / {TransferItem.FormatBytes(header.FileSize)}";
                            TransferUpdated?.Invoke(item);
                        }
                    }
                }

                string computedHash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
                bool integrityOk = string.IsNullOrEmpty(header.Sha256) ||
                                   string.Equals(computedHash, header.Sha256, StringComparison.OrdinalIgnoreCase);

                if (integrityOk)
                {
                    item.ProgressPercent = 100;
                    item.Status = TransferStatus.Completed;
                    item.StatusMessage = "Saved · SHA-256 verified";
                    await WriteJsonFrameAsync(stream, new TransferResponse { Accepted = true, Reason = "Verified" }, ct);
                    AuditEvent?.Invoke("RECEIVED", $"{item.FileName} ({item.FileSizeLabel}) ← {header.SenderPulseId}", false);
                }
                else
                {
                    item.Status = TransferStatus.Failed;
                    item.StatusMessage = "SHA-256 checksum mismatch";
                    await WriteJsonFrameAsync(stream, new TransferResponse { Accepted = false, Reason = "Checksum mismatch" }, ct);
                    AuditEvent?.Invoke("ERROR", $"Checksum mismatch for {item.FileName} from {header.SenderPulseId}", true);
                }

                TransferUpdated?.Invoke(item);
            }
            catch (Exception ex)
            {
                AuditEvent?.Invoke("ERROR", $"Incoming error from {remoteIp}: {ex.Message}", true);
            }
        }
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, true);
        byte[] hash = await SHA256.HashDataAsync(fs, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static async Task WriteJsonFrameAsync<T>(NetworkStream stream, T payload, CancellationToken ct)
    {
        byte[] jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        byte[] lenBytes = BitConverter.GetBytes(IPAddress.HostToNetworkOrder(jsonBytes.Length));
        await stream.WriteAsync(lenBytes, ct);
        await stream.WriteAsync(jsonBytes, ct);
        await stream.FlushAsync(ct);
    }

    private static async Task<T?> ReadJsonFrameAsync<T>(NetworkStream stream, CancellationToken ct)
    {
        byte[] lenBytes = new byte[4];
        if (!await ReadExactAsync(stream, lenBytes, ct)) return default;
        int length = IPAddress.NetworkToHostOrder(BitConverter.ToInt32(lenBytes, 0));
        if (length <= 0 || length > 1024 * 1024) return default;

        byte[] jsonBytes = new byte[length];
        if (!await ReadExactAsync(stream, jsonBytes, ct)) return default;
        return JsonSerializer.Deserialize<T>(Encoding.UTF8.GetString(jsonBytes));
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct);
            if (read == 0) return false;
            offset += read;
        }
        return true;
    }

    private static string SanitizeFileName(string name)
    {
        var fileName = Path.GetFileName(name);
        foreach (var ch in Path.GetInvalidFileNameChars())
            fileName = fileName.Replace(ch, '_');
        return string.IsNullOrWhiteSpace(fileName) ? "pulse_file.bin" : fileName;
    }

    private static string GetUniquePath(string fullPath)
    {
        if (!File.Exists(fullPath)) return fullPath;
        string dir = Path.GetDirectoryName(fullPath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(fullPath);
        string ext = Path.GetExtension(fullPath);
        int i = 1;
        while (true)
        {
            string candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
            i++;
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener?.Stop(); } catch { }
        _cts.Dispose();
    }
}
