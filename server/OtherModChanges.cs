using System.Reflection;
using JetBrains.Annotations;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Utils;
using SysPath = System.IO.Path;

namespace Fums.Customs.Server;

// Other mods' changes to Customs win: the 1.x data replaces only what still has SPT's
// stock value. FumsCustoms loads after mods such as SVM (Preload + 5), so what they
// changed is found by comparing Customs as it stands with SPT's own files on disk.
internal static class OtherModChanges
{
    // SPT's server is one file, so its assemblies have no location: SPT_Data is next to the server itself
    internal static string SptData(params string[] parts)
    {
        var location = typeof(LocationTable).Assembly.Location;
        var root = string.IsNullOrEmpty(location) ? AppContext.BaseDirectory : SysPath.GetDirectoryName(location) ?? AppContext.BaseDirectory;
        return SysPath.Combine([root, "SPT_Data", .. parts]);
    }

    internal static T? Stock<T>(JsonUtil json, string file) where T : class
    {
        var path = SptData("database", "locations", "bigmap", file);
        return File.Exists(path) ? json.Deserialize<T>(File.ReadAllText(path)) : null;
    }

    internal static bool Same(JsonUtil json, object? a, object? b) =>
        Equals(a, b) || (a is not null && b is not null && json.Serialize(a) == json.Serialize(b));

    // Puts other mods' changes to a list into ours, entry by entry (matched by key):
    //  - a field they changed on an entry ours has too keeps their value;
    //  - a field they set to one value on every entry (SVM's extended extracts) has it on
    //    our new entries as well;
    //  - entries they added are added, entries they removed are removed.
    internal static List<T> Merge<T>(JsonUtil json, IEnumerable<T>? ours, IEnumerable<T>? stock, IEnumerable<T>? now,
        Func<T, string?> key, List<string> kept) where T : class
    {
        var result = (ours ?? []).ToList();
        var was = ByKey(stock, key);
        var current = ByKey(now, key);
        if (was.Count == 0 || Same(json, stock, now)) return result;
        var props = Fields(typeof(T));
        var everywhere = new List<(PropertyInfo Prop, object? Value)>();
        if (current.Count > 0)
            foreach (var p in props)
            {
                var value = p.GetValue(current.Values.First());
                if (current.Values.All(e => Same(json, p.GetValue(e), value)) && was.Values.Any(e => !Same(json, p.GetValue(e), value))
                    && key(current.Values.First()) != value as string)
                    everywhere.Add((p, value));
            }

        foreach (var entry in result.ToList())
        {
            if (key(entry) is not { } id) continue;
            if (!was.TryGetValue(id, out var before))
            {
                foreach (var (p, value) in everywhere) Set(json, entry, p, value, id, kept);
                continue;
            }
            if (!current.TryGetValue(id, out var after))
            {
                result.Remove(entry);
                kept.Add($"{id} removed");
                continue;
            }
            foreach (var p in props)
                if (p.GetValue(after) is var value && !Same(json, p.GetValue(before), value)) Set(json, entry, p, value, id, kept);
        }
        var have = result.Select(key).ToHashSet();
        foreach (var (id, entry) in current)
            if (!was.ContainsKey(id) && have.Add(id)) { result.Add(entry); kept.Add($"{id} added"); }
        return result;
    }

    // Airdrop entries have no name: matched by position. A list with entries added or removed is kept whole.
    internal static List<AirdropParameter> MergeAirdrops(JsonUtil json, List<AirdropParameter> ours, List<AirdropParameter> stock,
        List<AirdropParameter> now, List<string> kept)
    {
        if (now.Count != stock.Count) { kept.Add($"{now.Count} airdrop setting(s)"); return now; }
        for (int i = 0; i < now.Count && i < ours.Count; i++)
            foreach (var p in Fields(typeof(AirdropParameter)))
                if (p.GetValue(now[i]) is var value && !Same(json, p.GetValue(stock[i]), value)) Set(json, ours[i], p, value, "airdrop", kept);
        return ours;
    }

    internal static void Set(JsonUtil json, object target, PropertyInfo p, object? value, string id, List<string> kept)
    {
        if (Same(json, p.GetValue(target), value)) return;
        p.SetValue(target, value);
        kept.Add($"{id} {p.Name}={value}");
    }

    internal static PropertyInfo[] Fields(Type type) => type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p is { CanRead: true, CanWrite: true } && p.GetIndexParameters().Length == 0 && p.Name != "ExtensionData").ToArray();

    // first entry per key: a duplicate cannot be told apart
    private static Dictionary<string, T> ByKey<T>(IEnumerable<T>? list, Func<T, string?> key) where T : class
    {
        var map = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var e in list ?? []) if (key(e) is { } k) map.TryAdd(k, e);
        return map;
    }
}

