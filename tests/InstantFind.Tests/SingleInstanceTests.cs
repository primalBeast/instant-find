using System.Threading;
using InstantFind.Services;
using Xunit;

namespace InstantFind.Tests;

public class SingleInstanceTests
{
    [Fact]
    public void BuildMutexName_is_per_user_stable_and_valid()
    {
        var alice = SingleInstance.BuildMutexName("alice");
        var bob = SingleInstance.BuildMutexName("bob");

        Assert.NotEqual(alice, bob);
        Assert.Equal(alice, SingleInstance.BuildMutexName("alice"));
        Assert.StartsWith(SingleInstance.MutexPrefix, alice);
        Assert.EndsWith("alice", alice);

        var domain = SingleInstance.BuildMutexName(@"CONTOSO\alice");
        Assert.Equal(domain, SingleInstance.BuildMutexName(@"CONTOSO\alice"));
        Assert.NotEqual(alice, domain);
        Assert.Equal(1, Count(domain, '\\'));
        Assert.StartsWith(@"Local\", domain);
        Assert.Contains("CONTOSO_alice", domain);
        AssertNoControls(domain);

        var messy = SingleInstance.BuildMutexName("a\tb\n\0");
        Assert.Equal(1, Count(messy, '\\'));
        Assert.Contains("a_b__", messy);
        AssertNoControls(messy);

        Assert.Equal(SingleInstance.BuildMutexName(null), SingleInstance.BuildMutexName(""));
        Assert.Equal(SingleInstance.BuildMutexName(null), SingleInstance.BuildMutexName("   "));
        Assert.EndsWith("unknown", SingleInstance.BuildMutexName(null));
    }

    [Fact]
    public void BuildEventName_pairs_with_the_same_user_and_stays_valid()
    {
        var mutex = SingleInstance.BuildMutexName("alice");
        var ev = SingleInstance.BuildEventName("alice");

        Assert.StartsWith(SingleInstance.EventPrefix, ev);
        Assert.NotEqual(mutex, ev);
        Assert.Equal(ev, SingleInstance.BuildEventName("alice"));
        Assert.NotEqual(ev, SingleInstance.BuildEventName("bob"));
        Assert.Equal(1, Count(ev, '\\'));
        Assert.EndsWith("alice", ev);
        AssertNoControls(ev);
    }

    [Fact]
    public void BuildMutexName_long_keys_stay_bounded_distinct_and_stable()
    {
        var tailA = new string('n', 240) + "aaa";
        var tailB = new string('n', 240) + @"bbb\";

        var a = SingleInstance.BuildMutexName(tailA);
        var b = SingleInstance.BuildMutexName(tailB);

        Assert.Equal(a, SingleInstance.BuildMutexName(tailA));
        Assert.NotEqual(a, b);
        Assert.True(a.Length <= 260);
        Assert.True(b.Length <= 260);
        Assert.Equal(1, Count(a, '\\'));
        Assert.Equal(1, Count(b, '\\'));
        AssertNoControls(a);
        AssertNoControls(b);
    }

    [Fact]
    public void TryAcquireMutex_second_thread_fails_until_release()
    {
        var name = SingleInstance.BuildMutexName("unit-" + Guid.NewGuid().ToString("N"));
        Assert.True(SingleInstance.TryAcquireMutex(name, out var first));
        Assert.NotNull(first);
        try
        {
            Assert.False(AcquireOnOtherThread(name));

            first!.ReleaseMutex();
            first.Dispose();
            first = null;

            Assert.True(SingleInstance.TryAcquireMutex(name, out var again));
            again!.ReleaseMutex();
            again.Dispose();
        }
        finally
        {
            if (first is not null)
            {
                first.ReleaseMutex();
                first.Dispose();
            }
        }
    }

    [Fact]
    public void TryAcquireMutex_abandoned_mutex_is_acquired()
    {
        var name = SingleInstance.BuildMutexName("abandon-" + Guid.NewGuid().ToString("N"));
        var ready = new ManualResetEventSlim(false);
        Mutex? abandoned = null;
        var owner = new Thread(() =>
        {
            abandoned = new Mutex(false, name);
            abandoned.WaitOne();
            ready.Set();
        })
        {
            IsBackground = true
        };
        owner.Start();
        Assert.True(ready.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(owner.Join(TimeSpan.FromSeconds(5)));

        Assert.True(SingleInstance.TryAcquireMutex(name, out var acquired));
        Assert.NotNull(acquired);
        try
        {
            Assert.False(AcquireOnOtherThread(name));
        }
        finally
        {
            acquired!.ReleaseMutex();
            acquired.Dispose();
            abandoned?.Dispose();
        }
    }

    [Fact]
    public void TrySignal_wakes_a_listener_when_named_events_are_supported()
    {
        var name = SingleInstance.BuildEventName("signal-" + Guid.NewGuid().ToString("N"));
        EventWaitHandle? listener = null;
        try
        {
            listener = new EventWaitHandle(false, EventResetMode.AutoReset, name);
        }
        catch (PlatformNotSupportedException)
        {
            return;
        }

        var signaled = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            if (listener.WaitOne(TimeSpan.FromSeconds(3)))
                signaled.Set();
        })
        {
            IsBackground = true
        };
        thread.Start();

        try
        {
            Assert.True(SingleInstance.TrySignal(name));
            Assert.True(signaled.Wait(TimeSpan.FromSeconds(3)));
        }
        finally
        {
            thread.Join(TimeSpan.FromSeconds(3));
            listener.Dispose();
        }
    }

    private static bool AcquireOnOtherThread(string name)
    {
        bool? acquired = null;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                acquired = SingleInstance.TryAcquireMutex(name, out var other);
                other?.Dispose();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        })
        {
            IsBackground = true
        };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(5)));
        if (error is not null)
            throw error;
        return acquired ?? throw new InvalidOperationException("Acquire thread did not finish.");
    }

    private static int Count(string value, char c)
    {
        var n = 0;
        foreach (var ch in value)
        {
            if (ch == c)
                n++;
        }
        return n;
    }

    private static void AssertNoControls(string value)
    {
        foreach (var c in value)
            Assert.False(char.IsControl(c));
    }
}
