using Core.Entities;

namespace Core.DTOs;

/// <summary>
/// Paso 11 (S1): perfil crediticio observable del cliente. El Crédito Disponible y el
/// Porcentaje de Utilización se calculan en tiempo real (no se persisten): Disponible =
/// Límite autorizado − Saldo deudor actual de obligaciones abiertas.
/// </summary>
public class CreditProfileDto
{
    public int CustomerId { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public bool IsCreditEnabled { get; set; }

    /// <summary>Estado de bloqueo vigente (Active / SuspendedByMora / ManuallyBlocked).</summary>
    public CreditStatus CreditStatus { get; set; }

    public string? CreditNotes { get; set; }

    /// <summary>Cupo máximo de deuda simultánea autorizada (USD).</summary>
    public decimal CreditLimitUSD { get; set; }

    /// <summary>Suma de BalanceUSD de obligaciones abiertas con saldo &gt; 0.005 (USD 4dp).</summary>
    public decimal CurrentDebtUSD { get; set; }

    /// <summary>Límite − saldo deudor acotado a cero (nunca negativo); la utilización puede superar 100%.</summary>
    public decimal AvailableCreditUSD { get; set; }

    /// <summary>Saldo deudor / límite × 100 (2dp). Sin límite positivo se reporta 0 para no dividir por cero.</summary>
    public decimal UtilizationPercent { get; set; }

    /// <summary>Plazo estándar de pago en días continuos desde la emisión.</summary>
    public int PaymentTermDays { get; set; }

    /// <summary>Días de gracia posteriores al vencimiento antes de considerar mora.</summary>
    public int CreditGraceDays { get; set; }

    /// <summary>Suma de saldos vencidos fuera del período de gracia (USD 4dp).</summary>
    public decimal OverdueUSD { get; set; }

    /// <summary>Cantidad de obligaciones abiertas vencidas fuera del período de gracia.</summary>
    public int OverdueCount { get; set; }
}

/// <summary>
/// T4-prep (S1/S4): escritura administrativa del perfil crediticio del cliente. El estado
/// <see cref="CreditStatus.SuspendedByMora"/> es administrado por el sistema (job de mora) y se
/// rechaza si la UI intenta asignarlo manualmente; solo <see cref="CreditStatus.Active"/> y
/// <see cref="CreditStatus.ManuallyBlocked"/> son estados manuales válidos.
/// </summary>
public class CustomerCreditProfileUpdateDto
{
    public bool IsCreditEnabled { get; set; }

    /// <summary>Cupo máximo de deuda simultánea autorizada (USD, no negativo).</summary>
    public decimal CreditLimitUSD { get; set; }

    /// <summary>Plazo estándar de pago en días continuos (1..365).</summary>
    public int PaymentTermDays { get; set; } = 30;

    /// <summary>Días de gracia posteriores al vencimiento (no negativos).</summary>
    public int CreditGraceDays { get; set; }

    /// <summary>Notas operativas, garantías o acuerdos especiales (máximo 1000 caracteres).</summary>
    public string? CreditNotes { get; set; }

    /// <summary>Estado manual: Active o ManuallyBlocked. SuspendedByMora se rechaza.</summary>
    public CreditStatus CreditStatus { get; set; } = CreditStatus.Active;
}

/// <summary>
/// T4-prep (S3): filtros de la cartera global de cuentas por cobrar. <see cref="Status"/> acepta
/// los nombres del enum (<c>Vigente</c>, <c>Parcial</c>, <c>Vencida</c>, <c>Pagada</c>,
/// <c>Anulada</c>) sin distinguir mayúsculas; <see cref="Search"/> busca por cliente, cédula/RIF
/// o número de factura. <see cref="OverdueOnly"/> usa la mora dinámica (vencimiento + gracia del
/// cliente), no el estado persistido.
/// </summary>
public class CreditReceivablesFilterDto
{
    public int? CustomerId { get; set; }

    public string? Status { get; set; }

    public bool OverdueOnly { get; set; }

    public string? Search { get; set; }

