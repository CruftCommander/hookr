using System.Text;
using HookR.Core.Dedup;
using Shouldly;

namespace HookR.Core.Tests.Dedup;

public sealed class JsonFieldPathTests
{
    [Theory]
    [InlineData("$.id")]
    [InlineData("$.event_id")]
    [InlineData("$.data.object.id")]
    [InlineData("$.x-request-id")]
    public void A_dollar_followed_by_name_segments_parses(string text)
    {
        JsonFieldPath.TryParse(text, out var path).ShouldBeTrue();

        path!.Text.ShouldBe(text);
        path.ToString().ShouldBe(text);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("$")]
    [InlineData("id")]
    [InlineData("$.")]
    [InlineData("$..id")]
    [InlineData("$.items[0]")]
    [InlineData("$.a b")]
    [InlineData("$['id']")]
    public void Anything_else_does_not_parse(string? text)
    {
        JsonFieldPath.TryParse(text, out var path).ShouldBeFalse();

        path.ShouldBeNull();
    }

    [Fact]
    public void Parse_returns_a_valid_path_and_rejects_an_invalid_one()
    {
        JsonFieldPath.Parse("$.id").Text.ShouldBe("$.id");
        Should.Throw<ArgumentException>(() => JsonFieldPath.Parse("id"));
    }

    [Theory]
    [InlineData("""{"id":"evt_1"}""", "$.id", "evt_1")]
    [InlineData("""{"id":42}""", "$.id", "42")]
    [InlineData("""{"id":4.50}""", "$.id", "4.50")]
    [InlineData("""{"data":{"object":{"id":"in_9"}}}""", "$.data.object.id", "in_9")]
    public void ReadScalar_returns_a_string_or_the_text_of_a_number(string json, string text, string expected) =>
        Read(json, text).ShouldBe(expected);

    [Theory]
    [InlineData("""{"other":"x"}""", "$.id")]           // missing
    [InlineData("""{"id":null}""", "$.id")]
    [InlineData("""{"id":true}""", "$.id")]
    [InlineData("""{"id":{"v":1}}""", "$.id")]
    [InlineData("""{"id":["a"]}""", "$.id")]
    [InlineData("""{"data":"flat"}""", "$.data.id")]   // a segment through a non-object
    [InlineData("""["id"]""", "$.id")]                  // root is not an object
    [InlineData("token=abc&text=hi", "$.id")]            // a form body
    [InlineData("""{"id":"tr""", "$.id")]               // truncated JSON
    [InlineData("", "$.id")]
    public void ReadScalar_returns_null_when_there_is_no_scalar_at_the_path(string json, string text) =>
        Read(json, text).ShouldBeNull();

    private static string? Read(string json, string text)
    {
        JsonFieldPath.TryParse(text, out var path).ShouldBeTrue();
        return path!.ReadScalar(Encoding.UTF8.GetBytes(json));
    }
}
