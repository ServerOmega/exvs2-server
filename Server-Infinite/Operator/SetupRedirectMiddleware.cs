using Microsoft.Extensions.Options;
using ServerInfinite.Models.Config;
using WebUIInfinite.Shared.Setup;

namespace ServerInfinite.Operator;

/// <summary>
/// [exvs2-lobbies 2026-11-18] First page load of the web UI from the server's PC while setup is incomplete → 302 to
/// /setup. A password operator's session lives in the tab (not sent with page loads), so the web app redirects those
/// itself (MainLayout). Players and remote visitors are never redirected; API, game and static routes never are.
/// </summary>
public sealed class SetupRedirectMiddleware
{
    private readonly RequestDelegate _next;

    public SetupRedirectMiddleware(RequestDelegate next) => _next = next;

    public Task InvokeAsync(HttpContext ctx, IOptions<CardServerConfig> options, OperatorAccess access)
    {
        var req = ctx.Request;
        // [2026-12-17 server accounts] With no admin account yet, this PC's browser also goes to /setup (create the admin
        // with the setup code), even on a server that finished setup before accounts existed.
        var firstAdmin = access.NeedsFirstAdmin && OperatorAccess.IsLoopbackAddress(ctx.Connection.RemoteIpAddress);
        if ((!options.Value.WebSetup.Completed || firstAdmin)
            && SetupRedirectRules.IsPageRequest(req.Method, req.Headers.Accept.ToString())
            && SetupRedirectRules.ShouldRedirect(req.Path.Value, firstAdmin || access.Can(ctx, OperatorPermissions.Settings), false))
        {
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Redirect(req.PathBase.Add(SetupRedirectRules.SetupPath).Value!);
            return Task.CompletedTask;
        }
        return _next(ctx);
    }
}