    /// <summary>
    /// 8.202-H4 (S7): página opcional (1-based). Sin <see cref="PageSize"/> se conserva el
    /// contrato histórico que devuelve toda la cartera filtrada.
    /// </summary>
    public int? Page { get; set; }

    /// <summary>
    /// 8.202-H4 (S7): tamaño de página opcional, acotado a 1..500. Ausente = sin paginación.
    /// </summary>
    public int? PageSize { get; set; }
}

/// <summary>
/// T4-prep (S3/S6): cartera global con proyección Bs.S a la tasa del día. Los totales cubren la
/// cartera abierta del conjunto filtrado (Vigente/Parcial/Vencida con saldo &gt; 0.005 USD), sin
/// sumar obligaciones pagadas, anuladas ni polvo decimal.
/// </summary>
public class CreditReceivablesListDto
{
    public System.Collections.Generic.List<CreditReceivableListItemDto> Items { get; set; } = new();

    /// <summary>Suma de saldos abiertos del conjunto filtrado (USD 4dp).</summary>
    public decimal TotalOpenUSD { get; set; }

    /// <summary>Suma de saldos abiertos en mora dinámica del conjunto filtrado (USD 4dp).</summary>
    public decimal TotalOverdueUSD { get; set; }

    /// <summary>Cantidad de obligaciones abiertas del conjunto filtrado.</summary>
    public int OpenCount { get; set; }

    /// <summary>Tasa efectiva del día usada para la proyección Bs.S; 0 cuando no hay tasa.</summary>
    public decimal TodayRate { get; set; }

    /// <summary>8.202-H4 (S7): cantidad total de obligaciones del conjunto filtrado (antes de paginar).</summary>
    public int TotalCount { get; set; }

    /// <summary>8.202-H4 (S7): página aplicada; null cuando el cliente no pidió paginación.</summary>
    public int? Page { get; set; }

    /// <summary>8.202-H4 (S7): tamaño de página aplicado; null cuando no se pidió paginación.</summary>
    public int? PageSize { get; set; }

    /// <summary>8.202-H4 (S7): true cuando quedan más filas después de la página devuelta.</summary>
    public bool HasMore { get; set; }

    /// <summary>
    /// 8.254: acceso rápido a clientes con deuda abierta (deudores frecuentes), global a los
    /// filtros de la cartera y ordenado por recurrencia/saldo.
    /// </summary>
    public System.Collections.Generic.List<CreditFrequentDebtorDto> FrequentDebtors { get; set; } = new();
}

/// <summary>8.254 (S1): cliente con deuda abierta para el acceso rápido de CxC.</summary>
public class CreditFrequentDebtorDto
{
    public int CustomerId { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public string CustomerCedulaOrRif { get; set; } = string.Empty;
    public int OpenCount { get; set; }
    public decimal TotalBalanceUSD { get; set; }
    public decimal TotalBalanceTodayBsS { get; set; }
    public bool HasOverdue { get; set; }
}

/// <summary>Obligación CxC de la cartera global con su snapshot de emisión y saldo proyectado al día.</summary>
public class CreditReceivableListItemDto
{
    public int ReceivableId { get; set; }
    public int CustomerId { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public string CustomerCedulaOrRif { get; set; } = string.Empty;

    public int SaleId { get; set; }
    public int? InvoiceNumber { get; set; }

    public decimal OriginalUSD { get; set; }
    public decimal BalanceUSD { get; set; }

    /// <summary>Contravalor financiado a la emisión (snapshot inmutable).</summary>
    public decimal OriginalBsS { get; set; }

    /// <summary>Tasa BCV de emisión congelada.</summary>
    public decimal HistoricalRate { get; set; }

    /// <summary>Equivalente Bs.S del saldo vigente a la tasa del día (proyección, no revaluación).</summary>
    public decimal BalanceTodayBsS { get; set; }

    public System.DateTime IssuedAtUtc { get; set; }
    public System.DateTime DueDateUtc { get; set; }

    /// <summary>Nombre del estado (Vigente / Parcial / Vencida / Pagada / Anulada).</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>true cuando está abierta y superó vencimiento + días de gracia del cliente.</summary>
    public bool IsOverdue { get; set; }

    /// <summary>8.254: CreditSale (venta a crédito legacy), ProductDebt o ManualDebt.</summary>
    public string Origin { get; set; } = "CreditSale";

    /// <summary>8.254: concepto o resumen de la deuda creada desde CxC.</summary>
    public string? Concept { get; set; }
}

/// <summary>
/// Resultado estructurado de la evaluación de solvencia en tiempo real (S2/S4): elegibilidad
/// del monto a financiar con los bloqueos aplicables en español y el cupo disponible calculado.
/// F2a NO admite sobregiro: exceder el disponible bloquea (T3 agrega la autorización supervisor).
/// </summary>
public class CreditEligibilityResultDto
{
    public bool IsEligible { get; set; }

