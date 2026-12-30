using System.Security.AccessControl;
using System.Security.Principal;

namespace LabManager.HyperV.Networking;

/// <summary>
/// Lets one change to host networking run at a time. Plans of different features can run at the same time in
/// different processes, and each change reads the host, changes it and checks the result as one unit.
/// </summary>
public interface IHostNetworkLock
{
    /// <param name="onWait">Called once when another change is running.</param>
    /// <returns>Dispose it to let the next change run.</returns>
    /// <exception cref="TimeoutException">The other change did not finish.</exception>
    Task<IDisposable> AcquireAsync(Action? onWait = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// The lock for the whole computer, as a named mutex. Windows releases it when its process ends, also when that is
/// killed, so an interrupted job cannot block later ones.
/// </summary>
public sealed class MachineWideLock : IHostNetworkLock
{
    /// <summary>More than a change can take that waits for the host's connection to come back and is then undone.</summary>
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);

    private readonly string _name;
    private readonly TimeSpan _timeout;

    public MachineWideLock() : this(@"Global\LabManager.HostNetwork", DefaultTimeout) { }

    internal MachineWideLock(string name, TimeSpan timeout)
    {
        _name = name;
        _timeout = timeout;
    }

    public Task<IDisposable> AcquireAsync(Action? onWait = null, CancellationToken cancellationToken = default)
    {
        var acquired = new TaskCompletionSource<IDisposable>(TaskCreationOptions.RunContinuationsAsynchronously);

        // A mutex belongs to the thread that took it, and an await can continue on another one. So a thread of its
        // own takes it, holds it and releases it.
        new Thread(() => Hold(acquired, onWait, cancellationToken)) { IsBackground = true, Name = "Host network lock" }.Start();

        return acquired.Task;
    }

    private void Hold(TaskCompletionSource<IDisposable> acquired, Action? onWait, CancellationToken cancellationToken)
    {
        try
        {
            using var mutex = MutexAcl.Create(initiallyOwned: false, _name, out _, Security());
            using var released = new ManualResetEventSlim();

            if (!Wait(mutex, TimeSpan.Zero, cancellationToken))
            {
                onWait?.Invoke();
                if (!Wait(mutex, _timeout, cancellationToken))
                    throw new TimeoutException("Another change to the network of this host is still running. Try again when it has finished.");
            }

            try
            {
                acquired.SetResult(new Releaser(released));
                released.Wait(CancellationToken.None);
            }
            finally
            {
                mutex.ReleaseMutex();
            }
        }
        catch (OperationCanceledException)
        {
            acquired.TrySetCanceled(cancellationToken);
        }
        catch (UnauthorizedAccessException ex)
        {
            acquired.TrySetException(new InvalidOperationException(
                "The lock for changes to the network of this host belongs to another program, so nothing was changed.", ex));
        }
        catch (Exception ex)
        {
            acquired.TrySetException(ex);
        }
    }

    private static bool Wait(Mutex mutex, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            var signalled = WaitHandle.WaitAny([mutex, cancellationToken.WaitHandle], timeout);
            if (signalled == 1) throw new OperationCanceledException(cancellationToken);
            return signalled == 0;
        }
        catch (AbandonedMutexException)
        {
            // The process that had it was killed. This one now has it, and every change starts with the live state.
            return true;
        }
    }

    /// <summary>Administrators, because every change needs them, and the current user, who made it.</summary>
    private static MutexSecurity Security()
    {
        var security = new MutexSecurity();
        using var user = WindowsIdentity.GetCurrent();

        foreach (var sid in new[]
                 {
                     new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                     new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                     user.User!,
                 })
            security.AddAccessRule(new MutexAccessRule(sid, MutexRights.FullControl, AccessControlType.Allow));

        return security;
    }

    private sealed class Releaser(ManualResetEventSlim released) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) released.Set();
        }
    }
}
