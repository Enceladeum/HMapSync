using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using HMSync.World;

namespace HMSync.Features.CutsceneDressing;

/// <summary>One prop a cutscene places: asset path + authored world transform (rotation as Euler radians X,Y,Z).</summary>
/// <summary>b348: a game effect (.avfx) played at a transform (Euler radians, row-vector X then Y then Z); Night = 18:00-06:00 ET only.</summary>
public sealed record VfxCopy(string Path, Vector3 Pos, Vector3 Rot, Vector3 Scale, bool Night);

/// <summary>b274: copy a live level light (layout instance key) to the same transform moved by Offset.</summary>
public sealed record LightCopy(uint Source, Vector3 Offset, float Yaw = 0, Vector3 Pivot = default,   // b277: then turned by Yaw about Pivot
    Vector3? Rot = null, float Power = 1f, bool Night = false, float Reach = 1f);   // b345: Rot (Euler) replaces the source's rotation; Power scales its intensity; Night = lit 18:00-06:00 ET only; b347: Reach scales its range

public sealed record DressingProp(string Path, Vector3 Pos, Vector3 RotEuler, Vector3 Scale, string? Coll = null, bool Box = false);   // b276: Box = a box collider (Scale = half extents), no model   // b269: Coll = the model's own .pcb, if the game ships one

/// <summary>
/// A cutscene's set dressing, keyed by its Cutscene sheet row: the level instances it switches off, per instance type
/// (keys from LayoutInstanceVisibility.Key), and the props it places. HideOther counts referenced instances of types
/// not handled (e.g. ambient sound), for logging. Spawn, when set, overrides the map's default arrival point (big field
/// maps). The stage to load it on is chosen by the catalog entry that references the row.
/// </summary>
public sealed record Dressing(uint Row, string Name, string Cutb, IReadOnlyDictionary<InstanceType, HashSet<ulong>> Hides,
    IReadOnlyDictionary<string, int> HideOther, IReadOnlyList<DressingProp> Props, Vector3? Spawn, bool HidesFromCutb = false,
    IReadOnlyList<LightCopy>? Lights = null, bool ExactHides = false,   // b278: ExactHides = no live replacement-hide scan (map edits)
    IReadOnlyList<VfxCopy>? Vfx = null)   // b348: game effects played at a transform (map edits)
{
    public int HideCount => Hides.Values.Sum(s => s.Count);
}

/// <summary>A lab ("Cutscenes 2") entry: where the dressing loads, for building its chip. Bg as Stage.Bg (no "bg/").</summary>
public sealed record LabEntry(uint Row, string Name, string Quest, string Bg, uint TerritoryId, bool SetPiece = false);

/// <summary>
/// Loads the embedded cutscene-dressings.json (derived offline from the game data).
/// Best-effort: a missing or garbled resource yields an empty catalog, never a throw.
/// </summary>
public sealed class DressingCatalog
{
    private const string ResourceName = "cutscene-dressings.json";
    // b263: experimental "Cutscenes 2" set (derived offline the same way). Hides read at runtime.
    private const string LabResourceName = "cutscene-dressings-lab.json";

    // LGB asset type (as baked) -> runtime layout instance type. Only types LayoutInstanceVisibility can switch off.
    private static readonly Dictionary<uint, InstanceType> HideTypes = new()
    {
        [1] = InstanceType.BgPart, [3] = InstanceType.Light, [4] = InstanceType.Vfx, [6] = InstanceType.SharedGroup,
        [57] = LayoutInstanceVisibility.CollisionBox,   // b342: invisible walls (e.g. a zone's end-of-world boundary)
    };

    private readonly Dictionary<uint, Dressing> byRow = new();
    private readonly Dictionary<uint, DressingDto> dtoByRow = new();   // b350: the entries as loaded, for map-edit export
    private readonly List<LabEntry> lab = new();

    public int Count => byRow.Count;

    /// <summary>Lab entries in ranked order, for the "Cutscenes 2" chip.</summary>
    public IReadOnlyList<LabEntry> Lab => lab;

    /// <summary>Where this catalog's data came from ("embedded" or "ingest &lt;game version&gt;"), for logs/status.</summary>
    public string Source { get; }

