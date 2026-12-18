using System;
using System.Linq;
using System.Reflection;
using Backend.API.Controllers;
using Backend.API.Services;
using Backend.API.Startup;
using CommandCenter.Tests.Builders;
using Core.Events;
using Core.Interfaces;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using Sales.Module.Data;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class SalesDiValidationTests
{
    [Fact]
    public void SalesService_PublicConstructor_IsSingleWithZeroOptionalParameters()
    {
        var publicCtors = typeof(SalesService).GetConstructors(BindingFlags.Public | BindingFlags.Instance);
        var publicCtor = Assert.Single(publicCtors);

        Assert.NotNull(publicCtor.GetCustomAttribute<ActivatorUtilitiesConstructorAttribute>());

        var parameters = publicCtor.GetParameters();
        Assert.Equal(16, parameters.Length);
        Assert.All(parameters, parameter =>
        {
            Assert.False(parameter.IsOptional);
            Assert.False(parameter.HasDefaultValue);
        });
    }

    [Fact]
    public void SalesController_PublicConstructor_IsSingleWithZeroOptionalParameters()
    {
        var publicCtors = typeof(SalesController).GetConstructors(BindingFlags.Public | BindingFlags.Instance);
        var publicCtor = Assert.Single(publicCtors);

        Assert.NotNull(publicCtor.GetCustomAttribute<ActivatorUtilitiesConstructorAttribute>());

        var parameters = publicCtor.GetParameters();
        Assert.Equal(7, parameters.Length);
        Assert.All(parameters, parameter =>
        {
            Assert.False(parameter.IsOptional);
            Assert.False(parameter.HasDefaultValue);
        });
    }

    [Fact]
    public void ProductionBackendServices_ResolvesSalesServiceAndSalesController()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });
        builder.AddBackendServices(
            "Host=localhost;Port=5432;Database=di_validation_check;Username=postgres;Password=unused");
        builder.Services.AddSingleton(new IdempotencyTtl(IdempotencyTtl.Default));

        using var provider = builder.Services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var salesService = scope.ServiceProvider.GetRequiredService<ISalesService>();
        Assert.IsType<SalesService>(salesService);

        var controllerFactory = ActivatorUtilities.CreateFactory(typeof(SalesController), Type.EmptyTypes);
        var controller = controllerFactory(scope.ServiceProvider, null);
        Assert.IsType<SalesController>(controller);
    }

    [Fact]
    public void ServiceCollection_WithAllRequiredDependencies_ResolvesSalesServiceAndSalesController()
    {
        var services = CreateRequiredServiceCollection();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var salesService = scope.ServiceProvider.GetRequiredService<ISalesService>();
        Assert.IsType<SalesService>(salesService);

        var controller = ActivatorUtilities.CreateInstance<SalesController>(scope.ServiceProvider);
        Assert.NotNull(controller);
    }

    [Theory]
    [MemberData(nameof(SalesServiceRequiredDependencies))]
    public void SalesService_DiResolution_WhenRequiredDependencyMissing_ThrowsInvalidOperationException(Type missingDependencyType)
    {
        var services = CreateRequiredServiceCollection();
        RemoveServiceType(services, missingDependencyType);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.Throws<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService<ISalesService>());
    }

    [Theory]
    [MemberData(nameof(SalesControllerRequiredDependencies))]
    public void SalesController_DiResolution_WhenRequiredDependencyMissing_ThrowsInvalidOperationException(Type missingDependencyType)
    {
        var services = CreateRequiredServiceCollection();
        RemoveServiceType(services, missingDependencyType);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.Throws<InvalidOperationException>(() =>
            ActivatorUtilities.CreateInstance<SalesController>(scope.ServiceProvider));
    }

    [Theory]
    [MemberData(nameof(SalesServiceConstructorParameterIndices))]
    public void SalesService_PublicConstructor_NullParameter_ThrowsArgumentNullException(int nullIndex)
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var publicCtor = typeof(SalesService)
            .GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .Single();
        var parameters = publicCtor.GetParameters();

        object?[] args =
        {
            context,
            Mock.Of<IInventoryService>(),
            Mock.Of<IDomainEventDispatcher>(),
            Mock.Of<ICashDrawerService>(),
            Mock.Of<ISystemSettingsService>(),
            Mock.Of<IHoldOrderNotifier>(),
            Mock.Of<ILogger<SalesService>>(),
            Mock.Of<IMemoryCache>(),
            Mock.Of<ICreditService>(),
            Mock.Of<IMonetaryProfileService>(),
            Mock.Of<ICurrencyRateService>(),
            Mock.Of<ISalesClaimNotifier>(),
            Mock.Of<ICustomerCreditService>(),
            new IdempotencyTtl(IdempotencyTtl.Default),
            Mock.Of<ITimeZoneProvider>(),
            Mock.Of<IShiftOperationalLockGuard>()
        };

        args[nullIndex] = null;

        var ex = Assert.Throws<TargetInvocationException>(() => publicCtor.Invoke(args));
        var inner = Assert.IsType<ArgumentNullException>(ex.InnerException);
        Assert.Equal(parameters[nullIndex].Name, inner.ParamName);
    }

    [Theory]
    [MemberData(nameof(SalesControllerConstructorParameterIndices))]
    public void SalesController_PublicConstructor_NullParameter_ThrowsArgumentNullException(int nullIndex)
    {
        var publicCtor = typeof(SalesController)
            .GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .Single();
        var parameters = publicCtor.GetParameters();

        object?[] args =
        {
            Mock.Of<ISalesService>(),
            Mock.Of<ICurrentUserService>(),
            Mock.Of<IIdempotencyService>(),
            Mock.Of<IAuthorizationCoordinator>(),
            Mock.Of<ICheckoutCalculationService>(),
            Mock.Of<IManagementClaimService>(),
            Mock.Of<IManualPricePolicy>()
        };

        args[nullIndex] = null;

        var ex = Assert.Throws<TargetInvocationException>(() => publicCtor.Invoke(args));
        var inner = Assert.IsType<ArgumentNullException>(ex.InnerException);
        Assert.Equal(parameters[nullIndex].Name, inner.ParamName);
    }

    public static TheoryData<Type> SalesServiceRequiredDependencies() => new()
    {
        typeof(SalesDbContext),
        typeof(IInventoryService),
        typeof(IDomainEventDispatcher),
        typeof(ICashDrawerService),
        typeof(ISystemSettingsService),
        typeof(IHoldOrderNotifier),
        typeof(ILogger<SalesService>),
        typeof(IMemoryCache),
        typeof(ICreditService),
        typeof(IMonetaryProfileService),
        typeof(ICurrencyRateService),
        typeof(ISalesClaimNotifier),
        typeof(ICustomerCreditService),
        typeof(IdempotencyTtl),
        typeof(ITimeZoneProvider),
        typeof(IShiftOperationalLockGuard)
    };

    public static TheoryData<Type> SalesControllerRequiredDependencies() => new()
    {
        typeof(ISalesService),
        typeof(ICurrentUserService),
        typeof(IIdempotencyService),
        typeof(IAuthorizationCoordinator),
        typeof(ICheckoutCalculationService),
        typeof(IManagementClaimService),
        typeof(IManualPricePolicy)
    };

    public static TheoryData<int> SalesServiceConstructorParameterIndices()
    {
        var data = new TheoryData<int>();
        for (int i = 0; i < 16; i++)
        {
            data.Add(i);
        }
        return data;
    }

    public static TheoryData<int> SalesControllerConstructorParameterIndices()
    {
        var data = new TheoryData<int>();
        for (int i = 0; i < 7; i++)
        {
            data.Add(i);
        }
        return data;
    }

    private static IServiceCollection CreateRequiredServiceCollection()
    {
        var services = new ServiceCollection();
        services.AddDbContext<SalesDbContext>(options =>
            options.UseInMemoryDatabase(Guid.NewGuid().ToString()));
        services.AddScoped(_ => Mock.Of<IInventoryService>());
        services.AddScoped(_ => Mock.Of<IDomainEventDispatcher>());
        services.AddScoped(_ => Mock.Of<ICashDrawerService>());
        services.AddScoped(_ => Mock.Of<ISystemSettingsService>());
        services.AddScoped(_ => Mock.Of<IHoldOrderNotifier>());
        services.AddSingleton(_ => Mock.Of<ILogger<SalesService>>());
        services.AddSingleton(_ => Mock.Of<IMemoryCache>());
        services.AddScoped(_ => Mock.Of<ICreditService>());
        services.AddScoped(_ => Mock.Of<IMonetaryProfileService>());
        services.AddScoped(_ => Mock.Of<ICurrencyRateService>());
        services.AddScoped(_ => Mock.Of<ISalesClaimNotifier>());
        services.AddScoped(_ => Mock.Of<ICustomerCreditService>());
        services.AddSingleton(new IdempotencyTtl(IdempotencyTtl.Default));
        services.AddScoped(_ => Mock.Of<ITimeZoneProvider>());
        services.AddScoped(_ => Mock.Of<IShiftOperationalLockGuard>());
        services.AddScoped<ISalesService, SalesService>();

        services.AddScoped(_ => Mock.Of<ICurrentUserService>());
        services.AddScoped(_ => Mock.Of<IIdempotencyService>());
        services.AddScoped(_ => Mock.Of<IAuthorizationCoordinator>());
        services.AddScoped(_ => Mock.Of<ICheckoutCalculationService>());
        services.AddScoped(_ => Mock.Of<IManagementClaimService>());
        services.AddScoped(_ => Mock.Of<IManualPricePolicy>());

        return services;
    }

    private static void RemoveServiceType(IServiceCollection services, Type serviceType)
    {
        for (int i = services.Count - 1; i >= 0; i--)
        {
            if (services[i].ServiceType == serviceType)
            {
                services.RemoveAt(i);
            }
        }
    }
}
