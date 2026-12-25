using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Core.Entities;
using Core.Helpers;

namespace Sales.Module.Entities;

public enum SaleStatus
{
    Pending,
    Completed,
    Cancelled,
    OnHold,
    /// <summary>
    /// Handoff 03: venta offline aplicada sin descontar stock por conflicto de negativos (setting
    /// apagado). Se conserva completa para revisión; no participa de historial ni de cierres.
    /// </summary>
    Quarantined,

    /// <summary>
    /// Deuda de credito creada desde Cuentas por Cobrar: respalda la obligacion (Receivable) y
    /// conserva productos o concepto sin factura ni historial de ventas. Cada cobro se registra
    /// como una venta Completed independiente con linea de cobro; este documento queda oculto.
    /// </summary>
    CreditDebt
}

/// <summary>
/// Handoff 03: estado de aplicación del evento de sync. Null identifica ventas creadas localmente
/// en el hub (no originadas por un push) y preserva el comportamiento histórico.
/// </summary>
public enum SaleSyncStatus
{
    Applied = 0,
    Conflict = 1
}

/// <summary>
/// Paso 14 (S2): naturaleza persistida de la venta. El capital dispensado en un avance de
/// efectivo es movimiento de tesoreria, no ingreso por venta de mercancia; el discriminador
/// permite excluirlo de Ventas Netas y CMV sin reinterpretar los montos historicos.
/// </summary>
public enum SaleType
{
    Merchandise = 0,
    CashAdvance = 1,
    Service = 2
}

public class Sale
{
    public int Id { get; set; }

    public int? CustomerId { get; set; }
    public Customer? Customer { get; set; }
    
    [MaxLength(150)]
    public string? CustomerName { get; set; }
    
    [MaxLength(20)]
    public string? CustomerCedula { get; set; }
    
    public SaleDeliveryStatus DeliveryStatus { get; set; } = SaleDeliveryStatus.Delivered;
    public DateTime? PickupDate { get; set; }

    [MaxLength(20)]
    public string PriceListType { get; set; } = "Retail";

    /// <summary>
    /// Consecutive invoice number assigned only upon sale completion.
    /// Independent of the PK to avoid gaps from pending/cancelled sales.
    /// </summary>
    public int? InvoiceNumber { get; set; }

