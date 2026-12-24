using NestDeck.Core.Connections;
using NestDeck.Security;
using NestDeck.Protocols.Ssh.HostKeys;

namespace NestDeck.Ssh;

internal sealed class SshHostKeyPolicy(
    HostKeyTrustService trust,
    NetworkEndpoint endpoint,
    IHostKeyApprover? approver,
    IProgress<SshConnectionPhase>? progress) : IHostKeyPolicy
{
    private readonly Lock _gate = new();
    private HostKeyChallenge? _rejectedChallenge;
    private string? _rejectionMessage;

    public HostKeyChallenge? RejectedChallenge
    {
        get
        {
            lock (_gate)
            {
                return _rejectedChallenge;
            }
        }
    }

    public string RejectionMessage
    {
        get
        {
            lock (_gate)
            {
                return _rejectionMessage ?? "The SSH server host key was rejected.";
            }
        }
    }

    public async ValueTask<SshHostKeyVerdict> EvaluateAsync(
        SshHostKeyContext context,
        CancellationToken cancellationToken = default)
    {
        progress?.Report(SshConnectionPhase.VerifyingHostKey);
        HostKeyEvaluation evaluation;
        try
        {
            evaluation = trust.Evaluate(
                endpoint,
                context.Key.KeyType,
                context.Key.Sha256Fingerprint);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new HostConnectionException(
                HostConnectionError.HostKeyVerificationUnavailable,
                "The server host key could not be verified.",
                exception);
        }

        if (evaluation.CanConnect)
        {
            progress?.Report(SshConnectionPhase.Authenticating);
            return SshHostKeyVerdict.Accept;
        }

        var challenge = evaluation.Challenge;
        if (approver is null)
        {
            Reject(challenge, "The SSH server host key is not trusted.");
            return SshHostKeyVerdict.Reject("The SSH server host key is not trusted.");
        }

        progress?.Report(SshConnectionPhase.AwaitingHostKeyDecision);
        var decision = await approver
            .ApproveAsync(challenge, cancellationToken)
            .ConfigureAwait(false);
        if (decision == HostKeyDecision.Reject)
        {
            Reject(challenge, "The SSH server host key was rejected by the user.");
            return SshHostKeyVerdict.Reject("The SSH server host key was rejected by the user.");
        }

        try
        {
            await trust
                .ApplyDecisionAsync(challenge, decision, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new HostConnectionException(
                HostConnectionError.HostKeyVerificationUnavailable,
                "The host key decision could not be stored.",
                exception);
        }

        progress?.Report(SshConnectionPhase.Authenticating);
        return SshHostKeyVerdict.Accept;
    }

    private void Reject(HostKeyChallenge challenge, string message)
    {
        lock (_gate)
        {
            _rejectedChallenge = challenge;
            _rejectionMessage = message;
        }
    }
}
