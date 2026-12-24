using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Common;
using Core.DTOs;
using Core.Helpers;
using Core.Logging;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

/// <summary>
/// Auditoría de ventas por medio de pago: cajas cerradas seleccionables (última cerrada por
/// defecto) y tres listas de solo lectura sin paginación (Punto, Biopago y Transferencia / Pago
/// Móvil). Reemplaza al antiguo Centro de Auditoría de Kardex.
/// </summary>
public partial class SalesAuditViewModel : ObservableObject, IDisposable
{
    public const string AccessDeniedMessage = "Su rol no tiene acceso a la sección Auditoría.";

    private readonly IAuditClientService _auditService;
    private readonly IDispatcherInvoker _dispatcherInvoker;
    private CancellationTokenSource? _loadCts;
    private bool _suppressClosureReload;
    private int _disposed;

    public SalesAuditViewModel(
        IAuditClientService auditService,
        UserSession? userSession = null,
        IDispatcherInvoker? dispatcherInvoker = null)
    {
        ArgumentNullException.ThrowIfNull(auditService);
        _auditService = auditService;
        _dispatcherInvoker = dispatcherInvoker ?? new InlineDispatcherInvoker();
        UserSession = userSession;
    }

    public UserSession? UserSession { get; }

    public bool HasAccess => UserSession == null || UserSession.IsAdmin || UserSession.IsManager;

    public ObservableCollection<SalesAuditClosureOption> Closures { get; } = new();

    [ObservableProperty]
    private SalesAuditClosureOption? _selectedClosure;

    [ObservableProperty]
    private SalesAuditGroupViewModel _puntoGroup = SalesAuditGroupViewModel.Empty(
        SalesAuditPaymentGroupKeys.Punto, "Punto");

    [ObservableProperty]
    private SalesAuditGroupViewModel _biopagoGroup = SalesAuditGroupViewModel.Empty(
        SalesAuditPaymentGroupKeys.Biopago, "Biopago");

    [ObservableProperty]
    private SalesAuditGroupViewModel _transferenciaGroup = SalesAuditGroupViewModel.Empty(
        SalesAuditPaymentGroupKeys.TransferenciaPagoMovil, "Transferencia / Pago Móvil");

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private bool _isEmpty;

    [ObservableProperty]
    private string _selectedClosureSummary = "Sin caja cerrada seleccionada.";

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    partial void OnErrorMessageChanged(string? value) => OnPropertyChanged(nameof(HasError));

    partial void OnSelectedClosureChanged(SalesAuditClosureOption? value)
    {
        if (_suppressClosureReload || value is null)
        {
            return;
        }

        LoadAsync(value.Id).SafeFireAndForget("SalesAuditViewModel.SelectedClosureChanged");
    }

    /// <summary>Carga la auditoría al entrar a la vista, conservando la caja elegida si sigue existiendo.</summary>
    public Task EnsureLoadedAsync() => LoadAsync(SelectedClosure?.Id);

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync(SelectedClosure?.Id);

    private async Task LoadAsync(int? closureId)
    {
        if (!HasAccess)
        {
            ErrorMessage = AccessDeniedMessage;
            return;
        }

        var newCts = new CancellationTokenSource();
        var oldCts = Interlocked.Exchange(ref _loadCts, newCts);
        try
        {
            oldCts?.Cancel();
            oldCts?.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        var token = newCts.Token;
        IsBusy = true;
        ErrorMessage = null;

        try
        {
            var response = await _auditService.GetSalesAuditAsync(closureId, token);
            if (token.IsCancellationRequested)
            {
                return;
            }

            void Apply()
            {
                _suppressClosureReload = true;
                try
                {
                    Closures.Clear();
                    foreach (var closure in response.Closures ?? Array.Empty<SalesAuditClosureDto>())
                    {
                        Closures.Add(new SalesAuditClosureOption(closure));
                    }

                    var selectedId = response.SelectedClosure?.Id;
                    SelectedClosure = Closures.FirstOrDefault(option => option.Id == selectedId)
                        ?? Closures.FirstOrDefault();
                }
                finally
                {
                    _suppressClosureReload = false;
                }

                ApplySelectedClosureSummary(response.SelectedClosure);
                ApplyGroups(response.Groups);
                IsEmpty = response.SelectedClosure is null;
            }

            if (!_dispatcherInvoker.CheckAccess())
            {
                _dispatcherInvoker.Invoke(Apply);
            }
            else
            {
                Apply();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ClientStateLogger.LogError($"Fallo al cargar la Auditoría: {ex.Message}", nameof(SalesAuditViewModel));
            ErrorMessage = $"No se pudo cargar la Auditoría: {ex.Message}";
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                IsBusy = false;
            }
        }
    }

    private void ApplySelectedClosureSummary(SalesAuditClosureDto? closure)
    {
        if (closure is null)
        {
            SelectedClosureSummary = "Sin caja cerrada seleccionada.";
            return;
        }

        var closedLocal = TimeZoneHelper.ToVenezuelaTime(closure.ClosedAtUtc)
            .ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);
        SelectedClosureSummary =
            $"Caja del {closure.BusinessDay:dd/MM/yyyy} · Cerrada {closedLocal} · {closure.CashierName}";
    }

