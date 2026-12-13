using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Microsoft.EntityFrameworkCore;
using Sales.Module.Data;
using Sales.Module.Entities;
using CreateClosureCommand = Sales.Module.Interfaces.CreateClosureCommand;
using DeclaredPaymentAmount = Sales.Module.Interfaces.DeclaredPaymentAmount;
using ServerCashService = Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests;

public class CashDrawerClosureTests
{
    // 8.153 (SEC-06): el arqueo teórico solo es visible para supervisores; estas pruebas
    // ejercitan el saldo del cliente con una sesión Admin para conservar su cobertura.
    private static UserSession CreateAdminSession()
    {
        var session = new UserSession();
        session.SetUser(new UserDto { Id = 1, Name = "Supervisor Test", Cedula = "V-1", Role = UserRole.Admin });
        return session;
    }

    private SalesDbContext GetInMemoryDbContext()
    {
        var options = new DbContextOptionsBuilder<SalesDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new SalesDbContext(options);
    }

    private class MockExchangeRateService : IExchangeRateService
    {
        public decimal CurrentRate { get; set; } = 50.0m;
        public DateTime? LastUpdated { get; set; } = DateTime.UtcNow;
        public bool IsRateOutdated => false;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<(decimal Rate, DateTime? LastUpdated)> GetCurrentRateAsync() => Task.FromResult((50.0m, (DateTime?)DateTime.UtcNow));

        public Task<List<ExchangeRateHistoryDto>> GetHistoryAsync() => Task.FromResult(new List<ExchangeRateHistoryDto>());

        public Task SaveRateAsync(decimal rate)
        {
            CurrentRate = rate;
            return Task.CompletedTask;
        }

        public Task<(decimal Rate, DateTime? LastUpdated)> SyncBcvAsync() => Task.FromResult((50.0m, (DateTime?)DateTime.UtcNow));
    }

    private class MockClientCashDrawerService : ICashDrawerService
    {
        private readonly ServerCashService.CashDrawerService _serverService;

        public MockClientCashDrawerService(ServerCashService.CashDrawerService serverService)
        {
            _serverService = serverService;
        }

        public async Task<CashDrawerSessionDto?> GetActiveSessionAsync()
        {
            var session = await _serverService.GetActiveSessionWithTransactionsAsync();
            if (session == null) return null;

            return new CashDrawerSessionDto
            {
                Id = session.Id,
                OpenedAt = session.OpenedAt,
                OpeningBalanceLocal = session.OpeningBalanceLocal,
                OpeningExchangeRate = session.OpeningExchangeRate,
                Status = session.Status == Sales.Module.Entities.CashDrawerStatus.Open ? Desktop.Client.Services.CashDrawerStatus.Open : Desktop.Client.Services.CashDrawerStatus.Closed,
                Transactions = session.Transactions.Select(t => new CashTransactionDto
                {
                    Id = t.Id,
                    Type = (Desktop.Client.Services.CashTransactionType)(int)t.Type,
                    Source = (Desktop.Client.Services.CashTransactionSource)(int)t.Source,
                    AmountLocal = t.AmountLocal,
                    AmountUsd = t.AmountUsd,
                    Description = t.Description,
                    IsPhysicalCash = t.IsPhysicalCash,
                    TransactionTimeLocal = t.TransactionTime
                }).ToList()
            };
        }

        public async Task<decimal> GetCurrentBalanceLocalAsync(int sessionId)
        {
            return await _serverService.GetCurrentBalanceLocalAsync(sessionId);
        }

        public async Task<List<CashTransactionDto>> GetHistoryAsync(int limit = 300)
        {
            var history = await _serverService.GetHistoryAsync(limit);
            return history.Select(t => new CashTransactionDto
            {
                Id = t.Id,
                Type = (Desktop.Client.Services.CashTransactionType)(int)t.Type,
                Source = (Desktop.Client.Services.CashTransactionSource)(int)t.Source,
                AmountLocal = t.AmountLocal,
                AmountUsd = t.AmountUsd,
                Description = t.Description,
                IsPhysicalCash = t.IsPhysicalCash,
                TransactionTimeLocal = t.TransactionTime
            }).ToList();
        }

