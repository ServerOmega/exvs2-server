using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using ServerInfinite.Common.Friends;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Middlewares;

/// <summary>
/// [2026-11-22 tag keys] Global MVC filter for /tag calls (docs/TAG-KEYS.md). A per-card-server key that was not
/// registered with the shared secret may only act for pilots no other key (or shared-secret card server) is using:
/// the first key to act for a pilot claims it. Shared-secret calls mark their pilots as taken. Other routes are untouched.
/// <para>[2026-11-24 security audit H1] Card proof (X-Pilot-Proof, OnlineTag.PilotProof): a pilot whose card proved
/// itself is bound to that card; then only that card's proof acts for it, through any key, and its claim follows the
/// card. A proof can only bind a pilot the caller could act for under the old rules, so nobody takes over a pilot an
/// older Client is using.</para>
/// </summary>
public sealed class TagKeyScopeFilter : IActionFilter
{
    private readonly TagKeyStore? _keys;
    private readonly bool _sharedActsForKeyed;
    private readonly PilotProofMode _proofMode;
    private readonly int _skew;
    private readonly bool _zeroIdOutOfPrefixes;
    private readonly NonceCache _nonces;
    private readonly bool _sharedAuthority;
    private readonly bool _seededOnly;

    public TagKeyScopeFilter(TagKeyStore? keys = null, Microsoft.Extensions.Options.IOptions<ServerInfinite.Models.Config.CardServerConfig>? options = null,
        NonceCache? nonces = null)
    {
        _keys = keys;
        var t = options?.Value.OnlineTag;
        _sharedActsForKeyed = t?.SharedSecretActsForKeyedCardServers ?? false;
        _proofMode = t is null ? PilotProofMode.Off : PilotProof.ParseMode(t.PilotProof);
        _skew = Math.Clamp(t?.PilotProofMaxSkewSeconds ?? 300, 30, 3600);
        _zeroIdOutOfPrefixes = t?.ZeroIdKeysStayOutOfServerPrefixes ?? false;
        _nonces = nonces ?? new NonceCache();
        _sharedAuthority = options?.Value.Friends.Shared.Mode == "authority";
        _seededOnly = options?.Value.Friends.Shared.RequireSeededIdentities ?? true;
    }

    /// <summary>Test aid.</summary>
    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;

    public void OnActionExecuting(ActionExecutingContext context)
    {
        if (_keys is null) return;
        var http = context.HttpContext;
        if (http.Items[TagCaller.ItemKey] is not TagCaller caller) return;
        var pilots = TagKeyScope.ActingPilots(context.ActionArguments);

        Dictionary<uint, string> proofs = new();
        var priorBindings = new Dictionary<uint, string>();
        if (_proofMode != PilotProofMode.Off && http.Request.Headers.TryGetValue(PilotProof.Header, out var hv) && hv.Count > 0)
        {
            var checkedProofs = PilotProof.CheckAll(hv.ToString(), http.Request.Method, http.Request.Path.Value ?? "",
                http.Items[PilotProof.BodyHashItem] as string, Now(), _skew, _nonces, out var perr);
            if (checkedProofs is null)
            {
                Refuse(context, "pilot-proof-invalid", perr == "clock"
                    ? "The card proof's time is too far from this matchmaker's clock. Check the PC's clock."
                    : "The card proof on this request is not valid (" + perr + ").", "proof-invalid");
                return;
            }
            proofs = checkedProofs;
        }

        foreach (var p in pilots)
        {
            string? bound = _proofMode == PilotProofMode.Off ? null : _keys.BindingOf(p);
            proofs.TryGetValue(p, out var proved);
            if (_sharedAuthority)
            {
                try
                {
                    var authority = http.RequestServices.GetRequiredService<ServerInfinite.Common.Friends.SharedFriendAuthority>();
                    // Seed ownership also protects against squatting via another /tag action before first friends use.
                    if (_seededOnly || context.Controller is ServerInfinite.Controllers.FriendsController || authority.IsSeeded(p))
                    {
                        if (proved is null)
                        {
                            Refuse(context, "friends-proof-required", "This seeded pilot requires its card proof.", "proof-required");
                            return;
                        }
                        var enrollment = context.Controller is ServerInfinite.Controllers.FriendsController && !authority.IsSeeded(p)
                            ? FriendEnrollment.Verify(http,
                                http.RequestServices.GetRequiredService<IOptions<CardServerConfig>>().Value,
                                p, proved) : null;
                        authority.ValidateIdentity(p, proved, enrollment);
                        if (enrollment is not null) http.Items[FriendEnrollment.GrantItem] = enrollment;
                    }
                }
                catch (ServerInfinite.Common.Friends.SharedFriendsException ex)
                {
                    Refuse(context, ex.Error, ex.Message, "pilot-claimed", ex.Status);
                    return;
                }
            }
            if (bound is not null)
            {
                if (proved is null)
                {
                    Refuse(context, "pilot-proof-required", "This player's card signs its requests on this matchmaker, and this one wasn't signed. Update the Client.", "proof-required");
                    return;
                }
                if (proved != bound)
                {
                    Refuse(context, "pilot-proof-mismatch", "This player belongs to another card on this matchmaker.", "pilot-claimed");
                    return;
                }
                if (caller.Key is { } k) _keys.TakeClaim(k.Id, p);   // the card is here: its claim moves with it
                priorBindings[p] = bound;
                continue;
            }
            if (proved is null && _proofMode == PilotProofMode.Require && caller.Key is { Trusted: false, ServerId: 0 })
            {
                Refuse(context, "pilot-proof-required", "This matchmaker needs a card proof for every player. Update the Client.", "proof-required");
                return;
            }
            if (!OldRules(context, caller, p)) return;
            if (proved is not null) _keys.Bind(p, proved);   // first proof binds (cap per card: then the old rules stay)
        }
        http.Items[PilotProof.VerifiedItem] = proofs;
        http.Items[FriendEnrollment.PriorBindingsItem] = priorBindings;
    }

