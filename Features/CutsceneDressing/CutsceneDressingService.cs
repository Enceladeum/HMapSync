using System;
using System.Linq;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using HMSync.World;

namespace HMSync.Features.CutsceneDressing;

// ============================================================================
// CutsceneDressingService - layers a cutscene's set dressing onto a loaded map: hides the level instances the scene
// switches off (its cutb instance-reference table), then places the scene's own props.
//
// Feature module, deliberately self-contained (no reach into ZoneLoadService / HMSyncPlugin internals): it gets a
// "map settled" predicate and is driven by four calls from the host plugin, so it can move or be deleted whole.
//   Arm(row)          before a load: the NEXT zone change carries this dressing (0 = none)
//   Disarm()          after the load call returns: drops an arm the load never consumed (aborted load)
//   OnZoneWillChange  subscribed to ZoneLoadService.ZoneWillChange: tears the current dressing down BEFORE the
//                     scene unloads (BgSpawner rule 3), then promotes the armed row to active
//   Clear()           explicit teardown for paths that bypass ZoneWillChange (session revert) and dispose
// Tick() lands the dressing once the map has settled. Peers apply the same row locally: the data is
// deterministic, so the wire carries only the row id (ZoneLoadData "csr").
//
// Data: DressingCatalog (b272: derived at runtime from the installed game by DressingIngest, once per game version;
// the embedded copy is the bootstrap). Engine work: World.BgSpawner +
// World.LayoutInstanceVisibility.
// ============================================================================
public sealed class CutsceneDressingService : IDisposable
{
    private const int SettleFrames = 90;        // wait after the map reports settled before spawning (streaming)
    private const int HidePassEvery = 30;       // re-run the hide pass for as long as the dressing is active: parts stream
                                                // in as you move on big maps, and the game may re-show some
    private const int HideReportAt = 600;       // log one tally ~10s in
    private const int ReplaceScanEvery = 300;   // b272: live scan for the level's own copies of re-placed props (~5s; streams in)
    private const float ReplaceRadius = 0.6f;

    private readonly IPluginLog log;
    private readonly IDataManager data;
    private readonly Func<bool> mapSettled;
    private readonly BgSpawner spawner;
    private readonly LayoutInstanceVisibility hider = new();
    private readonly ColliderSpawner colliders;   // b269: the props' own collision meshes
    private readonly LightCloner lights;          // b274: copies of live level lights (map edits)
    private List<LightCopy> pendingLights = new();
    private readonly HMSync.World.VfxSpawner effects;   // b348: game effects (locomotive headlamps)
    private int lightTries;
    private const int LightMaxTries = 20;         // hide passes (~10s) to wait for the source lights to stream in

    private uint armedRow;
    private Dressing? active;
    // What the active dressing switches off: its baked hides, or (lab entries) read from the cutb at activation.
    private Dictionary<InstanceType, HashSet<ulong>> activeHides = new();   // own copy per activation (b272 adds to it live)
    // Lights only, re-asserted EVERY frame: the game re-lights between 30-frame passes (b262 flicker, Valens).
    private IReadOnlyDictionary<InstanceType, HashSet<ulong>> activeLights = new Dictionary<InstanceType, HashSet<ulong>>();
    private int activeHideCount;
    private int settledFrames;
    private bool propsPlaced;
    private int hideFrames;
    private LayoutInstanceVisibility.Result lastHide;

    /// <summary>
    /// Euler -> quaternion convention for props, switchable in-game (/hms dressing rot N) until one is confirmed:
    /// 0 = ClientStructs Quaternion.FromEulerRad (qZ*qY*qX: X, then Y, then Z) - the default, hangar-consistent;
    /// 1 = the measured native-collider rule, CreateFromYawPitchRoll(-Y, X, Z) (yaw sign negated);
    /// 2 = vnavmesh's LGB rule, CreateFromYawPitchRoll(Y, X, Z) (Z applied first).
    /// </summary>
    public int RotMode { get; set; }

    public const int RotModeCount = 3;

    // b266 diagnostic: live per-prop experiments (path substring -> size multiplier, vertical offset), applied on (re)spawn.
    private readonly Dictionary<string, (float Scale, float Dy)> tweaks = new(StringComparer.OrdinalIgnoreCase);

    public void SetTweak(string pathSubstring, float scale, float dy)
    {
        var cur = tweaks.TryGetValue(pathSubstring, out var t) ? t : (1f, 0f);
        tweaks[pathSubstring] = (scale != 1f ? scale : cur.Item1, dy != 0f ? dy : cur.Item2);
    }

    public void ClearTweaks() => tweaks.Clear();

