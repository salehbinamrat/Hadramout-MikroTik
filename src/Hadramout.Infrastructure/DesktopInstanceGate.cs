using System.Runtime.Versioning;
using System.Security.Principal;

namespace Hadramout.Infrastructure;

// A cooperative desktop instance gate per Windows user and interactive session.
// The independent database file lock remains authoritative across sessions,
// older builds and other processes. No IPC payload, no credentials, no process
// enumeration or termination. The acquiring thread must dispose the lease.
[SupportedOSPlatform("windows")]
public sealed class DesktopInstanceGate : IDisposable
{
    private readonly Mutex mutex;
    private readonly EventWaitHandle activation;
    private bool disposed;

    private DesktopInstanceGate(Mutex mutex, EventWaitHandle activation)
    {
        this.mutex = mutex;
        this.activation = activation;
    }

    public static DesktopInstanceGate? TryAcquire()
    {
        using var identity = WindowsIdentity.GetCurrent();
        string sid = identity.User?.Value ?? throw new InvalidOperationException("Windows user identity unavailable.");
        return TryAcquireNamed(@"Local\HadramoutMikroTik.Desktop.v1." + sid);
    }

    // Only synthetic tests use a custom, randomly isolated name.
    internal static DesktopInstanceGate? TryAcquireNamed(string name)
    {
        // Create the event first: activation arriving during first startup is
        // retained until the owner begins waiting. The mutex is the owner gate.
        var activation = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".activate");
        Mutex? mutex = null;
        bool owns = false;
        bool transferred = false;
        try
        {
            mutex = new Mutex(false, name + ".owner");
            try { owns = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { owns = true; }

            if (!owns)
            {
                activation.Set();
                return null;
            }

            var result = new DesktopInstanceGate(mutex, activation);
            transferred = true;
            return result;
        }
        finally
        {
            if (!transferred)
            {
                try { if (owns) mutex!.ReleaseMutex(); }
                finally
                {
                    mutex?.Dispose();
                    activation.Dispose();
                }
            }
        }
    }

    // One listener, stopped and joined before disposing the gate. Cancellation
    // wins if both handles are signaled. No network or database activity.
    public bool WaitForActivation(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return WaitHandle.WaitAny([cancellationToken.WaitHandle, activation]) == 1 &&
            !cancellationToken.IsCancellationRequested;
    }

    public void Dispose()
    {
        if (disposed) return;
        // Release on the original acquiring thread, including exceptional exit.
        mutex.ReleaseMutex();
        disposed = true;
        mutex.Dispose();
        activation.Dispose();
    }
}
