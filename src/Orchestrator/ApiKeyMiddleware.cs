using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace Orchestrator;

/// <summary>Every request needs an API key (X-Api-Key, or Authorization: Bearer). The key decides who the caller is.</summary>
public sealed class ApiKeyMiddleware(RequestDelegate next, IOptions<OrchestratorOptions> options)
{
    public const string OwnerKey = "owner";
    private readonly (byte[] Key, string Owner)[] _keys =
        options.Value.ApiKeys.Select(kv => (Encoding.UTF8.GetBytes(kv.Key), kv.Value)).ToArray();

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Path.Equals("/healthz")) { await next(context); return; }
        var presented = context.Request.Headers["X-Api-Key"].FirstOrDefault();
        var auth = context.Request.Headers.Authorization.FirstOrDefault();
        if (presented is null && auth?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true) presented = auth[7..].Trim();
        var owner = presented is null ? null : Match(Encoding.UTF8.GetBytes(presented));
        if (owner is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "missing or unknown API key (send X-Api-Key)" });
            return;
        }
        context.Items[OwnerKey] = owner;
        await next(context);
    }

    private string? Match(byte[] presented)
    {
        string? owner = null;
        foreach (var (key, name) in _keys)
            if (key.Length == presented.Length && CryptographicOperations.FixedTimeEquals(key, presented)) owner = name;
        return owner;
    }
}
