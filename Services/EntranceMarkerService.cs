using System;
using System.Collections.Generic;
using Dalamud.Game;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using Lumina.Excel.Sheets;

namespace HMSync.Services;

/// <summary>
/// b355 (Q-0063): hide dungeon entrance / exit / shortcut event objects on HMS-loaded maps: the "Entrance" / "Exit" name and
/// the shield marker over them, and the object itself. Their shimmering curtains are effects inside the same objects'
/// prefabs (b0263_warp_y entrance, b0005_warp_y exit, b0144_warp_y shortcut, b0150_eext_y exit) and are hidden by the
/// all-maps effect pass in ZoneLoadService; this service takes the object, its nameplate and marker.
///
/// Which objects: EObj rows whose English name (EObjName, read in English whatever the client language) is "entrance",
/// "exit" or "shortcut", or starts with "exit to " / "entrance to ". Levers, each saved the first time and restored on Stop:
/// RenderFlags 0x02 (the Penumbra-safe hide NpcVisibilityService uses), NamePlateIconId 0 (the marker), and the targetable
/// bit cleared (an invisible "Entrance" must not be tab-targeted). A zone change forgets the saved state without restoring:
/// the objects are gone and their indices may belong to new ones.
/// </summary>
public sealed unsafe class EntranceMarkerService : IDisposable
{
    private const VisibilityFlags Invisible = (VisibilityFlags)0x02;
    private readonly IObjectTable objectTable;
    private readonly IPluginLog log;
    private readonly HashSet<uint> entranceIds = new();
    private readonly Dictionary<ushort, (uint baseId, uint icon, ObjectTargetableFlags targetable, bool wasHidden)> saved = new();
    private int throttle;
    private bool reported;

    public EntranceMarkerService(IObjectTable objectTable, IDataManager data, IPluginLog log)
    {
        this.objectTable = objectTable;
        this.log = log;
        try
        {
            var names = data.GetExcelSheet<EObjName>(ClientLanguage.English);
            if (names != null)
                foreach (var row in names)
                {
                    var n = row.Singular.ExtractText().Trim().ToLowerInvariant();
                    if (n is "entrance" or "exit" or "shortcut" || n.StartsWith("exit to ") || n.StartsWith("entrance to "))
                        entranceIds.Add(row.RowId);
                }
            log.Information("[HMSync] EntranceMarker: " + entranceIds.Count + " entrance / exit / shortcut object kind(s) known");
        }
        catch (Exception ex) { log.Warning("[HMSync] EntranceMarker: EObjName read failed, entrance objects stay visible: " + ex.Message); }
    }

    /// <summary>Framework thread, every frame while an HMS map is loaded; works every ~0.5 s (objects stream in).</summary>
    public void Update()
    {
        if (entranceIds.Count == 0 || ++throttle < 30) return;
        throttle = 0;
        int hid = 0;
        foreach (var obj in objectTable)
        {
            var go = (GameObject*)obj.Address;
            if (go == null || go->ObjectKind != ObjectKind.EventObj || !entranceIds.Contains(go->BaseId)) continue;
            var idx = (ushort)obj.ObjectIndex;
            if (!saved.ContainsKey(idx))
            {
                saved[idx] = (go->BaseId, go->NamePlateIconId, go->TargetableStatus, (go->RenderFlags & Invisible) != 0);
                hid++;
            }
            if (go->NamePlateIconId != 0) go->NamePlateIconId = 0;
            if ((go->TargetableStatus & ObjectTargetableFlags.IsTargetable) != 0) go->TargetableStatus &= ~ObjectTargetableFlags.IsTargetable;
            if ((go->RenderFlags & Invisible) == 0) go->RenderFlags |= Invisible;
        }
        if (hid > 0 && !reported) { reported = true; log.Information("[HMSync] EntranceMarker: hid " + hid + " entrance / exit object(s) (name, marker, body)"); }
    }

    /// <summary>Restore everything we touched (session stop on the same map).</summary>
    public void Stop()
    {
        foreach (var (idx, s) in saved)
        {
            var obj = objectTable[idx];
            if (obj == null) continue;
            var go = (GameObject*)obj.Address;
            if (go == null || go->BaseId != s.baseId) continue;   // the slot holds something else now
            go->NamePlateIconId = s.icon;
            go->TargetableStatus = s.targetable;
            if (!s.wasHidden) go->RenderFlags &= ~Invisible;
        }
        Forget();
    }

    /// <summary>Zone change: drop the saved state without touching objects (they are being freed).</summary>
    public void Forget() { saved.Clear(); reported = false; throttle = 0; }

    public void Dispose() => Stop();
}
