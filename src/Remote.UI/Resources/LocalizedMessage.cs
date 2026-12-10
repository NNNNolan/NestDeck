namespace Remote.UI.Resources;

public sealed class LocalizedMessage
{
    private readonly object?[] _arguments;

    public LocalizedMessage(string key, params object?[] arguments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        Key = key;
        _arguments = arguments ?? [];
    }

    public string Key { get; }

    public IReadOnlyList<object?> Arguments => _arguments;

    public string Text
    {
        get
        {
            if (_arguments.Length == 0)
            {
                return Strings.Get(Key);
            }

            var arguments = new object?[_arguments.Length];
            for (var index = 0; index < _arguments.Length; index++)
            {
                arguments[index] = _arguments[index] switch
                {
                    LocalizedMessage message => message.Text,
                    Func<string> factory => factory(),
                    var value => value,
                };
            }

            return string.Format(
                Strings.Culture,
                Strings.Get(Key),
                arguments);
        }
    }

    public override string ToString() => Text;
}