    /// <summary>The live catalog. Starts as the shipped (embedded) data; b272 swaps in the runtime ingest for the
    /// installed game version once it is ready (ReplaceCatalog, framework thread).</summary>
    public DressingCatalog Catalog { get; private set; }

    /// <summary>b272: adopt a freshly ingested catalog. The active dressing (already resolved) keeps running; an armed
    /// row missing from the new catalog is dropped.</summary>
    public void ReplaceCatalog(DressingCatalog next)
    {
        Catalog = next;
        if (armedRow != 0 && !next.TryGet(armedRow, out _)) armedRow = 0;
    }

    /// <summary>Row of the dressing on the current map (0 = none). What the host broadcasts.</summary>
    public uint ActiveRow => active?.Row ?? 0;

    public string? ActiveName => active?.Name;

    public CutsceneDressingService(IPluginLog log, ISigScanner sigScanner, IDataManager data, Func<bool> mapSettled)
    {
        this.log = log;
        this.data = data;
        this.mapSettled = mapSettled;
        Catalog = new DressingCatalog(log);
        spawner = new BgSpawner(log, sigScanner, "hms_dressing");
        colliders = new ColliderSpawner(log);
        lights = new LightCloner(log, "hms_dressing");
        effects = new HMSync.World.VfxSpawner(log);
    }

    public void Arm(uint row)
    {
        if (row != 0 && !Catalog.TryGet(row, out _)) { log.Warning("[Dressing] arm: unknown row " + row + ", ignoring"); row = 0; }
        armedRow = row;
    }

    public void Disarm() => armedRow = 0;

    /// <summary>b288: the row armed for the next load (0 = none), so the load path can pick that entry's own spawn.</summary>
    public uint ArmedRow => armedRow;

    /// <summary>The armed dressing's own arrival point, if it has one (big field maps). Read by the load path before
    /// the zone changes, so it ranks above the map's default spawn.</summary>
    public bool TryGetArmedSpawn(out Vector3 spawn)
    {
        spawn = default;
        if (armedRow == 0 || !Catalog.TryGet(armedRow, out var d) || d.Spawn is not { } s) return false;
        spawn = s;
        return true;
    }

    /// <summary>ZoneWillChange handler: tear down the current dressing, then make the armed one (if any) active.</summary>
    public void OnZoneWillChange()
    {
        suspendedRow = 0;   // b350: a suspend does not outlive a zone load (HMS owns the edit again)
        Teardown();
        if (armedRow != 0 && Catalog.TryGet(armedRow, out var d))
        {
            Activate(d);
            log.Information("[Dressing] '" + d.Name + "' (row " + d.Row + ") will apply after the load settles: " +
                d.Props.Count + " prop(s); switches off " + string.Join(", ", activeHides.Select(kv => kv.Value.Count + " " + kv.Key)) +
                (d.HidesFromCutb ? " (read from the cutb)" : "") +
                (d.HideOther.Count > 0 ? " (not handled: " + string.Join(", ", d.HideOther.Select(kv => kv.Value + " of type " + kv.Key)) + ")" : ""));
        }
        armedRow = 0;
    }

    private void Activate(Dressing d)
    {
        active = d;
        activeHides = Merge(d.HidesFromCutb ? CutbInstanceRefs.Read(data, d.Cutb) : new(), d.Hides);   // b264: cutb list + baked hides
        activeLights = activeHides.TryGetValue(InstanceType.Light, out var l)
            ? new Dictionary<InstanceType, HashSet<ulong>> { [InstanceType.Light] = l }
            : new Dictionary<InstanceType, HashSet<ulong>>();
        activeHideCount = activeHides.Values.Sum(v => v.Count);
    }

    private static Dictionary<InstanceType, HashSet<ulong>> Merge(Dictionary<InstanceType, HashSet<ulong>> into, IReadOnlyDictionary<InstanceType, HashSet<ulong>> add)
    {
        foreach (var (type, keys) in add)
        {
            if (!into.TryGetValue(type, out var set)) into[type] = set = new HashSet<ulong>();
            set.UnionWith(keys);
        }
        return into;
    }

    /// <summary>b350: the map edit <paramref name="row"/> changed (file saved, Apply): if it is up, re-place it from the
    /// catalog's new copy on the current map (no zone reload).</summary>
    public bool Refresh(uint row)
    {
        if (active?.Row != row || !Catalog.TryGet(row, out var d)) return false;
        Teardown();
        Activate(d);
        log.Information("[Dressing] '" + d.Name + "' (row " + row + ") reloaded: " + d.Props.Count + " prop(s), " + activeHideCount + " hide(s)");
        return true;
    }

    /// <summary>b350: put <paramref name="row"/> up on the current map now, replacing whatever dressing is up.</summary>
    public bool SwitchTo(uint row)
    {
        if (!Catalog.TryGet(row, out var d)) return false;
        Teardown();
        Activate(d);
        log.Information("[Dressing] '" + d.Name + "' (row " + row + ") applied on the current map");
        return true;
    }

