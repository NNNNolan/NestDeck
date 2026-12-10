using System.ComponentModel;
using Avalonia;
using Avalonia.VisualTree;

namespace Remote.UI.Views;

internal readonly struct ViewActivationToken
{
    private readonly ViewActivationTracker? _tracker;
    private readonly long _version;

    internal ViewActivationToken(
        ViewActivationTracker tracker,
        long version)
    {
        _tracker = tracker;
        _version = version;
    }

    public bool IsCurrent =>
        _tracker?.IsCurrent(_version) == true;
}

internal sealed class ViewActivationTracker : IDisposable
{
    private readonly Visual _view;
    private readonly List<Visual> _visibilityAncestors = [];
    private long _version;
    private bool _attached;
    private bool _disposed;

    internal ViewActivationTracker(Visual view)
    {
        _view = view ?? throw new ArgumentNullException(nameof(view));
        _view.AttachedToVisualTree += OnAttachedToVisualTree;
        _view.DetachedFromVisualTree += OnDetachedFromVisualTree;
    }

    internal ViewActivationToken Capture()
    {
        return new ViewActivationToken(
            this,
            Volatile.Read(ref _version));
    }

    internal bool IsCurrent(long version)
    {
        return !_disposed &&
               _attached &&
               _view.IsEffectivelyVisible &&
               version == Volatile.Read(ref _version);
    }

    internal bool IsCurrent(ViewActivationToken token)
    {
        return token.IsCurrent;
    }

    internal void Invalidate()
    {
        Interlocked.Increment(ref _version);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Invalidate();
        _view.AttachedToVisualTree -= OnAttachedToVisualTree;
        _view.DetachedFromVisualTree -= OnDetachedFromVisualTree;
        Detach();
    }

    private void OnAttachedToVisualTree(
        object? sender,
        VisualTreeAttachmentEventArgs e)
    {
        Attach();
        Invalidate();
    }

    private void OnDetachedFromVisualTree(
        object? sender,
        VisualTreeAttachmentEventArgs e)
    {
        Invalidate();
        Detach();
    }

    private void Attach()
    {
        if (_attached || _disposed)
        {
            return;
        }

        _attached = true;
        _view.PropertyChanged += OnVisibilityPropertyChanged;
        foreach (var ancestor in _view.GetVisualAncestors())
        {
            ancestor.PropertyChanged += OnVisibilityPropertyChanged;
            _visibilityAncestors.Add(ancestor);
        }
    }

    private void Detach()
    {
        if (!_attached)
        {
            return;
        }

        _attached = false;
        _view.PropertyChanged -= OnVisibilityPropertyChanged;
        foreach (var ancestor in _visibilityAncestors)
        {
            ancestor.PropertyChanged -= OnVisibilityPropertyChanged;
        }

        _visibilityAncestors.Clear();
    }

    private void OnVisibilityPropertyChanged(
        object? sender,
        AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.IsVisibleProperty)
        {
            Invalidate();
        }
    }
}
