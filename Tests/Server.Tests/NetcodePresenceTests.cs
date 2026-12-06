using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Controllers;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Server.Tests;

// [2026-12-06] POST /tag/presence takes the netcode settings fingerprint from the body, else from the
// X-Exvs2-Netcode-Profile header; a malformed value counts as missing.
public class NetcodePresenceTests
{
    private const string A = "n1-aaf61b1ad1ca268f";
    private const string B = "n1-0123456789abcdef";

    private static PresenceController Ctl(PlayerPresenceStore store, string? header)
    {
        var http = new DefaultHttpContext();
        if (header != null) http.Request.Headers[NetcodeFingerprint.Header] = header;
        return new PresenceController(store) { ControllerContext = new ControllerContext { HttpContext = http } };
    }

    [Fact]
    public void PresenceTakesTheBodyThenAValidHeader()
    {
        var store = new PlayerPresenceStore();
        Ctl(store, B).Post(new PresenceReport { PilotId = 7, NetcodeProfile = A });
        Assert.Equal(A, store.LastNetcodeOf(7));        // body wins
        Ctl(store, B).Post(new PresenceReport { PilotId = 7 });
        Assert.Equal(B, store.LastNetcodeOf(7));        // header when the body has none
        Ctl(store, "n1-bad").Post(new PresenceReport { PilotId = 7, NetcodeProfile = "also-bad" });
        Assert.Null(store.LastNetcodeOf(7));            // both malformed = missing
    }
}
