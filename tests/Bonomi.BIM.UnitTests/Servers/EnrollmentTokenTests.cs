using Bonomi.BIM.Domain.Servers;

namespace Bonomi.BIM.UnitTests.Servers;

[Trait("Req", "RF023")]
public class EnrollmentTokenTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Issue_returns_plain_text_once_and_stores_only_hash()
    {
        var (token, plainText) = EnrollmentToken.Issue(Now, TimeSpan.FromHours(1));

        Assert.False(string.IsNullOrWhiteSpace(plainText));
        Assert.True(plainText.Length >= 32);
        Assert.NotEqual(plainText, token.Hash);
        Assert.Equal(64, token.Hash.Length); // SHA-256 hex
        Assert.Equal(Now.AddHours(1), token.ExpiresAt);
    }

    [Fact]
    public void Two_issued_tokens_are_different()
    {
        var (_, a) = EnrollmentToken.Issue(Now, TimeSpan.FromHours(1));
        var (_, b) = EnrollmentToken.Issue(Now, TimeSpan.FromHours(1));
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void Matches_only_the_right_plain_text_before_expiration()
    {
        var (token, plainText) = EnrollmentToken.Issue(Now, TimeSpan.FromHours(1));

        Assert.True(token.IsValid(plainText, Now.AddMinutes(30)));
        Assert.False(token.IsValid("wrong", Now.AddMinutes(30)));
        Assert.False(token.IsValid(plainText, Now.AddHours(1).AddSeconds(1)));
    }

    [Fact]
    public void Used_token_is_no_longer_valid()
    {
        var (token, plainText) = EnrollmentToken.Issue(Now, TimeSpan.FromHours(1));

        var used = token.MarkUsed(Now);

        Assert.False(used.IsValid(plainText, Now));
    }
}
