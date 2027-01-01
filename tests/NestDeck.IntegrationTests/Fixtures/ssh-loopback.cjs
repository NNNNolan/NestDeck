'use strict';

const crypto = require('crypto');
const net = require('net');
const { constants: fsConstants, readFileSync } = require('fs');

const modulePath = process.env.REMOTE_SSH2_MODULE;
if (!modulePath) {
  failStart('REMOTE_SSH2_MODULE is required.');
}

let ssh2;
try {
  ssh2 = require(modulePath);
} catch (error) {
  failStart('Unable to load the ssh2 fixture module.');
}

const { Server, utils } = ssh2;
const { STATUS_CODE, OPEN_MODE } = utils.sftp;
const testUsername = 'remote-fixture';
const testPassword = crypto.randomBytes(32).toString('base64url');
const expectedClientKey = loadExpectedClientKey();
const clients = new Set();
const terminalSessions = new Set();
const sftpStreams = new Set();
const closedPtyIds = new Set();
let currentHostKey = createHostKey();
let server;
let listeningPort;
let authenticationAttempts = 0;
let acceptedAuthentications = 0;
let publicKeyAttemptCount = 0;
let publicKeyMismatchCount = 0;
let publicKeySignatureFailureCount = 0;
let acceptedPublicKeySignatureCount = 0;
let connectionCount = 0;
let negotiatedKex = [];
let ptyCount = 0;
let activePtyCount = 0;
let ptyRequestCount = 0;
let sftpAttemptCount = 0;
let acceptedSftpCount = 0;
let activeSftpCount = 0;
let peakPendingWrites = 0;
let execCount = 0;
let activeExecCount = 0;
let execMode = 'normal';
let completionProbeCount = 0;
let completionShellCount = 0;
let completionShellDelayMs = 0;
let shuttingDown = false;
let controlBuffer = '';
let controlQueue = Promise.resolve();
const rejectSftp = process.env.REMOTE_SFTP_MODE === 'reject';
const applySftpSetStat = process.env.REMOTE_SFTP_SETSTAT_MODE === 'apply';
const completionShellMode = process.env.REMOTE_COMPLETION_SHELL;
const fixtureTimestamp = Math.floor(Date.UTC(2026, 0, 1) / 1000);
const largeExecOutput = Buffer.alloc((1024 * 1024) + 32, 0x78);
const syntheticShellCommand =
  "cd -- '/workspace/team'\\''s files' || exit 1; remote-shell-command";
const guardedDirectoryFailureCommand =
  "cd -- '/workspace/missing' || exit 1; " +
  'remote-shell-command; remote-shell-must-not-run || remote-shell-fallback';
const dockerListCommand = "LC_ALL=C docker ps --all --no-trunc --format '{\"Id\":{{json .ID}},\"Name\":{{json .Names}},\"State\":{{json .State}},\"Image\":{{json .Image}},\"Ports\":{{json .Ports}}}'";
const dockerWebContainerId = '0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef';
const dockerBatchContainerId = 'fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210';
const dockerInspectFormat = '{"Id":{{json .Id}},"User":{{json .Config.User}},"RestartCount":{{json .RestartCount}},"WorkingDirectory":{{json .Config.WorkingDir}},"Mounts":[{{range $index, $mount := .Mounts}}{{if $index}},{{end}}{"Name":{{with index $mount "Name"}}{{json .}}{{else}}{{json ""}}{{end}},"Destination":{{json $mount.Destination}}}{{end}}]}';
const dockerWebInspectCommand = `LC_ALL=C docker inspect --type container --format '${dockerInspectFormat}' ${dockerWebContainerId}`;
const dockerWebLogsCommand = `LC_ALL=C docker logs --timestamps --tail 200 ${dockerWebContainerId}`;
const dockerLifecycleCommand = /^LC_ALL=C docker (start|stop|restart|rm) ([0-9a-f]{64})$/;
const dockerProbeCommand = 'LC_ALL=C docker ps --quiet > /dev/null && LC_ALL=C docker --version';
const podmanProbeCommand = 'LC_ALL=C podman ps --quiet > /dev/null && LC_ALL=C podman --version';
const podmanInspectCommand = dockerWebInspectCommand.replace('docker', 'podman')
  .replace('json .Id', 'json .ID').replace('index $mount "Name"', '$mount.Name');
const dockerContainers = new Map([
  [
    dockerWebContainerId,
    {
      name: 'web',
      state: 'running',
      image: 'nginx:1.27',
      ports: '0.0.0.0:8080->80/tcp',
    },
  ],
  [
    dockerBatchContainerId,
    {
      name: 'batch',
      state: 'exited',
      image: 'alpine:3.20',
      ports: '',
    },
  ],
]);
let dockerActionGate = null;
let releaseDockerActionGate = null;
const fixtureFileContents = new Map([
  ['/root.txt', Buffer.from('hello remote', 'utf8')],
  ['/readonly/alpha.txt', Buffer.from('hello remote', 'utf8')],
  ['/downloads/alpha.txt', Buffer.from('hello remote', 'utf8')],
  ['/permissions/mode.txt', Buffer.from('permission', 'utf8')],
]);

function failStart(message) {
  process.stderr.write(`${message}\n`);
  process.exit(1);
}

function loadExpectedClientKey() {
  const keyPath = process.env.REMOTE_SSH_CLIENT_KEY;
  if (!keyPath) {
    return null;
  }

  try {
    const key = utils.parseKey(readFileSync(keyPath));
    if (key instanceof Error || !key.isPrivateKey()) {
      failStart('The SSH fixture test client key is invalid.');
    }

    return {
      key,
      publicBlob: key.getPublicSSH(),
    };
  } catch {
    failStart('The SSH fixture could not load the test client key.');
  }
}

