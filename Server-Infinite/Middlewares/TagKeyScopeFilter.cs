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

    public TagKeyScopeFilter(TagKeyStore? keys = null) => _keys = keys;

    public void OnActionExecuting(ActionExecutingContext context)
    {
        if (_keys is null) return;
        if (context.HttpContext.Items[TagCaller.ItemKey] is not TagCaller caller) return;
        var pilots = TagKeyScope.ActingPilots(context.ActionArguments);
        if (caller.Key is null)
        {
            foreach (var p in pilots) _keys.NoteLegacyPilot(p);
            return;
        }
        if (!caller.Restricted) return;
        foreach (var p in pilots)
        {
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