    /// <summary>The pre-2026-11-24 rules for one pilot (plus the claim caps and the server-id-0 prefix rule).</summary>
    private bool OldRules(ActionExecutingContext context, TagCaller caller, uint p)
    {
        if (caller.Key is null)
        {
            // [2026-11-23 fed-release] the shared secret no longer acts for a card server that has its own key (its
            // prefixed pilots): before, anyone with the shared secret could claim results, invites or presence for them
            // (OnlineTag.SharedSecretActsForKeyedCardServers = true restores that)
            if (!_sharedActsForKeyed && !_keys!.SharedSecretMayActFor(p))
            {
                Refuse(context, "pilot-not-yours", "This player's card server uses its own key on this matchmaker; the shared secret can't act for it.", "pilot-claimed");
                return false;
            }
            _keys!.NoteLegacyPilot(p);
            return true;
        }
        if (!caller.Restricted) return true;
        // [2026-11-23 fed-lab] a wire pilot id carries its card server's id (ServerId * PilotId.Block + card): a key
        // registered for server id S never acts for another server id's pilots, even ones nobody used yet (else it
        // could squat a pilot first and lock its real card server out). Ids below one block are unprefixed (server id 0
        // card servers) and keep the first-use rule.
        if (caller.Key.ServerId > 0 && p >= PilotId.Block && p / (uint)PilotId.Block != (uint)caller.Key.ServerId)
        {
            Refuse(context, "pilot-not-yours", "This player id belongs to another card server id, not the one this key was registered for.", "pilot-claimed");
            return false;
        }
        // [2026-11-24 security audit H1] the same the other way round: a key without a server id (exvs2-client) never
        // acts for a prefix another card server uses here (OnlineTag.ZeroIdKeysStayOutOfServerPrefixes)
        if (_zeroIdOutOfPrefixes && caller.Key.ServerId == 0 && p >= PilotId.Block && _keys!.ServerIdInUse((int)(p / (uint)PilotId.Block)))
        {
            Refuse(context, "pilot-not-yours", "This player id belongs to a card server with its own server id on this matchmaker.", "pilot-claimed");
            return false;
        }
        switch (_keys!.CheckPilot(caller.Key.Id, p))
        {
            case TagPilotCheck.ClaimedByOther:
                // card servers treat 401/403 as "secret rejected": this header says it is only this player
                Refuse(context, "pilot-claimed", "This player is in use by another card server on this matchmaker. Ask the operator to release it.", "pilot-claimed");
                return false;
            case TagPilotCheck.KeyFull:
                Refuse(context, "pilot-limit", "This card server key already acts for as many players as this matchmaker allows. Ask the operator.", "pilot-claimed");
                return false;
            case TagPilotCheck.StoreFull:
                Refuse(context, "pilot-store-full", "This matchmaker can't take more players right now. Ask the operator.", "pilot-claimed", 503);
                return false;
        }
        return true;
    }

    private static void Refuse(ActionExecutingContext context, string error, string message, string header, int status = StatusCodes.Status403Forbidden)
    {
        context.HttpContext.Response.Headers["X-Tag-Key"] = header;
        context.Result = new ObjectResult(new { ok = false, error, message }) { StatusCode = status };
    }

    public void OnActionExecuted(ActionExecutedContext context) { }
}
