using System.Threading.Tasks;
using Core.DTOs;

namespace Desktop.Client.Services;

public interface IDialogService
{
    /// <summary>
    /// true si hay un diálogo modal abierto en este momento (ventana ShowDialog o DialogHost).
    /// Lo usa MainWindow para advertir antes de cerrar con información posiblemente sin guardar.
    /// </summary>
    bool HasOpenModalDialog { get; }

    bool ShowConfirm(string title, string message);
    void ShowError(string title, string message);
    void ShowWarning(string title, string message);
    void ShowInfo(string title, string message);
    void ShowMessage(string title, string message) => ShowWarning(title, message);
    Task<string?> ShowTextInputAsync(string prompt, string hint);

    /// <summary>
    /// P0 (S1): alta de método de pago con su comisión opcional. La implementación headless
    /// devuelve null (alta cancelada), igual que los demás diálogos sin UI.
    /// </summary>
    Task<PaymentMethodDto?> ShowPaymentMethodCreationDialogAsync() =>
        Task.FromResult<PaymentMethodDto?>(null);

    Task<(bool success, string currentPassword, string newPassword)?> ShowChangePasswordDialogAsync();
    decimal? ShowCashAdvanceDialog();

    /// <summary>
    /// 8.151 (W4, R8/design D7): captura de precio manual (USD/Bs.S) para un producto normal; la
    /// moneda omitida se deriva con la tasa recibida. Implementacion por defecto sin UI (stubs
    /// headless): null equivale a dialogo cancelado, igual que <see cref="ShowCreateInvoiceProductDialog"/>.
    /// </summary>
    ViewModels.ManualPriceDialogResult? ShowManualPriceDialog(decimal exchangeRate) => null;
    ViewModels.ManualPriceDialogResult? ShowManualPriceDialog(decimal exchangeRate, Core.DTOs.ProductQuickInfoDto? product, decimal? initialQuantity = null)
        => ShowManualPriceDialog(exchangeRate);
    bool ShowSuccessDialog(string message, string? secondaryActionLabel = null);
    Task<(bool success, decimal amount, string reason)?> ShowCashTransactionDialogAsync(string title);

    /// <summary>
    /// Variante con contexto del método físico por defecto: el diálogo captura referencia cuando
    /// corresponde (RequiresReference=true) y la devuelve recortada. La implementación por defecto
    /// conserva el contrato legacy para dobles de prueba.
    /// </summary>
    async Task<CashTransactionDialogResult?> ShowCashTransactionDialogAsync(
        string title,
        string? paymentMethodName,
        bool requiresReference,
        int? paymentMethodId)
    {
        var legacy = await ShowCashTransactionDialogAsync(title);
        return legacy is { success: true } result
            ? new CashTransactionDialogResult(true, result.amount, result.reason, null, paymentMethodId)
            : null;
    }

    /// <summary>
    /// True cuando la implementación abre el diálogo con captura de referencia. Si es false, un
    /// null de la variante extendida habilita el fallback legacy para dobles de prueba.
    /// </summary>
    bool SupportsReferenceAwareCashTransactionDialog => false;

    bool? ShowProductDialog(ViewModels.ProductDialogViewModel dialogVm);

    /// <summary>
    /// 8.179-T2 (S3): gestión del árbol de categorías del catálogo (crear/renombrar/mover/borrar)
    /// abierta desde la tarjeta "Categorías" del diálogo de producto. Devuelve true cuando hubo
    /// cambios persistidos, para que el llamador refresque su listado preservando la selección.
    /// La implementación por defecto sin UI (stubs headless) equivale a "sin cambios".
    /// </summary>
    bool ShowCategoryManagementDialog(ViewModels.CategoryManagementDialogViewModel viewModel) => false;

    /// <summary>
    /// V0.15 (S1): modal dedicado de creación de categorías abierto desde el explorador. Devuelve
    /// la categoría creada o null si el operador cancela. La implementación headless equivale a
    /// cancelado.
    /// </summary>
    CategoryDto? ShowCreateCategoryDialog(ViewModels.CreateCategoryDialogViewModel viewModel) => null;

    /// <summary>
    /// V0.15 (S1): modal dedicado de edición de categorías abierto desde el explorador. Devuelve
    /// la categoría actualizada, el borrado confirmado o null si el operador cancela. La
    /// implementación headless equivale a cancelado.
    /// </summary>
    CategoryEditResult? ShowEditCategoryDialog(ViewModels.EditCategoryDialogViewModel viewModel) => null;

    /// <summary>
    /// WU3: selector modal reutilizable de productos para el alcance Products del conteo. La
    /// implementación headless devuelve false (selección cancelada).
    /// </summary>
    bool ShowProductPickerDialog(ViewModels.ProductPickerDialogViewModel viewModel) => false;

