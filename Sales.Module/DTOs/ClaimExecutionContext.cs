using System;

namespace Sales.Module.DTOs;

/// <summary>
/// Contexto de reclamo transportado desde los controladores hacia las mutaciones protegidas.
/// </summary>
public sealed class ClaimExecutionContext
{
    public int? ActingUserId { get; init; }
    public Guid? ClaimToken { get; init; }
    public string? SessionId { get; init; }
    public string? Terminal { get; init; }
    public bool RequireActiveClaim { get; init; }
}
