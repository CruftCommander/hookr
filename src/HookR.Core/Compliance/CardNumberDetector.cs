using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace HookR.Core.Compliance;

/// <summary>
/// Finds a payment card number in a webhook body, so HookR can refuse to store it (plan, Compliance). It walks every
/// JSON string and number value and looks for 13 to 19 digits, with single spaces or dashes between digit groups, that
/// pass the Luhn check, start with a published card-network prefix, and have a length that network issues. Digits inside
/// a hash or a GUID, and the fraction and exponent of a JSON number, are ignored (ADR 0007).
/// </summary>
/// <remarks>
/// The detector holds no state, logs nothing, and never returns the digits it matched. Prefixes cover every network
/// with a published test number (Jeff's ruling, December 13, 2026). The sources of the prefixes and lengths are in
/// tests/fixtures/card-numbers/README.md.
/// </remarks>
public static class CardNumberDetector
{
    private const int MinDigits = 13;
    private const int MaxDigits = 19;

    // A hash or an object id: at least this many hex digits, this many of them letters. Three letters, because the
    // track 2 data on a card's chip is a card number, the letter D, more digits, and sometimes a closing F.
    private const int MinHexTokenLength = 24;
    private const int MinHexTokenLetters = 3;

    // In an excluded path, stands for every index of an array.
    private const string AnyIndex = "[*]";

    // A GUID in its hyphenated form, 8-4-4-4-12.
    private const int GuidLength = 36;

    private static readonly int[] From14To19 = [14, 15, 16, 17, 18, 19];
    private static readonly int[] From16To19 = [16, 17, 18, 19];

    // (lowest prefix, highest prefix, lengths issued). The prefixes are compared on the first N digits, where N is the
    // prefix width.
    private static readonly (int Low, int High, int[] Lengths)[] Networks =
    [
        (4, 4, [13, 16, 19]),       // Visa
        (51, 55, [16]),             // Mastercard
        (2221, 2720, [16]),         // Mastercard 2-series
        (34, 34, [15]),             // American Express
        (37, 37, [15]),             // American Express
        (6011, 6011, From16To19),   // Discover
        (644, 649, From16To19),     // Discover
        (65, 65, From16To19),       // Discover
        (30, 30, From14To19),       // Diners Club International
        (36, 36, From14To19),       // Diners Club International
        (38, 39, From14To19),       // Diners Club International
        (3528, 3589, From16To19),   // JCB
        (62, 62, From16To19),       // UnionPay, which also covers Discover's co-branded 622126-622925
    ];

    private static readonly JsonReaderOptions ReaderOptions = new() { CommentHandling = JsonCommentHandling.Disallow };

