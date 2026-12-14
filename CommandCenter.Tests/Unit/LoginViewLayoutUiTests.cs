using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using CommandCenter.Tests.Fixtures;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Desktop.Client.Views;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Contrato visual y de teclado del login WPF: el botón primario y los controles de servidor
/// quedan dentro del viewport por defecto, el teclado numérico es opcional, y los campos
/// exponen nombres accesibles con anuncio vivo del error.
/// </summary>
[Collection(WpfUiSerialCollection.Name)]
[Trait("Lane", "WpfUi")]
public class LoginViewLayoutUiTests
{
    // Área cliente de la ventana 1024×720 y el viewport lógico de un portátil escalado al 150%.
    private const double DefaultWidth = 1024;
    private const double DefaultHeight = 689;
    private const double ScaledHeight = 600;

    [Fact]
    public void LoginView_DefaultStateWithError_KeepsPrimaryActionAndServerControlsInView()
    {
        RunOnSta(view =>
        {
            view.DataContext = CreateViewModel(error: "Usuario o contraseña incorrectos.");

            AssertViewport(view, DefaultWidth, DefaultHeight);
            AssertViewport(view, DefaultWidth, ScaledHeight);
        });
    }

    [Fact]
    public void LoginView_KeypadToggle_ShowsNumericPadBoundToUsername()
    {
        RunOnSta(view =>
        {
            var viewModel = CreateViewModel();
            view.DataContext = viewModel;
            Layout(view, DefaultWidth, DefaultHeight);

            var keypad = FindByAutomationId<StackPanel>(view, "Login_Keypad");
            Assert.NotNull(keypad);
            Assert.Equal(Visibility.Collapsed, keypad!.Visibility);

            viewModel.ToggleKeypadCommand.Execute(null);
            Layout(view, DefaultWidth, DefaultHeight);

            Assert.Equal(Visibility.Visible, keypad.Visibility);

            // El teclado sigue escribiendo en el usuario, nunca en la contraseña.
            viewModel.AppendDigitCommand.Execute("5");
            Assert.Equal("5", viewModel.Cedula);
            Assert.Equal(string.Empty, viewModel.Password);
        });
    }

    [Fact]
    public void LoginView_KeyboardAndAccessibilityContract_IsPinned()
    {
        RunOnSta(view =>
        {
            view.DataContext = CreateViewModel(error: "Usuario o contraseña incorrectos.");
            Layout(view, DefaultWidth, DefaultHeight);

            var username = FindByAutomationId<TextBox>(view, "Login_Username");
            var password = FindByAutomationId<PasswordBox>(view, "Login_Password");
            var submit = FindByAutomationId<Button>(view, "Login_SubmitButton");
            var error = FindByAutomationId<TextBlock>(view, "Login_ErrorMessage");

            Assert.NotNull(username);
            Assert.NotNull(password);
            Assert.NotNull(submit);
            Assert.NotNull(error);

            Assert.Equal("Cédula o usuario", AutomationProperties.GetName(username!));
            Assert.Equal("Contraseña", AutomationProperties.GetName(password!));
            Assert.Equal(AutomationLiveSetting.Assertive, AutomationProperties.GetLiveSetting(error!));

            // Enter envía desde cualquier campo y no re-activa una tecla del teclado táctil.
            Assert.True(submit!.IsDefault);

            var keypad = FindByAutomationId<StackPanel>(view, "Login_Keypad")!;
            var keypadButtons = FindAll<Button>(keypad).ToList();
            Assert.Equal(12, keypadButtons.Count);
            Assert.All(keypadButtons, button => Assert.False(button.Focusable));
        });
    }

    private static LoginViewModel CreateViewModel(string? error = null)
    {
        var viewModel = new LoginViewModel(
            new Mock<IUserService>().Object,
            new Mock<IDialogService>().Object,
            new UserSession());

        if (error is not null)
        {
            viewModel.ErrorMessage = error;
        }

        return viewModel;
    }

    private static void AssertViewport(LoginView view, double width, double height)
    {
        Layout(view, width, height);

        // El texto de estado del servidor y las acciones de recuperación deben ser alcanzables
        // sin scroll: antes quedaban debajo del pliegue en la ventana por defecto.
        var statusText = FindAll<TextBlock>(view)
            .FirstOrDefault(text => text.Text?.StartsWith("Conectando", StringComparison.Ordinal) == true);
        Assert.NotNull(statusText);
        AssertBoundsInsideViewport(view, statusText!, width, height);

        foreach (var action in new[] { "Configurar servidor", "Vincular móvil por código QR" })
        {
            var button = FindAll<Button>(view)
                .FirstOrDefault(b => AutomationProperties.GetName(b) == action);
            Assert.NotNull(button);
            AssertBoundsInsideViewport(view, button!, width, height);
        }

        var submit = FindByAutomationId<Button>(view, "Login_SubmitButton");
        Assert.NotNull(submit);
        AssertBoundsInsideViewport(view, submit!, width, height);
    }

    private static void AssertBoundsInsideViewport(
        FrameworkElement view,
        FrameworkElement element,
        double width,
        double height)
    {
        var bounds = element
            .TransformToAncestor(view)
            .TransformBounds(new Rect(element.RenderSize));

        Assert.True(
            bounds.Top >= -0.5 && bounds.Bottom <= height + 0.5
            && bounds.Left >= -0.5 && bounds.Right <= width + 0.5,
            $"{AutomationProperties.GetName(element)} quedó fuera del viewport: " +
            $"bounds={bounds.Left:0.#},{bounds.Top:0.#}..{bounds.Right:0.#},{bounds.Bottom:0.#} " +
            $"viewport=0,0..{width:0.#},{height:0.#}.");
    }

    private static void Layout(FrameworkElement view, double width, double height)
    {
        view.Measure(new Size(width, height));
        view.Arrange(new Rect(0, 0, width, height));
        view.UpdateLayout();
    }

    private static void RunOnSta(Action<LoginView> assert)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (Application.Current is null)
                {
                    var app = new Desktop.Client.App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    app.InitializeComponent();
                }

                var view = new LoginView();
                assert(view);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                WpfStaHelper.ShutdownDetachedDispatcher();
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            throw failure;
        }
    }

    private static T? FindByAutomationId<T>(DependencyObject root, string automationId)
        where T : FrameworkElement
    {
        if (root is T element
            && AutomationProperties.GetAutomationId(element) == automationId)
        {
            return element;
        }

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var found = FindByAutomationId<T>(VisualTreeHelper.GetChild(root, index), automationId);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static IEnumerable<T> FindAll<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T element)
        {
            yield return element;
        }

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            foreach (var child in FindAll<T>(VisualTreeHelper.GetChild(root, index)))
            {
                yield return child;
            }
        }
    }
}
