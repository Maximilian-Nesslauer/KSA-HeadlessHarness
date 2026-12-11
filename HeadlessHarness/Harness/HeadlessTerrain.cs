using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Brutal.Numerics;
using HarmonyLib;
using HeadlessHarness.Core;
using KSA;

namespace HeadlessHarness.Harness;

// The procedural terrain modifiers of the bodies (craters, noise, erosion, tiling detail and the
// flat decals of the launch sites), evaluated on the CPU without a renderer.
//
// CelestialTerrain.GetTerrainHeight applies the modifiers only for
// i < CelestialTerrain.ModifiersRenderData.NumModifiers, and only CelestialTerrain.SetupModifierRenderData
// makes that object (from Universe.SetupRenderData, and from Vehicle.GetSituationState when it is
// null). It calls the constructor ProceduralModifiersRenderData(Renderer, TerrainReference), which
// makes the Vulkan texture of the curve table (CreateCurveLut), so without a renderer the property
// stays null and every terrain height is the bare heightmap. The pad pose of
// ConstraintSim.ResolveLaunchPads, the terrain colliders and Vehicle.GetInitialKinematicStateForLocation
// then use the wrong ground.
//
// The CPU path reads only NumModifiers, ModifierCurveData and LutTextureSize of that object
// (CelestialTerrain.GetTerrainHeight, and the Evaluate methods of the modifiers through
// ProceduralModifiersRenderData.EvaluateLutGrad); the readers of the textures and image views are
// all renderers. The game has a CPU-only constructor for this, the internal
// ProceduralModifiersRenderData(TerrainReference), which fills the curve table through
// SetupCelestialTerrainMods without a texture or an upload, and each body with a TerrainReference
// gets an object made by it. SetupModifierRenderData also calls CelestialTerrain.UpdateApproxTerrainAltitudes,
// which this leaves out: only the ground clutter reads MinTerrainHeightApprox and MaxTerrainHeightApprox,
// and clutter needs the renderer. The runner keeps this state between tests, and
// ProceduralModifiersRenderData.Dispose is skipped for these objects, because they hold no GPU
// resource for StaticCelestial.Dispose to free.
public static partial class HeadlessTerrain
{
    // "1" (or "true") keeps the bare heightmap: no body gets the CPU modifier data. Unset, blank, "0"
    // or "false" gives every body its modifiers. Anything else is an infrastructure failure.
    public const string BareTerrainEnvVar = "KSA_HEADLESS_BARE_TERRAIN";

    // The test thread installs and releases between solver steps, but the Dispose prefix runs on
    // whichever thread disposes a body, so the shared state is locked.
    private static readonly object Gate = new();

    // The objects made here, which ProceduralModifiersRenderData.Dispose must not touch.
    private static readonly ConditionalWeakTable<ProceduralModifiersRenderData, object> Made = new();
    private static readonly object MadeMark = new();

    // The bodies that hold an object made here, with that object.
    private static readonly Dictionary<Celestial, ProceduralModifiersRenderData> Installed = new(ReferenceEqualityComparer.Instance);

    // The bodies that got the data when the system loaded, which the runner gives it back to after
    // a test that released it.
    private static readonly List<Celestial> RunBodies = new();

    // The bodies whose terrain height threw with the data at the system load.
    private static readonly HashSet<Celestial> LeftBare = new(ReferenceEqualityComparer.Instance);

    private static MethodInfo? _setter;
    private static ConstructorInfo? _cpuConstructor;

    private static bool? _enabled;

    private static CelestialSystem? _system;

    // True when the run gives the bodies their terrain modifiers (the default), false when
    // KSA_HEADLESS_BARE_TERRAIN keeps the bare heightmap.
    public static bool Enabled => _enabled ??= !ParseSwitch(Environment.GetEnvironmentVariable(BareTerrainEnvVar));

    // True when the body holds the CPU modifier data of this class.
    public static bool HasCpuModifiers(Celestial body)
    {
        lock (Gate)
            return Installed.TryGetValue(body, out ProceduralModifiersRenderData? data) && ReferenceEquals(body.TerrainModifiersRenderData, data);
    }

    // Gives the body the CPU part of its terrain modifier data when it has none, and says what it
    // did. A body that already holds modifier data keeps it. Throws MissingMemberException when a
    // game member it needs is gone.
    public static string Install(Celestial body)
    {
        if (body.TerrainModifiersRenderData != null)
            return $"{body.Id} already has its modifier data ({body.TerrainModifiersRenderData.NumModifiers} modifiers), kept as it is";
        if (body.BodyTemplate?.TerrainReference is not TerrainReference terrain)
            return $"{body.Id} has no terrain reference, so it has no terrain modifier";
        BindMembers();

        var data = (ProceduralModifiersRenderData)_cpuConstructor!.Invoke(new object[] { terrain });
        lock (Gate)
        {
            Made.AddOrUpdate(data, MadeMark);
            _setter!.Invoke(body.Terrain, new object?[] { data });
            Installed[body] = data;
        }
        return $"{body.Id}: {data.NumModifiers} modifiers, curve table {data.LutTextureSize.X} x {data.LutTextureSize.Y}";
    }

