using System.Reflection;
using HarmonyLib;
using KSA;

namespace HeadlessHarness.Harness;

public sealed partial class HeadlessSession
{
    internal static bool RunRulesKeepSettings => (_rulesRequest ?? RulesRequest.AllOff).KeepSettings;

    internal static bool RunRadiation => (_rulesRequest ?? RulesRequest.AllOff).Radiation;

    internal static bool RunLifeSupport => (_rulesRequest ?? RulesRequest.AllOff).LifeSupport;

    internal static bool RunRequireSignal => (_rulesRequest ?? RulesRequest.AllOff).RequireSignal;

    static partial void InstallControlPatches(Harmony harmony)
    {
        TestSupport.InitializeUpsetSeedFromEnvironment();

        // Vehicle.IsControllable is Authority == ControlAuthority.Full, and Vehicle.UpdateControl, the
        // input drain and the lockouts all read the virtual Authority, so the getter declared on
        // Vehicle is the gate. KittenEva overrides Authority, so an EVA keeps its own answer, and
        // TestSupport.ForceControllable refuses one.
        MethodInfo authority = AccessTools.DeclaredPropertyGetter(typeof(Vehicle), nameof(Vehicle.Authority))
            ?? throw Drift("Vehicle.Authority getter");
        harmony.Patch(authority,
            postfix: new HarmonyMethod(typeof(HeadlessSession), nameof(ForceControllablePostfix)));

        // Whether a burn change or a player command reaches a vehicle does not follow Authority but
        // CommandDelay.ReachOf, so a forced vehicle without a link would still refuse new burns.
        MethodInfo reachOf = AccessTools.Method(typeof(CommandDelay), nameof(CommandDelay.ReachOf), new[] { typeof(Vehicle), typeof(GameRules) })
            ?? throw Drift("CommandDelay.ReachOf(Vehicle, GameRules)");
        harmony.Patch(reachOf,
            postfix: new HarmonyMethod(typeof(HeadlessSession), nameof(ForceReachPostfix)));

        // Vehicle.RollUpset creates its Random on first use with no seed, so a radiation run never
        // repeats. The prefix places a seeded one first.
        MethodInfo rollUpset = AccessTools.Method(typeof(Vehicle), "RollUpset")
            ?? throw Drift("Vehicle.RollUpset");
        harmony.Patch(rollUpset,
            prefix: new HarmonyMethod(typeof(HeadlessSession), nameof(SeedUpsetPrefix)));
    }

    private static void ForceControllablePostfix(Vehicle __instance, ref ControlAuthority __result)
    {
        if (__result != ControlAuthority.Full && TestSupport.IsForcedControllable(__instance))
            __result = ControlAuthority.Full;
    }

    private static void ForceReachPostfix(Vehicle vehicle, ref CommandReach __result)
    {
        if (__result != CommandReach.OnBoard && TestSupport.IsForcedControllable(vehicle))
            __result = CommandReach.OnBoard;
    }

    private static void SeedUpsetPrefix(Vehicle __instance) => TestSupport.SeedUpsetRandom(__instance);
}