    /// <summary>Motivos de bloqueo en español (vacío cuando IsEligible es true).</summary>
    public System.Collections.Generic.List<string> Blockers { get; set; } = new();

    /// <summary>T3b1 (S4): nombre del cliente evaluado, para el contexto de presentación de la autorización.</summary>
    public string? CustomerName { get; set; }

    public decimal RequestedAmountUSD { get; set; }
    public decimal CreditLimitUSD { get; set; }
    public decimal CurrentDebtUSD { get; set; }

    /// <summary>Cupo disponible para nuevas compras financiadas, acotado a cero (nunca negativo).</summary>
    public decimal AvailableCreditUSD { get; set; }
}

/// <summary>
/// T3b1 (F2b, S4): señal de dominio del cierre a crédito cuando el ÚNICO bloqueo de solvencia es
/// el sobregiro de cupo (monto a financiar &gt; crédito disponible). El controlador la traduce al
/// contrato 403 con authorizationAction=CreditOverLimit y el contexto exacto que el hub debe
/// reproducir para solicitar la autorización; con un token vigente el cierre reintenta habilitando
/// SOLO esta excepción. Los demás bloqueos (bloqueo manual, mora, deshabilitado, plazo inválido,
/// cliente inactivo/inexistente) jamás producen esta señal ni se omiten con un token.
/// Vive junto a los contratos de crédito (Core) porque cruza la frontera dominio → API.
/// </summary>
public sealed class CreditOverLimitRequiresAuthorizationException : InvalidOperationException
{
    public int SaleId { get; }

    public int CustomerId { get; }

    public string? CustomerName { get; }

    /// <summary>Monto efectivo en USD que se pretende financiar (derivado del Bs.S efectivo / tasa de emisión).</summary>
    public decimal FinancedUSD { get; }

    /// <summary>Crédito disponible del cliente al momento del intento, acotado a cero (nunca negativo).</summary>
    public decimal AvailableCreditUSD { get; }

    public CreditOverLimitRequiresAuthorizationException(
        int saleId,
        int customerId,
        string? customerName,
        decimal financedUSD,
        decimal availableCreditUSD,
        string message)
        : base(message)
    {
        SaleId = saleId;
        CustomerId = customerId;
        CustomerName = customerName;
        FinancedUSD = financedUSD;
        AvailableCreditUSD = availableCreditUSD;
    }
}

/// <summary>
/// T3a (F2b, Paso 11/12, S3/S6): estado de cuenta dual del cliente. Reúne el perfil crediticio,
/// la cartera completa (abiertas y cerradas) con el equivalente Bs.S del saldo a la tasa del día
/// y el historial de abonos con el diferencial cambiario realizado. La deuda permanece en USD:
/// el Bs.S es siempre una proyección a la tasa vigente y nunca revalúa el principal.
/// </summary>
public class CreditStatementDto
{
    public CreditProfileDto Profile { get; set; } = new();

    /// <summary>Tasa efectiva del día (BCV vigente); 0 cuando no hay tasa registrada.</summary>
    public decimal TodayRate { get; set; }

    /// <summary>Equivalente en Bs.S del saldo deudor vigente a <see cref="TodayRate"/> (2dp).</summary>
    public decimal CurrentDebtTodayBsS { get; set; }

