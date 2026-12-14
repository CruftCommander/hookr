using System.Text.Json;
using System.Text.RegularExpressions;

namespace HookR.Core.Dedup;

/// <summary>
/// A path to one field of a JSON object body: <c>$</c> followed by one or more <c>.name</c> segments, for example
/// <c>$.id</c> or <c>$.data.object.id</c>. Names are letters, digits, <c>_</c>, and <c>-</c>. Array indexes and
/// wildcards are not supported: a dedup key or subject key is one field.
/// </summary>
public sealed partial class JsonFieldPath
{
    private readonly string[] _segments;

    private JsonFieldPath(string text, string[] segments)
    {
        Text = text;
        _segments = segments;
    }

    /// <summary>The path as configured.</summary>
    public string Text { get; }

    /// <summary>Parses a configured path.</summary>
    /// <param name="text">The path, for example <c>$.id</c>.</param>
    /// <param name="path">The parsed path, or null when <paramref name="text"/> is not a valid path.</param>
    public static bool TryParse(string? text, out JsonFieldPath? path)
    {
        path = null;
        if (text is null || !Syntax().IsMatch(text))
        {
            return false;
        }

        path = new JsonFieldPath(text, text[2..].Split('.'));
        return true;
    }

    /// <summary>Parses a path that must be valid, such as a constant.</summary>
    /// <param name="text">The path, for example <c>$.id</c>.</param>
    /// <exception cref="ArgumentException"><paramref name="text"/> is not a valid path.</exception>
    public static JsonFieldPath Parse(string text) =>
        TryParse(text, out var path) ? path! : throw new ArgumentException($"'{text}' is not a valid JSON field path.", nameof(text));

    /// <summary>
    /// Reads the field as text: a string's value, or a number's JSON text. Returns null when the body is not JSON, the
    /// field is missing, or the value is an object, array, boolean, or null.
    /// </summary>
    /// <param name="json">The raw body.</param>
    public string? ReadScalar(ReadOnlyMemory<byte> json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            var element = document.RootElement;
            foreach (var segment in _segments)
            {
                if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(segment, out element))
                {
                    return null;
                }
            }

            return element.ValueKind switch
            {
                JsonValueKind.String => element.GetString(),
                JsonValueKind.Number => element.GetRawText(),
                _ => null,
            };
        }
    }

    /// <inheritdoc />
    public override string ToString() => Text;

    [GeneratedRegex(@"^\$(\.[A-Za-z0-9_-]+)+$", RegexOptions.CultureInvariant)]
    private static partial Regex Syntax();
}
