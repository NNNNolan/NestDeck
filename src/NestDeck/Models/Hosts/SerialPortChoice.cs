using NestDeck.Core.Connections;

namespace NestDeck.Models.Hosts;

public sealed class SerialPortChoice
{
    public SerialPortChoice(SerialPortInfo port)
    {
        PortName = port.PortName;
        Label = port.Label;
    }

    public string PortName { get; }

    public string Label { get; }

    public override string ToString() => Label;
}
