using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Core.Entities;

public class ExchangeRateHistory
{
    [Key]
    [Column(TypeName = "date")]
    public DateOnly Date { get; set; }

    [Column(TypeName = "decimal(18,4)")]
    public decimal Rate { get; set; }

    /// <summary>
    /// Lote 12 (S5): una tasa cargada manualmente por un Admin queda protegida frente al job
    /// automático del BCV. El default false conserva el comportamiento de las filas históricas.
    /// </summary>
    public bool IsManualOverride { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