function createHostKey() {
  // ssh2 1.17 can truncate an Ed25519 public key that starts with a zero byte.
  const maxAttempts = 8;
  for (let attempt = 0; attempt < maxAttempts; attempt += 1) {
    const pair = utils.generateKeyPairSync('ed25519');
    const publicKey = utils.parseKey(pair.private);
    if (publicKey instanceof Error || typeof publicKey.getPublicSSH !== 'function') {
      continue;
    }

    const digest = crypto
      .createHash('sha256')
      .update(publicKey.getPublicSSH())
      .digest('base64')
      .replace(/=+$/, '');
    return {
      privateKey: pair.private,
      fingerprint: `SHA256:${digest}`,
    };
  }

  throw new Error('Unable to generate a valid Ed25519 host key.');
}

function sameSecret(left, right) {
  const leftBytes = Buffer.from(String(left ?? ''));
  const rightBytes = Buffer.from(String(right ?? ''));
  return leftBytes.length === rightBytes.length &&
    crypto.timingSafeEqual(leftBytes, rightBytes);
}

function writeOutput(state, text) {
  if (state.ended) {
    return;
  }

  if (state.stream) {
    state.stream.write(text);
  } else {
    state.pendingOutput.push(text);
  }
}

function normalizeDirectory(currentDirectory, argument) {
  const segments = argument.startsWith('/')
    ? []
    : currentDirectory.split('/').filter(Boolean);
  for (const segment of argument.split('/')) {
    if (!segment || segment === '.') {
      continue;
    }

    if (segment === '..') {
      segments.pop();
    } else {
      segments.push(segment);
    }
  }

  return `/${segments.join('/')}`;
}

function handleTerminalLine(state, line) {
  if (line === 'pwd') {
    writeOutput(state, `${state.directory}\r\n`);
    return;
  }

  if (line === 'cd' || line.startsWith('cd ')) {
    state.directory = normalizeDirectory(state.directory, line.slice(3));
    return;
  }

  if (line === 'echo' || line.startsWith('echo ')) {
    writeOutput(state, `${line.slice(5)}\r\n`);
    return;
  }

  if (line === 'exit' || line === 'exit 0') {
    state.ended = true;
    if (state.stream) {
      state.stream.write('exit 0\r\n');
      state.stream.exit(0);
      state.stream.end();
      state.stream = null;
    }

    return;
  }

  writeOutput(state, 'remote-fixture: unsupported command\r\n');
}

function handleTerminalData(state, chunk) {
  if (state.ended) {
    return;
  }

  state.input += chunk;
  let lineFeed;
  while ((lineFeed = state.input.indexOf('\n')) >= 0) {
    const line = state.input.slice(0, lineFeed).replace(/\r$/, '');
    state.input = state.input.slice(lineFeed + 1);
    handleTerminalLine(state, line);
    if (state.ended) {
      return;
    }
  }
}

function normalExecOutput(command) {
  if (command === dockerWebInspectCommand) {
    return `{"Id":"${dockerWebContainerId}","User":"www-data","RestartCount":2,"WorkingDirectory":"/etc/nginx","Mounts":[{"Name":"","Destination":"/etc/hosts"},{"Name":"web-cache","Destination":"/var/cache/nginx"}]}`;
  }

  if (command === dockerWebLogsCommand) {
    return '\u001b[32mready\u001b[0m\r\n2026-01-01T00:00:01Z web listening\r\n';
  }

  switch (command) {
    case 'uname -srm':
      return 'Linux 6.6.87.2-microsoft-standard-WSL2 x86_64\n';
    case 'cat /proc/uptime':
      return '3.68 9.50\n';
    case 'cat /proc/loadavg':
      return '0.00 0.00 0.00 3/228 324\n';
    case 'cat /proc/stat':
      return [
        'cpu  178 0 223 950 71 0 46 0 0 0',
        'cpu0 44 0 55 237 17 0 11 0 0 0',
        'cpu1 45 0 56 238 18 0 12 0 0 0',
        'cpu2 44 0 56 238 18 0 11 0 0 0',
        'cpu3 45 0 56 237 18 0 12 0 0 0',
        'intr 12345 0 0 0',
        'ctxt 45678',
        'btime 1764547200',
        'processes 789',
        'procs_running 2',
        'procs_blocked 0',
        '',
      ].join('\n');
    case 'cat /proc/meminfo':
      return [
        'MemTotal:        8135220 kB',
        'MemFree:         1823420 kB',
        'MemAvailable:    7490288 kB',
        'Buffers:           62340 kB',
        'Cached:          2910000 kB',
        'SwapCached:            0 kB',
        'SwapTotal:       2097152 kB',
        'SwapFree:        2097152 kB',
        '',
      ].join('\n');
    case 'LC_ALL=C ps -eo pid=,comm=,%cpu=,rss=':
      return [
        '      1 init           0.0  1024',
        '    128 node           1.7 42816',
        '    241 bash           0.1  3072',
        '    517 remote-worker  4.2 19456',
        '    702 sleep          0.0   896',
        '',
      ].join('\n');
    case 'cat /proc/net/dev':
      return [
        'Inter-|   Receive                                                |  Transmit',
        ' face |bytes    packets errs drop fifo frame compressed multicast|bytes    packets errs drop fifo colls carrier compressed',
        '    lo: 1048576    2048    0    0    0     0          0         0 1048576    2048    0    0    0     0       0          0',
        '  eth0: 7340032    8192    0    0    0     0          0         0 2097152    4096    0    0    0     0       0          0',
        '',
      ].join('\n');
    case 'LC_ALL=C df -Pk':
      return [
        'Filesystem     1024-blocks      Used Available Capacity Mounted on',
        '/dev/sdc        1055762868  26615400 975443996       3% /',
        '/dev/sdd           5242880    524288   4456448      11% /boot',
        '',
      ].join('\n');
    case dockerListCommand:
      return dockerContainers.size === 0
        ? ''
        : `${[...dockerContainers]
          .map(([id, container]) => JSON.stringify({
            Id: id,
            Name: container.name,
            State: container.state,
            Image: container.image,
            Ports: container.ports,
          }))
          .join('\n')}\n`;
    default:
      return null;
  }
}

