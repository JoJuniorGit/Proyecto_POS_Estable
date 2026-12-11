using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Desktop.Client.Views;
using Microsoft.Extensions.DependencyInjection;
using PaymentMethodDto = Desktop.Client.Services.PaymentMethodDto;
using SaleDto = Core.DTOs.SaleDto;
using SaleItemDto = Core.DTOs.SaleItemDto;

namespace WpfModalGallery;

/// <summary>
/// Catálogo de capturas de modales/submodales WPF. Cada entrada construye el control real con
/// datos de ejemplo y lo renderiza fuera de pantalla con RenderTargetBitmap (120 DPI).
/// Para agregar un modal nuevo: sumar un WindowCapture/ControlCapture en Run() y, si necesita
/// datos, un builder en la zona de samples.
/// </summary>
internal sealed class Gallery
{
    private const int Dpi = 120;

    private readonly IServiceProvider _services;
    private readonly string _output;
    private readonly string _filter;
    private readonly int _maxCaptures;
    private readonly bool _viewsOnly;
    private readonly List<(string File, string Title)> _index = new();
    private readonly List<string> _failures = new();
    private int _sequence;
    private Window _keeperWindow;
    private DispatcherTimer _watchdog;

    public Gallery(IServiceProvider services, string output, string filter = null, int maxCaptures = int.MaxValue, bool viewsOnly = false)
    {
        _services = services;
        _output = output;
        _filter = filter;
        _maxCaptures = maxCaptures;
        _viewsOnly = viewsOnly;
    }

