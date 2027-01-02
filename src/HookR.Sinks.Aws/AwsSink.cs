using System.Net;
using System.Text;
using Amazon.Runtime;
using HookR.Core.Delivery;

namespace HookR.Sinks.Aws;

/// <summary>
/// What the two AWS sinks share (card P-13): reading the settings, the size check, and turning a failure into a code. The
/// body is the CloudEvents JSON envelope, and the idempotency key travels as the message attribute
/// <see cref="KeyAttribute"/>, the name the HTTP sink gives the same value.
/// </summary>
internal abstract class AwsSink(string kind) : IDestinationSink
{
    /// <summary>The message attribute that carries the idempotency key.</summary>
    public const string KeyAttribute = "webhook-id";

    /// <summary>
    /// The most either service takes, body and attributes together: 1 MiB. A queue or a topic can have a lower limit of its
    /// own, and then the service refuses the message.
    /// </summary>
    public const int MaxMessageBytes = 1_048_576;

    public const string ThrottledErrorCode = "aws_throttled";
    public const string AccessDeniedErrorCode = "aws_access_denied";
    public const string ErrorErrorCode = "aws_error";
    public const string TooLargeErrorCode = "message_too_large";

    protected const string TextType = "String";

    /// <inheritdoc />
    public string Kind => kind;

    /// <inheritdoc />
    public async Task<DeliveryAttemptResult> SendAsync(DestinationMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (AwsDestination.Read(kind, message.Destination.Settings, out var destination) is not null)
        {
            // The validator refuses such settings, so only a row written another way gets here.
            return DeliveryAttemptResult.Failure(Dispatcher.SinkErrorCode);
        }

        // Both services count the body and each attribute's name, type, and value, in UTF-8.
        var body = message.Envelope.ToJson();
        if (body.Length + Encoding.UTF8.GetByteCount(KeyAttribute + TextType + message.IdempotencyKey) > MaxMessageBytes)
        {
            return DeliveryAttemptResult.Failure(TooLargeErrorCode);
        }

        try
        {
            await SendAsync(destination!, Encoding.UTF8.GetString(body), message.IdempotencyKey, cancellationToken).ConfigureAwait(false);
            return DeliveryAttemptResult.Success;
        }
        catch (AmazonServiceException exception)
        {
            return DeliveryAttemptResult.Failure(CodeFor(exception));
        }
        catch (Exception exception) when (exception is AmazonClientException or HttpRequestException)
        {
            // No credentials, or no connection. The exception's text stays out of the code and the logs.
            return DeliveryAttemptResult.Failure(ErrorErrorCode);
        }
    }

    protected abstract Task SendAsync(AwsDestination destination, string body, string idempotencyKey, CancellationToken cancellationToken);

    // A key that encrypts the queue or topic has limits and permissions of its own, and its errors come back as 400.
    private static string CodeFor(AmazonServiceException exception)
    {
        var code = exception.ErrorCode ?? string.Empty;
        return exception.StatusCode == HttpStatusCode.TooManyRequests || code.Contains("Throttl", StringComparison.OrdinalIgnoreCase)
            ? ThrottledErrorCode
            : exception.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized || code.Contains("AccessDenied", StringComparison.OrdinalIgnoreCase)
                ? AccessDeniedErrorCode
                : ErrorErrorCode;
    }
}
