namespace NestDeck.Core.AI;

public sealed record PublicDescriptionSourceId
{
    public PublicDescriptionSourceId(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Length > 200 ||
            value.Any(character => char.IsWhiteSpace(character) || char.IsControl(character)) ||
            value.Any(character => character is '/' or '\\' or '?' or '#'))
        {
            throw new ArgumentException("Invalid public description source identifier.", nameof(value));
        }

        Value = value;
    }

    public string Value { get; }

    public override string ToString() => Value;
}

public sealed record PublicDescription(PublicDescriptionSourceId SourceId, string EnglishText)
{
    public const int MaximumTextLength = 500;

    public string EnglishText { get; } = Validate(EnglishText);

    private static string Validate(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (text.Length > MaximumTextLength || text.Any(char.IsControl))
        {
            throw new ArgumentException("Public description is invalid.", nameof(text));
        }

        return text;
    }
}

public interface IPublicDescriptionCatalog
{
    ValueTask<PublicDescription?> ResolveAsync(
        PublicDescriptionSourceId sourceId,
        CancellationToken cancellationToken);
}

public sealed class TranslationException : Exception
{
    public TranslationException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

public interface IPublicDescriptionTranslator
{
    ValueTask<string> TranslateToSimplifiedChineseAsync(
        PublicDescriptionSourceId sourceId,
        CancellationToken cancellationToken);
}
