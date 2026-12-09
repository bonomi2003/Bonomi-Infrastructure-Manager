using Bonomi.BIM.Domain.Failover;

namespace Bonomi.BIM.UnitTests.Failover;

[Trait("Req", "RF107")]
public class QuorumEvaluatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 15, 0, 0, TimeSpan.Zero);
    private static readonly Guid A = Guid.NewGuid(), B = Guid.NewGuid(), C = Guid.NewGuid(), Primary = Guid.NewGuid();
    private static readonly Guid[] Voters = { A, B, C };

    private static QuorumVote Down(Guid voter, int ageSeconds = 1) => new(voter, Primary, true, Now.AddSeconds(-ageSeconds));

    [Fact]
    public void Strict_majority_reaches_quorum()
    {
        Assert.True(QuorumEvaluator.Evaluate(Voters, new[] { Down(A), Down(B) }, Now, TimeSpan.FromSeconds(30)).Reached);
        Assert.False(QuorumEvaluator.Evaluate(Voters, new[] { Down(A) }, Now, TimeSpan.FromSeconds(30)).Reached);
    }

    [Fact]
    public void Duplicate_votes_count_once()
        => Assert.False(QuorumEvaluator.Evaluate(Voters, new[] { Down(A), Down(A) }, Now, TimeSpan.FromSeconds(30)).Reached);

    [Fact]
    public void Unknown_voters_are_ignored()
        => Assert.False(QuorumEvaluator.Evaluate(Voters, new[] { Down(A), Down(Guid.NewGuid()) }, Now, TimeSpan.FromSeconds(30)).Reached);

    [Fact]
    public void Stale_votes_are_ignored()
        => Assert.False(QuorumEvaluator.Evaluate(Voters, new[] { Down(A), Down(B, ageSeconds: 120) }, Now, TimeSpan.FromSeconds(30)).Reached);

    [Fact]
    public void Votes_saying_primary_is_up_do_not_count()
    {
        var up = new QuorumVote(B, Primary, false, Now);
        Assert.False(QuorumEvaluator.Evaluate(Voters, new[] { Down(A), up }, Now, TimeSpan.FromSeconds(30)).Reached);
    }

    [Fact]
    public void Even_number_of_voters_needs_more_than_half()
    {
        var d = Guid.NewGuid();
        var four = new[] { A, B, C, d };
        Assert.False(QuorumEvaluator.Evaluate(four, new[] { Down(A), Down(B) }, Now, TimeSpan.FromSeconds(30)).Reached);
        Assert.True(QuorumEvaluator.Evaluate(four, new[] { Down(A), Down(B), Down(C) }, Now, TimeSpan.FromSeconds(30)).Reached);
    }

    [Fact]
    public void Requires_at_least_three_voters()
        => Assert.Throws<Bonomi.BIM.Domain.DomainException>(() =>
            QuorumEvaluator.Evaluate(new[] { A, B }, new[] { Down(A), Down(B) }, Now, TimeSpan.FromSeconds(30)));
}
