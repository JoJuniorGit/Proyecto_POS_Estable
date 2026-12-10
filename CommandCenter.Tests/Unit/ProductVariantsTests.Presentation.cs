using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Core.DTOs;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

public partial class ProductVariantsTests
{
    [Theory]
    [InlineData(0, "0 variantes cargadas")]
    [InlineData(1, "1 variante cargada")]
    [InlineData(2, "2 variantes cargadas")]
    public async Task VariantManagementViewModel_LoadVariants_SetsPluralizedCountMessage(
        int variantCount,
        string expectedMessage)
    {
        var mockProductService = new Mock<IProductService>();
        var mockExchangeRate = new Mock<IExchangeRateService>();
        var mockDialogService = new Mock<IDialogService>();

        var variants = Enumerable.Range(1, variantCount)
            .Select(index => new ProductDto
            {
                Id = index,
                Name = $"Variante {index}",
                SKU = $"SKU-{index}",
                ParentProductId = 900,
            })
            .ToList();
        mockProductService.Setup(s => s.GetVariantsAsync(900)).ReturnsAsync(variants);
        mockExchangeRate.SetupGet(s => s.CurrentRate).Returns(36.50m);

        var vm = new VariantManagementViewModel(
            mockProductService.Object,
            mockExchangeRate.Object,
            mockDialogService.Object,
            new ProductDto { Id = 900, Name = "Padre", SKU = "PADRE" });

        await vm.LoadVariantsAsync();

        Assert.Equal(expectedMessage, vm.StatusMessage);
        Assert.DoesNotContain(".", vm.StatusMessage);
    }
}