    public static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>The shipped data (embedded resources): the bootstrap until a runtime ingest for this game version exists.</summary>
    public DressingCatalog(IPluginLog log)
    {
        Source = "embedded";
        Add(log, ReadEmbedded(log, ResourceName), isLab: false, ResourceName);
        Add(log, ReadEmbedded(log, LabResourceName), isLab: true, LabResourceName);
        log.Information("[Dressing] catalog loaded (embedded): " + (byRow.Count - lab.Count) + " curated + " + lab.Count + " lab dressing(s)");
    }

    /// <summary>b272: data produced at runtime by DressingIngest from the installed game (same shape as the embedded files).</summary>
    public DressingCatalog(IPluginLog log, FileDto curated, FileDto labData, string source)
    {
        Source = source;
        Add(log, curated, isLab: false, "ingest curated");
        Add(log, labData, isLab: true, "ingest lab");
        log.Information("[Dressing] catalog loaded (" + source + "): " + (byRow.Count - lab.Count) + " curated + " + lab.Count + " lab dressing(s)");
    }

    private static FileDto? ReadEmbedded(IPluginLog log, string resourceName)
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var res = Array.Find(asm.GetManifestResourceNames(), n => n.EndsWith(resourceName, StringComparison.OrdinalIgnoreCase));
            if (res == null) { log.Warning("[Dressing] " + resourceName + " not embedded"); return null; }
            using var stream = asm.GetManifestResourceStream(res);
            if (stream == null) return null;
            using var reader = new StreamReader(stream);
            return JsonSerializer.Deserialize<FileDto>(reader.ReadToEnd(), JsonOptions);
        }
        catch (Exception ex) { log.Warning("[Dressing] " + resourceName + " read failed: " + ex.Message); return null; }
    }

    private void Add(IPluginLog log, FileDto? dto, bool isLab, string what)
    {
        try
        {
            foreach (var d in dto?.Dressings ?? new List<DressingDto>())
            {
                var props = new List<DressingProp>();
                foreach (var p in d.Props ?? new List<PropDto>())
                    // b273: Path may be empty for a collision-only entry (a mesh added under a part the level already draws)
                    if ((!string.IsNullOrEmpty(p.Path) || !string.IsNullOrEmpty(p.Coll) || p.Box) && p.Pos is { Length: 3 } && p.Rot is { Length: 3 } && p.Scale is { Length: 3 })
                        props.Add(new DressingProp(p.Box ? "" : p.Path ?? "", V(p.Pos), V(p.Rot), V(p.Scale), string.IsNullOrEmpty(p.Coll) ? null : p.Coll, p.Box));
                var hides = new Dictionary<InstanceType, HashSet<ulong>>();
                foreach (var h in d.Hides ?? new List<uint[]>())   // [instanceId, layerId & 0xFFFF, assetType]
                    if (h is { Length: 3 } && HideTypes.TryGetValue(h[2], out var type))
                    {
                        if (!hides.TryGetValue(type, out var set)) hides[type] = set = new HashSet<ulong>();
                        set.Add(LayoutInstanceVisibility.Key((ushort)h[1], h[0]));
                    }
                Vector3? spawn = d.Spawn is { Length: 3 } ? V(d.Spawn) : null;
                if (isLab && byRow.ContainsKey(d.Row)) continue;   // curated wins
                var lights = (d.Lights ?? new List<LightDto>()).Where(l => l.Source != 0 && l.Offset is { Length: 3 }).Select(l => new LightCopy(l.Source, V(l.Offset!), l.Yaw, l.Pivot is { Length: 3 } ? V(l.Pivot) : default,
                    l.Rot is { Length: 3 } ? V(l.Rot) : null, l.Power > 0 ? l.Power : 1f, l.Night, l.Reach > 0 ? l.Reach : 1f)).ToList();
                var vfx = (d.Vfx ?? new List<VfxDto>()).Where(v => !string.IsNullOrEmpty(v.Path) && v.Pos is { Length: 3 })
                    .Select(v => new VfxCopy(v.Path!, V(v.Pos!), v.Rot is { Length: 3 } ? V(v.Rot) : Vector3.Zero, v.Scale is { Length: 3 } ? V(v.Scale) : Vector3.One, v.Night)).ToList();
                dtoByRow[d.Row] = d;
                byRow[d.Row] = new Dressing(d.Row, d.Name ?? ("cutscene " + d.Row), d.Cutb ?? "", hides,
                    d.HideOther ?? new Dictionary<string, int>(), props, spawn, d.HidesFromCutb, lights.Count > 0 ? lights : null, d.ExactHides,
                    vfx.Count > 0 ? vfx : null);
                if (isLab && !string.IsNullOrEmpty(d.Bg))
                    lab.Add(new LabEntry(d.Row, d.Name ?? ("cutscene " + d.Row), d.Quest ?? "", d.Bg, d.Tt, d.SetPiece));
            }
        }
        catch (Exception ex) { log.Warning("[Dressing] " + what + " load failed: " + ex.Message); }
    }

    public bool TryGet(uint row, out Dressing dressing) => byRow.TryGetValue(row, out dressing!);

    /// <summary>b350: the entry as loaded (map-edit export).</summary>
    public bool TryGetDto(uint row, out DressingDto dto) => dtoByRow.TryGetValue(row, out dto!);

    /// <summary>b350: add or replace a user map edit (8000xx) as a map stage.</summary>
    public void Upsert(IPluginLog log, DressingDto d)
    {
        byRow.Remove(d.Row); dtoByRow.Remove(d.Row); lab.RemoveAll(l => l.Row == d.Row);
        Add(log, new FileDto { Dressings = new List<DressingDto> { d } }, isLab: true, "map edit " + d.Row);
    }

    /// <summary>b350: drop a user map edit whose file is gone.</summary>
    public void Remove(uint row) { byRow.Remove(row); dtoByRow.Remove(row); lab.RemoveAll(l => l.Row == row); }

    private static Vector3 V(float[] a) => new(a[0], a[1], a[2]);

    // Data shape shared by the embedded files, the runtime ingest and its cache.
    public sealed class FileDto { public List<DressingDto>? Dressings { get; set; } }
    public sealed class DressingDto
    {
        public uint Row { get; set; }
        public string? Name { get; set; }
        public string? Cutb { get; set; }
        public List<uint[]>? Hides { get; set; }
        public Dictionary<string, int>? HideOther { get; set; }
        public List<PropDto>? Props { get; set; }
        public float[]? Spawn { get; set; }
        public string? Quest { get; set; }          // lab only
        public string? Bg { get; set; }             // lab only: stage bg (Stage.Bg form)
        public uint Tt { get; set; }                // lab only: TerritoryType (0 = swap stage)
        public bool HidesFromCutb { get; set; }     // lab: read hides from the cutb at runtime
        public bool ExactHides { get; set; }        // b278 map edits: hides are complete; skip the live replacement-hide scan
        public bool SetPiece { get; set; }          // b287 lab: a scene built from bundles (UI subsection)
        public List<LightDto>? Lights { get; set; } // b274 map edits: live level lights to copy
        public List<VfxDto>? Vfx { get; set; }      // b348 map edits: game effects to play
    }
    public sealed class VfxDto
    {
        public string? Path { get; set; }
        public float[]? Pos { get; set; }
        public float[]? Rot { get; set; }           // Euler (radians)
        public float[]? Scale { get; set; }
        public bool Night { get; set; }
    }
    public sealed class LightDto
    {
        public uint Source { get; set; }            // layout instance key of the level light
        public float[]? Offset { get; set; }
        public float Yaw { get; set; }              // b277: then turned by Yaw (radians) about Pivot
        public float[]? Pivot { get; set; }
        public float[]? Rot { get; set; }           // b345: Euler (radians), replaces the source light's rotation (aim a spot)
        public float Power { get; set; } = 1f;      // b345: intensity multiplier
        public bool Night { get; set; }             // b345: shown only between 18:00 and 06:00 Eorzea time
        public float Reach { get; set; } = 1f;      // b347: range multiplier (Range and MaxRange)
    }
    public sealed class PropDto
    {
        public string? Path { get; set; }
        public float[]? Pos { get; set; }
        public float[]? Rot { get; set; }
        public float[]? Scale { get; set; }
        public string? Coll { get; set; }
        public bool Box { get; set; }               // b276: box collider (Scale = half extents)
        public int? Parent { get; set; }             // b350: index of the prop this one rides on (Patch host), for map-edit export
    }
}
