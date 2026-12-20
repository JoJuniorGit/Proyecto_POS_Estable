namespace Core.DTOs;

public sealed class CheckoutToleranceSettingsDto
{
    public decimal SaleUnderpaymentToleranceBsS { get; set; } = 1.00m;
    public decimal SaleOverpaymentToleranceBsS { get; set; } = 1.00m;
    public decimal ChangeShortfallToleranceBsS { get; set; } = 1.00m;
    public decimal ChangeOverpaymentToleranceBsS { get; set; } = 1.00m;
    public bool ApplySaleTolerancesToElectronicMethods { get; set; }
}
