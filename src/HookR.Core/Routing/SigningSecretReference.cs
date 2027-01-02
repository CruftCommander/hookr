using System.Text.RegularExpressions;

namespace HookR.Core.Routing;

/// <summary>
/// The name of an outbound signing secret, as a subscription stores it: <c>config:</c> and 1 to 100 lowercase letters,
/// digits, or hyphens (ADR 0008, decision 6). The rule is narrow on purpose, so a secret pasted in a name's place, which
/// starts with <c>whsec_</c>, is refused and never stored.
/// </summary>
public static partial class SigningSecretReference
{
    /// <summary>What a reference to a secret in HookR's configuration starts with.</summary>
    public const string ConfigurationPrefix = "config:";

    /// <summary>The most references one subscription may hold: the current secret and the one it is moving to or from.</summary>
    public const int MaximumCount = 2;

    /// <summary>Whether <paramref name="name"/> may follow the prefix.</summary>
    /// <param name="name">A secret's name, for example <c>orders-2027</c>.</param>
    public static bool IsValidName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return Name().IsMatch(name);
    }

    /// <summary>
    /// What is wrong with a subscription's references; null when they can be stored. The message never repeats one, since
    /// a wrong one may be a secret.
    /// </summary>
    /// <param name="references">The references, in signing order. None is valid here: a kind that signs refuses it itself.</param>
    public static string? Problem(IReadOnlyList<string> references)
    {
        ArgumentNullException.ThrowIfNull(references);
        if (references.Count > MaximumCount)
        {
            return $"A subscription names at most {MaximumCount} signing secrets.";
        }

        return references.All(IsValid)
            ? null
            : $"A signing secret is named as '{ConfigurationPrefix}' and 1 to 100 lowercase letters, digits, or hyphens. The value given is not shown here, in case it is a secret.";
    }

    private static bool IsValid(string? reference) =>
        reference is not null
        && reference.StartsWith(ConfigurationPrefix, StringComparison.Ordinal)
        && IsValidName(reference[ConfigurationPrefix.Length..]);

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,99}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Name();
}