    /// <summary>
    /// 8.181-T2 (S5): diálogo modal de edición masiva de precios del catálogo (configuración de
    /// operaciones, vista previa "Antes vs Después" y aplicación con confirmación). Devuelve true
    /// cuando la actualización se aplicó y persistió, para que el catálogo se refresque.
    /// La implementación por defecto sin UI (stubs headless) equivale a "sin cambios".
    /// </summary>
    bool ShowBulkPriceEditDialog(ViewModels.BulkPriceEditDialogViewModel viewModel) => false;

    /// <summary>
    /// 8.146-T5 (S4): modal de captura del código de barras universal al crear un producto desde una línea de factura.
    /// Implementación por defecto sin UI (stubs headless): null equivale a diálogo cancelado, igual que
    /// <see cref="ShowPartialDeliveryDialogAsync"/>.
    /// </summary>
    bool? ShowCreateInvoiceProductDialog(ViewModels.CreateInvoiceProductDialogViewModel dialogVm) => null;

    /// <summary>
    /// 8.161: modal de alta de proveedor (RIF/NIT + nombre comercial) desde la vista de facturas.
    /// Implementacion por defecto sin UI (stubs headless): null equivale a dialogo cancelado.
    /// </summary>
    bool? ShowRegisterSupplierDialog(ViewModels.RegisterSupplierDialogViewModel dialogVm) => null;

    /// <summary>
    /// Panel interactivo de configuración avanzada del escáner OCR y plantillas por proveedor.
    /// Implementación por defecto sin UI (stubs headless): null equivale a diálogo cancelado.
    /// </summary>
    bool? ShowOcrScannerConfigDialog(ViewModels.OcrScannerConfigDialogViewModel dialogVm) => null;

    (bool success, decimal quantityChange, string reason) ShowAdjustStockDialog(ProductDto product);

    /// <summary>
    /// 8.177-T3 (S1/S4): variante auditada de <see cref="ShowAdjustStockDialog"/> — devuelve además
    /// el motivo estandarizado y la observación obligatoria del ajuste manual. La implementación por
    /// defecto (stubs headless) delega en el método legado y completa los campos nuevos con null;
    /// el flujo de inventario usa siempre esta sobrecarga.
    /// </summary>
    AdjustStockDialogResult ShowAdjustStockDialogWithAudit(ProductDto product)
    {
        var (success, quantityChange, reason) = ShowAdjustStockDialog(product);
        return new AdjustStockDialogResult(success, quantityChange, reason, null, null);
    }

    void ShowInterruptedTransactionDialog(string title, string message);
    Task<CustomerDto?> ShowCustomerPickerAsync();

    /// <summary>
    /// Variante que recibe el cliente ya asignado a la venta para marcarlo como "Actual" en la lista.
    /// La implementación por defecto conserva el contrato headless de la sobrecarga simple.
    /// </summary>
    Task<CustomerDto?> ShowCustomerPickerAsync(int? currentCustomerId) => ShowCustomerPickerAsync();

    /// <summary>
    /// Confirmación de "Guardar Pedido en Espera": muestra cliente y total, permite cambiarlo y
    /// exige un cliente real antes de confirmar. Devuelve el cliente confirmado o null si el
    /// operador cancela. La implementación headless devuelve null (nunca confirma sola).
    /// </summary>
    Task<CustomerDto?> ShowHoldSaleDialogAsync(CustomerDto? currentCustomer, decimal totalLocal, decimal totalPrimary) =>
        Task.FromResult<CustomerDto?>(null);

    Task<(bool success, decimal requestedAmount, decimal commissionAmount, int paymentMethodId, string paymentMethodName, bool isTransfer)?> ShowCashAdvanceRegisterDialogAsync(System.Collections.Generic.List<PaymentMethodDto> paymentMethods, decimal? availableCashLocal);

    /// <summary>
    /// 8.212-WU4: method-aware advance dialog. The default implementation keeps the legacy result
    /// unavailable for headless test doubles; WPF overrides it with the dispenser selector.
    /// </summary>
    Task<CashAdvanceRegisterDialogResult?> ShowCashAdvanceRegisterDialogWithMethodsAsync(
        System.Collections.Generic.List<PaymentMethodDto> paymentMethods,
        decimal? availableCashLocal,
        System.Collections.Generic.IReadOnlyList<PhysicalMethodBalanceClientDto> physicalCashMethods) =>
        Task.FromResult<CashAdvanceRegisterDialogResult?>(null);

    /// <summary>
    /// True when the implementation owns the method-aware advance dialog. In that case a null
    /// result means the operator cancelled and must not open the legacy fallback dialog.
    /// </summary>
    bool SupportsMethodAwareCashAdvanceDialog => false;

