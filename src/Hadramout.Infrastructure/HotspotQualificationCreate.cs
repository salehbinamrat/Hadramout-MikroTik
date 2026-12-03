using System.Runtime.Versioning;

namespace Hadramout.Infrastructure;

internal enum HotspotQualificationCreateOutcome
{
    PreflightBlocked,
    ClaimUnavailable,
    Acknowledged,
    Indeterminate
}

// Isolated lab qualification only. Caller must transfer an exclusively owned
// authenticated stream for the exact pinned router and hold the exclusive
// managed-generation gate for the whole operation. No network factory, automatic
// retry, activation or production authorization is provided by this service.
[SupportedOSPlatform("windows")]
internal sealed class HotspotQualificationCreate(string databasePath)
{
    internal async Task<HotspotQualificationCreateOutcome> CreateOnceAsync(
        HotspotCreateIntent expected, string serverName, Stream ownedStream,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ownedStream);
        using (ownedStream)
        {
            ArgumentNullException.ThrowIfNull(expected);
            HotspotRecords.ValidateName(serverName, nameof(serverName));
            if (string.Equals(serverName, "all", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("An explicit isolated Hotspot server is required.", nameof(serverName));
            cancellationToken.ThrowIfCancellationRequested();
            if (!ownedStream.CanRead || !ownedStream.CanWrite)
                throw new ArgumentException("A duplex RouterOS stream is required.", nameof(ownedStream));

            Guid id = expected.ReservationId;
            var intents = new HotspotCreateIntentStore(databasePath);
            var journal = new HotspotCreateClaimStore(databasePath);
            if (intents.Read(id) != expected) throw Conflict();
            if (journal.Read(id) is not null) return HotspotQualificationCreateOutcome.ClaimUnavailable;

            string? server = await RouterOsSession.ReadQualificationHotspotServerIdAsync(
                ownedStream, serverName, cancellationToken).ConfigureAwait(false);
            if (server is null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (intents.Read(id) != expected) throw Conflict();
                return HotspotQualificationCreateOutcome.PreflightBlocked;
            }
            var preflight = await RouterOsSession.ReviewHotspotCreateCoreAsync(
                ownedStream, expected.Username, expected.ProfileName, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (intents.Read(id) != expected) throw Conflict();
            if (preflight.State != HotspotCreatePreflightState.NoVisibleLocalConflict)
                return HotspotQualificationCreateOutcome.PreflightBlocked;
            if (preflight.Profile is null || preflight.Profile.Name != expected.ProfileName)
                throw new InvalidDataException("Hotspot qualification profile is incomplete.");

            string? after = await RouterOsSession.ReadQualificationHotspotServerIdAsync(
                ownedStream, serverName, cancellationToken).ConfigureAwait(false);
            if (after != server)
                throw new InvalidDataException("Hotspot qualification server changed during review.");
            cancellationToken.ThrowIfCancellationRequested();

            // This immediate transaction revalidates local intent, decrypts the
            // credential and consumes the claim before any add command is sent.
            using var credential = journal.TryClaimForQualification(expected, serverName, cancellationToken);
            if (credential is null) return HotspotQualificationCreateOutcome.ClaimUnavailable;
            var scope = new HotspotBoundClaimScope(expected, serverName, HotspotCreateClaimState.DispatchStarted);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (journal.ReadReviewScope(id) != new HotspotReviewScope(scope, null) ||
                    journal.ReadCreationRecovery(id) is not null)
                    throw Conflict();
                var receipt = await new HotspotCreateWire(ownedStream).CreateDisabledOnceAsync(
                    id, expected.Username, expected.ProfileName, serverName, credential,
                    cancellationToken).ConfigureAwait(false);
                if (receipt.Outcome == HotspotCreateWireOutcome.Indeterminate ||
                    cancellationToken.IsCancellationRequested)
                {
                    journal.TryMarkIndeterminate(id);
                    return HotspotQualificationCreateOutcome.Indeterminate;
                }

                // Receipt is not proof of creation; independent readback uses
                // a separate authenticated stream and the existing review service.
                if (!journal.TryRecordAcknowledgement(scope, receipt))
                    throw Conflict();
                return HotspotQualificationCreateOutcome.Acknowledged;
            }
            catch (Exception original)
            {
                // If persistence fails the claim remains consumed even if the
                // uncertainty transition also fails. Preserve both diagnostics.
                try { journal.TryMarkIndeterminate(id); }
                catch (Exception markingFailure)
                {
                    throw new AggregateException("Hotspot claim consumed; review required.", original, markingFailure);
                }
                throw;
            }
        }
    }

    private static InvalidOperationException Conflict() =>
        new("Hotspot qualification scope changed; explicit reconciliation is required.");
}
