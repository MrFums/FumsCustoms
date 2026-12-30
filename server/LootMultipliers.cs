using System.Reflection;
using System.Text.Json;
using HarmonyLib;
using SPTarkov.Common.Models.Logging;
using SPTarkov.Reflection.Patching;
using SPTarkov.Server.Core.Models.Spt.Config;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Services.InRaid;

namespace Fums.Customs.Server;

// Customs' loot multipliers. SPT keeps one pair per map, but SPT's Customs loot is made for
// loose x2.5 and the 1.x loot for x1, so the pair depends on which loot is served:
//  - still SPT's stock value: Fums' loot uses config.json's multiplier;
//  - changed by another mod (Lots of Loot Redux, SVM): that mod's change is kept. It is
//    relative to SPT's stock value, so for Fums' loot it is divided by it: Lots of Loot's 7.5
//    is three times the loot on SPT's Customs (7.5 / 2.5) and on Fums' (3 / 1);
//  - any other loot (Vanilla, CustomsClassic): the value is left as SPT or the other mod set it.
// Set for the raid being generated, before SPT cuts it down for a late Scav raid, and put back
// after. Reading Customs' loot outside a raid (a loot index) sets it too.
internal static class LootMultipliers
{
    private const string Map = "bigmap";

    private sealed class Slot(Func<Dictionary<string, double>> table, double stock, double config)
    {
        private bool _ours;
        private double _theirs, _written;

        // the other value is read again each time: a mod can change it while the server runs
        internal void Fums()
        {
            var t = table();
            double now = t.TryGetValue(Map, out var v) ? v : stock;
            if (_ours && now == _written) return;
            _theirs = now;
            _written = now == stock ? config : now / stock;
            _ours = true;
            t[Map] = _written;
        }

        internal void Others()
        {
            var t = table();
            if (_ours && t.TryGetValue(Map, out var now) && now == _written) t[Map] = _theirs;
            _ours = false;
        }

        // Fums' loot could not be built, so SPT's is served in its place
        internal void Undo() { if (_ours) table()[Map] = _theirs; }

        internal string Text => _ours ? $"{_theirs} -> {_written}" : "as set";
    }

    private static readonly Lock Gate = new();
    private static Slot? _loose, _static;
    private static object? _fumsLoose;
    private static LocationTable? _table;
    private static int _generating;
    private static Action<string> _debug = _ => { };

    internal static void Start(LocationConfig config, LocationTable table, double fumsLoose, double fumsStatic, Action<string> debug, Action<string> warn)
    {
        double stockLoose = 2.5, stockStatic = 1;
        try
        {
            // SPT's own file, not the live config: another mod may have changed that already
            using var doc = JsonDocument.Parse(File.ReadAllText(OtherModChanges.SptData("configs", "location.json")),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            stockLoose = doc.RootElement.GetProperty("looseLootMultiplier").GetProperty(Map).GetDouble();
            stockStatic = doc.RootElement.GetProperty("staticLootMultiplier").GetProperty(Map).GetDouble();
        }
        catch (Exception e)
        {
            warn($"[FumsCustoms] SPT's stock loot multipliers not read, using {stockLoose} and {stockStatic}: {e.Message}");
        }
        if (stockLoose <= 0) stockLoose = 1;
        if (stockStatic <= 0) stockStatic = 1;
        _loose = new Slot(() => config.LooseLootMultiplier, stockLoose, fumsLoose);
        _static = new Slot(() => config.StaticLootMultiplier, stockStatic, fumsStatic);
        _table = table;
        _debug = debug;
        try { new LootMultiplierPatch().Enable(); }
        catch (Exception e) { warn($"[FumsCustoms] loot multipliers are set as loot is read, not per raid: {e.Message}"); }
    }

    // The loose loot that is Fums': any other on the table means another Customs is served.
    internal static void Track(object? fumsLoose) => _fumsLoose = fumsLoose;

    // Read outside a raid: nothing while one is generated, or SPT's late Scav cut would be undone.
    internal static void ReadLoose(bool fums) => Read(_loose, fums);
    internal static void ReadStatic(bool fums) => Read(_static, fums);

    private static void Read(Slot? slot, bool fums)
    {
        using (Gate.EnterScope())
        {
            if (_generating > 0) return;
            if (fums) slot?.Fums(); else slot?.Others();
        }
    }

    internal static void LooseFailed() => Failed(_loose);
    internal static void StaticFailed() => Failed(_static);

    private static void Failed(Slot? slot)
    {
        using (Gate.EnterScope()) slot?.Undo();
    }

    internal static void RaidStart()
    {
        using (Gate.EnterScope())
        {
            bool fums = _fumsLoose is not null && ReferenceEquals(_table?.Bigmap?.LooseLoot, _fumsLoose);
            foreach (var slot in new[] { _loose, _static })
                if (fums) slot?.Fums(); else slot?.Others();
            _generating++;
            _debug($"[FumsCustoms] Customs loot multipliers ({(fums ? "Fums" : "not Fums")}): loose {_loose?.Text}, containers {_static?.Text}");
        }
    }

    internal static void RaidDone()
    {
        using (Gate.EnterScope())
        {
            if (_generating == 0 || --_generating > 0) return;
            _loose?.Others();
            _static?.Others();
        }
    }
}

[IgnoreAutoPatch]
public class LootMultiplierPatch : AbstractPatch
{
    protected override MethodBase? GetTargetMethod() =>
        AccessTools.Method(typeof(LocationLifecycleService), nameof(LocationLifecycleService.GenerateLocationAndLoot));

    [PatchPrefix]
    public static void Prefix(string name, out bool __state)
    {
        __state = string.Equals(name, "bigmap", StringComparison.OrdinalIgnoreCase);
        if (__state) LootMultipliers.RaidStart();
    }

    // also when generating throws, so a failed raid start leaves nothing behind
    [PatchFinalizer]
    public static void Finalizer(bool __state)
    {
        if (__state) LootMultipliers.RaidDone();
    }
}
