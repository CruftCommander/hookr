using System.Text;
using System.Text.Json;
using HookR.Core.Verification;

namespace HookR.Verifiers.Tests.Fixtures;

/// <summary>
/// One published test vector from tests/fixtures/verifiers, loaded by id. Secrets and bodies are decoded
/// exactly as eng/ci/check_vectors.py decodes them, so a C# test and the CI vector check read the same bytes.
/// Tests take every secret from here; a secret pasted into a .cs file would trip the secret scan.
/// </summary>
public sealed class VerifierFixture
{
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "fixtures", "verifiers");

    private static readonly Lazy<Dictionary<string, string>> PathsById = new(IndexFixtures);

    private VerifierFixture(
        string id,
        string scheme,
        byte[] secret,
        byte[] body,
        IReadOnlyDictionary<string, string> headers,
        long? verifyAtUnix,
        IReadOnlyDictionary<string, string> expectedHex)
    {
        Id = id;
        Scheme = scheme;
        Secret = secret;
        Body = body;
        Headers = headers;
        VerifyAtUnix = verifyAtUnix;
        ExpectedHex = expectedHex;
    }

    /// <summary>Every fixture id, sorted.</summary>
    public static IReadOnlyList<string> AllIds => [.. PathsById.Value.Keys.Order(StringComparer.Ordinal)];

    public string Id { get; }

    public string Scheme { get; }

    public byte[] Secret { get; }

    public byte[] Body { get; }

    /// <summary>The fixture's headers, looked up without regard to case, as HTTP requires.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; }

    /// <summary>The Unix time to set the fake clock to, for schemes that sign a timestamp.</summary>
    public long? VerifyAtUnix { get; }

    /// <summary>RFC 4231 primitive vectors only: expected hex digest per algorithm (sha256, sha512).</summary>
    public IReadOnlyDictionary<string, string> ExpectedHex { get; }

    public DateTimeOffset? VerifyAt =>
        VerifyAtUnix is { } unix ? DateTimeOffset.FromUnixTimeSeconds(unix) : null;

    public static VerifierFixture Load(string id)
    {
        if (!PathsById.Value.TryGetValue(id, out var path))
        {
            throw new ArgumentException($"No fixture with id '{id}' under {Root}.", nameof(id));
        }

        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = document.RootElement;
        var directory = Path.GetDirectoryName(path)!;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("headers", out var headersElement))
        {
            foreach (var header in headersElement.EnumerateObject())
            {
                headers[header.Name] = header.Value.GetString()!;
            }
        }

        var expectedHex = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.TryGetProperty("expectedHex", out var expectedElement))
        {
            foreach (var entry in expectedElement.EnumerateObject())
            {
                expectedHex[entry.Name] = entry.Value.GetString()!;
            }
        }

        long? verifyAt = root.TryGetProperty("verifyAtUnix", out var verifyElement) ? verifyElement.GetInt64() : null;

        return new VerifierFixture(
            root.GetProperty("id").GetString()!,
            root.GetProperty("scheme").GetString()!,
            Decode(root.GetProperty("secret"), directory),
            Decode(root.GetProperty("body"), directory),
            headers,
            verifyAt,
            expectedHex);
    }

    /// <summary>A request carrying the fixture's body and headers, ready for a verifier.</summary>
    public WebhookRequest ToRequest() => new(Body, Headers, RequestUri: null);

    /// <summary>The fixture's secret as the only entry of a secrets list, with no expiry.</summary>
    public IReadOnlyList<SigningSecret> Secrets() => [new SigningSecret(Secret, ExpiresAt: null)];

    // Mirrors _decode in eng/ci/check_vectors.py. Keep the two in step.
    private static byte[] Decode(JsonElement spec, string directory)
    {
        if (spec.TryGetProperty("file", out var file))
        {
            return File.ReadAllBytes(Path.Combine(directory, file.GetString()!));
        }

        var encoding = spec.GetProperty("encoding").GetString();
        var value = spec.GetProperty("value").GetString()!;
        return encoding switch
        {
            "utf8" => Encoding.UTF8.GetBytes(value),
            "hex" => Convert.FromHexString(value),
            "base64" => Convert.FromBase64String(value),
            "standard-webhooks" when value.StartsWith("whsec_", StringComparison.Ordinal) =>
                Convert.FromBase64String(value["whsec_".Length..]),
            _ => throw new InvalidOperationException($"Unsupported fixture encoding '{encoding}'."),
        };
    }

    // Raw request bodies live in bodies/ folders; every other .json file is a fixture, keyed by its id field.
    private static Dictionary<string, string> IndexFixtures()
    {
        var index = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(Root, "*.json", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(Root, path);
            if (relative.Split(Path.DirectorySeparatorChar).Contains("bodies"))
            {
                continue;
            }

            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            index.Add(document.RootElement.GetProperty("id").GetString()!, path);
        }

        return index;
    }
}
