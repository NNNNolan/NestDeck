namespace NestDeck.Core.Security;

public sealed record OutboundSafetyResult(bool CanSend, string? BlockReason)
{
    public static OutboundSafetyResult Allow { get; } = new(true, null);

    public static OutboundSafetyResult Block(string reason) => new(false, reason);
}

public interface IOutboundTextValidator
{
    OutboundSafetyResult Validate(string text);
}
