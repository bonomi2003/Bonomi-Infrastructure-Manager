using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Domain;
using Bonomi.BIM.Infrastructure.Persistence;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Bonomi.BIM.Api;

/// <summary>Converte exceções de negócio em ProblemDetails (RFC 9457).</summary>
internal sealed class BimExceptionHandler(IProblemDetailsService problems) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext ctx, Exception ex, CancellationToken ct)
    {
        var (status, title) = ex switch
        {
            DomainException => (StatusCodes.Status400BadRequest, "Regra de negócio violada"),
            NotFoundException => (StatusCodes.Status404NotFound, "Recurso não encontrado"),
            ConflictException => (StatusCodes.Status409Conflict, "Conflito com o estado atual"),
            ForbiddenException => (StatusCodes.Status403Forbidden, "Operação não permitida"),
            UnauthorizedAgentException => (StatusCodes.Status401Unauthorized, "Agente não autorizado"),
            _ => (0, "")
        };
        if (status == 0) return false;

        ctx.Response.StatusCode = status;
        return await problems.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = ctx,
            ProblemDetails = new ProblemDetails { Status = status, Title = title, Detail = ex.Message }
        });
    }
}

internal sealed class DatabaseHealthCheck(BimDbContext db) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
        => await db.Database.CanConnectAsync(ct)
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy("Banco central indisponível.");
}
