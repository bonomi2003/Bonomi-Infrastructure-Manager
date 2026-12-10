using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bonomi.BIM.Contracts.Users;
using Bonomi.BIM.Domain.Audit;
using Bonomi.BIM.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Bonomi.BIM.Api.Tests;

/// <summary>Checkpoint assinado da auditoria pela API (R2, SDD §26, D36–D37).</summary>
[Trait("Req", "RNF012")]
public sealed class AuditCheckpointApiTests(BimApiFactory factory) : IClassFixture<BimApiFactory>
{
    [Fact]
    public async Task Checkpoint_signs_the_head_and_verification_catches_a_rewritten_entry()
    {
        var admin = await factory.CreateAdminClientAsync();
        await admin.PostAsJsonAsync("/api/v1/users", new CreateUserRequest($"cp-{Guid.NewGuid():N}@bim.test", "0perator!Senha-Forte", ["Operator"]));

        var created = await admin.PostAsync("/api/v1/audit/checkpoints", null);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var cp = await created.Content.ReadFromJsonAsync<JsonElement>();
        var seq = cp.GetProperty("sequence").GetInt64();
        Assert.True(seq > 0);

        var export = await admin.GetFromJsonAsync<JsonElement>("/api/v1/audit/checkpoints");
        Assert.Contains("BEGIN PUBLIC KEY", export.GetProperty("publicKeyPem").GetString());
        Assert.Contains(export.GetProperty("items").EnumerateArray(), i => i.GetProperty("sequence").GetInt64() == seq);

        var ok = await admin.GetFromJsonAsync<JsonElement>("/api/v1/audit/verify");
        Assert.True(ok.GetProperty("chainValid").GetBoolean());
        Assert.True(ok.GetProperty("checkpointsValid").GetBoolean(), ok.ToString());
        Assert.True((await admin.GetFromJsonAsync<JsonElement>("/api/v1/audit?take=5")).GetProperty("chainValid").GetBoolean());

        // Alguém com acesso ao banco troca o ator de um registro já assinado e recalcula o hash dele e dos seguintes.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BimDbContext>();
            var all = await db.AuditLogs.OrderBy(a => a.Sequence).ToListAsync();
            db.AuditLogs.RemoveRange(all);
            await db.SaveChangesAsync();
            AuditEntry? prev = null;
            foreach (var e in all)
            {
                var forged = AuditEntry.Create(prev, e.Sequence == 1 ? "invasor" : e.Actor, e.Origin, e.Action, e.Target, e.Result, e.Details, e.At);
                db.AuditLogs.Add(forged);
                prev = forged;
            }
            await db.SaveChangesAsync();
        }

        var bad = await admin.GetFromJsonAsync<JsonElement>("/api/v1/audit/verify");
        Assert.True(bad.GetProperty("chainValid").GetBoolean());
        Assert.False(bad.GetProperty("checkpointsValid").GetBoolean());
        Assert.Contains("reescrita", bad.GetProperty("problem").GetString());
    }

    [Fact]
    public async Task Verification_needs_audit_read()
    {
        var admin = await factory.CreateAdminClientAsync();
        var email = $"noaudit-{Guid.NewGuid():N}@bim.test";
        await admin.PostAsJsonAsync("/api/v1/users", new CreateUserRequest(email, "N0audit!Senha-Forte", ["Approver"]));
        var approver = await factory.CreateClientForAsync(email, "N0audit!Senha-Forte");
        Assert.Equal(HttpStatusCode.Forbidden, (await approver.GetAsync("/api/v1/audit/verify")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await approver.PostAsync("/api/v1/audit/checkpoints", null)).StatusCode);
    }
}
