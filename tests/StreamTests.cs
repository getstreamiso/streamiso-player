namespace StreamIso.Player.Tests;

public class StreamTests
{
    [Fact]
    public void PortsGoBackAndEndWhenAllAreTaken()
    {
        var ports = new RtcPorts(52001, 52004);
        Assert.Equal(52002, ports.Take());
        Assert.Equal(52004, ports.Take());
        Assert.Throws<InvalidOperationException>(() => ports.Take());
        ports.Release(52002);
        Assert.Equal(52002, ports.Take());
    }

    [Theory]
    [InlineData(1, 0, 24, false)]  // alone: a new encoder, the picture at once
    [InlineData(2, 0, 24, true)]   // with others: their picture goes on
    [InlineData(3, 24, 24, true)]
    [InlineData(2, 250, 24, false)] // the next one is ten seconds away
    public void ANewViewerDoesNotCutTheOthers(int connected, int keyInterval, int rate, bool wait) =>
        Assert.Equal(wait, KeyframeRequests.CanWait(connected, keyInterval, rate));

    [Fact]
    public void KeyframeRequestsAreAnsweredAFewTimes()
    {
        var r = new KeyframeRequests();
        var t = TimeSpan.FromSeconds(100);
        r.Sent(t);
        Assert.False(r.Take(t + TimeSpan.FromMilliseconds(300)));
        Assert.True(r.Take(t + TimeSpan.FromMilliseconds(500)));
        Assert.True(r.Take(t + TimeSpan.FromMilliseconds(600)));
        Assert.False(r.Take(t + TimeSpan.FromMilliseconds(700)));
        Assert.True(r.Take(t + TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void SessionsShareTheEncodersThreads()
    {
        var t = new Tuning { Threads = 4 };
        Assert.Equal(4, Broadcaster.Share(t, 1).Threads);
        Assert.Equal(2, Broadcaster.Share(t, 2).Threads);
        Assert.Equal(1, Broadcaster.Share(t, 8).Threads);
        Assert.Equal(1500, Broadcaster.Capped(t, 1500).Bitrate);
        Assert.Equal(4000, Broadcaster.Capped(t, 0).Bitrate);
    }
}