        public async Task<CashDrawerSessionDto> OpenSessionAsync(decimal openingBalanceLocal, decimal currentExchangeRate, decimal openingBalanceUsd = 0m)
        {
            var session = await _serverService.OpenSessionAsync(openingBalanceLocal, currentExchangeRate, openingBalanceUsd: openingBalanceUsd);
            return (await GetActiveSessionAsync())!;
        }

        public async Task<CashDrawerSessionDto> CloseSessionAsync(decimal actualClosingBalanceLocal, decimal currentExchangeRate)
        {
            var session = await _serverService.CloseSessionAsync(actualClosingBalanceLocal, currentExchangeRate);
            return new CashDrawerSessionDto
            {
                Id = session.Id,
                Status = Desktop.Client.Services.CashDrawerStatus.Closed
            };
        }

        public async Task<CashTransactionDto> AddTransactionAsync(int sessionId, decimal amountLocal, Desktop.Client.Services.CashTransactionType type, Desktop.Client.Services.CashTransactionSource source, string description, decimal exchangeRate)
        {
            var tx = await _serverService.AddTransactionAsync(
                sessionId,
                (Sales.Module.Entities.CashTransactionType)(int)type,
                (Sales.Module.Entities.CashTransactionSource)(int)source,
                amountLocal,
                exchangeRate > 0 ? amountLocal / exchangeRate : 0,
                exchangeRate,
                description
            );

            return new CashTransactionDto
            {
                Id = tx.Id,
                AmountLocal = tx.AmountLocal,
                Type = type,
                Source = source,
                Description = tx.Description,
                IsPhysicalCash = tx.IsPhysicalCash
            };
        }

        public Task<decimal?> GetAdvanceCommissionAsync(bool isTransfer, System.Threading.CancellationToken cancellationToken = default)
        {
            throw new NotImplementedException();
        }

        public Task<CashAdvanceResultClientDto?> ProcessCashAdvanceAsync(
            int sessionId,
            decimal requestedAmountLocal,
            int paymentMethodId,
            string paymentMethodName,
            bool isTransfer,
            decimal exchangeRate)
        {
            throw new NotImplementedException();
        }
    }

    [Fact]
    public async Task CashDrawer_Closure_PreservesMovementsAndExpectedCash_InActiveSession()
    {
        using var cultureScope = new CommandCenter.Tests.TestHelpers.CultureScope("en-US");
        using var context = GetInMemoryDbContext();
        var serverService = new ServerCashService.CashDrawerService(context);
        var closureService = new ServerCashService.DailyClosureService(context, CommandCenter.Tests.TestHelpers.DailyClosureTestHelper.CreateMocks().rateProvider.Object, CommandCenter.Tests.TestHelpers.DailyClosureTestHelper.CreateMocks().cashDrawerService.Object);
        var clientService = new MockClientCashDrawerService(serverService);
        var rateService = new MockExchangeRateService();

        var session1 = await serverService.OpenSessionAsync(1000m, 50m);
        await serverService.AddTransactionAsync(session1.Id, Sales.Module.Entities.CashTransactionType.Income, Sales.Module.Entities.CashTransactionSource.CashIn, 500m, 10m, 50m, "Ingreso previo");
        await serverService.AddTransactionAsync(session1.Id, Sales.Module.Entities.CashTransactionType.Expense, Sales.Module.Entities.CashTransactionSource.CashOut, 200m, 4m, 50m, "Retiro previo");

        using var vm = new CashDrawerViewModel(clientService, rateService, userSession: CreateAdminSession());
        // El bus de mensajes es estático y compartido entre pruebas: otras clases difunden
        // ShiftClosedMessage/TimeZoneChangedMessage y dispararían RefreshAsync concurrente
        // sobre el mismo DbContext InMemory, pisando la carga bajo aserción.
        WeakReferenceMessenger.Default.UnregisterAll(vm);
        await vm.LoadSessionAsync();

        Assert.NotNull(vm.ActiveSession);
        Assert.Equal(1300m, vm.CurrentBalanceBsS);
        Assert.Equal(3, vm.OrderedTransactions.Count);

        context.PaymentMethods.Add(new PaymentMethod { Id = 1, Name = "Efectivo", IsCash = true, IsActive = true, DisplayOrder = 1 });
        await context.SaveChangesAsync();

        var command = new CreateClosureCommand(
            DateTime.UtcNow,
            "Cajero",
            "Cierre de turno",
            new List<DeclaredPaymentAmount>
            {
                new(1, 1300m)
            });
        await closureService.CreateClosureFromCommandAsync(command, System.Threading.CancellationToken.None);

        await vm.LoadSessionAsync();

        Assert.NotNull(vm.ActiveSession);
        Assert.True(vm.IsSessionActive);
        Assert.Equal(1300m, vm.CurrentBalanceBsS);
        Assert.Equal("1.300", vm.FormattedBalanceBsS);
        Assert.Equal("26,00 $", vm.FormattedBalanceUsd);

        Assert.Equal(3, vm.OrderedTransactions.Count);
        Assert.Contains(vm.OrderedTransactions, t => t.Description == "Ingreso previo");
        Assert.Contains(vm.OrderedTransactions, t => t.Description == "Retiro previo");
    }

