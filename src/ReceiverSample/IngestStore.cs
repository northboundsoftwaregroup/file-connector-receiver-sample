using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace FileConnector.ReceiverSample;

public enum AcceptOutcome
{
    /// <summary>First time this (account, delivery ID) was seen; stored and queued.</summary>
    Accepted,
    /// <summary>A retry of a delivery already stored with the same bytes and name.</summary>
    Duplicate,
    /// <summary>The delivery ID was already used with different bytes, length or name.</summary>
    Conflict,
}

public sealed record Receipt(string DeliveryId, string Sha256, long Length, string SourceName, bool Deduplicated);

public sealed record AcceptResult(AcceptOutcome Outcome, Receipt? Receipt);

/// <summary>
/// Durable acceptance on the local file system, with no third-party dependencies.
///
/// Each accepted delivery is one directory, accounts/{account}/{deliveryId}/, holding the
/// payload, the retained receipt and a pending downstream job. The directory is fully written and
/// flushed under tmp/ first and then published with a single same-volume rename, so a delivery
/// is either completely stored or not stored at all, and the directory name is the
/// deduplication key.
///
/// This gives process-crash recovery. It is not a power-loss or multi-server guarantee: for
/// those, use your database (see docs/DEDUPLICATION.md for the transactional pattern).
/// </summary>
public sealed partial class IngestStore
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly string _accounts;
    private readonly string _tmp;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex AccountIdPattern();

    public IngestStore(IOptions<ReceiverOptions> options)
    {
        var root = Path.GetFullPath(options.Value.StoreDirectory);
        _accounts = Path.Combine(root, "accounts");
        _tmp = Path.Combine(root, "tmp");
        foreach (var account in options.Value.Accounts)
        {
            if (!AccountIdPattern().IsMatch(account.AccountId))
            {
                throw new InvalidOperationException("Receiver account IDs must match [A-Za-z0-9_-]{1,64}.");
            }
        }
    }

    public void Initialize()
    {
        Directory.CreateDirectory(_accounts);
        Directory.CreateDirectory(_tmp);
        // Anything left in tmp/ was never published, so it was never acknowledged: safe to discard.
        foreach (var leftover in Directory.EnumerateDirectories(_tmp))
        {
            Directory.Delete(leftover, recursive: true);
        }
    }

    public async Task<AcceptResult> AcceptAsync(
        string accountId, string deliveryId, string sha256, long length, string sourceName,
        byte[] payload, CancellationToken cancellationToken)
    {
        // accountId comes from configuration (validated above) and deliveryId is a canonical
        // UUID, so both are safe path segments. The sender's file name is never used as a path.
        var final = Path.Combine(_accounts, accountId, deliveryId);

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            if (Directory.Exists(final))
            {
                return Compare(ReadReceipt(final), sha256, length, sourceName);
            }

            var receipt = new Receipt(deliveryId, sha256, length, sourceName, Deduplicated: false);
            var staging = Path.Combine(_tmp, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            WriteDurably(Path.Combine(staging, "payload.bin"), payload);
            WriteDurably(Path.Combine(staging, "receipt.json"), JsonSerializer.SerializeToUtf8Bytes(receipt, Json));
            WriteDurably(Path.Combine(staging, "downstream.json"),
                JsonSerializer.SerializeToUtf8Bytes(new { kind = "process-import", state = "pending" }, Json));

            Directory.CreateDirectory(Path.GetDirectoryName(final)!);
            try
            {
                Directory.Move(staging, final); // the commit point
            }
            catch (IOException) when (Directory.Exists(final))
            {
                // Another process published the same identity first: keep theirs, compare.
                Directory.Delete(staging, recursive: true);
                return Compare(ReadReceipt(final), sha256, length, sourceName);
            }

            return new AcceptResult(AcceptOutcome.Accepted, receipt);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Stored deliveries and pending downstream jobs for one account.</summary>
    public (long Deliveries, long PendingJobs) Counts(string accountId) =>
        CountIn(Path.Combine(_accounts, accountId));

    /// <summary>Counts across all accounts, for the optional local /stats route.</summary>
    public (long Deliveries, long PendingJobs) TotalCounts()
    {
        long deliveries = 0, pending = 0;
        foreach (var account in Directory.EnumerateDirectories(_accounts))
        {
            var (d, p) = CountIn(account);
            deliveries += d;
            pending += p;
        }
        return (deliveries, pending);
    }

    private static (long Deliveries, long PendingJobs) CountIn(string accountDirectory)
    {
        if (!Directory.Exists(accountDirectory)) return (0, 0);
        long deliveries = 0, pending = 0;
        foreach (var delivery in Directory.EnumerateDirectories(accountDirectory))
        {
            deliveries++;
            var job = Path.Combine(delivery, "downstream.json");
            if (File.Exists(job) && File.ReadAllText(job).Contains("\"pending\"", StringComparison.Ordinal)) pending++;
        }
        return (deliveries, pending);
    }

    private static void WriteDurably(string path, byte[] bytes)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    private static Receipt ReadReceipt(string directory) =>
        JsonSerializer.Deserialize<Receipt>(File.ReadAllBytes(Path.Combine(directory, "receipt.json")), Json)
        ?? throw new IOException("Stored receipt is unreadable.");

    private static AcceptResult Compare(Receipt stored, string sha256, long length, string sourceName)
    {
        // Ordinal, case-sensitive comparison: the sender compares the receipt exactly.
        var same = stored.Sha256 == sha256 && stored.Length == length && stored.SourceName == sourceName;
        return same
            ? new AcceptResult(AcceptOutcome.Duplicate, stored with { Deduplicated = true })
            : new AcceptResult(AcceptOutcome.Conflict, null);
    }
}
