using System.Text;
using HookR.Core.Compliance;
using Shouldly;

namespace HookR.Core.Tests.Compliance;

public sealed class CardNumberDetectorTests
{
    // Every number in Stripe's "Simulate a payment by card brand" tables; sources in tests/fixtures/card-numbers/README.md.
    public static TheoryData<string> PublishedTestNumbers =>
    [
        "4242424242424242", "4000056655665556", "5555555555554444", "2223003122003222", "5200828282828210",
        "5105105105105100", "378282246310005", "371449635398431", "6011111111111117", "6011000990139424",
        "6011981111111113", "3056930009020004", "36227206271667", "6555900000604105", "3566002020360505",
        "6200000000000005", "6200000000000047", "6205500000000000004", "4000002500001001", "5555552500001001",
        "4000050360000001", "5555050360000080",
    ];

    [Theory]
    [MemberData(nameof(PublishedTestNumbers))]
    public void Detects_a_published_test_number_in_a_JSON_string(string number)
    {
        foreach (var written in new[] { number, Grouped(number, ' '), Grouped(number, '-') })
        {
            var result = Scan($$$"""{"order":{"note":"pay with {{{written}}} please"}}""");

            result.Detected.ShouldBeTrue(written);
            result.FieldPath.ShouldBe("$.order.note");
            result.ReasonCode.ShouldBe(CardDetectionResult.CardNumberReason);
        }
    }

    [Theory]
    [MemberData(nameof(PublishedTestNumbers))]
    public void Detects_a_published_test_number_as_a_JSON_number(string number)
    {
        var result = Scan($$$"""{"amount":12,"card":{{{number}}}}""");

        result.Detected.ShouldBeTrue();
        result.FieldPath.ShouldBe("$.card");
    }

    [Fact]
    public void Does_not_flag_a_16_digit_order_id_that_fails_Luhn() =>
        Scan("""{"order_id":"4242424242424241"}""").Detected.ShouldBeFalse();

    [Fact]
    public void Does_not_flag_a_Luhn_valid_16_digit_number_outside_the_card_ranges() =>
        Scan("""{"order_id":"1234567890000007","n":1234567890000007}""").Detected.ShouldBeFalse();

    [Theory]
    [InlineData("411100000008")]           // 12 digits, Luhn-valid, Visa prefix
    [InlineData("41110000000000000008")]   // 20 digits, Luhn-valid, Visa prefix
    public void Does_not_flag_a_run_shorter_than_13_or_longer_than_19_digits(string run) =>
        Scan($$$"""{"id":"{{{run}}}","n":{{{run}}}}""").Detected.ShouldBeFalse();

    [Fact]
    public void Does_not_flag_a_value_under_an_excluded_field_path()
    {
        var body = """{"order":{"sku":{"code":"4242424242424242"}},"items":[{"ref":"5555555555554444"}]}""";

        Scan(body, "$.order.sku", "$.items[0].ref").Detected.ShouldBeFalse();
    }

    [Fact]
    public void An_exclusion_skips_only_its_own_path()
    {
        var body = """{"a":"4242424242424242","b":"5555555555554444"}""";

        Scan(body, "$.a").FieldPath.ShouldBe("$.b");
        Scan(body, "$.ab", "$").FieldPath.ShouldBe("$.a");
    }

    [Fact]
    public void The_result_type_has_no_property_that_holds_the_matched_digits()
    {
        var result = Scan("""{"note":"4242 4242 4242 4242"}""");
        result.Detected.ShouldBeTrue();

        foreach (var property in typeof(CardDetectionResult).GetProperties())
        {
            var value = property.GetValue(property.GetMethod!.IsStatic ? null : result);
            var digitsOnly = new string((value?.ToString() ?? string.Empty).Where(char.IsAsciiDigit).ToArray());
            digitsOnly.ShouldNotContain("4242", customMessage: property.Name);
        }

        typeof(CardDetectionResult).GetProperties().Select(p => p.PropertyType)
            .ShouldBeSubsetOf([typeof(bool), typeof(string), typeof(CardDetectionResult)]);
    }

