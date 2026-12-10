using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Arc = TKCode.Arc;

namespace Remote.UI.Tests;

internal static class DialogLayoutAssertions
{
    public static async Task WaitForActionsInsideAsync(
        Window window,
        Arc.DialogSurface dialog,
        params string[] actionLabels)
    {
        Assert.IsTrue(actionLabels.Length > 0);

        Arc.Button[]? settledButtons = null;
        Rect[]? settledBounds = null;
        Rect?[]? previousBounds = null;
        var stableFrames = 0;
        for (var attempt = 0;
             attempt < 100 && stableFrames < 3;
             attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            var buttons = actionLabels
                .Select(label => dialog.GetVisualDescendants()
                    .OfType<Arc.Button>()
                    .SingleOrDefault(button =>
                        button.IsEffectivelyVisible &&
                        Equals(button.Content, label)))
                .ToArray();
            if (buttons.All(button => button is not null))
            {
                var currentButtons = buttons
                    .Select(button => button!)
                    .ToArray();
                var currentBounds = currentButtons
                    .Select(button => GetWindowBounds(button, window))
                    .Prepend(GetWindowBounds(dialog, window))
                    .ToArray();
                stableFrames =
                    previousBounds is not null &&
                    previousBounds.Length == currentBounds.Length &&
                    currentBounds.Select((bounds, index) =>
                        RectEquals(previousBounds[index]!.Value, bounds))
                        .All(equal => equal)
                        ? stableFrames + 1
                        : 0;
                previousBounds = currentBounds
                    .Select(bounds => (Rect?)bounds)
                    .ToArray();
                settledButtons = currentButtons;
                settledBounds = currentBounds;
            }
            else
            {
                stableFrames = 0;
            }

            await Task.Delay(50);
        }

        Assert.IsNotNull(
            settledButtons,
            $"The dialog actions did not all appear: {string.Join(", ", actionLabels)}.");
        Assert.IsNotNull(settledBounds);
        Assert.IsTrue(
            stableFrames >= 3,
            "The dialog action geometry did not settle.");

        var dialogBounds = settledBounds[0];
        for (var index = 0; index < settledButtons.Length; index++)
        {
            var label = actionLabels[index];
            var bounds = settledBounds[index + 1];
            Assert.IsTrue(
                IsRectInside(bounds, dialogBounds),
                $"{label} action bounds {bounds} exceed {dialogBounds}.");
            AssertNotClipped(
                settledButtons[index],
                window,
                $"{label} action");
        }
    }

    private static Rect GetWindowBounds(Control control, Window window)
    {
        var origin = control.TranslatePoint(new Point(0, 0), window);
        Assert.IsNotNull(
            origin,
            $"{control.GetType().Name} is not attached to the window.");
        return new Rect(origin.Value, control.Bounds.Size);
    }

    private static bool RectEquals(Rect left, Rect right)
    {
        const double tolerance = 0.1;
        return Math.Abs(left.X - right.X) <= tolerance &&
               Math.Abs(left.Y - right.Y) <= tolerance &&
               Math.Abs(left.Width - right.Width) <= tolerance &&
               Math.Abs(left.Height - right.Height) <= tolerance;
    }

    private static bool IsRectInside(Rect inner, Rect outer)
    {
        const double tolerance = 0.5;
        return inner.Left >= outer.Left - tolerance &&
               inner.Top >= outer.Top - tolerance &&
               inner.Right <= outer.Right + tolerance &&
               inner.Bottom <= outer.Bottom + tolerance;
    }

    private static void AssertNotClipped(
        Control control,
        Window window,
        string label)
    {
        var bounds = GetWindowBounds(control, window);
        foreach (var ancestor in control.GetVisualAncestors()
                     .OfType<Control>()
                     .TakeWhile(ancestor => !ReferenceEquals(ancestor, window)))
        {
            if (!ancestor.ClipToBounds)
            {
                continue;
            }

            Assert.IsTrue(
                IsRectInside(bounds, GetWindowBounds(ancestor, window)),
                $"{label} is clipped by {ancestor.GetType().Name}.");
        }
    }
}