    Task<(bool confirmed, System.Collections.Generic.IEnumerable<UpdateSaleItemDto>? modifiedItems)> ShowEditSaleDialogAsync(SaleDto sale, decimal exchangeRate);
    Task<PartialDeliveryDialogResult?> ShowPartialDeliveryDialogAsync(PendingPickupClientDto pickup) =>
        Task.FromResult<PartialDeliveryDialogResult?>(null);
    Task ShowPairingQrDialogAsync();
    Task<bool> ShowServerConnectionDialogAsync();
    Task<ProductDto?> ShowVariantSelectionDialogAsync(ProductQuickInfoDto parentProduct);
    Task ShowVariantManagementDialogAsync(ProductDto parentProduct);

    /// <summary>
    /// Frente 2: editor de producto en modo "creación de variante". La implementación WPF abre el
    /// diálogo, que persiste de inmediato y devuelve la variante creada; null equivale a cancelado
    /// o a un fallo inline del editor (stubs headless).
    /// </summary>
    Task<ProductDto?> ShowVariantCreationDialogAsync(VariantCreationContext context) =>
        Task.FromResult<ProductDto?>(null);

    /// <summary>Abre el dialogo modal alojado (p. ej. checkout) y devuelve el resultado al cerrarse.</summary>
    Task<object?> ShowModalAsync(object content, string? dialogIdentifier = null);

    /// <summary>Cierra el dialogo modal actual devolviendo un resultado (sustituye DialogHost.CloseDialogCommand).</summary>
    void CloseCurrentModal(object? result = null);

    /// <summary>
    /// 8.150 (T10, design D7): flujo de espera bloqueante del cajero para una accion protegida. La
    /// implementacion WPF construye el <c>AuthorizationWaitViewModel</c>, dispara StartCommand
    /// antes de ShowDialog, reintenta la operacion con el token aprobado y mapea la fase final a
    /// un resultado. La implementacion por defecto (stubs headless) equivale a cancelado.
    /// </summary>
    Task<AuthorizationWaitResult?> ShowAuthorizationWaitAsync(
        AuthorizationRequestContext context,
        Func<string, Task> retry) => Task.FromResult<AuthorizationWaitResult?>(null);

    /// <summary>
    /// T4 (F3, S4): sobrecarga genérica del flujo de espera para acciones protegidas distintas del
    /// precio manual (p. ej. <see cref="CreditOverLimitAuthorizationRequestContext"/>). La
    /// implementación por defecto delega al contrato histórico cuando el contexto es de precio
    /// manual y, en cualquier otro caso, equivale a cancelado (stubs headless).
    /// </summary>
    Task<AuthorizationWaitResult?> ShowAuthorizationWaitAsync(
        IAuthorizationRequestContext context,
        Func<string, Task> retry) => context is AuthorizationRequestContext manual
            ? ShowAuthorizationWaitAsync(manual, retry)
            : Task.FromResult<AuthorizationWaitResult?>(null);

    /// <summary>
    /// 8.150 (T10, design D7): modal interrumpente de notificaciones admin (aprobar/rechazar,
    /// motivo opcional, badge de cola y aviso de carrera/expiracion). No dispone el ViewModel:
    /// su ciclo de vida pertenece a la sesion.
    /// </summary>
    Task ShowAuthorizationNotificationAsync(ViewModels.AuthorizationNotificationViewModel viewModel) => Task.CompletedTask;

    /// <summary>
    /// T4 (Paso 13 / 8.188, S1/S4): modal de registro de caja chica. La implementación WPF abre
    /// una ventana propia y devuelve el gasto confirmado; los stubs headless equivalen a cancelado.
    /// </summary>
    Task<PettyCashExpenseClientDto?> ShowPettyCashExpenseDialogAsync(
        ViewModels.PettyCashExpenseDialogViewModel viewModel) =>
        Task.FromResult<PettyCashExpenseClientDto?>(null);

    /// <summary>T4 (S5): modal de anulación con motivo obligatorio y autorización jerárquica.</summary>
    Task<PettyCashExpenseClientDto?> ShowPettyCashCancelDialogAsync(
        ViewModels.PettyCashCancelDialogViewModel viewModel) =>
        Task.FromResult<PettyCashExpenseClientDto?>(null);

    /// <summary>Fase 1 (Anticipos): modal de registro de anticipo por cliente.</summary>
    Task<RegisterCustomerAdvanceResultDto?> ShowRegisterCustomerAdvanceDialogAsync(
        ViewModels.RegisterCustomerAdvanceViewModel viewModel) =>
        Task.FromResult<RegisterCustomerAdvanceResultDto?>(null);

    /// <summary>Fase 1 (Anticipos): modal de retiro/devolución en efectivo con autorización Admin.</summary>
    Task<RefundCustomerAdvanceResultDto?> ShowCashRefundAdvanceDialogAsync(
        ViewModels.CashRefundAdvanceViewModel viewModel) =>
        Task.FromResult<RefundCustomerAdvanceResultDto?>(null);