    public void Run()
    {
        var session = _services.GetRequiredService<UserSession>();
        session.CurrentUser = new UserDto
        {
            Id = 1,
            Cedula = "admin",
            Name = "Administrador E2E",
            Role = UserRole.Admin,
            IsActive = true
        };

        StartWatchdog();
        if (Application.Current is not null)
        {
            _keeperWindow = new Window
            {
                Width = 1,
                Height = 1,
                Left = -20000,
                Top = -20000,
                WindowStyle = WindowStyle.None,
                ShowInTaskbar = false,
                ShowActivated = false,
                Background = Brushes.Transparent
            };
            _keeperWindow.Show();
            Application.Current.MainWindow = _keeperWindow;
            Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        }

        if (_viewsOnly)
        {
            RunViews();
            WriteIndex();
            StopWatchdog();
            return;
        }

        WindowCapture("ajuste-stock", "Ajuste de stock", () => new AdjustStockDialog(SampleProduct(1, "Harina PAN 1kg", 75m)));

        WindowCapture("autorizacion-notificacion", "Notificación de autorización", () =>
        {
            var vm = new AuthorizationNotificationViewModel(_services.GetRequiredService<IAuthorizationHubService>());
            vm.PendingRequests.Add(new AuthorizationNotificationItem
            {
                RequestId = 41,
                ActionType = "ManualPriceOverride",
                SaleId = 1,
                RequestedByName = "Cajero E2E",
                Terminal = "Caja-01",
                CreatedAt = DateTimeOffset.Now,
                ExpiresAt = DateTimeOffset.Now.AddMinutes(2),
                Message = "El cajero solicita autorización para aplicar un precio manual de $ 3,50 en Harina PAN 1kg.",
                Context = JsonSerializer.SerializeToElement(new Dictionary<string, object>
                {
                    ["productName"] = "Harina PAN 1kg",
                    ["quantity"] = 2,
                    ["customUnitPriceUsd"] = 3.50m,
                    ["customUnitPriceLocal"] = 175.00m,
                    ["basePriceUsd"] = 1.50m,
                    ["basePriceLocal"] = 75.00m
                })
            });
            vm.PendingRequests.Add(new AuthorizationNotificationItem
            {
                RequestId = 42,
                ActionType = "CreditOverLimit",
                SaleId = 1,
                RequestedByName = "Cajero E2E",
                Terminal = "Caja-02",
                CreatedAt = DateTimeOffset.Now,
                ExpiresAt = DateTimeOffset.Now.AddMinutes(1),
                Message = "El cajero solicita sobregiro de crédito por $ 45,00 para María Rodríguez."
            });
            return new AuthorizationNotificationDialog(vm);
        });

        WindowCapture("autorizacion-espera", "Espera de autorización remota", () =>
        {
            var vm = new AuthorizationWaitViewModel(
                _services.GetRequiredService<IAuthorizationHubService>(),
                new AuthorizationRequestContext
                {
                    SaleId = 1,
                    ProductId = 1,
                    ProductName = "Harina PAN 1kg",
                    Quantity = 2m,
                    CustomUnitPriceUsd = 3.50m,
                    CustomUnitPriceLocal = 175m,
                    BasePriceUsd = 1.50m,
                    BasePriceLocal = 75m,
                    Terminal = "Caja-01"
                },
                _ => Task.CompletedTask)
            {
                Phase = AuthorizationWaitPhase.Waiting,
                RemainingSeconds = 78
            };
            return new AuthorizationWaitDialog(vm);
        });

        WindowCapture("precios-masivos", "Edición masiva de precios", () =>
        {
            var vm = new BulkPriceEditDialogViewModel(
                _services.GetRequiredService<IProductService>(),
                _services.GetRequiredService<IDialogService>(),
                new BulkPriceSelection(new[] { 1, 2, 3 }, null, false, 3));
            return new BulkPriceEditDialog(vm);
        });

        WindowCapture("avance-caja", "Avance de caja", () => new CashAdvanceDialog());

        WindowCapture("registro-avance-caja", "Registro de avance de caja", () =>
        {
            var vm = new CashAdvanceRegisterViewModel(
                SampleMethods().Where(method => !method.IsCash).ToList(),
                7500m,
                50m,
                _services.GetRequiredService<ICashDrawerService>());
            Wait(vm.RefreshCommissionAsync(), 1500);
            return new CashAdvanceRegisterDialog(vm);
        });

        WindowCapture("cierre-caja", "Arqueo de cierre de caja", () => new CashDrawerCloseDialog(50m, 7500m, 100m));

        WindowCapture("devolucion-avance", "Devolución de saldo a favor", () =>
        {
            var detail = new CustomerCreditDetailDto
            {
                CustomerId = 1,
                CustomerName = "María Rodríguez",
                CedulaOrRif = "V-12.345.678",
                Phone = "0414-1234567",
                IsDual = true,
                BalanceLocal = 1250m,
                BalanceUsd = 25m,
                AdvanceExpirationDays = 30,
                Lots = new List<CustomerCreditLotDto>
                {
                    new()
                    {
                        Id = 1,
                        ReceiptNumber = "AVC-000123",
                        Currency = "VES",
                        CurrencyDisplay = "Bs.S",
                        OriginalAmount = 1250m,
                        RemainingAmount = 1250m,
                        StatusLabel = "Activo",
                        CreatedAtUtc = DateTime.UtcNow.AddDays(-5),
                        ExpiresAtUtc = DateTime.UtcNow.AddDays(25)
                    }
                }
            };
            var vm = new CashRefundAdvanceViewModel(
                _services.GetRequiredService<ICustomerCreditClientService>(),
                _services.GetRequiredService<IPaymentService>(),
                _services.GetRequiredService<IDialogService>(),
                _services.GetRequiredService<UserSession>(),
                detail);
            Wait(vm.InitializeAsync(), 1500);
            return new CashRefundAdvanceDialog(vm);
        });

        WindowCapture("gestion-categorias", "Gestión de categorías", () =>
        {
            var vm = new CategoryManagementDialogViewModel(new StubCategoryService(SampleCategories()), _services.GetRequiredService<IDialogService>());
            Wait(vm.LoadTask, 1500);
            return new CategoryManagementDialog(vm);
        });

        WindowCapture("confianza-certificado", "Confianza de certificado TLS", () =>
            new CertificateTrustDialog(new CertificatePromptInfo(
                "192.168.1.20",
                443,
                "AB:CD:EF:01:23:45:67:89:AB:CD:EF:01:23:45:67:89:AB:CD:EF:01:23:45:67:89:AB:CD:EF:01:23:45:67:89",
                "CN=CommandCenter POS",
                DateTime.UtcNow.AddYears(1))));

        WindowCapture("crear-categoria", "Nueva categoría", () =>
        {
            var vm = new CreateCategoryDialogViewModel(new StubCategoryService(SampleCategories()), SampleCategories());
            return new CreateCategoryDialog(vm);
        });

        WindowCapture("producto-factura", "Crear producto desde factura", () =>
        {
            var line = new SupplierInvoiceLineViewModel(
                new SupplierInvoiceLineDto(
                    1, "PROV-001", "7591001", "Harina PAN 1kg", 24m, 40m, 0.80m, "New",
                    null, null, null, null, null, null, null, null, null, false, "None", null, null, null, 1m),
                CurrencyCodes.Usd,
                50m);
            var vm = new CreateInvoiceProductDialogViewModel(line, isBsSCurrency: false);
            return new CreateInvoiceProductDialog(vm);
        });

        WindowCapture("ticket-anticipo", "Ticket de anticipo", () =>
        {
            var ticket = new CustomerAdvanceTicketDto
            {
                LotId = 1,
                ReceiptNumber = "AVC-000123",
                BusinessName = "CommandCenter POS",
                BusinessRif = "J-12345678-9",
                BusinessAddress = "Av. Principal, Local 4, Caracas",
                BusinessPhone = "0212-1234567",
                CreatedAtUtc = DateTime.UtcNow,
                CreatedAtLocalFormatted = DateTime.Now.ToString("dd/MM/yyyy HH:mm"),
                CashierName = "Administrador E2E",
                CustomerName = "María Rodríguez",
                CustomerCedulaOrRif = "V-12.345.678",
                PaymentMethodName = "Pago Móvil",
                PaymentReference = "123456789",
                Currency = "VES",
                CurrencySymbol = "Bs.S",
                AmountReceived = 1250m,
                BalanceBefore = 0m,
                BalanceAfter = 1250m,
                ExpiresAtUtc = DateTime.UtcNow.AddDays(30),
                ExpirationLabel = "Vence en 30 días",
                StatusLabel = "Activo"
            };
            ticket.ThermalLines.AddRange(new[]
            {
                ticket.BusinessName.ToUpperInvariant(),
                $"RIF: {ticket.BusinessRif}",
                ticket.BusinessAddress,
                $"Tel: {ticket.BusinessPhone}",
                "----------------------------------------",
                "COMPROBANTE DE ANTICIPO DE CLIENTE",
                $"Nro: {ticket.ReceiptNumber}   Estado: {ticket.StatusLabel}",
                $"Fecha: {ticket.CreatedAtLocalFormatted}",
                $"Cajero: {ticket.CashierName}",
                "----------------------------------------",
                $"Cliente: {ticket.CustomerName}",
                $"Cédula/RIF: {ticket.CustomerCedulaOrRif}",
                $"Método: {ticket.PaymentMethodName}",
                $"Ref: {ticket.PaymentReference}",
                "----------------------------------------",
                $"Saldo anterior ({ticket.CurrencySymbol}): {MoneyFormat.Number(ticket.BalanceBefore, MoneyDisplayFormat.Venezuelan)}",
                $"Anticipo recibido ({ticket.CurrencySymbol}): {MoneyFormat.Number(ticket.AmountReceived, MoneyDisplayFormat.Venezuelan)}",
                $"Nuevo saldo disp. ({ticket.CurrencySymbol}): {MoneyFormat.Number(ticket.BalanceAfter, MoneyDisplayFormat.Venezuelan)}",
                $"Vencimiento: {ticket.ExpirationLabel}",
                "----------------------------------------",
                "Este documento acredita saldo a favor",
                "para consumos futuros; no constituye",
                "factura fiscal."
            });
            var vm = new CustomerAdvanceTicketViewModel(
                ticket,
                _services.GetRequiredService<ICustomerCreditClientService>(),
                _services.GetRequiredService<IDialogService>(),
                (_, _) => Task.CompletedTask);
            return new CustomerAdvanceTicketDialog(vm);
        });

        WindowCapture("selector-cliente", "Selector de cliente", () =>
        {
            var vm = new CustomerPickerViewModel(_services.GetRequiredService<ISalesService>(), 1);
            Wait(vm.InitializeAsync(), 1500);
            return new CustomerPickerDialog(vm);
        });

        WindowCapture("editar-categoria", "Editar categoría", () =>
        {
            var categories = SampleCategories();
            var vm = new EditCategoryDialogViewModel(
                new StubCategoryService(categories),
                _services.GetRequiredService<IDialogService>(),
                categories[1],
                categories);
            return new EditCategoryDialog(vm);
        });

        WindowCapture("editar-venta", "Editar venta", () =>
        {
            var dialog = new EditSaleDialog();
            dialog.LoadSale(SampleSale(), 50m, _services.GetRequiredService<IProductService>());
            return dialog;
        });

        WindowCapture("retener-venta", "Retener venta", () =>
        {
            var customer = SampleCustomer();
            var vm = new HoldSaleDialogViewModel(customer, 215m, 4.30m, _ => Task.FromResult(customer));
            return new HoldSaleDialog(vm);
        });

        WindowCapture("transaccion-interrumpida", "Transacción interrumpida", () =>
        {
            var vm = new InterruptedTransactionViewModel(
                "Cobro de venta",
                "La aplicación se cerró durante el cobro. Revise la venta antes de reintentar.");
            return new InterruptedTransactionDialog(vm);
        });

        WindowCapture("precio-manual", "Precio manual", () =>
        {
            var vm = new ManualPriceDialogViewModel(50m, SampleQuickProduct());
            return new ManualPriceDialog { DataContext = vm };
        });

        WindowCapture("config-ocr", "Configuración de escáner OCR", () =>
        {
            var vm = new OcrScannerConfigDialogViewModel(
                7,
                "Distribuidora La Económica",
                null,
                null,
                _services.GetRequiredService<ISupplierInvoiceService>(),
                _services.GetRequiredService<IFilePickerDialog>());
            return new OcrScannerConfigDialog(vm);
        });

        WindowCapture("vinculacion-qr", "Vinculación de dispositivo móvil", () =>
        {
            var vm = new PairingQrViewModel(new System.Net.Http.HttpClient());
            vm.AvailableInterfaces.Add(new NetworkInterfaceItem
            {
                Name = "Wi-Fi 2",
                Description = "Intel Wi-Fi 6 AX201",
                IpAddress = "192.168.1.36",
                InterfaceType = "Wi-Fi",
                IsPrimary = true
            });
            Wait(vm.InitializeAsync(), 1500);
            var dialog = new PairingQrDialog(vm);
            // La selección va después de inicializar y de crear el diálogo: así la IP capturada es la
            // del adaptador elegido y el QR se re-renderiza con la URL final.
            vm.SelectedInterface = vm.AvailableInterfaces[0];
            return dialog;
        });

        WindowCapture("entrega-parcial", "Entrega parcial de retiro", () =>
        {
            var vm = new PartialDeliveryDialogViewModel(SamplePickup());
            vm.Notes = "Retira la clienta con cédula V-12.345.678.";
            return new PartialDeliveryDialog { DataContext = vm };
        });

        WindowCapture("anular-caja-chica", "Anular gasto de caja chica", () =>
        {
            var vm = new PettyCashCancelDialogViewModel(
                _services.GetRequiredService<ICashDrawerService>(),
                _services.GetRequiredService<IDialogService>(),
                SamplePettyCashExpense());
            return new PettyCashCancelDialog(vm);
        });

        WindowCapture("gasto-caja-chica", "Registrar gasto de caja chica", () =>
        {
            var vm = new PettyCashExpenseDialogViewModel(
                _services.GetRequiredService<ICashDrawerService>(),
                _services.GetRequiredService<IDialogService>(),
                sessionId: 1,
                exchangeRate: 50m);
            return new PettyCashExpenseDialog(vm);
        });

        WindowCapture("producto", "Editor de producto", () =>
        {
            var vm = new ProductDialogViewModel(
                _services.GetRequiredService<IProductService>(),
                _services.GetRequiredService<IExchangeRateService>(),
                SampleProduct(1, "Harina PAN 1kg", 75m),
                _services.GetRequiredService<UserSession>(),
                _services.GetRequiredService<IDialogService>(),
                _services.GetRequiredService<IDispatcherInvoker>(),
                _services.GetRequiredService<ISettingsService>())
            {
                CategoryClient = new StubCategoryService(SampleCategories())
            };
            return new ProductDialog(vm);
        });

        WindowCapture("selector-producto", "Selector de productos", () =>
        {
            var vm = new ProductPickerDialogViewModel(_services.GetRequiredService<IProductService>());
            Wait(vm.InitializeAsync(), 1500);
            return new ProductPickerDialog(vm);
        });

        WindowCapture("registrar-anticipo", "Registrar anticipo de cliente", () =>
        {
            var vm = new RegisterCustomerAdvanceViewModel(
                _services.GetRequiredService<ISalesService>(),
                _services.GetRequiredService<IPaymentService>(),
                _services.GetRequiredService<ICustomerCreditClientService>(),
                _services.GetRequiredService<IDialogService>(),
                SampleCustomer());
            Wait(vm.InitializeAsync(), 1500);
            return new RegisterCustomerAdvanceDialog(vm);
        });

        WindowCapture("registrar-devolucion", "Registrar devolución", () =>
        {
            var vm = new RegisterReturnViewModel(
                1,
                _services.GetRequiredService<ISalesReturnClientService>(),
                _services.GetRequiredService<IDialogService>(),
                _services.GetRequiredService<UserSession>());
            Wait(vm.InitializeAsync(), 2000);

            // El mock E2E no cubre /returnable y devuelve un DTO vacío; el sample garantiza
            // cliente, filas y columnas reales en la captura.
            if (string.IsNullOrWhiteSpace(vm.ReturnableSale?.CustomerName))
            {
                var sample = SampleReturnableSale();
                vm.ReturnableSale = sample;
                foreach (var item in sample.Items)
                {
                    vm.Lines.Add(new ReturnLineEntryViewModel(item, () => { }));
                }

                if (vm.Lines.Count > 0)
                {
                    vm.Lines[0].GoodConditionQtyText = "1";
                }

                vm.Notes = "Devolución parcial de mercancía.";
            }

            return new RegisterReturnDialog(vm);
        });

        WindowCapture("registrar-proveedor", "Registrar proveedor", () =>
        {
            var vm = new RegisterSupplierDialogViewModel("J-12345678-9", "Distribuidora La Económica");
            return new RegisterSupplierDialog(vm);
        });

        WindowCapture("ticket-devolucion", "Ticket de devolución", () =>
        {
            var vm = new ReturnReceiptViewModel(
                SampleReturnTicket(),
                _services.GetRequiredService<ISalesReturnClientService>(),
                _services.GetRequiredService<IDialogService>(),
                (_, _) => Task.CompletedTask);
            return new ReturnReceiptDialog(vm);
        });

        WindowCapture("conexion-servidor", "Conexión al servidor", () =>
        {
            var vm = new ServerConnectionViewModel(
                _services.GetRequiredService<IConnectionManager>(),
                _services.GetRequiredService<ISubnetScannerService>());
            return new ServerConnectionDialog(vm);
        });

        WindowCapture("exito", "Diálogo de éxito", () =>
            new SuccessDialogWindow("Venta #42 completada correctamente.", "Imprimir comprobante"));

        WindowCapture("gestion-variantes", "Gestión de variantes", () =>
        {
            var vm = new VariantManagementViewModel(
                _services.GetRequiredService<IProductService>(),
                _services.GetRequiredService<IExchangeRateService>(),
                _services.GetRequiredService<IDialogService>(),
                SampleProduct(10, "Jabón Asepxia", 25m));
            Wait(vm.LoadVariantsCommand.ExecutionTask, 1500);
            return new VariantManagementDialog(vm);
        });

        WindowCapture("seleccion-variante", "Selección de variante", () =>
        {
            var parent = SampleQuickProduct();
            parent.Name = "Jabón Asepxia";
            var vm = new VariantSelectionViewModel(
                _services.GetRequiredService<IProductService>(),
                _services.GetRequiredService<IExchangeRateService>(),
                parent);
            Wait(vm.LoadVariantsAsync(), 1500);
            vm.Variants.Clear();
            vm.Variants.Add(SampleVariant(101, "Jabón Asepxia 2x110g", 25m, 1.5m));
            vm.Variants.Add(SampleVariant(102, "Jabón Asepxia 3x110g", 35m, 2.6m));
            vm.CurrentSelectedVariant = vm.Variants[0];
            vm.IsLoading = false;
            return new VariantSelectionDialog(vm);
        });

        WindowCapture("bloqueo-version", "Bloqueo por versión", () =>
        {
            var vm = new VersionLockoutViewModel("0.1.0", "0.2.0", "https://actualizaciones.ejemplo.local/");
            return new VersionLockoutDialog(vm);
        });

        WindowCapture("cambio-contrasena", "Cambio de contraseña", () => new ChangePasswordDialog());

        WindowCapture("confirmacion", "Diálogo de confirmación", () =>
            new CustomDialogWindow("Confirmar anulación", "¿Está seguro de anular esta venta?", CustomDialogType.Confirm));

        WindowCapture("informacion", "Diálogo informativo", () =>
            new CustomDialogWindow("Información", "La sesión de caja se abrió correctamente.", CustomDialogType.Info));

        WindowCapture("advertencia", "Diálogo de advertencia", () =>
            new CustomDialogWindow("Advertencia", "El stock de este producto está por debajo del mínimo.", CustomDialogType.Warning));

        WindowCapture("error", "Diálogo de error", () =>
            new CustomDialogWindow("Error", "No se pudo conectar con el servidor. Verifique la red.", CustomDialogType.Error));

        ControlCapture("monto-efectivo", "Monto de efectivo", () =>
            new CashAmountDialog("Monto de apertura de caja", 1500));

        ControlCapture("transaccion-caja", "Transacción de caja", () =>
            new CashTransactionDialog("Ingreso de caja"));

        ControlCapture("entrada-texto", "Entrada de texto", () =>
            new TextInputDialog("Nombre de la categoría", "Ej. Alimentos"));

        ControlCapture("checkout", "Finalizar cobro", () =>
        {
            var methods = new System.Collections.ObjectModel.ObservableCollection<PaymentMethodDto>(SampleMethods());
            var vm = new CheckoutViewModel(
                SampleSale(),
                methods,
                _services.GetRequiredService<ISalesService>(),
                50m,
                _services.GetRequiredService<UserSession>(),
                dialogService: _services.GetRequiredService<IDialogService>(),
                customerCreditService: _services.GetRequiredService<ICustomerCreditClientService>(),
                salesReturnService: _services.GetRequiredService<ISalesReturnClientService>());
            // El monto sugerido lo deriva el VM del saldo real (formato monetario activo:
            // "215,00"); fijarlo aquí ocultaba tanto el saldo como el separador decimal.
            vm.SelectedMethod = methods[0];
            return new CheckoutDialog { DataContext = vm };
        });

        ControlCapture("abono-credito", "Abono de cuenta por cobrar", () =>
        {
            var receivable = SampleReceivable();
            var vm = new CreditPaymentDialogViewModel(
                _services.GetRequiredService<ISalesService>(),
                _services.GetRequiredService<IDialogService>(),
                customerId: receivable.CustomerId,
                customerName: receivable.CustomerName,
                openReceivables: new[] { receivable },
                methods: SampleMethods(),
                todayRate: 50m,
                customerCedulaOrRif: receivable.CustomerCedulaOrRif,
                customerCreditService: _services.GetRequiredService<ICustomerCreditClientService>());
            return new CreditPaymentDialog { DataContext = vm };
        });

        ControlCapture("devolucion-credito", "Devolución de crédito", () =>
        {
            // La captura muestra el split real: una línea entera y otra fraccionaria.
            var sale = SampleSale();
            var fractionalLine = sale.Items[1];
            fractionalLine.ProductName = "Arroz Primor (granel)";
            fractionalLine.Quantity = 1.5m;
            fractionalLine.IsFractional = true;
            fractionalLine.UnitOfMeasure = UnitOfMeasureType.Kg;
            fractionalLine.Subtotal = 1.95m;
            fractionalLine.SubtotalBsS = 97.5m;

            var vm = new CreditReturnDialogViewModel(
                _services.GetRequiredService<ISalesService>(),
                _services.GetRequiredService<IDialogService>(),
                SampleReceivable(),
                sale);
            return new CreditReturnDialog { DataContext = vm };
        });

        ControlCapture("estado-cuenta", "Estado de cuenta del cliente", () =>
        {
            var statement = new CreditStatementClientDto
            {
                Profile = new CreditProfileClientDto
                {
                    CustomerId = 1,
                    CustomerName = "María Rodríguez",
                    IsActive = true,
                    IsCreditEnabled = true,
                    Status = CreditStatus.Active,
                    CreditLimitUSD = 300m,
                    CurrentDebtUSD = 60m,
                    AvailableCreditUSD = 240m,
                    UtilizationPercent = 20m,
                    PaymentTermDays = 30,
                    CreditGraceDays = 5
                },
                TodayRate = 50m,
                CurrentDebtTodayBsS = 3000m,
                Receivables = new List<CreditStatementReceivableClientDto>
                {
                    new()
                    {
                        ReceivableId = 10,
                        SaleId = 1,
                        InvoiceNumber = 42,
                        OriginalUSD = 100m,
                        BalanceUSD = 60m,
                        OriginalBsS = 5000m,
                        HistoricalRate = 50m,
                        BalanceTodayBsS = 3000m,
                        IssuedAtUtc = DateTime.UtcNow.AddDays(-12),
                        DueDateUtc = DateTime.UtcNow.AddDays(18),
                        Status = "Parcial",
                        IsOverdue = false
                    }
                },
                Payments = new List<CreditStatementPaymentClientDto>
                {
                    new()
                    {
                        PaymentId = 1,
                        AmountUSD = 40m,
                        AmountBsS = 2000m,
                        PaymentRate = 50m,
                        FxDifferenceBsS = 0m,
                        ReceivedAtUtc = DateTime.UtcNow.AddDays(-3),
                        PaymentMethodName = "Pago Móvil",
                        ReferenceNumber = "123456789"
                    }
                }
            };
            var vm = new CreditStatementDialogViewModel(statement, _services.GetRequiredService<IDialogService>());
            return new CreditStatementDialog { DataContext = vm };
        });

        ControlCapture("editor-cliente", "Editor de cliente", () =>
        {
            var vm = new CustomerManagementViewModel(
                _services.GetRequiredService<ISalesService>(),
                _services.GetRequiredService<UserSession>(),
                _services.GetRequiredService<IDialogService>())
            {
                SelectedCustomer = SampleCustomer()
            };
            return new CustomerEditorModal { DataContext = vm };
        });

        ControlCapture("editor-usuario", "Editor de usuario", () =>
        {
            var customerVm = new CustomerManagementViewModel(
                _services.GetRequiredService<ISalesService>(),
                _services.GetRequiredService<UserSession>(),
                _services.GetRequiredService<IDialogService>());
            var vm = new UsersManagementViewModel(
                _services.GetRequiredService<IUserService>(),
                _services.GetRequiredService<UserSession>(),
                customerVm,
                _services.GetRequiredService<IDialogService>())
            {
                SelectedUser = new UserDto
                {
                    Id = 2,
                    Cedula = "V-12345678",
                    Name = "Cajero E2E",
                    Role = UserRole.Cashier,
                    IsActive = true
                }
            };
            return new UserEditorModal { DataContext = vm };
        });

        WriteIndex();
        StopWatchdog();
    }

