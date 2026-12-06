using System.Net;

namespace Hadramout.Infrastructure;

// Immutable local configuration. No certificate or physical device identity
// assertion, credential material, remote contact or dispatch authorization.
internal sealed class OrdinaryApiTarget : IEquatable<OrdinaryApiTarget>
{
    internal Guid RouterId { get; }
    internal string Host { get; }
    internal int Port { get; }

    internal OrdinaryApiTarget(Guid routerId, string host, int port)
    {
        if (routerId == Guid.Empty) throw new ArgumentException("Router identity required.", nameof(routerId));
        IPAddress address = RouterLocalApiCheck.ValidateEndpoint(host, port);
        if (IPAddress.IsLoopback(address))
            throw new ArgumentException("Loopback is for synthetic tests, not saved router enrollment.", nameof(host));
        RouterId = routerId;
        Host = host;
        Port = port;
    }

    public bool Equals(OrdinaryApiTarget? other) =>
        other is not null && RouterId == other.RouterId && Host == other.Host && Port == other.Port;

    public override bool Equals(object? obj) => Equals(obj as OrdinaryApiTarget);
    public override int GetHashCode() => HashCode.Combine(RouterId, Host, Port);
}

internal static class OrdinaryApiTargetContract
{
    internal static OrdinaryApiTarget Create(Guid routerId, string host, int port = 8728) =>
        new(routerId, host, port);

    // Pure pre-insert contract. Exact repeat is idempotent; address/port
    // replacement, aliases and implicit conversion of a TLS router are denied.
    // A future store must validate the same set under its write transaction.
    internal static bool RequiresInsert(IEnumerable<OrdinaryApiTarget> retained,
        IEnumerable<Guid> tlsRouterIds, OrdinaryApiTarget candidate)
    {
        ArgumentNullException.ThrowIfNull(tlsRouterIds);
        ArgumentNullException.ThrowIfNull(candidate);
        var current = Index(retained);
        var tls = new HashSet<Guid>(tlsRouterIds);
        if (tls.Contains(Guid.Empty) || current.Keys.Any(tls.Contains) || tls.Contains(candidate.RouterId))
            throw Conflict();
        if (current.TryGetValue(candidate.RouterId, out var existing))
        {
            if (!existing.Equals(candidate)) throw Conflict();
            return false;
        }
        if (current.Values.Any(t => t.Host == candidate.Host && t.Port == candidate.Port))
            throw Conflict();
        return true;
    }

    internal static void RequireEquivalent(IEnumerable<OrdinaryApiTarget> current,
        IEnumerable<OrdinaryApiTarget> candidate)
    {
        var left = Index(current);
        var right = Index(candidate);
        if (left.Count != right.Count) throw Conflict();
        foreach (var (id, target) in left)
            if (!right.TryGetValue(id, out var other) || !target.Equals(other)) throw Conflict();
    }

    internal static void RequireJournalScope(OrdinaryApiTarget target, PppoeDisableJournalRow row)
    {
        ArgumentNullException.ThrowIfNull(target);
        PppoeDisableJournalContract.RequireEquivalent([row], [row]);
        if (target.RouterId != row.RouterId || target.Host != row.Host || target.Port != row.Port)
            throw Conflict();
    }

    private static Dictionary<Guid, OrdinaryApiTarget> Index(IEnumerable<OrdinaryApiTarget> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        var result = new Dictionary<Guid, OrdinaryApiTarget>();
        var endpoints = new HashSet<(string Host, int Port)>();
        foreach (var target in targets)
            if (target is null || !result.TryAdd(target.RouterId, target) ||
                !endpoints.Add((target.Host, target.Port))) throw Conflict();
        return result;
    }

    private static InvalidOperationException Conflict() =>
        new("Ordinary API target scope differs; explicit enrollment reconciliation required.");
}
