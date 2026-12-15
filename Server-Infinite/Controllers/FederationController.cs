using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Federation;

namespace ServerInfinite.Controllers;

/// <summary>
/// [exvs2-lobbies 2026-11-20 federation F2/F3] Signed peer API (docs/FEDERATION.md 13). GET /fed/v1/descriptor is public
/// (the self-signed descriptor); every POST must be signed by a configured peer for THIS server (audience), fresh
/// (timestamp), unique (nonce). The source address and any forwarding headers play no part in authentication.
/// </summary>
[ApiController]
[Route("fed/v1")]
public class FederationController : ControllerBase
{
    private readonly FederationNode _node;
    public FederationController(FederationNode node) => _node = node;

    [HttpGet("descriptor")]
    public Task<IActionResult> Descriptor() => Handle("GET", "descriptor");

    /// <summary>Operator view (counters, peers up/down, hop RTT; no player addresses, no keys). Loopback only: the
    /// TCP peer address, never a forwarding header.</summary>
    [HttpGet("status")]
    public IActionResult Status()
    {
        var ip = HttpContext.Connection.RemoteIpAddress;
        if (ip is null || !System.Net.IPAddress.IsLoopback(ip)) return NotFound();
        Response.Headers.CacheControl = "no-store";
        return Content(_node.StatusJson().ToJsonString(), "application/json");
    }

    [HttpPost("{op}")]
    [RequestSizeLimit(Exvs2.Master.Protocol.FedSigning.MaxBodyBytes)]
    public Task<IActionResult> Post(string op) => Handle("POST", op);

    /// <summary>[2026-11-23 T0] Signed, read-only pulls of this server's match log (peers only).</summary>
    [HttpPost("log/{op}")]
    [RequestSizeLimit(Exvs2.Master.Protocol.FedSigning.MaxBodyBytes)]
    public Task<IActionResult> PostLog(string op) => Handle("POST", "log/" + op);

    /// <summary>[2026-12-14 federated friends] Signed friend operations between players' friends homes (docs/FEDERATED-FRIENDS.md).</summary>
    [HttpPost("friends/{op}")]
    [RequestSizeLimit(Exvs2.Master.Protocol.FedSigning.MaxBodyBytes)]
    public Task<IActionResult> PostFriends(string op) => Handle("POST", "friends/" + op);

    private async Task<IActionResult> Handle(string method, string op)
    {
        byte[] body = Array.Empty<byte>();
        if (method == "POST")
        {
            using var ms = new MemoryStream();
            var buf = new byte[8192];
            int n;
            while ((n = await Request.Body.ReadAsync(buf, HttpContext.RequestAborted)) > 0)
            {
                ms.Write(buf, 0, n);
                if (ms.Length > Exvs2.Master.Protocol.FedSigning.MaxBodyBytes) return StatusCode(413);
            }
            body = ms.ToArray();
        }
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in Request.Headers.Where(h => h.Key.StartsWith("X-Fed-", StringComparison.OrdinalIgnoreCase)))
            headers[h.Key] = h.Value.ToString();
        // normalize header names to the canonical spelling the node looks up
        var canon = new Dictionary<string, string>();
        foreach (var name in new[] { Exvs2.Master.Protocol.FedSigning.HeaderServer, Exvs2.Master.Protocol.FedSigning.HeaderAudience,
                     Exvs2.Master.Protocol.FedSigning.HeaderTimestamp, Exvs2.Master.Protocol.FedSigning.HeaderNonce, Exvs2.Master.Protocol.FedSigning.HeaderSignature,
                     FederationNode.HeaderDescSeq })
            if (headers.TryGetValue(name, out var v)) canon[name] = v;
        var r = await _node.HandleAsync(method, FederationNode.Prefix + "/" + op, canon, body, HttpContext.RequestAborted);
        foreach (var kv in r.Headers) Response.Headers[kv.Key] = kv.Value;
        Response.Headers.CacheControl = "no-store";
        return new ContentResult
        {
            StatusCode = r.Status, Content = System.Text.Encoding.UTF8.GetString(r.Body), ContentType = "application/json",
        };
    }
}
