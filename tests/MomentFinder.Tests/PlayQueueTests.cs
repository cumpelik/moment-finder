using MomentFinder.Memories;

namespace MomentFinder.Tests;

/// <summary>The order of a show that never stands and waits: a late shot gives way, comes right after, and is left out when late twice.</summary>
public class PlayQueueTests
{
    private static PlayQueue<string> Queue(params string[] shots) => new(shots);

    [Fact]
    public void ReadyShotsPlayInTheirOrder()
    {
        var q = Queue("a", "b", "c");
        Assert.Equal("a", q.Next);
        Assert.Equal("a", q.Take(_ => true, _ => true, false, out var prepared));
        Assert.True(prepared);
        Assert.Equal("b", q.Take(_ => true, _ => true, false, out _));
        Assert.Equal((2, 3), (q.Position, q.Count));
        Assert.Equal("c", q.Take(_ => true, _ => true, false, out _));
        Assert.True(q.IsDone);
        Assert.Null(q.Take(_ => true, _ => true, true, out _));
    }

    [Fact]
    public void TheNextOneNotReadyYetIsWaitedForALittle()
    {
        var q = Queue("a", "b");
        // Not ready, nobody waited yet: hold the current one.
        Assert.Null(q.Take(_ => false, _ => true, false, out _));
        // It is on this computer, so it comes in a moment: nothing plays in its place even after the wait.
        Assert.Null(q.Take(_ => false, _ => true, true, out _));
        Assert.Equal("a", q.Take(s => s == "a", _ => true, true, out var prepared));
        Assert.True(prepared);
    }

    [Fact]
    public void ALateOneGivesWayAndComesRightAfter()
    {
        var q = Queue("cloud", "local1", "local2");
        bool Quick(string s) => s.StartsWith("local");
        // The one from the cloud is not here when its turn comes: the first one that can play in a moment plays.
        Assert.Equal("local1", q.Take(_ => false, Quick, true, out var prepared));
        Assert.False(prepared);
        // Its turn again, and it came meanwhile.
        Assert.Equal("cloud", q.Next);
        Assert.Equal("cloud", q.Take(s => s == "cloud", Quick, false, out prepared));
        Assert.True(prepared);
        Assert.Equal("local2", q.Take(_ => true, Quick, false, out _));
        Assert.Empty(q.Dropped);
    }

    [Fact]
    public void LateTwiceIsLeftOut()
    {
        var q = Queue("never", "local1", "local2", "local3");
        bool Quick(string s) => s.StartsWith("local");
        Assert.Equal("local1", q.Take(_ => false, Quick, true, out _));
        Assert.Equal("local2", q.Take(_ => false, Quick, true, out _));
        Assert.Equal(["never"], q.Dropped);
        Assert.Equal("local3", q.Next);
        // Left out of the count too: three shots, the second on screen.
        Assert.Equal((2, 3), (q.Position, q.Count));
    }

    [Fact]
    public void OneWorthWaitingForIsNeverLeftOut()
    {
        // A view of a 360 video being made: whatever is quick plays meanwhile, and it comes when it is made.
        var q = new PlayQueue<string>(["view", "local1", "local2", "local3"], s => s == "view");
        bool Quick(string s) => s.StartsWith("local");
        Assert.Equal("local1", q.Take(_ => false, Quick, true, out _));
        Assert.Equal("local2", q.Take(_ => false, Quick, true, out _));
        Assert.Equal("local3", q.Take(_ => false, Quick, true, out _));
        Assert.Empty(q.Dropped);
        Assert.Equal("view", q.Take(s => s == "view", Quick, false, out var prepared));
        Assert.True(prepared);
    }

    [Fact]
    public void NothingThatCanPlayMeansWaiting()
    {
        var q = Queue("cloud1", "cloud2");
        Assert.Null(q.Take(_ => false, _ => false, true, out _));
        Assert.Empty(q.Dropped);
        Assert.Equal("cloud1", q.Next);
    }

    [Fact]
    public void BackBringsTheOneBeforeAgain()
    {
        var q = Queue("a", "b", "c");
        q.Take(_ => true, _ => true, false, out _);
        Assert.False(q.CanGoBack);
        Assert.False(q.Back());
        q.Take(_ => true, _ => true, false, out _);
        Assert.True(q.Back());
        Assert.Equal("a", q.Skip());
        Assert.Equal("b", q.Skip());
        Assert.Equal("c", q.Next);
    }

    [Fact]
    public void OneThatDoesNotOpenIsLeftOut()
    {
        var q = Queue("a", "broken", "c");
        q.Take(_ => true, _ => true, false, out _);
        q.Drop("broken");
        Assert.Equal("c", q.Next);
        Assert.Equal(["broken"], q.Dropped);
    }
}
