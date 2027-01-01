namespace DeskShelf.Context;

/// <summary>
/// Maru persistent IA override store (Partition, Hierarchy, Order, Vocabulary)
/// with monotonic rev + tombstone delete semantics preventing offline-delete resurrection (F-U05).
/// </summary>
internal sealed class IAOverrideStore
{
    private readonly ContextDb _db;

    public IAOverrideStore(ContextDb db) => _db = db;

    public IaOverrideRule SetOverride(string primitive, string targetKey, string valueJson, long? rev = null)
    {
        ValidatePrimitive(primitive);
        if (rev.HasValue && (rev.Value < 0 || rev.Value >= long.MaxValue - 1))
            throw new ArgumentOutOfRangeException(nameof(rev), "Revision out of safe range.");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var existing = _db.GetIaOverrides(includeDeleted: true)
            .FirstOrDefault(r => r.Primitive == primitive && r.TargetKey == targetKey);
        var nextRev = rev ?? (existing is not null && existing.Rev < long.MaxValue - 1 ? existing.Rev + 1 : 1);
        var rule = new IaOverrideRule(primitive, targetKey, valueJson, nextRev, Deleted: false, now);
        _db.UpsertIaOverride(rule);
        return rule;
    }

    public IaOverrideRule DeleteOverride(string primitive, string targetKey)
    {
        ValidatePrimitive(primitive);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var existing = _db.GetIaOverrides(includeDeleted: true)
            .FirstOrDefault(r => r.Primitive == primitive && r.TargetKey == targetKey);
        var nextRev = (existing?.Rev ?? 0) + 1;
        var tombstone = new IaOverrideRule(primitive, targetKey, "{}", nextRev, Deleted: true, now);
        _db.UpsertIaOverride(tombstone);
        return tombstone;
    }

    public bool MergeRemote(IaOverrideRule remote)
    {
        ValidatePrimitive(remote.Primitive);
        return _db.UpsertIaOverride(remote);
    }

    public IReadOnlyList<IaOverrideRule> ActiveRules() => _db.GetIaOverrides(includeDeleted: false);

    private static void ValidatePrimitive(string p)
    {
        if (p is not (IaPrimitive.Partition or IaPrimitive.Hierarchy or IaPrimitive.Order or IaPrimitive.Vocabulary))
            throw new ArgumentException($"Invalid IA primitive: {p}", nameof(p));
    }
}
