using Brutal.Numerics;
using HeadlessHarness.Core;
using HeadlessHarness.Harness;
using KSA;

namespace HeadlessHarness.SelfTests;

// HeadlessTerrain.DisableModifiers on the home body: the modifier count drops by the modifiers it
// turned off, and on dispose the count and every sampled height come back bit for bit. It turns off
// the beach profile when the home body has one, else its first modifier. Opt-in.
public sealed class TerrainToggleTest : IHarnessTest
{
    private const int Samples = 2048;

    public string Name => "terrain-toggle";

    public bool OptIn => true;

    public int Run(HeadlessSession session)
    {
        HarnessChecks t = new(Name);
        if (session.System.HomeBody is not Celestial home || home.BodyTemplate?.TerrainReference is not TerrainReference terrain
            || terrain.TerrainModifiers.Count == 0)
        {
            t.Skip("the home body has no terrain modifier");
            return t.Finish();
        }
        if (!HeadlessTerrain.HasCpuModifiers(home))
        {
            t.Skip($"{home.Id} has no CPU modifier data in this run ({HeadlessTerrain.BareTerrainEnvVar} or a load warning)");
            return t.Finish();
        }

        string name = terrain.TerrainModifiers.Exists(m => m.Type == ProceduralModifiersRenderData.ModifierType.BeachProfile)
            ? nameof(ProceduralModifiersRenderData.ModifierType.BeachProfile)
            : terrain.TerrainModifiers[0].Key;
        int matching = terrain.TerrainModifiers.Count(m =>
            m.Key == name || m.Type.ToString().Equals(name, StringComparison.OrdinalIgnoreCase));
        double3[] directions = TerrainSampling.Fibonacci(Samples);
        double[] before = directions.Select(d => home.GetTerrainHeightFromDirCcf(d)).ToArray();
        int countBefore = home.TerrainModifiersRenderData!.NumModifiers;

        int changedHeights;
        using (HeadlessTerrain.DisableModifiers(home, name))
        {
            int countOff = home.TerrainModifiersRenderData!.NumModifiers;
            t.Check($"'{name}' off: {countBefore} -> {countOff} modifiers", countOff == countBefore - matching);
            changedHeights = directions.Where((d, i) => home.GetTerrainHeightFromDirCcf(d) != before[i]).Count();
            t.Info($"'{name}' off changes {changedHeights} of {Samples} sampled heights.");
        }

        t.Check("dispose gives the modifier count back", home.TerrainModifiersRenderData!.NumModifiers == countBefore);
        int differ = directions.Where((d, i) => BitConverter.DoubleToInt64Bits(home.GetTerrainHeightFromDirCcf(d)) !=
                                                BitConverter.DoubleToInt64Bits(before[i])).Count();
        t.Check("dispose gives every sampled height back bit for bit", differ == 0, $"{differ} differ");
        t.Check("the run's terrain state is intact", HeadlessTerrain.CheckRunState() == null, HeadlessTerrain.CheckRunState());
        return t.Finish();
    }
}

// HeadlessTerrain.UpdateApproxAltitudes on the home body against a dense sample of terrain heights:
// the game's approximate range must reach within 25 m of the sampled lowest and highest point.
// Opt-in, because the dense sample takes some seconds.
public sealed class TerrainApproxTest : IHarnessTest
{
    private const int Samples = 65536;
    private const double ToleranceM = 25.0;

    public string Name => "terrain-approx";

    public bool OptIn => true;

    public int Run(HeadlessSession session)
    {
        HarnessChecks t = new(Name);
        if (session.System.HomeBody is not Celestial home || !home.HasTerrainHeightmap)
        {
            t.Skip("the home body has no terrain heightmap");
            return t.Finish();
        }

        (double min, double max) = HeadlessTerrain.UpdateApproxAltitudes(home);
        double3[] directions = TerrainSampling.Fibonacci(Samples);
        double[] heights = new double[Samples];
        Parallel.For(0, Samples, i => heights[i] = home.GetTerrainHeightFromDirCcf(directions[i]));
        double sampledMin = heights.Min(), sampledMax = heights.Max();
        t.Info($"{home.Id}: approximate {min:F1} m to {max:F1} m, dense sample of {Samples} gives {sampledMin:F1} m to {sampledMax:F1} m.");
        t.Check("approximate range is ordered", min < max);
        t.Check($"approximate max within {ToleranceM} m of the sampled max or above it", max >= sampledMax - ToleranceM);
        t.Check($"approximate min within {ToleranceM} m of the sampled min or below it", min <= sampledMin + ToleranceM);
        return t.Finish();
    }
}

internal static class TerrainSampling
{
    // Unit directions spread evenly over the sphere (a Fibonacci lattice), in the body frame (CCF).
    public static double3[] Fibonacci(int count)
    {
        double3[] directions = new double3[count];
        double golden = Math.PI * (3.0 - Math.Sqrt(5.0));
        for (int i = 0; i < count; i++)
        {
            double z = 1.0 - (2.0 * i + 1.0) / count;
            double r = Math.Sqrt(1.0 - z * z);
            double phi = golden * i;
            directions[i] = new double3(r * Math.Cos(phi), r * Math.Sin(phi), z);
        }
        return directions;
    }
}
