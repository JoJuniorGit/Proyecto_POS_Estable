using CommunityToolkit.Mvvm.Input;
using Core.Common;
using Core.DTOs;
using Core.Interfaces;
using Desktop.Client.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Desktop.Client.ViewModels;

/// <summary>
/// 8.241: flujo directo de la vista previa OCR/manual. Muestra el producto del catálogo vinculado
/// por línea, permite cambiarlo o marcar "Crear producto", y confirma la factura en una sola acción
/// (staging interno + creación de productos nuevos + confirm).
/// </summary>
public partial class SupplierInvoiceViewModel
{
    private static readonly Regex PreviewBarcodePattern = new(
        @"^\d{8,14}$",
        RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    public bool IsOcrPreviewMode => IsOcrSource && StagedInvoice is null;

    private async Task ApplyOcrPreviewMatchesAsync(CancellationToken cancellationToken)
    {
        if (Lines.Count == 0 || _invoiceService is not ISupplierInvoicePreviewMatcher matcher)
        {
            return;
        }

        try
        {
            var request = new SupplierInvoiceMatchPreviewRequestDto(
                SelectedSupplier?.Id,
                Lines.Select(line => line.ToStageLine()).ToArray());
            var matches = await matcher.PreviewMatchesAsync(request, cancellationToken);
            var byIndex = matches
                .GroupBy(match => match.LineIndex)
                .ToDictionary(group => group.Key, group => group.Last());
            for (var index = 0; index < Lines.Count; index++)
            {
                if (byIndex.TryGetValue(index, out var match))
                {
                    Lines[index].ApplyPreviewMatch(match);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            StatusMessage += " No se pudieron previsualizar los productos vinculados; use Cambiar o marque Crear producto.";
            foreach (var line in Lines)
            {
                line.CreateProduct = true;
            }
        }

        RefreshCommandStates();
    }

    private bool CanChangeLinkedProduct(SupplierInvoiceLineViewModel? line) =>
        CanMutateCatalog && !IsBusy && !_isCreatingProduct &&
        IsOcrPreviewMode && line is not null && line.IsLocalPreviewLine && !line.CreateProduct;

    /// <summary>8.241: cambia el producto vinculado de una línea de la vista previa.</summary>
    [RelayCommand(CanExecute = nameof(CanChangeLinkedProduct))]
    private async Task ChangeLinkedProductAsync(SupplierInvoiceLineViewModel? line, CancellationToken cancellationToken)
    {
        if (line is null || !CanChangeLinkedProduct(line))
        {
            return;
        }

        if (!CanMutateCatalog)
        {
            ShowAccessDenied();
            return;
        }

        _isCreatingProduct = true;
        try
        {
            var dialogViewModel = new CreateInvoiceProductDialogViewModel(
                line,
                IsLocalSecondaryCurrency,
                (query, token) => _invoiceService.SearchCatalogProductsAsync(query, token),
                globalUsdRoundingRule: _globalUsdRoundingRule,
                localCurrencyLabel: DisplayCurrencyCode(LocalCurrencyOption));
            if (_dialogService.ShowCreateInvoiceProductDialog(dialogViewModel) != true)
            {
                return;
            }

            if (dialogViewModel.IsLinkExistingMode)
            {
                var selectedProducts = dialogViewModel.GetEffectiveSelectedProducts();
                if (selectedProducts.Count != 1)
                {
                    StatusMessage = "Seleccione un solo producto para vincular la línea.";
                    _dialogService.ShowWarning("Selección de producto", StatusMessage);
                    return;
                }

                var marginOverrides = dialogViewModel.GetSelectedMarginOverrides();
                var selectedMargin = marginOverrides.FirstOrDefault(item => item.ProductId == selectedProducts[0].Id);
                line.ApplyLinkedProduct(selectedProducts[0], selectedMargin?.MarginRetail, selectedMargin?.MarginWholesale);
                StatusMessage = $"Línea vinculada a '{selectedProducts[0].Name}'. Revise y confirme la factura.";
            }
            else
            {
                line.EditName = dialogViewModel.Name.Trim();
                line.EditBarcode = dialogViewModel.Barcode.Trim();
                line.CreateProduct = true;
                line.MarginRetailOverride = _defaultProfitMarginPercent;
                line.MarginWholesaleOverride = _defaultProfitMarginPercent;
                StatusMessage = $"Se creará el producto '{dialogViewModel.Name.Trim()}' al confirmar la factura.";
            }
        }
        finally
        {
            _isCreatingProduct = false;
            RefreshCommandStates();
        }
    }

    private async Task ConfirmOcrPreviewAsync(CancellationToken cancellationToken)
    {
        if (!CanConfirmInvoice)
        {
            return;
        }

        var approvedLines = Lines.Where(line => line.IsApproved).ToList();
        if (approvedLines.Count == 0)
        {
            _dialogService.ShowWarning("Sin líneas aprobadas", "Apruebe al menos una línea válida antes de procesar la factura.");
            return;
        }

        foreach (var line in approvedLines)
        {
            if (!line.HasReadableIdentifier)
            {
                StatusMessage = OcrMissingIdentifierMessage;
                _dialogService.ShowWarning("Filas OCR incompletas", OcrMissingIdentifierMessage);
                return;
            }

            if (line.HasInvalidMarginRetailInput || line.HasInvalidMarginWholesaleInput)
            {
                StatusMessage = "Porcentaje de ganancia inválido: use un número entre 0 y 100000 (coma o punto decimal).";
                _dialogService.ShowWarning("Ganancia inválida", StatusMessage);
                return;
            }

            if (line.CreateProduct)
            {
                var productName = (string.IsNullOrWhiteSpace(line.EditName) ? line.Name : line.EditName)?.Trim() ?? string.Empty;
                if (productName.Length is 0 or > 100)
                {
                    StatusMessage = "Indique un nombre de producto de 1 a 100 caracteres para las líneas marcadas Crear producto.";
                    _dialogService.ShowWarning("Producto nuevo inválido", StatusMessage);
                    return;
                }

                var barcode = (line.EditBarcode ?? string.Empty).Trim();
                if (barcode.Length > 0 && !PreviewBarcodePattern.IsMatch(barcode))
                {
                    StatusMessage = "El código de barras debe tener entre 8 y 14 dígitos numéricos o quedar vacío.";
                    _dialogService.ShowWarning("Código de barras inválido", StatusMessage);
                    return;
                }
            }
            else if (line.LinkedProductId is null)
            {
                var displayName = string.IsNullOrWhiteSpace(line.EditName) ? line.Name : line.EditName;
                StatusMessage = $"La línea '{displayName}' no tiene un producto vinculado. Seleccione un producto o marque 'Crear producto'.";
                _dialogService.ShowWarning("Producto no vinculado", StatusMessage);
                return;
            }
        }

        if (!_dialogService.ShowConfirm(
                "Confirmar factura",
                $"¿Confirma el procesamiento de {approvedLines.Count} línea(s) aprobada(s)? Esta acción actualizará costos, márgenes y existencias."))
        {
            return;
        }

        IsBusy = true;
        StatusMessage = "Preparando y procesando la factura...";
        try
        {
            var supplier = await ResolveSupplierForStagingAsync(cancellationToken);
            if (supplier is null)
            {
                return;
            }

            SelectedSupplier = supplier;
            if (!HasValidAppliedRate)
            {
                StatusMessage = RateValidationMessage;
                _dialogService.ShowWarning("Tasa requerida", StatusMessage);
                return;
            }

            var stageLines = approvedLines
                .Select(line => line.ToStageLine() with
                {
                    LinkedProductId = line.CreateProduct ? null : line.LinkedProductId,
                    CreateNewProduct = line.CreateProduct
                })
                .ToArray();
            var staged = await StagePreviewLinesAsync(supplier, stageLines, cancellationToken);
            if (staged.Lines.Count != approvedLines.Count)
            {
                throw new InvalidOperationException("El staging no devolvió la misma cantidad de líneas aprobadas.");
            }

            for (var index = 0; index < approvedLines.Count; index++)
            {
                var previewLine = approvedLines[index];
                if (!previewLine.CreateProduct)
                {
                    continue;
                }

                var productName = (string.IsNullOrWhiteSpace(previewLine.EditName) ? previewLine.Name : previewLine.EditName)?.Trim() ?? string.Empty;
                var barcode = (previewLine.EditBarcode ?? string.Empty).Trim();
                staged = await _invoiceService.CreateProductFromLineAsync(
                    staged.Id,
                    staged.Lines[index].Id,
                    new CreateInvoiceProductRequestDto(barcode, productName),
                    cancellationToken);
            }

            var confirmLines = new List<ConfirmLineDto>(staged.Lines.Count);
            for (var index = 0; index < staged.Lines.Count; index++)
            {
                var stagedLine = staged.Lines[index];
                var previewLine = approvedLines[index];
                confirmLines.Add(new ConfirmLineDto(
                    stagedLine.Id,
                    IsApproved: true,
                    MarginRetailOverride: previewLine.MarginRetailOverride,
                    MarginWholesaleOverride: previewLine.MarginWholesaleOverride,
                    ConversionFactor: null));
            }

            decimal? confirmAppliedRate = IsLocalSecondaryCurrency
                ? (TryParseAppliedRate(AppliedRateText, out var parsedConfirmRate) && parsedConfirmRate > 0m
                    ? Math.Round(parsedConfirmRate, 4, MidpointRounding.AwayFromZero)
                    : null)
                : 1m;
            var confirmRequest = new ConfirmSupplierInvoiceRequestDto(
                confirmLines,
                confirmAppliedRate,
                SelectedCurrency,
                RoundingRule);
            var result = await _invoiceService.ConfirmAsync(staged.Id, confirmRequest, cancellationToken);
            LoadStagedInvoice(result);
            ClearOcrReviewState();
            StatusMessage = string.Equals(result.Status, "PendingSync", StringComparison.OrdinalIgnoreCase)
                ? $"Factura #{result.Id} guardada localmente; se confirmará al sincronizar con el hub."
                : $"Factura #{result.Id} procesada correctamente.";
            _dialogService.ShowInfo("Factura procesada", StatusMessage);
        }
        catch (Exception exception)
        {
            StatusMessage = $"No se pudo procesar la factura: {exception.Message}";
            _dialogService.ShowError("Error al procesar la factura", StatusMessage);
        }
        finally
        {
            IsBusy = false;
            RefreshCommandStates();
        }
    }

    private async Task<SupplierInvoiceDetailDto> StagePreviewLinesAsync(
        SupplierSummaryDto supplier,
        IReadOnlyList<StageLineDto> lines,
        CancellationToken cancellationToken)
    {
        var appliedRate = IsLocalSecondaryCurrency
            ? (TryParseAppliedRate(AppliedRateText, out var parsedRate) ? parsedRate : 0m)
            : 1m;
        var request = new StageSupplierInvoiceRequestDto(
            supplier.Id,
            supplier.RifOrNit,
            supplier.CommercialName,
            ColumnMapping: null,
            lines,
            SelectedCurrency,
            appliedRate,
            OcrSourced: true);
        return await _invoiceService.StageAsync(request, cancellationToken);
    }
}