    [Fact]
    public void Reports_array_indexes_and_quoted_names_in_the_path()
    {
        Scan("""{"items":[1,true,null,{"x":0},["a"],{"card number":"4242424242424242"}]}""")
            .FieldPath.ShouldBe("$.items[5]['card number']");
        Scan("""{"it's":{"9lives":{"":{"back\\slash":"4242424242424242"}}}}""")
            .FieldPath.ShouldBe("""$['it\'s']['9lives']['']['back\\slash']""");
        Scan("""{"_ok_1":"4242424242424242"}""").FieldPath.ShouldBe("$._ok_1");
    }

    [Fact]
    public void An_exclusion_uses_the_reported_path_notation()
    {
        var body = """{"items":[{"card number":"4242424242424242"}]}""";
        var reported = Scan(body).FieldPath!;

        Scan(body, reported).Detected.ShouldBeFalse();
    }

    [Fact]
    public void A_scalar_body_is_reported_at_the_root()
    {
        Scan("\"4242424242424242\"").FieldPath.ShouldBe("$");
        Scan("4242424242424242").FieldPath.ShouldBe("$");
        Scan("\"4242424242424242\"", "$").Detected.ShouldBeFalse();
    }

    [Fact]
    public void Detects_a_number_written_with_JSON_escapes() =>
        Scan("""{"n":"4242424242424242"}""").Detected.ShouldBeTrue();

    [Fact]
    public void A_body_that_is_not_JSON_is_scanned_whole_and_reported_at_the_root()
    {
        Scan("card=4242-4242-4242-4242&amount=10").FieldPath.ShouldBe("$");
        Scan("card=none&amount=10").Detected.ShouldBeFalse();
        Scan(string.Empty).Detected.ShouldBeFalse();
    }

    [Fact]
    public void Finds_a_card_number_inside_a_longer_chain_of_groups()
    {
        // The chain has 24 digits; its first four groups are a card number.
        Scan("""{"n":"4242 4242 4242 4242 1234 99"}""").Detected.ShouldBeTrue();
        // A card number glued to letters is still a card number.
        Scan("""{"n":"ref4242424242424242x"}""").Detected.ShouldBeTrue();
    }

    [Theory]
    [InlineData("4242  4242  4242  4242")]   // two spaces between groups
    [InlineData("4242 - 4242 - 4242 - 4242")]
    [InlineData("4242.4242.4242.4242")]
    [InlineData("4242 4242 4242 420")]       // 15 digits, fails Luhn
    public void Groups_join_only_across_a_single_space_or_dash(string text) =>
        Scan($$$"""{"n":"{{{text}}}"}""").Detected.ShouldBeFalse();

    [Fact]
    public void A_trailing_separator_ends_the_chain() =>
        Scan("""{"n":"4242 4242 4242 4242- and more"}""").Detected.ShouldBeTrue();

    [Fact]
    public void A_20_digit_group_is_never_cut_into_a_16_digit_match() =>
        Scan("""{"n":"42424242424242420000"}""").Detected.ShouldBeFalse();

    [Fact]
    public void A_null_exclusion_set_scans_everything() =>
        CardNumberDetector.Scan(Encoding.UTF8.GetBytes("""{"a":"4242424242424242"}"""), null).Detected.ShouldBeTrue();

    [Fact]
    public void None_is_not_detected()
    {
        CardDetectionResult.None.Detected.ShouldBeFalse();
        CardDetectionResult.None.FieldPath.ShouldBeNull();
        CardDetectionResult.None.ReasonCode.ShouldBeNull();
    }

    private static CardDetectionResult Scan(string body, params string[] excluded) =>
        CardNumberDetector.Scan(Encoding.UTF8.GetBytes(body), new HashSet<string>(excluded, StringComparer.Ordinal));

    private static string Grouped(string number, char separator) =>
        string.Join(separator, number.Chunk(4).Select(chunk => new string(chunk)));
}