    // Puts the null back on a body that holds the data of Install. Returns false when it held none.
    public static bool Release(Celestial body)
    {
        lock (Gate)
        {
            if (!Installed.Remove(body, out ProceduralModifiersRenderData? data))
                return false;
            if (!ReferenceEquals(body.TerrainModifiersRenderData, data))
                return false;
            _setter!.Invoke(body.Terrain, new object?[] { null });
            return true;
        }
    }

    // Takes the data of Install off every body. The runner calls it at the end of the run.
    public static int ReleaseAll()
    {
        List<Celestial> bodies;
        lock (Gate)
            bodies = new List<Celestial>(Installed.Keys);
        int released = 0;
        foreach (Celestial body in bodies)
        {
            if (Release(body))
                released++;
        }
        return released;
    }

    // Called when Universe.LoadSystem made the bodies. Gives every body with a TerrainReference its
    // modifier data unless the run keeps the bare heightmap. That is every body the game can give the
    // data to: Universe.SetupRenderData covers the billboarded ones, and Vehicle.GetSituationState any
    // body a vehicle starts landed on. A body whose terrain height throws with the data is left bare,
    // with a warning, so that one broken modifier does not stop every test that never touches it.
    // Universe.OnLoaded can run again for the same system (a test may call it directly), and its
    // bodies then still hold their data, so only a new system starts the bookkeeping over.
    internal static void OnSystemLoaded(CelestialSystem? system)
    {
        lock (Gate)
        {
            if (system != null && ReferenceEquals(system, _system))
            {
                int held = RunBodies.Count(b => Installed.TryGetValue(b, out ProceduralModifiersRenderData? d) && ReferenceEquals(b.TerrainModifiersRenderData, d));
                HarnessLog.Line($"[bringup] terrain modifiers: system '{system.Id}' loaded again, the run's state is kept " +
                                $"({held} of {RunBodies.Count} bod{(RunBodies.Count == 1 ? "y holds" : "ies hold")} the CPU data).");
                return;
            }
            _system = system;
            Installed.Clear();
            RunBodies.Clear();
            LeftBare.Clear();
        }
        if (system == null)
            return;
        ApplyRunModifierSwitch(system);
        if (!Enabled)
        {
            HarnessLog.Line($"[bringup] terrain modifiers: off ({BareTerrainEnvVar}), every terrain height is the bare heightmap.");
            return;
        }

        List<string> made = new();
        for (int i = 0; i < system.Count; i++)
        {
            if (system.GetIndex(i) is not Celestial body || body.TerrainModifiersRenderData != null
                || body.BodyTemplate?.TerrainReference == null)
                continue;
            string how = Install(body);
            try
            {
                // A sample runs only the modifiers whose biomes cover the point, and a decal only near
                // its centre, so this finds a modifier that throws at one of these points, not every
                // one that could throw somewhere.
                body.GetTerrainHeightFromDirCcf(double3.UnitX);
                foreach (ModifierReference modifier in body.BodyTemplate.TerrainReference.TerrainModifiers)
                {
                    if (modifier is DecalModifierReference { Location: not null } decal)
                        body.GetTerrainHeightFromDirCcf(decal.Location.ForwardCcf);
                }
            }
            catch (Exception e)
            {
                Release(body);
                lock (Gate)
                    LeftBare.Add(body);
                HarnessLog.Line($"[bringup] WARNING: the terrain height of '{body.Id}' throws with its modifiers, so it keeps the bare heightmap:\n{e}");
                continue;
            }
            lock (Gate)
                RunBodies.Add(body);
            made.Add(how);
        }
        HarnessLog.Line($"[bringup] terrain modifiers: evaluated on the CPU for {made.Count} bod{(made.Count == 1 ? "y" : "ies")}" +
                        (made.Count > 0 ? $" ({string.Join("; ", made)})" : "") + $". {BareTerrainEnvVar}=1 keeps the bare heightmap.");
    }