    public System.Collections.Generic.List<CreditStatementReceivableDto> Receivables { get; set; } = new();
    public System.Collections.Generic.List<CreditStatementPaymentDto> Payments { get; set; } = new();
}

/// <summary>Obligación CxC del estado de cuenta: snapshot de emisión + saldo vigente proyectado al día.</summary>
public class CreditStatementReceivableDto
{
    public int ReceivableId { get; set; }
    public int SaleId { get; set; }
    public int? InvoiceNumber { get; set; }

    public decimal OriginalUSD { get; set; }
    public decimal BalanceUSD { get; set; }

    /// <summary>Contravalor financiado a la emisión (snapshot inmutable).</summary>
    public decimal OriginalBsS { get; set; }

    /// <summary>Tasa BCV de emisión congelada.</summary>
    public decimal HistoricalRate { get; set; }

    /// <summary>Equivalente Bs.S del saldo vigente a la tasa del día (proyección, no revaluación).</summary>
    public decimal BalanceTodayBsS { get; set; }

    public System.DateTime IssuedAtUtc { get; set; }
    public System.DateTime DueDateUtc { get; set; }

    /// <summary>Nombre del estado (Vigente / Parcial / Vencida / Pagada / Anulada).</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>true cuando la obligación está abierta y superó el vencimiento más los días de gracia (mora).</summary>
    public bool IsOverdue { get; set; }

    /// <summary>8.254: CreditSale (venta a crédito legacy), ProductDebt o ManualDebt.</summary>
    public string Origin { get; set; } = "CreditSale";

    /// <summary>8.254: concepto o resumen de la deuda creada desde CxC.</summary>
    public string? Concept { get; set; }
}

/// <summary>
/// H1 (T6, S3/S4): resultado del barrido de cartera de mora. Solo cuenta cambios efectivos de
/// la corrida: una segunda ejecución idempotente devuelve los contadores de cambios en cero y
/// la cantidad de clientes con crédito habilitado reevaluada.
/// </summary>
public class CreditMoraEvaluationResultDto
{
    /// <summary>Obligaciones abiertas materializadas como Vencida en esta corrida.</summary>
    public int OverdueMaterializedCount { get; set; }

    /// <summary>Clientes Active suspendidos por mora en esta corrida.</summary>
    public int SuspendedCount { get; set; }

    /// <summary>Clientes SuspendedByMora rehabilitados a Active en esta corrida.</summary>
    public int ReactivatedCount { get; set; }

    /// <summary>Clientes con IsCreditEnabled evaluados en esta corrida.</summary>
    public int EvaluatedCustomersCount { get; set; }
}

/// <summary>
/// 8.254 (S2): alta de deuda de crédito desde Cuentas por Cobrar. Modo productos: Items con
/// ProductId/Quantity; modo manual: AmountUSD o AmountBsS + Concept. La tasa se ancla con la
/// misma política del checkout y nunca se confía en montos calculados por el cliente.
/// </summary>
public class CreateCreditDebtRequest
{
    /// <summary>Cliente registrado existente; 0/omitido cuando se informa <see cref="NewCustomerName"/>.</summary>
    public int CustomerId { get; set; }

    /// <summary>
    /// Nombre del deudor cuando se escribe uno nuevo: si existe un cliente activo con ese nombre
    /// se reutiliza (acumula); si no existe se crea un deudor nuevo con cedula interna unica.
    /// </summary>
    public string? NewCustomerName { get; set; }

    /// <summary>Tasa BCV informada por el cliente; el servicio la ancla con la política compartida.</summary>
    public decimal ExchangeRate { get; set; }

    /// <summary>Concepto obligatorio en modo manual; opcional/resumen en modo productos.</summary>
    public string? Concept { get; set; }

    /// <summary>Productos del inventario a entregar por la deuda (descuenta stock al registrar).</summary>
    public System.Collections.Generic.List<CreditDebtItemRequestDto> Items { get; set; } = new();

    /// <summary>Monto manual en USD (modo manual, excluyente con AmountBsS).</summary>
    public decimal? AmountUSD { get; set; }

    /// <summary>Monto manual en Bs.S (modo manual, excluyente con AmountUSD).</summary>
    public decimal? AmountBsS { get; set; }