async function dockerLifecycleResult(command) {
  const match = dockerLifecycleCommand.exec(command);
  if (match === null) {
    return null;
  }

  const action = match[1];
  const containerId = match[2];
  const container = dockerContainers.get(containerId);
  if (!container) {
    return {
      stdout: '',
      stderr: `Error response from daemon: No such container: ${containerId}\n`,
      exitStatus: 1,
    };
  }

  if (action === 'rm' && container.state === 'running') {
    return {
      stdout: '',
      stderr: 'Error response from daemon: You cannot remove a running container. ' +
        'Stop the container before attempting removal or force remove\n',
      exitStatus: 1,
    };
  }

  await waitForDockerActionGate();
  if (action === 'start' || action === 'restart') {
    container.state = 'running';
  } else if (action === 'stop') {
    container.state = 'exited';
  } else {
    dockerContainers.delete(containerId);
  }

  return {
    stdout: `${containerId}\n`,
    stderr: '',
    exitStatus: 0,
  };
}

async function normalExecResult(command) {
  if (command === dockerProbeCommand) {
    return execMode === 'podman'
      ? { stdout: '', stderr: 'permission denied on docker.sock', exitStatus: 1 }
      : { stdout: 'Docker version 28.0.0', stderr: '', exitStatus: 0 };
  }
  if (command === podmanProbeCommand) {
    return { stdout: 'podman version 5.5.0', stderr: '', exitStatus: 0 };
  }
  if (execMode === 'podman' && command.startsWith('LC_ALL=C docker ')) {
    return null;
  }
  if (command.startsWith('LC_ALL=C podman ')) {
    if (execMode !== 'podman') {
      return null;
    }
    if (command === "LC_ALL=C podman stats --no-stream --no-trunc --format '{{.ID}}|{{.CPUPerc}}|{{.MemUsageBytes}}'") {
      return { stdout: dockerWebContainerId + '|2.5%|64MiB / 1GiB', stderr: '', exitStatus: 0 };
    }
    if (command === "LC_ALL=C podman network ls --format '{{.Name}}|{{.Driver}}|{{.ID}}'") {
      return { stdout: 'podman|bridge|a71d50', stderr: '', exitStatus: 0 };
    }
    if (command.startsWith('LC_ALL=C podman inspect ') && command !== podmanInspectCommand) {
      return null;
    }
    command = command === podmanInspectCommand ? dockerWebInspectCommand : command.replace('podman', 'docker');
  }

  if (command === syntheticShellCommand) {
    return {
      stdout: 'synthetic stdout\n',
      stderr: 'synthetic stderr\n',
      exitStatus: 23,
    };
  }

  if (command === guardedDirectoryFailureCommand) {
    return {
      stdout: '',
      stderr: 'remote-fixture: directory unavailable\n',
      exitStatus: 1,
    };
  }

  const dockerResult = await dockerLifecycleResult(command);
  if (dockerResult !== null) {
    return dockerResult;
  }

  const output = normalExecOutput(command);
  return output === null
    ? null
    : {
      stdout: output,
      stderr: '',
      exitStatus: 0,
    };
}

async function waitForDockerActionGate() {
  const gate = dockerActionGate;
  if (gate !== null) {
    await gate;
  }
}

function attachExec(session, state) {
  session.on('exec', async (accept, reject, info) => {
    const command = typeof info?.command === 'string' ? info.command.trim() : '';
    const containerCompletionCommand =
      'LC_ALL=C podman exec -i -t ' + dockerWebContainerId + ' /bin/sh -c ';
    if (execMode === 'podman' && state.hasPty &&
        command.startsWith(containerCompletionCommand) &&
        command.includes('__NESTDECK_COMPLETION_RC__')) {
      state.enhancedContainerShell = true;
      session.emit('shell', accept);
      return;
    }
    const completionShell =
      completionShellMode === 'accept' || completionShellMode === 'reject-enhanced';
    const rejectEnhancedCompletionShell = completionShellMode === 'reject-enhanced';
    if (command.startsWith('case "$SHELL" in */bash)') && command.includes('remote-completion-bash')) {
      completionProbeCount += 1;
      const stream = accept();
      if (completionShell) {
        stream.write('Login banner\r\nremote-completion-bash\n');
      }
      stream.exit(0);
      stream.end();
      return;
    }
    if (completionShell && command.includes('remote-completion-ready')) {
      if (!state.hasPty || rejectEnhancedCompletionShell) {
        reject();
        return;
      }

      completionShellCount += 1;
      const stream = accept();
      state.stream = stream;
      const writeReady = () => {
        if (stream.destroyed) {
          return;
        }

        stream.write('\x1b]9;remote-comple');
        stream.write('tion-ready\x07\x1b]7;file:///work\x07\x1b]133;A\x07fixture$ \x1b]133;B\x07');
      };
      if (completionShellDelayMs > 0) {
        setTimeout(writeReady, completionShellDelayMs);
      } else {
        writeReady();
      }
      stream.on('data', (chunk) => stream.write(chunk));
      stream.on('error', () => {});
      return;
    }

    const stream = accept();
    execCount += 1;
    activeExecCount += 1;
    let released = false;
    const release = () => {
      if (!released) {
        released = true;
        activeExecCount -= 1;
      }
    };

    stream.on('close', release);
    stream.on('error', release);
    stream.resume();

    if (execMode === 'large') {
      stream.write(largeExecOutput);
      stream.exit(0);
      stream.end();
      return;
    }

    if (execMode === 'large-stderr') {
      stream.stderr.write(largeExecOutput, () => {
        stream.exit(0);
        stream.end();
      });
      return;
    }

    if (execMode === 'hang') {
      stream.write('partial\n');
      return;
    }

    if (command.startsWith('test "$(uname -s)" = Linux && test -x /bin/bash && case "$SHELL" in */bash)')) {
      stream.write('x86_64\n1000\n/home/remote-fixture\n');
      stream.exit(0);
      stream.end();
      return;
    }

    const result = await normalExecResult(command);
    if (result === null) {
      stream.stderr.write('remote-fixture: unsupported command\n');
      stream.exit(127);
      stream.end();
      return;
    }

    if (result.stdout.length > 0) {
      stream.write(result.stdout);
    }
    if (result.stderr.length > 0) {
      stream.stderr.write(result.stderr);
    }
    stream.exit(result.exitStatus);
    stream.end();
  });
}

