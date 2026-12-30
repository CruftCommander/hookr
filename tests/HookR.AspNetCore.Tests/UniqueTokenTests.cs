using System.Text;
using HookR.Core.Compliance;
using Shouldly;

namespace HookR.AspNetCore.Tests;

/// <summary>
/// Regression tests for the random failure of A_GitHub_event_is_typed_by_its_event_header_and_action on main: the
/// ingest tests put random hex GUIDs in their bodies, and now and then a GUID looked like a card number, so ingest
/// refused to store the body and the test found nothing to inspect. The check now ignores a GUID (ADR 0007), and a
/// token still has no digit for it to match.
/// </summary>
public sealed class UniqueTokenTests
{
    private const int Draws = 20_000;

    // A random version 4 GUID, found by sampling, whose digit run 25800865493369 has a card prefix and passes Luhn.
    private const string CardShapedGuid = "e300bae27e904d63b25800865493369e";

    [Fact]
    public void A_hex_GUID_in_a_body_does_not_look_like_a_card_number_to_the_ingest_check() =>
        CardNumberDetector.Scan(Body(CardShapedGuid)).Detected.ShouldBeFalse();

    [Fact]
    public void A_token_in_a_body_never_looks_like_a_card_number()
    {
        for (var i = 0; i < Draws; i++)
        {
            var token = UniqueToken.New();

            token.Any(char.IsAsciiDigit).ShouldBeFalse(token);
            CardNumberDetector.Scan(Body(token)).Detected.ShouldBeFalse(token);
        }
    }

    [Fact]
    public void A_token_is_32_lowercase_letters_from_a_to_p()
    {
        for (var i = 0; i < Draws; i++)
        {
            var token = UniqueToken.New();

            token.Length.ShouldBe(UniqueToken.Length);
            token.ShouldAllBe(c => c >= 'a' && c <= 'p');
        }
    }

    [Fact]
    public void Tokens_do_not_repeat()
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < Draws; i++)
        {
            tokens.Add(UniqueToken.New()).ShouldBeTrue();
        }
    }

    private static byte[] Body(string value) => Encoding.UTF8.GetBytes($$"""{"action":"opened","n":"{{value}}"}""");
}
