using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.UI.Resources;
using Remote.UI.Styles;
using Remote.UI.Views.Sftp;
using Arc = TKCode.Arc;

namespace Remote.UI.Tests;

[TestClass]
public sealed class PathBarUiTests
{
    [TestMethod]
    public async Task ClickingBlankSpace_EntersEditingAndSelectsPath()
    {
        await RunAsync((window, bar, _) =>
        {
            var breadcrumb = bar.Breadcrumb;
            Click(
                window,
                breadcrumb.TranslatePoint(
                    new Point(
                        Math.Max(0, breadcrumb.Bounds.Width - 12),
                        breadcrumb.Bounds.Height / 2),
                    window)!.Value);

            Assert.IsTrue(bar.IsEditing);
            Assert.IsTrue(bar.Editor.IsVisible);
            Assert.IsFalse(breadcrumb.IsVisible);
            Assert.AreEqual("/srv/app", bar.Editor.Text);
            Assert.AreEqual(0, bar.Editor.SelectionStart);
            Assert.AreEqual(
                "/srv/app".Length,
                bar.Editor.SelectionEnd);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task AncestorClick_NavigatesWithoutEnteringEdit()
    {
        await RunAsync((_, bar, _) =>
        {
            var navigated = new List<string>();
            bar.NavigateAsync = path =>
            {
                navigated.Add(path);
                return Task.FromResult(true);
            };
            var ancestor = (Arc.BreadcrumbItem)bar.Breadcrumb.Items[0];

            bar.Breadcrumb.RaiseEvent(
                new Arc.BreadcrumbItemClickEventArgs(
                    Arc.Breadcrumb.ItemClickEvent,
                    ancestor,
                    0)
                {
                    Source = bar.Breadcrumb,
                });

            CollectionAssert.AreEqual(
                new[] { "/" },
                navigated);
            Assert.IsFalse(bar.IsEditing);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task EnterSuccess_CommitsAndClosesEditor()
    {
        await RunAsync((window, bar, _) =>
        {
            var navigated = string.Empty;
            bar.NavigateAsync = path =>
            {
                navigated = path;
                return Task.FromResult(true);
            };
            bar.BeginEdit();
            bar.Editor.Text = "/var/log";

            Press(window, Key.Enter, PhysicalKey.Enter);

            Assert.AreEqual("/var/log", navigated);
            Assert.IsFalse(bar.IsEditing);
            Assert.IsFalse(bar.Editor.IsVisible);
            Assert.IsTrue(bar.Breadcrumb.IsVisible);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task EnterFailure_KeepsEditorAndText()
    {
        await RunAsync((window, bar, _) =>
        {
            bar.NavigateAsync = _ => Task.FromResult(false);
            bar.BeginEdit();
            bar.Editor.Text = "/missing";

            Press(window, Key.Enter, PhysicalKey.Enter);

            Assert.IsTrue(bar.IsEditing);
            Assert.IsTrue(bar.Editor.IsVisible);
            Assert.AreEqual("/missing", bar.Editor.Text);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task Escape_CancelsAndRestoresBreadcrumb()
    {
        await RunAsync((window, bar, _) =>
        {
            bar.BeginEdit();
            Assert.IsTrue(bar.IsEditing);

            Press(window, Key.Escape, PhysicalKey.Escape);

            Assert.IsFalse(bar.IsEditing);
            Assert.IsFalse(bar.Editor.IsVisible);
            Assert.IsTrue(bar.Breadcrumb.IsVisible);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task FocusLoss_CancelsEditing()
    {
        await RunAsync((_, bar, other) =>
        {
            bar.BeginEdit();
            Assert.IsTrue(bar.Editor.IsFocused);

            Assert.IsTrue(other.Focus());
            Dispatcher.UIThread.RunJobs();

            Assert.IsFalse(bar.IsEditing);
            Assert.IsTrue(bar.Breadcrumb.IsVisible);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task CurrentCrumbDoubleClick_EntersEditing()
    {
        await RunAsync((window, bar, _) =>
        {
            var current = bar.Breadcrumb
                .GetVisualDescendants()
                .OfType<Arc.BreadcrumbItem>()
                .Where(item => item.IsEffectivelyVisible)
                .Last();
            var point = current.TranslatePoint(
                new Point(
                    current.Bounds.Width / 2,
                    current.Bounds.Height / 2),
                window)!.Value;

            Click(window, point);
            Click(window, point);

            Assert.IsTrue(bar.IsEditing);
            Assert.AreEqual("/srv/app", bar.Editor.Text);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task LongPath_KeepsFullTextAndNavigatesFromNativeOverflow()
    {
        const string path =
            "/srv/workspace/platform/api-gateway/releases/2026-12";
        await RunAsync(
            (_, bar, _) =>
            {
                Assert.AreEqual(
                    path,
                    ToolTip.GetTip(bar.Breadcrumb));
                bar.BeginEdit();
                Assert.AreEqual(path, bar.Editor.Text);
                bar.CancelEdit();

                var navigated = new List<string>();
                bar.NavigateAsync = target =>
                {
                    navigated.Add(target);
                    return Task.FromResult(true);
                };
                bar.Breadcrumb.OpenOverflow();
                Dispatcher.UIThread.RunJobs();

                var overflowList = typeof(Arc.Breadcrumb)
                    .GetField(
                        "_overflowList",
                        System.Reflection.BindingFlags.Instance |
                        System.Reflection.BindingFlags.NonPublic)
                    ?.GetValue(bar.Breadcrumb) as StackPanel;
                Assert.IsNotNull(
                    overflowList,
                    "The native breadcrumb overflow did not open.");
                var platform = overflowList.Children
                    .OfType<Button>()
                    .Single(entry => Equals(entry.Content, "platform"));
                platform.RaiseEvent(
                    new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                CollectionAssert.AreEqual(
                    new[] { "/srv/workspace/platform" },
                    navigated);
                return Task.CompletedTask;
            },
            path,
            ItemsFor(path));
    }

    [TestMethod]
    public async Task SetPath_FromAnotherSourceClosesEditor()
    {
        await RunAsync((_, bar, _) =>
        {
            bar.BeginEdit();

            bar.SetPath("/var", Items(), new object());

            Assert.IsFalse(bar.IsEditing);
            Assert.AreEqual("/var", bar.CurrentPath);
            Assert.IsTrue(bar.Breadcrumb.IsVisible);
            return Task.CompletedTask;
        });
    }

    [TestMethod]
    public async Task Enter_RunsOnlyOnceWhilePending()
    {
        await RunAsync(async (window, bar, _) =>
        {
            var pending = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            bar.NavigateAsync = _ =>
            {
                calls++;
                return pending.Task;
            };
            bar.BeginEdit();
            bar.Editor.Text = "/pending";

            Press(window, Key.Enter, PhysicalKey.Enter);
            Press(window, Key.Enter, PhysicalKey.Enter);

            Assert.AreEqual(1, calls);
            pending.SetResult(true);
            await Task.Delay(10);
            Dispatcher.UIThread.RunJobs();
            Assert.IsFalse(bar.IsEditing);
        });
    }

    private static async Task RunAsync(
        Func<Window, PathBar, Button, Task> action,
        string currentPath = "/srv/app",
        Arc.BreadcrumbItem[]? items = null)
    {
        await UiTestRunner.RunAsync(async () =>
        {
            UseTestTheme();
            var bar = new PathBar
            {
                Height = 28,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            };
            bar.SetPath(
                currentPath,
                items ?? Items(),
                new object());
            var other = new Button
            {
                Content = "Other",
                Width = 80,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            };
            var root = new Grid
            {
                RowDefinitions = new RowDefinitions("*,Auto"),
            };
            root.Children.Add(bar);
            Grid.SetRow(bar, 0);
            root.Children.Add(other);
            Grid.SetRow(other, 1);
            var window = new Window
            {
                Width = 600,
                Height = 100,
                Content = root,
            };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                await action(window, bar, other);
                Dispatcher.UIThread.RunJobs();
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    private static Arc.BreadcrumbItem[] Items()
    {
        return ItemsFor("/srv/app");
    }

    private static Arc.BreadcrumbItem[] ItemsFor(string path)
    {
        var items = new List<Arc.BreadcrumbItem>
        {
            new()
            {
                Content = "/",
                Tag = "/",
            },
        };
        var currentPath = string.Empty;
        foreach (var segment in path.Split(
                     '/',
                     StringSplitOptions.RemoveEmptyEntries))
        {
            currentPath += $"/{segment}";
            items.Add(new Arc.BreadcrumbItem
            {
                Content = segment,
                Tag = currentPath,
            });
        }

        return items.ToArray();
    }

    private static void Click(Window window, Point point)
    {
        window.MouseDown(
            point,
            MouseButton.Left,
            RawInputModifiers.None);
        window.MouseUp(
            point,
            MouseButton.Left,
            RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Press(
        Window window,
        Key key,
        PhysicalKey physicalKey)
    {
        window.KeyPress(
            key,
            RawInputModifiers.None,
            physicalKey,
            string.Empty);
        window.KeyRelease(
            key,
            RawInputModifiers.None,
            physicalKey,
            string.Empty);
        Dispatcher.UIThread.RunJobs();
    }

    private static void UseTestTheme()
    {
        Strings.UseCulture(CultureInfo.GetCultureInfo("en"));
        Palette.Apply(dark: false);
    }
}
