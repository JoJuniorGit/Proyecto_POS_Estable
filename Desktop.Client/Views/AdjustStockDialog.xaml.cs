using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.ViewModels;

namespace Desktop.Client.Views;

public partial class AdjustStockDialog : Window
{
    // Pinceles congelados: se comparten entre instancias y no dependen del hilo que abrió el diálogo.
    private static readonly SolidColorBrush IncreaseStockBrush = CreateFrozenBrush(0x04, 0x78, 0x57);
    private static readonly SolidColorBrush DecreaseStockBrush = CreateFrozenBrush(0xB9, 0x1C, 0x1C);
    private static readonly SolidColorBrush PillIncreaseBackgroundBrush = CreateFrozenBrush(0xEC, 0xFD, 0xF5);
    private static readonly SolidColorBrush PillIncreaseBorderBrush = CreateFrozenBrush(0xA7, 0xF3, 0xD0);
    private static readonly SolidColorBrush PillDecreaseBackgroundBrush = CreateFrozenBrush(0xFE, 0xF2, 0xF2);
    private static readonly SolidColorBrush PillDecreaseBorderBrush = CreateFrozenBrush(0xFE, 0xCA, 0xCA);
    private static readonly SolidColorBrush DangerBrush = CreateFrozenBrush(0xDC, 0x26, 0x26);
    private static readonly SolidColorBrush WarningBrush = CreateFrozenBrush(0xB4, 0x53, 0x09);
    private static readonly SolidColorBrush NeutralCounterBrush = CreateFrozenBrush(0x64, 0x74, 0x8B);

    private readonly decimal _currentStock;
    private readonly string _unitLabel;
    private readonly bool _isFractional;

    public decimal QuantityChange { get; private set; }
    public string Reason { get; private set; } = string.Empty;

    /// <summary>8.177-T3 (S1/S4): clasificación estandarizada obligatoria del ajuste manual.</summary>
    public StockMovementReason? ReasonCode { get; private set; }

    /// <summary>8.177-T3 (S1/S4): observación obligatoria del ajuste manual.</summary>
    public string? Observation { get; private set; }

    public AdjustStockDialog(ProductDto product)
    {
        InitializeComponent();

        _currentStock = product.StockQuantity;
        _unitLabel = product.UnitOfMeasure.ToString();
        _isFractional = product.IsFractional;

        ProductSubtitleText.Text = string.IsNullOrWhiteSpace(product.Name)
            ? "Registra una entrada o salida manual con respaldo de auditoría."
            : string.IsNullOrWhiteSpace(product.SKU)
                ? product.Name
                : $"{product.Name} · SKU {product.SKU}";
        CurrentStockValueText.Text = $"{FormatQuantity(_currentStock)} {_unitLabel}";
        QuantityUnitText.Text = _unitLabel;

        ReasonCodeCombo.ItemsSource = Enum.GetValues<StockMovementReason>()
            .Select(reason => new StockMovementReasonOption(reason, StockMovementLabels.Reason(reason)))
            .ToList();

        // Los campos ya existen: cablear acá evita handlers disparados durante InitializeComponent.
        QuantityInput.TextChanged += QuantityInput_TextChanged;
        QuantityInput.PreviewTextInput += QuantityInput_PreviewTextInput;
        DataObject.AddPastingHandler(QuantityInput, QuantityInput_Pasting);
        RadioIncrease.Checked += AdjustmentMode_Checked;
        RadioDecrease.Checked += AdjustmentMode_Checked;
        ReasonInput.TextChanged += ReasonInput_TextChanged;
        ObservationInput.TextChanged += ObservationInput_TextChanged;

        // La ayuda y el placeholder reflejan el tipo de unidad del producto.
        QuantityHelpText.Text = _isFractional ? "Admite decimales (hasta 3)" : "Solo cantidades enteras";
        QuantityPlaceholder.Text = _isFractional ? "Ej. 1.5" : "Ej. 5";

        UpdateLiveProjection();
        UpdateReasonCounter();
        UpdateObservationCounter();
        QuantityInput.Focus();
    }

    /// <summary>
    /// Filtro de caracteres del campo cantidad, compartido por tecleo y pegado. Acepta estados
    /// intermedios como "5." o "." mientras se escribe; el guardado exige el formato final.
    /// </summary>
    public static bool IsQuantityTextAllowed(string? text, bool isFractional)
    {
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }

