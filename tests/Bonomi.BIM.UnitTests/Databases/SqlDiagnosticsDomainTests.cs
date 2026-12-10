using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Databases;

namespace Bonomi.BIM.UnitTests.Databases;

/// <summary>Sprint 15 (SDD §25): opções do banco, bloqueios e banco novo.</summary>
[Trait("Module", "MOD-06")]
public class SqlDiagnosticsDomainTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static SqlDatabase Db(bool? autoClose = false, bool? autoShrink = false, string? pageVerify = "CHECKSUM", int? blocked = 0, int? longest = 0)
        => DatabaseInventory.Reconcile(Guid.NewGuid(), [], [new DatabaseSnapshot("SQLEXPRESS", "16.0", "Express", 4, "LabDb", "ONLINE", "FULL",
            1, 1, 1, 0, new DatabaseOptions(autoClose, autoShrink, pageVerify, blocked, longest))], Now).Added.Single();

    [Fact, Trait("Req", "RF055")]
    public void Healthy_options_have_no_warnings()
    {
        var d = Db();
        Assert.Empty(d.OptionWarnings);
        Assert.False(d.NeedsOptionFix);
    }

    [Fact, Trait("Req", "RF055")]
    public void Auto_close_auto_shrink_and_page_verify_are_warned()
    {
        var d = Db(autoClose: true, autoShrink: true, pageVerify: "TORN_PAGE_DETECTION");

        Assert.Equal(["AUTO_CLOSE ligado", "AUTO_SHRINK ligado", "PAGE_VERIFY TORN_PAGE_DETECTION"], d.OptionWarnings);
        Assert.True(d.NeedsOptionFix);
        Assert.True(d.AutoClose);
    }

    [Fact]
    public void Old_agents_without_options_report_nothing()
    {
        var d = DatabaseInventory.Reconcile(Guid.NewGuid(), [], [new DatabaseSnapshot("I", "16", "Std", 2, "X", "ONLINE", "FULL", 1, 1, 1, 0)], Now).Added.Single();
        Assert.Null(d.AutoClose);
        Assert.Null(d.BlockedSessions);
        Assert.Empty(d.OptionWarnings);
    }

    [Fact, Trait("Req", "RF054")]
    public void Blocking_is_kept_per_database()
    {
        var d = Db(blocked: 3, longest: 45);
        Assert.Equal(3, d.BlockedSessions);
        Assert.Equal(45, d.LongestBlockSeconds);
    }

    [Theory, Trait("Req", "RF056")]
    [InlineData("FiadoDigital", "FULL", null)]
    [InlineData("relatorios_2027", "SIMPLE", "Latin1_General_CI_AI")]
    [InlineData("a-b", "BULK_LOGGED", null)]
    public void New_database_accepts_valid_names(string name, string model, string? collation)
    {
        var spec = NewDatabaseSpec.Create(name, model, collation, ["Latin1_General_CI_AI", "SQL_Latin1_General_CP1_CI_AS"]);
        Assert.Equal(name, spec.Name);
        Assert.Equal(model, spec.RecoveryModel);
        Assert.Equal(collation, spec.Collation);
    }

    [Theory, Trait("Req", "RF056")]
    [InlineData("", "FULL", null)]
    [InlineData("x]; DROP DATABASE LabDb; --", "FULL", null)]
    [InlineData("master", "FULL", null)]
    [InlineData("tempdb", "FULL", null)]
    [InlineData("ok", "WHATEVER", null)]
    [InlineData("ok", "FULL", "Klingon_CI_AS")]
    public void New_database_rejects_bad_input(string name, string model, string? collation)
        => Assert.Throws<DomainException>(() => NewDatabaseSpec.Create(name, model, collation, ["Latin1_General_CI_AI"]));

    [Fact]
    public void New_database_name_must_not_exist_on_the_server()
        => Assert.Throws<DomainException>(() => NewDatabaseSpec.Create("LabDb", "FULL", null, [], existing: ["labdb"]));
}
