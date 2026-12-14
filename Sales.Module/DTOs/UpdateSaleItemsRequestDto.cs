using System.Collections.Generic;

namespace Sales.Module.DTOs;

public class UpdateSaleItemsRequestDto
{
    public decimal ExchangeRate { get; set; }

    public List<UpdateSaleItemDto> Items { get; set; } = new();
}

public class UpdateSaleItemDto
{
    // 0 = línea nueva. Para líneas existentes, el cliente envía el Id de SaleItem: es la
    // identidad que impide confundir una línea con precio manual con una re-adición a catálogo.
    public int SaleItemId { get; set; }
    public int ProductId { get; set; }
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
}
