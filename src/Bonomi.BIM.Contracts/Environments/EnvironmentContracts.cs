namespace Bonomi.BIM.Contracts.Environments;

public sealed record EnvironmentDto(Guid Id, Guid ProjectId, string ProjectName, string Name, string Kind, string? Description,
    int Servers, int Applications);

public sealed record ProjectDto(Guid Id, string Name, string Company, string? Description, IReadOnlyList<EnvironmentDto> Environments);

public sealed record SaveProjectRequest(string Name, string? Company, string? Description);

public sealed record SaveEnvironmentRequest(Guid ProjectId, string Name, string Kind, string? Description);
