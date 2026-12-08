using ServerInfinite.Federation;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>[2026-12-08 refusing peer] A peer that serves its descriptor but refuses our signed calls (it has not added us
/// yet) must not be called on every round, and must be used again as soon as it answers.</summary>
public class FedRefusingPeerTests
{
    [Fact]
    public async Task RefusingPeer_IsAskedWithBackoff_AndComesBack()
    {
        var w = new FedWorld();
        var a = w.Add("a", 21);
        var b = w.Add("b", 22);
        var c = w.Add("c", 23);
        w.Start();
        var toC = 0;
        var toB = 0;
        a.Node.DropOutgoing = (peer, path) =>
        {
            if (path != "/tickets") return false;
            if (peer == c.Key.ServerId) { Interlocked.Increment(ref toC); return true; }
            if (peer == b.Key.ServerId) Interlocked.Increment(ref toB);
            return false;
        };

        for (var i = 0; i < 20; i++) await a.Node.TickAsync(CancellationToken.None);

        Assert.Equal(20, toB);                // the peer that answers is asked every round
        Assert.InRange(toC, 3, 3);            // the refusing one: three tries, then backoff
        Assert.False(a.Node.PeerUp(c.Key.ServerId));
        Assert.True(a.Node.PeerUp(b.Key.ServerId));
        Assert.Contains(a.Log, l => l.Contains("does not take our tickets"));

        // it adds us: once the backoff has passed the next round reaches it and it is up again
        a.Node.DropOutgoing = null;
        w.Offset += FederationNode.RefusingPeerRetrySeconds + 1;
        await a.Node.TickAsync(CancellationToken.None);
        Assert.True(a.Node.PeerUp(c.Key.ServerId));
        Assert.Contains(a.Log, l => l.Contains("answers again"));
    }

    [Fact]
    public async Task RefusingPeer_SignedCallToUs_EndsBackoffAtOnce()
    {
        var w = new FedWorld();
        var a = w.Add("a", 31);
        var c = w.Add("c", 33);
        w.Start();
        a.Node.DropOutgoing = (peer, path) => path == "/tickets";
        for (var i = 0; i < 5; i++) await a.Node.TickAsync(CancellationToken.None);
        Assert.False(a.Node.PeerUp(c.Key.ServerId));

        // c pushes to a (signed): a tries c again on its very next round, no wait for the backoff
        a.Node.DropOutgoing = null;
        await c.Node.TickAsync(CancellationToken.None);
        await a.Node.TickAsync(CancellationToken.None);
        Assert.True(a.Node.PeerUp(c.Key.ServerId));
    }
}