    /// <summary>
    /// Captura las vistas de sección completas con sus ViewModels reales (modo --views).
    /// Se miden con ancho fijo de escritorio y alto infinito: el PNG incluye todo el contenido
    /// sin depender de la ventana, el drawer ni la resolución de pantalla.
    /// </summary>
    private void RunViews()
    {
        const double viewWidth = 1366;

        var login = _services.GetRequiredService<LoginViewModel>();
        ViewCapture("vista-inicio-sesion", "Inicio de sesión", () => new LoginView { DataContext = login }, viewWidth);

        var pos = _services.GetRequiredService<PosViewModel>();
        Wait(pos.InitializeForSessionAsync(), 4000);
        ViewCapture("vista-punto-de-venta", "Punto de Venta", () => new PosView { DataContext = pos }, viewWidth);

        var cash = _services.GetRequiredService<CashDrawerViewModel>();
        Wait(cash.LoadSessionAsync(), 4000);
        ViewCapture("vista-caja", "Caja / Registro de Caja — Movimientos", () => new CashDrawerView { DataContext = cash }, viewWidth);
        cash.TogglePettyCashPanelCommand.Execute(null);
        Wait(cash.TogglePettyCashPanelCommand.ExecutionTask, 4000);
        if (cash.IsPettyCashPanelOpen)
        {
            ViewCapture("vista-caja-chica", "Caja / Registro de Caja — Caja Chica", () => new CashDrawerView { DataContext = cash }, viewWidth);
        }

        var history = _services.GetRequiredService<SalesHistoryViewModel>();
        Wait(history.EnsureLoadedAsync(), 4000);
        ViewCapture("vista-historial-ventas", "Historial de Ventas", () => new SalesHistoryView { DataContext = history }, viewWidth);

        var pending = _services.GetRequiredService<PendingOrdersViewModel>();
        Wait(pending.EnsureLoadedAsync(), 4000);
        ViewCapture("vista-pedidos-guardados", "Pedidos Guardados", () => new PendingOrdersView { DataContext = pending }, viewWidth);

        var pickups = _services.GetRequiredService<PendingPickupsViewModel>();
        Wait(pickups.EnsureLoadedAsync(), 4000);
        ViewCapture("vista-retiros-pendientes", "Retiros Pendientes", () => new PendingPickupsView { DataContext = pickups }, viewWidth);

        var credit = _services.GetRequiredService<CreditReceivablesViewModel>();
        Wait(credit.EnsureLoadedAsync(), 4000);
        ViewCapture("vista-cuentas-por-cobrar-pendientes", "Cuentas por Cobrar — Deudas Pendientes", () => new CreditReceivablesView { DataContext = credit }, viewWidth);
        credit.SelectPaidCommand.Execute(null);
        Wait(credit.SelectPaidCommand.ExecutionTask, 4000);
        ViewCapture("vista-cuentas-por-cobrar-pagadas", "Cuentas por Cobrar — Deudas Pagadas", () => new CreditReceivablesView { DataContext = credit }, viewWidth);
        credit.SelectAdvancesCommand.Execute(null);
        Wait(credit.SelectAdvancesCommand.ExecutionTask, 4000);
        ViewCapture("vista-cuentas-por-cobrar-anticipos", "Cuentas por Cobrar — Anticipos / Saldo", () => new CreditReceivablesView { DataContext = credit }, viewWidth);

        var closing = _services.GetRequiredService<DailyClosureViewModel>();
        Wait(closing.LoadExpectedTotalsAsync(), 4000);
        ViewCapture("vista-cierre-diario", "Cierre Diario y Arqueo de Caja", () => new DailyClosureView { DataContext = closing }, viewWidth);

        var inventory = _services.GetRequiredService<InventoryViewModel>();
        Wait(inventory.EnsureLoadedAsync(), 4000);
        ViewCapture("vista-catalogo", "Catálogo / Inventario", () => new InventoryView { DataContext = inventory }, viewWidth);

        var stockCount = _services.GetRequiredService<StockCountViewModel>();
        Wait(stockCount.EnsureLoadedAsync(), 4000);
        ViewCapture("vista-conteo-fisico", "Conteo Físico", () => new StockCountView { DataContext = stockCount }, viewWidth);

        var kardex = _services.GetRequiredService<StockKardexViewModel>();
        Wait(kardex.EnsureLoadedAsync(), 4000);
        ViewCapture("vista-kardex", "Kardex / Auditoría de Inventario", () => new StockKardexView { DataContext = kardex }, viewWidth);

        var import = _services.GetRequiredService<ImportProductsViewModel>();
        ViewCapture("vista-importacion-productos", "Importación y Exportación de Productos", () => new ImportProductsView { DataContext = import }, viewWidth);

        var supplier = _services.GetRequiredService<SupplierInvoiceViewModel>();
        ViewCapture("vista-facturas-proveedores", "Facturas de Proveedores", () => new SupplierInvoiceView { DataContext = supplier }, viewWidth);

        var users = _services.GetRequiredService<UsersManagementViewModel>();
        Wait(users.EnsureLoadedAsync(), 4000);
        ViewCapture("vista-gestion-usuarios", "Gestión de Usuarios", () => new UsersManagementView { DataContext = users }, viewWidth);

        var profitability = _services.GetRequiredService<ProfitabilityViewModel>();
        Wait(profitability.EnsureLoadedAsync(), 4000);
        ViewCapture("vista-rentabilidad", "Rentabilidad", () => new ProfitabilityView { DataContext = profitability }, viewWidth);

        var settings = _services.GetRequiredService<SettingsViewModel>();
        Wait(settings.EnsureLoadedAsync(), 4000);
        var settingsSections = new[]
        {
            ("moneda", "Moneda, Tasas y Formato"),
            ("pagos", "Métodos de Pago y Caja"),
            ("inventario", "Inventario y Reglas de Venta"),
            ("red", "Conectividad y Red Local"),
            ("sistema", "Sistema y Mantenimiento")
        };
        for (var index = 0; index < settingsSections.Length; index++)
        {
            settings.SelectedSettingsSectionIndex = index;
            var section = settingsSections[index];
            ViewCapture(
                $"vista-configuracion-{section.Item1}",
                $"Configuración — {section.Item2}",
                () => new SettingsView { DataContext = settings },
                viewWidth);
        }

        // En WPF la salud de inventario es una subsección embebida de Catálogo, no un servicio DI:
        // se abre con el comando real para construir su ViewModel con las dependencias correctas.
        inventory.OpenInventoryHealthCommand.Execute(null);
        Wait(inventory.OpenInventoryHealthCommand.ExecutionTask, 4000);
        var health = inventory.InventoryHealth;
        if (health == null)
        {
            _failures.Add("vista-salud-inventario: InventoryHealth no quedó disponible.");
            Console.WriteLine("FAIL vista-salud-inventario: InventoryHealth no quedó disponible.");
        }
        else
        {
            ViewCapture("vista-salud-inventario-productos", "Salud de Inventario — Productos", () => new InventoryHealthView { DataContext = health }, viewWidth);
            ViewCapture(
                "vista-salud-inventario-categorias",
                "Salud de Inventario — Categorías",
                () => new InventoryHealthView { DataContext = health },
                viewWidth,
                root => SetTabIndexByAutomationId(root, "InventoryHealth_Tabs", 1));
        }

        var exchange = _services.GetRequiredService<ExchangeRateViewModel>();
        exchange.LoadAllCommand.ExecuteAsync(null);
        Wait(exchange.LoadAllCommand.ExecutionTask, 4000);
        ViewCapture("vista-tasa-cambio", "Tasa de Cambio", () => new ExchangeRateView { DataContext = exchange }, viewWidth);
    }