    public DateTime Date { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Día de negocio local al que pertenece la venta. Se asigna al crear/completar la venta
    /// (último cierre + 1; sin cierres, fecha local) y el cierre lo reasigna si la venta cae
    /// después del corte elegido. No reemplaza a <see cref="Date"/>: la hora real de la venta
    /// sigue siendo la fuente de la ventana de caja.
    /// </summary>
    public DateOnly BusinessDay { get; set; } = Core.Helpers.TimeZoneHelper.GetVenezuelaDate();

    [Required]
    public SaleStatus Status { get; set; } = SaleStatus.Pending;

    // Paso 14 (S2): discriminador de la naturaleza de la venta (mercancia, avance, servicio).
    public SaleType SaleType { get; set; } = SaleType.Merchandise;

    // Paso 14 (S2): comision de servicio del avance congelada al completar la venta. Importes
    // inmutables: 4dp para USD y 2dp para la moneda local, alineados con el resto del sistema.
    [Column(TypeName = "decimal(18,4)")]
    public decimal CommissionAmountUSD { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal CommissionAmountLocal { get; set; }

    // Paso 14 (S3): fecha real de anulacion (UTC) para reversas de comision del periodo y
    // consistencia historica de las ventas ya anuladas.
    public DateTime? CancelledAtUtc { get; set; }

    [Column(TypeName = "decimal(18,4)")]
    public decimal Subtotal { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal TotalUSD { get; set; }
    
    [Column(TypeName = "decimal(18,4)")]
    public decimal AppliedRate { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal TotalBsS { get; set; }

    [Column(TypeName = "decimal(18,4)")]
    public decimal SubtotalBsS { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal RoundingAdjustment { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal FinalPaidAmountBsS { get; set; }

    // 8.211-T3a (S6): snapshot aditivo del perfil monetario vigente al completar la venta.
    // Instalaciones legacy o sin perfil configurado conservan USD/VES/Dual. Los montos y tasas
    // históricos siguen siendo la fuente de cálculo: estas columnas solo describen el régimen.
    [MaxLength(3)]
    public string PrimaryCurrencyCode { get; set; } = "USD";

    [MaxLength(3)]
    public string? SecondaryCurrencyCode { get; set; } = "VES";

    [MaxLength(16)]
    public string MonetaryMode { get; set; } = "Dual";

    // 8.211-T3c2 (S6): snapshots aditivos de los importes del régimen USD-primario vigente.
    // Duplican los totales canónicos (TotalUSD/TotalBsS) sin recalcularlos ni reinterpretarlos;
    // las columnas históricas siguen siendo la fuente de cálculo. En esta fase la única ruta
    // habilitada es Dual USD/VES y la tasa proviene de BCV (AppliedRateSource = "Bcv").
    [Column(TypeName = "decimal(18,4)")]
    public decimal? PrimaryAmount { get; set; }

    [Column(TypeName = "decimal(18,4)")]
    public decimal? SecondaryAmount { get; set; }

    [MaxLength(16)]
    public string? AppliedRateSource { get; set; }

    public int? CashierId { get; set; }
    public User? Cashier { get; set; }

    public int? ClaimedByUserId { get; set; }

    [MaxLength(150)]
    public string? ClaimedByUserName { get; set; }

    public SaleClaimAction ClaimAction { get; set; } = SaleClaimAction.None;

    public DateTime? ClaimedAtUtc { get; set; }

    public bool IsZeroAmountOrder => TotalUSD == 0;

    /// <summary>
    /// Sincronización USD efectivo (ANEXO XII): monto real transado en USD — inverso del Total
    /// Bs.S EFECTIVO (ya redondeado) a la tasa anclada de la venta. Propiedad calculada, sin
    /// columna nueva: TotalBsS + AppliedRate ya son el snapshot inmutable y duplicar el cociente
    /// abriría una segunda fuente de verdad (el flujo de venta lo persiste como derivado).
    /// 4 decimales por consistencia con el precedente de CashAdvance (BsS/rate) y precisión
    /// sub-centavo para analítica (Paso 14). Sin Bs.S cobrado o sin tasa cae al canónico.
    /// 8.186-T3 (S3): la fórmula vive en el helper único PricingCalculator.EffectiveUsdFromBsS
    /// (compartido con el checkout preview web) — comportamiento byte-idéntico, sin duplicar la inversa.
    /// </summary>
    [NotMapped]
    public decimal EffectiveTotalUSD => PricingCalculator.EffectiveUsdFromBsS(TotalBsS, AppliedRate, TotalUSD);

    /// <summary>Identidad global de sync (handoff 01); el int PK local se conserva.</summary>
    public Guid SyncId { get; set; } = Guid.CreateVersion7();

    /// <summary>
    /// Handoff 03: estado de aplicación del evento offline. Null = venta no originada por sync;
    /// Applied = aplicada una sola vez (con movimientos); Conflict = en cuarentena sin stock.
    /// </summary>
    public SaleSyncStatus? SyncStatus { get; set; }

    /// <summary>
    /// Handoff 03: SHA-256 del payload canónico validado. Permite distinguir un replay idéntico
    /// (devuelve el resultado almacenado) de un mismo SyncId con contenido distinto (rejected).
    /// </summary>
    [MaxLength(64)]
    public string? SyncPayloadHash { get; set; }

    /// <summary>Motivo de cuarentena cuando el setting de negativos no permite aplicar el stock.</summary>
    [MaxLength(500)]
    public string? SyncConflictReason { get; set; }

    public List<SalePayment> Payments { get; set; } = new();

    // Navigation property
    public List<SaleItem> Items { get; set; } = new();
}
