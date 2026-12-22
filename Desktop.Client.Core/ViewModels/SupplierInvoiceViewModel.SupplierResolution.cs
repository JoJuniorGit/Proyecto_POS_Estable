using Core.DTOs;
using Core.Interfaces;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Desktop.Client.ViewModels;

/// <summary>
/// 8.212 (S3): resolución del proveedor detectado por OCR. Busca un proveedor existente por RIF
/// normalizado y luego por nombre normalizado; si no existe, no crea nada en el OCR: deja los
/// datos detectados en los campos editables de cabecera y crea/resuelve recién al stagear.
/// </summary>
public partial class SupplierInvoiceViewModel
{
    /// <summary>8.212 (S3): nombre de respaldo cuando el proveedor editado no tiene nombre.</summary>
    public const string DefaultDetectedSupplierName = "Proveedor detectado";

    /// <summary>8.212 (S3): los campos editables de cabecera tienen datos utilizables (RIF o nombre).</summary>
    public bool HasUsableSupplierFields =>
        NormalizeSupplierRif(SupplierRifOrNit).Length > 0 ||
        NormalizeSupplierName(SupplierCommercialName).Length > 0;

    partial void OnSupplierRifOrNitChanged(string value) => NotifySupplierHeaderChanged();

    partial void OnSupplierCommercialNameChanged(string value) => NotifySupplierHeaderChanged();

