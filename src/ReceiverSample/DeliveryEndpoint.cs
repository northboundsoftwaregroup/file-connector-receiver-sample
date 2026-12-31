using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace FileConnector.ReceiverSample;

/// <summary>
/// POST /connector/deliver. Validates one File Connector delivery, stores it durably
/// and returns the exact receipt the sender checks.
/// </summary>
public static class DeliveryEndpoint
{
    private static readonly JsonSerializerOptions ReceiptJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static async Task HandleAsync(
        HttpContext context, IngestStore store, IOptions<ReceiverOptions> options, ILoggerFactory loggers)
    {
        var log = loggers.CreateLogger("Delivery");
        var request = context.Request;
        var ct = context.RequestAborted;

        // 1. Authenticate first, and take the account from the credential, never from the request body or name.
        var accountId = Authenticate(request, options.Value);
        if (accountId is null)
        {
            await Problem(context, StatusCodes.Status401Unauthorized, "authentication_failed");
            return;
        }

        // 2. Exactly one value for each identity header, in canonical form.
        if (!TrySingle(request.Headers, DeliveryRules.DeliveryIdHeader, out var deliveryId) ||
            !DeliveryRules.IsCanonicalDeliveryId(deliveryId))
        {
            await Problem(context, StatusCodes.Status400BadRequest, "invalid_delivery_id");
            return;
        }
        if (!TrySingle(request.Headers, DeliveryRules.Sha256Header, out var declaredSha) ||
            !DeliveryRules.IsSha256(declaredSha))
        {
            await Problem(context, StatusCodes.Status400BadRequest, "invalid_sha256");
            return;
        }
        if (!TrySingle(request.Headers, DeliveryRules.FileNameHeader, out var fileName) ||
            !DeliveryRules.IsSupportedFileName(fileName))
        {
            await Problem(context, StatusCodes.Status400BadRequest, "invalid_file_name");
            return;
        }
        if (!TrySingle(request.Headers, "Content-Type", out var contentType) ||
            !string.Equals(contentType, DeliveryRules.MediaType, StringComparison.OrdinalIgnoreCase))
        {
            await Problem(context, StatusCodes.Status415UnsupportedMediaType, "unsupported_media_type");
            return;
        }

        // 3. An exact declared length within 0..10 MiB. No chunked uploads.
        if (request.ContentLength is not long declaredLength)
        {
            await Problem(context, StatusCodes.Status411LengthRequired, "length_required");
            return;
        }
        if (declaredLength < 0 || declaredLength > DeliveryRules.MaxBytes)
        {
            await Problem(context, StatusCodes.Status413PayloadTooLarge, "payload_too_large");
            return;
        }

        // 4. Read the bounded body and hash the bytes we actually received.
        var payload = await ReadExactlyAsync(request.Body, declaredLength, ct);
        if (payload is null)
        {
            await Problem(context, StatusCodes.Status400BadRequest, "length_mismatch");
            return;
        }
        var actualSha = Convert.ToHexStringLower(SHA256.HashData(payload));
        if (actualSha != declaredSha)
        {
            await Problem(context, StatusCodes.Status400BadRequest, "sha256_mismatch");
            return;
        }

        // 5. Commit durably, or say we couldn't so the sender retries.
        AcceptResult result;
        try
        {
            result = await store.AcceptAsync(accountId, deliveryId, actualSha, payload.LongLength, fileName, payload, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "Storage unavailable for delivery {DeliveryId}", deliveryId);
            await Problem(context, StatusCodes.Status503ServiceUnavailable, "storage_unavailable");
            return;
        }

        if (result.Outcome == AcceptOutcome.Conflict)
        {
            log.LogWarning("Delivery ID {DeliveryId} reused with different content", deliveryId);
            await Problem(context, StatusCodes.Status409Conflict, "delivery_id_conflict");
            return;
        }

        log.LogInformation("{Outcome} delivery {DeliveryId} ({Length} bytes)", result.Outcome, deliveryId, payload.LongLength);

        // 6. Only now: 200 with the exact receipt.
        var body = JsonSerializer.SerializeToUtf8Bytes(result.Receipt, ReceiptJson);
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/json";
        context.Response.ContentLength = body.Length;
        await context.Response.Body.WriteAsync(body, ct);
    }

    private static string? Authenticate(HttpRequest request, ReceiverOptions options)
    {
        if (!TrySingle(request.Headers, "Authorization", out var header) ||
            !header.StartsWith("Bearer ", StringComparison.Ordinal))
        {
            return null;
        }
        var token = header["Bearer ".Length..];
        if (token.Length == 0) return null;

        var presented = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        foreach (var account in options.Accounts)
        {
            if (account.TokenSha256.Length != 64) continue;
            byte[] expected;
            try { expected = Convert.FromHexString(account.TokenSha256); }
            catch (FormatException) { continue; }
            if (CryptographicOperations.FixedTimeEquals(presented, expected)) return account.AccountId;
        }
        return null;
    }

    private static bool TrySingle(IHeaderDictionary headers, string name, out string value)
    {
        value = "";
        if (!headers.TryGetValue(name, out StringValues values) || values.Count != 1) return false;
        var single = values[0];
        // A comma can mean two values were folded into one header line.
        if (string.IsNullOrEmpty(single) || (name != "Authorization" && single.Contains(','))) return false;
        value = single;
        return true;
    }

    private static async Task<byte[]?> ReadExactlyAsync(Stream body, long length, CancellationToken ct)
    {
        var payload = new byte[length];
        var read = 0;
        while (read < length)
        {
            var n = await body.ReadAsync(payload.AsMemory(read, (int)(length - read)), ct);
            if (n == 0) return null; // shorter than declared
            read += n;
        }
        // Anything beyond the declared length is a mismatch too.
        var probe = ArrayPool<byte>.Shared.Rent(1);
        try
        {
            return await body.ReadAsync(probe.AsMemory(0, 1), ct) == 0 ? payload : null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(probe);
        }
    }

    private static Task Problem(HttpContext context, int status, string code)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new { error = code });
    }
}
