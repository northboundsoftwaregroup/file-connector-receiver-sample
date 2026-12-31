# Limits

## File Connector (the sender)

From the S1 evaluation package's `docs/LIMITATIONS-AND-CAPACITY.md`, which is authoritative:

- **Windows x64 only**, .NET 10 runtime. One local source folder, one spool and one HTTPS endpoint per sender. No SFTP or other protocols, no fleet management, remote configuration, GUI or automatic updates.
- **Completed files only.** A file is ready when it is closed, never edited again, and has an empty adjacent `.ready` marker. No "file looks stable" detection, no directory trees, no reading files that are still being written.
- **Unique names.** File names must be unique (case-insensitively) for the lifetime of a spool, and match `[A-Za-z0-9][A-Za-z0-9._-]{0,119}`. No spaces, Unicode or path separators.
- **Up to 10 MiB per file.** Spool limit up to 1 GiB of logical file bytes. No resumable upload. Not meant for high-volume media.
- **One way.** Files go from the Windows machine to your endpoint. Nothing comes back except the receipt.
- **At least once.** Your backend implements authentication, durable acceptance, receipts, deduplication and downstream idempotency.
- **Other limits:** no payload encryption at rest beyond filesystem permissions; proxy behavior not validated; the package is a ZIP, not an installer; the agent never deletes source files or markers.
- **Tested on:** one isolated Windows 11 x64 VM, including service identity, HTTPS, crash recovery and an actual reboot. Not yet Windows Server, domain policy, endpoint protection products or every customer network.

## This sample

- **Local testing by default.** It listens on `http://127.0.0.1:5080`. For anything beyond your own machine, put it behind HTTPS with a real certificate, and don't enable `/stats` (it has no authentication).
- **One machine.** File-system storage with an atomic rename gives process-crash recovery, not a power-loss, disk-loss or multi-instance guarantee. Use your database for production ([DEDUPLICATION.md](DEDUPLICATION.md)).
- **No downstream processing.** It records a pending `process-import` job next to each delivery; doing the import is your code.
- **No retention policy.** Deliveries are kept until you delete them. Don't delete identities a sender could still retry.
- **Whole body in memory.** Files are read into memory (at most 10 MiB each) before hashing and storing.
- **Not production-hardened.** No rate limiting, no request logging policy, no token rotation endpoint. It is a sample, provided as is under the MIT license.