    private void NotifySupplierHeaderChanged()
    {
        OnPropertyChanged(nameof(HasUsableSupplierFields));
        OnPropertyChanged(nameof(CanStageInvoice));
        StageInvoiceCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Aplica las pistas detectadas por el OCR. Si coinciden con un proveedor existente (RIF
    /// normalizado primero, luego nombre normalizado) lo selecciona; si no, NO crea nada: deja el
    /// RIF/nombre detectados en los campos editables de cabecera para que el operador los corrija
    /// y la resolución/creación ocurra al preparar la factura.
    /// </summary>
    private void ApplyDetectedSupplier(string? detectedRif, string? detectedName)
    {
        var hasUsableRif = NormalizeSupplierRif(detectedRif).Length > 0;
        var hasUsableName = NormalizeSupplierName(detectedName).Length > 0;
        if (!hasUsableRif && !hasUsableName)
        {
            return;
        }

        var match = FindMatchingSupplier(detectedRif, detectedName);
        if (match is not null)
        {
            SelectedSupplier = match;
            return;
        }

        SelectedSupplier = null;
        SupplierRifOrNit = hasUsableRif ? detectedRif! : string.Empty;
        SupplierCommercialName = hasUsableName ? detectedName! : string.Empty;
    }

    /// <summary>
    /// 8.212 (S3): resuelve el proveedor para el staging OCR a partir de los campos editables de
    /// cabecera (no de un SelectedSupplier previo): coincide por RIF/nombre normalizados o lo crea
    /// con los valores editados (nombre de respaldo solo si está vacío; RIF duplicado refresca la
    /// búsqueda). Devuelve null si no hay datos utilizables o el alta falla (deja aviso al usuario).
    /// </summary>
    private async Task<SupplierSummaryDto?> ResolveSupplierForStagingAsync(CancellationToken cancellationToken)
    {
        var editedRif = NormalizeOcrHint(SupplierRifOrNit);
        var editedName = NormalizeOcrHint(SupplierCommercialName);
        var hasRif = NormalizeSupplierRif(editedRif).Length > 0;
        var hasName = NormalizeSupplierName(editedName).Length > 0;
        if (!hasRif && !hasName)
        {
            StatusMessage = "Indique el RIF o el nombre del proveedor (o selecciónelo de la lista) antes de preparar la factura.";
            _dialogService.ShowWarning("Proveedor requerido", StatusMessage);
            return null;
        }

        var match = FindMatchingSupplier(editedRif, editedName);
        if (match is not null)
        {
            return match;
        }

        var commercialName = hasName ? editedName! : DefaultDetectedSupplierName;
        try
        {
            var created = await _invoiceService.CreateSupplierAsync(
                new CreateSupplierRequestDto(hasRif ? editedRif : null, commercialName),
                cancellationToken);
            if (created is null)
            {
                StatusMessage = "No se pudo registrar el proveedor; seleccione uno existente o reintente.";
                _dialogService.ShowWarning("Proveedor requerido", StatusMessage);
                return null;
            }

            AddSupplier(created);
            return created;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            // Posible RIF/nombre ya existente en el hub (lista local desactualizada): se refresca
            // la búsqueda y se usa el existente en vez de duplicarlo.
            var existing = await TryFindExistingSupplierAsync(editedRif, editedName, cancellationToken);
            if (existing is not null)
            {
                AddSupplier(existing);
                return existing;
            }

            StatusMessage = $"No se pudo registrar el proveedor: {exception.Message}";
            _dialogService.ShowError("Error al registrar el proveedor", StatusMessage);
            return null;
        }
    }

    private async Task<SupplierSummaryDto?> TryFindExistingSupplierAsync(
        string? detectedRif,
        string? detectedName,
        CancellationToken cancellationToken)
    {
        try
        {
            var fetched = await _invoiceService.GetSuppliersAsync(
                NormalizeSupplierRif(detectedRif).Length > 0 ? detectedRif : null,
                NormalizeSupplierName(detectedName).Length > 0 ? detectedName : null,
                cancellationToken);
            if (fetched is null || fetched.Count == 0)
            {
                return null;
            }

            foreach (var supplier in fetched)
            {
                AddSupplier(supplier);
            }

            return FindMatchingSupplier(detectedRif, detectedName)
                ?? (fetched.Count == 1 ? fetched[0] : null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private SupplierSummaryDto? FindMatchingSupplier(string? detectedRif, string? detectedName)
    {
        var normalizedRif = NormalizeSupplierRif(detectedRif);
        var normalizedName = NormalizeSupplierName(detectedName);
        var candidates = new List<SupplierSummaryDto>();
        if (SelectedSupplier is not null)
        {
            candidates.Add(SelectedSupplier);
        }

        foreach (var supplier in Suppliers)
        {
            if (!candidates.Contains(supplier))
            {
                candidates.Add(supplier);
            }
        }

        if (normalizedRif.Length > 0)
        {
            var byRif = candidates.FirstOrDefault(supplier =>
                string.Equals(NormalizeSupplierRif(supplier.RifOrNit), normalizedRif, StringComparison.Ordinal));
            if (byRif is not null)
            {
                return byRif;
            }
        }

        if (normalizedName.Length > 0)
        {
            var byName = candidates.FirstOrDefault(supplier =>
                string.Equals(NormalizeSupplierName(supplier.CommercialName), normalizedName, StringComparison.Ordinal));
            if (byName is not null)
            {
                return byName;
            }
        }

        return null;
    }

    private void AddSupplier(SupplierSummaryDto supplier)
    {
        if (supplier.Id > 0 && Suppliers.Any(existing => existing.Id == supplier.Id))
        {
            return;
        }

        var normalizedRif = NormalizeSupplierRif(supplier.RifOrNit);
        if (normalizedRif.Length > 0 && Suppliers.Any(existing =>
                string.Equals(NormalizeSupplierRif(existing.RifOrNit), normalizedRif, StringComparison.Ordinal)))
        {
            return;
        }

        var normalizedName = NormalizeSupplierName(supplier.CommercialName);
        if (normalizedName.Length > 0 && Suppliers.Any(existing =>
                string.Equals(NormalizeSupplierName(existing.CommercialName), normalizedName, StringComparison.Ordinal)))
        {
            return;
        }

        Suppliers.Add(supplier);
    }

    private static string NormalizeSupplierRif(string? value) =>
        new((value ?? string.Empty)
            .Where(char.IsLetterOrDigit)
            .Select(char.ToUpperInvariant)
            .ToArray());

    private static string NormalizeSupplierName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var decomposed = value.Trim().Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        var pendingSeparator = false;

        foreach (var character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (char.IsLetterOrDigit(character))
            {
                if (pendingSeparator && builder.Length > 0)
                {
                    builder.Append(' ');
                }

                builder.Append(char.ToUpperInvariant(character));
                pendingSeparator = false;
            }
            else if (builder.Length > 0)
            {
                pendingSeparator = true;
            }
        }

        return builder.ToString();
    }
}
