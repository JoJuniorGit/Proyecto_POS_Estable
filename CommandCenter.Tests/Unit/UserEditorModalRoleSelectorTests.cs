using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using CommandCenter.Tests.Fixtures;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Desktop.Client.Views;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// El selector de rol del modal desplegable debe abrirse con un clic en cualquier punto del campo,
/// no solo en el centro. El estilo implícito de MaterialDesign fijaba el ToggleButton transparente
/// en 52x32, dejando el resto del campo sin hit-test; el template ahora lo estira al ComboBox completo.
/// </summary>
[Collection(WpfUiSerialCollection.Name)]
[Trait("Lane", "WpfUi")]
public class UserEditorModalRoleSelectorTests
{
    [Fact]
    public void RoleSelector_ToggleButtonCoversTheWholeField()
    {
        Exception? failure = null;
        var thread = new System.Threading.Thread(() =>
        {
            try
            {
                if (Application.Current is null)
                {
                    var app = new Desktop.Client.App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    app.InitializeComponent();
                }

                var session = new UserSession();
                using var customerViewModel = new CustomerManagementViewModel(
                    new Mock<ISalesService>().Object,
                    session,
                    new Mock<IDialogService>().Object);
                var viewModel = new UsersManagementViewModel(
                    new Mock<IUserService>().Object,
                    session,
                    customerViewModel);
                viewModel.SelectedUser = new UserDto
                {
                    Id = 1,
                    Cedula = "555",
                    Name = "555",
                    Role = UserRole.Cashier
                };
                viewModel.OpenEditUserCommand.Execute(viewModel.SelectedUser);

                var modal = new UserEditorModal { DataContext = viewModel };
                modal.Measure(new Size(480, 900));
                modal.Arrange(new Rect(0, 0, 480, 900));
                modal.UpdateLayout();

                var combo = Assert.IsType<ComboBox>(modal.FindName("RoleComboBox"));
                combo.ApplyTemplate();
                combo.UpdateLayout();

                var toggle = Assert.IsType<ToggleButton>(combo.Template.FindName("ToggleButton", combo));
                var popup = Assert.IsType<Popup>(combo.Template.FindName("PART_Popup", combo));

                Assert.Equal(
                    new[] { "Administrador", "Gerente", "Cajero", "Conductor" },
                    combo.Items.Cast<UserRoleOption>().Select(option => option.Label));
                Assert.True(
                    toggle.ActualWidth >= combo.ActualWidth - 0.5,
                    $"El hit-area del rol no cubre el ancho completo: toggle={toggle.ActualWidth}, combo={combo.ActualWidth}");
                Assert.True(
                    toggle.ActualHeight >= combo.ActualHeight - 0.5,
                    $"El hit-area del rol no cubre el alto completo: toggle={toggle.ActualHeight}, combo={combo.ActualHeight}");
                Assert.Same(combo, popup.PlacementTarget);
                Assert.Equal(UserRole.Cashier, combo.SelectedValue);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                WpfStaHelper.ShutdownDetachedDispatcher();
            }
        });

        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException(failure.ToString());
        }
    }
}

/// <summary>
/// 14B/S8: el rol propio no se edita; el flag debe seguir a SelectedUser y notificar aunque
/// IsEditing no cambie (p. ej. pasar de editarse a uno mismo a editar a otro).
/// </summary>
public class Lote14BUsersManagementSelfRoleTests
{
    [Fact]
    public void IsEditingSelf_IsTrueOnlyForTheAuthenticatedUser_AndNotifiesOnSelectionChange()
    {
        var session = new UserSession();
        session.SetUser(
            new UserDto { Id = 7, Name = "admin", Cedula = "V-7", Role = UserRole.Admin, IsActive = true },
            "admin-jwt");

        using var customerViewModel = new CustomerManagementViewModel(
            new Mock<ISalesService>().Object,
            session,
            new Mock<IDialogService>().Object);
        using var viewModel = new UsersManagementViewModel(
            new Mock<IUserService>().Object,
            session,
            customerViewModel);

        var notifications = new List<string?>();
        viewModel.PropertyChanged += (_, args) => notifications.Add(args.PropertyName);

        viewModel.SelectedUser = new UserDto
        {
            Id = 7,
            Cedula = "V-7",
            Name = "admin",
            Role = UserRole.Admin,
            IsActive = true,
        };

        Assert.True(viewModel.IsEditingSelf);
        Assert.Contains(nameof(UsersManagementViewModel.IsEditingSelf), notifications);

        notifications.Clear();
        viewModel.SelectedUser = new UserDto
        {
            Id = 8,
            Cedula = "V-8",
            Name = "cajero",
            Role = UserRole.Cashier,
            IsActive = true,
        };

        Assert.False(viewModel.IsEditingSelf);
        Assert.True(viewModel.IsEditing, "editing another user keeps the edit mode active");
        Assert.Contains(nameof(UsersManagementViewModel.IsEditingSelf), notifications);

        viewModel.NewUserCommand.Execute(null);

        Assert.False(viewModel.IsEditingSelf);
        Assert.False(viewModel.IsEditing);
    }
}