function attachSession(session) {
  const state = {
    directory: '/',
    input: '',
    receivedBytes: 0,
    pendingOutput: [],
    stream: null,
    ended: false,
    counted: false,
    enhancedContainerShell: false,
    ptyId: null,
    hasPty: false,
  };

  session.on('pty', (accept) => {
    ptyRequestCount += 1;
    state.hasPty = true;
    if (accept) {
      accept();
    }
  });
  session.on('window-change', (accept, reject, info) => {
    if (accept) {
      accept();
    }

    if (info) {
      writeOutput(state, `resize ${info.cols} ${info.rows}\r\n`);
    }
  });
  session.on('shell', (accept) => {
    const stream = accept();
    state.stream = stream;
    state.counted = true;
    ptyCount += 1;
    activePtyCount += 1;
    terminalSessions.add(state);
    const ptyNumber = ptyCount;
    state.ptyId = ptyNumber;
    for (const pending of state.pendingOutput) {
      stream.write(pending);
    }
    state.pendingOutput = [];
    stream.write(state.enhancedContainerShell
      ? `\x1b]7;file:///work\x07\x1b]133;A\x07ready ${ptyNumber} $ \x1b]133;B\x07`
      : `ready ${ptyNumber}\r\n`);
    stream.on('data', (chunk) => {
      state.receivedBytes += chunk.length;
      handleTerminalData(state, chunk.toString('utf8'));
    });
    stream.on('close', () => {
      state.stream = null;
      state.ended = true;
      terminalSessions.delete(state);
      if (state.counted) {
        state.counted = false;
        activePtyCount -= 1;
      }
    });
    stream.on('error', () => {
    });
  });
  attachExec(session, state);

  session.on('sftp', (accept, reject) => {
    sftpAttemptCount += 1;
    if (rejectSftp) {
      reject();
      return;
    }

    const sftp = accept();
    acceptedSftpCount += 1;
    activeSftpCount += 1;
    sftpStreams.add(sftp);
    let counted = true;
    const release = () => {
      if (!counted) {
        return;
      }

      counted = false;
      activeSftpCount -= 1;
      sftpStreams.delete(sftp);
    };
    sftp.on('close', release);
    sftp.on('end', release);
    attachSftpServer(sftp);
  });
}

function fixtureDefaultPermissions(kind) {
  return kind === 'directory'
    ? 0o755
    : kind === 'symlink'
      ? 0o777
      : 0o644;
}

function fixtureAttributes(kind, size, path) {
  const typeMode = kind === 'directory'
    ? fsConstants.S_IFDIR
    : kind === 'symlink'
      ? fsConstants.S_IFLNK
      : fsConstants.S_IFREG;
  const metadata = path === undefined ? undefined : fixtureMetadata.get(path);
  return {
    mode: typeMode | (metadata?.mode ?? fixtureDefaultPermissions(kind)),
    uid: metadata?.uid ?? 1000,
    gid: metadata?.gid ?? 1000,
    size,
    atime: fixtureTimestamp,
    mtime: fixtureTimestamp,
  };
}

const fixtureDirectories = new Map([
  ['/', new Map([
    ['.', { kind: 'directory', size: 0 }],
    ['..', { kind: 'directory', size: 0 }],
    ['downloads', { kind: 'directory', size: 0 }],
    ['permissions', { kind: 'directory', size: 0 }],
    ['readonly', { kind: 'directory', size: 0 }],
    ['root.txt', { kind: 'file', size: 12 }],
  ])],
  ['/downloads', new Map([
    ['.', { kind: 'directory', size: 0 }],
    ['..', { kind: 'directory', size: 0 }],
    ['alpha-link.txt', { kind: 'symlink', size: 0 }],
    ['link-folder', { kind: 'symlink', size: 0 }],
    ['alpha.txt', { kind: 'file', size: 12 }],
  ])],
  ['/home/remote-fixture', new Map([
    ['.', { kind: 'directory', size: 0 }],
    ['..', { kind: 'directory', size: 0 }],
  ])],
  ['/permissions', new Map([
    ['.', { kind: 'directory', size: 0 }],
    ['..', { kind: 'directory', size: 0 }],
    ['mode.txt', { kind: 'file', size: 10 }],
  ])],
  ['/readonly', new Map([
    ['.', { kind: 'directory', size: 0 }],
    ['..', { kind: 'directory', size: 0 }],
    ['alpha.txt', { kind: 'file', size: 12 }],
    ['folder', { kind: 'directory', size: 0 }],
  ])],
]);

const fixturePaths = new Map([
  ['/', { kind: 'directory', size: 0 }],
  ['/downloads', { kind: 'directory', size: 0 }],
  ['/downloads/alpha-link.txt', { kind: 'symlink', size: 0 }],
  ['/downloads/link-folder', { kind: 'symlink', size: 0 }],
  ['/downloads/alpha.txt', { kind: 'file', size: 12 }],
  ['/home', { kind: 'directory', size: 0 }],
  ['/home/remote-fixture', { kind: 'directory', size: 0 }],
  ['/permissions', { kind: 'directory', size: 0 }],
  ['/permissions/mode.txt', { kind: 'file', size: 10 }],
  ['/readonly', { kind: 'directory', size: 0 }],
  ['/readonly/alpha.txt', { kind: 'file', size: 12 }],
  ['/readonly/folder', { kind: 'directory', size: 0 }],
  ['/root.txt', { kind: 'file', size: 12 }],
]);

const fixtureMetadata = new Map([
  ['/permissions/mode.txt', { mode: 0o644, uid: 0, gid: 0 }],
]);

function normalizeFixturePath(path) {
  return normalizeDirectory('/', path);
}

function fixtureParentPath(path) {
  const separator = path.lastIndexOf('/');
  return separator <= 0 ? '/' : path.slice(0, separator);
}

