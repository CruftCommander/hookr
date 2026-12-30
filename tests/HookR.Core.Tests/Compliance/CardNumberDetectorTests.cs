using System.Globalization;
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
    public void A_wildcard_index_excludes_the_field_in_every_element_and_nothing_else()
    {
        const string Id = """{"id":4242424242424242,"note":"ok"}""";
        const string Flagged = """{"id":4242424242424242,"note":"4242424242424242"}""";

        Scan($$"""{"items":[{{Id}},{{Id}},{{Id}},{{Id}},{{Id}},{{Id}},{{Id}},{{Id}}]}""", "$.items[*].id").Detected.ShouldBeFalse();
        Scan($$"""{"items":[{{Id}},{{Id}},{{Id}},{{Id}},{{Id}},{{Id}},{{Id}},{{Flagged}}]}""", "$.items[*].id")
            .FieldPath.ShouldBe("$.items[7].note");
    }

    [Theory]
    [InlineData("$.a[*].b[*].id", """{"a":[{"b":[{"id":"N"}]},{"b":[{"id":"N"},{"id":"N"}]}]}""")]   // nested arrays
    [InlineData("$.a[*].b[1].id", """{"a":[{"b":[{"id":"x"},{"id":"N"}]}]}""")]                      // with an exact index
    [InlineData("$[*].id", """[{"id":"N"},{"id":"N"}]""")]                                           // the body is an array
    [InlineData("$[*][*]", """[["N"],["x","N"]]""")]                                                 // an array of arrays
    [InlineData("$.ids[*]", """{"ids":["x","N"]}""")]                                                // the elements themselves
    [InlineData("$.a[*].b", """{"a":[{"b":{"c":["N"]}}]}""")]                                        // everything under the field
    [InlineData("$['line items'][*]['it\\'s']", """{"line items":[{"it's":"N"}]}""")]                // quoted names
    [InlineData("$['a[*]'][*]", """{"a[*]":["N"]}""")]                                               // a name that holds [*]
    public void A_wildcard_index_works_at_any_depth(string excluded, string body) =>
        Scan(body.Replace("N", "4242424242424242", StringComparison.Ordinal), excluded).Detected.ShouldBeFalse();

    [Theory]
    [InlineData("$.a[*].id", """{"a":{"id":"N"}}""", "$.a.id")]                 // an object, not an array
    [InlineData("$.a[*]", """{"a":{"*":"N"}}""", "$.a['*']")]                   // a property named *
    [InlineData("$.a[*].id", """{"a":[{"id2":"N"}]}""", "$.a[0].id2")]          // a longer name
    [InlineData("$.a[*].id2", """{"a":[{"id":"N"}]}""", "$.a[0].id")]           // a shorter name
    [InlineData("$.a[*].b.id", """{"a":[{"b":"N"}]}""", "$.a[0].b")]            // the parent of the excluded field
    [InlineData("$.a[*].b", """{"c":[{"b":"N"}]}""", "$.c[0].b")]               // another list
    [InlineData("$['a[*]']", """{"a":["N"]}""", "$.a[0]")]                      // [*] in a quoted name is not a wildcard
    [InlineData("x[*]", """["N"]""", "$[0]")]                                   // no leading $; startup refuses this one
    [InlineData("$[*]", "\"N\"", "$")]                                          // a scalar body
    public void A_wildcard_index_matches_only_an_array_index_at_its_own_position(string excluded, string body, string reported) =>
        Scan(body.Replace("N", "4242424242424242", StringComparison.Ordinal), excluded).FieldPath.ShouldBe(reported);

    [Fact]
    public void Exact_and_wildcard_exclusions_work_together()
    {
        var body = """{"ref":"4242424242424242","items":[{"id":"4242424242424242"}],"note":"4242424242424242"}""";

        Scan(body, "$.ref", "$.items[*].id").FieldPath.ShouldBe("$.note");
        Scan(body, "$.ref", "$.items[*].id", "$.note").Detected.ShouldBeFalse();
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

    [Theory]
    [InlineData("text=my+card+is+4242+4242+4242+4242")]                                                       // a Slack slash command
    [InlineData("text=my%20card%20is%204242%204242%204242%204242")]
    [InlineData("text=4242%2D4242%2d4242-4242")]                                                               // encoded dashes, in either case
    [InlineData("text=card%204242424242424242")]
    [InlineData("payload=%7B%22n%22%3A%224242424242424242%22%7D")]                                             // a Slack interaction
    [InlineData("payload=%7B%22id%22%3A%2246075d07-1216-4fd4-8452-4160156265c8%22%2C%22n%22%3A%224242+4242+4242+4242%22%7D")]
    [InlineData("text=%34%32%34%32424242424242")]                                                              // encoded digits
    public void Detects_a_card_number_in_a_form_encoded_body(string body) =>
        Scan(body).FieldPath.ShouldBe("$");

    [Theory]
    [InlineData("text=4242424242424242%30")]   // decoded, a 17-digit number
    [InlineData("text=4242424242424242+1")]
    public void A_card_number_in_the_undecoded_body_is_still_detected(string body) =>
        Scan(body).FieldPath.ShouldBe("$");

    [Theory]
    [InlineData("command=%2Fdeploy&text=build+4711+to+staging&user_name=jo")]
    [InlineData("text=4242%2B4242%2B4242%2B4242")]      // a literal plus joins no groups, in JSON or here
    [InlineData("text=4242++4242++4242++4242")]         // two spaces between groups
    [InlineData("a=4242&b=4242&c=4242&d=4242")]
    [InlineData("commit=99dce6cfd38d1dfaa68f079e91a5386509332399&at=now+then")]
    public void Does_not_flag_a_form_encoded_body_with_no_card_number(string body) =>
        Scan(body).Detected.ShouldBeFalse();

    [Theory]
    [InlineData("100%")]
    [InlineData("%4")]
    [InlineData("%zz")]
    [InlineData("%%%+%")]
    [InlineData("%FF%C3+%00")]                          // decodes to bytes that are not UTF-8
    public void A_broken_escape_is_left_alone_and_the_rest_is_still_scanned(string broken)
    {
        Scan($"a={broken}&text=none").Detected.ShouldBeFalse();
        Scan($"a={broken}&text=4242+4242+4242+4242").Detected.ShouldBeTrue();
    }

    [Fact]
    public void A_body_that_is_not_UTF_8_never_throws()
    {
        byte[] notUtf8 = [0xFF, 0xC3, (byte)'%', 0xFE, (byte)'+', 0x00];

        CardNumberDetector.Scan(notUtf8).Detected.ShouldBeFalse();
        CardNumberDetector.Scan([.. notUtf8, .. "&text=4242+4242+4242+4242"u8]).Detected.ShouldBeTrue();
    }

    [Fact]
    public void A_JSON_body_is_not_form_decoded() =>
        Scan("""{"text":"4242+4242+4242+4242"}""").Detected.ShouldBeFalse();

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

    // Random values, found by sampling, that each hold a digit run with a card prefix that passes Luhn. The check used
    // to flag every one, so HookR threw the event's payload away (card P-01).
    [Theory]
    [InlineData("e300bae27e904d63b25800865493369e")]                                   // GUID without hyphens
    [InlineData("46075d07-1216-4fd4-8452-4160156265c8")]                               // GUID, match across groups
    [InlineData("46075D07-1216-4FD4-8452-4160156265C8")]
    [InlineData("99dce6cfd38d1dfaa68f079e91a5386509332399")]                           // SHA-1
    [InlineData("99DCE6CFD38D1DFAA68F079E91A5386509332399")]
    [InlineData("1a17fa35f51db0254c9883b2641396889817d1f67ca92890bbb7539db830878a")]   // SHA-256
    [InlineData("74a4691087563120e6f6f3cc")]                                           // 24-character object id
    public void Does_not_flag_a_hash_or_GUID_that_holds_card_shaped_digits(string id)
    {
        Scan($$$"""{"id":"{{{id}}}"}""").Detected.ShouldBeFalse("alone");
        Scan($$$"""{"url":"https://example.test/a/{{{id}}}/b?ref={{{id}}}"}""").Detected.ShouldBeFalse("in a URL");
        Scan($"id={id}&amount=10").Detected.ShouldBeFalse("in a body that is not JSON");
    }

    [Theory]
    [InlineData("23.419032987867965")]
    [InlineData("-0.3045173167737747")]
    [InlineData("0.3045173167737747e-3")]
    [InlineData("0.3045173167737747E2")]
    public void Does_not_flag_the_fraction_of_a_JSON_number(string number) =>
        Scan($$$"""{"latitude":{{{number}}}}""").Detected.ShouldBeFalse();

    [Theory]
    [InlineData("5500000000004")]     // 13 digits; Mastercard issues 16
    [InlineData("400000000000006")]   // 15 digits; Visa issues 13, 16, and 19
    [InlineData("6200000000000")]     // 13 digits; UnionPay issues 16 to 19
    public void Does_not_flag_a_Luhn_valid_number_whose_length_the_network_does_not_issue(string number) =>
        Scan($$$"""{"id":"{{{number}}}","n":{{{number}}}}""").Detected.ShouldBeFalse();

    // Prefix, then the lengths its network issues; the source is the table in tests/fixtures/card-numbers/README.md.
    [Theory]
    [InlineData("4", 13, 16, 19)]
    [InlineData("51", 16)]
    [InlineData("55", 16)]
    [InlineData("2221", 16)]
    [InlineData("2720", 16)]
    [InlineData("34", 15)]
    [InlineData("37", 15)]
    [InlineData("6011", 16, 17, 18, 19)]
    [InlineData("644", 16, 17, 18, 19)]
    [InlineData("649", 16, 17, 18, 19)]
    [InlineData("65", 16, 17, 18, 19)]
    [InlineData("30", 14, 15, 16, 17, 18, 19)]
    [InlineData("36", 14, 15, 16, 17, 18, 19)]
    [InlineData("38", 14, 15, 16, 17, 18, 19)]
    [InlineData("39", 14, 15, 16, 17, 18, 19)]
    [InlineData("3528", 16, 17, 18, 19)]
    [InlineData("3589", 16, 17, 18, 19)]
    [InlineData("62", 16, 17, 18, 19)]
    public void Flags_a_prefix_only_at_the_lengths_its_network_issues(string prefix, params int[] issued)
    {
        for (var length = 12; length <= 20; length++)
        {
            var number = LuhnValid(prefix, length);

            Scan($$$"""{"n":"{{{number}}}"}""").Detected.ShouldBe(issued.Contains(length), number);
        }
    }

    [Theory]
    [InlineData("ref4242424242424242x")]
    [InlineData("visa4242424242424242")]
    [InlineData("visa4242 4242 4242 4242")]
    [InlineData("4242424242424242exp1227")]
    [InlineData("card%3A4242424242424242")]                  // an encoded colon
    [InlineData("%B4242424242424242^DOE/JANE^2712101?")]     // card swipe, track 1
    [InlineData(";4242424242424242=27121010000000000000?")]  // card swipe, track 2
    [InlineData("4242424242424242D27122010000000000000F")]   // chip track 2: hex digits, but only two letters
    [InlineData("4242424242424242d27122010000000000000f")]
    public void Still_detects_a_card_number_that_touches_letters(string text) =>
        Scan($$$"""{"n":"{{{text}}}"}""").Detected.ShouldBeTrue();

    [Fact]
    public void Still_detects_a_card_number_in_JSON_nested_in_a_string() =>
        Scan("""{"payload":"{\"note\":\"line\\n4242424242424242\"}"}""").Detected.ShouldBeTrue();

    [Theory]
    [InlineData("4242424242424242.0")]
    [InlineData("4242424242424242e0")]
    [InlineData("4242424242424242E0")]
    [InlineData("-4242424242424242")]
    public void Still_detects_a_card_number_in_the_integer_part_of_a_JSON_number(string number) =>
        Scan($$$"""{"n":{{{number}}}}""").Detected.ShouldBeTrue();

    [Theory]
    [InlineData("99dce6cfd38d1dfaa68f079e91a5386509332399 4242424242424242")]
    [InlineData("4242 4242 4242 4242 99dce6cfd38d1dfaa68f079e91a5386509332399")]
    [InlineData("46075d07-1216-4fd4-8452-4160156265c8 4242 4242 4242 4242")]
    [InlineData("4242-4242-4242-4242-46075d07-1216-4fd4-8452-4160156265c8")]
    public void Still_detects_a_card_number_next_to_a_hash_or_GUID(string text) =>
        Scan($$$"""{"n":"{{{text}}}"}""").Detected.ShouldBeTrue();

    [Theory]
    [InlineData("4242424242424242abc01234", false)]                // 24 hex digits, three letters: an id
    [InlineData("4242424242424242abc0123", true)]                  // 23 characters
    [InlineData("4242424242424242ab012345", true)]                 // two letters
    [InlineData("4242424242424242abc01234g", true)]                // a letter outside a to f follows
    [InlineData("g4242424242424242abc01234", true)]
    [InlineData("_4242424242424242abc01234_", false)]              // punctuation ends a token
    [InlineData("42424242-4242-4242-0000-00000000000a", false)]    // GUID shape, one letter
    [InlineData("42424242-4242-4242-0000-000000000000", true)]     // no letter
    [InlineData("42424242-4242-4242-0000-00000000000g", true)]     // not hex
    [InlineData("42424242-4242-4242-0000-00000000000a1", true)]    // one digit too long
    [InlineData("42424242-4242-4242-0000_00000000000a", true)]     // not a hyphen
    [InlineData("42424242-4242-4242-0000-0000000000a", true)]      // one digit too short
    public void Only_a_whole_hash_or_GUID_hides_the_digits_inside_it(string text, bool detected) =>
        Scan($$$"""{"n":"{{{text}}}"}""").Detected.ShouldBe(detected);

    [Theory]
    [InlineData("SHA-1")]
    [InlineData("SHA-256")]
    [InlineData("GUID")]
    [InlineData("latitude")]
    public void Flags_none_of_100_000_random_values(string kind)
    {
        // Seeded, so a run always sees the same values.
        var random = new Random(20261229);
        for (var i = 0; i < 100_000; i++)
        {
            var value = kind switch
            {
                "SHA-1" => $"\"{RandomHex(random, 20)}\"",
                "SHA-256" => $"\"{RandomHex(random, 32)}\"",
                "GUID" => $"\"{RandomGuid(random)}\"",
                _ => ((random.NextDouble() * 180) - 90).ToString("R", CultureInfo.InvariantCulture),
            };

            Scan($$$"""{"v":{{{value}}}}""").Detected.ShouldBeFalse(value);
        }
    }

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

    /// <summary>The prefix, zeros, and the check digit that makes the whole number pass Luhn.</summary>
    private static string LuhnValid(string prefix, int length)
    {
        var number = prefix.PadRight(length - 1, '0');
        var sum = 0;
        for (var i = 0; i < number.Length; i++)
        {
            var digit = number[^(i + 1)] - '0';
            sum += i % 2 == 0 ? (digit * 2 / 10) + (digit * 2 % 10) : digit;
        }

        return number + (char)('0' + ((10 - (sum % 10)) % 10));
    }

    private static string RandomHex(Random random, int byteCount)
    {
        var bytes = new byte[byteCount];
        random.NextBytes(bytes);
        return Convert.ToHexStringLower(bytes);
    }

    private static Guid RandomGuid(Random random)
    {
        // Version 4, variant 1, as Guid.NewGuid makes them. Guid reads the version from the high byte of its third field.
        var bytes = new byte[16];
        random.NextBytes(bytes);
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }

    private static string Grouped(string number, char separator) =>
        string.Join(separator, number.Chunk(4).Select(chunk => new string(chunk)));
}
