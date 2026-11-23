using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using ServerInfinite.Matchmaking;

namespace ServerInfinite.Middlewares;

/// <summary>
/// [2026-11-22 tag keys] Global MVC filter for /tag calls (docs/TAG-KEYS.md). A per-card-server key that was not
/// registered with the shared secret may only act for pilots no other key (or shared-secret card server) is using:
/// the first key to act for a pilot claims it. Shared-secret calls mark their pilots as taken. Other routes are untouched.
/// </summary>
public sealed class TagKeyScopeFilter : IActionFilter
{
    private readonly TagKeyStore? _keys;
    private readonly bool _sharedActsForKeyed;

    public TagKeyScopeFilter(TagKeyStore? keys = null, Microsoft.Extensions.Options.IOptions<ServerInfinite.Models.Config.CardServerConfig>? options = null)
    {
        _keys = keys;
        _sharedActsForKeyed = options?.Value.OnlineTag.SharedSecretActsForKeyedCardServers ?? false;
    }

    public void OnActionExecuting(ActionExecutingContext context)
    {
        if (_keys is null) return;
        if (context.HttpContext.Items[TagCaller.ItemKey] is not TagCaller caller) return;
        var pilots = TagKeyScope.ActingPilots(context.ActionArguments);
        if (caller.Key is null)
        {
            // [2026-11-23 fed-release] the shared secret no longer acts for a card server that has its own key (its
            // prefixed pilots): before, anyone with the shared secret could claim results, invites or presence for them
            // (OnlineTag.SharedSecretActsForKeyedCardServers = true restores that)
            if (!_sharedActsForKeyed)
                foreach (var p in pilots)
                    if (!_keys.SharedSecretMayActFor(p))
                    {
                        context.HttpContext.Response.Headers["X-Tag-Key"] = "pilot-claimed";
                        context.Result = new ObjectResult(new
                        {
                            ok = false, error = "pilot-not-yours",
                            message = "This player's card server uses its own key on this matchmaker; the shared secret can't act for it.",
                        }) { StatusCode = StatusCodes.Status403Forbidden };
                        return;
                    }
            foreach (var p in pilots) _keys.NoteLegacyPilot(p);
            return;
        }
        if (!caller.Restricted) return;
        foreach (var p in pilots)
        {
            // [2026-11-23 fed-lab] a wire pilot id carries its card server's id (ServerId * PilotId.Block + card): a key
            // registered for server id S never acts for another server id's pilots, even ones nobody used yet (else it
            // could squat a pilot first and lock its real card server out). Ids below one block are unprefixed (server id 0
            // card servers) and keep the first-use rule.
            if (caller.Key.ServerId > 0 && p >= PilotId.Block && p / (uint)PilotId.Block != (uint)caller.Key.ServerId)
            {
                context.HttpContext.Response.Headers["X-Tag-Key"] = "pilot-claimed";
                context.Result = new ObjectResult(new
                {
                    ok = false, error = "pilot-not-yours",
                    message = "This player id belongs to another card server id, not the one this key was registered for.",
                }) { StatusCode = StatusCodes.Status403Forbidden };
                return;
            }
            if (_keys.CheckPilot(caller.Key.Id, p) == TagPilotCheck.ClaimedByOther)
            {
                // card servers treat 401/403 as "secret rejected": this header says it is only this player
                context.HttpContext.Response.Headers["X-Tag-Key"] = "pilot-claimed";
                context.Result = new ObjectResult(new
                {
                    ok = false, error = "pilot-claimed",
                    message = "This player is in use by another card server on this matchmaker. Ask the operator to release it.",
                }) { StatusCode = StatusCodes.Status403Forbidden };
                return;
            }
        }
    }

    public void OnActionExecuted(ActionExecutedContext context) { }
}