    private void ViewCapture(
        string slug,
        string title,
        Func<FrameworkElement> factory,
        double width,
        Action<FrameworkElement> beforeRender = null)
    {
        if (!ShouldRun(slug))
        {
            return;
        }

        var path = NextPath(slug);
        try
        {
            var element = factory();
            element.Width = width;
            element.MaxWidth = double.PositiveInfinity;
            RelaxWidthConstraints(element);

            element.Measure(new Size(width, double.PositiveInfinity));
            element.Arrange(new Rect(0, 0, width, Math.Max(1, element.DesiredSize.Height)));
            element.UpdateLayout();

            beforeRender?.Invoke(element);
            Pump(100);
            FlushDeferredLayout(element, width);

            SaveVisual(element, path);
            _index.Add((Path.GetFileName(path), title));
            Console.WriteLine($"OK   {slug}");
        }
        catch (Exception ex)
        {
            _failures.Add($"{slug}: {ex.GetType().Name}: {ex.Message}");
            Console.WriteLine($"FAIL {slug}: {ex}");
        }
    }

    private static void SetTabIndexByAutomationId(DependencyObject root, string automationId, int index)
    {
        var tabControl = FindVisualChildren<TabControl>(root)
            .FirstOrDefault(candidate => AutomationProperties.GetAutomationId(candidate) == automationId);
        if (tabControl != null)
        {
            tabControl.SelectedIndex = index;
        }
    }