function fixtureEntryName(path) {
  return path.slice(path.lastIndexOf('/') + 1);
}

function addFixtureEntry(path, entry) {
  const parent = fixtureParentPath(path);
  const directory = fixtureDirectories.get(parent);
  if (!directory || fixturePaths.has(path)) {
    return false;
  }

  const stored = { kind: entry.kind, size: entry.size };
  fixturePaths.set(path, stored);
  directory.set(fixtureEntryName(path), stored);
  if (stored.kind === 'directory') {
    fixtureDirectories.set(path, new Map([
      ['.', { kind: 'directory', size: 0 }],
      ['..', { kind: 'directory', size: 0 }],
    ]));
  }

  return true;
}

function removeFixtureFile(path) {
  const entry = fixturePaths.get(path);
  if (!entry || entry.kind !== 'file') {
    return false;
  }

  fixturePaths.delete(path);
  fixtureFileContents.delete(path);
  const directory = fixtureDirectories.get(fixtureParentPath(path));
  directory?.delete(fixtureEntryName(path));
  return true;
}

function fixtureName(name, entry, path) {
  const type = entry.kind === 'directory' ? 'd' : entry.kind === 'symlink' ? 'l' : '-';
  const permissions = entry.kind === 'directory'
    ? 'rwxr-xr-x'
    : entry.kind === 'symlink'
      ? 'rwxrwxrwx'
      : 'rw-r--r--';
  return {
    filename: name,
    longname: `${type}${permissions} 1 operator operator ${entry.size} Jan 1 2026 ${name}`,
    attrs: fixtureAttributes(entry.kind, entry.size, path),
  };
}

function fixtureChildPath(directoryPath, name) {
  if (name === '.') {
    return directoryPath;
  }

  if (name === '..') {
    return fixtureParentPath(directoryPath);
  }

  return directoryPath === '/' ? `/${name}` : `${directoryPath}/${name}`;
}