// Customs' spawn table (bosses, waves, bot cap) before and after SPT's own start-up pass
// (GameCallbacks: Goons' map, boss of the week, bot caps), so that pass is not taken for
// another mod's change.
public sealed class SpawnTable
{
    internal int? BotMax;
    internal List<BossLocationSpawn> Bosses = [];
    internal List<Wave> Waves = [];

    internal static SpawnTable? BeforeSpt, AfterSpt;

    internal static SpawnTable Read(JsonUtil json, LocationBase customs) => new()
    {
        BotMax = customs.BotMax,
        Bosses = json.Deserialize<List<BossLocationSpawn>>(json.Serialize(customs.BossLocationSpawn ?? []) ?? "[]") ?? [],
        Waves = json.Deserialize<List<Wave>>(json.Serialize(customs.Waves ?? []) ?? "[]") ?? [],
    };

    // The steps in which only other mods can have changed the table: SPT's file to SPT's
    // start-up pass, and from after that pass to now.
    internal static List<(SpawnTable From, SpawnTable To)> ModSteps(SpawnTable stock, SpawnTable now) =>
        BeforeSpt is null || AfterSpt is null ? [(stock, now)] : [(stock, BeforeSpt), (AfterSpt, now)];

    // BossZone stays ours: the 1.x zones are the 1.3 map's
    private static readonly PropertyInfo[] BossFields = OtherModChanges.Fields(typeof(BossLocationSpawn))
        .Where(p => p.Name is not ("BossName" or "BossZone")).ToArray();

    // Other mods' boss edits put into ours. Entries have no id: the nth entry of a boss
    // matches our nth of that boss, and a change made to all of a boss's entries goes on all of ours.
    internal static void CarryBosses(JsonUtil json, List<BossLocationSpawn> ours, SpawnTable from, SpawnTable to, List<string> kept)
    {
        var mine = ours.GroupBy(b => b.BossName ?? "").ToDictionary(g => g.Key, g => g.ToList());
        foreach (var group in to.Bosses.GroupBy(b => b.BossName ?? ""))
        {
            var after = group.ToList();
            var before = from.Bosses.Where(b => (b.BossName ?? "") == group.Key).ToList();
            var targets = mine.GetValueOrDefault(group.Key) ?? [];
            int pairs = Math.Min(before.Count, after.Count);
            foreach (var p in BossFields)
            {
                var changed = Enumerable.Range(0, pairs).Where(i => !OtherModChanges.Same(json, p.GetValue(before[i]), p.GetValue(after[i]))).ToList();
                if (changed.Count == 0) continue;
                var value = p.GetValue(after[changed[0]]);
                if (changed.Count == pairs && changed.All(i => OtherModChanges.Same(json, p.GetValue(after[i]), value)))
                    foreach (var t in targets) OtherModChanges.Set(json, t, p, value, group.Key, kept);
                else
                    foreach (var i in changed.Where(i => i < targets.Count))
                        OtherModChanges.Set(json, targets[i], p, p.GetValue(after[i]), group.Key, kept);
            }
            foreach (var added in after.Skip(before.Count)) { ours.Add(added); kept.Add($"{group.Key} added"); }
        }
    }
}

[Injectable(TypePriority = OnLoadOrder.GameCallbacks - 1), UsedImplicitly]
public class SpawnTableBeforeSpt(LocationTable locationTable, JsonUtil jsonUtil, ISptLogger<SpawnTable> logger) : IOnLoad
{
    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        if (ClassicCoexist.FumsOff) return Task.CompletedTask;
        try { SpawnTable.BeforeSpt = SpawnTable.Read(jsonUtil, locationTable.Bigmap.Base); }
        catch (Exception e) { logger.Warning($"[FumsCustoms] Customs spawns not read before SPT's start-up pass: {e.Message}"); }
        return Task.CompletedTask;
    }
}

[Injectable(TypePriority = OnLoadOrder.GameCallbacks + 1), UsedImplicitly]
public class SpawnTableAfterSpt(LocationTable locationTable, JsonUtil jsonUtil, ISptLogger<SpawnTable> logger) : IOnLoad
{
    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        if (ClassicCoexist.FumsOff) return Task.CompletedTask;
        try { SpawnTable.AfterSpt = SpawnTable.Read(jsonUtil, locationTable.Bigmap.Base); }
        catch (Exception e) { logger.Warning($"[FumsCustoms] Customs spawns not read after SPT's start-up pass: {e.Message}"); }
        return Task.CompletedTask;
    }
}