    private void StartWatchdog()
    {
        _watchdog = new DispatcherTimer(DispatcherPriority.Send)
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _watchdog.Tick += (_, _) =>
        {
            var application = Application.Current;
            if (application is null)
            {
                return;
            }

            Window[] windows;
            try
            {
                windows = application.Windows.OfType<Window>().ToArray();
            }
            catch (InvalidOperationException)
            {
                return;
            }

            foreach (var window in windows)
            {
                if (window is null || !window.IsVisible || window is Desktop.Client.MainWindow || ReferenceEquals(window, _keeperWindow))
                {
                    continue;
                }

                try
                {
                    if (window is AuthorizationNotificationDialog notification)
                    {
                        notification.ViewModel.PendingRequests.Clear();
                    }

                    Desktop.Client.App.IsShutdownRequested = true;
                    window.Close();
                }
                catch
                {
                    // La ventana inesperada ya no existe.
                }
                finally
                {
                    Desktop.Client.App.IsShutdownRequested = false;
                }
            }
        };
        _watchdog.Start();
    }

    private void StopWatchdog()
    {
        _watchdog?.Stop();
    }

    private bool ShouldRun(string slug) =>
        _index.Count < _maxCaptures
        && (string.IsNullOrWhiteSpace(_filter)
            || slug.Contains(_filter, StringComparison.OrdinalIgnoreCase));

