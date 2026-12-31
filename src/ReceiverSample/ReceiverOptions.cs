namespace FileConnector.ReceiverSample;

/// <summary>Settings read from the "Receiver" configuration section.</summary>
public sealed class ReceiverOptions
{
    /// <summary>Path of the SQLite database that holds accepted deliveries.</summary>
    public string DatabasePath { get; set; } = "receiver-sample.db";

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
