using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Core.Entities;

/// <summary>
/// Handoff 02 (D11): historial append-only de la tasa BCV. Antes era una fila por día (PK Date);
/// ahora cada cambio es un evento con su propio Id/SyncId, timestamp efectivo y origen. La tasa
/// vigente se resuelve por mayor <see cref="EffectiveAtUtc"/> (empate <see cref="CreatedAtUtc"/>)
/// dentro de la fecha, o por la última fecha anterior si el día no tiene registros.
/// </summary>
public class ExchangeRateHistory
{
    public int Id { get; set; }

    public Guid SyncId { get; set; } = Guid.CreateVersion7();

    [Column(TypeName = "date")]
    public DateOnly Date { get; set; }

    [Column(TypeName = "decimal(18,4)")]
    public decimal Rate { get; set; }

    public DateTime EffectiveAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Legacy (backfill) | Bcv (job) | Manual (endpoint administrativo).</summary>
    [Required]
    [StringLength(16)]
    public string Source { get; set; } = "Manual";

    /// <summary>Se conserva como fecha de última modificación para las vistas existentes.</summary>
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