    private uint suspendedRow;
    /// <summary>b350 (bridge IPC): tear the dressing down so another tool can own the edit (true), or put it back (false).</summary>
    public bool Suspend(bool on)
    {
        if (on) { if (active == null) return false; suspendedRow = active.Row; Teardown(); log.Information("[Dressing] row " + suspendedRow + " suspended"); return true; }
        if (suspendedRow == 0) return false;
        var r = suspendedRow; suspendedRow = 0;
        return SwitchTo(r);
    }

    /// <summary>Explicit teardown (session revert / dispose): nothing stays active.</summary>
    public void Clear() => Teardown();

    /// <summary>Tear down and re-place the active dressing on the current map (diagnostic: e.g. after changing RotMode).</summary>
    public void Reapply()
    {
        var d = active;
        Teardown();
        if (d != null) Activate(d);
    }

    private void Teardown()
    {
        spawner.Clear();
        colliders.Clear();   // b269: before the zone unloads, like the models
        lights.Clear();      // b274: likewise
        effects.Clear();     // b348: likewise
        pendingLights = new List<LightCopy>();
        lightTries = 0;
        hider.Restore();
        active = null;
        activeHides = new();
        activeLights = new Dictionary<InstanceType, HashSet<ulong>>();
        activeHideCount = 0;
        settledFrames = 0;
        propsPlaced = false;
        hideFrames = 0;
        lastHide = default;
    }

    public void Tick()
    {
        spawner.Tick();
        var d = active;
        if (d == null) return;

        if (!mapSettled()) { settledFrames = 0; return; }
        if (settledFrames < SettleFrames) { settledFrames++; return; }

        // Hide first: the scene's props replace the level's own copies (the default bed, Rabanastre's ruins), so the
        // originals must be gone before the replacements land.
        // b272: the level's own copy of a re-placed prop (same model within ReplaceRadius) is found live, not baked.
        if (d.Props.Count > 0 && !d.ExactHides && hideFrames % ReplaceScanEvery == 0) AddReplacementHides(d);
        if (activeHideCount > 0 && hideFrames % HidePassEvery == 0) lastHide = hider.Apply(activeHides);
        if (pendingLights.Count > 0 && hideFrames % HidePassEvery == 0) CloneLights(d);
        else if (activeLights.Count > 0) hider.Apply(activeLights);
        if (lights.NightCount > 0) lights.SetNight(IsNight(), hideFrames % 60 == 0);   // b345: e.g. locomotive headlights
        if (effects.NightCount > 0) effects.SetNight(IsNight(), hideFrames % 60 == 0);   // b348: headlamp beams
        if (hideFrames == HideReportAt && activeHideCount > 0)
            log.Information("[Dressing] '" + d.Name + "' hides: " + hider.HiddenCount + "/" + activeHideCount + " switched off by us (live now: " +
                lastHide.Matched + " matched); the rest are not streamed in here yet, or were already off");
        hideFrames++;

        if (!propsPlaced)
        {
            propsPlaced = true;
            pendingLights = d.Lights?.ToList() ?? new List<LightCopy>();
            lightTries = 0;
            int ok = 0, solid = 0, models = 0;
            foreach (var p in d.Props)
            {
                var pos = p.Pos; var scale = p.Scale;
                if (p.Path.Length == 0)   // b273: collision-only (the level already draws the part); b276: or a box collider
                {
                    if (p.Box ? colliders.AddBox(pos, p.RotEuler, scale) : p.Coll != null && colliders.Add(p.Coll, pos, p.RotEuler, scale)) solid++;
                    continue;
                }
                models++;
                foreach (var (sub, t) in tweaks)
                    if (p.Path.Contains(sub, StringComparison.OrdinalIgnoreCase)) { scale *= t.Scale; pos.Y += t.Dy; }
                if (spawner.Spawn(p.Path, pos, ToQuaternion(p.RotEuler, RotMode), scale)) ok++;
                if (p.Coll != null && colliders.Add(p.Coll, pos, p.RotEuler, scale)) solid++;   // b269: same transform as the model
            }
            int fxOk = 0;
            foreach (var e in d.Vfx ?? Array.Empty<VfxCopy>())
                if (effects.Spawn(e.Path, e.Pos, ToQuaternion(e.Rot, 0), e.Scale, e.Night)) fxOk++;
            if (d.Vfx != null) log.Information("[Dressing] '" + d.Name + "': " + fxOk + "/" + d.Vfx.Count + " effect(s) played");
            log.Information("[Dressing] '" + d.Name + "': spawned " + ok + "/" + models + " prop(s), " + solid + " collision mesh(es)" +
                (spawner.GroupsAvailable ? "" : " (.sgb path unavailable, groups skipped)"));
        }
    }