    /// <summary>
    /// Scans a body. A JSON body is walked value by value, skipping any value at or under an excluded path. A body that
    /// is not valid JSON is scanned whole as UTF-8 text, as it arrived and then form-decoded, and a match in either is
    /// reported at <c>$</c>.
    /// </summary>
    /// <param name="body">The raw request body.</param>
    /// <param name="excludedPaths">
    /// The source's excluded field paths, written as <see cref="CardDetectionResult.FieldPath"/> reports them, except
    /// that <c>[*]</c> stands for any array index. A value at an excluded path, or anywhere under it, is not scanned.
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
            var text = Encoding.UTF8.GetString(body);
            return ContainsCardNumber(text) || FormDecodedHoldsCardNumber(text) ? CardDetectionResult.At("$") : CardDetectionResult.None;
        }
    }

    // A form-encoded body, such as a Slack slash command, writes "4242 4242" as "4242+4242" or "4242%204242". The detector
    // sees no headers, so it decodes any body that is not JSON. UrlDecode leaves a broken escape as it is and never throws.
    private static bool FormDecodedHoldsCardNumber(string text) =>
        text.AsSpan().ContainsAny('+', '%') && ContainsCardNumber(WebUtility.UrlDecode(text));

    private static CardDetectionResult ScanJson(ReadOnlySpan<byte> body, IReadOnlySet<string> excludedPaths)
    {
        var reader = new Utf8JsonReader(body, ReaderOptions);
        var path = new JsonPathTracker();
        string[] wildcardPaths = [.. excludedPaths.Where(p => p.StartsWith('$') && p.Contains(AnyIndex, StringComparison.Ordinal))];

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
                        : IntegerPart(reader.ValueSpan);
                    var segments = path.Segments();
                    if (!IsExcluded(segments, excludedPaths, wildcardPaths) && ContainsCardNumber(text))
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

    // A card number is a whole number, so the digits after the point, or in the exponent, are never part of one.
    private static string IntegerPart(ReadOnlySpan<byte> number)
    {
        var end = number.IndexOfAny((byte)'.', (byte)'e', (byte)'E');
        return Encoding.UTF8.GetString(end < 0 ? number : number[..end]);
    }

    // segments holds every ancestor path and then the value's own: "$.a", "$.a.b", "$.a.b[0]".
    private static bool IsExcluded(List<string> segments, IReadOnlySet<string> excludedPaths, string[] wildcardPaths) =>
        excludedPaths.Count > 0
        && (segments.Exists(excludedPaths.Contains) || Array.Exists(wildcardPaths, path => CoversWithWildcard(path, segments)));

    /// <summary>
    /// True when the excluded path names the value or one of its ancestors. It is compared one segment at a time, so
    /// <c>[*]</c> matches only a real array index, never the same text inside a quoted name.
    /// </summary>
    private static bool CoversWithWildcard(string excludedPath, List<string> segments)
    {
        var rest = excludedPath.AsSpan(1);
        var start = 1;
        foreach (var path in segments)
        {
            // What this level adds to its parent's path: ".a", "['a b']", or "[0]".
            var segment = path.AsSpan(start);
            start = path.Length;

            if (rest.StartsWith(segment, StringComparison.Ordinal))
            {
                rest = rest[segment.Length..];
            }
            else if (rest.StartsWith(AnyIndex, StringComparison.Ordinal) && segment[0] == '[' && segment[1] != '\'')
            {
                rest = rest[AnyIndex.Length..];
            }
            else
            {
                return false;
            }

            if (rest.IsEmpty)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True when the text holds a card number: a window of whole digit groups, joined by single spaces or dashes, with
    /// 13 to 19 digits in all. A group is a maximal run of digits, so a 20-digit id is never cut into a 16-digit match.
    /// A group inside a hash or a GUID never starts or joins a window.
    /// </summary>
    internal static bool ContainsCardNumber(string text)
    {
        var identifiers = FindIdentifiers(text);
        var nextIdentifier = 0;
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

                // Groups and identifiers both run left to right, so one pass over each is enough.
                while (nextIdentifier < identifiers.Count && identifiers[nextIdentifier].End <= start)
                {
                    nextIdentifier++;
                }

                if (nextIdentifier < identifiers.Count && identifiers[nextIdentifier].Start <= start)
                {
                    break;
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

    /// <summary>
    /// The hashes and GUIDs in the text, in order. Each is a whole token, with no letter or digit on either side, so a
    /// digit group is either fully inside one or fully outside. The text is read once: a body can be large and hostile.
    /// </summary>
    private static List<(int Start, int End)> FindIdentifiers(string text)
    {
        var identifiers = new List<(int Start, int End)>();
        var i = 0;
        while (i < text.Length)
        {
            if (!char.IsAsciiLetterOrDigit(text[i]))
            {
                i++;
                continue;
            }

            var start = i;
            if (StartsWithGuid(text.AsSpan(start)))
            {
                i += GuidLength;
                identifiers.Add((start, i));
                continue;
            }

            while (i < text.Length && char.IsAsciiLetterOrDigit(text[i]))
            {
                i++;
            }

            if (IsHexToken(text.AsSpan(start, i - start)))
            {
                identifiers.Add((start, i));
            }
        }

        return identifiers;
    }

    private static bool IsHexToken(ReadOnlySpan<char> token)
    {
        if (token.Length < MinHexTokenLength)
        {
            return false;
        }

        var letters = 0;
        foreach (var c in token)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return false;
            }

            if (char.IsAsciiLetter(c))
            {
                letters++;
            }
        }

        return letters >= MinHexTokenLetters;
    }

    // Written out because Guid.TryParseExact also accepts text that is not all hex, such as a leading 0x. With no letter,
    // the text is only digits and dashes, which is also how people write a card number, so it stays in the card check.
    private static bool StartsWithGuid(ReadOnlySpan<char> text)
    {
        if (text.Length < GuidLength || (text.Length > GuidLength && char.IsAsciiLetterOrDigit(text[GuidLength])))
        {
            return false;
        }

        var hasLetter = false;
        for (var i = 0; i < GuidLength; i++)
        {
            var isValid = i is 8 or 13 or 18 or 23 ? text[i] == '-' : char.IsAsciiHexDigit(text[i]);
            if (!isValid)
            {
                return false;
            }

            hasLetter |= char.IsAsciiLetter(text[i]);
        }

        return hasLetter;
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

    // Luhn runs first because it is cheap and rules out nine numbers in ten.
    private static bool IsCardNumber(StringBuilder digits) => PassesLuhn(digits) && IsIssuedByANetwork(digits);

    private static bool IsIssuedByANetwork(StringBuilder digits)
    {
        foreach (var (low, high, lengths) in Networks)
        {
            var width = low.ToString(CultureInfo.InvariantCulture).Length;
            var prefix = int.Parse(digits.ToString(0, width), CultureInfo.InvariantCulture);
            if (prefix >= low && prefix <= high && lengths.Contains(digits.Length))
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
