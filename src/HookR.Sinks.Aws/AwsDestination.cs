using System.Text.Json;
using Amazon;

namespace HookR.Sinks.Aws;

/// <summary>
/// The settings of an <c>sqs</c> or <c>sns</c> destination (card P-13): one <c>arn</c>, and for a FIFO queue a
/// <c>messageGroup</c>. The sink and the validator read them here, so what is checked when a subscription is saved is
/// what is checked again on every attempt. There is no setting for an address or a credential: the address follows from
/// the ARN, and credentials come from where the host runs.
/// </summary>
internal sealed record AwsDestination
{
    public const string SqsKind = "sqs";
    public const string SnsKind = "sns";
    public const string ArnSetting = "arn";
    public const string MessageGroupSetting = "messageGroup";

    private const string FifoSuffix = ".fifo";

    private AwsDestination(string arn, RegionEndpoint region, string account, string name, string? messageGroup)
    {
        Arn = arn;
        Region = region;
        Account = account;
        Name = name;
        MessageGroup = messageGroup;
    }

    public string Arn { get; }

    public RegionEndpoint Region { get; }

    public string Account { get; }

    /// <summary>The queue's or topic's name.</summary>
    public string Name { get; }

    /// <summary>Set exactly when the destination is a FIFO queue.</summary>
    public string? MessageGroup { get; }

    /// <summary>Reads the settings. A problem names the setting and never repeats its value.</summary>
    /// <param name="kind"><see cref="SqsKind"/> or <see cref="SnsKind"/>, which is also the service the ARN must name.</param>
    /// <param name="settings">The destination's settings.</param>
    /// <param name="destination">Where to send; null when there is a problem.</param>
    /// <returns>What is wrong; null when the settings are valid.</returns>
    public static string? Read(string kind, JsonElement settings, out AwsDestination? destination)
    {
        destination = null;
        if (settings.ValueKind != JsonValueKind.Object
            || !settings.TryGetProperty(ArnSetting, out var value)
            || value.ValueKind != JsonValueKind.String)
        {
            return "arn is required, as text.";
        }

        if (settings.EnumerateObject().Any(setting => setting.Name is not (ArnSetting or MessageGroupSetting)))
        {
            return $"arn and {MessageGroupSetting} are the only settings an {kind} destination has.";
        }

        // arn:partition:service:region:account:name. SQS allows 80 characters in a name, its suffix included, and SNS 256.
        var arn = value.GetString()!;
        if (arn.Split(':') is not ["arn", var partition, var service, var regionName, { Length: 12 } account, var name]
            || !account.All(char.IsAsciiDigit)
            || !IsName(name, kind == SqsKind ? 80 : 256))
        {
            return kind == SqsKind ? "arn is not the ARN of an SQS queue." : "arn is not the ARN of an SNS topic.";
        }

        if (service != kind)
        {
            return $"arn must name the service {kind}.";
        }

        // Only a region this version of the SDK knows, because the SDK builds the address it connects to from the region.
        var region = RegionEndpoint.EnumerableAllRegions.FirstOrDefault(known => known.SystemName == regionName && known.PartitionName == partition);
        if (region is null)
        {
            return "arn names a region that HookR does not know in that partition.";
        }

        var fifo = name.EndsWith(FifoSuffix, StringComparison.Ordinal);
        if (fifo && kind == SnsKind)
        {
            return "arn names a FIFO topic. HookR sends to standard topics only.";
        }

        string? group = null;
        if (settings.TryGetProperty(MessageGroupSetting, out var groupValue))
        {
            if (!fifo)
            {
                return $"{MessageGroupSetting} is only for a FIFO queue.";
            }

            if (groupValue.ValueKind != JsonValueKind.String || !IsMessageGroup(groupValue.GetString()!))
            {
                return $"{MessageGroupSetting} must be 1 to 128 letters, digits, or punctuation marks, with no space.";
            }

            group = groupValue.GetString();
        }
        else if (fifo)
        {
            return $"{MessageGroupSetting} is required for a FIFO queue.";
        }

        destination = new AwsDestination(arn, region, account, name, group);
        return null;
    }

    private static bool IsName(string name, int longest) =>
        name.Length is > 0 && name.Length <= longest
        && (name.EndsWith(FifoSuffix, StringComparison.Ordinal) ? name[..^FifoSuffix.Length] : name) is { Length: > 0 } stem
        && stem.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    // What SQS accepts: every printable ASCII character but the space.
    private static bool IsMessageGroup(string group) => group.Length is > 0 and <= 128 && group.All(character => character is >= '!' and <= '~');
}
