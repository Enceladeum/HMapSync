using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using SceneObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;

namespace HMSync.World;

// ============================================================================
// VfxSpawner - plays game effect files (.avfx) as free-standing scene objects at a transform, and owns them until Clear().
//
// WORLD-LAYER PRIMITIVE (no HMS dependencies). The static effect recipe (as VFXEditor's static preview):
//   VfxObject.Create(path, "Client.System.Scheduler.Instance.VfxObject") -> write Position / Rotation / Scale on the
//   scene object, flag the transform dirty (Object +0x38 |= 2) -> VfxObject.Update(0, -1) starts it.
//   teardown: hide, CleanupRender, Dtor(1) - the BgSpawner / LightCloner ladder - BEFORE the zone unloads.
// Night copies are shown or hidden with DrawObject.IsVisible (as the plugin's Hide VFX). Framework thread only.
// b348: the locomotive headlamps (a housing stand lamp's beam cone and flare).
// ============================================================================
public sealed unsafe class VfxSpawner : IDisposable
{
    private const string Pool = "Client.System.Scheduler.Instance.VfxObject";
    private readonly IPluginLog log;
    private readonly List<nint> fx = new();
    private readonly List<nint> night = new();
    private bool? nightShown;

    public int Count => fx.Count;
    public int NightCount => night.Count;

    public VfxSpawner(IPluginLog log) { this.log = log; }

    /// <summary>Play <paramref name="path"/> at the transform. False if the engine refused it.</summary>
    public bool Spawn(string path, Vector3 pos, Quaternion rot, Vector3 scale, bool nightOnly)
    {
        VfxObject* v;
        try { v = VfxObject.Create(path, Pool); }
        catch (Exception ex) { log.Warning("[VfxSpawner] Create threw for " + path + ": " + ex.Message); return false; }
        if (v == null) { log.Warning("[VfxSpawner] Create returned null for " + path); return false; }
        try
        {
            var o = (SceneObject*)v;
            o->Position = pos;
            o->Rotation = rot;
            o->Scale = scale;
            *((byte*)v + 0x38) |= 2;   // transform dirty
            v->Update(0f, -1);
            ((DrawObject*)v)->IsVisible = !nightOnly || nightShown == true;
        }
        catch (Exception ex) { log.Warning("[VfxSpawner] start threw for " + path + ": " + ex.Message); }
        fx.Add((nint)v);
        if (nightOnly) night.Add((nint)v);
        return true;
    }

    /// <summary>Show or hide the night-only effects. Re-asserted when <paramref name="force"/>.</summary>
    public void SetNight(bool on, bool force = false)
    {
        if (night.Count == 0 || (!force && nightShown == on)) return;
        foreach (var p in night) ((DrawObject*)p)->IsVisible = on;
        if (nightShown != on) log.Information("[VfxSpawner] " + night.Count + " night effect(s) " + (on ? "on" : "off"));
        nightShown = on;
    }

    public void Clear()
    {
        if (fx.Count == 0) return;
        foreach (var p in fx)
        {
            try
            {
                var d = (DrawObject*)p;
                d->IsVisible = false;
                d->CleanupRender();
                ((SceneObject*)p)->Dtor(1);
            }
            catch (Exception ex) { log.Warning("[VfxSpawner] teardown threw: " + ex.Message); }
        }
        log.Information("[VfxSpawner] cleared " + fx.Count + " effect(s)");
        fx.Clear();
        night.Clear();
        nightShown = null;
    }

    public void Dispose() => Clear();
}