    // b274: copy the level's own lights once they are live (they stream in with the cottage); give up after LightMaxTries.
    private void CloneLights(Dressing d)
    {
        var src = LightCloner.FindSources(pendingLights.Select(l => l.Source).ToHashSet());
        int made = 0;
        var left = new List<LightCopy>();
        foreach (var l in pendingLights)
        {
            if (src.TryGetValue(l.Source, out var ptr))
            { if (lights.Clone(ptr, l.Offset, l.Yaw, l.Pivot, l.Rot is { } er ? ToQuaternion(er, 0) : null, l.Power, l.Night, l.Reach)) made++; }
            else left.Add(l);
        }
        pendingLights = left;
        if (made > 0 || ++lightTries >= LightMaxTries || left.Count == 0)
            log.Information("[Dressing] '" + d.Name + "': " + lights.Count + " light(s) copied" +
                (left.Count > 0 ? ", " + left.Count + " source light(s) not live" + (lightTries >= LightMaxTries ? " (gave up)" : " yet") : ""));
        if (lightTries >= LightMaxTries) pendingLights = new List<LightCopy>();
    }

    // b345: 18:00-06:00 Eorzea time, from the game's own clock (ClientTime.EorzeaTime, seconds).
    private static unsafe bool IsNight()
    {
        var fw = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework.Instance();
        if (fw == null) return false;
        long h = fw->ClientTime.EorzeaTime / 3600 % 24;
        return h >= 18 || h < 6;
    }

    private void AddReplacementHides(Dressing d)
    {
        var targets = new List<(string, Vector3)>(d.Props.Count * 2);
        foreach (var p in d.Props)
        {
            if (p.Path.Length == 0) continue;
            targets.Add((p.Path, p.Pos));
            int a = p.Path.IndexOf("/asset/", StringComparison.Ordinal);   // housing swap: the level copy is the .mdl
            if (a > 0 && p.Path.EndsWith(".sgb", StringComparison.Ordinal))
                targets.Add((p.Path[..a] + "/bgparts/" + p.Path[(a + 7)..^4] + ".mdl", p.Pos));
        }
        var found = LayoutInstanceVisibility.BgPartsNear(targets, ReplaceRadius);
        if (found.Count == 0) return;
        if (!activeHides.TryGetValue(InstanceType.BgPart, out var set)) activeHides[InstanceType.BgPart] = set = new HashSet<ulong>();
        int before = set.Count;
        set.UnionWith(found);
        if (set.Count == before) return;
        activeHideCount = activeHides.Values.Sum(v => v.Count);   // ReplaceScanEvery is a multiple of HidePassEvery: applied this frame
        log.Information("[Dressing] '" + d.Name + "': " + (set.Count - before) + " level copy(ies) of re-placed props found live, switched off");
    }

    public string Status()
    {
        var d = active;
        if (d == null) return "no dressing active" + (armedRow != 0 ? " (armed row " + armedRow + ")" : "");
        return "'" + d.Name + "' row " + d.Row + ": props " + spawner.LandedCount + "/" + spawner.Count + " landed of " + d.Props.Count +
            ", " + colliders.Count + " collider(s), " + lights.Count + " light(s)" +
            "; switched off " + hider.HiddenCount + "/" + activeHideCount + " level instance(s)" +
            (propsPlaced ? "" : " (waiting for map to settle)") + " [rot " + RotMode + "]" +
            " [catalog: " + Catalog.Source + "]" +
            (tweaks.Count > 0 ? " tweaks: " + string.Join(", ", tweaks.Select(kv => kv.Key + " x" + kv.Value.Scale + " dy" + kv.Value.Dy)) : "");
    }

    // See RotMode. Mode 0 builds Rx*Ry*Rz as row-vector matrices (X applied first), identical to ClientStructs'
    // FromEulerRad (qZ*qY*qX); building the matrix avoids hand-deriving the quaternion product order.
    private static Quaternion ToQuaternion(Vector3 e, int mode) => mode switch
    {
        1 => Quaternion.CreateFromYawPitchRoll(-e.Y, e.X, e.Z),
        2 => Quaternion.CreateFromYawPitchRoll(e.Y, e.X, e.Z),
        _ => Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(
                 Matrix4x4.CreateRotationX(e.X) * Matrix4x4.CreateRotationY(e.Y) * Matrix4x4.CreateRotationZ(e.Z))),
    };

    public void Dispose()
    {
        Teardown();
        spawner.Dispose();
        colliders.Dispose();
        lights.Dispose();
        effects.Dispose();
    }
}
