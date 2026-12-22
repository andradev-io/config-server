using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace ConfigServer.Mcp;

/// <summary>One requested change as sent to the API.</summary>
public sealed record PlannedChange(string Key, string Scope, JsonNode? Value, bool Remove);

/// <summary>A plan the model can apply: exactly these changes, only while the config still has this etag.</summary>
public sealed record Plan(string Id, string App, string Etag, IReadOnlyList<PlannedChange> Changes, string Summary, DateTimeOffset ExpiresAt, string? SessionId);

/// <summary>In-memory, short-lived, single-use plans. The model can only apply what it planned.</summary>
public sealed class PlanStore(TimeProvider? time = null)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    public const int MaxPlans = 20;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, Plan> _plans = new(StringComparer.Ordinal);

    public Plan Add(string app, string etag, IReadOnlyList<PlannedChange> changes, string summary, string? sessionId)
    {
        Prune();
        while (_plans.Count >= MaxPlans && _plans.OrderBy(p => p.Value.ExpiresAt).FirstOrDefault() is { Key: not null } oldest)
            _plans.TryRemove(oldest.Key, out _);
        var id = "plan_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        var plan = new Plan(id, app, etag, changes, summary, _time.GetUtcNow() + Lifetime, sessionId);
        _plans[id] = plan;
        return plan;
    }

    /// <summary>Removes and returns the plan (a plan is applied at most once). Null when unknown, expired or from another session.</summary>
    public Plan? Take(string id, string? sessionId)
    {
        Prune();
        if (!_plans.TryGetValue(id, out var plan) || plan.SessionId != sessionId) return null;
        return _plans.TryRemove(id, out _) ? plan : null;
    }

    /// <summary>Puts back a plan whose confirmation was declined or could not be shown, so the user can say yes later.</summary>
    public void Restore(Plan plan) => _plans[plan.Id] = plan;

    private void Prune()
    {
        var now = _time.GetUtcNow();
        foreach (var (id, plan) in _plans)
            if (plan.ExpiresAt <= now) _plans.TryRemove(id, out _);
    }
}
