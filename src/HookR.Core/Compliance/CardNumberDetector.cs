using System.Globalization;
using System.Text;
using System.Text.Json;

namespace HookR.Core.Compliance;

/// <summary>
/// Finds a payment card number in a webhook body, so HookR can refuse to store it (plan, Compliance). It walks every
/// JSON string and number value and looks for 13 to 19 digits, with single spaces or dashes between digit groups, that
/// pass the Luhn check and start with a published card-network prefix. Long numeric ids fail one of those tests.
/// </summary>
/// <remarks>
/// The detector holds no state, logs nothing, and never returns the digits it matched. Prefixes cover every network
/// with a published test number (Jeff's ruling, December 13, 2026); sources are in tests/fixtures/card-numbers/README.md.
/// </remarks>
public static class CardNumberDetector
{
    private const int MinDigits = 13;
    private const int MaxDigits = 19;

    // (lowest prefix, highest prefix), compared on the first N digits where N is the prefix width.
    private static readonly (int Low, int High)[] Prefixes =
    [
        (4, 4),             // Visa
        (51, 55),           // Mastercard
        (2221, 2720),       // Mastercard 2-series
        (34, 34),           // American Express
        (37, 37),           // American Express
        (6011, 6011),       // Discover
        (644, 649),         // Discover
        (65, 65),           // Discover
        (30, 30),           // Diners Club International
        (36, 36),           // Diners Club International
        (38, 39),           // Diners Club International
        (3528, 3589),       // JCB
        (62, 62),           // UnionPay, which also covers Discover's co-branded 622126-622925
    ];

    private static readonly JsonReaderOptions ReaderOptions = new() { CommentHandling = JsonCommentHandling.Disallow };

    /// <summary>
    /// Scans a body. A JSON body is walked value by value, skipping any value at or under an excluded path. A body that
    /// is not valid JSON is scanned whole as UTF-8 text, and a match there is reported at <c>$</c>.
    /// </summary>
    /// <param name="body">The raw request body.</param>
    /// <param name="excludedPaths">
    /// The source's excluded field paths, written as <see cref="CardDetectionResult.FieldPath"/> reports them. A value
    /// at an excluded path, or anywhere under it, is not scanned.
    /// </param>
    /// <returns>The first match, or <see cref="CardDetectionResult.None"/>.</returns>
    public static CardDetectionResult Scan(ReadOnlySpan<byte> body, IReadOnlySet<string>? excludedPaths = null)
    {
        excludedPaths ??= new HashSet<string>(StringComparer.Ordinal);

        try
        {
            return ScanJson(body, excludedPaths);
        }
        catch (JsonException)
        {
            // Not JSON (or JSON this reader refuses): scan it all, so a card number never slips past as plain text.
            return ContainsCardNumber(Encoding.UTF8.GetString(body)) ? CardDetectionResult.At("$") : CardDetectionResult.None;
        }
    }