    /// <summary>Fase 1 (Anticipos): visor de ticket e impresión PDF del anticipo.</summary>
    Task ShowCustomerAdvanceTicketDialogAsync(
        ViewModels.CustomerAdvanceTicketViewModel viewModel) =>
        Task.CompletedTask;

    /// <summary>Fase 2 (Devoluciones): modal de registro de devolución / cambio por mercancía.</summary>
    Task<ViewModels.RegisterReturnDialogResult?> ShowRegisterReturnDialogAsync(
        ViewModels.RegisterReturnViewModel viewModel) =>
        Task.FromResult<ViewModels.RegisterReturnDialogResult?>(null);

    /// <summary>Fase 2 (Devoluciones): visor de comprobante DEV-XXXXX e impresión PDF.</summary>
    Task ShowReturnReceiptDialogAsync(
        ViewModels.ReturnReceiptViewModel viewModel) =>
        Task.CompletedTask;

    /// <summary>
    /// T4 (S2): arqueo de cierre de la sesión de caja con conteo USD opcional. La implementación
    /// headless devuelve null (cierre cancelado).
    /// </summary>
    Task<CashDrawerCloseResult?> ShowCashDrawerCloseDialogAsync(
        decimal exchangeRate,
        decimal currentBalanceBsS,
        decimal? currentBalanceUsd,
        bool showExpectedBalances = true) =>
        Task.FromResult<CashDrawerCloseResult?>(null);

    /// <summary>
    /// S7: modal multi-leg de distribución del vuelto. La implementación WPF abre la ventana
    /// modal y devuelve las patas confirmadas; null equivale a cancelado (stubs headless).
    /// </summary>
    Task<System.Collections.Generic.IReadOnlyList<ChangeLegRequestDto>?> ShowChangeDistributionDialogAsync(
        ViewModels.ChangeDistributionViewModel viewModel) =>
        Task.FromResult<System.Collections.Generic.IReadOnlyList<ChangeLegRequestDto>?>(null);
}

/// <summary>V0.15 (S1): resultado del modal de edición de categorías.</summary>
public sealed record CategoryEditResult(CategoryDto? UpdatedCategory, bool WasDeleted);

/// <summary>Resultado del modal de ingreso/retiro manual de caja con referencia opcional.</summary>
public sealed record CashTransactionDialogResult(
    bool Success,
    decimal Amount,
    string Reason,
    string? ReferenceNumber,
    int? PaymentMethodId);

/// <summary>T4 (Paso 13 / 8.188, S2): conteo capturado en el cierre de la sesión de caja.
/// Model A (S2): NextOpeningFund* carry the optional next-shift opening fund captured in the dialog.</summary>
public sealed record CashDrawerCloseResult(
    decimal ActualClosingBalanceLocal,
    decimal? ActualClosingBalanceUsd,
    decimal? NextOpeningFundLocal = null,
    decimal? NextOpeningFundUsd = null);

/// <summary>
/// 8.212-WU4: result of the method-aware cash advance dialog. Legacy fields stay populated so
/// callers without a physical dispenser selector keep working.
/// </summary>
public sealed record CashAdvanceRegisterDialogResult(
    bool Success,
    decimal RequestedAmount,
    decimal CommissionAmount,
    int PaymentMethodId,
    string PaymentMethodName,
    bool IsTransfer,
    int? DispensedCashPaymentMethodId,
    decimal? DispensedAmount,
    int? ReceivedPaymentMethodId,
    string? ReferenceNumber = null);

/// <summary>8.150 (T10): desenlace del dialogo de espera del cajero.</summary>
public enum AuthorizationWaitOutcome
{
    Granted,
    Rejected,
    Expired,
    Cancelled,
    Failed
}

/// <summary>8.150 (T10): resultado del flujo de espera para el consumidor del POS.</summary>
public sealed record AuthorizationWaitResult(
    AuthorizationWaitOutcome Outcome,
    string? Message = null,
    string? RejectionReason = null);

public class PartialDeliveryDialogResult
{
    public System.Collections.Generic.List<PartialDeliveryItemRequestDto> Items { get; set; } = new();
    public string? Notes { get; set; }
}

/// <summary>
/// 8.177-T3 (S1): resultado del ajuste manual con los campos de auditoría capturados por el
/// diálogo (motivo estandarizado + observación). <see cref="Cancelled"/> representa diálogo
/// cancelado o stub headless sin UI.
/// </summary>
public sealed record AdjustStockDialogResult(
    bool Success,
    decimal QuantityChange,
    string Reason,
    Core.Entities.StockMovementReason? ReasonCode,
    string? Observation)
{
    public static AdjustStockDialogResult Cancelled { get; } = new(false, 0m, string.Empty, null, null);
}
