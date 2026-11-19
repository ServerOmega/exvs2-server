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
        if (!options.Value.WebSetup.Completed
            && SetupRedirectRules.IsPageRequest(req.Method, req.Headers.Accept.ToString())
            && SetupRedirectRules.ShouldRedirect(req.Path.Value, access.IsOperator(ctx.Connection.RemoteIpAddress, req.Headers[OperatorAccess.SessionHeader].FirstOrDefault()), false))
        {
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Redirect(req.PathBase.Add(SetupRedirectRules.SetupPath).Value!);
            return Task.CompletedTask;
        }
        return _next(ctx);
    }
}
