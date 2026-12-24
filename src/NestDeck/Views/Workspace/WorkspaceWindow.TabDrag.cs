using Avalonia;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using NestDeck.ViewModels.Sessions;
using TKCode.Arc.Gestures;
using TKCode.Arc.Motion;
using Arc = TKCode.Arc;

namespace NestDeck.Views.Workspace;

public partial class WorkspaceWindow
{
    private static readonly MotionSpec TabSlide = MotionSpec.Spring(SpringSpec.FromVisual(0.14, 0));
    private readonly DragTracker _tabDrag;
    private TabDragPreview? _tabPreview;

    private DragTracker TrackTabDrag()
    {
        var drag = new DragTracker(SessionTabs, new DragOptions
        {
            Axis = DragAxis.Horizontal,
            HandledEventsToo = true,
        })
        {
            CanBegin = e => e.Pointer.Type == PointerType.Mouse && SessionTabs.ItemCount > 1 &&
                e.Source is Visual source && source.FindAncestorOfType<Avalonia.Controls.Button>(true) is null &&
                source.FindAncestorOfType<Arc.TabItem>(true) is not null,
        };
        drag.Started += (_, _) =>
        {
            if (SessionTabs.ItemCount > 1 && SessionTabs.ContainerFromIndex(SessionTabs.SelectedIndex) is Arc.TabItem selected)
            {
                _tabPreview = new TabDragPreview(SessionTabs, selected);
            }
        };
        drag.Moved += (_, e) => _tabPreview?.Move(e.Offset.X);
        drag.Completed += (_, _) => FinishTabDrag(commit: true);
        drag.Cancelled += (_, _) => FinishTabDrag(commit: false);
        SessionTabs.Items.CollectionChanged += CancelOnTabChange;
        SessionTabs.SelectionChanged += CancelOnTabChange;
        return drag;

        void CancelOnTabChange(object? sender, EventArgs e)
        {
            if (_tabPreview is not null)
            {
                drag.Cancel();
            }
        }
    }

    private async void FinishTabDrag(bool commit)
    {
        using var preview = _tabPreview;
        _tabPreview = null;
        if (preview is null)
        {
            return;
        }

        // Moving a neighbour replaces its container. Carry its on-screen position across that layout pass.
        var positions = preview.TakePositions();
        if (commit && preview.Dragged.DataContext is SessionTabViewModel session)
        {
            using var pause = SessionTabs.SetValue(ArcMotion.LevelProperty, ArcMotionLevel.Off, BindingPriority.Animation);
            _viewModel.MoveTab(session, preview.Destination);
            SessionTabs.UpdateLayout();
        }

        var slides = new List<Task>();
        foreach (var (item, x) in positions)
        {
            if (item is not null && SessionTabs.ContainerFromItem(item) is Arc.TabItem tab && x != tab.Bounds.X)
            {
                var offset = preview.OffsetFor(tab);
                offset.Jump(x - tab.Bounds.X);
                slides.Add(offset.AnimateTo(0, TabSlide));
            }
        }
        await Task.WhenAll(slides);
    }

    private sealed class TabDragPreview : IDisposable
    {
        private readonly Arc.Tabs _tabs;
        private readonly Arc.TabItem[] _items;
        private readonly Arc.Primitives.GlidingIndicator? _indicator;
        private readonly double _startOffset;
        private readonly Dictionary<Arc.TabItem, MotionValue<double>> _offsets = [];
        private readonly List<IDisposable?> _overrides = [];

        public TabDragPreview(Arc.Tabs tabs, Arc.TabItem dragged)
        {
            _tabs = tabs;
            Dragged = dragged;
            _startOffset = dragged.RenderTransform?.Value.M31 ?? 0;
            _items = tabs.GetRealizedContainers().Cast<Arc.TabItem>().ToArray();
            // Arc draws its shared selection behind all tabs. Keep the fill on the moving card instead.
            _indicator = tabs.GetVisualDescendants().OfType<Arc.Primitives.GlidingIndicator>()
                .FirstOrDefault(control => control.Name == Arc.Tabs.SelectionPillPart);
            _overrides.Add(_indicator?.SetValue(OpacityProperty, 0d, BindingPriority.Animation));
            _overrides.Add(dragged.SetValue(BackgroundProperty, tabs.SelectedItemBackground, BindingPriority.Animation));
            _overrides.Add(dragged.SetValue(ZIndexProperty, 1, BindingPriority.Animation));
        }

        public Arc.TabItem Dragged { get; }
        public int Destination { get; private set; }

        public void Move(double dx)
        {
            // Compare the moving edges with the original slots, even while neighbours are still sliding.
            var bounds = Dragged.Bounds;
            var offset = Math.Clamp(_startOffset + dx, _items[0].Bounds.Left - bounds.Left, _items[^1].Bounds.Right - bounds.Right);
            OffsetFor(Dragged).Jump(offset);
            var spacing = _items[1].Bounds.Left - _items[0].Bounds.Right;
            Destination = _tabs.SelectedIndex;
            foreach (var tab in _items)
            {
                if (tab == Dragged)
                {
                    continue;
                }

                var before = tab.Bounds.Left < bounds.Left;
                var crossed = before
                    ? bounds.Left + offset < tab.Bounds.Center.X
                    : bounds.Right + offset > tab.Bounds.Center.X;
                if (!crossed && !_offsets.ContainsKey(tab))
                {
                    continue;
                }

                var direction = crossed ? (before ? 1 : -1) : 0;
                Destination -= direction;
                var target = direction * (bounds.Width + spacing);
                var motion = OffsetFor(tab);
                if (motion.Target != target)
                {
                    _ = motion.AnimateTo(target, TabSlide);
                }
            }
        }

        public MotionValue<double> OffsetFor(Arc.TabItem tab)
        {
            if (_offsets.TryGetValue(tab, out var motion))
            {
                return motion;
            }

            var transform = new TranslateTransform();
            _overrides.Add(tab.SetValue(RenderTransformProperty, transform, BindingPriority.Animation));
            motion = new MotionValue<double>(_tabs, 0, MotionVectors.Double);
            motion.Changed += value => transform.X = value;
            _offsets.Add(tab, motion);
            _overrides.Add(motion);
            return motion;
        }

        public (object? Item, double X)[] TakePositions()
        {
            var positions = _offsets.Select(pair => (pair.Key.DataContext, pair.Key.Bounds.Left + pair.Value.Value))
                .ToArray();
            foreach (var motion in _offsets.Values)
            {
                motion.Jump(0);
            }
            return positions;
        }

        public void Dispose()
        {
            foreach (var property in _overrides)
            {
                property?.Dispose();
            }

            // Arc measures the shared selection against the current, transformed tab bounds.
            (_indicator?.GetVisualParent() as Avalonia.Controls.Control)?.InvalidateArrange();
        }
    }
}
