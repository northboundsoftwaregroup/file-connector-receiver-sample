# Deduplication requirements

File Connector delivers **at least once**. If your `200` is lost on the way back (a timeout, a dropped connection, a restart), the sender posts the same file again with the same `X-Delivery-Id`. Your receiver must make that harmless.

## The five rules

1. **The key is (account, delivery ID).** Take the account from the authenticated credential, never from the file name or body. The same ID from two accounts is two deliveries.
2. **A retry gets the retained receipt.** Same ID, same bytes, same length, same name: return `200` with the receipt you stored the first time. Store nothing new and start no second downstream job.
3. **A reused ID with different content is `409`.** Different bytes, length or name under an existing ID: refuse it and keep what you already accepted.
4. **Commit before you answer.** The stored payload, its identity and the downstream job must be durable together before the `200`. Never acknowledge an in-memory queue, a partly written file, or an object-store upload whose identity record could still be lost.
5. **Keep the identity as long as the sender can retry.** The sender has no finite maximum retry age. If you delete an identity while its sender could still retry, the file can be processed twice.

## How this sample does it

Each delivery is a directory `accounts/{account}/{deliveryId}/` containing `payload.bin`, `receipt.json` and `downstream.json`. It is written and flushed under `tmp/`, then published with one same-volume rename. The directory name is the uniqueness constraint; the rename is the commit. See [IngestStore.cs](../src/ReceiverSample/IngestStore.cs).

That covers process crashes on one machine. It doesn't cover every power-loss case, a lost disk, or several receiver instances behind a load balancer.

## The production pattern: one database transaction

For small files, a BLOB column plus a unique constraint keeps acceptance atomic without coordinating a separate object store. In SQL Server, PostgreSQL or similar:

```sql
CREATE TABLE ingest (
    account_id   varchar(64)  NOT NULL,
    delivery_id  uuid         NOT NULL,
    sha256       char(64)     NOT NULL,
    length       bigint       NOT NULL,
    source_name  varchar(120) NOT NULL,
    payload      bytea        NOT NULL,          -- varbinary(max) in SQL Server
    accepted_at  timestamptz  NOT NULL,
    PRIMARY KEY (account_id, delivery_id)
);

CREATE TABLE outbox (
    account_id   varchar(64) NOT NULL,
    delivery_id  uuid        NOT NULL,
    kind         varchar(40) NOT NULL,
    state        varchar(20) NOT NULL,
    PRIMARY KEY (account_id, delivery_id, kind)
);
```

```text
authenticate -> account_id
validate headers; read the bounded body; compute the real length and SHA-256
reject if they disagree with the headers

BEGIN
  existing = SELECT ... FROM ingest WHERE account_id = @a AND delivery_id = @id
  if existing:
      if hash, length or name differ: ROLLBACK; return 409
      receipt = existing values, deduplicated = true
  else:
      INSERT INTO ingest (...)
      INSERT INTO outbox (..., 'process-import', 'pending')
      receipt = inserted values, deduplicated = false
COMMIT
return 200 + receipt
```

If two requests race, one `INSERT` fails on the primary key: reload the winning row and apply the same comparison. Durability settings (for example `synchronous_commit` in PostgreSQL) are your responsibility.

## Downstream idempotency is separate

Deduplicating deliveries doesn't make the business effect exactly-once. If the job that imports the file can run twice (a worker crash, a redeploy), it needs its own guard:

```sql
-- Claim, apply and complete in ONE transaction for work inside your database.
INSERT INTO processed (account_id, delivery_id, operation) VALUES (@a, @id, 'import');
-- fails on the primary key if already done: then do nothing
UPDATE inventory ... ;                 -- the business change
UPDATE outbox SET state = 'done' WHERE account_id = @a AND delivery_id = @id AND kind = 'process-import';
COMMIT;
```

For an external side effect (an email, a payment, a partner API), pass a stable idempotency key derived from `(account_id, delivery_id)` to a service that honors it. Setting a "processed" flag before the external call can lose work; setting it only afterwards can duplicate it.

## Tests to run against your own receiver

| Case | Expect |
|---|---|
| First delivery | `200`, exact receipt, one stored object, one job |
| Same request again (lost response) | `200`, the same receipt, still one object and one job |
| Several identical requests at once | One object |
| Same ID, different bytes or name | `409`, original kept |
| Same ID, different account | Two separate deliveries |
| Storage unavailable | `503`, nothing acknowledged |

`scripts/Test-ReceiverContract.ps1` checks the first, second and fourth rows over HTTP. The rest need access to your storage.