function attachSftpServer(sftp) {
  const directories = new Map();
  const files = new Map();
  let nextHandle = 1;

  const writeRejected = (reqid) => {
    sftp.status(reqid, STATUS_CODE.PERMISSION_DENIED);
  };

  sftp.on('REALPATH', (reqid, path) => {
    const normalized = normalizeFixturePath(path);
    sftp.name(reqid, [
      fixtureName(normalized, { kind: 'directory', size: 0 }, normalized),
    ]);
  }).on('OPENDIR', (reqid, path) => {
    const normalized = normalizeFixturePath(path);
    if (!fixtureDirectories.has(normalized)) {
      sftp.status(reqid, STATUS_CODE.NO_SUCH_FILE);
      return;
    }

    const handle = Buffer.alloc(4);
    handle.writeUInt32BE(nextHandle, 0);
    directories.set(nextHandle, { path: normalized, sent: false });
    nextHandle += 1;
    sftp.handle(reqid, handle);
  }).on('READDIR', (reqid, handle) => {
    const id = handle.length === 4 ? handle.readUInt32BE(0) : -1;
    const directory = directories.get(id);
    if (!directory) {
      sftp.status(reqid, STATUS_CODE.FAILURE);
      return;
    }

    if (directory.sent) {
      sftp.status(reqid, STATUS_CODE.EOF);
      return;
    }

    directory.sent = true;
    sftp.name(
      reqid,
      [...fixtureDirectories.get(directory.path)]
        .map(([name, entry]) => fixtureName(
          name,
          entry,
          fixtureChildPath(directory.path, name))));
  }).on('CLOSE', (reqid, handle) => {
    const id = handle.length === 4 ? handle.readUInt32BE(0) : -1;
    const removed = directories.delete(id) || files.delete(id);
    sftp.status(reqid, removed ? STATUS_CODE.OK : STATUS_CODE.FAILURE);
  }).on('STAT', onStat)
    .on('LSTAT', onStat)
    .on('FSTAT', (reqid, handle) => {
      const id = handle.length === 4 ? handle.readUInt32BE(0) : -1;
      const directory = directories.get(id);
      if (directory) {
        sftp.attrs(reqid, fixtureAttributes('directory', 0, directory.path));
        return;
      }

      const file = files.get(id);
      if (!file) {
        sftp.status(reqid, STATUS_CODE.NO_SUCH_FILE);
        return;
      }

      sftp.attrs(
        reqid,
        fixtureAttributes('file', file.contents.length, file.path));
    })
    .on('OPEN', (reqid, path, flags) => {
      const writeFlags = OPEN_MODE.WRITE |
        OPEN_MODE.APPEND |
        OPEN_MODE.CREAT |
        OPEN_MODE.TRUNC |
        OPEN_MODE.EXCL;
      const normalized = normalizeFixturePath(path);
      if ((flags & writeFlags) !== 0) {
        const exclusiveCreate = OPEN_MODE.WRITE |
          OPEN_MODE.CREAT |
          OPEN_MODE.EXCL;
        if ((flags & exclusiveCreate) !== exclusiveCreate ||
            (flags & (OPEN_MODE.APPEND | OPEN_MODE.TRUNC)) !== 0) {
          writeRejected(reqid);
          return;
        }

        const parent = fixturePaths.get(fixtureParentPath(normalized));
        if (!parent || parent.kind !== 'directory') {
          sftp.status(reqid, STATUS_CODE.NO_SUCH_FILE);
          return;
        }

        if (fixturePaths.has(normalized)) {
          sftp.status(reqid, STATUS_CODE.FAILURE);
          return;
        }

        const entry = { kind: 'file', size: 0 };
        if (!addFixtureEntry(normalized, entry)) {
          sftp.status(reqid, STATUS_CODE.FAILURE);
          return;
        }

        const contents = Buffer.alloc(0);
        fixtureFileContents.set(normalized, contents);
        const handle = Buffer.alloc(4);
        handle.writeUInt32BE(nextHandle, 0);
        files.set(nextHandle, { path: normalized, contents, pendingWrites: 0 });
        nextHandle += 1;
        sftp.handle(reqid, handle);
        return;
      }

      if ((flags & OPEN_MODE.READ) === 0) {
        sftp.status(reqid, STATUS_CODE.FAILURE);
        return;
      }

      const entry = fixturePaths.get(normalized);
      const contents = fixtureFileContents.get(normalized);
      if (!entry || entry.kind !== 'file' || !contents) {
        sftp.status(reqid, STATUS_CODE.NO_SUCH_FILE);
        return;
      }

      const handle = Buffer.alloc(4);
      handle.writeUInt32BE(nextHandle, 0);
      files.set(nextHandle, { path: normalized, contents });
      nextHandle += 1;
      sftp.handle(reqid, handle);
    })
    .on('READ', (reqid, handle, offset, length) => {
      const id = handle.length === 4 ? handle.readUInt32BE(0) : -1;
      const file = files.get(id);
      const position = Number(offset);
      if (!file ||
          !Number.isSafeInteger(position) ||
          position < 0 ||
          !Number.isInteger(length) ||
          length < 0) {
        sftp.status(reqid, STATUS_CODE.FAILURE);
        return;
      }

      if (position >= file.contents.length) {
        sftp.status(reqid, STATUS_CODE.EOF);
        return;
      }

      const end = Math.min(file.contents.length, position + length);
      sftp.data(reqid, file.contents.subarray(position, end));
    })
    .on('WRITE', (reqid, handle, offset, data) => {
      const id = handle.length === 4 ? handle.readUInt32BE(0) : -1;
      const file = files.get(id);
      const position = Number(offset);
      if (!file ||
          !Buffer.isBuffer(data) ||
          !Number.isSafeInteger(position) ||
          position < 0) {
        sftp.status(reqid, STATUS_CODE.FAILURE);
        return;
      }

      const end = position + data.length;
      if (!Number.isSafeInteger(end)) {
        sftp.status(reqid, STATUS_CODE.FAILURE);
        return;
      }

      const contents = Buffer.alloc(Math.max(end, file.contents.length));
      file.contents.copy(contents, 0);
      data.copy(contents, position);
      file.contents = contents;
      fixtureFileContents.set(file.path, contents);
      const entry = fixturePaths.get(file.path);
      if (entry) {
        entry.size = contents.length;
      }

      file.pendingWrites += 1;
      peakPendingWrites = Math.max(peakPendingWrites, file.pendingWrites);
      setTimeout(() => {
        file.pendingWrites -= 1;
        sftp.status(reqid, STATUS_CODE.OK);
      }, 40);
    })
    .on('SETSTAT', onSetStat)
    .on('FSETSTAT', writeRejected)
    .on('MKDIR', (reqid, path) => {
      const normalized = normalizeFixturePath(path);
      const parent = fixturePaths.get(fixtureParentPath(normalized));
      if (!parent || parent.kind !== 'directory') {
        sftp.status(reqid, STATUS_CODE.NO_SUCH_FILE);
        return;
      }

      if (fixturePaths.has(normalized) ||
          !addFixtureEntry(normalized, { kind: 'directory', size: 0 })) {
        sftp.status(reqid, STATUS_CODE.FAILURE);
        return;
      }

      sftp.status(reqid, STATUS_CODE.OK);
    })
    .on('RMDIR', (reqid, path) => {
      const directory = normalizeFixturePath(path);
      const children = fixtureDirectories.get(directory);
      if (!children || [...children.keys()].some((name) => name !== '.' && name !== '..')) {
        writeRejected(reqid);
        return;
      }

      fixtureDirectories.delete(directory);
      fixtureDirectories.get(fixtureParentPath(directory))?.delete(fixtureEntryName(directory));
      fixturePaths.delete(directory);
      fixtureMetadata.delete(directory);
      sftp.status(reqid, STATUS_CODE.OK);
    })
    .on('REMOVE', (reqid, path) => {
      const normalized = normalizeFixturePath(path);
      sftp.status(
        reqid,
        removeFixtureFile(normalized) ? STATUS_CODE.OK : STATUS_CODE.NO_SUCH_FILE);
    })
    .on('RENAME', (reqid, oldPath, newPath) => {
      const source = normalizeFixturePath(oldPath);
      const destination = normalizeFixturePath(newPath);
      const entry = fixturePaths.get(source);
      const parent = fixturePaths.get(fixtureParentPath(destination));
      if (entry?.kind === 'directory' && !fixturePaths.has(destination) &&
          parent?.kind === 'directory') {
        const changes = [...fixturePaths].filter(([path]) => path === source || path.startsWith(source + '/'));
        for (const [path, value] of changes) {
          const next = destination + path.slice(source.length);
          fixturePaths.set(next, value);
          fixturePaths.delete(path);
          if (fixtureMetadata.has(path)) {
            fixtureMetadata.set(next, fixtureMetadata.get(path));
            fixtureMetadata.delete(path);
          }
          if (fixtureFileContents.has(path)) {
            fixtureFileContents.set(next, fixtureFileContents.get(path));
            fixtureFileContents.delete(path);
          }
        }
        const children = fixtureDirectories.get(source);
        if (children) {
          fixtureDirectories.delete(source);
          fixtureDirectories.set(destination, children);
        }
        fixtureDirectories.get(fixtureParentPath(source))
          ?.delete(fixtureEntryName(source));
        fixtureDirectories.get(fixtureParentPath(destination))
          ?.set(fixtureEntryName(destination), fixturePaths.get(destination));
        sftp.status(reqid, STATUS_CODE.OK);
        return;
      }

      if (!entry ||
          entry.kind !== 'file' ||
          fixturePaths.has(destination) ||
          !parent ||
          parent.kind !== 'directory') {
        sftp.status(reqid, STATUS_CODE.FAILURE);
        return;
      }

      const contents = fixtureFileContents.get(source) || Buffer.alloc(0);
      if (!addFixtureEntry(destination, { kind: 'file', size: contents.length })) {
        sftp.status(reqid, STATUS_CODE.FAILURE);
        return;
      }

      fixtureFileContents.set(destination, contents);
      removeFixtureFile(source);
      sftp.status(reqid, STATUS_CODE.OK);
    });

  function onStat(reqid, path) {
    const normalized = normalizeFixturePath(path);
    const entry = fixturePaths.get(normalized);
    if (!entry) {
      sftp.status(reqid, STATUS_CODE.NO_SUCH_FILE);
      return;
    }

    sftp.attrs(reqid, fixtureAttributes(entry.kind, entry.size, normalized));
  }

  function onSetStat(reqid, path, attributes) {
    if (!applySftpSetStat) {
      writeRejected(reqid);
      return;
    }

    const normalized = normalizeFixturePath(path);
    const entry = fixturePaths.get(normalized);
    if (!entry) {
      sftp.status(reqid, STATUS_CODE.NO_SUCH_FILE);
      return;
    }

    const mode = attributes?.mode;
    const uid = attributes?.uid;
    const gid = attributes?.gid;
    if ((mode !== undefined &&
         (!Number.isInteger(mode) || mode < 0 || mode > 0xFFFFFFFF)) ||
        (uid !== undefined &&
         (!Number.isInteger(uid) || uid < 0 || uid > 0xFFFFFFFF)) ||
        (gid !== undefined &&
         (!Number.isInteger(gid) || gid < 0 || gid > 0xFFFFFFFF))) {
      sftp.status(reqid, STATUS_CODE.FAILURE);
      return;
    }

    const current = fixtureMetadata.get(normalized) ?? {
      mode: fixtureDefaultPermissions(entry.kind),
      uid: 1000,
      gid: 1000,
    };
    fixtureMetadata.set(normalized, {
      mode: mode === undefined ? current.mode : mode & 0o7777,
      uid: uid === undefined ? current.uid : uid,
      gid: gid === undefined ? current.gid : gid,
    });
    sftp.status(reqid, STATUS_CODE.OK);
  }
}

