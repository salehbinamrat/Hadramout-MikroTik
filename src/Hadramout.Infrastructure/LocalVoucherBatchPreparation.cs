using System.Runtime.Versioning;
using Hadramout.Core;

namespace Hadramout.Infrastructure;

// Local preparation only: reserved names are not issued or usable cards.
[SupportedOSPlatform("windows")]
public static class LocalVoucherBatchPreparation
{
    public const int MaximumNamesPerOperation = 100;

    public static int PrepareNames(ManagedDatabaseSession session, Guid expectedGeneration,
        Guid routerId, Guid backendId, BackendKind kind, Guid planId, Guid batchId,
        int count, VoucherAlphabet alphabet, int length, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return new ManagedVoucherNameReservation(session).PrepareNameOnlyBatch(expectedGeneration,
            new VoucherNameScope(routerId, backendId, kind, planId, batchId), count,
            new VoucherGenerationOptions(VoucherLoginMode.UsernameOnly, alphabet, length), cancellationToken);
    }
}
