using NestDeck.Protocols.Ssh.Session;

namespace NestDeck.Ssh;

internal interface ISshSharedTransport
{
    SshConnection Connection { get; }

    string HostKeyFingerprint { get; }
}
