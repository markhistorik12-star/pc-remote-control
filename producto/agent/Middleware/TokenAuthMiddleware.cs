using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using PCRemote.Agent.Services;

namespace PCRemote.Agent.Middleware;

public class TokenAuthMiddleware
{
    private const int MaxFailedAttemptsPerIp = 8;
    private const int MaxGlobalFailedAttempts = 24;
    private static readonly TimeSpan WindowDuration = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(1);

    private sealed record AttemptTracker(int Count, DateTime WindowStartUtc, DateTime LockedUntilUtc);

    private readonly ConcurrentDictionary<string, AttemptTracker> _failedByIp = new(StringComparer.Ordinal);
    private readonly object _globalRateLock = new();
    private AttemptTracker _globalTracker = new(0, DateTime.MinValue, DateTime.MinValue);
    private readonly RequestDelegate _next;
    private readonly AgentConfigService _config;
    private long _requestCounter;

    public TokenAuthMiddleware(RequestDelegate next, AgentConfigService config)
    {
        _next = next;
        _config = config;
    }

    public static bool IsAllowedHostHeader(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return true;
        var clean = host.Trim().Trim('[', ']');
        if (clean.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (IPAddress.TryParse(clean, out _)) return true;

        var machine = Environment.MachineName;
        if (!string.IsNullOrWhiteSpace(machine) &&
            (clean.Equals(machine, StringComparison.OrdinalIgnoreCase) ||
             clean.Equals($"{machine}.local", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["X-Frame-Options"] = "DENY";

        // DNS Rebinding defense: reject requests carrying arbitrary external domain Host headers
        var reqHost = context.Request.Host.Host;
        if (!IsAllowedHostHeader(reqHost))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                success = false,
                message = "Encabezado Host no permitido"
            }));
            return;
        }

        if (HttpMethods.IsOptions(context.Request.Method))
        {
            await _next(context);
            return;
        }

        var path = context.Request.Path.Value?.ToLowerInvariant() ?? "";
        // Only root ping and minimal LAN discovery remain public; /health requires valid Bearer token
        if (path is "/" or "/api/discover")
        {
            await _next(context);
            return;
        }

        var clientKey = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var now = DateTime.UtcNow;

        if (Interlocked.Increment(ref _requestCounter) % 128 == 0)
        {
            PruneExpiredTrackers(now);
        }

        if (IsGlobalLockedOut(now, out var globalRetrySec) ||
            (_failedByIp.TryGetValue(clientKey, out var existing) && existing.LockedUntilUtc > now))
        {
            var ipRetrySec = _failedByIp.TryGetValue(clientKey, out var ex) && ex.LockedUntilUtc > now
                ? (int)Math.Ceiling((ex.LockedUntilUtc - now).TotalSeconds)
                : 0;
            var retrySec = Math.Max(1, Math.Max(globalRetrySec, ipRetrySec));

            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter = retrySec.ToString();
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                success = false,
                message = "Demasiados intentos fallidos. Espera 1 minuto antes de reintentar."
            }));
            return;
        }

        string? token = null;
        var authHeader = context.Request.Headers.Authorization.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(authHeader) && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            token = authHeader["Bearer ".Length..].Trim();
        }
        else if ((path.StartsWith("/api/apps/icon/", StringComparison.Ordinal) ||
                  (path == "/api/files/download" && HttpMethods.IsGet(context.Request.Method)) ||
                  (path == "/api/desktop/ws" && context.WebSockets.IsWebSocketRequest)) &&
                 context.Request.Query.TryGetValue("token", out var qToken))
        {
            if (path == "/api/desktop/ws" &&
                context.Request.Headers.TryGetValue("Origin", out var originVal) &&
                !string.IsNullOrWhiteSpace(originVal.ToString()) &&
                !Program.IsTrustedClientOrigin(originVal.ToString()))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            token = qToken.ToString().Trim();
        }

        if (string.IsNullOrWhiteSpace(token) || !_config.ValidateToken(token))
        {
            RecordFailedAttempt(clientKey, now);
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                success = false,
                message = "Token inválido o ausente"
            }));
            return;
        }

        _failedByIp.TryRemove(clientKey, out _);
        await _next(context);
    }

    private bool IsGlobalLockedOut(DateTime now, out int retrySeconds)
    {
        lock (_globalRateLock)
        {
            if (_globalTracker.LockedUntilUtc > now)
            {
                retrySeconds = (int)Math.Ceiling((_globalTracker.LockedUntilUtc - now).TotalSeconds);
                return true;
            }
            retrySeconds = 0;
            return false;
        }
    }

    private void RecordFailedAttempt(string clientKey, DateTime now)
    {
        _failedByIp.AddOrUpdate(
            clientKey,
            _ => new AttemptTracker(1, now, DateTime.MinValue),
            (_, prev) =>
            {
                if (now - prev.WindowStartUtc > WindowDuration)
                {
                    return new AttemptTracker(1, now, DateTime.MinValue);
                }

                var nextCount = prev.Count + 1;
                var lockUntil = nextCount >= MaxFailedAttemptsPerIp ? now.Add(LockoutDuration) : DateTime.MinValue;
                return new AttemptTracker(nextCount, prev.WindowStartUtc, lockUntil);
            });

        lock (_globalRateLock)
        {
            if (now - _globalTracker.WindowStartUtc > WindowDuration)
            {
                _globalTracker = new AttemptTracker(1, now, DateTime.MinValue);
            }
            else
            {
                var nextGlobal = _globalTracker.Count + 1;
                var lockUntil = nextGlobal >= MaxGlobalFailedAttempts ? now.Add(LockoutDuration) : _globalTracker.LockedUntilUtc;
                _globalTracker = new AttemptTracker(nextGlobal, _globalTracker.WindowStartUtc, lockUntil);
            }
        }
    }

    private void PruneExpiredTrackers(DateTime now)
    {
        foreach (var kvp in _failedByIp)
        {
            var expiredWindow = now - kvp.Value.WindowStartUtc > WindowDuration;
            var expiredLock = kvp.Value.LockedUntilUtc <= now;
            if (expiredWindow && expiredLock)
            {
                _failedByIp.TryRemove(kvp.Key, out _);
            }
        }
    }
}
