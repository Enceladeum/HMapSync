using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Plugin.Services;
using HMSync.World;
using MdlFile = Lumina.Data.Files.MdlFile;
using static HMSync.Features.CutsceneDressing.DressingCatalog;

namespace HMSync.Features.CutsceneDressing;

// ============================================================================
// MapEdits - dressings that are not cutscenes: a level rebuilt from parts of itself and of a sibling level, derived from
// the installed game at ingest time (no baked numbers), and played through the same dressing path (spawn, hide,
// collision, peer sync by row id).
//
// First edit (b273): The For'ard Cabins (inn TT 1205, level y6ti) is a cut-down copy of Tuliyollal's pier (y6t1). Only
// the cottage players arrive in is furnished; the other three are the city's empty exterior shells, and none of the pier
// carries collision (only the inn floor is walkable). The edit:
//   cottages   anchors = the sibling level's cottage body model (y6t1_v1_room1) instances; the furnished cottage is the
//              anchor nearest the inn's own cottage models (layer "hotel"); every other anchor is a target, offset by the
//              anchor difference (all share one rotation, checked)
//   footprint  the union of the bounding boxes of the furnished cottage's own inn models (MdlFile), shifted per target
//   copy       every inn-only instance (layer not prefixed by the sibling level's code) inside the source footprint, unless
//              the same model already stands at the shifted spot; BgParts keep their own collision mesh
//   hide       sibling-layer instances inside a target footprint with no counterpart in the furnished cottage (the
//              exterior shell parts the inn model replaces)
//   collision  pier parts (the anchors' layer) that the city gives a .pcb and the inn does not: the city's mesh at the
//              inn's transform; pier parts the city walks on through its terrain instead: the city's collision tiles
//              that contain them
// ============================================================================
public static class MapEdits
{
    // Unbind: event objects (by EObjName) whose driven layout object is swapped for a free copy of itself (b274: the inn's
    // "wooden door" exit holds its door shut; the copies in the other cottages open on approach with no collision).
    // MainPier (b277): model-name prefix of the main pier; when set, the last cottage is also placed turned 180 degrees about
    // its connector's junction on that pier (a fifth cottage facing the open sea). Empty = no turned copy.
    private sealed record Spec(uint Row, uint Tt, string Level, string Sibling, string AnchorModel, string FootprintLayer, string Suffix, string[] Unbind, string MainPier);

    private static readonly Spec[] Specs =
    {
        new(900001, 1205, "ex5/02_ykt_y6/twn/y6ti", "ex5/02_ykt_y6/twn/y6t1", "y6t1_v1_room1.mdl", "hotel", "all cottages furnished", new[] { "wooden door" }, "y6t1_b0_pier"),
    };

    private const float Same = 0.1f;       // same model "already there": positions agree to 10 cm
    private const float Match = 0.05f;     // inn part == city part (copied verbatim, so they agree to float precision)

    public const string Quest = "Map edit";

    public static List<DressingDto> Derive(IDataManager data, IPluginLog log)
    {
        var outList = new List<DressingDto>();
        foreach (var s in Specs)
        {
            try { var d = DeriveOne(data, s, log); if (d != null) outList.Add(d); }
            catch (Exception ex) { log.Warning("[MapEdits] " + s.Row + " failed: " + ex.Message); }
        }
        foreach (var r in Restyles)   // b305
        {
            try { var d = DeriveRestyle(data, r, log); if (d != null) outList.Add(d); }
            catch (Exception ex) { log.Warning("[MapEdits] " + r.Row + " failed: " + ex.Message); }
        }
        return outList;
    }

    // ── b305: RESTYLE edits ─────────────────────────────────────────────────────────────────────────────────────────────
    // A level's own look with one style removed, as its own pickable entry (the plain load is untouched). Within the layers
    // whose name starts with LayerPrefix: hide every BG part whose file name matches HidePattern AND that carries a purple
    // glow material (g_EmissiveColor brightest channel > 0.2 and blue >= 1.4 x green: the neon, not the warm or white
    // lights); hide every part named in Swap and place the replacement model at the same transform (the replacement's own
    // collision, read from the level it ships in). Everything is read from the installed game at ingest time.
    //
    // First (b305, 900002): Alexandria (TT 1199, x6d3), the phase-1 medieval town, without its purple neon. The gates
    // x6d3_a1_arf11 / arf16 go too (user: "remove the arf gates too for now"); lamps become Mist housing lamps (shape match
    // by LOD0 bounds across every level: lmp01 1.55 x 3.60 m -> s1h1_a0_lamp2, lmp02 2.39 x 6.21 m flat -> s1h1_a0_lamp5).
    // Neon (b330): true = Alexandria's purple-neon rules (HidePattern parts are hidden only when they glow purple, and purple
    // point lights in the layers go off). false = HidePattern hides every match and lights are left alone.
    // Rebuild (b330): automatic ruin-to-intact swaps, see RebuildRule.
    private sealed record Restyle(uint Row, uint Tt, string Level, string LayerPrefix, string Suffix, string HidePattern, (string From, string To, float Scale)[] Swap,
        string[]? HideModels = null, bool Neon = true, RebuildRule? Rebuild = null, Fixes? Fix = null);

    // b330: ruins become their intact building. Family: regex over the model file name with groups (1) prefix, (2) family
    // digit, (3) variant digit. A model of the family placed in a layer matching RuinLayer and never outside one is a ruin;
    // models of the family placed outside ruin layers are intact donors. Each ruin takes the donor of its own family (same
    // prefix + family digit) whose model-space XZ footprint overlaps its own best, if that overlap (intersection / union) is
    // at least MinOverlap; the donor goes at the ruin's exact transform with its own collision. Ruins without such a donor
    // are left as they are and listed in the log (candidates for hand stitching).
    private sealed record RebuildRule(string Family, string RuinLayer, float MinOverlap);

    // b331: hand-picked fixes on top of a Restyle.
    // ModelSwap: every placed From (file name) is hidden and replaced by To[k], k cycling per instance; Upright keeps only the
    // heading (for broken lamps that lean); Unit = place at scale 1; Extra (full path) goes at the same transform on every
    // ExtraEvery-th replacement (0 = never), e.g. a flag on a lamp.
    // BoxColl (b332): the replacement ships without collision (cutscene sets): give it a box collider of its own LOD0 bounds.
    private sealed record ModelSwap(string From, string[] To, bool Upright = false, bool Unit = false, string? Extra = null, int ExtraEvery = 0, bool BoxColl = false);
    // Reassembly: each placed Piece lying within MaxDist of an Anchor is hidden and set back at that Anchor's transform
    // (the piece is modelled in place above the anchor's origin). Nearest pairs first, one piece per anchor.
    private sealed record Reassembly(string Piece, string Anchor, float MaxDist);
    // Righting: Model (modelled in place on Onto's origin, but placed toppled) is hidden and set at Onto's transform; every
    // part matching Attach whose origin lies inside Model's box (+Margin) moves rigidly with it.
    private sealed record Righting(string Model, string Onto, string Attach, float Margin);
    private sealed record Fixes(ModelSwap[]? Swaps = null, Reassembly[]? Reassemble = null, Righting[]? Right = null, string[]? HideGroups = null, Tweak[]? Tweaks = null,
        Highway[]? Roads = null, AddProp[]? Adds = null, Drop[]? Drops = null, Nudge[]? Nudges = null,
        uint[]? HideIds = null, BoxProp[]? Boxes = null);   // b342: any level instance by id (e.g. end-of-world walls); plain box colliders
    // b342: a plain box collider (no model): Centre, half extents, yaw (radians).
    private sealed record BoxProp(Vector3 Centre, Vector3 Half, float Yaw, string Why);
    // b334: rebuild a collapsed elevated road. A centripetal Catmull-Rom curve through Points (XZ), with Before / After as
    // phantom points so each end leaves along the surviving deck's own heading, is paved with straight Deck pieces (model
    // length DeckLen along its local Z, origin on the centreline at the deck's ground datum), stretched in Z by Pad so the
    // joins overlap on bends; the datum height runs linearly from Y0 to Y1. A Pillar pair (yaw and yaw + pi, the way the
    // surviving piers are placed) goes every PillarEvery metres. Every part matching HideRx whose origin lies within
    // Corridor metres of the curve (any layer) is hidden: the fallen slabs, stubs, columns and chunks of the old road.
    private sealed record Highway(string Name, string Deck, float DeckLen, string Pillar, float PillarEvery, Vector2[] Points, Vector2 Before, Vector2 After,
        float Y0, float Y1, string HideRx, float Corridor, float Pad, float Step = 0,   // b334: Step = piece spacing (0 = DeckLen - 1)
        string? RelayRx = null, float DeckTop = 28.8f, bool HideOnly = false);   // b338: HideOnly = corridor hide only (no paving / re-lay / piers)
    // b336 RelayRx (user: "match the segment by segment sequentially. gaps are fine ... there shouldn't be sharp corners"):
    // instead of paving with Deck, every corridor part matching RelayRx (the road's own fallen pieces) is re-laid on the
    // curve: slid to the nearest curve point, levelled with its top at datum + DeckTop, and turned so one of its sides
    // follows the curve (of the four quarter-turns, the one closest to how it lies now). Each piece keeps its own shape,
    // so the bends are the game's curved slabs, not angled straights.
    // b336: a hand-placed extra part (e.g. a mirrored copy), with its own collision.
    private sealed record AddProp(string Path, Vector3 Pos, Vector3 Rot, string Why, Vector3? Scale = null);   // b339: Scale (columns stretched to the ground)
    // b339: a part left hanging where a hidden fallen slab used to hold it up: the Model instance nearest At (within 1.5 m,
    // any layer) is hidden and set back at the same XZ and turn, with its origin at Y (the terrain under it).
    private sealed record Drop(string Model, Vector3 At, float Y);
    // b339: a building in the rebuilt road's way: the Model instance nearest At (within 1.5 m) is treated as standing at
    // At + By before any swap / rebuild places its replacement; Clear hides it with no replacement (it sat right under the road).
    // b340: Yaw (radians, absolute) turns it as well, so a rebuilt neighbour sits parallel to the one it clashed with.
    private sealed record Nudge(string Model, Vector3 At, Vector3 By, bool Clear, float? Yaw = null);
    // b333: a per-instance heading fix for a swap: a From instance within Radius of Near gets YawAdd radians.
    private sealed record Tweak(string Model, Vector3 Near, float Radius, float YawAdd);