function relay(channel, socket) {
  channel.on('error', () => socket.destroy());
  channel.on('close', () => socket.destroy());
  socket.on('error', () => channel.destroy());
  socket.on('close', () => channel.destroy());
  channel.pipe(socket).pipe(channel);
}

function attachLoopbackForwarding(client) {
  // Only the fixture's own SSH port is reachable through the test jump hosts.
  client.on('tcpip', (accept, reject, info) => {
    if (!['jump.test', 'target.test'].includes(info.destIP) || info.destPort !== listeningPort) {
      return reject();
    }

    const socket = net.connect(listeningPort, '127.0.0.1');
    socket.once('error', reject);
    socket.once('connect', () => {
      socket.removeListener('error', reject);
      relay(accept(), socket);
    });
  });

  const remote = new Map();
  client.on('close', () => {
    for (const listener of remote.values()) {
      listener.close();
    }
  });
  client.on('request', (accept, reject, name, info) => {
    if (name === 'cancel-tcpip-forward' && remote.has(info.bindPort)) {
      remote.get(info.bindPort).close();
      remote.delete(info.bindPort);
      return accept?.();
    }
    if (name !== 'tcpip-forward' || info.bindAddr !== '127.0.0.1' || info.bindPort < 1024) {
      return reject?.();
    }

    const listener = net.createServer(socket => {
      client.forwardOut(info.bindAddr, info.bindPort, socket.remoteAddress, socket.remotePort, (error, channel) => {
        if (error) {
          socket.destroy();
        } else {
          relay(channel, socket);
        }
      });
    });
    listener.once('error', () => reject?.());
    listener.listen(info.bindPort, info.bindAddr, () => {
      remote.set(info.bindPort, listener);
      accept?.();
    });
  });
}

function createSessionServer() {
  return new Server(
    {
      hostKeys: [currentHostKey.privateKey],
      ident: 'SSH-2.0-RemoteIntegrationFixture',
    },
    (client) => {
      connectionCount += 1;
      clients.add(client);
      client.on('handshake', (handshake) => {
        if (handshake && typeof handshake.kex === 'string') {
          negotiatedKex.push(handshake.kex);
        }
      });
      client.on('close', () => clients.delete(client));
      client.on('error', () => {
      });
      client.on('authentication', (context) => {
        if (context.method === 'password') {
          authenticationAttempts += 1;
          const accepted = sameSecret(context.username, testUsername) &&
            sameSecret(context.password, testPassword);
          if (accepted) {
            acceptedAuthentications += 1;
            context.accept();
          } else {
            context.reject(['password']);
          }
          return;
        }

        if (context.method === 'publickey' && expectedClientKey !== null) {
          authenticationAttempts += 1;
          publicKeyAttemptCount += 1;
          const accepted =
            sameSecret(context.username, testUsername) &&
            Buffer.isBuffer(context.key?.data) &&
            context.key.data.equals(expectedClientKey.publicBlob);
          if (!accepted) {
            publicKeyMismatchCount += 1;
            context.reject(['password', 'publickey']);
            return;
          }

          if (!context.signature) {
            context.accept();
            return;
          }

          const verified = expectedClientKey.key.verify(
            context.blob,
            context.signature,
            context.hashAlgo);
          if (verified === true) {
            acceptedPublicKeySignatureCount += 1;
            acceptedAuthentications += 1;
            context.accept();
          } else {
            publicKeySignatureFailureCount += 1;
            context.reject(['password', 'publickey']);
          }
          return;
        }

        context.reject(
          expectedClientKey === null
            ? ['password']
            : ['password', 'publickey']);
      });
      client.on('ready', () => {
        attachLoopbackForwarding(client);
        client.on('session', (accept) => attachSession(accept()));
      });
    });
}

function startServer(port) {
  return new Promise((resolve, reject) => {
    const candidate = createSessionServer();
    const onError = () => {
      candidate.removeListener('listening', onListening);
      reject(new Error('SSH fixture server could not listen.'));
    };
    const onListening = () => {
      candidate.removeListener('error', onError);
      candidate.on('error', () => failStart('SSH fixture server failed.'));
      server = candidate;
      listeningPort = candidate.address().port;
      resolve();
    };
    candidate.once('error', onError);
    candidate.once('listening', onListening);
    candidate.listen(port, '127.0.0.1');
  });
}

