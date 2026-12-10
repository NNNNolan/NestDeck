namespace Remote.Rdp.Native;

internal static class RdpCallbackContext
{
    [ThreadStatic]
    private static int _depth;

    internal static bool IsActive => _depth != 0;

    internal static Scope Enter()
    {
        _depth++;
        return new Scope();
    }

    internal readonly struct Scope : IDisposable
    {
        public void Dispose()
        {
            _depth--;
        }
    }
}
