using Bonomi.BIM.Domain;
using Bonomi.BIM.Domain.Alerts;

namespace Bonomi.BIM.UnitTests.Alerts;

/// <summary>Canal WhatsApp pela Evolution API (RF129, SDD §27, D38–D40).</summary>
[Trait("Req", "RF129")]
public sealed class WhatsAppChannelTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static NotificationChannel Configure(string baseUrl = "https://evo.bonomi.com.br", string to = "5511999998888", string? key = "prot:chave",
        string instance = "bonomi")
    {
        var c = NotificationChannel.Create(NotificationChannelKind.WhatsApp, Now);
        c.Configure(true, new Dictionary<string, string> { ["baseUrl"] = baseUrl, ["instance"] = instance, ["to"] = to }, key, Now);
        return c;
    }

    [Fact]
    public void Valid_channel_keeps_its_settings()
    {
        var c = Configure(to: "5511999998888, 120363025246125486@g.us");
        Assert.True(c.Enabled);
        Assert.Equal("bonomi", c.Settings["instance"]);
        Assert.Equal(["5511999998888", "120363025246125486@g.us"], NotificationChannel.WhatsAppRecipients(c.Settings["to"]));
    }

    [Theory]
    [InlineData("http://localhost:8080")]
    [InlineData("http://127.0.0.1:8080")]
    [InlineData("http://10.0.0.5:8080")]
    [InlineData("http://192.168.1.20")]
    [InlineData("http://172.20.0.3:8080")]
    [InlineData("http://evolution-api:8080")]
    public void Plain_http_is_accepted_only_for_internal_addresses(string url) => Assert.True(Configure(baseUrl: url).Enabled);

    [Theory]
    [InlineData("http://evo.bonomi.com.br")]
    [InlineData("http://8.8.8.8")]
    [InlineData("ftp://evo.bonomi.com.br")]
    [InlineData("evo.bonomi.com.br")]
    public void Public_http_or_invalid_urls_are_refused(string url)
        => Assert.Contains("HTTPS", Assert.Throws<DomainException>(() => Configure(baseUrl: url)).Message);

    [Theory]
    [InlineData("11999998888a")]
    [InlineData("123")]
    [InlineData("+55 11 99999-8888")]
    [InlineData("5511999998888,abc@g.us")]
    public void Invalid_recipients_are_refused(string to)
        => Assert.Contains("destino", Assert.Throws<DomainException>(() => Configure(to: to)).Message);

    [Fact]
    public void Api_key_and_instance_are_required()
    {
        Assert.Contains("chave", Assert.Throws<DomainException>(() => Configure(key: null)).Message);
        Assert.Contains("instance", Assert.Throws<DomainException>(() => Configure(instance: "")).Message);
    }

    [Fact]
    public void Disabled_channel_can_be_saved_incomplete()
    {
        var c = NotificationChannel.Create(NotificationChannelKind.WhatsApp, Now);
        c.Configure(false, new Dictionary<string, string>(), null, Now);
        Assert.False(c.Enabled);
    }
}
