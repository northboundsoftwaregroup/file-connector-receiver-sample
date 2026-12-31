using Microsoft.Data.Sqlite;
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
/// Durable acceptance in one SQLite transaction: the payload, its identity and a
/// pending downstream job are committed together, so a receipt is only returned
/// for something that is really stored.
/// </summary>
public sealed class IngestStore
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public IngestStore(IOptions<ReceiverOptions> options)
    {
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = options.Value.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString();
    }

    public void Initialize()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS ingest (
                account_id   TEXT    NOT NULL,
                delivery_id  TEXT    NOT NULL,
                sha256       TEXT    NOT NULL,
                length       INTEGER NOT NULL,
                source_name  TEXT    NOT NULL,
                payload      BLOB    NOT NULL,
                accepted_at  TEXT    NOT NULL,
                PRIMARY KEY (account_id, delivery_id)
            );
            CREATE TABLE IF NOT EXISTS outbox (
                account_id   TEXT NOT NULL,
                delivery_id  TEXT NOT NULL,
                kind         TEXT NOT NULL,
                state        TEXT NOT NULL,
                PRIMARY KEY (account_id, delivery_id, kind)
            );
            """;
        command.ExecuteNonQuery();
    }

    public async Task<AcceptResult> AcceptAsync(
        string accountId, string deliveryId, string sha256, long length, string sourceName,
        byte[] payload, CancellationToken cancellationToken)
    {
        // One writer at a time inside this process. Across processes, the primary
        // key and BEGIN IMMEDIATE give the same guarantee.
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction(deferred: false);

            var existing = Find(connection, transaction, accountId, deliveryId);
            if (existing is not null)
            {
                transaction.Rollback();
                return Compare(existing, sha256, length, sourceName);
            }

            using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO ingest (account_id, delivery_id, sha256, length, source_name, payload, accepted_at)
                    VALUES ($account, $id, $sha, $length, $name, $payload, $at);
                    INSERT INTO outbox (account_id, delivery_id, kind, state)
                    VALUES ($account, $id, 'process-import', 'pending');
                    """;
                insert.Parameters.AddWithValue("$account", accountId);
                insert.Parameters.AddWithValue("$id", deliveryId);
                insert.Parameters.AddWithValue("$sha", sha256);
                insert.Parameters.AddWithValue("$length", length);
                insert.Parameters.AddWithValue("$name", sourceName);
                insert.Parameters.AddWithValue("$payload", payload);
                insert.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
                insert.ExecuteNonQuery();
            }

            transaction.Commit();
            return new AcceptResult(AcceptOutcome.Accepted,
                new Receipt(deliveryId, sha256, length, sourceName, Deduplicated: false));
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19) // SQLITE_CONSTRAINT
        {
            // Another process committed the same identity first: reload the winner
            // and apply the same equality checks.
            using var connection = Open();
            var winner = Find(connection, null, accountId, deliveryId)
                ?? throw new InvalidOperationException("Constraint failure without a stored row.", ex);
            return Compare(winner, sha256, length, sourceName);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Counts used by the tests and the walkthrough.</summary>
    public (long Deliveries, long PendingJobs) Counts(string accountId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT (SELECT COUNT(*) FROM ingest WHERE account_id = $a),
                   (SELECT COUNT(*) FROM outbox WHERE account_id = $a AND state = 'pending');
            """;
        command.Parameters.AddWithValue("$a", accountId);
        using var reader = command.ExecuteReader();
        reader.Read();
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    /// <summary>Counts across all accounts, for the optional local /stats route.</summary>
    public (long Deliveries, long PendingJobs) TotalCounts()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT (SELECT COUNT(*) FROM ingest), (SELECT COUNT(*) FROM outbox WHERE state = 'pending');";
        using var reader = command.ExecuteReader();
        reader.Read();
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var pragma = connection.CreateCommand();
        // FULL: a commit is on disk before we answer 200.
        pragma.CommandText = "PRAGMA synchronous = FULL; PRAGMA busy_timeout = 5000;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    private static StoredDelivery? Find(
        SqliteConnection connection, SqliteTransaction? transaction, string accountId, string deliveryId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT sha256, length, source_name FROM ingest
            WHERE account_id = $account AND delivery_id = $id;
            """;
        command.Parameters.AddWithValue("$account", accountId);
        command.Parameters.AddWithValue("$id", deliveryId);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new StoredDelivery(deliveryId, reader.GetString(0), reader.GetInt64(1), reader.GetString(2))
            : null;
    }

    private static AcceptResult Compare(StoredDelivery stored, string sha256, long length, string sourceName)
    {
        // Ordinal, case-sensitive comparison: the sender compares the receipt exactly.
        var same = stored.Sha256 == sha256 && stored.Length == length && stored.SourceName == sourceName;
        return same
            ? new AcceptResult(AcceptOutcome.Duplicate,
                new Receipt(stored.DeliveryId, stored.Sha256, stored.Length, stored.SourceName, Deduplicated: true))
            : new AcceptResult(AcceptOutcome.Conflict, null);
    }

    private sealed record StoredDelivery(string DeliveryId, string Sha256, long Length, string SourceName);
}
