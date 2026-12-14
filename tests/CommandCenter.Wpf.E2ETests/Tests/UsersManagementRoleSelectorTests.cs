using System;
using System.Linq;
using System.Threading;
using CommandCenter.Wpf.E2ETests.Fixtures;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.Tools;
using Xunit;

namespace CommandCenter.Wpf.E2ETests.Tests;

/// <summary>
/// Regresión del selector de rol del modal "Editar Usuario": un clic debe desplegar la lista con
/// los cuatro roles del sistema. El template anterior abría el Popup sin PlacementTarget y el
/// enlace bidireccional de IsOpen lo cerraba de inmediato, dejando el rol sin poder editarse.
/// </summary>
public class UsersManagementRoleSelectorTests
{
    private static readonly string[] ExpectedRoleLabels =
    {
        "Administrador",
        "Gerente",
        "Cajero",
        "Conductor"
    };

    [Fact]
    public void EditUserModal_RoleSelector_OpensAndListsEverySystemRole()
    {
        using var fixture = new WpfAppFixture();
        var window = fixture.Launch();
        TestHelper.EnsureLoggedIn(window);
        DismissStaleRecoveryPromptIfPresent(window, TimeSpan.FromSeconds(5));
        Assert.True(TestHelper.NavigateTo(window, "Nav_BtnUsersManagement"), "No se pudo navegar a Usuarios");

        var editButton = Retry.WhileNull(
            () => UiaRetry.RetryUia(() => window.FindFirstDescendant(cf => cf.ByAutomationId("Users_EditAction"))?.AsButton()),
            TimeSpan.FromSeconds(10)).Result;
        Assert.NotNull(editButton);
        editButton!.Invoke();

        var combo = Retry.WhileNull(
            () => UiaRetry.RetryUia(() => window.FindFirstDescendant(cf => cf.ByAutomationId("UserModal_Role"))?.AsComboBox()),
            TimeSpan.FromSeconds(10)).Result;
        Assert.NotNull(combo);
        Thread.Sleep(500);

        OpenRoleDropDown(combo!);

        var labels = combo!.FindAllChildren(cf => cf.ByControlType(ControlType.ListItem))
            .Select(item => item.Name)
            .ToArray();

        Assert.Equal(ExpectedRoleLabels, labels);
    }

    private static void OpenRoleDropDown(ComboBox combo)
    {
        // El primer clic puede consumirse al activar la ventana del harness; Focus() trae el
        // proceso al frente. Se hace clic al 15% del ancho (sobre el texto), no en el centro, para
        // verificar que TODO el campo responde y no solo un botón interno de 52 px.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (IsExpanded(combo)) return;

            combo.Focus();
            Thread.Sleep(150);
            var bounds = combo.BoundingRectangle;
            Mouse.Click(new System.Drawing.Point(
                (int)(bounds.Left + (bounds.Width * 0.15)),
                (int)(bounds.Top + (bounds.Height / 2))));
            Thread.Sleep(500);
        }

        Assert.True(IsExpanded(combo), "El selector de rol no desplegó la lista de roles con un clic.");
    }

    private static bool IsExpanded(ComboBox combo)
        => combo.Patterns.ExpandCollapse.PatternOrDefault?.ExpandCollapseState == ExpandCollapseState.Expanded;

    private static void DismissStaleRecoveryPromptIfPresent(Window window, TimeSpan timeout)
    {
        var prompt = Retry.WhileNull(
            () => UiaRetry.RetryUia(() =>
            {
                var confirm = window.FindFirstDescendant(cf => cf.ByAutomationId("CustomDialogWindow_Confirm"));
                if (confirm == null) return null;

                var isRecoveryPrompt = confirm
                    .FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
                    .Any(text => text.Name?.Contains("Recuperar venta sin finalizar", StringComparison.OrdinalIgnoreCase) == true);
                return isRecoveryPrompt ? confirm : null;
            }),
            timeout).Result;

        if (prompt == null) return;

        var declineButton = prompt.FindFirstDescendant(cf => cf.ByAutomationId("BtnNo"))?.AsButton()
                            ?? prompt.FindFirstDescendant(cf => cf.ByName("No"))?.AsButton();
        declineButton?.Invoke();
        Thread.Sleep(400);
    }
}
