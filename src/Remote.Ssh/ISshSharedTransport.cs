using VelaShell.Ssh.Session;

namespace Remote.Ssh;

internal interface ISshSharedTransport
{
    SshConnection Connection { get; }

    string HostKeyFingerprint { get; }
}
