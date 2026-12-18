using Sales.Module.Entities;
using System.Text.Json.Serialization;

namespace Sales.Module.DTOs;

public sealed record CashDrawerSessionResponseDto
{
    public int Id { get; init; }
    public DateTime OpenedAt { get; init; }
    public DateTime OpenedAtLocal { get; init; }
    public DateTime? ClosedAt { get; init; }
    public DateTime? ClosedAtLocal { get; init; }
    public CashDrawerStatus Status { get; init; }
    public decimal OpeningBalanceLocal { get; init; }
    public decimal OpeningBalanceUsd { get; init; }
    public decimal OpeningExchangeRate { get; init; }
    public decimal? ClosingBalanceLocal { get; init; }
    public decimal? ClosingBalanceUsd { get; init; }
    public decimal? ClosingExchangeRate { get; init; }
    public IReadOnlyList<CashTransactionResponseDto> Transactions { get; init; } = [];

    /// <summary>
    /// Lote 21 (S6): physical income total over the whole session, excluding the opening snapshot.
    /// The active-session payload exposes only the most recent rows, so totals must come from SQL.
    /// </summary>
    public decimal TotalPhysicalIncomeLocal { get; init; }

    /// <summary>
    /// Lote 21 (S6): physical expense total over the whole session, excluding the closing snapshot.
    /// </summary>
    public decimal TotalPhysicalExpenseLocal { get; init; }

    /// <summary>
    /// 8.212-WU2: per-method physical balances. It stays null (and is omitted from JSON) for
    /// sessions created before WU1, preserving the legacy active-session payload byte-for-byte.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PhysicalMethodBalanceDto>? PhysicalMethodBalances { get; init; }

    /// <summary>
    /// S1/S2: resumen físico por moneda activa (local primero). El cliente no debe recalcular
    /// conversiones ni atribuciones cuando este bloque está presente.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<CurrencySessionSummaryDto>? CurrencySummaries { get; init; }

    // Unified closure control center (S3): shift-scoped operational lock state exposed on every
    // active-session read. Additive properties keep legacy JSON field assertions working.
    public bool IsCashOperationsLocked { get; init; }
    public DateTime? CashLockedAtUtc { get; init; }
    public int? CashLockedByUserId { get; init; }
    public string? CashLockedByName { get; init; }
    public bool IsSalesLocked { get; init; }
    public DateTime? SalesLockedAtUtc { get; init; }
    public int? SalesLockedByUserId { get; init; }
    public string? SalesLockedByName { get; init; }
}

/// <summary>
/// Lote 21 (S6): minimal active-session projection for callers that only need the session identity,
/// timestamps and opening snapshot. Reads those columns in one projection, without Includes and
/// without balance queries.
/// </summary>
public sealed record CashDrawerSessionHeaderDto
{
    public int Id { get; init; }
    public DateTime OpenedAt { get; init; }
    public CashDrawerStatus Status { get; init; }
    public decimal OpeningBalanceLocal { get; init; }
    public decimal OpeningBalanceUsd { get; init; }
    public decimal OpeningExchangeRate { get; init; }
    public bool IsCashOperationsLocked { get; init; }
    public DateTime? CashLockedAtUtc { get; init; }
    public int? CashLockedByUserId { get; init; }
    public string? CashLockedByName { get; init; }
    public bool IsSalesLocked { get; init; }
    public DateTime? SalesLockedAtUtc { get; init; }
    public int? SalesLockedByUserId { get; init; }
    public string? SalesLockedByName { get; init; }
}
