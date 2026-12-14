using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using CommandCenter.Tests.Fixtures;
using Core.DTOs;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Desktop.Client.Views;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// V0.15 (S4): evidencia de layout de las tres ventanas de categorías en los viewports lógicos
/// 100% (1366×720) y 125% (1092×614), además del contrato visual Enterprise (sin sombras,
/// foco nulo explícito, texto editable oscuro, contadores tabulares y paleta violeta/azul).
/// </summary>
[Collection(WpfUiSerialCollection.Name)]
[Trait("Lane", "WpfUi")]
public class CategoryDialogsLayoutUiTests
{
    private static readonly (double Width, double Height)[] LogicalViewports =
    {
        (1366, 720),
        (1092, 614),
    };

    [Fact]
    public void MainDialog_FitsBothViewports_AndRealizesExplorerChrome()
    {
        RunOnSta(() =>
        {
            var vm = CreateManagementViewModel(SampleTree());
            vm.LoadTask.GetAwaiter().GetResult();
            var dialog = new CategoryManagementDialog(vm);
            try
            {
                Assert.Equal(1000d, dialog.Width);
                Assert.Equal(580d, dialog.Height);
                Assert.Equal(900d, dialog.MinWidth);
                Assert.Equal(520d, dialog.MinHeight);
                Assert.Equal(ResizeMode.CanResize, dialog.ResizeMode);
                Assert.True(dialog.Width <= 1092 && dialog.Height <= 614,
                    $"La ventana {dialog.Width}×{dialog.Height} no cabe en 1092×614 (125%).");

                var root = DetachContent(dialog, vm);

                foreach (var (width, height) in new[] { (1000d, 580d), (1092d, 614d) })
                {
                    Layout(root, width, height);

                    var search = FindByAutomationId<TextBox>(root, "CategoryManagement_Search");
                    var list = FindByAutomationId<ListBox>(root, "CategoryManagement_List");
                    var count = FindByText(root, "3 categorías");
                    var status = FindByText(root, "3 categorías en el catálogo.");
                    var close = FindButtonByContent(root, "Cerrar");

                    Assert.NotNull(search);
                    Assert.NotNull(list);
                    Assert.NotNull(count);
                    Assert.NotNull(status);
                    Assert.NotNull(close);
                    AssertRealized(search!, "buscador de categorías");
                    AssertRealized(list!, "árbol de categorías");
                    AssertRealized(count!, "pill contador");
                    AssertRealized(status!, "estado del pie");
                    AssertRealized(close!, "botón Cerrar");
                    AssertInside(root, search!, "buscador");
                    AssertInside(root, list!, "árbol");
                    AssertInside(root, count!, "contador");
                    AssertInside(root, status!, "estado del pie");
                    AssertInside(root, close!, "botón Cerrar");
                    Assert.True(FindByText(root, "Gestionar categorías") is not null,
                        "Falta el título del explorador.");
                    Assert.True(FindByText(root, "Estructura del catálogo") is not null,
                        "Falta la cabecera interna de la tarjeta del árbol.");
                }
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Fact]
    public void MainDialog_EmptyState_IsRealizedAtBothViewports()
    {
        RunOnSta(() =>
        {
            var vm = CreateManagementViewModel(new List<CategoryDto>());
            vm.LoadTask.GetAwaiter().GetResult();
            var dialog = new CategoryManagementDialog(vm);
            try
            {
                var root = DetachContent(dialog, vm);

                foreach (var (width, height) in new[] { (1000d, 580d), (1092d, 614d) })
                {
                    Layout(root, width, height);

                    var emptyTitle = FindByText(root, "Sin categorías registradas");
                    Assert.NotNull(emptyTitle);
                    Assert.Equal(Visibility.Visible, emptyTitle!.Visibility);
                    AssertRealized(emptyTitle, "estado vacío");
                    AssertInside(root, emptyTitle, "estado vacío");
                }
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Fact]
    public void CreateDialog_UsesFixedWidthAndSizeToContentHeight_Within125Viewport()
    {
        RunOnSta(() =>
        {
            var vm = new CreateCategoryDialogViewModel(Mock.Of<ICategoryService>(), SampleTree());
            var dialog = new CreateCategoryDialog(vm);
            try
            {
                Assert.Equal(480d, dialog.Width);
                Assert.Equal(SizeToContent.Height, dialog.SizeToContent);
                Assert.Equal(ResizeMode.NoResize, dialog.ResizeMode);

                var root = DetachContent(dialog, vm);
                var nameInput = FindByName<TextBox>(root, "NameTextBox");
                var parentCombo = FindAll<ComboBox>(root).Single();

                // El contenido del CTA viene de binding; se materializa al medir.
                MeasureContent(root, 480, 720);
                var cancel = FindButtonByContent(root, "Cancelar");
                var createCta = FindButtonByContent(root, "Crear categoría");
                Assert.NotNull(cancel);
                Assert.NotNull(createCta);

                foreach (var (_, viewportHeight) in LogicalViewports)
                {
                    var desiredHeight = MeasureContent(root, 480, viewportHeight);
                    Assert.True(
                        desiredHeight <= viewportHeight - 40,
                        $"Crear categoría mide {desiredHeight:0.#} DIP y no cabe en el viewport {viewportHeight:0}.");
                    Assert.True(desiredHeight <= 574,
                        $"Crear categoría excede 574 DIP a 480 de ancho: {desiredHeight:0.#}.");

                    AssertRealized(nameInput!, "Nombre (crear)");
                    AssertRealized(parentCombo, "Categoría padre (crear)");
                    AssertRealized(cancel!, "Cancelar");
                    AssertRealized(createCta!, "CTA crear");
                    AssertInside(root, nameInput!, "Nombre (crear)");
                    AssertInside(root, parentCombo, "Categoría padre (crear)");
                    AssertInside(root, cancel!, "Cancelar");
                    AssertInside(root, createCta!, "CTA crear");
                    Assert.True(FindByText(root, "Crear categoría") is not null, "Falta el título del modal.");
                }
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Fact]
    public void EditDialog_BlockedDangerZone_FitsAndStaysVisibleAtBothViewports()
    {
        RunOnSta(() =>
        {
            var tree = SampleTree();
            var parent = tree.Single(c => c.Id == 1); // tiene subcategoría -> zona destructiva bloqueada
            var vm = new EditCategoryDialogViewModel(
                Mock.Of<ICategoryService>(),
                Mock.Of<IDialogService>(),
                parent,
                tree);
            var dialog = new EditCategoryDialog(vm);
            try
            {
                Assert.Equal(480d, dialog.Width);
                Assert.Equal(SizeToContent.Height, dialog.SizeToContent);
                Assert.Equal(ResizeMode.NoResize, dialog.ResizeMode);
                Assert.False(vm.CanDeleteCategory);

                var root = DetachContent(dialog, vm);
                var nameInput = FindByName<TextBox>(root, "NameTextBox");
                var parentCombo = FindByName<ComboBox>(root, "ParentCategoryComboBox");
                var deleteButton = FindButtonByContent(root, "Eliminar categoría");
                Assert.NotNull(deleteButton);

                // Las bindings (texto e IsEnabled) se materializan al medir; buscar después del primer layout.
                MeasureContent(root, 480, 720);
                Assert.False(deleteButton!.IsEnabled);
                var blockedText = FindByText(root, "No se puede eliminar: tiene subcategorías.");
                var dangerTitle = FindByText(root, "Zona destructiva");
                var editingPill = FindByText(root, "Editando");
                var save = FindButtonByContent(root, "Guardar cambios");
                Assert.NotNull(blockedText);
                Assert.NotNull(dangerTitle);
                Assert.NotNull(editingPill);
                Assert.NotNull(save);

                foreach (var (_, viewportHeight) in LogicalViewports)
                {
                    var desiredHeight = MeasureContent(root, 480, viewportHeight);
                    Assert.True(
                        desiredHeight <= viewportHeight - 40,
                        $"Editar categoría mide {desiredHeight:0.#} DIP y no cabe en el viewport {viewportHeight:0}.");
                    Assert.True(desiredHeight <= 574,
                        $"Editar categoría excede 574 DIP a 480 de ancho: {desiredHeight:0.#}.");

                    AssertRealized(nameInput!, "Nombre (editar)");
                    AssertRealized(parentCombo!, "Categoría padre (editar)");
                    AssertRealized(deleteButton, "Eliminar categoría");
                    AssertRealized(blockedText!, "motivo de bloqueo");
                    AssertRealized(dangerTitle!, "título de la zona destructiva");
                    AssertRealized(editingPill!, "pill Editando");
                    AssertRealized(save!, "Guardar cambios");
                    AssertInside(root, blockedText!, "motivo de bloqueo");
                    AssertInside(root, dangerTitle!, "título de la zona destructiva");
                    AssertInside(root, deleteButton, "Eliminar categoría");
                    AssertInside(root, editingPill!, "pill Editando");
                    AssertInside(root, save!, "Guardar cambios");
                }
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Fact]
    public void EditDialog_DeletableCategory_EnablesDangerButtonAndFitsBothViewports()
    {
        RunOnSta(() =>
        {
            var tree = SampleTree();
            var leaf = tree.Single(c => c.Id == 3); // Bebidas, sin hijos
            var vm = new EditCategoryDialogViewModel(
                Mock.Of<ICategoryService>(),
                Mock.Of<IDialogService>(),
                leaf,
                tree);
            var dialog = new EditCategoryDialog(vm);
            try
            {
                Assert.True(vm.CanDeleteCategory);
                var root = DetachContent(dialog, vm);
                var deleteButton = FindButtonByContent(root, "Eliminar categoría");
                Assert.NotNull(deleteButton);

                // Las bindings de texto se materializan al medir; buscar después del primer layout.
                MeasureContent(root, 480, 720);
                Assert.True(deleteButton!.IsEnabled);
                var reason = FindByText(root, vm.DeleteBlockedReason);
                Assert.NotNull(reason);
                Assert.Contains("El borrado es permanente", reason!.Text, StringComparison.Ordinal);

                foreach (var (_, viewportHeight) in LogicalViewports)
                {
                    var desiredHeight = MeasureContent(root, 480, viewportHeight);
                    Assert.True(desiredHeight <= viewportHeight - 40);
                    Assert.True(desiredHeight <= 574);
                    AssertRealized(deleteButton, "Eliminar categoría");
                    AssertInside(root, deleteButton, "Eliminar categoría");
                }
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Fact]
    public void CategoryDialogs_ObeyEnterpriseVisualContract()
    {
        var main = File.ReadAllText(ResolveViewPath("CategoryManagementDialog.xaml"));
        var create = File.ReadAllText(ResolveViewPath("CreateCategoryDialog.xaml"));
        var edit = File.ReadAllText(ResolveViewPath("EditCategoryDialog.xaml"));

        foreach (var source in new[] { main, create, edit })
        {
            Assert.DoesNotContain("DropShadowEffect", source, StringComparison.Ordinal);
            Assert.DoesNotContain("#0078D7", source, StringComparison.OrdinalIgnoreCase);
            Assert.True(
                source.Contains("FocusVisualStyle=\"{x:Null}\"", StringComparison.Ordinal) ||
                source.Contains("Property=\"FocusVisualStyle\" Value=\"{x:Null}\"", StringComparison.Ordinal),
                "Falta FocusVisualStyle={x:Null} en el XAML.");
            Assert.True(
                source.Contains("Typography.NumeralAlignment=\"Tabular\"", StringComparison.Ordinal) ||
                source.Contains("Property=\"Typography.NumeralAlignment\" Value=\"Tabular\"", StringComparison.Ordinal),
                "Falta Typography.NumeralAlignment=Tabular en el XAML.");
        }

        // Texto editable en #0F172A dentro de los estilos de los inputs (TextBox y ComboBox).
        foreach (var block in new[]
        {
            StyleBlock(create, "NameInputStyle"),
            StyleBlock(create, "ParentComboStyle"),
            StyleBlock(edit, "EditCategoryInputStyle"),
            StyleBlock(edit, "EditCategoryComboStyle"),
            StyleBlock(main, "CategorySearchTextBox"),
        })
        {
            Assert.Contains("#0F172A", block, StringComparison.Ordinal);
        }

        // El contador tabular vive exactamente en los estilos de contador (atributo o setter).
        AssertTabularNumerals(StyleBlock(create, "NameCounterStyle"), "NameCounterStyle");
        AssertTabularNumerals(StyleBlock(edit, "EditCategoryCounterStyle"), "EditCategoryCounterStyle");
        Assert.Contains("Typography.NumeralAlignment=\"Tabular\"", main, StringComparison.Ordinal);

        Assert.Contains("ToolTipService.ShowOnDisabled=\"True\"", main, StringComparison.Ordinal);
        Assert.Contains("#6D28D9", create, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("#1D4ED8", edit, StringComparison.OrdinalIgnoreCase);
    }

    private static void RunOnSta(Action action)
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

                action();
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

    private static FrameworkElement DetachContent(Window dialog, object dataContext)
    {
        var root = (FrameworkElement)dialog.Content;
        dialog.Content = null;
        root.DataContext = dataContext;
        TextElement.SetFontFamily(root, dialog.FontFamily);
        return root;
    }

    private static void Layout(FrameworkElement root, double width, double height)
    {
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();

        Assert.True(Math.Abs(root.ActualWidth - width) < 0.5,
            $"El contenido midió {root.ActualWidth:0.#} de ancho, se esperaban {width:0.#}.");
        Assert.True(Math.Abs(root.ActualHeight - height) < 0.5,
            $"El contenido midió {root.ActualHeight:0.#} de alto, se esperaban {height:0.#}.");
        Assert.True(root.DesiredSize.Width <= width + 0.5 && root.DesiredSize.Height <= height + 0.5,
            $"El contenido desea {root.DesiredSize.Width:0.#}×{root.DesiredSize.Height:0.#} y desborda {width:0.#}×{height:0.#}.");
    }

    private static double MeasureContent(FrameworkElement root, double width, double viewportHeight)
    {
        root.Measure(new Size(width, double.PositiveInfinity));
        var desiredHeight = root.DesiredSize.Height;
        Assert.True(desiredHeight > 0, "El modal midió alto cero.");
        Assert.InRange(desiredHeight, 0, viewportHeight - 40);

        root.Arrange(new Rect(0, 0, width, desiredHeight));
        root.UpdateLayout();
        return desiredHeight;
    }

    private static void AssertRealized(FrameworkElement element, string label) =>
        Assert.True(
            element.ActualWidth > 0 && element.ActualHeight > 0,
            $"{label} no se realizó: {element.ActualWidth:0.#}×{element.ActualHeight:0.#}.");

    private static void AssertInside(FrameworkElement root, FrameworkElement element, string label)
    {
        var bounds = element.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize));
        Assert.True(bounds.Width >= 0 && bounds.Height >= 0,
            $"{label} tiene bounds negativos: {bounds}.");
        Assert.True(bounds.Left >= -0.5 && bounds.Top >= -0.5 &&
                    bounds.Right <= root.ActualWidth + 0.5 &&
                    bounds.Bottom <= root.ActualHeight + 0.5,
            $"{label} se recorta fuera del contenido ({bounds} vs {root.ActualWidth:0.#}×{root.ActualHeight:0.#}).");
    }

    private static string StyleBlock(string source, string key)
    {
        var start = source.IndexOf($"x:Key=\"{key}\"", StringComparison.Ordinal);
        Assert.True(start >= 0, $"No se encontró el estilo '{key}'.");
        var end = source.IndexOf("</Style>", start, StringComparison.Ordinal);
        Assert.True(end > start, $"El estilo '{key}' no cierra con </Style>.");
        return source.Substring(start, end - start);
    }

    private static void AssertTabularNumerals(string block, string key) =>
        Assert.True(
            block.Contains("Typography.NumeralAlignment=\"Tabular\"", StringComparison.Ordinal) ||
            block.Contains("Property=\"Typography.NumeralAlignment\" Value=\"Tabular\"", StringComparison.Ordinal),
            $"El contador '{key}' no usa numerales tabulares.");

    private static string ResolveViewPath(string fileName)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "Desktop.Client", "Views", fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new FileNotFoundException($"No se encontró Desktop.Client/Views/{fileName}.");
    }

    private static CategoryManagementDialogViewModel CreateManagementViewModel(List<CategoryDto> tree)
    {
        var service = new Mock<ICategoryService>();
        service
            .Setup(s => s.GetCategoriesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(tree);
        return new CategoryManagementDialogViewModel(service.Object, Mock.Of<IDialogService>());
    }

    private static List<CategoryDto> SampleTree() => new()
    {
        new CategoryDto(1, "Alimentos", null, 0, "Alimentos"),
        new CategoryDto(2, "Lácteos", 1, 1, "Alimentos > Lácteos"),
        new CategoryDto(3, "Bebidas", null, 0, "Bebidas"),
    };

    private static T? FindByName<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        if (root is T element && element.Name == name)
        {
            return element;
        }

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var found = FindByName<T>(VisualTreeHelper.GetChild(root, index), name);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static T? FindByAutomationId<T>(DependencyObject root, string automationId)
        where T : FrameworkElement
    {
        if (root is T element && AutomationProperties.GetAutomationId(element) == automationId)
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

    private static TextBlock? FindByText(DependencyObject root, string text)
    {
        if (root is TextBlock element && element.Text == text)
        {
            return element;
        }

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var found = FindByText(VisualTreeHelper.GetChild(root, index), text);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static Button? FindButtonByContent(DependencyObject root, string content)
    {
        if (root is Button button && button.Content as string == content)
        {
            return button;
        }

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var found = FindButtonByContent(VisualTreeHelper.GetChild(root, index), content);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static List<T> FindAll<T>(DependencyObject root) where T : FrameworkElement
    {
        var results = new List<T>();
        if (root is T element)
        {
            results.Add(element);
        }

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            results.AddRange(FindAll<T>(VisualTreeHelper.GetChild(root, index)));
        }

        return results;
    }
}