    /// <summary>Clave de idempotencia opcional en el cuerpo (promovida a header por el controlador).</summary>
    public string? IdempotencyKey { get; set; }
}

public class CreditDebtItemRequestDto
{
    public int ProductId { get; set; }
    public decimal Quantity { get; set; }
}

/// <summary>Resultado del alta de una deuda CxC (sin factura; documento oculto sin historial de ventas).</summary>
public class CreateCreditDebtResultDto
{
    public int ReceivableId { get; set; }
    public int SaleId { get; set; }
    public int CustomerId { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public string? Concept { get; set; }
    public string Origin { get; set; } = string.Empty;
    public decimal OriginalUSD { get; set; }
    public decimal BalanceUSD { get; set; }
    public decimal OriginalBsS { get; set; }
    public decimal HistoricalRate { get; set; }
    public System.DateTime IssuedAtUtc { get; set; }
    public System.DateTime DueDateUtc { get; set; }
    public string Status { get; set; } = string.Empty;

    /// <summary>8.254: saldo abierto total acumulado del deudor tras registrar esta deuda.</summary>
    public decimal TotalOpenDebtUSD { get; set; }
}

/// <summary>8.254 (S4): línea cobrable de deuda agregada al carrito de una venta.</summary>
public class AddReceivableLineRequest
{
    public int ReceivableId { get; set; }

    /// <summary>Monto USD a cobrar de la deuda (total o parcial, tope = saldo pendiente).</summary>
    public decimal AmountUSD { get; set; }

    public decimal ExchangeRate { get; set; }
}

/// <summary>Abono del historial del estado de cuenta: totales, tasa congelada y FX realizado.</summary>
public class CreditStatementPaymentDto
{
    public int PaymentId { get; set; }
    public decimal AmountUSD { get; set; }
    public decimal AmountBsS { get; set; }
    public decimal PaymentRate { get; set; }
    public decimal FxDifferenceBsS { get; set; }
    public System.DateTime ReceivedAtUtc { get; set; }
    public int? PaymentMethodId { get; set; }
    public string? PaymentMethodName { get; set; }
    public string? ReferenceNumber { get; set; }
    public int? ReceivedByUserId { get; set; }
    public int? CashTransactionId { get; set; }
}

// =====================================================================================
// CxC - Deudas Pagadas (historial realizado e inmutable)
// =====================================================================================

/// <summary>Filtros server-side del historial de deudas pagadas y de la bitacora de abonos.</summary>
public class PaidReceivablesFilterDto
{
    /// <summary>Cliente, cedula/RIF, numero de factura o referencia de pago.</summary>
    public string? Search { get; set; }

    /// <summary>Fecha local (Venezuela) desde la cual se busca el abono que saldo la deuda.</summary>
    public System.DateTime? PaidFrom { get; set; }

    /// <summary>Fecha local (Venezuela) inclusive hasta la cual se busca el abono que saldo la deuda.</summary>
    public System.DateTime? PaidTo { get; set; }

    public int? PaymentMethodId { get; set; }

    public int? Page { get; set; }

