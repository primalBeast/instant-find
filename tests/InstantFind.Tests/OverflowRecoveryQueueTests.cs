using InstantFind.Services;
using Xunit;

namespace InstantFind.Tests;

public class OverflowRecoveryQueueTests
{
    [Fact]
    public void Second_enqueue_while_running_is_kept_not_dropped()
    {
        var q = new OverflowRecoveryQueue();
        Assert.True(q.Enqueue(@"C:\"));
        Assert.True(q.IsRunning);

        // Overflow while recovery is in flight must stay queued.
        Assert.False(q.Enqueue(@"D:\"));
        Assert.Equal(2, q.PendingCount);

        Assert.True(q.TryDequeue(out var first));
        Assert.Equal(@"C:\", first);
        Assert.True(q.TryDequeue(out var second));
        Assert.Equal(@"D:\", second);
        Assert.False(q.TryDequeue(out _));
        Assert.False(q.IsRunning);
        Assert.Equal(0, q.PendingCount);
    }

    [Fact]
    public void Duplicate_root_is_coalesced()
    {
        var q = new OverflowRecoveryQueue();
        Assert.True(q.Enqueue(@"C:\Data"));
        Assert.False(q.Enqueue(@"C:\Data"));
        Assert.Equal(1, q.PendingCount);
        Assert.True(q.TryDequeue(out var root));
        Assert.Equal(@"C:\Data", root);
        Assert.False(q.TryDequeue(out _));
    }

    [Fact]
    public void Null_root_is_queued_as_all_roots_token()
    {
        var q = new OverflowRecoveryQueue();
        Assert.True(q.Enqueue(null));
        Assert.True(q.TryDequeue(out var root));
        Assert.Equal("*", root);
    }
}
