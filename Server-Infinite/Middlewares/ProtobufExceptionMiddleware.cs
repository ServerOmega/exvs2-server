using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using ProtoBuf;
using ServerInfinite.Lobbies;

namespace ServerInfinite.Middlewares;

/// <summary>
/// POST /match and /mms: buffer the body, then turn protobuf parse failures into HTTP 400 so Kestrel
/// does not return 500 and then trip "Reading is already in progress" while draining the request.
/// </summary>
public static class ProtobufExceptionGuard
{
    public static IApplicationBuilder UseProtobufExceptionGuard(this IApplicationBuilder app) =>
        app.Use(async (ctx, next) =>
        {
            var isMatch = HttpMethods.IsPost(ctx.Request.Method) &&
                          NetworkAccess.IsMatchPath(ctx.Request.Path.Value);
            if (isMatch)
            {
                const int maxMatchBody = 256 * 1024;
                var size = ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
                if (size is { IsReadOnly: false }) size.MaxRequestBodySize = maxMatchBody;
                if (ctx.Request.ContentLength is { } len && len > maxMatchBody)
                {
                    ctx.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                    ctx.Response.ContentLength = 0;
                    return;
                }
                ctx.Request.EnableBuffering(bufferThreshold: 64 * 1024, bufferLimit: maxMatchBody);
                // Eagerly fill the rewindable buffer so a mid-parse throw does not leave Kestrel mid-read.
                try { await ctx.Request.Body.CopyToAsync(Stream.Null, ctx.RequestAborted); }
                catch (IOException)
                {
                    ctx.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                    ctx.Response.ContentLength = 0;
                    return;
                }
                if (ctx.Request.Body.CanSeek && ctx.Request.Body.Length > maxMatchBody)
                {
                    ctx.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                    ctx.Response.ContentLength = 0;
                    return;
                }
                ctx.Request.Body.Position = 0;
            }

            try
            {
                await next();
            }
            catch (Exception ex) when (isMatch && !ctx.Response.HasStarted && IsProtobufFailure(ex))
            {
                await Drain(ctx);
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                ctx.Response.ContentLength = 0;
            }
        });

    internal static bool IsProtobufFailure(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is ProtoException) return true;
            // [2026-11-22 bug hunt] a body cut off mid-message or random bytes: protobuf-net's reader throws plain
            // EndOfStreamException / OverflowException / … (not ProtoException), which used to become a 500.
            // Only failures while READING the request count (a response-writing failure stays a 500).
            if (e.StackTrace?.Contains("ProtoBuf.ProtoReader", StringComparison.Ordinal) == true) return true;
            if (e is FormatException && e.Message.Contains("protobuf", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static async Task Drain(HttpContext ctx)
    {
        try
        {
            if (ctx.Request.Body.CanSeek) ctx.Request.Body.Position = 0;
            await ctx.Request.Body.CopyToAsync(Stream.Null, ctx.RequestAborted);
        }
        catch (Exception)
        {
            // Already closed or drained; the status code still has to be 400.
        }
    }
}

/// <summary>MVC hook for the same protobuf failures, so model binding does not become an unhandled 500.</summary>
public sealed class ProtobufExceptionFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        var req = context.HttpContext.Request;
        if (!HttpMethods.IsPost(req.Method) || !NetworkAccess.IsMatchPath(req.Path.Value)) return;
        if (!ProtobufExceptionGuard.IsProtobufFailure(context.Exception)) return;
        context.Result = new StatusCodeResult(StatusCodes.Status400BadRequest);
        context.ExceptionHandled = true;
    }
}