function stopServer() {
  return new Promise((resolve) => {
    if (!server) {
      resolve();
      return;
    }

    const activeServer = server;
    server = null;
    for (const client of clients) {
      client.end();
    }
    activeServer.close(() => resolve());
    if (typeof activeServer.closeAllConnections === 'function') {
      activeServer.closeAllConnections();
    }
  });
}

function writeResponse(response) {
  process.stdout.write(`${JSON.stringify(response)}\n`);
}

function writeStats() {
  writeResponse({
    type: 'stats',
    authenticationAttempts,
    acceptedAuthentications,
    publicKeyAttemptCount,
    publicKeyMismatchCount,
    publicKeySignatureFailureCount,
    acceptedPublicKeySignatureCount,
    connectionCount,
    activeConnections: clients.size,
    ptyCount,
    activePtyCount,
    ptyRequestCount,
    sftpAttemptCount,
    acceptedSftpCount,
    activeSftpCount,
    peakPendingWrites,
    execCount,
    activeExecCount,
    completionProbeCount,
    completionShellCount,
    fingerprint: currentHostKey.fingerprint,
    negotiatedKex,
  });
}

function activeTerminalSessions() {
  return [...terminalSessions].filter((state) =>
    state.stream &&
    !state.ended &&
    state.stream.incoming.state !== 'closed');
}

function writeShellState() {
  const active = activeTerminalSessions();
  for (const state of terminalSessions) {
    if (state.stream && state.stream.incoming.state === 'closed') {
      closedPtyIds.add(state.ptyId);
    }
  }

  writeResponse({
    type: 'shell-state',
    activeCount: active.length,
    ptyIds: active.map((state) => state.ptyId),
    closedPtyIds: [...closedPtyIds],
    receivedBytes: active.map((state) => state.receivedBytes),
    windows: active.map((state) => state.stream.incoming.window),
  });
}

async function handleControlLine(line) {
  let command;
  try {
    command = JSON.parse(line);
  } catch (error) {
    writeResponse({ type: 'error' });
    return;
  }

  if (command.command === 'stats') {
    writeStats();
    return;
  }

  if (command.command === 'pause-shell') {
    const active = activeTerminalSessions();
    const targets = Number.isInteger(command.ptyId)
      ? active.filter((state) => state.ptyId === command.ptyId)
      : active;
    for (const state of targets) {
      state.stream.pause();
    }
    writeResponse({ type: 'shell-paused', count: targets.length });
    return;
  }

  if (command.command === 'resume-shell') {
    const active = activeTerminalSessions();
    for (const state of active) {
      state.stream.resume();
    }
    writeResponse({ type: 'shell-resumed', count: active.length });
    return;
  }

  if (command.command === 'shell-state') {
    writeShellState();
    return;
  }

  if (command.command === 'exec-mode') {
    if (!['normal', 'podman', 'large', 'large-stderr', 'hang'].includes(command.mode)) {
      writeResponse({ type: 'error' });
      return;
    }

    execMode = command.mode;
    writeResponse({ type: 'exec-mode', mode: execMode });
    return;
  }

  if (command.command === 'completion-delay') {
    const delay = Number(command.milliseconds);
    if (!Number.isInteger(delay) || delay < 0) {
      writeResponse({ type: 'error' });
      return;
    }

    completionShellDelayMs = delay;
    writeResponse({ type: 'completion-delay', milliseconds: completionShellDelayMs });
    return;
  }

  if (command.command === 'hold-docker-action') {
    if (dockerActionGate === null) {
      dockerActionGate = new Promise((resolve) => {
        releaseDockerActionGate = resolve;
      });
    }
    writeResponse({ type: 'docker-action-held' });
    return;
  }

  if (command.command === 'release-docker-action') {
    const release = releaseDockerActionGate;
    dockerActionGate = null;
    releaseDockerActionGate = null;
    if (release !== null) {
      release();
    }
    writeResponse({ type: 'docker-action-released' });
    return;
  }

  if (command.command === 'rotate') {
    const previousPort = listeningPort;
    await stopServer();
    currentHostKey = createHostKey();
    await startServer(previousPort);
    writeResponse({
      type: 'rotated',
      fingerprint: currentHostKey.fingerprint,
    });
    return;
  }

  if (command.command === 'disconnect') {
    for (const client of clients) {
      client.end();
    }
    writeResponse({ type: 'disconnected' });
    return;
  }

  writeResponse({ type: 'error' });
}

async function shutdown() {
  if (shuttingDown) {
    return;
  }

  shuttingDown = true;
  await stopServer();
  process.exit(0);
}

function beginShutdown() {
  shutdown().catch(() => failStart('SSH fixture shutdown failed.'));
}

process.stdin.setEncoding('utf8');
process.stdin.on('data', (chunk) => {
  controlBuffer += chunk;
  let lineFeed;
  while ((lineFeed = controlBuffer.indexOf('\n')) >= 0) {
    const line = controlBuffer.slice(0, lineFeed).trim();
    controlBuffer = controlBuffer.slice(lineFeed + 1);
    if (!line) {
      continue;
    }

    const queuedLine = line;
    controlQueue = controlQueue
      .then(() => handleControlLine(queuedLine))
      .catch(() => failStart('SSH fixture control command failed.'));
  }
});
process.stdin.on('end', () => {
  beginShutdown();
});
process.on('SIGTERM', () => {
  beginShutdown();
});
process.on('SIGINT', () => {
  beginShutdown();
});

startServer(0)
  .then(() => {
    writeResponse({
      port: listeningPort,
      testUsername,
      testPassword,
      fingerprint: currentHostKey.fingerprint,
    });
  })
  .catch((error) => {
    const detail = error instanceof Error ? ` ${error.message}` : '';
    failStart(`SSH fixture could not start.${detail}`);
  });
