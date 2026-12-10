[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$env:MSBUILDDISABLENODEREUSE = '1'
$archive = Join-Path $PSScriptRoot 'sshnet-2026.0.1.zip'
$expectedHash = '5BD48C6E9AF02831156D90777645513A54B580C647EA72C9A53F3253EFA96482'
if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -cne $expectedHash) {
    throw 'The pinned SSH.NET source archive failed SHA-256 verification.'
}

$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$build = Join-Path $root "artifacts/verify/sshnet-pack/$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $build | Out-Null
Expand-Archive -LiteralPath $archive -DestinationPath $build
$source = Join-Path $build 'SSH.NET-2026.0.1'
$project = Join-Path $source 'src/Renci.SshNet'
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Remote.SSH.NET.csproj.in') -Destination (Join-Path $project 'Remote.SSH.NET.csproj')

function Edit-SourceFile([string]$Name, [string]$Before, [string]$After) {
    $path = Join-Path $project $Name
    $contents = [IO.File]::ReadAllText($path).Replace("`r`n", "`n")
    if ($contents.IndexOf($Before, [StringComparison]::Ordinal) -lt 0 -or
        $contents.IndexOf($Before, [StringComparison]::Ordinal) -ne $contents.LastIndexOf($Before, [StringComparison]::Ordinal)) {
        throw "Cannot apply the pinned SSH.NET change to $Name."
    }
    [IO.File]::WriteAllText($path, $contents.Replace($Before, $After, [StringComparison]::Ordinal))
}

$oldTerminalConstructor = @'
        /// <exception cref="SshException">The request to start a shell was not accepted by the server.</exception>
        internal ShellStream(ISession session, string terminalName, uint columns, uint rows, uint width, uint height, IDictionary<TerminalModes, uint> terminalModeValues, int bufferSize)
'@
$newTerminalConstructor = @'
        /// <exception cref="SshException">The request to start a shell or command was not accepted by the server.</exception>
        /// <param name="command">The command to start, or null to start the default shell.</param>
        internal ShellStream(ISession session, string terminalName, uint columns, uint rows, uint width, uint height, IDictionary<TerminalModes, uint> terminalModeValues, int bufferSize, string? command = null)
'@
Edit-SourceFile 'ShellStream.cs' $oldTerminalConstructor $newTerminalConstructor

$shellRequest = @'
                if (!_channel.SendPseudoTerminalRequest(terminalName, columns, rows, width, height, terminalModeValues))
                {
                    throw new SshException("The pseudo-terminal request was not accepted by the server. Consult the server log for more information.");
                }

                if (!_channel.SendShellRequest())
                {
                    throw new SshException("The request to start a shell was not accepted by the server. Consult the server log for more information.");
                }
'@
$startRequest = @'
                if (!_channel.SendPseudoTerminalRequest(terminalName, columns, rows, width, height, terminalModeValues))
                {
                    throw new SshException("The pseudo-terminal request was not accepted by the server. Consult the server log for more information.");
                }

                var started = command is null ? _channel.SendShellRequest() : _channel.SendExecRequest(command);
                if (!started)
                {
                    throw new SshException(command is null
                        ? "The request to start a shell was not accepted by the server. Consult the server log for more information."
                        : "The request to start a command with a terminal was not accepted by the server.");
                }
'@
Edit-SourceFile 'ShellStream.cs' $shellRequest $startRequest

$nextMethod = '        /// <inheritdoc />' + "`n" + '        public ShellStream CreateShellStreamNoTerminal(int bufferSize = -1)'
$execMethod = @'
        /// <summary>Starts a command in a new interactive terminal on this SSH connection.</summary>
        public ShellStream CreateCommandShellStream(string command, string terminalName, uint columns, uint rows, uint width, uint height, int bufferSize)
        {
            ArgumentException.ThrowIfNullOrEmpty(command);
            EnsureSessionIsOpen();
            return new ShellStream(Session!, terminalName, columns, rows, width, height, new Dictionary<TerminalModes, uint>(), bufferSize, command);
        }

        /// <summary>Opens an SFTP subsystem on this authenticated connection.</summary>
        public SftpClient OpenSftpSubsystem(int operationTimeout)
        {
            EnsureSessionIsOpen();
            return new SftpClient(ConnectionInfo, Session!, ServiceFactory, operationTimeout);
        }

'@
Edit-SourceFile 'SshClient.cs' $nextMethod ($execMethod + "`n" + $nextMethod)
Edit-SourceFile 'SftpClient.cs' '        private ISftpSession? _sftpSession;' ('        private readonly ISession? _borrowedSession;' + "`n" + '        private ISftpSession? _sftpSession;')
Edit-SourceFile 'SftpClient.cs' 'return base.IsConnected && _sftpSession?.IsOpen == true;' 'return (_borrowedSession?.IsConnected ?? base.IsConnected) && _sftpSession?.IsOpen == true;'
Edit-SourceFile 'SftpClient.cs' 'ServiceFactory.CreateSftpSession(Session,' 'ServiceFactory.CreateSftpSession(_borrowedSession ?? Session,'
Edit-SourceFile 'SftpClient.cs' '        #endregion Constructors' @'
        internal SftpClient(ConnectionInfo connectionInfo, ISession session, IServiceFactory serviceFactory, int operationTimeout)
            : this(connectionInfo, ownsConnectionInfo: false, serviceFactory)
        {
            _borrowedSession = session;
            _operationTimeout = operationTimeout;
            _sftpSession = CreateAndConnectToSftpSession();
        }

        #endregion Constructors
'@
Edit-SourceFile 'Session.cs' "ThisAssembly.NuGetPackageVersion.Replace('-', '_')" '"2026.0.1"'

dotnet pack (Join-Path $project 'Remote.SSH.NET.csproj') -c Release -m:1 -nr:false -p:ImportDirectoryBuildProps=false -p:ImportDirectoryBuildTargets=false -p:ImportDirectoryPackagesProps=false -p:UseSharedCompilation=false --configfile (Join-Path $root 'NuGet.Config') -o $PSScriptRoot
if ($LASTEXITCODE -ne 0) {
    throw 'The pinned SSH.NET package build failed.'
}
