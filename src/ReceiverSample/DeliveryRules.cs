using System.Text.RegularExpressions;

namespace FileConnector.ReceiverSample;

/// <summary>
/// The request rules from the File Connector receiver contract.
/// See docs/RECEIVER-CONTRACT.md for where each rule comes from.
/// </summary>
public static partial class DeliveryRules
{
    /// <summary>Largest payload File Connector sends: 10 MiB.</summary>
    public const long MaxBytes = 10L * 1024 * 1024;

    /// <summary>Largest receipt the sender accepts.</summary>
    public const int MaxReceiptBytes = 4096;

    public const string DeliveryIdHeader = "X-Delivery-Id";
    public const string Sha256Header = "X-Content-SHA256";
    public const string FileNameHeader = "X-File-Name";
    public const string MediaType = "application/octet-stream";

    private static readonly HashSet<string> DeviceStems = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,119}$", RegexOptions.CultureInvariant)]
    private static partial Regex FileNamePattern();

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Pattern();

    /// <summary>A canonical lowercase D-format UUID, e.g. c1389d86-5fb2-4b0a-b317-383b22103364.</summary>
    public static bool IsCanonicalDeliveryId(string value) =>
        Guid.TryParseExact(value, "D", out var id) && id.ToString("D") == value;

    /// <summary>Lowercase hexadecimal SHA-256.</summary>
    public static bool IsSha256(string value) => Sha256Pattern().IsMatch(value);

    /// <summary>
    /// A supported File Connector basename. The name is metadata only:
    /// never use it as a storage path.
    /// </summary>
    public static bool IsSupportedFileName(string value)
    {
        if (!FileNamePattern().IsMatch(value)) return false;
        if (value.EndsWith('.')) return false;
        if (value.EndsWith(".ready", StringComparison.OrdinalIgnoreCase)) return false;
        var dot = value.IndexOf('.');
        var stem = dot < 0 ? value : value[..dot];
        return !DeviceStems.Contains(stem);
    }
}