    private static readonly Restyle[] Restyles =
    {
        new(900002, 1199, "ex5/01_xkt_x6/dun/x6d3", "phs01", "old town, no neon", @"_arf\d+\.mdl$",
            new[]
            {
                // b307: Empyreum lamps (user picked them from the render sheet: dark Victorian iron, like the originals).
                // Empyreum has no short standing lamp, so the short lmp01 (3.6 m) gets the same 7.5 m post at half scale.
                ("x6d3_a1_lmp01.mdl", "bg/ffxiv/roc_r1/hou/common/bgparts/r1h0_a1_lmp2a.mdl", 0.5f),
                ("x6d3_a1_lmp02.mdl", "bg/ffxiv/roc_r1/hou/common/bgparts/r1h0_a1_lmp2a.mdl", 1.0f),
            },
            // b309: the holographic "sky" over the town is a MODEL, not the env: x6d3_a0_sha01 (529 x 1948 x 1948 m shell at
            // (-117, 613, -247), layer phs01_props, lightshaft shader, textures x6d3_a0_sha01_d/sha02_d). User found it with
            // the collider tool ("found it. it's x6d3 a0 sha01"). Hidden outright, like the neon.
            new[] { "x6d3_a0_sha01.mdl" }),

        // b330: Garlemald (TT 958, m5f2) rebuilt. User: "remove garbage, auto swap broken buildings for their intact
        // equivalents with the same rotation". The game names each building family by its tens digit: q1_stcN0 is the
        // intact building (placed in the coalition camp m5f2_rengou or the station m5f2_eki), q1_stcN1..N4 are its ruins
        // (placed in the city layers m5f2_toshi_*). Measured 2026-11-28: stc11/12 -> stc10, stc21/22 -> stc20, stc26 -> stc25,
        // stc31/33/34 -> stc30, stc51 -> stc50, stc61 -> stc60 (footprints overlap 0.8 or more). No intact 4x/7x/8x exists
        // (stc41-44 tower + dome + platform, stc71-74, stc81-83) and stc13/14/32 are partial; all left for hand stitching.
        // Hidden: war machina (_wep), rubble (_rub) and debris (_gare): 648 parts.
        new(900003, 958, "ex4/02_mid_m5/fld/m5f2", "m5f2_", "rebuilt, no rubble", @"_(wep|rub|gare)\d+\.mdl$",
            Array.Empty<(string, string, float)>(),
            // b332: the lone fallen dome (stc44 at 337, 26, -444) is debris once the towers carry their own dome.
            HideModels: new[] { "m5f2_q1_stc44.mdl", "m5f2_q1_stc73.mdl", "m5f2_q1_stc74.mdl" }, Neon: false,   // b333: 73 middles + 74 crowns are debris once 72 is whole
            Rebuild: new RebuildRule(@"^(m5f2_q1_stc)(\d)(\d)\.mdl$", @"_toshi_", 0.75f),
            // b331 (user, after the first walk-through):
            Fix: new Fixes(
                Swaps: new[]
                {
                    // b332 (user: "n4e5 garlemald pre war has single armed lamp posts alight - STEAL IT"): the single-arm
                    // lamps stcc0 / stcc4 are n4e5_q1_lig01 ruined (identical bounds, footprint overlap 0.98); the twisted
                    // stcc1 / stcc3 get it too, stood upright. n4e5 is a cutscene set (no collision); lamps need none.
                    new ModelSwap("m5f2_q1_stcc0.mdl", new[] { N4 + "n4e5_q1_lig01.mdl" }, Upright: true, Unit: true),
                    new ModelSwap("m5f2_q1_stcc4.mdl", new[] { N4 + "n4e5_q1_lig01.mdl" }, Upright: true, Unit: true),
                    new ModelSwap("m5f2_q1_stcc1.mdl", new[] { N4 + "n4e5_q1_lig01.mdl" }, Upright: true, Unit: true),
                    new ModelSwap("m5f2_q1_stcc3.mdl", new[] { N4 + "n4e5_q1_lig01.mdl" }, Upright: true, Unit: true),
                    // The double-arm a2_obj05 keeps the 1345 lamppost (m6d2_a1_lmp02), flag m6d2_a1_arf05 on every second
                    // one (in 1345 the flag shares the lamp's transform).
                    new ModelSwap("m5f2_a2_obj05.mdl", new[] { M6 + "m6d2_a1_lmp02.mdl" }, Upright: true, Unit: true, Extra: M6 + "m6d2_a1_arf05.mdl", ExtraEvery: 2),
                    // b332: intact buildings from n4e5 for the families 958 has no intact model of (footprint overlap with
                    // quarter turns tried; k=0 best in every case): 4x tower stc41 / stc42 -> n4e5_q1_stc04 (domed, 87 m;
                    // 0.93 / 0.91), 7x stc71 -> n4e5_q1_stc07 (0.81), 8x stc81 -> n4e5_q1_stc08 (arched base, 0.98). No
                    // collision ships with them, so each gets a box collider of its bounds.
                    // b333: Upright on all of these (the ruins lean; user: "normalise ... along horizontal plane").
                    new ModelSwap("m5f2_q1_stc41.mdl", new[] { N4 + "n4e5_q1_stc04.mdl" }, Upright: true, BoxColl: true),
                    new ModelSwap("m5f2_q1_stc42.mdl", new[] { N4 + "n4e5_q1_stc04.mdl" }, Upright: true, BoxColl: true),
                    new ModelSwap("m5f2_q1_stc71.mdl", new[] { N4 + "n4e5_q1_stc07.mdl" }, Upright: true, BoxColl: true),
                    new ModelSwap("m5f2_q1_stc81.mdl", new[] { N4 + "n4e5_q1_stc08.mdl" }, Upright: true, BoxColl: true),
                    // b333 (user: "stc72 here should be swapped to an intact model"): the 7x stump takes the whole n4e5
                    // tower too (replaces b331's 72+73 reassembly; the twin of the stc07 already left of it).
                    new ModelSwap("m5f2_q1_stc72.mdl", new[] { N4 + "n4e5_q1_stc07.mdl" }, Upright: true, BoxColl: true),
                    // b334 (user: "q1_stc32: swap them for these tower bad boys"): the fallen 3x/domed fragments (lying at
                    // 86-101 deg, one near the senate) become the n4e5 domed tower, stood up where they lie.
                    new ModelSwap("m5f2_q1_stc32.mdl", new[] { N4 + "n4e5_q1_stc04.mdl" }, Upright: true, BoxColl: true),
                    // b332 (user: "stc13 and stc14 is the same house, front half, rear part. Is there a whole house?"): yes,
                    // stc10 (= n4e5_q1_stc01). Both halves share its front edge (Z max 1.3-1.9 vs 2.3), so a whole stc10
                    // goes at each half's transform. They are separate houses on the map (15-60 m apart), not pairs.
                    new ModelSwap("m5f2_q1_stc13.mdl", new[] { M5 + "m5f2_q1_stc10.mdl" }, Upright: true),
                    new ModelSwap("m5f2_q1_stc14.mdl", new[] { M5 + "m5f2_q1_stc10.mdl" }, Upright: true),
                    // Dead trees tre01 / tre03 -> tre02 of the same set (p1 alternates with tre31); tre02 is kept.
                    new ModelSwap("m5f2_p0_tre01.mdl", new[] { M5 + "m5f2_p0_tre02.mdl" }),
                    new ModelSwap("m5f2_p1_tre01.mdl", new[] { M5 + "m5f2_p1_tre02.mdl" }),   // b333: the snow-topped tre02 only
                    // b337 (user: the p2_tre03 replacements "are all black stubs ... what we need is the snow-topped tree"):
                    // every p2 tree, the p2_tre03 stubs included, becomes the snow-topped p1_tre02 (11 x 14 m, closest in
                    // size to the p2 set; p0_tre02 is the larger alternative).
                    new ModelSwap("m5f2_p2_tre01.mdl", new[] { M5 + "m5f2_p1_tre02.mdl" }),
                    new ModelSwap("m5f2_p2_tre02.mdl", new[] { M5 + "m5f2_p1_tre02.mdl" }),
                    new ModelSwap("m5f2_p2_tre03.mdl", new[] { M5 + "m5f2_p1_tre02.mdl" }),
                },
                // The toppled tower middles (stc73, modelled in place from 3.5 m up) go back on their stumps (stc72); each 73
                // lies 13-22 m from its stump. The crown stc74 waits for the user's offset.
                // b333: stc72 is now swapped whole (above); the b331 reassembly of stc73 onto it is retired.
                // b333: the one stcc3 lamp near (245, 12, -255) faced away from the road.
                Tweaks: new[] { new Tweak("m5f2_q1_stcc3.mdl", new Vector3(245, 12, -255), 12f, MathF.PI) },
                // b334: Alta Strata (layer m5d2_kousoku). Surviving ends (measured): the west run of hig00 along Z -39.9
                // ends at the broken edge of hig02 at X -389.4 (heading +X, datum Y 10.5); the north run between the twin
                // towers (hig04 / hig02 / hig18 piers at X 79.87, datum Y 12.08) ends at Z -437.0 and Z -522.6. The route
                // between them is read off the pier stubs still standing in pairs either side of the road (midpoints
                // (-234.4, -28), (-185.6, -38), (11.7, -148), then X 79.9 from Z -206 to -371) and the fallen slabs
                // hig21-27 lying along it. South of the towers the piers continue along X ~80 to Z -720; that run stops at
                // -760, short of the upper platform (its junction is the platform phase).
                Roads: new[]
                {
                    new Highway("Alta Strata (west to the towers)", M5 + "m5f2_q1_hig00.mdl", 65f, M5 + "m5f2_q1_hig10.mdl", 60f,
                        new[] { new Vector2(-389.4f, -39.9f), new Vector2(-300f, -34f), new Vector2(-234.4f, -28f), new Vector2(-185.6f, -38f),
                                new Vector2(-124f, -52f), new Vector2(-40f, -80f), new Vector2(20f, -140f), new Vector2(79.9f, -240f),
                                new Vector2(79.9f, -300f), new Vector2(79.87f, -437.0f) },
                        Before: new Vector2(-450f, -39.9f), After: new Vector2(79.87f, -500f), Y0: 10.5f, Y1: 12.08f,
                        HideRx: @"_hig(0[3]|1[1-7]|2[0-7]|3[0-4])\.mdl$", Corridor: 45f, Pad: 8f, Step: 32f,
                        HideOnly: true),   // b338: hide only; the road itself is the explicit placements in Adds
                    new Highway("Alta Strata (south of the towers)", M5 + "m5f2_q1_hig00.mdl", 65f, M5 + "m5f2_q1_hig18.mdl", 60f,
                        new[] { new Vector2(79.87f, -522.6f), new Vector2(79.9f, -640f), new Vector2(79.9f, -760f) },
                        Before: new Vector2(79.87f, -460f), After: new Vector2(79.9f, -820f), Y0: 12.08f, Y1: 12.08f,
                        HideRx: @"_hig(1[1-7]|2[0-7]|3[0-4])\.mdl$", Corridor: 40f, Pad: 3f, HideOnly: true),
                },
                // The fallen second tower qi_buil1 (modelled from 14.9 m up on the stump's origin; same handedness as the
                // stump qi_buil2) goes back on qi_buil2, its antenna plt30 and roof ducts with it.
                Right: new[] { new Righting("m5f2_qi_buil1.mdl", "m5f2_qi_buil2.mdl", @"_(plt30|duct1)\.mdl$", 5f) },
                // A war machine inside a SharedGroup prefab, out of reach of the model-name pattern.
                HideGroups: new[] { "sgbg_m5f2_q0_wep03.sgb" },
                // b336 (user: "a hanging bridge half buil04 - copy, rotate 180 and glue it to the opposite building"): the
                // twin towers mirror each other across X 80 (qi_buil0 at 11.5, its mirrored twin qi_buil2 at 148.5). The
                // half-bridge qi_buil4 at (51.73, 82.03, -444.49) spans X 33.7-78.0 from the left tower's face; turned
                // 180 deg and mirrored to X 108.27 it spans 82.0-126.3, meeting the right tower's face (122.6). Its Z
                // bounds are symmetric (+-12.1), so the turn does not shift it sideways.
                Adds: new[]
                {
                    new AddProp(M5 + "m5f2_qi_buil4.mdl", new Vector3(108.27f, 82.03f, -444.49f), new Vector3(0, MathF.PI, 0), "mirrored half-bridge"),
                    // b338 Alta Strata, solved offline from the slabs' own geometry: each slab's centre line (hig02b vertices 0.4 m above
                    // its road surface par01c) gives its entry / exit points; the curved slabs (hig21-27) are authored in world orientation,
                    // so each is placed at rotation 0 and chained from the west stub's broken edge (-389.4, -39.9) with a uniform 19.1 m gap.
                    // A straight hig20 covers the north run to the towers. b339 (user: "1-3 which now are suspended mid air ... add more
                    // support pillars - equidistant ... the slope leads up to segment no 4"): the south run is three hig20 pitched 4.29 deg
                    // with 31.1 m gaps, rising from the stub edge (79.87, surface 37.47, -522.6) to surface 56.5 at Z -776, where the
                    // platform's segment 4 will meet it. Pylons (b340/b341; user: "the stub provides a clean template on how they should hug
                    // the road", "broad part towards the rail, narrow facing outwards ... some pillars are too dense"): the deck edge on each
                    // side is a smoothed envelope of the slab's outermost vertices; the pylon's local X 16.2 (the deck edge in the stub's frame)
                    // is put on it, facing away from the OTHER rail; height = deck surface there - 25.39. Stations run along the whole road by
                    // arc length, one pair about every 55 m (at least one per slab), on slab sections only.
                    // Where the terrain (958's collision, Terrain groups) lies below a pylon's foot, hig14 columns stretched in Y reach it.
                    new AddProp(M5 + "m5f2_q1_hig20.mdl", new Vector3(-365.17f, 10.56f, -39.62f), new Vector3(0.0000f, 0.0000f, 0.0000f), "Alta Strata: west curve"),
                    new AddProp(M5 + "m5f2_q1_hig21.mdl", new Vector3(-244.01f, 32.38f, -47.19f), new Vector3(0.0000f, 0.0000f, 0.0000f), "Alta Strata: west curve"),
                    new AddProp(M5 + "m5f2_q1_hig22.mdl", new Vector3(-121.20f, 32.66f, -72.02f), new Vector3(0.0000f, 0.0000f, 0.0000f), "Alta Strata: west curve"),
                    new AddProp(M5 + "m5f2_q1_hig23.mdl", new Vector3(-53.65f, 30.22f, -115.34f), new Vector3(0.0000f, 0.0000f, 0.0000f), "Alta Strata: west curve"),
                    new AddProp(M5 + "m5f2_q1_hig24.mdl", new Vector3(-5.32f, 30.38f, -163.28f), new Vector3(0.0000f, 0.0000f, 0.0000f), "Alta Strata: west curve"),
                    new AddProp(M5 + "m5f2_q1_hig25.mdl", new Vector3(33.01f, 35.44f, -221.08f), new Vector3(0.0000f, 0.0000f, 0.0000f), "Alta Strata: west curve"),
                    new AddProp(M5 + "m5f2_q1_hig26.mdl", new Vector3(61.87f, 30.68f, -282.29f), new Vector3(0.0000f, 0.0000f, 0.0000f), "Alta Strata: west curve"),
                    new AddProp(M5 + "m5f2_q1_hig27.mdl", new Vector3(77.32f, 30.83f, -347.42f), new Vector3(0.0000f, 0.0000f, 0.0000f), "Alta Strata: west curve"),
                    new AddProp(M5 + "m5f2_q1_hig20.mdl", new Vector3(79.92f, 12.08f, -403.42f), new Vector3(0.0000f, 1.5708f, 0.0000f), "Alta Strata: north straight"),
                    new AddProp(M5 + "m5f2_q1_hig20.mdl", new Vector3(80.15f, 16.29f, -579.65f), new Vector3(1.5708f, 1.4958f, 1.5708f), "Alta Strata: south rise"),
                    new AddProp(M5 + "m5f2_q1_hig20.mdl", new Vector3(80.62f, 22.64f, -664.12f), new Vector3(1.5708f, 1.4958f, 1.5708f), "Alta Strata: south rise"),
                    new AddProp(M5 + "m5f2_q1_hig20.mdl", new Vector3(81.09f, 28.98f, -748.58f), new Vector3(1.5708f, 1.4958f, 1.5708f), "Alta Strata: south rise"),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(-386.66f, 10.55f, -39.59f), new Vector3(0.0000f, -1.5758f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig14.mdl", new Vector3(-386.74f, 8.77f, -23.34f), new Vector3(0.0000f, -1.5758f, 0.0000f), "Alta Strata: column", new Vector3(1.000f, 0.087f, 1.000f)),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(-386.51f, 10.55f, -39.65f), new Vector3(0.0000f, 1.5674f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(-340.15f, 10.55f, -39.59f), new Vector3(0.0000f, -1.5741f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(-339.97f, 10.55f, -39.64f), new Vector3(0.0000f, 1.5682f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig14.mdl", new Vector3(-339.92f, 8.03f, -55.89f), new Vector3(0.0000f, 1.5682f, 0.0000f), "Alta Strata: column", new Vector3(1.000f, 0.124f, 1.000f)),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(-278.55f, 10.82f, -40.14f), new Vector3(0.0000f, -1.4690f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(-278.53f, 10.82f, -39.97f), new Vector3(0.0000f, 1.6726f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(-229.29f, 10.82f, -42.52f), new Vector3(0.0000f, -1.2717f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(-225.24f, 10.82f, -43.28f), new Vector3(0.0000f, 1.7298f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(-176.84f, 10.81f, -53.68f), new Vector3(0.0000f, -1.3356f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(-174.73f, 10.81f, -54.49f), new Vector3(0.0000f, 1.6740f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(-121.78f, 11.10f, -74.69f), new Vector3(0.0000f, -1.1047f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(-121.79f, 11.10f, -74.70f), new Vector3(0.0000f, 2.0369f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig14.mdl", new Vector3(-129.09f, 10.00f, -89.22f), new Vector3(0.0000f, 2.0369f, 0.0000f), "Alta Strata: column", new Vector3(1.000f, 0.054f, 1.000f)),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(-75.08f, 11.28f, -102.73f), new Vector3(0.0000f, -0.9121f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig14.mdl", new Vector3(-65.14f, 10.23f, -89.88f), new Vector3(0.0000f, -0.9121f, 0.0000f), "Alta Strata: column", new Vector3(1.000f, 0.051f, 1.000f)),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(-75.29f, 11.28f, -102.33f), new Vector3(0.0000f, 2.2779f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(-39.05f, 11.27f, -132.17f), new Vector3(0.0000f, -0.8388f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(-38.47f, 11.27f, -133.03f), new Vector3(0.0000f, 2.2922f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(1.48f, 11.44f, -176.87f), new Vector3(0.0000f, -0.6709f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(2.11f, 11.44f, -177.70f), new Vector3(0.0000f, 2.4961f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(32.33f, 11.59f, -221.57f), new Vector3(0.0000f, -0.5322f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(32.27f, 11.59f, -221.49f), new Vector3(0.0000f, 2.6099f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig14.mdl", new Vector3(18.26f, 10.51f, -229.73f), new Vector3(0.0000f, 2.6099f, 0.0000f), "Alta Strata: column", new Vector3(1.000f, 0.053f, 1.000f)),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(56.71f, 11.73f, -270.26f), new Vector3(0.0000f, -0.3681f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(56.00f, 11.73f, -268.86f), new Vector3(0.0000f, 2.7423f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(74.05f, 11.89f, -328.09f), new Vector3(0.0000f, -0.1562f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig14.mdl", new Vector3(90.11f, 10.81f, -325.56f), new Vector3(0.0000f, -0.1562f, 0.0000f), "Alta Strata: column", new Vector3(1.000f, 0.053f, 1.000f)),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(74.15f, 11.89f, -327.72f), new Vector3(0.0000f, 3.0313f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig14.mdl", new Vector3(58.00f, 10.81f, -329.51f), new Vector3(0.0000f, 3.0313f, 0.0000f), "Alta Strata: column", new Vector3(1.000f, 0.053f, 1.000f)),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(79.88f, 11.88f, -373.48f), new Vector3(0.0000f, -0.0910f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig14.mdl", new Vector3(96.07f, 10.81f, -372.01f), new Vector3(0.0000f, -0.0910f, 0.0000f), "Alta Strata: column", new Vector3(1.000f, 0.053f, 1.000f)),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(80.47f, 11.88f, -373.16f), new Vector3(0.0000f, 2.9722f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig14.mdl", new Vector3(64.45f, 10.81f, -375.90f), new Vector3(0.0000f, 2.9722f, 0.0000f), "Alta Strata: column", new Vector3(1.000f, 0.053f, 1.000f)),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(79.95f, 12.07f, -428.43f), new Vector3(0.0000f, -0.0033f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig14.mdl", new Vector3(96.20f, 10.81f, -428.38f), new Vector3(0.0000f, -0.0033f, 0.0000f), "Alta Strata: column", new Vector3(1.000f, 0.062f, 1.000f)),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(79.90f, 12.07f, -428.62f), new Vector3(0.0000f, 3.1390f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig14.mdl", new Vector3(63.65f, 10.81f, -428.66f), new Vector3(0.0000f, 3.1390f, 0.0000f), "Alta Strata: column", new Vector3(1.000f, 0.062f, 1.000f)),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(80.18f, 14.56f, -556.33f), new Vector3(0.0000f, -0.0050f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig14.mdl", new Vector3(96.43f, 10.84f, -556.25f), new Vector3(0.0000f, -0.0050f, 0.0000f), "Alta Strata: column", new Vector3(1.000f, 0.183f, 1.000f)),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(80.12f, 14.56f, -556.48f), new Vector3(0.0000f, 3.1382f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig14.mdl", new Vector3(63.87f, 10.84f, -556.53f), new Vector3(0.0000f, 3.1382f, 0.0000f), "Alta Strata: column", new Vector3(1.000f, 0.183f, 1.000f)),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(80.18f, 18.14f, -602.71f), new Vector3(0.0000f, -0.0033f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig14.mdl", new Vector3(96.43f, 10.87f, -602.66f), new Vector3(0.0000f, -0.0033f, 0.0000f), "Alta Strata: column", new Vector3(1.000f, 0.356f, 1.000f)),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(80.13f, 18.14f, -602.90f), new Vector3(0.0000f, 3.1390f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig14.mdl", new Vector3(63.88f, 10.87f, -602.94f), new Vector3(0.0000f, 3.1390f, 0.0000f), "Alta Strata: column", new Vector3(1.000f, 0.356f, 1.000f)),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(80.64f, 22.57f, -664.01f), new Vector3(0.0000f, -0.0059f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig14.mdl", new Vector3(96.89f, 10.91f, -663.92f), new Vector3(0.0000f, -0.0059f, 0.0000f), "Alta Strata: column", new Vector3(1.000f, 0.571f, 1.000f)),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(80.64f, 22.57f, -664.11f), new Vector3(0.0000f, 3.1357f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig14.mdl", new Vector3(64.39f, 10.91f, -664.20f), new Vector3(0.0000f, 3.1357f, 0.0000f), "Alta Strata: column", new Vector3(1.000f, 0.571f, 1.000f)),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(81.12f, 27.25f, -725.26f), new Vector3(0.0000f, -0.0050f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig14.mdl", new Vector3(97.37f, 10.96f, -725.18f), new Vector3(0.0000f, -0.0050f, 0.0000f), "Alta Strata: column", new Vector3(1.000f, 0.799f, 1.000f)),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(81.06f, 27.25f, -725.41f), new Vector3(0.0000f, 3.1382f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig14.mdl", new Vector3(64.81f, 10.96f, -725.46f), new Vector3(0.0000f, 3.1382f, 0.0000f), "Alta Strata: column", new Vector3(1.000f, 0.799f, 1.000f)),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(81.12f, 30.83f, -771.64f), new Vector3(0.0000f, -0.0033f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig14.mdl", new Vector3(97.37f, 10.99f, -771.59f), new Vector3(0.0000f, -0.0033f, 0.0000f), "Alta Strata: column", new Vector3(1.000f, 0.972f, 1.000f)),
                    new AddProp(M5 + "m5f2_q1_hig10.mdl", new Vector3(81.07f, 30.83f, -771.83f), new Vector3(0.0000f, 3.1390f, 0.0000f), "Alta Strata: pylon"),
                    new AddProp(M5 + "m5f2_q1_hig14.mdl", new Vector3(64.82f, 10.99f, -771.87f), new Vector3(0.0000f, 3.1390f, 0.0000f), "Alta Strata: column", new Vector3(1.000f, 0.972f, 1.000f)),
                    // b341/b342 (user: "pop the houses on the top of the platform ... the arrangement is too uniform ... use the regio
                    // arrangements as an example where houses are perpendicular ... feel free to improvise"): the platform floor
                    // (m5f2_u1_tou2, Y 46.2) is laid out in its own materials (lod01 = street, cob = block). Per block: a tower at one or
                    // two corners (now and then the n4e5 domed one); along each long side a mix of terraces (3-5 narrow stc10 side by
                    // side, gable to the street), frontage houses and long stc20 / stc50 blocks, with gaps left as yards; deep blocks get
                    // a house or two square to the end streets; blocks left thin (the curved ones) are infilled square to their nearest
                    // street. Everything 1 m off streets and 1.5 m off other buildings. Seeded, so every build lays out the same.
                    // b343 (user: "there is an entire unpopulated western section"): the floor export widened (tou2 runs X -1062..748);
                    // the western blocks (X -590..-425, back row to Z -990) are laid out the same way; nothing beyond the new walls.
                    new AddProp(M5 + "m5f2_q1_stc20.mdl", new Vector3(398.15f, 46.20f, -872.27f), new Vector3(0f, 0.2988f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(361.30f, 46.20f, -889.88f), new Vector3(0f, 0.2988f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-469.72f, 46.20f, -954.21f), new Vector3(0f, -0.0863f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-444.51f, 46.20f, -976.81f), new Vector3(0f, 3.0553f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc30.mdl", new Vector3(-561.45f, 46.20f, -962.45f), new Vector3(0f, -3.1416f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc20.mdl", new Vector3(-526.47f, 46.20f, -928.15f), new Vector3(0f, 0.0000f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc30.mdl", new Vector3(-561.45f, 46.20f, -923.45f), new Vector3(0f, -3.1416f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-544.18f, 46.20f, -928.44f), new Vector3(0f, -1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-549.06f, 46.20f, -879.56f), new Vector3(0f, 1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-537.68f, 46.20f, -875.82f), new Vector3(0f, 0.0000f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-518.56f, 46.20f, -875.82f), new Vector3(0f, 0.0000f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-570.18f, 46.20f, -896.00f), new Vector3(0f, -1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-507.82f, 46.20f, -912.00f), new Vector3(0f, 1.5708f, 0f), "platform"),
                    new AddProp(N4 + "n4e5_q1_stc04.mdl", new Vector3(-469.59f, 46.20f, -917.35f), new Vector3(0f, -3.1416f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc30.mdl", new Vector3(-324.55f, 46.20f, -884.55f), new Vector3(0f, 0.0000f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-440.44f, 46.20f, -932.18f), new Vector3(0f, -3.1416f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-421.32f, 46.20f, -932.18f), new Vector3(0f, -3.1416f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-405.94f, 46.20f, -928.44f), new Vector3(0f, -1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc20.mdl", new Vector3(-360.18f, 46.20f, -959.85f), new Vector3(0f, -3.1416f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-330.15f, 46.20f, -932.18f), new Vector3(0f, -3.1416f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-463.06f, 46.20f, -879.56f), new Vector3(0f, 1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-434.29f, 46.20f, -879.56f), new Vector3(0f, 1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-422.91f, 46.20f, -875.82f), new Vector3(0f, 0.0000f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-403.79f, 46.20f, -875.82f), new Vector3(0f, 0.0000f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-367.29f, 46.20f, -879.56f), new Vector3(0f, 1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-351.91f, 46.20f, -875.82f), new Vector3(0f, 0.0000f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc30.mdl", new Vector3(-283.45f, 46.20f, -923.45f), new Vector3(0f, -3.1416f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-260.90f, 46.20f, -932.18f), new Vector3(0f, -3.1416f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-245.52f, 46.20f, -928.44f), new Vector3(0f, -1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc50.mdl", new Vector3(-191.02f, 46.20f, -917.06f), new Vector3(0f, -3.1416f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-178.33f, 46.20f, -928.44f), new Vector3(0f, -1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-149.57f, 46.20f, -928.44f), new Vector3(0f, -1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-288.44f, 46.20f, -875.82f), new Vector3(0f, 0.0000f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-251.94f, 46.20f, -879.56f), new Vector3(0f, 1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-240.56f, 46.20f, -875.82f), new Vector3(0f, 0.0000f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc50.mdl", new Vector3(-173.47f, 46.20f, -890.94f), new Vector3(0f, 0.0000f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-132.36f, 46.20f, -875.82f), new Vector3(0f, 0.0000f, 0f), "platform"),
                    new AddProp(N4 + "n4e5_q1_stc04.mdl", new Vector3(-85.59f, 46.20f, -917.35f), new Vector3(0f, -3.1416f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-64.18f, 46.20f, -928.44f), new Vector3(0f, -1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-35.41f, 46.20f, -928.44f), new Vector3(0f, -1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-2.91f, 46.20f, -932.18f), new Vector3(0f, -3.1416f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(16.21f, 46.20f, -932.18f), new Vector3(0f, -3.1416f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(35.33f, 46.20f, -932.18f), new Vector3(0f, -3.1416f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-79.06f, 46.20f, -879.56f), new Vector3(0f, 1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-44.29f, 46.20f, -879.56f), new Vector3(0f, 1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-32.91f, 46.20f, -875.82f), new Vector3(0f, 0.0000f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-13.79f, 46.20f, -875.82f), new Vector3(0f, 0.0000f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(31.94f, 46.20f, -879.56f), new Vector3(0f, 1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(68.06f, 46.20f, -879.56f), new Vector3(0f, 1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(68.18f, 46.20f, -912.00f), new Vector3(0f, 1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(68.18f, 46.20f, -896.00f), new Vector3(0f, 1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc30.mdl", new Vector3(252.49f, 46.20f, -884.03f), new Vector3(0f, -0.0031f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(233.37f, 46.20f, -875.37f), new Vector3(0f, -0.0031f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(208.05f, 46.20f, -879.19f), new Vector3(0f, 1.5677f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(179.29f, 46.20f, -879.27f), new Vector3(0f, 1.5677f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(150.52f, 46.20f, -879.36f), new Vector3(0f, 1.5677f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(116.01f, 46.20f, -875.73f), new Vector3(0f, -0.0031f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(94.89f, 46.20f, -875.80f), new Vector3(0f, -0.0031f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(251.63f, 46.20f, -932.21f), new Vector3(0f, 3.1385f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(232.51f, 46.20f, -932.27f), new Vector3(0f, 3.1385f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(213.39f, 46.20f, -932.33f), new Vector3(0f, 3.1385f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(176.87f, 46.20f, -928.71f), new Vector3(0f, 4.7093f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc20.mdl", new Vector3(150.67f, 46.20f, -960.20f), new Vector3(0f, 3.1385f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(122.22f, 46.20f, -932.61f), new Vector3(0f, 3.1385f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(103.10f, 46.20f, -932.67f), new Vector3(0f, 3.1385f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(433.01f, 46.20f, -838.93f), new Vector3(0f, 0.3071f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(414.78f, 46.20f, -833.15f), new Vector3(0f, 0.3071f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(396.56f, 46.20f, -827.37f), new Vector3(0f, 0.3071f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(374.52f, 46.20f, -820.38f), new Vector3(0f, 0.3071f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(234.39f, 46.20f, -809.42f), new Vector3(0f, 1.5699f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(197.89f, 46.20f, -805.72f), new Vector3(0f, -0.0009f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(160.77f, 46.20f, -805.75f), new Vector3(0f, -0.0009f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(139.65f, 46.20f, -805.77f), new Vector3(0f, -0.0009f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(120.53f, 46.20f, -805.79f), new Vector3(0f, -0.0009f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(179.75f, 46.20f, -849.52f), new Vector3(0f, 4.7115f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc20.mdl", new Vector3(153.48f, 46.20f, -880.96f), new Vector3(0f, 3.1407f, 0f), "platform"),
                    new AddProp(N4 + "n4e5_q1_stc04.mdl", new Vector3(-555.59f, 46.20f, -837.35f), new Vector3(0f, -3.1416f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc30.mdl", new Vector3(-516.55f, 46.20f, -814.55f), new Vector3(0f, 0.0000f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc20.mdl", new Vector3(-549.53f, 46.20f, -778.15f), new Vector3(0f, 0.0000f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-507.82f, 46.20f, -837.00f), new Vector3(0f, 1.5708f, 0f), "platform"),
                    new AddProp(N4 + "n4e5_q1_stc04.mdl", new Vector3(-469.59f, 46.20f, -837.35f), new Vector3(0f, -3.1416f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-446.73f, 46.20f, -848.44f), new Vector3(0f, -1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-414.23f, 46.20f, -852.18f), new Vector3(0f, -3.1416f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-387.08f, 46.20f, -848.44f), new Vector3(0f, -1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-414.18f, 46.20f, -809.56f), new Vector3(0f, 1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-381.42f, 46.20f, -809.56f), new Vector3(0f, 1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc20.mdl", new Vector3(-245.19f, 46.20f, -879.85f), new Vector3(0f, -3.1416f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-215.15f, 46.20f, -852.18f), new Vector3(0f, -3.1416f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc20.mdl", new Vector3(-182.78f, 46.20f, -879.85f), new Vector3(0f, -3.1416f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-271.06f, 46.20f, -809.56f), new Vector3(0f, 1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-259.68f, 46.20f, -805.82f), new Vector3(0f, 0.0000f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-190.40f, 46.20f, -809.56f), new Vector3(0f, 1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-161.64f, 46.20f, -809.56f), new Vector3(0f, 1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc20.mdl", new Vector3(-81.19f, 46.20f, -879.85f), new Vector3(0f, -3.1416f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-51.15f, 46.20f, -852.18f), new Vector3(0f, -3.1416f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-32.03f, 46.20f, -852.18f), new Vector3(0f, -3.1416f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(0.85f, 46.20f, -848.44f), new Vector3(0f, -1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(39.73f, 46.20f, -852.18f), new Vector3(0f, -3.1416f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-72.44f, 46.20f, -805.82f), new Vector3(0f, 0.0000f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-35.94f, 46.20f, -809.56f), new Vector3(0f, 1.5708f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc50.mdl", new Vector3(-614.16f, 46.20f, -801.49f), new Vector3(0f, 3.1416f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-597.50f, 46.20f, -827.06f), new Vector3(0f, 3.1416f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc20.mdl", new Vector3(306.89f, 46.20f, -938.27f), new Vector3(0f, 3.2906f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(395.58f, 46.20f, -935.64f), new Vector3(0f, 1.8728f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(327.12f, 46.20f, -927.54f), new Vector3(0f, -1.3839f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(429.60f, 46.20f, -941.57f), new Vector3(0f, 1.8662f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(310.01f, 46.20f, -885.55f), new Vector3(0f, 1.6702f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(319.10f, 46.20f, -884.68f), new Vector3(0f, -1.3979f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(404.92f, 46.20f, -954.20f), new Vector3(0f, 1.7329f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc20.mdl", new Vector3(434.48f, 46.20f, -906.50f), new Vector3(0f, 3.6357f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(416.58f, 46.20f, -867.64f), new Vector3(0f, 1.8728f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(309.05f, 46.20f, -847.97f), new Vector3(0f, -1.4249f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc20.mdl", new Vector3(354.19f, 46.20f, -892.32f), new Vector3(0f, 3.2811f, 0f), "platform"),
                    new AddProp(M5 + "m5f2_q1_stc10.mdl", new Vector3(-157.94f, 46.20f, -824.50f), new Vector3(0f, 1.5708f, 0f), "platform"),
                },
                // b339 (user: "floating roc assets - you lifted a car too ... pop it back down on the ground"): rubble rocks and cars
                // that rested on the fallen slabs the road rebuild hides: inside a slab's footprint, over 2.5 m above the terrain
                // (958 collision, Terrain groups), and not on a deck (ours or the intact one). Ground heights sampled offline.
                Drops: new[]
                {
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(41.389f, 30.320f, -173.183f), 10.800f),   // 7.2_rock, was 19.5 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(63.510f, 27.145f, -161.749f), 10.800f),   // 7.2_rock, was 16.3 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(55.166f, 28.669f, -163.036f), 10.800f),   // 7.2_rock, was 17.9 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(44.911f, 30.616f, -163.105f), 10.800f),   // 7.2_rock, was 19.8 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(33.171f, 34.274f, -148.879f), 10.800f),   // 7.2_rock, was 23.5 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(26.744f, 35.131f, -152.842f), 10.800f),   // 7.2_rock, was 24.3 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(30.530f, 35.277f, -143.819f), 10.800f),   // 7.2_rock, was 24.5 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(-11.473f, 21.893f, -121.877f), 10.800f),   // 7.2_rock, was 11.1 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-7.010f, 20.352f, -115.121f), 10.800f),   // 7.2_rock, was 9.6 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-6.801f, 16.451f, -105.578f), 10.800f),   // 7.2_rock, was 5.7 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-3.301f, 14.425f, -98.285f), 10.800f),   // 7.2_rock, was 3.6 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-27.396f, 29.928f, -88.857f), 10.500f),   // 7.2_rock, was 19.4 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-19.203f, 32.374f, -75.360f), 10.521f),   // 7.2_rock, was 21.9 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(-52.136f, 19.256f, -59.644f), 10.567f),   // 7.2_rock, was 8.7 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-55.686f, 18.502f, -72.342f), 9.976f),   // 7.2_rock, was 8.5 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-51.784f, 19.220f, -55.889f), 10.714f),   // 7.2_rock, was 8.5 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-104.098f, 22.747f, -70.118f), 9.947f),   // 7.2_rock, was 12.8 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-95.824f, 16.159f, -61.315f), 9.582f),   // 7.2_rock, was 6.6 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-90.487f, 14.285f, -63.155f), 9.811f),   // 7.2_rock, was 4.5 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-303.607f, 34.072f, -13.124f), 10.969f),   // 7.2_rock, was 23.1 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-407.252f, 35.896f, -51.021f), 10.843f),   // 7.2_rock, was 25.1 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(-305.375f, 32.577f, -6.576f), 10.311f),   // 7.2_rock, was 22.3 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-152.662f, 33.284f, -32.699f), 13.485f),   // 7.2_rock, was 19.8 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-169.508f, 34.850f, -34.366f), 12.932f),   // 7.2_rock, was 21.9 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-167.166f, 31.371f, -20.351f), 12.980f),   // 7.2_rock, was 18.4 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(-164.221f, 33.635f, -30.105f), 13.177f),   // 7.2_rock, was 20.5 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(-167.825f, 35.636f, -37.923f), 13.114f),   // 7.2_rock, was 22.5 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(32.994f, 35.490f, -136.734f), 10.800f),   // 7.2_rock, was 24.7 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(39.153f, 34.605f, -133.756f), 10.800f),   // 7.2_rock, was 23.8 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(37.576f, 34.678f, -136.157f), 10.800f),   // 7.2_rock, was 23.9 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(101.540f, 21.960f, -190.231f), 10.800f),   // 7.2_rock, was 11.2 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(103.532f, 16.993f, -180.031f), 10.800f),   // 7.2_rock, was 6.2 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(105.030f, 14.510f, -175.369f), 10.800f),   // 7.2_rock, was 3.7 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(99.409f, 21.441f, -186.948f), 10.800f),   // 7.2_rock, was 10.6 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(137.239f, 16.149f, -210.413f), 10.800f),   // 7.2_rock, was 5.3 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(41.925f, 21.483f, -251.669f), 10.800f),   // 7.2_rock, was 10.7 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(54.414f, 24.971f, -243.073f), 10.800f),   // 7.2_rock, was 14.2 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(64.738f, 21.805f, -275.413f), 10.800f),   // 7.2_rock, was 11.0 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(42.961f, 18.159f, -274.545f), 10.800f),   // 7.2_rock, was 7.4 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(50.774f, 19.674f, -273.377f), 10.800f),   // 7.2_rock, was 8.9 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(58.214f, 23.712f, -295.134f), 10.800f),   // 7.2_rock, was 12.9 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(44.305f, 21.324f, -302.018f), 10.800f),   // 7.2_rock, was 10.5 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(42.794f, 20.543f, -293.519f), 10.800f),   // 7.2_rock, was 9.7 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(52.071f, 22.658f, -298.175f), 10.800f),   // 7.2_rock, was 11.9 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(67.228f, 25.492f, -294.628f), 10.800f),   // 7.2_rock, was 14.7 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(46.531f, 23.921f, -339.566f), 11.128f),   // 7.2_rock, was 12.8 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(50.516f, 24.879f, -342.729f), 11.128f),   // 7.2_rock, was 13.8 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(40.525f, 22.477f, -335.829f), 11.207f),   // 7.2_rock, was 11.3 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(60.054f, 26.580f, -339.470f), 10.800f),   // 7.2_rock, was 15.8 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(50.832f, 15.802f, -394.981f), 11.041f),   // 7.2_rock, was 4.8 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(50.358f, 15.802f, -400.242f), 11.041f),   // 7.2_rock, was 4.8 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(73.581f, 20.449f, -595.242f), 10.500f),   // 7.2_rock, was 9.9 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(87.663f, 17.731f, -594.650f), 10.500f),   // 7.2_rock, was 7.2 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(69.009f, 29.186f, -565.945f), 10.800f),   // 7.2_rock, was 18.4 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(81.805f, 28.589f, -558.289f), 10.500f),   // 7.2_rock, was 18.1 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(89.227f, 27.700f, -555.950f), 10.800f),   // 7.2_rock, was 16.9 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(95.603f, 15.938f, -595.155f), 10.500f),   // 7.2_rock, was 5.4 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(119.462f, 18.115f, -612.688f), 10.800f),   // 7.2_rock, was 7.3 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(111.821f, 24.174f, -657.625f), 10.800f),   // 7.2_rock, was 13.4 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(120.061f, 14.043f, -674.544f), 10.500f),   // 7.2_rock, was 3.5 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(70.278f, 33.359f, -729.996f), 13.267f),   // 7.2_rock, was 20.1 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(91.216f, 20.435f, -693.092f), 10.850f),   // 7.2_rock, was 9.6 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(70.822f, 20.006f, -692.030f), 10.800f),   // 7.2_rock, was 9.2 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(91.536f, 31.657f, -725.061f), 10.800f),   // 7.2_rock, was 20.9 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(92.923f, 34.406f, -732.881f), 11.803f),   // 7.2_rock, was 22.6 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(83.325f, 32.935f, -728.766f), 12.665f),   // 7.2_rock, was 20.3 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(78.610f, 34.627f, -733.622f), 13.848f),   // 7.2_rock, was 20.8 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(75.130f, 25.481f, -397.813f), 10.500f),   // 7.2_rock, was 15.0 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(84.308f, 23.700f, -391.833f), 10.500f),   // 7.2_rock, was 13.2 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(90.595f, 20.376f, -380.767f), 10.800f),   // 7.2_rock, was 9.6 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(74.504f, 21.064f, -383.503f), 10.500f),   // 7.2_rock, was 10.6 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(68.408f, 21.460f, -384.534f), 10.800f),   // 7.2_rock, was 10.7 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(68.430f, 23.954f, -392.740f), 10.800f),   // 7.2_rock, was 13.2 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(84.334f, 15.204f, -351.437f), 10.500f),   // 7.2_rock, was 4.7 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(71.719f, 13.914f, -345.878f), 10.800f),   // 7.2_rock, was 3.1 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(75.791f, 15.587f, -354.490f), 10.500f),   // 7.2_rock, was 5.1 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(45.822f, 32.424f, -142.753f), 10.800f),   // 7.2_rock, was 21.6 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(49.615f, 31.261f, -147.175f), 10.800f),   // 7.2_rock, was 20.5 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(50.242f, 84.632f, -449.045f), 11.041f),   // 7.2_rock, was 73.6 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(48.702f, 84.632f, -441.294f), 11.041f),   // 7.2_rock, was 73.6 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(47.498f, 84.632f, -450.319f), 23.058f),   // 7.2_rock, was 61.6 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(55.106f, 84.632f, -450.963f), 11.041f),   // 7.2_rock, was 73.6 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(73.908f, 84.632f, -451.348f), 10.554f),   // 7.2_rock, was 74.1 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(70.045f, 84.632f, -437.047f), 10.800f),   // 7.2_rock, was 73.8 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(48.362f, 84.632f, -445.283f), 11.041f),   // 7.2_rock, was 73.6 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(153.548f, 46.469f, -431.982f), 23.165f),   // 7.2_rock, was 23.3 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(141.375f, 46.469f, -444.851f), 23.165f),   // 7.2_rock, was 23.3 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(81.819f, 18.817f, -688.431f), 10.500f),   // 7.2_rock, was 8.3 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(84.784f, 31.208f, -723.833f), 11.457f),   // 7.2_rock, was 19.8 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(87.679f, 33.168f, -729.688f), 13.192f),   // 7.2_rock, was 20.0 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(71.028f, 30.216f, -560.131f), 10.800f),   // 7.2_rock, was 19.4 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(79.999f, 27.622f, -563.322f), 10.500f),   // 7.2_rock, was 17.1 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(79.269f, 18.182f, -599.432f), 10.500f),   // 7.2_rock, was 7.7 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(86.157f, 21.021f, -383.353f), 10.593f),   // 7.2_rock, was 10.4 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(78.822f, 20.274f, -380.399f), 10.500f),   // 7.2_rock, was 9.8 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(83.574f, 14.944f, -347.957f), 10.500f),   // 7.2_rock, was 4.4 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(92.342f, 14.816f, -345.737f), 10.800f),   // 7.2_rock, was 4.0 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(88.674f, 15.631f, -355.682f), 10.800f),   // 7.2_rock, was 4.8 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(68.987f, 15.594f, -355.557f), 10.806f),   // 7.2_rock, was 4.8 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(42.592f, 22.561f, -330.011f), 10.800f),   // 7.2_rock, was 11.8 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(46.954f, 21.417f, -296.035f), 10.800f),   // 7.2_rock, was 10.6 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(54.860f, 23.503f, -303.297f), 10.800f),   // 7.2_rock, was 12.7 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(51.465f, 24.348f, -329.986f), 10.800f),   // 7.2_rock, was 13.5 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(46.425f, 23.711f, -336.193f), 11.257f),   // 7.2_rock, was 12.5 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(62.397f, 24.679f, -297.237f), 10.800f),   // 7.2_rock, was 13.9 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(57.355f, 19.974f, -279.337f), 10.800f),   // 7.2_rock, was 9.2 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(55.754f, 21.091f, -269.897f), 10.800f),   // 7.2_rock, was 10.3 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(55.281f, 24.194f, -249.098f), 10.800f),   // 7.2_rock, was 13.4 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(58.552f, 26.689f, -236.594f), 10.800f),   // 7.2_rock, was 15.9 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(26.320f, 35.643f, -147.570f), 10.800f),   // 7.2_rock, was 24.8 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(39.655f, 31.367f, -165.867f), 10.800f),   // 7.2_rock, was 20.6 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(35.023f, 34.505f, -142.825f), 10.800f),   // 7.2_rock, was 23.7 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(19.006f, 34.494f, -131.399f), 10.800f),   // 7.2_rock, was 23.7 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-8.031f, 22.262f, -120.421f), 10.800f),   // 7.2_rock, was 11.5 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-5.025f, 18.706f, -109.803f), 10.800f),   // 7.2_rock, was 7.9 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-19.316f, 14.606f, -104.982f), 10.800f),   // 7.2_rock, was 3.8 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-31.479f, 28.580f, -93.379f), 10.500f),   // 7.2_rock, was 18.1 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-54.166f, 18.637f, -62.818f), 10.169f),   // 7.2_rock, was 8.5 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-55.624f, 17.691f, -54.103f), 10.483f),   // 7.2_rock, was 7.2 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-31.984f, 27.990f, -84.574f), 10.823f),   // 7.2_rock, was 17.2 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-109.896f, 26.428f, -73.329f), 10.595f),   // 7.2_rock, was 15.8 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-104.327f, 21.119f, -64.636f), 10.083f),   // 7.2_rock, was 11.0 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-100.064f, 20.781f, -69.620f), 9.323f),   // 7.2_rock, was 11.5 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-156.078f, 32.265f, -24.465f), 13.160f),   // 7.2_rock, was 19.1 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-165.418f, 31.894f, -22.754f), 13.062f),   // 7.2_rock, was 18.8 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-298.163f, 32.294f, -6.489f), 11.089f),   // 7.2_rock, was 21.2 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-322.983f, 15.482f, -19.471f), 10.125f),   // 7.2_rock, was 5.4 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-364.155f, 14.932f, -24.962f), 9.633f),   // 7.2_rock, was 5.3 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-411.784f, 35.896f, -45.120f), 9.935f),   // 7.2_rock, was 26.0 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(-414.661f, 35.896f, -38.380f), 9.684f),   // 7.2_rock, was 26.2 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(16.649f, 39.573f, -302.608f), 10.800f),   // 7.2_rock, was 28.8 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(7.975f, 39.192f, -303.969f), 10.800f),   // 7.2_rock, was 28.4 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(10.910f, 47.721f, -547.009f), 10.800f),   // 7.2_rock, was 36.9 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(8.889f, 47.093f, -556.723f), 10.800f),   // 7.2_rock, was 36.3 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(166.074f, 47.702f, -638.356f), 10.800f),   // 7.2_rock, was 36.9 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(158.985f, 47.412f, -629.859f), 10.800f),   // 7.2_rock, was 36.6 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(166.156f, 47.873f, -631.627f), 10.800f),   // 7.2_rock, was 37.1 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(163.951f, 46.432f, -641.627f), 10.800f),   // 7.2_rock, was 35.6 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(160.189f, 47.351f, -635.263f), 10.800f),   // 7.2_rock, was 36.6 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(154.550f, 25.536f, -636.987f), 10.800f),   // 7.2_rock, was 14.7 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(125.328f, 23.874f, -116.477f), 10.800f),   // 7.2_rock, was 13.1 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(108.418f, 23.874f, -115.820f), 10.800f),   // 7.2_rock, was 13.1 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(106.035f, 23.874f, -109.973f), 10.800f),   // 7.2_rock, was 13.1 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(108.613f, 23.874f, -110.394f), 10.800f),   // 7.2_rock, was 13.1 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(28.970f, 31.827f, -189.142f), 10.800f),   // 7.2_rock, was 21.0 m up
                    new Drop("m5f2_t0_roc03.mdl", new Vector3(149.641f, 46.469f, -438.448f), 23.165f),   // 7.2_rock, was 23.3 m up
                    new Drop("m5f2_t0_roc03.mdl", new Vector3(140.357f, 46.469f, -429.829f), 23.165f),   // 7.2_rock, was 23.3 m up
                    new Drop("m5f2_t0_roc01.mdl", new Vector3(168.278f, 46.538f, -433.545f), 23.165f),   // 7.2_rock, was 23.4 m up
                    new Drop("m5f2_t0_roc03.mdl", new Vector3(167.603f, 46.530f, -435.360f), 23.165f),   // 7.2_rock, was 23.4 m up
                    new Drop("m5f2_t0_roc02.mdl", new Vector3(135.286f, 46.521f, -450.111f), 23.165f),   // 7.2_rock, was 23.4 m up
                    new Drop("m5f2_t0_roc03.mdl", new Vector3(135.759f, 46.539f, -448.692f), 23.165f),   // 7.2_rock, was 23.4 m up
                    new Drop("m5f2_q1_car00.mdl", new Vector3(118.312f, 13.970f, -183.477f), 10.800f),   // m5f2_car, was 3.2 m up
                    new Drop("m5f2_q1_car00.mdl", new Vector3(47.368f, 31.875f, -144.858f), 10.800f),   // m5f2_car, was 21.1 m up
                },
                // b339 (user: "shove those two towers somewhere sensible since they are in the way"): every rebuilt building whose
                // footprint crosses the road band (deck half width 16.2, pylons reach 20.2, + 1.5 m) and stands taller than the deck's
                // underside is pushed straight away from the road until clear; ones needing over 30 m are cleared instead.
                // b341 (user: "street spill you can see from map textures - see lighter road vs darker build sites"): the town floor's own
                // materials give the plan (terrain plates: lod01 = street, cob = block; the platform's u1_tou2 likewise). Every rebuilt /
                // swapped building that spills onto a street, crowds a neighbour or stands in the road's way is turned square to its
                // nearest street (the two street-aligned headings closest to how it stood) and moved the shortest distance that keeps it
                // inside its own block, 1 m off every street and 1.5 m off every other building; largest first. Platform ones are set
                // on the platform floor (Y 46.2). Where a block has no room (2 cases) the building is cleared. Untouched originals stay.
                // b342 (user: "trying to cross the map range gets you bumped into the hexagonal shimmering wall - we need to find a way to
                // push the map border"): the shimmer wall is the zone's end-of-world boundary, CollisionBox instances (LGB type 57) on
                // layer BG_EndOfWorld_01. The north box (X -882..332 at Z -781) and the four short pieces along the east bend sit on the
                // canal's edge, in front of the platform, plus the inner east diagonal cuts across its curved blocks: those six are hidden.
                // The outer east diagonal (9032489) stays. New plain box walls: the old line kept west of the platform, one down the
                // platform's west end, one behind its last street (Z -968) meeting the outer diagonal.
                HideIds: new uint[] { 8546853, 8546855, 8546856, 9014470, 9037380, 8546857 },
                // b342 (user: "The elevation of the platform over the canal is exactly 46.168. This is should be collision mesh Y of the
                // walkable surface"): the tou2 floor is a backdrop part (layer m5f2_enkei) with no collision. Its street + block cells
                // (1 m raster, down to Z -962, in front of the backdrop buildings) are covered by 4 m cells merged into rectangles:
                // thin boxes with their tops at 46.168.
                // b343: the floor and walls reach the western section (back row to Z -990, a step at X -425); and (user: "for the
                // promenade parapet, its buckles and the pillars we should have block colliders too") the canal wall's parapet runs
                // (q0_stc02/03), buttresses (q0_stc01) and spires (q0_stc04/05) along the platform are boxed from their model bounds.
                Boxes: new[]
                {
                    new BoxProp(new Vector3(-450.00f, 45.668f, -878.00f), new Vector3(26.25f, 0.50f, 102.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(-534.00f, 45.668f, -876.00f), new Vector3(58.25f, 0.50f, 100.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(-404.00f, 45.668f, -870.00f), new Vector3(20.25f, 0.50f, 94.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(480.00f, 45.668f, -962.00f), new Vector3(144.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(-380.00f, 45.668f, -868.00f), new Vector3(4.25f, 0.50f, 92.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(470.00f, 45.668f, -956.00f), new Vector3(150.25f, 0.50f, 4.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(-346.00f, 45.668f, -866.00f), new Vector3(30.25f, 0.50f, 90.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(304.00f, 45.668f, -868.00f), new Vector3(16.25f, 0.50f, 88.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(-14.00f, 45.668f, -864.00f), new Vector3(302.25f, 0.50f, 88.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(468.00f, 45.668f, -950.00f), new Vector3(148.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(466.00f, 45.668f, -946.00f), new Vector3(146.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(464.00f, 45.668f, -942.00f), new Vector3(144.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(462.00f, 45.668f, -938.00f), new Vector3(142.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(460.00f, 45.668f, -934.00f), new Vector3(140.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(458.00f, 45.668f, -930.00f), new Vector3(138.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(456.00f, 45.668f, -926.00f), new Vector3(136.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(454.00f, 45.668f, -922.00f), new Vector3(134.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(452.00f, 45.668f, -918.00f), new Vector3(132.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(450.00f, 45.668f, -914.00f), new Vector3(130.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(448.00f, 45.668f, -910.00f), new Vector3(128.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(446.00f, 45.668f, -906.00f), new Vector3(126.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(444.00f, 45.668f, -902.00f), new Vector3(124.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(442.00f, 45.668f, -898.00f), new Vector3(122.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(440.00f, 45.668f, -894.00f), new Vector3(120.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(438.00f, 45.668f, -890.00f), new Vector3(118.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(436.00f, 45.668f, -886.00f), new Vector3(116.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(434.00f, 45.668f, -882.00f), new Vector3(114.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(432.00f, 45.668f, -878.00f), new Vector3(112.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(430.00f, 45.668f, -874.00f), new Vector3(110.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(428.00f, 45.668f, -870.00f), new Vector3(108.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(426.00f, 45.668f, -866.00f), new Vector3(106.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(422.00f, 45.668f, -862.00f), new Vector3(102.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(420.00f, 45.668f, -858.00f), new Vector3(100.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(418.00f, 45.668f, -854.00f), new Vector3(98.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(416.00f, 45.668f, -850.00f), new Vector3(96.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(412.00f, 45.668f, -846.00f), new Vector3(92.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(410.00f, 45.668f, -842.00f), new Vector3(90.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(408.00f, 45.668f, -838.00f), new Vector3(88.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(404.00f, 45.668f, -834.00f), new Vector3(84.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(402.00f, 45.668f, -830.00f), new Vector3(82.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(-620.00f, 45.668f, -802.00f), new Vector3(28.25f, 0.50f, 26.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(398.00f, 45.668f, -826.00f), new Vector3(78.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(-652.00f, 45.668f, -800.00f), new Vector3(4.25f, 0.50f, 24.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(394.00f, 45.668f, -822.00f), new Vector3(74.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(-662.00f, 45.668f, -798.00f), new Vector3(6.25f, 0.50f, 22.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(390.00f, 45.668f, -818.00f), new Vector3(70.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(-672.00f, 45.668f, -796.00f), new Vector3(4.25f, 0.50f, 20.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(386.00f, 45.668f, -814.00f), new Vector3(66.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(-682.00f, 45.668f, -794.00f), new Vector3(6.25f, 0.50f, 18.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(382.00f, 45.668f, -810.00f), new Vector3(62.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(-694.00f, 45.668f, -792.00f), new Vector3(6.25f, 0.50f, 16.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(378.00f, 45.668f, -806.00f), new Vector3(58.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(-704.00f, 45.668f, -790.00f), new Vector3(4.25f, 0.50f, 14.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(374.00f, 45.668f, -802.00f), new Vector3(54.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(-736.00f, 45.668f, -788.00f), new Vector3(28.25f, 0.50f, 12.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(370.00f, 45.668f, -798.00f), new Vector3(50.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(366.00f, 45.668f, -794.00f), new Vector3(46.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(360.00f, 45.668f, -790.00f), new Vector3(40.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(350.00f, 45.668f, -786.00f), new Vector3(30.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(-766.00f, 45.668f, -780.00f), new Vector3(2.25f, 0.50f, 4.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(336.00f, 45.668f, -782.00f), new Vector3(16.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(292.00f, 45.668f, -778.00f), new Vector3(4.25f, 0.50f, 2.25f), 0.0000f, "platform floor"),
                    new BoxProp(new Vector3(-826.20f, 154.000f, -781.00f), new Vector3(56.20f, 180.00f, 5.00f), 0.0000f, "old north boundary, west of the platform"),
                    new BoxProp(new Vector3(-770.00f, 154.000f, -887.50f), new Vector3(5.00f, 180.00f, 106.50f), 0.0000f, "new boundary: platform west end"),
                    new BoxProp(new Vector3(-597.50f, 154.000f, -994.00f), new Vector3(177.50f, 180.00f, 5.00f), 0.0000f, "new boundary: behind the western blocks"),
                    new BoxProp(new Vector3(-425.00f, 154.000f, -981.00f), new Vector3(5.00f, 180.00f, 18.00f), 0.0000f, "new boundary: step"),
                    new BoxProp(new Vector3(182.50f, 154.000f, -968.00f), new Vector3(607.50f, 180.00f, 5.00f), 0.0000f, "new boundary: behind the platform"),
                    new BoxProp(new Vector3(16.00f, 29.443f, -775.95f), new Vector3(32.00f, 18.66f, 5.50f), 0.0000f, "q0_stc02 (parapet line)"),
                    new BoxProp(new Vector3(-48.00f, 29.443f, -775.95f), new Vector3(32.00f, 18.66f, 5.50f), 0.0000f, "q0_stc02 (parapet line)"),
                    new BoxProp(new Vector3(144.00f, 29.443f, -775.95f), new Vector3(32.00f, 18.66f, 5.50f), 0.0000f, "q0_stc02 (parapet line)"),
                    new BoxProp(new Vector3(-176.00f, 29.443f, -775.95f), new Vector3(32.00f, 18.66f, 5.50f), 0.0000f, "q0_stc02 (parapet line)"),
                    new BoxProp(new Vector3(-240.00f, 29.443f, -775.95f), new Vector3(32.00f, 18.66f, 5.50f), 0.0000f, "q0_stc02 (parapet line)"),
                    new BoxProp(new Vector3(-304.00f, 29.443f, -775.95f), new Vector3(32.00f, 18.66f, 5.50f), 0.0000f, "q0_stc02 (parapet line)"),
                    new BoxProp(new Vector3(-368.00f, 29.443f, -775.95f), new Vector3(32.00f, 18.66f, 5.50f), 0.0000f, "q0_stc02 (parapet line)"),
                    new BoxProp(new Vector3(-432.00f, 29.443f, -775.95f), new Vector3(32.00f, 18.66f, 5.50f), 0.0000f, "q0_stc02 (parapet line)"),
                    new BoxProp(new Vector3(-496.00f, 29.443f, -775.95f), new Vector3(32.00f, 18.66f, 5.50f), 0.0000f, "q0_stc02 (parapet line)"),
                    new BoxProp(new Vector3(-560.00f, 29.443f, -775.95f), new Vector3(32.00f, 18.66f, 5.50f), 0.0000f, "q0_stc02 (parapet line)"),
                    new BoxProp(new Vector3(-624.00f, 29.443f, -775.95f), new Vector3(32.00f, 18.66f, 5.50f), 0.0000f, "q0_stc02 (parapet line)"),
                    new BoxProp(new Vector3(-688.00f, 29.443f, -775.95f), new Vector3(32.00f, 18.66f, 5.50f), 0.0000f, "q0_stc02 (parapet line)"),
                    new BoxProp(new Vector3(-752.00f, 29.443f, -775.95f), new Vector3(32.00f, 18.66f, 5.50f), 0.0000f, "q0_stc02 (parapet line)"),
                    new BoxProp(new Vector3(-816.00f, 29.443f, -775.95f), new Vector3(32.00f, 18.66f, 5.50f), 0.0000f, "q0_stc02 (parapet line)"),
                    new BoxProp(new Vector3(-112.00f, 29.443f, -775.95f), new Vector3(32.00f, 18.66f, 5.50f), 0.0000f, "q0_stc03 (parapet line)"),
                    new BoxProp(new Vector3(80.00f, 29.443f, -775.95f), new Vector3(32.00f, 18.66f, 5.50f), 0.0000f, "q0_stc03 (parapet line)"),
                    new BoxProp(new Vector3(272.00f, 29.443f, -775.95f), new Vector3(32.00f, 18.66f, 5.50f), 0.0000f, "q0_stc03 (parapet line)"),
                    new BoxProp(new Vector3(-80.00f, 19.163f, -770.78f), new Vector3(2.99f, 32.67f, 11.53f), 0.0000f, "q0_stc01 (parapet line)"),
                    new BoxProp(new Vector3(-16.00f, 19.163f, -770.78f), new Vector3(2.99f, 32.67f, 11.53f), 0.0000f, "q0_stc01 (parapet line)"),
                    new BoxProp(new Vector3(48.00f, 19.163f, -770.78f), new Vector3(2.99f, 32.67f, 11.53f), 0.0000f, "q0_stc01 (parapet line)"),
                    new BoxProp(new Vector3(112.00f, 19.163f, -770.78f), new Vector3(2.99f, 32.67f, 11.53f), 0.0000f, "q0_stc01 (parapet line)"),
                    new BoxProp(new Vector3(176.00f, 19.163f, -770.78f), new Vector3(2.99f, 32.67f, 11.53f), 0.0000f, "q0_stc01 (parapet line)"),
                    new BoxProp(new Vector3(240.00f, 19.163f, -770.78f), new Vector3(2.99f, 32.67f, 11.53f), 0.0000f, "q0_stc01 (parapet line)"),
                    new BoxProp(new Vector3(304.00f, 19.163f, -770.78f), new Vector3(2.99f, 32.67f, 11.53f), 0.0000f, "q0_stc01 (parapet line)"),
                    new BoxProp(new Vector3(-144.00f, 19.163f, -770.78f), new Vector3(2.99f, 32.67f, 11.53f), 0.0000f, "q0_stc01 (parapet line)"),
                    new BoxProp(new Vector3(-208.00f, 19.163f, -770.78f), new Vector3(2.99f, 32.67f, 11.53f), 0.0000f, "q0_stc01 (parapet line)"),
                    new BoxProp(new Vector3(-272.00f, 19.163f, -770.78f), new Vector3(2.99f, 32.67f, 11.53f), 0.0000f, "q0_stc01 (parapet line)"),
                    new BoxProp(new Vector3(-336.00f, 19.163f, -770.78f), new Vector3(2.99f, 32.67f, 11.53f), 0.0000f, "q0_stc01 (parapet line)"),
                    new BoxProp(new Vector3(-400.00f, 19.163f, -770.78f), new Vector3(2.99f, 32.67f, 11.53f), 0.0000f, "q0_stc01 (parapet line)"),
                    new BoxProp(new Vector3(-464.00f, 19.163f, -770.78f), new Vector3(2.99f, 32.67f, 11.53f), 0.0000f, "q0_stc01 (parapet line)"),
                    new BoxProp(new Vector3(-592.00f, 19.163f, -770.78f), new Vector3(2.99f, 32.67f, 11.53f), 0.0000f, "q0_stc01 (parapet line)"),
                    new BoxProp(new Vector3(-720.00f, 19.163f, -770.78f), new Vector3(2.99f, 32.67f, 11.53f), 0.0000f, "q0_stc01 (parapet line)"),
                    new BoxProp(new Vector3(-784.00f, 19.163f, -770.78f), new Vector3(2.99f, 32.67f, 11.53f), 0.0000f, "q0_stc01 (parapet line)"),
                    new BoxProp(new Vector3(208.00f, 29.443f, -775.95f), new Vector3(32.00f, 18.66f, 5.50f), 0.0000f, "q0_stc02 (parapet line)"),
                    new BoxProp(new Vector3(322.87f, 19.163f, -772.02f), new Vector3(2.99f, 32.67f, 11.53f), 0.0430f, "q0_stc01 (parapet line)"),
                    new BoxProp(new Vector3(443.62f, 19.163f, -798.82f), new Vector3(2.99f, 32.67f, 11.53f), 0.4266f, "q0_stc01 (parapet line)"),
                    new BoxProp(new Vector3(497.85f, 19.163f, -829.98f), new Vector3(2.99f, 32.67f, 11.53f), 0.6332f, "q0_stc01 (parapet line)"),
                    new BoxProp(new Vector3(520.91f, 19.163f, -848.41f), new Vector3(2.99f, 32.67f, 11.53f), 0.7360f, "q0_stc01 (parapet line)"),
                    new BoxProp(new Vector3(385.18f, 19.163f, -779.56f), new Vector3(2.99f, 32.67f, 11.53f), 0.2108f, "q0_stc01 (parapet line)"),
                    new BoxProp(new Vector3(-144.00f, 69.941f, -783.23f), new Vector3(5.36f, 26.77f, 5.00f), 0.0000f, "q0_stc04 (parapet line)"),
                    new BoxProp(new Vector3(112.00f, 69.941f, -783.23f), new Vector3(5.36f, 26.77f, 5.00f), 0.0000f, "q0_stc04 (parapet line)"),
                    new BoxProp(new Vector3(240.00f, 69.941f, -783.23f), new Vector3(5.36f, 26.77f, 5.00f), 0.0000f, "q0_stc04 (parapet line)"),
                    new BoxProp(new Vector3(303.64f, 58.677f, -783.23f), new Vector3(5.00f, 15.50f, 5.00f), 0.0000f, "q0_stc05 (parapet line)"),
                    new BoxProp(new Vector3(490.48f, 69.941f, -840.02f), new Vector3(5.36f, 26.77f, 5.00f), 0.6332f, "q0_stc04 (parapet line)"),
                    new BoxProp(new Vector3(438.14f, 58.677f, -810.00f), new Vector3(5.00f, 15.50f, 5.00f), 0.4266f, "q0_stc05 (parapet line)"),
                    new BoxProp(new Vector3(-400.00f, 69.941f, -783.23f), new Vector3(5.36f, 26.77f, 5.00f), 0.0000f, "q0_stc04 (parapet line)"),
                    new BoxProp(new Vector3(-272.00f, 69.941f, -783.23f), new Vector3(5.36f, 26.77f, 5.00f), 0.0000f, "q0_stc04 (parapet line)"),
                    new BoxProp(new Vector3(-656.00f, 19.163f, -770.78f), new Vector3(2.99f, 32.67f, 11.53f), 0.0000f, "q0_stc01 (parapet line)"),
                    new BoxProp(new Vector3(-528.00f, 19.163f, -770.78f), new Vector3(2.99f, 32.67f, 11.53f), 0.0000f, "q0_stc01 (parapet line)"),
                    new BoxProp(new Vector3(-528.00f, 69.941f, -783.23f), new Vector3(5.36f, 26.77f, 5.00f), 0.0000f, "q0_stc04 (parapet line)"),
                    new BoxProp(new Vector3(-656.00f, 69.941f, -783.23f), new Vector3(5.36f, 26.77f, 5.00f), 0.0000f, "q0_stc04 (parapet line)"),
                    new BoxProp(new Vector3(-80.36f, 58.677f, -783.23f), new Vector3(5.00f, 15.50f, 5.00f), 0.0000f, "q0_stc05 (parapet line)"),
                    new BoxProp(new Vector3(47.64f, 58.677f, -783.23f), new Vector3(5.00f, 15.50f, 5.00f), 0.0000f, "q0_stc05 (parapet line)"),
                },
                Nudges: new[]
                {
                    new Nudge("m5f2_q1_stc51.mdl", new Vector3(-145.14f, 10.68f, -250.29f), new Vector3(0.00f, 0.00f, 0.00f), false, 0.8477f),   // -> m5f2_q1_stc50, set square to its street
                    new Nudge("m5f2_q1_stc51.mdl", new Vector3(330.42f, 10.68f, -217.62f), new Vector3(0.00f, 0.00f, 0.00f), false, 5.4978f),   // -> m5f2_q1_stc50, set square to its street
                    new Nudge("m5f2_q1_stc51.mdl", new Vector3(433.36f, 10.72f, -396.96f), new Vector3(0.00f, 0.00f, 0.00f), false, 0.0000f),   // -> m5f2_q1_stc50, set square to its street
                    new Nudge("m5f2_q1_stc51.mdl", new Vector3(304.43f, 10.66f, -692.13f), new Vector3(0.00f, 0.00f, 0.00f), false, 1.5708f),   // -> m5f2_q1_stc50, set square to its street
                    new Nudge("m5f2_q1_stc51.mdl", new Vector3(0.75f, 10.72f, -643.57f), new Vector3(0.00f, 0.00f, 0.00f), false, 0.0000f),   // -> m5f2_q1_stc50, set square to its street
                    new Nudge("m5f2_q1_stc51.mdl", new Vector3(-93.64f, 10.70f, -643.67f), new Vector3(0.00f, 0.00f, 0.00f), false, 0.0000f),   // -> m5f2_q1_stc50, set square to its street
                    new Nudge("m5f2_q1_stc51.mdl", new Vector3(-181.62f, 10.80f, -695.05f), new Vector3(0.00f, 0.00f, 0.00f), false, 1.5708f),   // -> m5f2_q1_stc50, set square to its street
                    new Nudge("m5f2_q1_stc51.mdl", new Vector3(-246.96f, 10.81f, -529.49f), new Vector3(0.00f, 0.00f, 0.00f), false, -0.2038f),   // -> m5f2_q1_stc50, set square to its street
                    new Nudge("m5f2_q1_stc41.mdl", new Vector3(-46.32f, 10.93f, -222.40f), new Vector3(2.00f, 0.00f, 1.00f), false, -0.2891f),   // -> n4e5_q1_stc04, set square to its street
                    new Nudge("m5f2_q1_stc41.mdl", new Vector3(11.87f, 10.70f, -297.13f), new Vector3(0.00f, 0.00f, 0.00f), false, -1.7019f),   // -> n4e5_q1_stc04, set square to its street
                    new Nudge("m5f2_q1_stc32.mdl", new Vector3(-105.28f, 12.38f, -384.34f), new Vector3(0.00f, 0.00f, 11.00f), false, 3.7754f),   // -> n4e5_q1_stc04, set square to its street
                    new Nudge("m5f2_q1_stc41.mdl", new Vector3(294.49f, 10.80f, -275.32f), new Vector3(0.00f, 0.00f, 0.00f), false, -0.7854f),   // -> n4e5_q1_stc04, set square to its street
                    new Nudge("m5f2_q1_stc32.mdl", new Vector3(169.06f, 17.08f, -199.81f), new Vector3(0.00f, 0.00f, 0.00f), false, -0.0647f),   // -> n4e5_q1_stc04, set square to its street
                    new Nudge("m5f2_q1_stc32.mdl", new Vector3(225.87f, 21.33f, -298.93f), new Vector3(0.00f, 0.00f, 0.00f), false, 0.5003f),   // -> n4e5_q1_stc04, set square to its street
                    new Nudge("m5f2_q1_stc41.mdl", new Vector3(443.34f, 10.80f, -431.50f), new Vector3(0.00f, 0.00f, -2.00f), false, 0.0000f),   // -> n4e5_q1_stc04, set square to its street
                    new Nudge("m5f2_q1_stc32.mdl", new Vector3(-206.77f, 10.80f, -485.74f), new Vector3(-10.00f, 0.00f, 18.00f), false, 0.0000f),   // -> n4e5_q1_stc04, set square to its street
                    new Nudge("m5f2_q1_stc81.mdl", new Vector3(-169.15f, 10.44f, -323.55f), new Vector3(0.00f, 0.00f, 0.00f), false, 0.4308f),   // -> n4e5_q1_stc08, set square to its street
                    new Nudge("m5f2_q1_stc81.mdl", new Vector3(232.90f, 7.49f, -336.06f), new Vector3(0.00f, 0.00f, -2.00f), false, 0.4049f),   // -> n4e5_q1_stc08, set square to its street
                    new Nudge("m5f2_q1_stc81.mdl", new Vector3(164.03f, 10.47f, -633.64f), new Vector3(0.00f, 0.00f, 0.00f), false, 1.5708f),   // -> n4e5_q1_stc08, set square to its street
                    new Nudge("m5f2_q1_stc81.mdl", new Vector3(9.18f, 10.26f, -550.87f), new Vector3(0.00f, 0.00f, 0.00f), false, 6.2832f),   // -> n4e5_q1_stc08, set square to its street
                    new Nudge("m5f2_q1_stc21.mdl", new Vector3(-144.47f, 10.65f, -160.58f), new Vector3(7.00f, 0.00f, 3.00f), false, -0.3109f),   // -> m5f2_q1_stc20, set square to its street
                    new Nudge("m5f2_q1_stc21.mdl", new Vector3(-67.43f, 10.78f, -161.89f), new Vector3(5.00f, 0.00f, -29.00f), false, 2.7805f),   // -> m5f2_q1_stc20, set square to its street
                    new Nudge("m5f2_q1_stc21.mdl", new Vector3(-157.43f, 10.49f, -172.96f), new Vector3(-3.00f, 0.00f, 5.00f), false, -1.8926f),   // -> m5f2_q1_stc20, set square to its street
                    new Nudge("m5f2_q1_stc21.mdl", new Vector3(39.68f, 10.72f, -241.42f), new Vector3(-26.00f, 0.00f, -26.00f), false, 1.4358f),   // -> m5f2_q1_stc20, set square to its street
                    new Nudge("m5f2_q1_stc22.mdl", new Vector3(44.64f, 10.67f, -209.44f), new Vector3(-15.00f, 0.00f, 12.00f), false, -1.6849f),   // -> m5f2_q1_stc20, set square to its street
                    new Nudge("m5f2_q1_stc21.mdl", new Vector3(170.61f, 10.28f, -140.94f), new Vector3(0.00f, 0.00f, 0.00f), false, -2.1240f),   // -> m5f2_q1_stc20, set square to its street
                    new Nudge("m5f2_q1_stc21.mdl", new Vector3(175.41f, 10.21f, -195.87f), new Vector3(0.00f, 0.00f, 0.00f), false, 3.3282f),   // -> m5f2_q1_stc20, set square to its street
                    new Nudge("m5f2_q1_stc21.mdl", new Vector3(316.52f, 10.79f, -206.66f), new Vector3(4.00f, 0.00f, 5.00f), false, 3.8979f),   // -> m5f2_q1_stc20, set square to its street
                    new Nudge("m5f2_q1_stc22.mdl", new Vector3(182.13f, 10.80f, -258.82f), new Vector3(0.00f, 0.00f, 0.00f), false, 0.3661f),   // -> m5f2_q1_stc20, set square to its street
                    new Nudge("m5f2_q1_stc21.mdl", new Vector3(463.55f, 10.37f, -229.10f), new Vector3(2.00f, 0.00f, -9.00f), false, 0.8983f),   // -> m5f2_q1_stc20, set square to its street
                    new Nudge("m5f2_q1_stc21.mdl", new Vector3(363.38f, 10.80f, -362.65f), new Vector3(0.00f, 0.00f, 0.00f), false, -0.4163f),   // -> m5f2_q1_stc20, set square to its street
                    new Nudge("m5f2_q1_stc21.mdl", new Vector3(435.08f, 10.80f, -325.09f), new Vector3(0.00f, 0.00f, 0.00f), false, 0.0000f),   // -> m5f2_q1_stc20, set square to its street
                    new Nudge("m5f2_q1_stc21.mdl", new Vector3(438.28f, 10.80f, -380.09f), new Vector3(0.00f, 0.00f, 6.00f), false, 3.1416f),   // -> m5f2_q1_stc20, set square to its street
                    new Nudge("m5f2_q1_stc22.mdl", new Vector3(341.50f, 10.50f, -674.72f), new Vector3(3.00f, 0.00f, 0.00f), false, 6.2832f),   // -> m5f2_q1_stc20, set square to its street
                    new Nudge("m5f2_q1_stc21.mdl", new Vector3(306.55f, 10.80f, -615.70f), new Vector3(0.00f, 0.00f, 0.00f), false, 0.0000f),   // -> m5f2_q1_stc20, set square to its street
                    new Nudge("m5f2_q1_stc21.mdl", new Vector3(12.00f, 10.79f, -587.31f), new Vector3(0.00f, 0.00f, 2.00f), false, 6.2832f),   // -> m5f2_q1_stc20, set square to its street
                    new Nudge("m5f2_q1_stc22.mdl", new Vector3(-73.01f, 10.80f, -562.17f), new Vector3(0.00f, 0.00f, 0.00f), false, 4.7124f),   // -> m5f2_q1_stc20, set square to its street
                    new Nudge("m5f2_q1_stc21.mdl", new Vector3(-328.57f, 10.73f, -706.01f), new Vector3(0.00f, 0.00f, 0.00f), false, -1.5326f),   // -> m5f2_q1_stc20, set square to its street
                    new Nudge("m5f2_q1_stc21.mdl", new Vector3(-288.67f, 10.80f, -341.68f), new Vector3(0.00f, 0.00f, 0.00f), false, 3.1416f),   // -> m5f2_q1_stc20, set square to its street
                    new Nudge("m5f2_q1_stc22.mdl", new Vector3(-171.70f, 10.66f, -495.93f), new Vector3(0.00f, 0.00f, 0.00f), false, 4.7124f),   // -> m5f2_q1_stc20, set square to its street
                    new Nudge("m5f2_q1_stc31.mdl", new Vector3(-152.61f, 10.80f, -305.11f), new Vector3(1.00f, 0.00f, 1.00f), false, 0.5426f),   // -> m5f2_q1_stc30, set square to its street
                    new Nudge("m5f2_q1_stc34.mdl", new Vector3(-99.61f, 10.80f, -370.37f), new Vector3(22.00f, 0.00f, 16.00f), false, 5.3118f),   // -> m5f2_q1_stc30, set square to its street
                    new Nudge("m5f2_q1_stc31.mdl", new Vector3(237.10f, 10.61f, -243.47f), new Vector3(0.00f, 0.00f, 0.00f), false, 0.4077f),   // -> m5f2_q1_stc30, set square to its street
                    new Nudge("m5f2_q1_stc34.mdl", new Vector3(167.80f, 10.80f, -185.58f), new Vector3(-20.00f, 0.00f, 18.00f), false, 0.2200f),   // -> m5f2_q1_stc30, set square to its street
                    new Nudge("m5f2_q1_stc34.mdl", new Vector3(233.29f, 10.63f, -300.17f), new Vector3(-26.00f, 0.00f, -22.00f), false, 0.5392f),   // -> m5f2_q1_stc30, set square to its street
                    new Nudge("m5f2_q1_stc31.mdl", new Vector3(328.91f, 10.80f, -488.73f), new Vector3(0.00f, 0.00f, 0.00f), false, 0.0000f),   // -> m5f2_q1_stc30, set square to its street
                    new Nudge("m5f2_q1_stc31.mdl", new Vector3(-153.67f, 10.80f, -717.68f), new Vector3(3.00f, 0.00f, 0.00f), false, 0.0000f),   // -> m5f2_q1_stc30, set square to its street
                    new Nudge("m5f2_q1_stc34.mdl", new Vector3(-215.35f, 10.80f, -496.12f), new Vector3(-32.00f, 0.00f, 22.00f), false, 0.0000f),   // -> m5f2_q1_stc30, set square to its street
                    new Nudge("m5f2_q1_stc71.mdl", new Vector3(21.75f, 9.69f, -263.79f), new Vector3(-5.38f, 0.00f, -4.48f), false, -0.1427f),   // -> n4e5_q1_stc07, set square to its street
                    new Nudge("m5f2_q1_stc71.mdl", new Vector3(216.43f, 10.77f, -232.04f), new Vector3(0.00f, 0.00f, 0.00f), false, -1.2393f),   // -> n4e5_q1_stc07, set square to its street
                    new Nudge("m5f2_q1_stc71.mdl", new Vector3(305.05f, 10.80f, -373.83f), new Vector3(0.00f, 0.00f, 0.00f), false, 1.0952f),   // -> n4e5_q1_stc07, set square to its street
                    new Nudge("m5f2_q1_stc72.mdl", new Vector3(382.44f, 10.76f, -698.15f), new Vector3(0.00f, 0.00f, 0.00f), false, 6.2832f),   // -> n4e5_q1_stc07, set square to its street
                    new Nudge("m5f2_q1_stc61.mdl", new Vector3(-21.00f, 10.80f, -198.03f), new Vector3(4.14f, 0.00f, -13.18f), false, -0.2022f),   // -> m5f2_q1_stc60, set square to its street
                    new Nudge("m5f2_q1_stc61.mdl", new Vector3(327.49f, 10.80f, -608.77f), new Vector3(0.00f, 0.00f, 0.00f), false, 1.5708f),   // -> m5f2_q1_stc60, set square to its street
                    new Nudge("m5f2_q1_stc61.mdl", new Vector3(301.38f, 45.69f, -820.01f), new Vector3(15.00f, 0.51f, 0.00f), false, 0.0415f),   // -> m5f2_q1_stc60, set square to its street
                    new Nudge("m5f2_q1_stc11.mdl", new Vector3(-67.43f, 10.82f, -161.89f), new Vector3(-11.00f, 0.00f, 11.00f), false, 2.7666f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc11.mdl", new Vector3(-131.95f, 9.80f, -284.22f), new Vector3(2.00f, 0.00f, -3.00f), false, -2.3562f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc11.mdl", new Vector3(3.04f, 10.91f, -264.82f), new Vector3(9.00f, 0.00f, 16.00f), false, 1.1186f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc11.mdl", new Vector3(-117.91f, 10.80f, -368.70f), new Vector3(-8.00f, 0.00f, 4.00f), false, 2.0907f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc11.mdl", new Vector3(170.61f, 10.44f, -140.94f), new Vector3(0.00f, 0.00f, 0.00f), false, -2.1240f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc12.mdl", new Vector3(279.29f, 10.80f, -243.72f), new Vector3(0.00f, 0.00f, 0.00f), false, 0.5142f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc12.mdl", new Vector3(302.62f, 10.80f, -244.39f), new Vector3(0.00f, 0.00f, 0.00f), false, -0.7854f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc11.mdl", new Vector3(182.13f, 10.80f, -258.82f), new Vector3(0.00f, 0.00f, 0.00f), false, 0.3661f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc11.mdl", new Vector3(213.44f, 11.02f, -309.57f), new Vector3(-24.00f, 0.00f, 0.00f), false, 0.3399f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc12.mdl", new Vector3(298.90f, 10.80f, -354.48f), new Vector3(-1.00f, 0.00f, 2.00f), false, 0.9825f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc11.mdl", new Vector3(363.38f, 10.80f, -362.65f), new Vector3(0.00f, 0.00f, 0.00f), false, -0.4163f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc13.mdl", new Vector3(404.35f, 10.76f, -714.11f), new Vector3(0.00f, 0.00f, 0.00f), false, 6.2832f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc14.mdl", new Vector3(405.60f, 10.76f, -691.71f), new Vector3(0.00f, 0.00f, 5.00f), false, 6.2832f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc13.mdl", new Vector3(299.89f, 10.80f, -602.18f), new Vector3(0.00f, 0.00f, 0.00f), false, 3.1416f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc11.mdl", new Vector3(306.55f, 10.80f, -615.70f), new Vector3(0.00f, 0.00f, 0.00f), false, 0.0000f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc14.mdl", new Vector3(287.88f, 10.80f, -604.57f), new Vector3(-2.00f, 0.00f, 0.00f), false, 3.1416f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc12.mdl", new Vector3(316.78f, 10.80f, -498.97f), new Vector3(-3.00f, 0.00f, 0.00f), false, 1.5708f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc13.mdl", new Vector3(212.26f, 10.73f, -643.01f), new Vector3(0.00f, 0.00f, 3.00f), false, 0.0000f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc13.mdl", new Vector3(129.26f, 10.80f, -633.51f), new Vector3(-2.00f, 0.00f, 0.00f), false, 4.7124f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc14.mdl", new Vector3(103.86f, 10.80f, -653.72f), new Vector3(1.00f, 0.00f, 0.00f), false, 4.7124f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc13.mdl", new Vector3(18.18f, 10.80f, -575.28f), new Vector3(0.00f, 0.00f, 0.00f), false, 1.5708f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc11.mdl", new Vector3(-73.01f, 10.80f, -562.17f), new Vector3(0.00f, 0.00f, 0.00f), false, 4.7124f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc13.mdl", new Vector3(-22.63f, 10.80f, -708.66f), new Vector3(0.00f, 0.00f, 0.00f), false, 6.2832f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc14.mdl", new Vector3(-23.38f, 10.80f, -686.25f), new Vector3(0.00f, 0.00f, 0.00f), false, 1.5708f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc13.mdl", new Vector3(-83.78f, 10.80f, -613.19f), new Vector3(0.00f, 0.00f, 0.00f), false, 4.7124f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc14.mdl", new Vector3(-98.54f, 10.80f, -616.89f), new Vector3(0.00f, 0.00f, -4.00f), false, 3.1416f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc11.mdl", new Vector3(-328.57f, 10.80f, -706.01f), new Vector3(0.00f, 0.00f, 0.00f), false, -1.5326f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc12.mdl", new Vector3(-171.70f, 10.80f, -495.93f), new Vector3(0.00f, 0.00f, 0.00f), false, 4.7124f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc11.mdl", new Vector3(-288.67f, 10.96f, -341.68f), new Vector3(0.00f, 0.00f, 0.00f), false, 3.1416f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc12.mdl", new Vector3(-211.62f, 10.80f, -538.86f), new Vector3(4.00f, 0.00f, 2.00f), false, 2.8814f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc13.mdl", new Vector3(-300.41f, 45.32f, -836.73f), new Vector3(6.00f, 0.88f, 0.00f), false, 4.7124f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc14.mdl", new Vector3(-236.59f, 46.68f, -802.47f), new Vector3(0.00f, -0.48f, -2.00f), false, 6.2832f),   // -> m5f2_q1_stc10, set square to its street
                    new Nudge("m5f2_q1_stc26.mdl", new Vector3(-67.43f, 9.82f, -161.88f), new Vector3(4.00f, 0.00f, 0.00f), false, 2.7768f),   // -> m5f2_q1_stc25, set square to its street
                    new Nudge("m5f2_q1_stc26.mdl", new Vector3(3.04f, 10.91f, -264.82f), new Vector3(15.00f, 0.00f, 1.00f), false, 1.1186f),   // -> m5f2_q1_stc25, set square to its street
                    new Nudge("m5f2_q1_stc26.mdl", new Vector3(170.61f, 10.44f, -140.94f), new Vector3(-10.00f, 0.00f, 6.00f), false, -2.1240f),   // -> m5f2_q1_stc25, set square to its street
                    new Nudge("m5f2_q1_stc26.mdl", new Vector3(182.13f, 10.80f, -258.82f), new Vector3(0.00f, 0.00f, 0.00f), false, 1.9369f),   // -> m5f2_q1_stc25, set square to its street
                    new Nudge("m5f2_q1_stc26.mdl", new Vector3(363.38f, 10.80f, -362.65f), new Vector3(0.00f, 0.00f, 1.00f), false, 1.1545f),   // -> m5f2_q1_stc25, set square to its street
                    new Nudge("m5f2_q1_stc26.mdl", new Vector3(435.08f, 10.80f, -325.09f), new Vector3(0.00f, 0.00f, -20.00f), false, 0.0000f),   // -> m5f2_q1_stc25, set square to its street
                    new Nudge("m5f2_q1_stc26.mdl", new Vector3(306.55f, 11.03f, -615.70f), new Vector3(2.00f, 0.00f, 0.00f), false, 1.5708f),   // -> m5f2_q1_stc25, set square to its street
                    new Nudge("m5f2_q1_stc26.mdl", new Vector3(-73.01f, 10.80f, -562.17f), new Vector3(0.00f, 0.00f, -2.00f), false, 3.1416f),   // -> m5f2_q1_stc25, set square to its street
                    new Nudge("m5f2_q1_stc26.mdl", new Vector3(-328.57f, 10.80f, -706.01f), new Vector3(0.00f, 0.00f, -2.00f), false, 3.1798f),   // -> m5f2_q1_stc25, set square to its street
                    new Nudge("m5f2_q1_stc26.mdl", new Vector3(-288.67f, 10.96f, -341.68f), new Vector3(0.00f, 0.00f, 0.00f), false, 1.5708f),   // -> m5f2_q1_stc25, set square to its street
                    new Nudge("m5f2_q1_stc26.mdl", new Vector3(-171.70f, 11.62f, -495.93f), new Vector3(0.00f, 0.00f, 0.00f), false, 3.1416f),   // -> m5f2_q1_stc25, set square to its street
                    new Nudge("m5f2_q1_stc42.mdl", new Vector3(255.44f, 56.06f, -817.75f), Vector3.Zero, true),   // -> n4e5_q1_stc04: no clean spot in its block
                    new Nudge("m5f2_q1_stc21.mdl", new Vector3(3.04f, 10.91f, -264.82f), Vector3.Zero, true),   // -> m5f2_q1_stc20: no clean spot in its block
                    new Nudge("m5f2_q1_stc71.mdl", new Vector3(28.84f, 10.52f, -188.17f), new Vector3(11.58f, 0f, 21.02f), false),   // -> n4e5_q1_stc07, pushed 24 m off Alta Strata
                    new Nudge("m5f2_q1_stc12.mdl", new Vector3(-33.88f, 10.80f, -115.92f), new Vector3(15.39f, 0f, 18.42f), false),   // -> m5f2_q1_stc10, pushed 24 m off Alta Strata
                    new Nudge("m5f2_q1_stc11.mdl", new Vector3(-46.30f, 10.80f, -123.44f), new Vector3(-19.87f, 0f, -23.79f), true),   // -> m5f2_q1_stc10, cleared (would need 31 m)
                    new Nudge("m5f2_q1_stc11.mdl", new Vector3(7.87f, 10.80f, -178.42f), new Vector3(43.83f, 0f, -65.72f), true),   // -> m5f2_q1_stc10, cleared (would need 79 m)
                    new Nudge("m5f2_q1_stc72.mdl", new Vector3(51.86f, 10.80f, -548.88f), new Vector3(-1.97f, 0f, 0.33f), false),   // -> n4e5_q1_stc07, pushed 2 m off Alta Strata
                    new Nudge("m5f2_q1_hig10.mdl", new Vector3(-123.75f, 8.99f, -54.26f), Vector3.Zero, true),   // b340: fallen original pylon beside the rebuilt road
                    new Nudge("m5f2_q1_hig10.mdl", new Vector3(-280.81f, 14.28f, -17.48f), Vector3.Zero, true),   // b340: fallen original pylon beside the rebuilt road
                })),
    };

    private const string M5 = "bg/ex4/02_mid_m5/fld/m5f2/bgparts/";
    private const string M6 = "bg/ex5/07_mid_m6/dun/m6d2/bgparts/";
    private const string N4 = "bg/ex3/01_nvt_n4/evt/n4e5/bgparts/";   // b332: pre-war Garlemald cutscene set (intact donors)

    // b331: the game's Euler (X, Y, Z radians, world = Rx * Ry * Rz) back from a rotation matrix (same formula as TurnEuler).
    private static Vector3 Euler(Matrix4x4 m) =>
        new(MathF.Atan2(m.M23, m.M33), MathF.Asin(Math.Clamp(-m.M13, -1f, 1f)), MathF.Atan2(m.M12, m.M11));

    // b334: centripetal Catmull-Rom between p1 and p2 (alpha 0.5: no cusps or loops on uneven spacing).
    private static Vector2 CatmullRom(Vector2 p0, Vector2 p1, Vector2 p2, Vector2 p3, float u)
    {
        static float T(float ti, Vector2 a, Vector2 b) => ti + MathF.Max(1e-3f, MathF.Sqrt(Vector2.Distance(a, b)));
        float t0 = 0, t1 = T(t0, p0, p1), t2 = T(t1, p1, p2), t3 = T(t2, p2, p3);
        float t = t1 + (t2 - t1) * u;
        var a1 = (t1 - t) / (t1 - t0) * p0 + (t - t0) / (t1 - t0) * p1;
        var a2 = (t2 - t) / (t2 - t1) * p1 + (t - t1) / (t2 - t1) * p2;
        var a3 = (t3 - t) / (t3 - t2) * p2 + (t - t2) / (t3 - t2) * p3;
        var b1 = (t2 - t) / (t2 - t0) * a1 + (t - t0) / (t2 - t0) * a2;
        var b2 = (t3 - t) / (t3 - t1) * a2 + (t - t1) / (t3 - t1) * a3;
        return (t2 - t) / (t2 - t1) * b1 + (t - t1) / (t2 - t1) * b2;
    }

    private static float SegDist(Vector2 p, Vector2 a, Vector2 b)
    {
        var ab = b - a; float l = ab.LengthSquared();
        float u = l > 0 ? Math.Clamp(Vector2.Dot(p - a, ab) / l, 0, 1) : 0;
        return Vector2.Distance(p, a + ab * u);
    }

    // b331: heading only (a leaning broken lamp stood back up).
    private static Vector3 UprightRot(Vector3 rot)
    {
        var r = Matrix4x4.CreateRotationX(rot.X) * Matrix4x4.CreateRotationY(rot.Y) * Matrix4x4.CreateRotationZ(rot.Z);
        var f = Vector3.TransformNormal(Vector3.UnitZ, r);
        if (f.X * f.X + f.Z * f.Z < 1e-4f) f = Vector3.TransformNormal(Vector3.UnitX, r);
        return new Vector3(0, MathF.Atan2(f.X, f.Z), 0);
    }

    // b331: apply a Restyle's Fixes. Adds hides + props; returns the ids it handled so the main pass leaves them alone.
    private static HashSet<uint> ApplyFixes(IDataManager data, Restyle r, List<LgbFile.Instance> area, List<LgbFile.Instance> groups,
        List<LgbFile.Instance> everything, List<uint[]> hides, List<PropDto> props, Dictionary<string, string> collOf, IPluginLog log)
    {
        var handled = new HashSet<uint>();
        var f = r.Fix!;
        string Coll(string path) { if (!collOf.TryGetValue(path, out var c)) collOf[path] = c = HomeCollision(data, path); return c; }
        void Hide(LgbFile.Instance x) { hides.Add(new[] { x.Id, x.LayerId & 0xFFFF, (uint)x.Type }); handled.Add(x.Id); }
        void Place(string path, Vector3 pos, Vector3 rot, Vector3 scale)
        {
            var c = Coll(path);
            props.Add(new PropDto { Path = path, Pos = A(pos), Rot = A(rot), Scale = A(scale), Coll = c.Length > 0 ? c : null });
        }
        // b332: a box collider covering the model's LOD0 bounds at this transform (centre in world, half extents scaled).
        void BoxFor(string path, Vector3 pos, Vector3 rot, Vector3 scale)
        {
            MdlFile? mf = null;
            try { mf = data.GetFile<MdlFile>(path); } catch { }
            if (mf == null) return;
            var bb = mf.ModelBoundingBoxes;
            var lo = new Vector3(bb.Min[0], bb.Min[1], bb.Min[2]); var hi = new Vector3(bb.Max[0], bb.Max[1], bb.Max[2]);
            var centre = Vector3.Transform((lo + hi) * 0.5f, PcbFile.World(pos, rot, scale));
            props.Add(new PropDto { Path = "", Box = true, Pos = A(centre), Rot = A(rot), Scale = A((hi - lo) * 0.5f * scale) });
        }

        foreach (var s in f.Swaps ?? Array.Empty<ModelSwap>())
        {
            int k = 0, extras = 0;
            foreach (var x in area.Where(x => FileName(x.Asset).Equals(s.From, StringComparison.OrdinalIgnoreCase)).OrderBy(x => x.Id))
            {
                Hide(x);
                var rot = s.Upright ? UprightRot(x.Rot) : x.Rot;
                foreach (var tw in f.Tweaks ?? Array.Empty<Tweak>())   // b333: per-instance heading fixes
                    if (tw.Model.Equals(s.From, StringComparison.OrdinalIgnoreCase) && Vector3.Distance(x.Pos, tw.Near) <= tw.Radius)
                    {
                        rot = new Vector3(rot.X, rot.Y + tw.YawAdd, rot.Z);
                        log.Information($"[MapEdits] {r.Row}:   {s.From} at ({x.Pos.X:F1}, {x.Pos.Y:F1}, {x.Pos.Z:F1}) turned by {tw.YawAdd:F2} rad");
                    }
                var scale = s.Unit ? Vector3.One : x.Scale;
                var to = s.To[k % s.To.Length];
                Place(to, x.Pos, rot, scale);
                if (s.BoxColl) BoxFor(to, x.Pos, rot, scale);
                if (s.Extra != null && s.ExtraEvery > 0 && k % s.ExtraEvery == 0) { Place(s.Extra, x.Pos, rot, scale); extras++; }
                k++;
            }
            log.Information($"[MapEdits] {r.Row}: {s.From} x{k} -> {string.Join(" / ", s.To.Select(FileName))}" + (s.Extra != null ? $", {extras} with {FileName(s.Extra)}" : ""));
        }

        foreach (var ra in f.Reassemble ?? Array.Empty<Reassembly>())
        {
            var pieces = area.Where(x => FileName(x.Asset).Equals(ra.Piece, StringComparison.OrdinalIgnoreCase)).ToList();
            var anchors = area.Where(x => FileName(x.Asset).Equals(ra.Anchor, StringComparison.OrdinalIgnoreCase)).ToList();
            var pairs = pieces.SelectMany(p => anchors.Select(a => (p, a, d: Vector3.Distance(p.Pos, a.Pos))))
                .Where(t => t.d <= ra.MaxDist).OrderBy(t => t.d).ToList();
            var usedP = new HashSet<uint>(); var usedA = new HashSet<uint>();
            int n = 0;
            foreach (var (p, a, d) in pairs)
            {
                if (usedP.Contains(p.Id) || usedA.Contains(a.Id)) continue;
                usedP.Add(p.Id); usedA.Add(a.Id);
                Hide(p);
                Place(p.Asset, a.Pos, a.Rot, a.Scale);
                n++;
            }
            log.Information($"[MapEdits] {r.Row}: reassembled {n} {ra.Piece} onto {ra.Anchor} (of {pieces.Count} pieces, {anchors.Count} anchors; " +
                            $"{pieces.Count - n} piece(s) without a stump within {ra.MaxDist} m left as they lie)");
        }

        foreach (var rt in f.Right ?? Array.Empty<Righting>())
        {
            var m = area.FirstOrDefault(x => FileName(x.Asset).Equals(rt.Model, StringComparison.OrdinalIgnoreCase));
            var onto = area.FirstOrDefault(x => FileName(x.Asset).Equals(rt.Onto, StringComparison.OrdinalIgnoreCase));
            MdlFile? mf = null;
            try { if (m.Asset != null) mf = data.GetFile<MdlFile>(m.Asset); } catch { }
            if (m.Asset == null || onto.Asset == null || mf == null) { log.Warning($"[MapEdits] {r.Row}: righting {rt.Model}: model, target or bounds missing"); continue; }
            var bb = mf.ModelBoundingBoxes;
            var wOld = PcbFile.World(m.Pos, m.Rot, m.Scale);
            var wNew = PcbFile.World(onto.Pos, onto.Rot, onto.Scale);
            Matrix4x4.Invert(wOld, out var inv);
            Hide(m);
            Place(m.Asset, onto.Pos, onto.Rot, onto.Scale);
            var rx = new System.Text.RegularExpressions.Regex(rt.Attach, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            int moved = 0;
            foreach (var x in area.Where(x => x.Id != m.Id && rx.IsMatch(FileName(x.Asset))))
            {
                var lp = Vector3.Transform(x.Pos, inv);
                if (lp.X < bb.Min[0] - rt.Margin || lp.X > bb.Max[0] + rt.Margin || lp.Y < bb.Min[1] - rt.Margin || lp.Y > bb.Max[1] + rt.Margin ||
                    lp.Z < bb.Min[2] - rt.Margin || lp.Z > bb.Max[2] + rt.Margin) continue;
                // world_new = (W_child * inv(W_old)) * W_new; scale is uniform in practice, so split it off before the angles.
                var wc = PcbFile.World(x.Pos, x.Rot, x.Scale) * inv * wNew;
                Matrix4x4.Decompose(wc, out var sc, out var q, out var tr);
                var rot = Euler(Matrix4x4.CreateFromQuaternion(q));
                Hide(x);
                Place(x.Asset, tr, rot, sc);
                moved++;
                log.Information($"[MapEdits] {r.Row}:   {FileName(x.Asset)} moves with {rt.Model} -> ({tr.X:F2}, {tr.Y:F2}, {tr.Z:F2})");
            }
            log.Information($"[MapEdits] {r.Row}: righted {rt.Model} onto {rt.Onto} at ({onto.Pos.X:F2}, {onto.Pos.Y:F2}, {onto.Pos.Z:F2}), {moved} attached part(s) moved with it");
        }

        foreach (var hw in f.Roads ?? Array.Empty<Highway>())
        {
            // Dense samples of the curve (centripetal Catmull-Rom through Before, Points..., After).
            var ctrl = new List<Vector2> { hw.Before }; ctrl.AddRange(hw.Points); ctrl.Add(hw.After);
            var pts = new List<Vector2>();
            for (int i = 1; i + 2 < ctrl.Count; i++)
                for (int j = 0; j < 40; j++) pts.Add(CatmullRom(ctrl[i - 1], ctrl[i], ctrl[i + 1], ctrl[i + 2], j / 40f));
            pts.Add(hw.Points[^1]);
            var acc = new List<float> { 0 };
            for (int i = 1; i < pts.Count; i++) acc.Add(acc[^1] + Vector2.Distance(pts[i - 1], pts[i]));
            float total = acc[^1];
            (Vector2 P, Vector2 T) At(float s)
            {
                int i = acc.FindIndex(a => a >= s);
                if (i < 0) i = pts.Count - 1; else if (i == 0) i = 1;
                float u = (s - acc[i - 1]) / MathF.Max(1e-4f, acc[i] - acc[i - 1]);
                var t = Vector2.Normalize(pts[i] - pts[i - 1]);
                return (Vector2.Lerp(pts[i - 1], pts[i], u), t);
            }
            float Y(float s) => hw.Y0 + (hw.Y1 - hw.Y0) * (s / MathF.Max(1, total));
            // Hide the old road along the corridor (any layer: the expressway is in m5d2_kousoku).
            var hrx = new System.Text.RegularExpressions.Regex(hw.HideRx, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            int hidden = 0;
            foreach (var x in everything.Where(x => !handled.Contains(x.Id) && hrx.IsMatch(FileName(x.Asset))))
            {
                if (hw.RelayRx != null && System.Text.RegularExpressions.Regex.IsMatch(FileName(x.Asset), hw.RelayRx, System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                    continue;   // b336: re-laid below, not hidden
                var p = new Vector2(x.Pos.X, x.Pos.Z);
                float d = float.MaxValue;
                for (int i = 1; i < pts.Count; i++) d = MathF.Min(d, SegDist(p, pts[i - 1], pts[i]));
                if (d > hw.Corridor) continue;
                Hide(x); hidden++;
            }
            int n = 0; float seg = 0, zs = 1;
            if (hw.HideOnly) { }   // b338
            else if (hw.RelayRx != null)
            {
                // b336: re-lay the road's own pieces along the curve (before the hide pass, which then skips them).
                var rrx = new System.Text.RegularExpressions.Regex(hw.RelayRx, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                foreach (var x in everything.Where(x => !handled.Contains(x.Id) && rrx.IsMatch(FileName(x.Asset))).OrderBy(x => x.Id))
                {
                    var q = new Vector2(x.Pos.X, x.Pos.Z);
                    int best = 0; float bd = float.MaxValue;
                    for (int i = 0; i < pts.Count; i++) { float d = Vector2.DistanceSquared(q, pts[i]); if (d < bd) { bd = d; best = i; } }
                    if (MathF.Sqrt(bd) > hw.Corridor) continue;
                    float s = acc[best];
                    // b337: the slabs are modelled in place (all still near yaw 0, centres near deck height): they tipped
                    // where they stood. Undo the tip about the piece's own origin: keep its XZ and heading, level it, and
                    // put its top at the deck. (b336 slid them onto the curve and snapped a side to it: the curved slabs
                    // bend inside themselves, so that turned them ~45 deg off: the user's "step-ladder".)
                    float yaw = UprightRot(x.Rot).Y;
                    float top = 0;
                    try { top = data.GetFile<MdlFile>(x.Asset)?.ModelBoundingBoxes.Max[1] ?? 0; } catch { }
                    var at = new Vector3(x.Pos.X, Y(s) + hw.DeckTop - top * x.Scale.Y, x.Pos.Z);
                    Hide(x);
                    Place(x.Asset, at, new Vector3(0, yaw, 0), x.Scale);
                    n++;
                    log.Information($"[MapEdits] {r.Row}:   {FileName(x.Asset)} at ({x.Pos.X:F0}, {x.Pos.Z:F0}) righted in place: Y {x.Pos.Y:F1} -> {at.Y:F1}, yaw {yaw:F2} ({MathF.Sqrt(bd):F0} m off the guide curve)");
                }
            }
            else
            {
                // Pave: n straight pieces, each centred on its stretch and turned to the curve's heading there.
                n = Math.Max(1, (int)MathF.Round(total / (hw.Step > 0 ? hw.Step : hw.DeckLen - 1)));
                seg = total / n;
                zs = (seg + hw.Pad) / hw.DeckLen;
                for (int i = 0; i < n; i++)
                {
                    float s = (i + 0.5f) * seg;
                    var (p, t) = At(s);
                    float yaw = MathF.Atan2(t.X, t.Y);
                    Place(hw.Deck, new Vector3(p.X, Y(s) + (i % 2) * 0.03f, p.Y), new Vector3(0, yaw, 0), new Vector3(1, 1, zs));   // odd pieces 3 cm up: no flicker where joins overlap
                }
            }
            int piers = 0;
            for (float s = hw.PillarEvery * 0.5f; !hw.HideOnly && s < total - 5; s += hw.PillarEvery)
            {
                var (p, t) = At(s);
                float yaw = MathF.Atan2(t.X, t.Y);
                var pos = new Vector3(p.X, Y(s), p.Y);
                Place(hw.Pillar, pos, new Vector3(0, yaw, 0), Vector3.One);
                Place(hw.Pillar, pos, new Vector3(0, yaw + MathF.PI, 0), Vector3.One);
                piers++;
            }
            log.Information($"[MapEdits] {r.Row}: {hw.Name}: {total:F0} m paved with {n} x {FileName(hw.Deck)} ({seg:F1} m each, Z x{zs:F3}), " +
                            $"{piers} pier pair(s) of {FileName(hw.Pillar)}, {hidden} old part(s) hidden within {hw.Corridor} m");
        }

        foreach (var ad in f.Adds ?? Array.Empty<AddProp>())
        {
            Place(ad.Path, ad.Pos, ad.Rot, ad.Scale ?? Vector3.One);
            log.Information($"[MapEdits] {r.Row}: added {FileName(ad.Path)} at ({ad.Pos.X:F2}, {ad.Pos.Y:F2}, {ad.Pos.Z:F2}) yaw {ad.Rot.Y:F2} ({ad.Why})");
        }

        // b342: instances hidden by id, whatever their type (CollisionBox walls are type 57).
        foreach (var id in f.HideIds ?? Array.Empty<uint>())
        {
            var hit = everything.Where(x => x.Id == id).ToList();
            if (hit.Count == 0) { log.Warning($"[MapEdits] {r.Row}: hide id {id} not in the level"); continue; }
            Hide(hit[0]); log.Information($"[MapEdits] {r.Row}: id {id} (type {hit[0].Type}, layer {hit[0].Layer}) hidden");
        }
        foreach (var bx in f.Boxes ?? Array.Empty<BoxProp>())
            props.Add(new PropDto { Path = "", Box = true, Pos = A(bx.Centre), Rot = A(new Vector3(0, bx.Yaw, 0)), Scale = A(bx.Half) });
        if (f.Boxes != null) log.Information($"[MapEdits] {r.Row}: {f.Boxes.Length} box collider(s) added");

        // b339: hanging parts set down on the terrain.
        int dropped = 0, missed = 0;
        foreach (var dr in f.Drops ?? Array.Empty<Drop>())
        {
            var hit = everything.Where(x => !handled.Contains(x.Id) && FileName(x.Asset).Equals(dr.Model, StringComparison.OrdinalIgnoreCase))
                                .OrderBy(x => Vector3.Distance(x.Pos, dr.At)).Take(1).Where(x => Vector3.Distance(x.Pos, dr.At) <= 1.5f).ToList();
            if (hit.Count == 0) { missed++; continue; }
            var x = hit[0];
            Hide(x);
            Place(x.Asset, new Vector3(x.Pos.X, dr.Y, x.Pos.Z), x.Rot, x.Scale);
            dropped++;
        }
        if (f.Drops != null) log.Information($"[MapEdits] {r.Row}: {dropped} hanging part(s) set down on the ground" + (missed > 0 ? $", {missed} not found" : ""));

        foreach (var g in f.HideGroups ?? Array.Empty<string>())
        {
            int n = 0;
            foreach (var x in groups.Where(x => FileName(x.Asset).Equals(g, StringComparison.OrdinalIgnoreCase))) { Hide(x); n++; }
            log.Information($"[MapEdits] {r.Row}: {g} x{n} hidden (SharedGroup)");
        }
        return handled;
    }

    // b330: model-space XZ footprint of a model (its MdlFile bounding box), for matching a ruin to its intact building.
    private static (float X0, float Z0, float X1, float Z1)? ModelXZ(IDataManager data, string mdl)
    {
        try
        {
            var f = data.GetFile<MdlFile>(mdl);
            if (f == null) return null;
            var bb = f.ModelBoundingBoxes;
            return (bb.Min[0], bb.Min[2], bb.Max[0], bb.Max[2]);
        }
        catch { return null; }
    }

    private static float Overlap((float X0, float Z0, float X1, float Z1) a, (float X0, float Z0, float X1, float Z1) b)
    {
        float ix = MathF.Max(0, MathF.Min(a.X1, b.X1) - MathF.Max(a.X0, b.X0));
        float iz = MathF.Max(0, MathF.Min(a.Z1, b.Z1) - MathF.Max(a.Z0, b.Z0));
        float inter = ix * iz;
        float union = (a.X1 - a.X0) * (a.Z1 - a.Z0) + (b.X1 - b.X0) * (b.Z1 - b.Z0) - inter;
        return union > 0 ? inter / union : 0;
    }

    // b330: ruin asset path -> intact donor asset path, per RebuildRule. Logs every pairing and every ruin left as is.
    private static Dictionary<string, string> RebuildPairs(IDataManager data, RebuildRule rule, List<LgbFile.Instance> placed, uint row, IPluginLog log)
    {
        var fam = new System.Text.RegularExpressions.Regex(rule.Family, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var ruinLayer = new System.Text.RegularExpressions.Regex(rule.RuinLayer, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var members = placed.Where(x => fam.IsMatch(FileName(x.Asset))).ToList();
        var donors = members.Where(x => !ruinLayer.IsMatch(x.Layer)).Select(x => x.Asset).Distinct().ToList();
        var ruins = members.Where(x => ruinLayer.IsMatch(x.Layer)).Select(x => x.Asset).Distinct().Where(a => !donors.Contains(a)).ToList();
        string Key(string asset) { var m = fam.Match(FileName(asset)); return m.Groups[1].Value.ToLowerInvariant() + m.Groups[2].Value; }
        var pairs = new Dictionary<string, string>();
        var left = new List<string>();
        foreach (var ruin in ruins.OrderBy(FileName))
        {
            var rb = ModelXZ(data, ruin);
            string? best = null; float bestO = 0;
            if (rb != null)
                foreach (var d in donors.Where(d => Key(d) == Key(ruin)))
                {
                    var db = ModelXZ(data, d);
                    if (db == null) continue;
                    float o = Overlap(rb.Value, db.Value);
                    if (o > bestO) { bestO = o; best = d; }
                }
            int count = members.Count(x => x.Asset == ruin && ruinLayer.IsMatch(x.Layer));
            if (best != null && bestO >= rule.MinOverlap)
            {
                pairs[ruin] = best;
                log.Information($"[MapEdits] {row}: {FileName(ruin)} x{count} -> {FileName(best)} (footprint overlap {bestO:F2})");
            }
            else left.Add($"{FileName(ruin)} x{count}" + (best != null ? $" (best {FileName(best)} {bestO:F2})" : " (no intact model)"));
        }
        if (left.Count > 0) log.Information($"[MapEdits] {row}: left as ruins (hand-stitch candidates): " + string.Join(", ", left));
        return pairs;
    }

    private static DressingDto? DeriveRestyle(IDataManager data, Restyle r, IPluginLog log)
    {
        var level = Level(data, r.Level);
        if (level.Count == 0) { log.Warning("[MapEdits] " + r.Row + ": level data missing"); return null; }
        var rx = new System.Text.RegularExpressions.Regex(r.HidePattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var area = level.Where(x => x.Type == 1 && x.File == "bg" && x.Layer.StartsWith(r.LayerPrefix, StringComparison.OrdinalIgnoreCase)).ToList();
        var glow = new Dictionary<string, bool>();
        var swap = r.Swap.ToDictionary(w => w.From, w => (w.To, w.Scale), StringComparer.OrdinalIgnoreCase);
        var hides = new List<uint[]>();
        var props = new List<PropDto>();
        var collOf = new Dictionary<string, string>();
        int neon = 0, rebuilt = 0;
        // b330: automatic ruin -> intact pairs (ruin layers only).
        // b339: buildings in the rebuilt road's way are moved (or cleared) before anything places their replacements.
        var cleared = new HashSet<uint>();
        foreach (var nu in r.Fix?.Nudges ?? Array.Empty<Nudge>())
        {
            int i = level.FindIndex(x => x.Type == 1 && FileName(x.Asset).Equals(nu.Model, StringComparison.OrdinalIgnoreCase) && Vector3.Distance(x.Pos, nu.At) <= 1.5f);
            if (i < 0) { log.Warning($"[MapEdits] {r.Row}: nudge target {nu.Model} near ({nu.At.X:F0}, {nu.At.Z:F0}) not found"); continue; }
            var x = level[i];
            if (nu.Clear) { cleared.Add(x.Id); hides.Add(new[] { x.Id, x.LayerId & 0xFFFF, (uint)x.Type }); log.Information($"[MapEdits] {r.Row}: {nu.Model} id {x.Id} cleared"); }
            else
            {
                level[i] = x with { Pos = x.Pos + nu.By, Rot = nu.Yaw is { } yw ? new Vector3(0, yw, 0) : x.Rot };
                log.Information($"[MapEdits] {r.Row}: {nu.Model} id {x.Id} moved {nu.By.Length():F1} m" + (nu.Yaw is { } y2 ? $", turned to {y2 * 180 / MathF.PI:F0} deg" : ""));
            }
        }
        if (cleared.Count > 0) level = level.Where(x => !cleared.Contains(x.Id)).ToList();
        area = level.Where(x => x.Type == 1 && x.File == "bg" && x.Layer.StartsWith(r.LayerPrefix, StringComparison.OrdinalIgnoreCase)).ToList();
        var rebuild = r.Rebuild != null ? RebuildPairs(data, r.Rebuild, area, r.Row, log) : new Dictionary<string, string>();
        var ruinLayerRx = r.Rebuild != null ? new System.Text.RegularExpressions.Regex(r.Rebuild.RuinLayer, System.Text.RegularExpressions.RegexOptions.IgnoreCase) : null;
        // b331: hand-picked fixes first; the main pass skips what they handled.
        var handled = r.Fix != null
            ? ApplyFixes(data, r, area, level.Where(x => x.Type == 6 && x.File == "bg" && x.Layer.StartsWith(r.LayerPrefix, StringComparison.OrdinalIgnoreCase)).ToList(),
                         level.Where(x => (x.Type == 1 || x.Type == 57) && x.File == "bg").ToList(),   // b334: roads span layers outside the prefix (m5d2_kousoku); b342: + walls
                         hides, props, collOf, log)
            : new HashSet<uint>();
        int fixedProps = props.Count;
        foreach (var x in area)
        {
            if (handled.Contains(x.Id)) continue;
            string fn = FileName(x.Asset);
            if (ruinLayerRx != null && rebuild.TryGetValue(x.Asset, out var intact) && ruinLayerRx.IsMatch(x.Layer))
            {
                hides.Add(new[] { x.Id, x.LayerId & 0xFFFF, (uint)x.Type });
                if (!collOf.TryGetValue(intact, out var icoll)) collOf[intact] = icoll = HomeCollision(data, intact);
                props.Add(new PropDto { Path = intact, Pos = A(x.Pos), Rot = A(UprightRot(x.Rot)), Scale = A(x.Scale), Coll = icoll.Length > 0 ? icoll : null });   // b333: stood upright (ruins lean)
                rebuilt++;
                continue;
            }
            if (swap.TryGetValue(fn, out var sw))
            {
                var to = sw.To;
                hides.Add(new[] { x.Id, x.LayerId & 0xFFFF, (uint)x.Type });
                if (!collOf.TryGetValue(to, out var coll)) collOf[to] = coll = HomeCollision(data, to);
                props.Add(new PropDto { Path = to, Pos = A(x.Pos), Rot = A(x.Rot), Scale = A(x.Scale * sw.Scale), Coll = coll.Length > 0 ? coll : null });
                continue;
            }
            if (r.HideModels != null && r.HideModels.Contains(fn, StringComparer.OrdinalIgnoreCase))
            {
                hides.Add(new[] { x.Id, x.LayerId & 0xFFFF, (uint)x.Type });
                log.Information($"[MapEdits] {r.Row}: {fn} id {x.Id} hidden (listed)");
                continue;
            }
            if (!rx.IsMatch(fn)) continue;
            if (!r.Neon) { hides.Add(new[] { x.Id, x.LayerId & 0xFFFF, (uint)x.Type }); neon++; continue; }   // b330: plain hide
            if (!glow.TryGetValue(x.Asset, out var g)) glow[x.Asset] = g = PurpleGlow(data, x.Asset);
            if (!g) continue;
            hides.Add(new[] { x.Id, x.LayerId & 0xFFFF, (uint)x.Type });
            neon++;
            if (fn.EndsWith("_arf11.mdl", StringComparison.OrdinalIgnoreCase) || fn.EndsWith("_arf16.mdl", StringComparison.OrdinalIgnoreCase))
                log.Information($"[MapEdits] {r.Row}: gate {fn} id {x.Id} at ({x.Pos.X:F2}, {x.Pos.Y:F2}, {x.Pos.Z:F2}) rot ({x.Rot.X:F3}, {x.Rot.Y:F3}, {x.Rot.Z:F3}) hidden");
        }
        // b310: the neon's own spill lights. Street-level POINT lights in the same layers with a purple colour (blue >= 1.4 x
        // green and red <= 0.7 x blue): Alexandria's town has 41 at (164,102,255) that leave purple pools on the walls once the
        // neon is gone (user screenshot). The two lavender (194,179,255) SPOT lights 170-290 m up and the white PLANE light are
        // the town's sky lighting and fail the test (red/blue 0.76). Colour is read from the level's bg.lgb via Lumina.
        int lightsOff = 0;
        if (r.Neon) try   // b330: purple spill lights are an Alexandria-only rule
        {
            var lgb = data.GetFile<Lumina.Data.Files.LgbFile>("bg/" + r.Level + "/level/bg.lgb");
            if (lgb != null)
                foreach (var layer in lgb.Layers)
                {
                    if (!layer.Name.StartsWith(r.LayerPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (var o in layer.InstanceObjects)
                    {
                        if (o.Object is not Lumina.Data.Parsing.Layer.LayerCommon.LightInstanceObject li) continue;
                        if (li.LightType != Lumina.Data.Parsing.Layer.LightType.Point) continue;
                        var c = li.DiffuseColorHDRI;
                        if (c.Blue < 60 || c.Blue < 1.4f * c.Green || c.Red > 0.7f * c.Blue) continue;
                        hides.Add(new[] { o.InstanceId, layer.LayerId & 0xFFFF, (uint)Lumina.Data.Parsing.Layer.LayerEntryType.LayLight });
                        lightsOff++;
                    }
                }
        }
        catch (Exception ex) { log.Warning("[MapEdits] " + r.Row + ": light read failed: " + ex.Message); }

        string place = data.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>()?.GetRowOrDefault(r.Tt)?.PlaceName.ValueNullable?.Name.ExtractText() ?? "";
        string seg = FileName(r.Level);
        if (r.Neon)
            log.Information($"[MapEdits] {r.Row} '{place}': {lightsOff} purple spill light(s) off, {neon} neon part(s) hidden ({glow.Count(kv => kv.Value)} glowing model(s) of {glow.Count} checked), " +
                            $"{props.Count} lamp(s) replaced");
        else
            log.Information($"[MapEdits] {r.Row} '{place}': {rebuilt} ruin(s) rebuilt from {rebuild.Count} ruin model(s), {neon} part(s) hidden by pattern, " +
                            $"{fixedProps} prop(s) from hand-picked fixes, {hides.Count} hide(s) in all");
        return new DressingDto
        {
            Row = r.Row, Name = (place.Length > 0 ? place : seg) + " (" + r.Suffix + ")", Cutb = "", Quest = Quest,
            Bg = r.Level + "/level/" + seg, Tt = r.Tt, Hides = hides, Props = props, HidesFromCutb = false, ExactHides = true,
        };
    }

    // The collision mesh a model ships with in its own level (first placement that has one), "" if none.
    private static string HomeCollision(IDataManager data, string mdl)
    {
        int i = mdl.IndexOf("/bgparts/", StringComparison.Ordinal);
        if (!mdl.StartsWith("bg/") || i < 0) return "";
        string home = mdl[3..i];
        if (home.Contains("/common", StringComparison.Ordinal)) return "";
        try { return Level(data, home).FirstOrDefault(x => x.Type == 1 && x.Asset == mdl && x.Collision.Length > 0).Collision ?? ""; }
        catch { return ""; }
    }

    // True when any of the model's materials glows purple: g_EmissiveColor (0x38A64362) brightest channel > 0.2 and
    // blue >= 1.4 x green. Alexandria: emv02a (3.41,3.24,9.00), emv06a, a3_emv01a, a0_mtl03a (3.24,0,3.24), stn16a; not
    // the grey window glass g0001a (0.30,0.30,0.30) or the green/white emv03c/emv05a.
    private static bool PurpleGlow(IDataManager data, string mdl)
    {
        try
        {
            var f = data.GetFile<MdlFile>(mdl);
            if (f == null) return false;
            foreach (var off in f.MaterialNameOffsets)
            {
                int end = Array.IndexOf(f.Strings, (byte)0, (int)off);
                string n = System.Text.Encoding.ASCII.GetString(f.Strings, (int)off, end - (int)off);
                string full = n.StartsWith("/") ? n[1..] : n;
                if (!full.Contains('/')) { int b = mdl.LastIndexOf("/bgparts/", StringComparison.Ordinal); if (b < 0) continue; full = mdl[..b] + "/material/" + full; }
                var mt = data.GetFile<Lumina.Data.Files.MtrlFile>(full);
                if (mt == null) continue;
                foreach (var c in mt.Constants)
                {
                    if (c.ConstantId != 0x38A64362 || c.ValueSize < 12) continue;
                    int o = c.ValueOffset / 4;
                    if (o + 2 >= mt.ShaderValues.Length) continue;
                    float er = mt.ShaderValues[o], eg = mt.ShaderValues[o + 1], eb = mt.ShaderValues[o + 2];
                    if (MathF.Max(er, MathF.Max(eg, eb)) > 0.2f && eb >= 1.4f * eg) return true;
                }
            }
        }
        catch { }
        return false;
    }

    private static List<LgbFile.Instance> Level(IDataManager data, string level)
    {
        var all = new List<LgbFile.Instance>();
        foreach (var f in LgbFile.LevelFiles)
        {
            byte[]? b;
            try { b = data.GetFile($"bg/{level}/level/{f}.lgb")?.Data; } catch { b = null; }
            all.AddRange(LgbFile.Read(b, f));
        }
        return all;
    }

    private static string FileName(string p) => p[(p.LastIndexOf('/') + 1)..];

    private static Quaternion Q(Vector3 e) => Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(
        Matrix4x4.CreateRotationX(e.X) * Matrix4x4.CreateRotationY(e.Y) * Matrix4x4.CreateRotationZ(e.Z)));   // = dressing RotMode 0

    private static DressingDto? DeriveOne(IDataManager data, Spec s, IPluginLog log)
    {
        var inn = Level(data, s.Level);
        var city = Level(data, s.Sibling);
        if (inn.Count == 0 || city.Count == 0) { log.Warning("[MapEdits] " + s.Row + ": level data missing"); return null; }
        string prefix = FileName(s.Sibling) + "_";

        var anchors = city.Where(x => x.Type == 1 && FileName(x.Asset) == s.AnchorModel).OrderBy(x => x.Pos.Z).ThenBy(x => x.Pos.X).ToList();
        var foot = inn.Where(x => x.Type == 1 && x.Layer == s.FootprintLayer && x.File == "bg").ToList();
        if (anchors.Count < 2 || foot.Count == 0) { log.Warning("[MapEdits] " + s.Row + ": anchors/footprint not found"); return null; }
        string anchorLayer = anchors[0].Layer;

        // Footprint (XZ) of the furnished cottage: its own models' bounds, rotated into place.
        float x0 = float.MaxValue, z0 = float.MaxValue, x1 = float.MinValue, z1 = float.MinValue;
        foreach (var m in foot)
        {
            MdlFile? f = null;
            try { f = data.GetFile<MdlFile>(m.Asset); } catch { }
            if (f == null) continue;
            var bb = f.ModelBoundingBoxes;
            var q = Q(m.Rot);
            for (int c = 0; c < 8; c++)
            {
                var local = new Vector3((c & 1) != 0 ? bb.Max[0] : bb.Min[0], (c & 2) != 0 ? bb.Max[1] : bb.Min[1], (c & 4) != 0 ? bb.Max[2] : bb.Min[2]) * m.Scale;
                var w = Vector3.Transform(local, q) + m.Pos;
                x0 = MathF.Min(x0, w.X); x1 = MathF.Max(x1, w.X); z0 = MathF.Min(z0, w.Z); z1 = MathF.Max(z1, w.Z);
            }
        }
        if (x0 > x1) { log.Warning("[MapEdits] " + s.Row + ": footprint models unreadable"); return null; }
        bool Inside(Vector3 p, Vector3 off) => p.X >= x0 + off.X && p.X <= x1 + off.X && p.Z >= z0 + off.Z && p.Z <= z1 + off.Z;

        var center = new Vector3((x0 + x1) / 2, 0, (z0 + z1) / 2);
        var src = anchors.OrderBy(a => Vector2.Distance(new(a.Pos.X, a.Pos.Z), new(center.X, center.Z))).First();
        var placeable = inn.Where(x => x.File == "bg" && (x.Type == 1 || x.Type == 6)).ToList();
        var copy = placeable.Where(x => !x.Layer.StartsWith(prefix, StringComparison.Ordinal) && Inside(x.Pos, Vector3.Zero)).ToList();
        var srcPool = placeable.Where(x => Inside(x.Pos, Vector3.Zero)).ToList();
        bool Has(string asset, Vector3 p, List<LgbFile.Instance> pool) => pool.Any(y => y.Asset == asset && Vector3.Distance(y.Pos, p) < Same);

        var props = new List<PropDto>();
        var hides = new List<uint[]>();
        var hidden = new HashSet<uint>();
        int targets = 0;
        foreach (var a in anchors)
        {
            if (a.Id == src.Id) continue;
            if (Vector3.Distance(a.Rot, src.Rot) > 1e-3f) { log.Warning("[MapEdits] " + s.Row + ": cottage at " + a.Pos + " is rotated differently, skipped"); continue; }
            var off = a.Pos - src.Pos;
            var tgt = placeable.Where(x => Inside(x.Pos, off)).ToList();
            foreach (var x in copy)
            {
                var p = x.Pos + off;
                if (Has(x.Asset, p, tgt)) continue;
                props.Add(new PropDto { Path = x.Asset, Pos = A(p), Rot = A(x.Rot), Scale = A(x.Scale), Coll = x.Type == 1 && x.Collision.Length > 0 ? x.Collision : null });
            }
            foreach (var x in tgt)
                if (x.Layer.StartsWith(prefix, StringComparison.Ordinal) && !Has(x.Asset, x.Pos - off, srcPool) && hidden.Add(x.Id))
                    hides.Add(new[] { x.Id, x.LayerId & 0xFFFF, (uint)x.Type });
            targets++;
        }

        // Lights: every level light inside the furnished cottage, copied (live, at activation) to each target.
        var srcLights = inn.Where(x => x.Type == 3 && Inside(x.Pos, Vector3.Zero)).ToList();
        var lightCopies = new List<LightDto>();
        foreach (var a in anchors)
            if (a.Id != src.Id && Vector3.Distance(a.Rot, src.Rot) <= 1e-3f)
                foreach (var l in srcLights) lightCopies.Add(new LightDto { Source = l.Id, Offset = A(a.Pos - src.Pos) });

        // Unbind: hide the event-driven object, place a free copy of it on the same spot.
        var eobjNames = data.GetExcelSheet<Lumina.Excel.Sheets.EObjName>();
        int unbound = 0;
        foreach (var e in inn.Where(x => x.Type == 45 && x.BoundId != 0 && Inside(x.Pos, Vector3.Zero)))
        {
            var nm = eobjNames?.GetRowOrDefault(e.BaseId)?.Singular.ExtractText() ?? "";
            if (!s.Unbind.Any(u => string.Equals(u, nm, StringComparison.OrdinalIgnoreCase))) continue;
            var b = inn.FirstOrDefault(x => x.Id == e.BoundId && (x.Type == 1 || x.Type == 6));
            if (b.Asset == null || b.Asset.Length == 0 || !hidden.Add(b.Id)) continue;
            hides.Add(new[] { b.Id, b.LayerId & 0xFFFF, (uint)b.Type });
            props.Add(new PropDto { Path = b.Asset, Pos = A(b.Pos), Rot = A(b.Rot), Scale = A(b.Scale), Coll = b.Type == 1 && b.Collision.Length > 0 ? b.Collision : null });
            unbound++;
        }

        // Pier collision.
        var cityColl = city.Where(x => x.Type == 1 && x.Collision.Length > 0).GroupBy(x => x.Asset).ToDictionary(g => g.Key, g => g.ToList());
        var needTerrain = new List<LgbFile.Instance>();
        int partColl = 0;
        foreach (var x in inn.Where(x => x.Type == 1 && x.Layer == anchorLayer && x.Collision.Length == 0 && !hidden.Contains(x.Id)))
        {
            var m = cityColl.TryGetValue(x.Asset, out var l) ? l.FirstOrDefault(y => Vector3.Distance(y.Pos, x.Pos) < Match) : default;
            if (m.Asset != null) { props.Add(new PropDto { Path = "", Pos = A(x.Pos), Rot = A(x.Rot), Scale = A(x.Scale), Coll = m.Collision }); partColl++; }
            else needTerrain.Add(x);
        }
        // Parts the city walks on through its TERRAIN (bridge planks without a mesh of their own): b273-b278 added the city's
        // terrain tiles that contain them, but those tiles also carry the city's invisible boundary walls (b279: tr1323 has
        // a 40y one-sided wall on the pier's east edge, which blocked the fifth cottage's bridge one way). Their floor is
        // now built like the decks, from the planks' drawn surfaces; no city terrain is added.
        int tiles = 0;
        var stripParts = inn.Where(x => x.Type == 1 && x.Layer == anchorLayer && !hidden.Contains(x.Id)).ToList();
        var strip = stripParts.Select(x => BoundsXZ(data, x)).Where(b => b.HasValue).Select(b => b!.Value).ToList();
        if (strip.Count > 0)
        {
            float px0 = strip.Min(r => r.X0), px1 = strip.Max(r => r.X1), pz0 = strip.Min(r => r.Z0), pz1 = strip.Max(r => r.Z1);
            byte[]? list;
            try { list = data.GetFile($"bg/{s.Sibling}/collision/list.pcb")?.Data; } catch { list = null; }
            var terrain = LgbFile.ReadTiles(list)
                .Where(t => t.Min.X <= px1 && t.Max.X >= px0 && t.Min.Z <= pz1 && t.Max.Z >= pz0)
                .Select(t => $"bg/{s.Sibling}/collision/tr{t.Id:D4}.pcb").Where(p => data.FileExists(p))
                .Select(p => new LgbFile.Instance("terrain", 0, "", 1, 0, Vector3.Zero, Vector3.Zero, Vector3.One, "", p)).ToList();
            var ownMeshes = stripParts.Where(x => cityColl.ContainsKey(x.Asset))
                .Select(x => x with { Collision = cityColl[x.Asset].FirstOrDefault(y => Vector3.Distance(y.Pos, x.Pos) < Match).Collision ?? "" })
                .Where(x => x.Collision.Length > 0);
            foreach (var (c, h) in StripBoxes(data, terrain, needTerrain, ownMeshes, strip, px0, pz0, px1, pz1, src.Pos.Y))
            { props.Add(new PropDto { Path = "", Box = true, Pos = A(c), Rot = new float[3], Scale = A(h) }); tiles++; }
            log.Information($"[MapEdits] {s.Row}: promenade floor grafted from {terrain.Count} city terrain tile(s) (walkable surfaces only) inside {strip.Count} pier/bridge part extents");
        }

        // b276/b277 decks: the inn's cottage collision (its interior model's .pcb) misses much of the deck its exterior model
        // DRAWS. The missing floor is rebuilt as thin boxes whose tops sit on the drawn surface. b276 borrowed the city's
        // cottage collision instead; the inn builds its cottage ~2.9y off the city's centre, so that floor sat beside the
        // drawn steps (b277: drawn surface = the source of truth).
        int decks = 0;
        var deckBoxes = DeckBoxes(data, foot, x0, z0, x1, z1, src.Pos.Y);
        foreach (var a in anchors)
        {
            if (Vector3.Distance(a.Rot, src.Rot) > 1e-3f) continue;
            var off = a.Pos - src.Pos;
            foreach (var (c, h) in deckBoxes)
            { props.Add(new PropDto { Path = "", Box = true, Pos = A(c + off), Rot = new float[3], Scale = A(h) }); decks++; }
        }

        // b277 fifth cottage: the LAST cottage as it now stands (the furnished copy, the parts it kept, and its connector up
        // to the main pier's centreline) turned 180 degrees about the connector's junction on the pier: same junction,
        // deck to the open sea on the far side. Collision travels with it: the parts' own meshes, the deck boxes, the city
        // meshes of connector parts, and drawn-floor boxes for planks the city walks via terrain (none over open water).
        int turned = 0;
        if (s.MainPier.Length > 0)
        {
            var same = anchors.Where(a => Vector3.Distance(a.Rot, src.Rot) <= 1e-3f).ToList();
            var last = same.OrderBy(a => a.Pos.Z).Last();
            var offL = last.Pos - src.Pos;
            var pierParts = inn.Where(x => x.Type == 1 && x.Layer == anchorLayer && FileName(x.Asset).StartsWith(s.MainPier, StringComparison.Ordinal)).ToList();
            var pier = pierParts.Select(x => x.Pos.X).OrderBy(v => v).ToList();
            if (pier.Count == 0) log.Warning("[MapEdits] " + s.Row + ": main pier (" + s.MainPier + "*) not found, no turned cottage");
            else
            {
                // The pier models' ORIGIN runs along the pier's west edge (b278: their meshes extend 7.7y east of it), so the
                // junction pieces are found at the origin line, but the turn is about the pier's true centreline: the middle
                // of the pier models' drawn extent. (b277 turned about the origin line: the copied junction piece then lay
                // across the whole pier as an invisible wall, and landed on the original junction pieces.)
                float axisX = pier[pier.Count / 2];
                var pierSpans = pierParts.Select(x => BoundsXZ(data, x)).Where(b => b.HasValue).Select(b => b!.Value).ToList();
                var mids = pierSpans.Select(b => (b.X0 + b.X1) / 2).OrderBy(v => v).ToList();
                float centreX = mids.Count > 0 ? mids[mids.Count / 2] : axisX;
                int Nearest(Vector3 p) { int bi = 0; float bd = float.MaxValue; for (int k = 0; k < anchors.Count; k++) { float dd = Vector2.Distance(new(anchors[k].Pos.X, anchors[k].Pos.Z), new(p.X, p.Z)); if (dd < bd) { bd = dd; bi = k; } } return bi; }
                int li = anchors.IndexOf(last);
                // The connector = the parts standing within the drawn extent of the bridge that meets the pier (the junction
                // pieces on the pier's centreline), between the cottage and the pier.
                var cand = inn.Where(x => x.File == "bg" && (x.Type == 1 || x.Type == 6) && x.Layer == anchorLayer && !hidden.Contains(x.Id)
                    && !FileName(x.Asset).StartsWith(s.MainPier, StringComparison.Ordinal)
                    && x.Pos.X > x1 + offL.X && x.Pos.X <= axisX + 0.5f && Nearest(x.Pos) == li).ToList();
                var junction = cand.Where(x => MathF.Abs(x.Pos.X - axisX) < 1f).ToList();
                var spans = junction.Select(j => BoundsXZ(data, j)).Where(bb => bb.HasValue).Select(bb => bb!.Value).ToList();
                var connector = cand.Where(x => spans.Any(bb => x.Pos.X >= bb.X0 - 1 && x.Pos.X <= bb.X1 + 1 && x.Pos.Z >= bb.Z0 - 1 && x.Pos.Z <= bb.Z1 + 1)).ToList();
                float pz = junction.Count > 0 ? junction.Average(x => x.Pos.Z) : connector.Count > 0 ? connector.Average(x => x.Pos.Z) : last.Pos.Z;
                var pivot = new Vector3(centreX, 0, pz);
                Vector3 Turn(Vector3 p) => new(2 * pivot.X - p.X, p.Y, 2 * pivot.Z - p.Z);
                var copyLayers = copy.Select(x => x.Layer).ToHashSet();
                var kept = placeable.Where(x => Inside(x.Pos, offL) && !hidden.Contains(x.Id) && (x.Layer == anchorLayer || copyLayers.Contains(x.Layer))).ToList();
                string CityColl(LgbFile.Instance x) =>
                    x.Type == 1 && cityColl.TryGetValue(x.Asset, out var l) ? l.FirstOrDefault(y => Vector3.Distance(y.Pos, x.Pos) < Match).Collision ?? "" : "";
                void Add(string asset, Vector3 pos, Vector3 rot, Vector3 scale, string coll)
                {
                    props.Add(new PropDto { Path = asset, Pos = A(Turn(pos)), Rot = A(TurnEuler(rot)), Scale = A(scale), Coll = coll.Length > 0 ? coll : null });
                    turned++;
                }
                foreach (var x in copy) Add(x.Asset, x.Pos + offL, x.Rot, x.Scale, x.Type == 1 ? x.Collision : "");
                var bare = new List<LgbFile.Instance>();
                foreach (var x in kept.Concat(connector))
                {
                    var c = x.Collision.Length > 0 ? x.Collision : CityColl(x);
                    Add(x.Asset, x.Pos, x.Rot, x.Scale, c);
                    if (c.Length == 0 && x.Type == 1) bare.Add(x);
                }
                foreach (var (c, h) in deckBoxes)
                { props.Add(new PropDto { Path = "", Box = true, Pos = A(Turn(c + offL)), Rot = new float[3], Scale = A(h) }); decks++; }
                if (bare.Count > 0)
                {
                    float bx0 = bare.Min(x => x.Pos.X) - 12, bx1 = bare.Max(x => x.Pos.X) + 12, bz0 = bare.Min(x => x.Pos.Z) - 12, bz1 = bare.Max(x => x.Pos.Z) + 12;
                    foreach (var (c, h) in DeckBoxes(data, bare, bx0, bz0, bx1, bz1, src.Pos.Y))
                    { props.Add(new PropDto { Path = "", Box = true, Pos = A(Turn(c)), Rot = new float[3], Scale = A(h) }); decks++; }
                }
                foreach (var l in srcLights)
                    lightCopies.Add(new LightDto { Source = l.Id, Offset = A(offL), Yaw = MathF.PI, Pivot = A(pivot) });
                log.Information($"[MapEdits] {s.Row}: turned copy of the cottage at z {last.Pos.Z:F1} about the pier junction ({pivot.X:F2}, {pivot.Z:F2}): " +
                                $"{connector.Count} connector part(s), {bare.Count} plank(s) floored by drawn-surface boxes");
            }
        }

        string place = data.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>()?.GetRowOrDefault(s.Tt)?.PlaceName.ValueNullable?.Name.ExtractText() ?? "";
        string seg = FileName(s.Level);
        log.Information($"[MapEdits] {s.Row} '{place}': {targets} cottage(s) furnished ({props.Count - partColl - tiles - unbound - decks - turned} placed, {hides.Count - unbound} shell part(s) hidden), " +
                        $"{lightCopies.Count} light copies, {unbound} event object(s) unbound, {decks} deck floor box(es), {turned} part(s) in the turned cottage, pier collision {partColl} part mesh(es) + {tiles} promenade floor box(es)");
        return new DressingDto
        {
            Row = s.Row, Name = (place.Length > 0 ? place : seg) + " (" + s.Suffix + ")", Cutb = "", Quest = Quest,
            Bg = s.Level + "/level/" + seg, Tt = s.Tt, Hides = hides, Props = props, HidesFromCutb = false, Lights = lightCopies,
            ExactHides = true,   // b278: hides are derived exactly here; the live "level copy of a re-placed prop" scan must not run
        };
    }

    private const float DeckRes = 0.25f;        // floor raster cell (yalms)
    private const float DeckThick = 0.25f;      // box half-height below the floor surface

    // A part's collision mesh (.pcb) or its drawn model (.mdl, LOD0), as vertices + triangles in local space.
    private static (List<Vector3> Verts, List<(int A, int B, int C)> Tris)? Collision(IDataManager data, LgbFile.Instance part)
    {
        try { var m = PcbFile.Read(data.GetFile(part.Collision)?.Data); return m == null ? null : (m.Verts, m.Tris); } catch { return null; }
    }

    private static (List<Vector3> Verts, List<(int A, int B, int C)> Tris)? Drawn(IDataManager data, LgbFile.Instance part)
    {
        try
        {
            var f = data.GetFile<MdlFile>(part.Asset);
            if (f == null) return null;
            var model = new Lumina.Models.Models.Model(f, Lumina.Models.Models.Model.ModelLod.High);
            var verts = new List<Vector3>(); var tris = new List<(int, int, int)>();
            foreach (var mesh in model.Meshes)
            {
                int b = verts.Count;
                foreach (var v in mesh.Vertices) { var q = v.Position ?? default; verts.Add(new Vector3(q.X, q.Y, q.Z)); }
                var idx = mesh.Indices;
                for (int i = 0; i + 2 < idx.Length; i += 3) tris.Add((b + idx[i], b + idx[i + 1], b + idx[i + 2]));
            }
            return (verts, tris);
        }
        catch { return null; }
    }

    // Floor cells (top surface height per cell, NaN = none) of the parts' meshes within a band around the deck height.
    private static float[,] FloorRaster(IDataManager data, IEnumerable<LgbFile.Instance> parts, bool drawn, float x0, float z0, int nx, int nz, float deckY, float above)
    {
        var top = new float[nx, nz];
        for (int i = 0; i < nx; i++) for (int j = 0; j < nz; j++) top[i, j] = float.NaN;
        foreach (var part in parts)
        {
            var m = drawn ? Drawn(data, part) : Collision(data, part);
            if (m == null) continue;
            var w = PcbFile.World(part.Pos, part.Rot, part.Scale);
            var v = m.Value.Verts.ConvertAll(p => Vector3.Transform(p, w));
            foreach (var (ia, ib, ic) in m.Value.Tris)
            {
                if (ia >= v.Count || ib >= v.Count || ic >= v.Count) continue;
                Vector3 a = v[ia], b = v[ib], c = v[ic];
                var n = Vector3.Cross(b - a, c - a);
                float len = n.Length();
                if (len < 1e-9f || MathF.Abs(n.Y / len) <= 0.7f) continue;               // walkable surfaces only
                float my = (a.Y + b.Y + c.Y) / 3;
                if (my < deckY - 1.5f || my > deckY + above) continue;                   // the deck band (steps go down)
                float d = (b.Z - c.Z) * (a.X - c.X) + (c.X - b.X) * (a.Z - c.Z);
                if (MathF.Abs(d) < 1e-9f) continue;
                int i0 = Math.Max(0, (int)((MathF.Min(a.X, MathF.Min(b.X, c.X)) - x0) / DeckRes));
                int i1 = Math.Min(nx - 1, (int)((MathF.Max(a.X, MathF.Max(b.X, c.X)) - x0) / DeckRes));
                int j0 = Math.Max(0, (int)((MathF.Min(a.Z, MathF.Min(b.Z, c.Z)) - z0) / DeckRes));
                int j1 = Math.Min(nz - 1, (int)((MathF.Max(a.Z, MathF.Max(b.Z, c.Z)) - z0) / DeckRes));
                for (int i = i0; i <= i1; i++)
                    for (int j = j0; j <= j1; j++)
                    {
                        float X = x0 + (i + 0.5f) * DeckRes, Z = z0 + (j + 0.5f) * DeckRes;
                        float l1 = ((b.Z - c.Z) * (X - c.X) + (c.X - b.X) * (Z - c.Z)) / d;
                        float l2 = ((c.Z - a.Z) * (X - c.X) + (a.X - c.X) * (Z - c.Z)) / d;
                        if (l1 < -1e-4f || l2 < -1e-4f || 1 - l1 - l2 < -1e-4f) continue;
                        float y = l1 * a.Y + l2 * b.Y + (1 - l1 - l2) * c.Y;
                        if (float.IsNaN(top[i, j]) || y > top[i, j]) top[i, j] = y;
                    }
            }
        }
        return top;
    }

    // Floor the cottage DRAWS and its own collision does not offer, as boxes (centre, half extents): cells grouped by
    // height (cm), merged greedily into rectangles; grown one cell into the existing floor to close seams.
    private static List<(Vector3 Center, Vector3 Half)> DeckBoxes(IDataManager data, IEnumerable<LgbFile.Instance> own,
        float x0, float z0, float x1, float z1, float deckY)
    {
        int nx = (int)MathF.Ceiling((x1 - x0) / DeckRes), nz = (int)MathF.Ceiling((z1 - z0) / DeckRes);
        var parts = own.ToList();
        // drawn floor: deck level and the steps below it (higher drawn surfaces are railing caps, sills, the roof);
        // already walkable: anything the cottage's own collision offers up to 2y above the deck (built-in seats, bed base)
        var want = FloorRaster(data, parts, true, x0, z0, nx, nz, deckY, 0.5f);
        var have = FloorRaster(data, parts.Where(x => x.Collision.Length > 0), false, x0, z0, nx, nz, deckY, 2f);
        return Boxes(want, have, x0, z0, nx, nz);
    }

    // b280: the promenade. The city's pier floor lives in its TERRAIN tiles (the pier models' own meshes are only posts and
    // rails), and those tiles also carry invisible one-sided boundary walls (tr1323: 40y on the pier's east edge). Graft
    // only the terrain's walkable surfaces, only inside the promenade strip (the drawn extents of the pier/bridge parts),
    // as boxes at the terrain's own heights: the original walkable shape, without its walls. Where the city has no terrain
    // (the turned bridge over open water) the parts' drawn surface is used.
    private static List<(Vector3 Center, Vector3 Half)> StripBoxes(IDataManager data, IEnumerable<LgbFile.Instance> terrain,
        IEnumerable<LgbFile.Instance> drawnParts, IEnumerable<LgbFile.Instance> ownMeshes, List<(float X0, float Z0, float X1, float Z1)> strip,
        float x0, float z0, float x1, float z1, float deckY)
    {
        int nx = (int)MathF.Ceiling((x1 - x0) / DeckRes), nz = (int)MathF.Ceiling((z1 - z0) / DeckRes);
        var terr = FloorRaster(data, terrain, false, x0, z0, nx, nz, deckY, 0.5f);
        var drawn = FloorRaster(data, drawnParts, true, x0, z0, nx, nz, deckY, 0.5f);
        var have = FloorRaster(data, ownMeshes, false, x0, z0, nx, nz, deckY, 2f);
        var want = new float[nx, nz];
        for (int i = 0; i < nx; i++)
            for (int j = 0; j < nz; j++)
            {
                float X = x0 + (i + 0.5f) * DeckRes, Z = z0 + (j + 0.5f) * DeckRes;
                bool inStrip = false;
                foreach (var r in strip) if (X >= r.X0 && X <= r.X1 && Z >= r.Z0 && Z <= r.Z1) { inStrip = true; break; }
                want[i, j] = !inStrip ? float.NaN : !float.IsNaN(terr[i, j]) ? terr[i, j] : drawn[i, j];
            }
        return Boxes(want, have, x0, z0, nx, nz);
    }

    // Cells to floor = wanted and not already walkable, grown one cell into existing floor (seams); heights clustered;
    // greedy rectangles per level; each a thin box whose top is the level.
    private static List<(Vector3 Center, Vector3 Half)> Boxes(float[,] want, float[,] have, float x0, float z0, int nx, int nz)
    {
        var need = new bool[nx, nz];
        for (int i = 0; i < nx; i++)
            for (int j = 0; j < nz; j++)
                need[i, j] = !float.IsNaN(want[i, j]) && float.IsNaN(have[i, j]);
        var grown = (bool[,])need.Clone();
        for (int i = 0; i < nx; i++)
            for (int j = 0; j < nz; j++)
                if (!need[i, j] && !float.IsNaN(want[i, j]) && !float.IsNaN(have[i, j]) &&
                    ((i > 0 && need[i - 1, j]) || (i + 1 < nx && need[i + 1, j]) || (j > 0 && need[i, j - 1]) || (j + 1 < nz && need[i, j + 1])))
                    grown[i, j] = true;
        var boxes = new List<(Vector3, Vector3)>();
        var used = new bool[nx, nz];
        // Heights in cm, clustered: values chaining within 3 cm are one level (plank surfaces vary by a cm or two), and the
        // level's box top is its highest value, so nothing drawn sits above the floor by more than ~3 cm.
        var levels = new SortedSet<int>();
        for (int i = 0; i < nx; i++) for (int j = 0; j < nz; j++) if (grown[i, j]) levels.Add((int)MathF.Round(want[i, j] * 100));
        var level = new Dictionary<int, int>();
        var chain = new List<int>();
        void Close() { foreach (var c in chain) level[c] = chain[^1]; chain.Clear(); }
        foreach (var v in levels) { if (chain.Count > 0 && v - chain[^1] > 3) Close(); chain.Add(v); }
        Close();
        int H(int i, int j) => level[(int)MathF.Round(want[i, j] * 100)];
        for (int i = 0; i < nx; i++)
            for (int j = 0; j < nz; j++)
            {
                if (!grown[i, j] || used[i, j]) continue;
                int h = H(i, j), je = j, ie = i;
                while (je + 1 < nz && grown[i, je + 1] && !used[i, je + 1] && H(i, je + 1) == h) je++;
                while (ie + 1 < nx)
                {
                    bool ok = true;
                    for (int k = j; k <= je && ok; k++) ok = grown[ie + 1, k] && !used[ie + 1, k] && H(ie + 1, k) == h;
                    if (!ok) break;
                    ie++;
                }
                for (int q = i; q <= ie; q++) for (int k = j; k <= je; k++) used[q, k] = true;
                float topY = h / 100f;
                var half = new Vector3((ie - i + 1) * DeckRes / 2, DeckThick, (je - j + 1) * DeckRes / 2);
                var center = new Vector3(x0 + (i + ie + 1) * DeckRes / 2, topY - DeckThick, z0 + (j + je + 1) * DeckRes / 2);
                boxes.Add((center, half));
            }
        return boxes;
    }

    // A layout Euler (X then Y then Z) followed by a half turn about Y, as a layout Euler again. The two forms the levels
    // use (yaw only; (pi, b, pi) = yaw pi - b) are mapped exactly; anything else goes through the matrix.
    private static Vector3 TurnEuler(Vector3 e)
    {
        static bool Zero(float v) => MathF.Abs(v) < 1e-3f;
        static bool Pi(float v) => MathF.Abs(MathF.Abs(v) - MathF.PI) < 1e-3f;
        static float Wrap(float v) { while (v > MathF.PI) v -= 2 * MathF.PI; while (v < -MathF.PI) v += 2 * MathF.PI; return v; }
        if (Zero(e.X) && Zero(e.Z)) return new Vector3(0, Wrap(e.Y + MathF.PI), 0);
        if (Pi(e.X) && Pi(e.Z)) return new Vector3(0, Wrap(-e.Y), 0);
        var m = Matrix4x4.CreateRotationX(e.X) * Matrix4x4.CreateRotationY(e.Y) * Matrix4x4.CreateRotationZ(e.Z) * Matrix4x4.CreateRotationY(MathF.PI);
        return new Vector3(MathF.Atan2(m.M23, m.M33), MathF.Asin(Math.Clamp(-m.M13, -1f, 1f)), MathF.Atan2(m.M12, m.M11));
    }

    // World XZ bounds of a part's drawn model (its MdlFile bounding box through the part's transform).
    private static (float X0, float Z0, float X1, float Z1)? BoundsXZ(IDataManager data, LgbFile.Instance m)
    {
        MdlFile? f = null;
        try { f = data.GetFile<MdlFile>(m.Asset); } catch { }
        if (f == null) return null;
        var bb = f.ModelBoundingBoxes;
        var w = PcbFile.World(m.Pos, m.Rot, m.Scale);
        float x0 = float.MaxValue, z0 = float.MaxValue, x1 = float.MinValue, z1 = float.MinValue;
        for (int c = 0; c < 8; c++)
        {
            var p = Vector3.Transform(new Vector3((c & 1) != 0 ? bb.Max[0] : bb.Min[0], (c & 2) != 0 ? bb.Max[1] : bb.Min[1], (c & 4) != 0 ? bb.Max[2] : bb.Min[2]), w);
            x0 = MathF.Min(x0, p.X); x1 = MathF.Max(x1, p.X); z0 = MathF.Min(z0, p.Z); z1 = MathF.Max(z1, p.Z);
        }
        return (x0, z0, x1, z1);
    }

    private static float[] A(Vector3 v) => new[] { MathF.Round(v.X, 4), MathF.Round(v.Y, 4), MathF.Round(v.Z, 4) };
}