    [Fact]
    public async Task CashDrawer_AfterRollover_KeepsPreviousSessionMovementsVisible()
    {
        using var cultureScope = new CommandCenter.Tests.TestHelpers.CultureScope("en-US");
        using var context = GetInMemoryDbContext();
        var serverService = new ServerCashService.CashDrawerService(context);
        var clientService = new MockClientCashDrawerService(serverService);
        var rateService = new MockExchangeRateService();

        var session1 = await serverService.OpenSessionAsync(1000m, 50m);
        await serverService.AddTransactionAsync(session1.Id, Sales.Module.Entities.CashTransactionType.Income, Sales.Module.Entities.CashTransactionSource.CashIn, 500m, 10m, 50m, "Ingreso sesión 1");
        await serverService.AddTransactionAsync(session1.Id, Sales.Module.Entities.CashTransactionType.Expense, Sales.Module.Entities.CashTransactionSource.CashOut, 200m, 4m, 50m, "Retiro sesión 1");

        using var vm = new CashDrawerViewModel(clientService, rateService, userSession: CreateAdminSession());
        // Mismo aislamiento del bus global que el test de cierre: evita RefreshAsync concurrente
        // disparado por mensajes de otras pruebas mientras se carga la sesión.
        WeakReferenceMessenger.Default.UnregisterAll(vm);
        await vm.LoadSessionAsync();

        Assert.Equal(3, vm.OrderedTransactions.Count);
        Assert.Contains(vm.OrderedTransactions, t => t.Description == "Ingreso sesión 1");
        Assert.Contains(vm.OrderedTransactions, t => t.Description == "Retiro sesión 1");

        await serverService.RolloverSessionAfterClosureAsync(50m);

        await vm.LoadSessionAsync();

        Assert.NotNull(vm.ActiveSession);
        Assert.True(vm.IsSessionActive);
        Assert.Equal(5, vm.OrderedTransactions.Count);
        Assert.Contains(vm.OrderedTransactions, t => t.Description == "Ingreso sesión 1");
        Assert.Contains(vm.OrderedTransactions, t => t.Description == "Retiro sesión 1");
        Assert.Contains(vm.OrderedTransactions, t => t.Description == "Cierre de caja");
        Assert.Contains(vm.OrderedTransactions, t => t.Description == "Monto de apertura de caja");

        Assert.Equal(1300m, vm.CurrentBalanceBsS);
        Assert.Equal("1.300", vm.FormattedBalanceBsS);

        Assert.Equal(0m, vm.TotalIncomeBsS);
        Assert.Equal(0m, vm.TotalExpenseBsS);
    }
}