    // Puts the run's terrain state back after a test: a body that had the data at the system load
    // gets it again when a test released it, and with the bare heightmap a body a test gave the data
    // loses it again. Returns true when something was put back.
    internal static bool RestoreRunState(string after)
    {
        int switched = RestoreRunEnabled();
        if (switched > 0)
            HarnessLog.Line($"[harness] {after} left {switched} terrain modifier switch(es) changed; put them back.");
        List<Celestial> restore = new();
        List<Celestial> remove = new();
        lock (Gate)
        {
            foreach (Celestial body in RunBodies)
            {
                if (body.TerrainModifiersRenderData == null)
                    restore.Add(body);
            }
            if (!Enabled)
                remove.AddRange(Installed.Keys);
        }
        foreach (Celestial body in restore)
        {
            Install(body);
            HarnessLog.Line($"[harness] {after} left '{body.Id}' without its terrain modifier data; made it again.");
        }
        foreach (Celestial body in remove)
        {
            if (Release(body))
                HarnessLog.Line($"[harness] {after} left the CPU terrain modifier data on '{body.Id}' in a bare terrain run; released it.");
        }
        string? error = CheckRunState();
        if (error != null)
            throw new InvalidOperationException($"[HeadlessHarness] after {after} the terrain modifier data is not the run's: {error}");
        return switched > 0 || restore.Count > 0 || remove.Count > 0;
    }

    // Null when every body of the loaded system is as the run setting has it: with the modifiers on,
    // each body with a TerrainReference (except one the load left bare) holds the CPU data of this
    // class and is tracked as a run body; with the bare heightmap no body holds it. An object of this
    // class on a body that the bookkeeping does not know is an error either way.
    public static string? CheckRunState()
    {
        CelestialSystem? system = Universe.CurrentSystem;
        if (system == null)
            return null;
        List<string> wrong = new();
        lock (Gate)
        {
            for (int i = 0; i < system.Count; i++)
            {
                if (system.GetIndex(i) is not Celestial body || body.BodyTemplate?.TerrainReference == null)
                    continue;
                ProceduralModifiersRenderData? data = body.TerrainModifiersRenderData;
                bool ours = data != null && Made.TryGetValue(data, out _);
                bool tracked = ours && Installed.TryGetValue(body, out ProceduralModifiersRenderData? known) && ReferenceEquals(known, data);
                if (ours && !tracked)
                    wrong.Add($"{body.Id} holds CPU data that is not tracked");
                else if (Enabled && !LeftBare.Contains(body) && (!tracked || !RunBodies.Contains(body)))
                    wrong.Add($"{body.Id} has {(data == null ? "no modifier data" : tracked ? "CPU data but is not a run body" : "modifier data of another source")}");
                else if (!Enabled && ours)
                    wrong.Add($"{body.Id} holds CPU data in a bare terrain run");
            }
        }
        return wrong.Count == 0 ? null : string.Join("; ", wrong);
    }

    // The prefix on ProceduralModifiersRenderData.Dispose: the objects made here have no curve
    // texture, image view or renderer, so the stock method would throw on them.
    internal static bool DisposeUnlessCpuOnly(ProceduralModifiersRenderData __instance) => !Made.TryGetValue(__instance, out _);

    internal static void InstallPatches(Harmony harmony)
    {
        harmony.Patch(
            AccessTools.Method(typeof(ProceduralModifiersRenderData), nameof(ProceduralModifiersRenderData.Dispose))
                ?? throw new MissingMethodException("ProceduralModifiersRenderData.Dispose not found - game version may have changed."),
            prefix: new HarmonyMethod(typeof(HeadlessTerrain), nameof(DisposeUnlessCpuOnly)));
    }

    // Reads the switch before the long content load, so a typo fails at once.
    internal static void ReadSwitch() => _ = Enabled;

    internal static bool ParseSwitch(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        switch (value.Trim().ToLowerInvariant())
        {
            case "1":
            case "true":
                return true;
            case "0":
            case "false":
                return false;
            default:
                throw new InvalidOperationException(
                    $"[HeadlessHarness] {BareTerrainEnvVar}='{value}' is not 1, true, 0 or false.");
        }
    }

    // The private setter of CelestialTerrain.ModifiersRenderData and the internal CPU-only
    // constructor ProceduralModifiersRenderData(TerrainReference).
    private static void BindMembers()
    {
        if (_setter != null)
            return;
        MethodInfo? setter = typeof(CelestialTerrain).GetProperty(nameof(CelestialTerrain.ModifiersRenderData))?.GetSetMethod(nonPublic: true);
        ConstructorInfo? constructor = AccessTools.Constructor(typeof(ProceduralModifiersRenderData), new[] { typeof(TerrainReference) });
        if (setter == null || constructor == null)
            throw new MissingMemberException(
                "CelestialTerrain.ModifiersRenderData (private setter) or ProceduralModifiersRenderData(TerrainReference) " +
                $"not found - game version may have changed. {BareTerrainEnvVar}=1 runs without the terrain modifiers.");
        _cpuConstructor = constructor;
        _setter = setter;
    }
}
