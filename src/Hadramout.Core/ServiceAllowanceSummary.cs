namespace Hadramout.Core;

public enum ServiceAllowanceComponentState { MissingAllowance, ScopeMismatch, MissingEvidence, Evaluated }

public sealed class ServiceAllowanceComponent<T> where T : class
{
    internal ServiceAllowanceComponent(ServiceAllowanceComponentState state, T? value = null)
    {
        State = state;
        Value = value;
    }

    public ServiceAllowanceComponentState State { get; }
    // Evaluated means the existing projection ran; its own result may still be unavailable.
    public T? Value { get; }
}

// One scope and observation instant with independent descriptive results.
// There is deliberately no combined entitlement, enforcement decision or usage total.
public sealed class ServiceAllowanceSummary
{
    private ServiceAllowanceSummary(ServiceUsageScope scope, DateTimeOffset asOf,
        ServiceAllowanceComponent<ServiceDataBalance> data, ServiceAllowanceComponent<ServiceSessionSetTimeBalance> time,
        ServiceAllowanceComponent<ServiceValidityProjection> validity,
        ServiceDataAllowance? dataAllowanceInput, ServiceSessionSetTimeAllowance? timeAllowanceInput,
        ServiceValidityAllowance? validityAllowanceInput)
    {
        Scope = scope;
        AsOf = asOf;
        Data = data;
        Time = time;
        Validity = validity;
        DataAllowanceInput = dataAllowanceInput;
        TimeAllowanceInput = timeAllowanceInput;
        ValidityAllowanceInput = validityAllowanceInput;
    }

    public ServiceUsageScope Scope { get; }
    public DateTimeOffset AsOf { get; }
    public ServiceAllowanceComponent<ServiceDataBalance> Data { get; }
    public ServiceAllowanceComponent<ServiceSessionSetTimeBalance> Time { get; }
    public ServiceAllowanceComponent<ServiceValidityProjection> Validity { get; }

    // Preserve only same-scope immutable inputs so consumers can label the exact
    // periods and configured limits. Inputs are not validated or effective policy;
    // always interpret them together with the corresponding component result.
    public ServiceDataAllowance? DataAllowanceInput { get; }
    public ServiceSessionSetTimeAllowance? TimeAllowanceInput { get; }
    public ServiceValidityAllowance? ValidityAllowanceInput { get; }

    public static ServiceAllowanceSummary Assess(ServiceUsageScope scope, DateTimeOffset asOf,
        ServiceDataAllowance? dataAllowance, IReadOnlyList<ServiceUsageSample?>? dataSamples,
        ServiceSessionSetTimeAllowance? timeAllowance, ServiceSessionSetDeclaration? sessions,
        IReadOnlyList<ServiceSessionCounterWindow?>? timeWindows, ServiceValidityAllowance? validityAllowance)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.RouterId == Guid.Empty || scope.BackendId == Guid.Empty || scope.SubjectId == Guid.Empty ||
            !Enum.IsDefined(scope.Kind))
            throw new ArgumentException("The requested service scope must be complete.", nameof(scope));

        ServiceAllowanceComponent<ServiceDataBalance> data = dataAllowance switch
        {
            null => new(ServiceAllowanceComponentState.MissingAllowance),
            _ when dataAllowance.Scope != scope => new(ServiceAllowanceComponentState.ScopeMismatch),
            _ when dataSamples is null => new(ServiceAllowanceComponentState.MissingEvidence),
            _ => new(ServiceAllowanceComponentState.Evaluated, ServiceDataBalance.Assess(dataAllowance, asOf, dataSamples))
        };
        ServiceAllowanceComponent<ServiceSessionSetTimeBalance> time = timeAllowance switch
        {
            null => new(ServiceAllowanceComponentState.MissingAllowance),
            _ when timeAllowance.Scope != scope => new(ServiceAllowanceComponentState.ScopeMismatch),
            _ => new(ServiceAllowanceComponentState.Evaluated,
                ServiceSessionSetTimeBalance.Assess(timeAllowance, asOf, sessions, timeWindows))
        };
        ServiceAllowanceComponent<ServiceValidityProjection> validity = validityAllowance switch
        {
            null => new(ServiceAllowanceComponentState.MissingAllowance),
            _ when validityAllowance.Scope != scope => new(ServiceAllowanceComponentState.ScopeMismatch),
            _ => new(ServiceAllowanceComponentState.Evaluated, ServiceValidityProjection.Assess(validityAllowance, scope, asOf))
        };

        return new(scope, asOf, data, time, validity,
            dataAllowance?.Scope == scope ? dataAllowance : null,
            timeAllowance?.Scope == scope ? timeAllowance : null,
            validityAllowance?.Scope == scope ? validityAllowance : null);
    }
}
