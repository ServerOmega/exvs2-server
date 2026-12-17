using System.Net;
using System.Net.Http.Json;
using Microsoft.JSInterop;
using WebUIInfinite.Shared.Dto.Response;

namespace WebUIInfinite.Client.Services;

/// <summary>[exvs2-lobbies 2026-11-18] Operator setup / settings calls. The password session (if any) lives in this
/// tab's sessionStorage and is sent as X-Operator-Session; a browser on the server's PC needs none.</summary>
public sealed class OperatorApi
{
    public const string SessionHeader = "X-Operator-Session";
    private const string StorageKey = "operatorSession";
    private readonly HttpClient _http;
    private readonly IJSRuntime _js;
    private string? _session;

    public OperatorApi(HttpClient http, IJSRuntime js) { _http = http; _js = js; }

    public OperatorStatusResponse? Status { get; private set; }
    public event Action? Changed;

    private Task? _loading;

    // Callers that arrive while the first read is still running wait for it, so none sends a request without the saved session.
    private Task LoadSession() => _loading ??= ReadSession();

    private async Task ReadSession()
    {
        try { _session = await _js.InvokeAsync<string?>("sessionStorage.getItem", StorageKey); } catch (JSException) { }
    }

    public async Task<OperatorStatusResponse?> RefreshStatus()
    {
        await LoadSession();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "ui/operator/status");
            if (!string.IsNullOrEmpty(_session)) req.Headers.Add(SessionHeader, _session);
            using var res = await _http.SendAsync(req);
            OperatorStatusResponse? body = null;
            try { body = await res.Content.ReadFromJsonAsync<OperatorStatusResponse>(); } catch (System.Text.Json.JsonException) { }
            if (body is not null && !res.IsSuccessStatusCode) body.IsOperator = false;
            Status = body;
        }
        catch (HttpRequestException) { Status = null; }
        Changed?.Invoke();
        return Status;
    }

    public async Task<OperatorLoginResponse> Login(string username, string password)
    {
        var r = await Send<OperatorLoginResponse>(HttpMethod.Post, "ui/operator/login", new { username, password }) ?? new OperatorLoginResponse { Status = "Error" };
        if (r.Success && r.Session is not null) await UseSession(r.Session);
        await RefreshStatus();
        return r;
    }

    /// <summary>[2026-12-17 server accounts] First-time setup: create the admin account (setup code, or the old operator password).</summary>
    public async Task<OperatorLoginResponse> CreateFirstAdmin(string setupCode, string legacyPassword, string username, string password)
    {
        var r = await Send<OperatorLoginResponse>(HttpMethod.Post, "ui/operator/accounts/first-admin", new { setupCode, legacyPassword, username, password })
                ?? new OperatorLoginResponse { Status = "Error" };
        if (r.Success && r.Session is not null) await UseSession(r.Session);
        await RefreshStatus();
        return r;
    }

    /// <summary>Keep a new session (after sign-in, or after changing your own password).</summary>
    public async Task UseSession(string session)
    {
        _session = session;
        try { await _js.InvokeVoidAsync("sessionStorage.setItem", StorageKey, session); } catch (JSException) { }
    }

    /// <summary>What the signed-in operator may do (the server checks again on every request).</summary>
    public bool Can(string? permission) =>
        Status is { IsOperator: true } s && (permission is null || s.IsAdmin || (permission != "admin" && s.Permissions.Contains(permission)));

    public async Task Logout()
    {
        await Send<object>(HttpMethod.Post, "ui/operator/logout", new { });
        _session = null;
        try { await _js.InvokeVoidAsync("sessionStorage.removeItem", StorageKey); } catch (JSException) { }
        await RefreshStatus();
    }

    public Task<OperatorSettingsView?> Settings() => Send<OperatorSettingsView>(HttpMethod.Get, "ui/operator/settings", null);

    /// <summary>POST; a 403 still returns the body (Status "NotOperator").</summary>
    public async Task<T?> Send<T>(HttpMethod method, string url, object? body) where T : class
    {
        await LoadSession();
        using var req = new HttpRequestMessage(method, url);
        if (body is not null) req.Content = JsonContent.Create(body);
        if (!string.IsNullOrEmpty(_session)) req.Headers.Add(SessionHeader, _session);
        try
        {
            using var res = await _http.SendAsync(req);
            if (res.StatusCode == HttpStatusCode.NotFound) return null;
            if (res.Content.Headers.ContentLength == 0) return null;
            return await res.Content.ReadFromJsonAsync<T>();
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or NotSupportedException) { return null; }
    }

    /// <summary>[2026-12-17 2FA] Second sign-in step: the authenticator code or a recovery code.</summary>
    public async Task<OperatorLoginResponse> LoginCode(string pending, string code)
    {
        var r = await Send<OperatorLoginResponse>(HttpMethod.Post, "ui/operator/login-code", new { pending, code }) ?? new OperatorLoginResponse { Status = "Error" };
        if (r.Success && r.Session is not null) await UseSession(r.Session);
        await RefreshStatus();
        return r;
    }

    /// <summary>[2026-12-17 management] Downloads a file that needs the operator session.</summary>
    public async Task<bool> Download(string url, string name)
    {
        await LoadSession();
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrEmpty(_session)) req.Headers.Add(SessionHeader, _session);
        try
        {
            using var res = await _http.SendAsync(req);
            if (!res.IsSuccessStatusCode) return false;
            var bytes = await res.Content.ReadAsByteArrayAsync();
            await _js.InvokeVoidAsync("exvsUi.downloadBase64", name, Convert.ToBase64String(bytes), res.Content.Headers.ContentType?.MediaType);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or JSException) { return false; }
    }

    /// <summary>For the operator's screen (may be on stream): ho•••st:28090. "Show addresses" shows the full value.</summary>
    public static string Mask(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        var u = url.Contains("://") ? url : "http://" + url;
        if (!Uri.TryCreate(u, UriKind.Absolute, out var uri)) return "•••";
        var h = uri.Host;
        var masked = h.Length <= 4 ? new string('•', h.Length) : h[..2] + "•••" + h[^2..];
        return $"{masked}:{uri.Port}";
    }
}
