using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using HeadlessHarness.Core;
using KSA;

namespace HeadlessHarness.Harness;

// Switches single terrain modifiers off, for a height survey with and without a modifier (for
// example the beach profile near a launch site), and computes the approximate terrain altitude
// range that the game computes with a renderer.
//
// A modifier counts only while ModifierReference.Enabled is set: TerrainReference.ProcessModifiers
// rebuilds TerrainModifiers from the enabled ones, and the CPU-only ProceduralModifiersRenderData
// takes its count and curve table from that list when it is made. So a switch sets Enabled, runs
// ProcessModifiers and makes the body's CPU data again. The TerrainReference is content shared by
// every body that names it, so a switch changes all of them, and a scope sets the values back.
public static partial class HeadlessTerrain
{
    // Comma-separated modifier types (ProceduralModifiersRenderData.ModifierType, for example
    // BeachProfile) or modifier keys that are off for the whole run. A name that matches no modifier
    // of the loaded system is an infrastructure failure, so a typo does not go unnoticed.
    public const string TerrainOffEnvVar = "KSA_HEADLESS_TERRAIN_OFF";

    private static MethodInfo? _updateApproxAltitudes;

    // ModifierReference.Enabled of every modifier of the run's terrains as the run set them (after
    // KSA_HEADLESS_TERRAIN_OFF), so the runner can undo a switch a test left on.
    private static readonly Dictionary<ModifierReference, bool> RunEnabled = new(ReferenceEqualityComparer.Instance);