    private void ApplyGroups(IReadOnlyList<SalesAuditGroupDto>? groups)
    {
        PuntoGroup = MapGroup(
            groups,
            SalesAuditPaymentGroupKeys.Punto,
            "Punto");
        BiopagoGroup = MapGroup(
            groups,
            SalesAuditPaymentGroupKeys.Biopago,
            "Biopago");
        TransferenciaGroup = MapGroup(
            groups,
            SalesAuditPaymentGroupKeys.TransferenciaPagoMovil,
            "Transferencia / Pago Móvil");
    }

    private static SalesAuditGroupViewModel MapGroup(
        IReadOnlyList<SalesAuditGroupDto>? groups,
        string key,
        string fallbackLabel)
    {
        var dto = groups?.FirstOrDefault(group =>
            string.Equals(group.Key, key, StringComparison.OrdinalIgnoreCase));
        return SalesAuditGroupViewModel.FromDto(dto, fallbackLabel);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _loadCts?.Cancel();
            _loadCts?.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        _loadCts = null;
        GC.SuppressFinalize(this);
    }
}

/// <summary>Opción del selector de caja cerrada.</summary>
public sealed class SalesAuditClosureOption
{
    public SalesAuditClosureOption(SalesAuditClosureDto dto)
    {
        ArgumentNullException.ThrowIfNull(dto);
        Id = dto.Id;
        BusinessDay = dto.BusinessDay;
        ClosedAtUtc = dto.ClosedAtUtc;
        CashierName = string.IsNullOrWhiteSpace(dto.CashierName) ? "Cajero Activo" : dto.CashierName;
    }

    public int Id { get; }
    public DateOnly BusinessDay { get; }
    public DateTime ClosedAtUtc { get; }
    public string CashierName { get; }

    public string BusinessDayDisplay => BusinessDay.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

    public string ClosedAtLocalDisplay => TimeZoneHelper.ToVenezuelaTime(ClosedAtUtc)
        .ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);

    public string DisplayText => $"Caja {BusinessDayDisplay} · Cerrada {ClosedAtLocalDisplay} · {CashierName}";
}

/// <summary>Una de las tres listas de la Auditoría.</summary>
public sealed class SalesAuditGroupViewModel
{
    public SalesAuditGroupViewModel(
        string key,
        string label,
        IEnumerable<SalesAuditRowViewModel> items,
        decimal totalAmountUsd,
        decimal totalAmountBsS)
    {
        Key = key;
        Label = label;
        Items = new ObservableCollection<SalesAuditRowViewModel>(items);
        TotalAmountUsd = totalAmountUsd;
        TotalAmountBsS = totalAmountBsS;
    }

    public string Key { get; }
    public string Label { get; }
    public ObservableCollection<SalesAuditRowViewModel> Items { get; }
    public decimal TotalAmountUsd { get; }
    public decimal TotalAmountBsS { get; }

    public int Count => Items.Count;
    public bool IsEmpty => Items.Count == 0;
    public string CountText => Count == 1 ? "1 pago" : $"{Count} pagos";
    public string EmptyText => "Sin pagos en esta caja.";
    public string TotalUsdDisplay => CurrencyDisplay.FormatPrimary(TotalAmountUsd);
    public string TotalBsSDisplay => CurrencyDisplay.FormatSecondary(TotalAmountBsS);

    public static SalesAuditGroupViewModel Empty(string key, string label) =>
        new(key, label, Array.Empty<SalesAuditRowViewModel>(), 0m, 0m);

    public static SalesAuditGroupViewModel FromDto(SalesAuditGroupDto? dto, string fallbackLabel)
    {
        if (dto is null)
        {
            return Empty(string.Empty, fallbackLabel);
        }

        var items = (dto.Items ?? Array.Empty<SalesAuditPaymentRowDto>())
            .Select(item => new SalesAuditRowViewModel(item))
            .ToList();
        var label = string.IsNullOrWhiteSpace(dto.Label) ? fallbackLabel : dto.Label;
        return new SalesAuditGroupViewModel(
            dto.Key ?? string.Empty,
            label,
            items,
            dto.TotalAmountUsd,
            dto.TotalAmountBsS);
    }
}

/// <summary>Fila de pago de la Auditoría con sus textos de presentación.</summary>
public sealed class SalesAuditRowViewModel
{
    private readonly SalesAuditPaymentRowDto _dto;

    public SalesAuditRowViewModel(SalesAuditPaymentRowDto dto)
    {
        ArgumentNullException.ThrowIfNull(dto);
        _dto = dto;
    }

    public int SaleId => _dto.SaleId;
    public decimal AmountUsd => _dto.AmountUsd;
    public decimal AmountBsS => _dto.AmountBsS;
    public bool IsCashAdvance => _dto.IsCashAdvance;

    public string SaleDisplay => _dto.InvoiceNumber.HasValue
        ? $"Factura N° {_dto.InvoiceNumber.Value}"
        : $"Venta #{_dto.SaleId}";

    public string DateLocalText => TimeZoneHelper.ToVenezuelaTime(_dto.PaymentDateUtc)
        .ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);

    public string CustomerName => string.IsNullOrWhiteSpace(_dto.CustomerName)
        ? "Consumidor Final"
        : _dto.CustomerName;

    public string PaymentMethodName => _dto.PaymentMethodName;

    public string ReferenceDisplay => string.IsNullOrWhiteSpace(_dto.ReferenceNumber)
        ? "Sin referencia"
        : _dto.ReferenceNumber!.Trim();

    public string AmountUsdDisplay => CurrencyDisplay.FormatPrimary(_dto.AmountUsd);
    public string AmountBsSDisplay => CurrencyDisplay.FormatSecondary(_dto.AmountBsS);
}
