using Microsoft.Extensions.Logging;

namespace HookR.AspNetCore;

/// <summary>
/// Every ingest log line. Each takes only a source name, a reason code, ids, and the correlation id: never a body, a
/// header, or a signature (card M3c-01).
/// </summary>
internal static partial class IngestLog
{
    [LoggerMessage(EventId = 1001, Level = LogLevel.Warning,
        Message = "Webhook rejected: source {Source}, reason {Reason}, correlation {CorrelationId}")]
    public static partial void Rejected(ILogger logger, string source, string reason, string correlationId);

    [LoggerMessage(EventId = 1002, Level = LogLevel.Information,
        Message = "Webhook {Result}: source {Source}, event {EventId}, correlation {CorrelationId}")]
    public static partial void Stored(ILogger logger, string result, string source, Guid eventId, string correlationId);

    [LoggerMessage(EventId = 1003, Level = LogLevel.Information,
        Message = "Slack URL verification answered: source {Source}, correlation {CorrelationId}")]
    public static partial void SlackChallenge(ILogger logger, string source, string correlationId);

    [LoggerMessage(EventId = 1004, Level = LogLevel.Warning,
        Message = "Source {Source} has ReplayProtection = None: a captured request can be replayed until its secret is rotated")]
    public static partial void NoReplayProtection(ILogger logger, string source);

    [LoggerMessage(EventId = 1005, Level = LogLevel.Warning,
        Message = "Webhook refused, body holds a card number: source {Source}, field {FieldPath}, rejection {RejectionId}, correlation {CorrelationId}")]
    public static partial void CardDataRejected(ILogger logger, string source, string fieldPath, Guid rejectionId, string correlationId);
}
