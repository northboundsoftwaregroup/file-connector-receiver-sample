namespace FileConnector.ReceiverSample;

/// <summary>Settings read from the "Receiver" configuration section.</summary>
public sealed class ReceiverOptions
{
    /// <summary>Directory that holds accepted deliveries. Keep it on one local volume.</summary>
    public string StoreDirectory { get; set; } = "receiver-store";

    /// <summary>
    /// One entry per sending account. Only the SHA-256 of each bearer token is
    /// configured, so the plain token never sits in a settings file.
    /// </summary>
    public List<AccountOptions> Accounts { get; set; } = [];

    /// <summary>
    /// Adds GET /stats (stored deliveries and pending jobs). For local testing only:
    /// it has no authentication. Leave it off anywhere reachable by others.
    /// </summary>
    public bool EnableStats { get; set; }
}

public sealed class AccountOptions
{
    /// <summary>Your own identifier for the customer or installation.</summary>
    public string AccountId { get; set; } = "";

    /// <summary>Lowercase hex SHA-256 of the bearer token this account sends.</summary>
    public string TokenSha256 { get; set; } = "";
}