    // Turns off every modifier of the body's TerrainReference whose type or key is named, until the
    // scope is disposed. The body (and every other body that shares the TerrainReference and holds
    // CPU data of this class) gets its data made again on both ends. Throws ArgumentException when a
    // name matches no modifier of this body.
    public static IDisposable DisableModifiers(Celestial body, params string[] typesOrKeys)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (body.BodyTemplate?.TerrainReference is not TerrainReference terrain)
            throw new ArgumentException($"'{body.Id}' has no terrain reference, so it has no terrain modifier.", nameof(body));
        List<(ModifierReference Modifier, bool Enabled)> changed = new();
        foreach (string name in typesOrKeys)
        {
            List<ModifierReference> matches = Match(terrain, name);
            if (matches.Count == 0)
                throw new ArgumentException($"'{name}' names no terrain modifier of '{body.Id}'.", nameof(typesOrKeys));
            foreach (ModifierReference modifier in matches)
            {
                if (modifier.Enabled && !changed.Exists(c => ReferenceEquals(c.Modifier, modifier)))
                    changed.Add((modifier, true));
            }
        }
        foreach ((ModifierReference modifier, _) in changed)
            modifier.Enabled = false;
        try
        {
            Rebuild(terrain);
        }
        catch
        {
            foreach ((ModifierReference modifier, bool enabled) in changed)
                modifier.Enabled = enabled;
            Rebuild(terrain);
            throw;
        }
        return new ModifierScope(terrain, changed);
    }

    // The approximate lowest and highest terrain altitude of the body, as
    // CelestialTerrain.UpdateApproxTerrainAltitudes computes them when the game makes the modifier
    // data with a renderer (a Fibonacci sphere of samples, then a refining search near the extremes).
    // The bring-up leaves this out, because only the ground clutter reads the result; call it when
    // a test needs CelestialTerrain.MinTerrainHeightApprox or MaxTerrainHeightApprox.
    public static (double Min, double Max) UpdateApproxAltitudes(Celestial body)
    {
        ArgumentNullException.ThrowIfNull(body);
        _updateApproxAltitudes ??= AccessTools.Method(typeof(CelestialTerrain), "UpdateApproxTerrainAltitudes", Type.EmptyTypes)
            ?? throw new MissingMethodException("CelestialTerrain.UpdateApproxTerrainAltitudes not found - game version may have changed.");
        _updateApproxAltitudes.Invoke(body.Terrain, null);
        return (body.Terrain.MinTerrainHeightApprox, body.Terrain.MaxTerrainHeightApprox);
    }

    // Applies KSA_HEADLESS_TERRAIN_OFF to the content of the loaded system, before any body gets its
    // CPU data.
    private static void ApplyRunModifierSwitch(CelestialSystem system)
    {
        HashSet<TerrainReference> terrains = new(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < system.Count; i++)
        {
            if (system.GetIndex(i) is Celestial { BodyTemplate.TerrainReference: TerrainReference terrain })
                terrains.Add(terrain);
        }
        string? value = Environment.GetEnvironmentVariable(TerrainOffEnvVar);
        if (string.IsNullOrWhiteSpace(value))
        {
            CaptureRunEnabled(terrains);
            return;
        }
        List<string> off = new();
        foreach (string name in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int found = 0;
            foreach (TerrainReference terrain in terrains)
            {
                foreach (ModifierReference modifier in Match(terrain, name))
                {
                    modifier.Enabled = false;
                    found++;
                }
            }
            if (found == 0)
                throw new InvalidOperationException(
                    $"[HeadlessHarness] {TerrainOffEnvVar} names '{name}', which is no terrain modifier type or key of system '{system.Id}'.");
            off.Add($"{name} ({found})");
        }
        foreach (TerrainReference terrain in terrains)
            terrain.ProcessModifiers();
        CaptureRunEnabled(terrains);
        HarnessLog.Line($"[bringup] terrain modifiers off for the run ({TerrainOffEnvVar}): {string.Join(", ", off)}.");
    }

    private static void CaptureRunEnabled(IEnumerable<TerrainReference> terrains)
    {
        lock (Gate)
        {
            RunEnabled.Clear();
            foreach (TerrainReference terrain in terrains)
            {
                foreach (ModifierReference modifier in terrain.ProceduralModifiers.Modifiers)
                    RunEnabled[modifier] = modifier.Enabled;
            }
        }
    }

    // Puts every modifier switch back to the run's value and makes the data of the affected bodies
    // again. Returns the number of modifiers it switched back.
    private static int RestoreRunEnabled()
    {
        HashSet<TerrainReference> touched = new(ReferenceEqualityComparer.Instance);
        int restored = 0;
        CelestialSystem? system = Universe.CurrentSystem;
        if (system == null)
            return 0;
        lock (Gate)
        {
            for (int i = 0; i < system.Count; i++)
            {
                if (system.GetIndex(i) is not Celestial { BodyTemplate.TerrainReference: TerrainReference terrain })
                    continue;
                foreach (ModifierReference modifier in terrain.ProceduralModifiers.Modifiers)
                {
                    if (RunEnabled.TryGetValue(modifier, out bool enabled) && modifier.Enabled != enabled)
                    {
                        modifier.Enabled = enabled;
                        touched.Add(terrain);
                        restored++;
                    }
                }
            }
        }
        foreach (TerrainReference terrain in touched)
            Rebuild(terrain);
        return restored;
    }

    // A modifier matches by type name (case-insensitive, never a number) or by its key.
    private static List<ModifierReference> Match(TerrainReference terrain, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("A terrain modifier name is empty.", nameof(name));
        string? typeName = Array.Find(Enum.GetNames<ProceduralModifiersRenderData.ModifierType>(),
            n => n != nameof(ProceduralModifiersRenderData.ModifierType.Num) && string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
        bool isType = typeName != null;
        ProceduralModifiersRenderData.ModifierType type = isType
            ? Enum.Parse<ProceduralModifiersRenderData.ModifierType>(typeName!)
            : default;
        List<ModifierReference> matches = new();
        foreach (ModifierReference modifier in terrain.ProceduralModifiers.Modifiers)
        {
            if ((isType && modifier.Type == type) || string.Equals(modifier.Key, name, StringComparison.Ordinal))
                matches.Add(modifier);
        }
        return matches;
    }

    // Rebuilds the enabled list and makes the CPU data again on every body of the loaded system that
    // shares this TerrainReference and holds data of this class.
    private static void Rebuild(TerrainReference terrain)
    {
        terrain.ProcessModifiers();
        CelestialSystem? system = Universe.CurrentSystem;
        if (system == null)
            return;
        for (int i = 0; i < system.Count; i++)
        {
            if (system.GetIndex(i) is not Celestial body || !ReferenceEquals(body.BodyTemplate?.TerrainReference, terrain)
                || !HasCpuModifiers(body))
                continue;
            Release(body);
            Install(body);
        }
    }

    private sealed class ModifierScope : IDisposable
    {
        private readonly TerrainReference _terrain;
        private List<(ModifierReference Modifier, bool Enabled)>? _changed;

        public ModifierScope(TerrainReference terrain, List<(ModifierReference Modifier, bool Enabled)> changed)
        {
            _terrain = terrain;
            _changed = changed;
        }

        public void Dispose()
        {
            List<(ModifierReference Modifier, bool Enabled)>? changed = _changed;
            if (changed == null)
                return;
            _changed = null;
            foreach ((ModifierReference modifier, bool enabled) in changed)
                modifier.Enabled = enabled;
            Rebuild(_terrain);
        }
    }
}
