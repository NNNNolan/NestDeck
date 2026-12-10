using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Remote.UI;

public abstract class LocalizedObservableObject : ObservableObject
{
    private const int MinimumPruneThreshold = 64;
    private static readonly object Gate = new();
    private static readonly List<WeakReference<LocalizedObservableObject>>
        Instances = [];
    private static int _pruneThreshold = MinimumPruneThreshold;

    protected LocalizedObservableObject()
    {
        lock (Gate)
        {
            PruneIfNeeded();
            Instances.Add(new WeakReference<LocalizedObservableObject>(this));
        }
    }

    internal static void RefreshLocalization()
    {
        LocalizedObservableObject[] instances;
        lock (Gate)
        {
            PruneDeadInstances();
            var alive = new List<LocalizedObservableObject>(
                Instances.Count);
            foreach (var reference in Instances)
            {
                if (reference.TryGetTarget(out var instance))
                {
                    alive.Add(instance);
                }
            }

            _pruneThreshold = NextPruneThreshold();
            instances = alive.ToArray();
        }

        foreach (var instance in instances)
        {
            instance.RefreshLocalizedProperties();
        }
    }

    protected virtual void RefreshLocalizedProperties()
    {
        OnPropertyChanged(new PropertyChangedEventArgs(string.Empty));
    }

    private static void PruneIfNeeded()
    {
        if (Instances.Count < _pruneThreshold)
        {
            return;
        }

        PruneDeadInstances();
        _pruneThreshold = NextPruneThreshold();
    }

    private static void PruneDeadInstances()
    {
        Instances.RemoveAll(reference => !reference.TryGetTarget(out _));
    }

    private static int NextPruneThreshold()
    {
        return Math.Max(
            MinimumPruneThreshold,
            Instances.Count * 2);
    }
}