        bool hasSeparator = false;
        int decimalDigits = 0;
        foreach (char character in text)
        {
            if (character is >= '0' and <= '9')
            {
                if (hasSeparator)
                {
                    decimalDigits++;
                }

                continue;
            }

            if (!isFractional || (character != '.' && character != ','))
            {
                return false;
            }

            if (hasSeparator)
            {
                return false;
            }

            hasSeparator = true;
        }

        return !hasSeparator || decimalDigits <= 3;
    }

    /// <summary>
    /// 8.177-T3 (S1/S4): validación pura del ajuste manual (testeable sin instanciar la ventana).
    /// Devuelve el mensaje y el campo a enfocar cuando el ajuste no puede confirmarse.
    /// </summary>
    public static (bool IsValid, string Message, string FocusField) ValidateAdjustment(
        string? quantityText,
        string? reasonText,
        StockMovementReason? reasonCode,
        string? observation,
        bool isFractional = false,
        decimal? currentStock = null,
        bool isDecrease = false)
    {
        var rawText = (quantityText ?? string.Empty).Trim().Replace(',', '.');
        if (!decimal.TryParse(rawText, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal absoluteQty) || absoluteQty <= 0m)
        {
            return (false, "Por favor ingrese una cantidad positiva mayor a 0.", "quantity");
        }

        if (!isFractional && absoluteQty != Math.Truncate(absoluteQty))
        {
            return (false, "Este producto solo admite cantidades enteras (unidades).", "quantity");
        }

        if (isFractional)
        {
            var separatorIndex = rawText.IndexOf('.');
            if (separatorIndex >= 0 && rawText.Length - separatorIndex - 1 > 3)
            {
                return (false, "La cantidad admite hasta 3 decimales.", "quantity");
            }
        }

        // Paridad con el Range del backend: el monto absoluto no puede superar 1,000,000.
        if (absoluteQty > 1_000_000m)
        {
            return (false, "La cantidad no puede superar 1,000,000.", "quantity");
        }

        // La dirección la define el selector segmentado; el backend no admite stock negativo.
        if (isDecrease && currentStock.HasValue && absoluteQty > currentStock.Value)
        {
            var stockText = currentStock.Value.ToString("#,##0.###", CultureInfo.InvariantCulture);
            return (false, $"La cantidad a descontar no puede superar el stock actual ({stockText}).", "quantity");
        }

        if (string.IsNullOrWhiteSpace(reasonText) || reasonText.Trim().Length < 3)
        {
            return (false, "Debe ingresar un motivo o descripción explícita (mínimo 3 caracteres) para justificar el ajuste de inventario.", "reason");
        }

        if (reasonText.Trim().Length > 200)
        {
            return (false, "El motivo no puede exceder los 200 caracteres.", "reason");
        }

        if (reasonCode == null)
        {
            return (false, "Debe seleccionar un motivo estandarizado (obligatorio para la auditoría del movimiento).", "reasonCode");
        }

        if (string.IsNullOrWhiteSpace(observation))
        {
            return (false, "La observación es obligatoria para la auditoría del ajuste manual.", "observation");
        }

        if (observation.Trim().Length > 500)
        {
            return (false, "La observación no puede exceder los 500 caracteres.", "observation");
        }

        return (true, string.Empty, string.Empty);
    }

    private void QuantityInput_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        UpdateLiveProjection();
    }

    private void QuantityInput_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        // Se compone el texto resultante (con selección/caret) y se bloquea la tecla si quedaría inválido.
        if (!IsQuantityTextAllowed(ComposeQuantityCandidateText(e.Text), _isFractional))
        {
            e.Handled = true;
        }
    }

    private void QuantityInput_Pasting(object sender, DataObjectPastingEventArgs e)
    {
        var pastedText = GetPastedText(e.SourceDataObject);
        if (pastedText is null || !IsQuantityTextAllowed(ComposeQuantityCandidateText(pastedText), _isFractional))
        {
            e.CancelCommand();
        }
    }

    private static string? GetPastedText(IDataObject dataObject)
    {
        if (dataObject.GetDataPresent(DataFormats.UnicodeText))
        {
            return dataObject.GetData(DataFormats.UnicodeText) as string;
        }

        return dataObject.GetDataPresent(DataFormats.Text)
            ? dataObject.GetData(DataFormats.Text) as string
            : null;
    }

    private string ComposeQuantityCandidateText(string insertedText)
    {
        var currentText = QuantityInput.Text ?? string.Empty;
        int start = Math.Clamp(QuantityInput.SelectionStart, 0, currentText.Length);
        int length = Math.Clamp(QuantityInput.SelectionLength, 0, currentText.Length - start);
        return currentText.Remove(start, length).Insert(start, insertedText);
    }

    private void AdjustmentMode_Checked(object sender, RoutedEventArgs e)
    {
        UpdateLiveProjection();
    }

    private void ReasonInput_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        UpdateReasonCounter();
    }

    private void ObservationInput_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        UpdateObservationCounter();
    }

    private void UpdateLiveProjection()
    {
        bool isDecrease = RadioDecrease.IsChecked == true;
        var rawText = (QuantityInput.Text ?? string.Empty).Replace(',', '.');
        if (!decimal.TryParse(rawText, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal quantity) || quantity <= 0)
        {
            quantity = 0m;
        }

        decimal projectedStock = isDecrease ? _currentStock - quantity : _currentStock + quantity;
        var quantityText = FormatQuantity(quantity);

        ProjectionPillText.Text = isDecrease ? $"−{quantityText} →" : $"+{quantityText} →";
        ProjectionPill.Background = isDecrease ? PillDecreaseBackgroundBrush : PillIncreaseBackgroundBrush;
        ProjectionPill.BorderBrush = isDecrease ? PillDecreaseBorderBrush : PillIncreaseBorderBrush;
        ProjectionPillText.Foreground = isDecrease ? DecreaseStockBrush : IncreaseStockBrush;
        QuantitySignFrame.Background = isDecrease ? PillDecreaseBackgroundBrush : PillIncreaseBackgroundBrush;
        QuantitySignText.Text = isDecrease ? "−" : "+";
        QuantitySignText.Foreground = isDecrease ? DecreaseStockBrush : IncreaseStockBrush;
        ProjectedStockValueText.Text = $"{FormatQuantity(projectedStock)} {_unitLabel}";
        ProjectedStockValueText.Foreground = projectedStock < 0m
            ? DangerBrush
            : isDecrease ? DecreaseStockBrush : IncreaseStockBrush;
    }

    private void UpdateReasonCounter()
    {
        var length = ReasonInput.Text?.Length ?? 0;
        ReasonCounterText.Text = $"{length} / 200";
        ReasonCounterText.Foreground = length is > 0 and < 3 || length > 200
            ? DangerBrush
            : length >= 180 ? WarningBrush : NeutralCounterBrush;
    }

    private void UpdateObservationCounter()
    {
        var length = ObservationInput.Text?.Length ?? 0;
        ObservationCounterText.Text = $"{length} / 500";
        ObservationCounterText.Foreground = length > 500
            ? DangerBrush
            : length >= 450 ? WarningBrush : NeutralCounterBrush;
    }

    private static string FormatQuantity(decimal value) =>
        value.ToString("#,##0.###", CultureInfo.CurrentCulture);

    private static SolidColorBrush CreateFrozenBrush(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            e.Handled = true;
            Save_Click(this, new RoutedEventArgs());
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        ValidationBanner.Visibility = Visibility.Collapsed;

        var selectedReason = ReasonCodeCombo.SelectedItem as StockMovementReasonOption;
        bool isDecrease = RadioDecrease.IsChecked == true;
        var validation = ValidateAdjustment(
            QuantityInput.Text,
            ReasonInput.Text,
            selectedReason?.Value,
            ObservationInput.Text,
            _isFractional,
            _currentStock,
            isDecrease);
        if (!validation.IsValid)
        {
            ShowValidationMessage(validation.Message);
            FocusInvalidField(validation.FocusField);
            return;
        }

        // La dirección del ajuste la define el selector segmentado, no el signo escrito.
        var rawText = QuantityInput.Text.Replace(',', '.');
        _ = decimal.TryParse(rawText, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal absoluteQty);
        QuantityChange = isDecrease ? -absoluteQty : absoluteQty;
        Reason = ReasonInput.Text.Trim();
        ReasonCode = selectedReason!.Value;
        Observation = ObservationInput.Text.Trim();

        DialogResult = true;
    }

    private void FocusInvalidField(string field)
    {
        switch (field)
        {
            case "quantity":
                QuantityInput.Focus();
                break;
            case "reason":
                ReasonInput.Focus();
                break;
            case "reasonCode":
                ReasonCodeCombo.Focus();
                break;
            case "observation":
                ObservationInput.Focus();
                break;
        }
    }

    private void ShowValidationMessage(string message)
    {
        ValidationMessageText.Text = message;
        ValidationBanner.Visibility = Visibility.Visible;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
