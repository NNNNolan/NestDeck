namespace Remote.Rdp.Native;

internal sealed class NativeLibraryLifetime
{
    private readonly object _gate = new();
    private readonly Action _release;
    private int _references = 1;
    private bool _ownerReleased;

    internal NativeLibraryLifetime(Action release)
    {
        ArgumentNullException.ThrowIfNull(release);
        _release = release;
    }

    internal Lease Acquire()
    {
        lock (_gate)
        {
            if (_ownerReleased)
            {
                throw new ObjectDisposedException(nameof(NativeLibraryLifetime));
            }

            checked
            {
                _references++;
            }

            return new Lease(this);
        }
    }

    internal void ReleaseOwner()
    {
        Action? release;
        lock (_gate)
        {
            if (_ownerReleased)
            {
                return;
            }

            _ownerReleased = true;
            release = ReleaseReferenceLocked();
        }

        release?.Invoke();
    }

    private void ReleaseLease()
    {
        Action? release;
        lock (_gate)
        {
            release = ReleaseReferenceLocked();
        }

        release?.Invoke();
    }

    private Action? ReleaseReferenceLocked()
    {
        if (_references == 0)
        {
            return null;
        }

        _references--;
        return _references == 0 ? _release : null;
    }

    internal sealed class Lease : IDisposable
    {
        private NativeLibraryLifetime? _owner;

        internal Lease(NativeLibraryLifetime owner)
        {
            _owner = owner;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?.ReleaseLease();
        }
    }
}