    private void WindowCapture(string slug, string title, Func<Window> factory)
    {
        if (!ShouldRun(slug))
        {
            return;
        }

        var path = NextPath(slug);
        try
        {
            var window = factory();
            var root = window.Content as FrameworkElement
                ?? throw new InvalidOperationException("La ventana no expuso contenido visual.");
            window.Content = null;
            root.DataContext ??= window.DataContext;
            CopyWindowProperties(window, root);
            root.MaxWidth = double.PositiveInfinity;
            if (!double.IsNaN(root.Width) && root.Width > 200)
            {
                root.Width = double.NaN;
            }

            RelaxWidthConstraints(root);

            var width = ResolveWindowWidth(window, root);
            var autoHeight = window.SizeToContent is SizeToContent.Height or SizeToContent.WidthAndHeight
                || double.IsNaN(window.Height);
            var height = double.IsNaN(window.Height) ? double.PositiveInfinity : window.Height;

            root.Measure(new Size(width, autoHeight ? double.PositiveInfinity : height));
            // The first pass applies the bindings/templates from DataContext; read DesiredSize after
            // it so collapsed panels no longer inflate the final height (dead white space at the bottom).
            root.UpdateLayout();
            var desired = root.DesiredSize;
            if (desired.Width > width)
            {
                width = desired.Width;
                root.Measure(new Size(width, autoHeight ? double.PositiveInfinity : height));
                desired = root.DesiredSize;
            }

            var finalHeight = autoHeight ? desired.Height : Math.Max(height, desired.Height);
            if (!autoHeight && finalHeight > height)
            {
                root.Measure(new Size(width, finalHeight));
            }

            root.Arrange(new Rect(0, 0, width, finalHeight));
            root.UpdateLayout();

            // The arrange rect includes the root Margin while ActualWidth/Height do not; rendering at
            // Actual* would crop the right/bottom frame of Margin="16" roots (14, 17, 21, 27).
            SaveVisual(root, path, width, finalHeight);
            _index.Add((Path.GetFileName(path), title));
            Console.WriteLine($"OK   {slug}");
        }
        catch (Exception ex)
        {
            _failures.Add($"{slug}: {ex.GetType().Name}: {ex.Message}");
            Console.WriteLine($"FAIL {slug}: {ex}");
        }
    }

    private void ControlCapture(string slug, string title, Func<FrameworkElement> factory)
    {
        if (!ShouldRun(slug))
        {
            return;
        }

        var path = NextPath(slug);
        try
        {
            var element = factory();
            var designWidth = !double.IsNaN(element.Width) && element.Width > 0
                ? element.Width + 240
                : 800;
            element.Width = double.NaN;
            element.MaxWidth = double.PositiveInfinity;
            RelaxWidthConstraints(element);
            element.Measure(new Size(designWidth, double.PositiveInfinity));
            var desired = element.DesiredSize;
            element.Arrange(new Rect(0, 0, Math.Max(designWidth, desired.Width), desired.Height));
            element.UpdateLayout();

            // Detached captures have no presentation source, so WPF's queued layout work (notably
            // DataGrid star-column sizing) never runs. Flush it and re-layout before rendering.
            FlushDeferredLayout(element, designWidth);
            ValidateDeferredLayout(element);

            SaveVisual(element, path);
            _index.Add((Path.GetFileName(path), title));
            Console.WriteLine($"OK   {slug}");
        }
        catch (Exception ex)
        {
            _failures.Add($"{slug}: {ex.GetType().Name}: {ex.Message}");
            Console.WriteLine($"FAIL {slug}: {ex}");
        }
    }

    private static void FlushDeferredLayout(FrameworkElement element, double designWidth)
    {
        // DispatcherPriority.Background drains every normal layout/render/data priority item that a
        // detached visual queues after Measure/Arrange, then we repeat the layout with the result.
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);