    private static CardDetectionResult ScanJson(ReadOnlySpan<byte> body, IReadOnlySet<string> excludedPaths)
    {
        var reader = new Utf8JsonReader(body, ReaderOptions);
        var path = new JsonPathTracker();

        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.PropertyName:
                    path.SetProperty(reader.GetString()!);
                    break;
                case JsonTokenType.StartObject:
                    path.BeginValue();
                    path.PushObject();
                    break;
                case JsonTokenType.StartArray:
                    path.BeginValue();
                    path.PushArray();
                    break;
                case JsonTokenType.EndObject:
                case JsonTokenType.EndArray:
                    path.Pop();
                    break;
                case JsonTokenType.String:
                case JsonTokenType.Number:
                    path.BeginValue();
                    var text = reader.TokenType == JsonTokenType.String
                        ? reader.GetString()!
                        : Encoding.UTF8.GetString(reader.ValueSpan);
                    var segments = path.Segments();
                    if (!IsExcluded(segments, excludedPaths) && ContainsCardNumber(text))
                    {
                        return CardDetectionResult.At(segments[^1]);
                    }

                    break;
                default:
                    // true, false, null: nothing to scan, but they still take an array slot.
                    path.BeginValue();
                    break;
            }
        }

        return CardDetectionResult.None;
    }

    // segments holds every ancestor path and then the value's own: "$.a", "$.a.b", "$.a.b[0]".
    private static bool IsExcluded(List<string> segments, IReadOnlySet<string> excludedPaths) =>
        excludedPaths.Count > 0 && segments.Exists(excludedPaths.Contains);

    /// <summary>
    /// True when the text holds a card number: a window of whole digit groups, joined by single spaces or dashes, with
    /// 13 to 19 digits in all. A group is a maximal run of digits, so a 20-digit id is never cut into a 16-digit match.
    /// </summary>
    internal static bool ContainsCardNumber(string text)
    {
        var groups = new List<(int Start, int Length)>();
        var digits = new StringBuilder(MaxDigits);
        var i = 0;
        while (i < text.Length)
        {
            if (!char.IsAsciiDigit(text[i]))
            {
                i++;
                continue;
            }

            // Collect a chain: digit groups joined by exactly one space or dash.
            groups.Clear();
            while (true)
            {
                var start = i;
                while (i < text.Length && char.IsAsciiDigit(text[i]))
                {
                    i++;
                }

                groups.Add((start, i - start));
                if (i + 1 < text.Length && (text[i] == ' ' || text[i] == '-') && char.IsAsciiDigit(text[i + 1]))
                {
                    i++;
                    continue;
                }

                break;
            }

            if (ChainHoldsCardNumber(text, groups, digits))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ChainHoldsCardNumber(string text, List<(int Start, int Length)> groups, StringBuilder digits)
    {
        for (var first = 0; first < groups.Count; first++)
        {
            digits.Clear();
            for (var last = first; last < groups.Count; last++)
            {
                var (start, length) = groups[last];
                if (digits.Length + length > MaxDigits)
                {
                    break;
                }

                digits.Append(text, start, length);
                if (digits.Length >= MinDigits && IsCardNumber(digits))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsCardNumber(StringBuilder digits) => HasCardPrefix(digits) && PassesLuhn(digits);

    private static bool HasCardPrefix(StringBuilder digits)
    {
        foreach (var (low, high) in Prefixes)
        {
            var width = low.ToString(CultureInfo.InvariantCulture).Length;
            var prefix = int.Parse(digits.ToString(0, width), CultureInfo.InvariantCulture);
            if (prefix >= low && prefix <= high)
            {
                return true;
            }
        }

        return false;
    }

    private static bool PassesLuhn(StringBuilder digits)
    {
        var sum = 0;
        var doubleIt = false;
        for (var i = digits.Length - 1; i >= 0; i--)
        {
            var d = digits[i] - '0';
            if (doubleIt)
            {
                d *= 2;
                if (d > 9)
                {
                    d -= 9;
                }
            }

            sum += d;
            doubleIt = !doubleIt;
        }

        return sum % 10 == 0;
    }

    /// <summary>Builds the JSON path of the value the reader is on, in the same notation exclusions use.</summary>
    private sealed class JsonPathTracker
    {
        private readonly List<Frame> _frames = [];

        public void PushObject() => _frames.Add(new Frame(IsArray: false));

        public void PushArray() => _frames.Add(new Frame(IsArray: true));

        public void Pop() => _frames.RemoveAt(_frames.Count - 1);

        public void SetProperty(string name) => _frames[^1].Property = name;

        /// <summary>A value starts: in an array it takes the next index.</summary>
        public void BeginValue()
        {
            if (_frames.Count > 0 && _frames[^1].IsArray)
            {
                _frames[^1].Index++;
            }
        }

        /// <summary>The current value's path after each segment, ending with the full path.</summary>
        public List<string> Segments()
        {
            var paths = new List<string>(_frames.Count);
            var builder = new StringBuilder("$");
            foreach (var frame in _frames)
            {
                if (frame.IsArray)
                {
                    builder.Append('[').Append(frame.Index.ToString(CultureInfo.InvariantCulture)).Append(']');
                }
                else if (IsPlainName(frame.Property!))
                {
                    builder.Append('.').Append(frame.Property);
                }
                else
                {
                    builder.Append("['").Append(frame.Property!.Replace("\\", "\\\\", StringComparison.Ordinal)
                        .Replace("'", "\\'", StringComparison.Ordinal)).Append("']");
                }

                paths.Add(builder.ToString());
            }

            // A scalar at the root has no segments; its path is "$".
            if (paths.Count == 0)
            {
                paths.Add("$");
            }

            return paths;
        }

        private static bool IsPlainName(string name) =>
            name.Length > 0
            && (char.IsAsciiLetter(name[0]) || name[0] == '_')
            && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

        private sealed class Frame(bool IsArray)
        {
            public bool IsArray { get; } = IsArray;

            public int Index { get; set; } = -1;

            public string? Property { get; set; }
        }
    }
}
