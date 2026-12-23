using System.ComponentModel.DataAnnotations;
using Supermarket.Domain;

namespace Supermarket.Application;

public sealed record ZoneAdjacencyReplaceRequest([Required] Guid[] AdjacentZoneIds);
public sealed record AdjacentZoneView(Guid ZoneId, Guid FloorId, string Code, string Name, string Status);

public sealed class ZoneAdjacencies(ISetupStore store, ICurrentUser current)
{
    public async Task<List<AdjacentZoneView>> List(Guid zoneId, CancellationToken ct)
    {
        UseCase.Viewer(current);
        var source = UseCase.Found(await store.Find<Zone>(zoneId, ct));
        var links = await store.List<ZoneAdjacency>(x => x.ZoneId == source.ZoneId, ct);
        return await Views(links.Select(x => x.AdjacentZoneId), ct);
    }

    public Task<List<AdjacentZoneView>> Replace(Guid zoneId, ZoneAdjacencyReplaceRequest request, CancellationToken ct)
    {
        UseCase.Admin(current);
        return store.Transaction(async () =>
        {
            var source = UseCase.Found(await store.Find<Zone>(zoneId, ct));
            var targets = await ValidateTargets(store, source, request.AdjacentZoneIds ?? [], ct);
            await Apply(store, source, targets, ct);

            return targets.OrderBy(x => x.Code, StringComparer.OrdinalIgnoreCase).Select(View).ToList();
        }, ct);
    }

    public const int MaxAdjacentZones = 256;

    internal static async Task<List<Zone>> ValidateTargets(ISetupStore store, Zone source, Guid[] ids, CancellationToken ct)
    {
        if (ids.Length > MaxAdjacentZones)
            throw new ApplicationException("ZONE_ADJACENCY_LIMIT", $"Select at most {MaxAdjacentZones} adjacent zones.", 422);
        if (ids.Contains(source.ZoneId))
            throw new ApplicationException("ZONE_ADJACENCY_SELF", "A zone cannot be adjacent to itself.", 422);
        if (ids.Distinct().Count() != ids.Length)
            throw new ApplicationException("ZONE_ADJACENCY_DUPLICATE", "Adjacent zone ids must be unique.", 422);
        var candidates = (await store.List<Zone>(zone => ids.Contains(zone.ZoneId), ct)).ToDictionary(zone => zone.ZoneId);
        var targets = new List<Zone>(ids.Length);
        foreach (var id in ids)
        {
            var target = UseCase.Found(candidates.GetValueOrDefault(id));
            if (target.FloorId != source.FloorId)
                throw new ApplicationException("ZONE_ADJACENCY_CROSS_FLOOR", "Adjacent zones must belong to the same floor.", 422);
            targets.Add(target);
        }
        return targets;
    }

    // Caller owns the transaction: this also supports a newly added, not-yet-flushed Zone.
    internal static async Task Apply(ISetupStore store, Zone source, List<Zone> targets, CancellationToken ct)
    {
        var links = await store.List<ZoneAdjacency>(x => x.ZoneId == source.ZoneId || x.AdjacentZoneId == source.ZoneId, ct);
        var ids = targets.Select(x => x.ZoneId).ToHashSet();
        var pairs = links.Select(x => (x.ZoneId, x.AdjacentZoneId)).ToHashSet();
        foreach (var link in links)
            if (!ids.Contains(link.ZoneId == source.ZoneId ? link.AdjacentZoneId : link.ZoneId))
                await store.Remove(link, ct);
        foreach (var target in targets)
        {
            if (!pairs.Contains((source.ZoneId, target.ZoneId)))
                await store.Add(new ZoneAdjacency { ZoneAdjacencyId = Guid.NewGuid(), ZoneId = source.ZoneId, AdjacentZoneId = target.ZoneId }, ct);
            if (!pairs.Contains((target.ZoneId, source.ZoneId)))
                await store.Add(new ZoneAdjacency { ZoneAdjacencyId = Guid.NewGuid(), ZoneId = target.ZoneId, AdjacentZoneId = source.ZoneId }, ct);
        }
    }

    private async Task<List<AdjacentZoneView>> Views(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var result = new List<AdjacentZoneView>();
        foreach (var id in ids.Distinct())
            result.Add(View(UseCase.Found(await store.Find<Zone>(id, ct))));
        return result.OrderBy(x => x.Code, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static AdjacentZoneView View(Zone zone) =>
        new(zone.ZoneId, zone.FloorId, zone.Code, zone.Name, zone.Status);
}
