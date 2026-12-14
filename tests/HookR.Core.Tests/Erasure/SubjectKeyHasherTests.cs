using System.Security.Cryptography;
using System.Text;
using HookR.Core.Erasure;
using Shouldly;

namespace HookR.Core.Tests.Erasure;

public sealed class SubjectKeyHasherTests
{
    private static readonly byte[] KeyOne = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static readonly byte[] KeyTwo = Enumerable.Range(101, 32).Select(i => (byte)i).ToArray();

    [Fact]
    public void Each_distinct_value_is_hashed_once_with_the_current_key()
    {
        var hasher = new SubjectKeyHasher(new Dictionary<int, byte[]> { [1] = KeyOne, [2] = KeyTwo }, currentVersion: 2);

        var keys = hasher.Hash(["a@example.test", "b@example.test", "a@example.test"]);

        keys.Count.ShouldBe(2);
        keys[0].KeyVersion.ShouldBe(2);
        keys[0].Hmac.ToArray().ShouldBe(HMACSHA256.HashData(KeyTwo, Encoding.UTF8.GetBytes("a@example.test")));
        keys[1].Hmac.ToArray().ShouldBe(HMACSHA256.HashData(KeyTwo, Encoding.UTF8.GetBytes("b@example.test")));
        hasher.CurrentVersion.ShouldBe(2);
    }

    [Fact]
    public void A_current_version_with_no_key_is_rejected() =>
        Should.Throw<ArgumentException>(() => new SubjectKeyHasher(new Dictionary<int, byte[]> { [1] = KeyOne }, currentVersion: 2))
            .Message.ShouldContain("version 2");

    [Fact]
    public void A_key_shorter_than_32_bytes_is_rejected_by_version_without_its_value()
    {
        var error = Should.Throw<ArgumentException>(() => new SubjectKeyHasher(new Dictionary<int, byte[]> { [1] = KeyOne, [3] = [1, 2, 3] }, currentVersion: 1));

        error.Message.ShouldContain("versions 3");
    }

    [Fact]
    public void Null_arguments_are_rejected()
    {
        Should.Throw<ArgumentNullException>(() => new SubjectKeyHasher(null!, 1));
        Should.Throw<ArgumentNullException>(() => new SubjectKeyHasher(new Dictionary<int, byte[]> { [1] = KeyOne }, 1).Hash(null!));
    }
}
