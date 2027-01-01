using System.IO;
using System.Text;
using System.Threading;

namespace InstantFind.Services;

/// <summary>
/// One running copy per user. The process that acquires the mutex is primary.
/// A later launch signals a per-user event and exits before it can touch the index.
/// </summary>
public static class SingleInstance
{
    public const string MutexPrefix = @"Local\InstantFind.SingleInstance.";
    public const string EventPrefix = @"Local\InstantFind.Activate.";

    // Kernel object names are limited to MAX_PATH (260). Stay under that, including a terminator.
    private const int MaxNameLength = 250;

    private static Mutex? _mutex;
    private static EventWaitHandle? _activateEvent;
    private static Thread? _listener;

    /// <summary>True when another live process already owned the mutex at our startup.</summary>
    public static bool OtherInstanceObservedAtStartup { get; private set; }

    public static string BuildMutexName(string? userKey) => BuildName(MutexPrefix, userKey);

    public static string BuildEventName(string? userKey) => BuildName(EventPrefix, userKey);

    /// <summary>
    /// Create the activate event, then try to own the per-user mutex.
    /// Returns true when this process owns it, including after <see cref="AbandonedMutexException"/>
    /// (the previous owner crashed or exited without releasing).
    /// The mutex is held until process death so a second copy cannot start during shutdown.
    /// </summary>
    public static bool TryAcquire()
    {
        var userKey = Environment.UserName;
        try
        {
            _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, BuildEventName(userKey));
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException
                                   or UnauthorizedAccessException
                                   or IOException
                                   or WaitHandleCannotBeOpenedException
                                   or ArgumentException)
        {
            _activateEvent = null;
        }

        if (!TryAcquireMutex(BuildMutexName(userKey), out var mutex))
        {
            OtherInstanceObservedAtStartup = true;
            return false;
        }

        _mutex = mutex;
        OtherInstanceObservedAtStartup = false;
        return true;
    }

    /// <summary>Wake the primary instance. Safe to call when no one is listening.</summary>
    public static void SignalFirstInstance()
    {
        try
        {
            if (_activateEvent is not null)
            {
                _activateEvent.Set();
                return;
            }

            using var existing = EventWaitHandle.OpenExisting(BuildEventName(Environment.UserName));
            existing.Set();
        }
        catch
        {
            // The primary process may already be gone. Caller still must exit.
        }
    }

    /// <summary>Background wait for <see cref="SignalFirstInstance"/>. Invokes <paramref name="onActivate"/> off the UI thread.</summary>
    public static void StartListening(Action onActivate)
    {
        var ev = _activateEvent;
        if (ev is null || _listener is not null)
            return;

        _listener = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    ev.WaitOne();
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch
                {
                    continue;
                }

                try { onActivate(); }
                catch { /* keep listening for the next launch */ }
            }
        })
        {
            IsBackground = true,
            Name = "InstantFind.SingleInstance"
        };
        _listener.Start();
    }

    /// <summary>
    /// Acquire <paramref name="mutexName"/> without touching process-wide state.
    /// A second call from another thread returns false while the first owner holds it.
    /// Same-thread calls are recursive and are not a second-instance check.
    /// </summary>
    internal static bool TryAcquireMutex(string mutexName, out Mutex? mutex)
    {
        mutex = null;
        var created = new Mutex(initiallyOwned: false, mutexName);
        try
        {
            try
            {
                if (!created.WaitOne(TimeSpan.Zero))
                {
                    created.Dispose();
                    return false;
                }
            }
            catch (AbandonedMutexException)
            {
                // The previous owner died. This wait transferred ownership to us.
            }

            mutex = created;
            return true;
        }
        catch
        {
            created.Dispose();
            throw;
        }
    }

    internal static bool TrySignal(string eventName)
    {
        using var existing = EventWaitHandle.OpenExisting(eventName);
        return existing.Set();
    }

    private static string BuildName(string prefix, string? userKey)
    {
        var name = prefix + Sanitize(userKey);
        if (name.Length <= MaxNameLength)
            return name;

        var hash = StableHash8(userKey ?? string.Empty);
        var keep = MaxNameLength - (hash.Length + 1);
        if (keep < prefix.Length)
            keep = prefix.Length;
        return name.Substring(0, keep) + "_" + hash;
    }

    private static string Sanitize(string? userKey)
    {
        if (string.IsNullOrWhiteSpace(userKey))
            return "unknown";

        var sb = new StringBuilder(userKey.Length);
        foreach (var c in userKey)
        {
            // '\' is the only character a mutex/event name rejects after the Local\ prefix.
            sb.Append(c == '\\' || char.IsControl(c) ? '_' : c);
        }

        return sb.Length == 0 ? "unknown" : sb.ToString();
    }

    private static string StableHash8(string value)
    {
        unchecked
        {
            uint hash = 2166136261;
            foreach (var c in value)
            {
                hash ^= c;
                hash *= 16777619;
            }

            return hash.ToString("x8");
        }
    }
}