        element.Measure(new Size(designWidth, double.PositiveInfinity));
        var desired = element.DesiredSize;
        element.Arrange(new Rect(0, 0, Math.Max(designWidth, desired.Width), desired.Height));
        element.UpdateLayout();
    }

    private static void ValidateDeferredLayout(FrameworkElement root)
    {
        foreach (var grid in FindVisualChildren<DataGrid>(root))
        {
            var automationId = AutomationProperties.GetAutomationId(grid);
            if (!automationId.StartsWith("CreditStatement_", StringComparison.Ordinal))
            {
                continue;
            }

            var viewer = FindVisualChildren<ScrollViewer>(grid).FirstOrDefault();
            if (viewer is null || viewer.ViewportWidth <= 0)
            {
                continue;
            }

            var columnsWidth = grid.Columns
                .Where(column => column.Visibility == Visibility.Visible)
                .Sum(column => column.ActualWidth);
            if (Math.Abs(columnsWidth - viewer.ViewportWidth) > 1.5)
            {
                throw new InvalidOperationException(
                    $"{automationId}: las columnas ({columnsWidth:0.#}) no llenan el viewport ({viewer.ViewportWidth:0.#}) tras el flush de layout diferido.");
            }
        }
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match)
        {
            yield return match;
        }

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            foreach (var child in FindVisualChildren<T>(VisualTreeHelper.GetChild(root, index)))
            {
                yield return child;
            }
        }
    }

    private static double ResolveWindowWidth(Window window, FrameworkElement root)
    {
        var width = !double.IsNaN(window.Width) && window.Width > 0
            ? window.Width
            : root.MinWidth > 0
                ? root.MinWidth
                : 900;

        if (window.ResizeMode != ResizeMode.NoResize)
        {
            if (window.SizeToContent == SizeToContent.Manual && width < 1600)
            {
                width = 1600;
            }
        }
        else if (width < 480)
        {
            width = 480;
        }

        return width + (window.ResizeMode == ResizeMode.NoResize ? 240 : 96);
    }

    private static void RelaxWidthConstraints(DependencyObject parent, int depth = 0)
    {
        if (depth > 40)
        {
            return;
        }

        foreach (var child in LogicalTreeHelper.GetChildren(parent))
        {
            if (child is FrameworkElement element)
            {
                if (!double.IsInfinity(element.MaxWidth))
                {
                    element.MaxWidth = double.PositiveInfinity;
                }

                if (element is Border && !double.IsNaN(element.Width) && element.Width > 200)
                {
                    element.Width = double.NaN;
                }

                RelaxWidthConstraints(element, depth + 1);
            }
            else if (child is DependencyObject dependencyObject)
            {
                RelaxWidthConstraints(dependencyObject, depth + 1);
            }
        }
    }

    private static void CopyWindowProperties(Window window, FrameworkElement root)
    {
        root.SetValue(System.Windows.Documents.TextElement.FontFamilyProperty, window.FontFamily);
        root.SetValue(System.Windows.Documents.TextElement.FontSizeProperty, window.FontSize);
        root.SetValue(System.Windows.Documents.TextElement.ForegroundProperty, window.Foreground);
        TextOptions.SetTextFormattingMode(root, TextOptions.GetTextFormattingMode(window));
        TextOptions.SetTextRenderingMode(root, TextOptions.GetTextRenderingMode(window));
        root.UseLayoutRounding = window.UseLayoutRounding;
        root.SnapsToDevicePixels = window.SnapsToDevicePixels;

        if (!root.Resources.Contains("PrimaryHueMidBrush"))
        {
            root.Resources["PrimaryHueMidBrush"] = new SolidColorBrush(Color.FromRgb(0x67, 0x3A, 0xB7));
        }

        if (!root.Resources.Contains("PrimaryHueDarkBrush"))
        {
            root.Resources["PrimaryHueDarkBrush"] = new SolidColorBrush(Color.FromRgb(0x51, 0x2D, 0xA8));
        }

        if (!root.Resources.Contains("PrimaryHueLightBrush"))
        {
            root.Resources["PrimaryHueLightBrush"] = new SolidColorBrush(Color.FromRgb(0x95, 0x75, 0xCD));
        }

        foreach (System.Collections.DictionaryEntry entry in window.Resources)
        {
            if (!root.Resources.Contains(entry.Key))
            {
                root.Resources[entry.Key] = entry.Value;
            }
        }
    }

    private string NextPath(string slug)
    {
        _sequence++;
        var safe = slug.Replace(' ', '-').ToLowerInvariant();
        return Path.Combine(_output, $"{_sequence:D2}-{safe}.png");
    }

    private static void SaveVisual(FrameworkElement visual, string path, double? surfaceWidth = null, double? surfaceHeight = null)
    {
        if (visual is null)
        {
            throw new InvalidOperationException("El modal no expuso contenido visual.");
        }

        visual.UpdateLayout();
        Rect bounds;
        try
        {
            bounds = VisualTreeHelper.GetDescendantBounds(visual);
        }
        catch (InvalidOperationException)
        {
            bounds = Rect.Empty;
        }

        // SurfaceWidth/Height come from the arrange rect, which is the only size that includes the
        // root Margin: ActualWidth/Height exclude it and bounds are relative to the content origin.
        var width = Math.Max(Math.Max(surfaceWidth ?? 0, visual.ActualWidth), Math.Max(visual.DesiredSize.Width, bounds.Right));
        var height = Math.Max(Math.Max(surfaceHeight ?? 0, visual.ActualHeight), Math.Max(visual.DesiredSize.Height, bounds.Bottom));
        if (width <= 1 || height <= 1)
        {
            throw new InvalidOperationException($"El modal midió {width:0.#}x{height:0.#}.");
        }

        var scale = Dpi / 96d;
        var pixelWidth = Math.Max(1, (int)Math.Ceiling(width * scale));
        var pixelHeight = Math.Max(1, (int)Math.Ceiling(height * scale));

        var raw = new RenderTargetBitmap(pixelWidth, pixelHeight, Dpi, Dpi, PixelFormats.Pbgra32);
        raw.Render(visual);

        var composed = new RenderTargetBitmap(pixelWidth, pixelHeight, Dpi, Dpi, PixelFormats.Pbgra32);
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
        {
            // DrawingVisual coordinates are DIPs. Using pixel extents here scales the image by
            // Dpi/96 (120 DPI => 1.25x), and the composed viewport only shows its left/top 80%.
            var surface = new Rect(0, 0, pixelWidth * 96d / Dpi, pixelHeight * 96d / Dpi);
            context.DrawRectangle(Brushes.White, null, surface);
            context.DrawImage(raw, surface);
        }

        composed.Render(drawing);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(composed));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static void Pump(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(Math.Max(1, milliseconds))
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void Wait(Task task, int timeoutMs)
    {
        if (task is null)
        {
            return;
        }

        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            Pump(50);
        }
    }

    private void WriteIndex()
    {
        var lines = new List<string>
        {
            _viewsOnly ? "# Vistas de sección — WPF" : "# Modales y submodales — WPF",
            string.Empty,
            $"Capturas renderizadas desde los controles reales de `Desktop.Client` con datos de ejemplo (perfil Dual USD/VES, tema claro, {Dpi} DPI).",
            string.Empty,
            _viewsOnly
                ? "Cada vista se mide a 1366 DIP de ancho y alto automático: el PNG incluye el contenido completo sin depender de la resolución de pantalla. Los datos provienen del mock `--e2e`."
                : "Los modales que dependen de datos reales del backend (devoluciones, variantes, cartera) muestran el estado vacío del modo mock `--e2e`.",
            string.Empty,
            _viewsOnly ? "| # | Archivo | Sección |" : "| # | Archivo | Modal |",
            "| --- | --- | --- |"
        };

        var number = 0;
        foreach (var (file, title) in _index)
        {
            lines.Add($"| {++number} | `{file}` | {title} |");
        }

        if (_failures.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("## No capturados");
            lines.Add(string.Empty);
            foreach (var failure in _failures)
            {
                lines.Add($"- {failure}");
            }
        }

        File.WriteAllLines(Path.Combine(_output, "README.md"), lines);
    }

    private static List<CategoryDto> SampleCategories() => new()
    {
        new CategoryDto(1, "Alimentos", null, 0, "Alimentos"),
        new CategoryDto(2, "Lácteos", 1, 1, "Alimentos > Lácteos"),
        new CategoryDto(3, "Bebidas", null, 0, "Bebidas"),
        new CategoryDto(4, "Limpieza", null, 0, "Limpieza")
    };

    private static ProductDto SampleProduct(int id, string name, decimal priceBsS) => new()
    {
        Id = id,
        Name = name,
        SKU = $"75910{id:D2}",
        Description = "Producto de ejemplo para la galería de modales.",
        PriceUSD = 1.50m,
        PriceRetailUSD = 1.50m,
        PriceWholesaleUSD = 1.35m,
        CostPriceUSD = 1.00m,
        ProfitMarginRetail = 50m,
        ProfitMarginWholesale = 35m,
        HasWholesale = true,
        MinWholesaleQuantity = 6m,
        PriceBsS = priceBsS,
        Cost = 50m,
        StockQuantity = 100m,
        LowStockThreshold = 10m,
        IsActive = true,
        UnitOfMeasure = UnitOfMeasureType.Und,
        Categories = new[] { new CategoryRefDto(1, "Alimentos") }
    };

    private static ProductDto SampleVariant(int id, string name, decimal priceBsS, decimal priceUsd) => new()
    {
        Id = id,
        Name = name,
        SKU = $"75910{id}",
        PriceUSD = priceUsd,
        PriceRetailUSD = priceUsd,
        PriceBsS = priceBsS,
        StockQuantity = 24m,
        IsActive = true
    };

    private static ProductQuickInfoDto SampleQuickProduct() => new()
    {
        Id = 1,
        SKU = "7591001",
        Name = "Harina PAN 1kg",
        PriceUSD = 1.50m,
        PriceRetailUSD = 1.50m,
        PriceWholesaleUSD = 1.35m,
        PriceBsS = 75m,
        HasWholesale = true,
        MinWholesaleQuantity = 6m,
        StockQuantity = 100m,
        IsActive = true
    };

    private static CustomerDto SampleCustomer() => new()
    {
        Id = 1,
        CedulaOrRif = "V-12.345.678",
        Name = "María Rodríguez",
        Phone = "0414-1234567",
        CreditLimitUSD = 300m,
        IsActive = true
    };

    private static List<PaymentMethodDto> SampleMethods() => new()
    {
        new() { Id = 1, Name = "Efectivo Bs.S", IsCash = true, Currency = "Bs.S", DisplayOrder = 1, IsActive = true },
        new() { Id = 2, Name = "Efectivo USD", IsCash = true, Currency = "USD", DisplayOrder = 2, IsActive = true },
        new() { Id = 3, Name = "Pago Móvil", IsCash = false, RequiresReference = true, Currency = "Bs.S", DisplayOrder = 3, IsActive = true }
    };

    private static SaleDto SampleSale()
    {
        var items = new List<SaleItemDto>
        {
            new()
            {
                Id = 1,
                ProductId = 1,
                ProductName = "Harina PAN 1kg",
                Quantity = 2m,
                UnitPrice = 1.50m,
                Subtotal = 3.00m,
                UnitPriceBsS = 75m,
                SubtotalBsS = 150m
            },
            new()
            {
                Id = 2,
                ProductId = 2,
                ProductName = "Arroz Primor 1kg",
                Quantity = 1m,
                UnitPrice = 1.30m,
                Subtotal = 1.30m,
                UnitPriceBsS = 65m,
                SubtotalBsS = 65m
            }
        };

        return new SaleDto
        {
            Id = 1,
            InvoiceNumber = 42,
            Date = DateTime.Now,
            Status = "Pending",
            Subtotal = 4.30m,
            TotalUSD = 4.30m,
            AppliedRate = 50m,
            TotalBsS = 215m,
            SubtotalBsS = 215m,
            RoundingAdjustment = 0m,
            FinalPaidAmountBsS = 0m,
            CashierName = "Administrador E2E",
            CustomerId = 1,
            CustomerName = "Consumidor Final",
            CustomerCedula = "V-00000000",
            DeliveryStatus = "Delivered",
            PriceListType = "Retail",
            TotalPaidUSD = 0m,
            RemainingBalanceUSD = 4.30m,
            Items = items,
            Payments = new List<Core.DTOs.SalePaymentDto>()
        };
    }

    private static PendingPickupClientDto SamplePickup() => new()
    {
        SaleId = 2013,
        InvoiceNumber = 279,
        Date = DateTime.Now.AddHours(-3),
        CustomerName = "María Rodríguez",
        CustomerCedula = "V-12.345.678",
        CustomerPhone = "0414-1234567",
        TotalUSD = 10m,
        TotalBsS = 500m,
        AppliedRate = 50m,
        TotalUnits = 3m,
        DeliveredUnits = 1m,
        DeliveryStatus = "PartiallyDelivered",
        Items = new List<Desktop.Client.Services.PendingPickupItemDto>
        {
            new()
            {
                SaleItemId = 981,
                ProductId = 1,
                ProductName = "Harina PAN 1kg",
                Quantity = 2m,
                DeliveredQuantity = 1m,
                PendingQuantity = 1m,
                UnitPriceBsS = 75m,
                SubtotalBsS = 150m
            },
            new()
            {
                SaleItemId = 982,
                ProductId = 2,
                ProductName = "Arroz Primor 1kg",
                Quantity = 1m,
                DeliveredQuantity = 0m,
                PendingQuantity = 1m,
                UnitPriceBsS = 65m,
                SubtotalBsS = 65m
            }
        }
    };

    private static CreditReceivableClientItemDto SampleReceivable() => new()
    {
        ReceivableId = 10,
        CustomerId = 1,
        CustomerName = "María Rodríguez",
        CustomerCedulaOrRif = "V-12.345.678",
        SaleId = 1,
        InvoiceNumber = 42,
        OriginalUSD = 100m,
        BalanceUSD = 60m,
        OriginalBsS = 5000m,
        HistoricalRate = 50m,
        BalanceTodayBsS = 3000m,
        IssuedAtUtc = DateTime.UtcNow.AddDays(-12),
        DueDateUtc = DateTime.UtcNow.AddDays(18),
        Status = "Parcial",
        IsOverdue = false
    };

    private static PettyCashExpenseClientDto SamplePettyCashExpense() => new()
    {
        Id = 7,
        VoucherNumber = 14,
        SessionId = 1,
        Category = PettyCashCategoryClient.InsumosLimpieza,
        Currency = PettyCashCurrencyClient.BsS,
        AmountBsS = 350m,
        AmountUsd = 7m,
        HistoricalRate = 50m,
        Concept = "Compra de bolsas y guantes para el mostrador.",
        Beneficiary = "Juan Pérez",
        ReferenceNumber = "REF-0014",
        CreatedByUserId = 1,
        CreatedAtUtc = DateTime.UtcNow.AddHours(-2),
        Status = PettyCashStatusClient.Active
    };

    private static ReturnableSaleDto SampleReturnableSale() => new()
    {
        SaleId = 1,
        InvoiceNumber = 42,
        IssuedAtUtc = DateTime.UtcNow.AddDays(-1),
        CustomerId = 1,
        CustomerName = "María Rodríguez",
        CustomerCedula = "V-12.345.678",
        OriginalExchangeRate = 50m,
        IsDual = true,
        ReturnWindowDays = 7,
        IsWithinReturnWindow = true,
        IsEligible = true,
        Items = new List<ReturnableSaleItemDto>
        {
            new()
            {
                OriginalOrderItemId = 1,
                ProductId = 1,
                ProductName = "Harina PAN 1kg",
                OriginalQuantity = 2m,
                DeliveredQuantity = 2m,
                AvailableDeliveredQuantity = 2m,
                TotalAvailableToReturnQuantity = 2m,
                OriginalUnitPriceBsS = 75m,
                OriginalUnitPriceUsd = 1.50m
            },
            new()
            {
                OriginalOrderItemId = 2,
                ProductId = 2,
                ProductName = "Arroz Primor 1kg",
                OriginalQuantity = 1m,
                DeliveredQuantity = 1m,
                AvailableDeliveredQuantity = 1m,
                TotalAvailableToReturnQuantity = 1m,
                OriginalUnitPriceBsS = 65m,
                OriginalUnitPriceUsd = 1.30m
            }
        }
    };

    private static SalesReturnTicketDto SampleReturnTicket() => new()
    {
        ReturnId = 5,
        ReturnNumber = "DEV-000005",
        OriginalOrderId = 1,
        OriginalInvoiceNumber = 42,
        CreatedAtUtc = DateTime.UtcNow,
        CashierName = "Administrador E2E",
        CustomerName = "María Rodríguez",
        CustomerCedula = "V-12.345.678",
        ReasonLabel = "Producto defectuoso o dañado",
        ResolutionLabel = "Cambio de producto",
        TotalReturnedBsS = 215m,
        TotalReturnedUsd = 4.30m,
        CxcDebtReducedUsd = 0m,
        CreditNoteGeneratedBsS = 0m,
        LocalCurrencyCode = "VES",
        LocalCurrencySymbol = "Bs.S",
        IsDual = true,
        CompanyRif = "J-12345678-9",
        CompanyAddress = "Av. Principal, Local 4, Caracas",
        Items = new List<SalesReturnTicketItemDto>
        {
            new()
            {
                ProductName = "Harina PAN 1kg",
                GoodConditionQty = 1m,
                DamagedMermaQty = 0m,
                CustodyReleasedQty = 0m,
                LineTotalBsS = 75m,
                LineTotalUsd = 1.50m
            },
            new()
            {
                ProductName = "Arroz Primor 1kg",
                GoodConditionQty = 1m,
                DamagedMermaQty = 0m,
                CustodyReleasedQty = 0m,
                LineTotalBsS = 65m,
                LineTotalUsd = 1.30m
            }
        }
    };
}