    public int? PageSize { get; set; }
}

/// <summary>Listado paginado de obligaciones 100% pagadas con su recaudacion realizada.</summary>
public class PaidReceivablesListDto
{
    public System.Collections.Generic.List<PaidReceivableItemDto> Items { get; set; } = new();
    public PaidReceivablesSummaryDto Summary { get; set; } = new();
    public int TotalCount { get; set; }
    public int? Page { get; set; }
    public int? PageSize { get; set; }
    public bool HasMore { get; set; }
}

/// <summary>KPIs de recaudacion realizada del conjunto filtrado (sin doble conteo).</summary>
public class PaidReceivablesSummaryDto
{
    public int PaidDebtsCount { get; set; }
    public decimal TotalCollectedUsd { get; set; }
    public decimal TotalCollectedLocalHistorical { get; set; }
    public int TotalPaymentsCount { get; set; }
    public decimal AverageDaysToSettle { get; set; }
}

/// <summary>Obligacion pagada: totales historicos realizados, nunca reproyectados a la tasa de hoy.</summary>
public class PaidReceivableItemDto
{
    public int ObligationId { get; set; }
    public int? InvoiceNumber { get; set; }
    public int SaleId { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public string CustomerDocument { get; set; } = string.Empty;
    public System.DateTime IssuedAt { get; set; }
    public System.DateTime DueDate { get; set; }

    /// <summary>Fecha/hora UTC del abono que dejo el saldo en cero.</summary>
    public System.DateTime PaidAt { get; set; }

    public int DaysToSettle { get; set; }
    public bool SettledOnTime { get; set; }
    public decimal OriginalAmountUsd { get; set; }
    public decimal TotalPaidUsd { get; set; }
    public decimal TotalPaidLocalHistorical { get; set; }
    public int PaymentsCount { get; set; }
    public string PaymentMethodsSummary { get; set; } = string.Empty;
    public string Origin { get; set; } = "CreditSale";
    public string? Concept { get; set; }
}

/// <summary>Cronologia completa de abonos de una obligacion (pagada o parcial).</summary>
public class ReceivablePaymentTimelineDto
{
    public int ObligationId { get; set; }
    public int? InvoiceNumber { get; set; }
    public int SaleId { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public string CustomerDocument { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal OriginalAmountUsd { get; set; }
    public decimal TotalPaidUsd { get; set; }
    public decimal BalanceUsd { get; set; }
    public System.DateTime IssuedAt { get; set; }
    public System.DateTime DueDate { get; set; }
    public string Origin { get; set; } = "CreditSale";
    public string? Concept { get; set; }
    public System.Collections.Generic.List<ObligationPaymentTimelineItemDto> Payments { get; set; } = new();
}

/// <summary>Abono de la cronologia: moneda, tasa congelada y saldo exacto tras el cobro.</summary>
public class ObligationPaymentTimelineItemDto
{
    public int PaymentId { get; set; }
    public int SequenceNumber { get; set; }
    public System.DateTime PaidAt { get; set; }
    public string PaymentMethodName { get; set; } = string.Empty;
    public string PaymentCurrency { get; set; } = string.Empty;
    public decimal AmountPaidInCurrency { get; set; }
    public decimal ExchangeRateApplied { get; set; }
    public decimal AmountCreditedUsd { get; set; }
    public string? Reference { get; set; }
    public string ImputationMode { get; set; } = string.Empty;
    public string CashierName { get; set; } = string.Empty;
    public decimal RunningBalanceAfterUsd { get; set; }
    public string Status { get; set; } = string.Empty;
    public string? Notes { get; set; }
}

/// <summary>Bitacora plana paginada de abonos que pertenecen a deudas pagadas.</summary>
public class PaidReceivablePaymentsListDto
{
    public System.Collections.Generic.List<PaidReceivablePaymentItemDto> Items { get; set; } = new();
    public PaidReceivablesSummaryDto Summary { get; set; } = new();
    public int TotalCount { get; set; }
    public int? Page { get; set; }
    public int? PageSize { get; set; }
    public bool HasMore { get; set; }
}

/// <summary>Abono individual con sus imputaciones, para evitar doble conteo de un pago FIFO.</summary>
public class PaidReceivablePaymentItemDto
{
    public int PaymentId { get; set; }
    public System.DateTime PaidAt { get; set; }
    public string CashierName { get; set; } = string.Empty;
    public string CustomerName { get; set; } = string.Empty;
    public string CustomerDocument { get; set; } = string.Empty;
    public string PaymentMethodName { get; set; } = string.Empty;
    public string PaymentCurrency { get; set; } = string.Empty;
    public decimal AmountPaidInCurrency { get; set; }
    public decimal ExchangeRateApplied { get; set; }
    public decimal AmountCreditedUsd { get; set; }
    public string? Reference { get; set; }
    public string ImputationMode { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public System.Collections.Generic.List<PaidPaymentAllocationDto> Allocations { get; set; } = new();
    public string InvoiceSummary { get; set; } = string.Empty;
}

/// <summary>Imputacion de un abono contra una factura pagada.</summary>
public class PaidPaymentAllocationDto
{
    public int ObligationId { get; set; }
    public int? InvoiceNumber { get; set; }
    public decimal AmountUsd { get; set; }
    public decimal AmountBsS { get; set; }
}
