namespace HookR.Core.Compliance;

/// <summary>
/// What <see cref="CardNumberDetector"/> found. It names where a card number was and why the body was refused, and it
/// never holds the matched digits, masked or not, so nothing downstream can store or log them.
/// </summary>
public sealed class CardDetectionResult
{
    /// <summary>The reason code recorded in <c>card_data_rejections.reason_code</c>.</summary>
    public const string CardNumberReason = "card_number";

    private CardDetectionResult(string? fieldPath, string? reasonCode)
    {
        FieldPath = fieldPath;
        ReasonCode = reasonCode;
    }

    /// <summary>The result for a body with no card number.</summary>
    public static CardDetectionResult None { get; } = new(null, null);

    /// <summary>True when the body holds a card number and must not be stored.</summary>
    public bool Detected => FieldPath is not null;

    /// <summary>
    /// JSON path of the first match, for example <c>$.order.note</c> or <c>$.items[2]['card number']</c>; <c>$</c> when
    /// the body is not JSON. This is the value a per-source exclusion names.
    /// </summary>
    public string? FieldPath { get; }

    /// <summary><see cref="CardNumberReason"/> when <see cref="Detected"/>; otherwise null.</summary>
    public string? ReasonCode { get; }

    internal static CardDetectionResult At(string fieldPath) => new(fieldPath, CardNumberReason);
}
