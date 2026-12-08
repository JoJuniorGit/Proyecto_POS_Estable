using System;
using System.Collections.Generic;

namespace Core.Events;

public record SaleMadeEvent(
    int SaleId,
    DateTime SaleDate,
    IEnumerable<SaleItemSnapshot> Items,
    int? InvoiceNumber = null);

public record SaleItemSnapshot(
    int ProductId,
    decimal Quantity);
