namespace Hadramout.Infrastructure;

// Read-only transport qualification. A successful probe does not confer
// admission to the managed create path or verify a saved ordinary API target.
internal static class PppoePinnedLoopbackProbe
{
    internal static async Task<RouterOsFamily> ReadSupportedFamilyAsync(RouterTarget target,
        RouterCredentialLease credential, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(credential);
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(2))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        cancellationToken.ThrowIfCancellationRequested();
        if (target.Host != "127.0.0.1")
            throw new InvalidOperationException("PPPoE transport qualification is IPv4 loopback only.");

        var pinned = RouterTargetStore.Validate(target.RouterId, target.Host, target.Port,
            target.CertificateName, target.LeafSha256, target.TrustedRootDer);
        if (pinned.LeafSha256.All(c => c == '0'))
            throw new InvalidOperationException("An explicit PPPoE laboratory certificate pin is required.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            return await RouterOsSession.RunPinnedLoopbackQualificationAsync(pinned, credential, timeout,
                async (stream, token) =>
                {
                    string version = await RouterOsSession.ReadVersionCoreAsync(stream, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    var family = RouterOsInventory.ClassifyVersion(version);
                    return family is RouterOsFamily.V6 or RouterOsFamily.V7 ? family :
                        throw new NotSupportedException("Unsupported PPPoE laboratory RouterOS family.");
                }, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested &&
            !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("PPPoE laboratory authentication or read deadline exceeded.", ex);
        }
    }
}
