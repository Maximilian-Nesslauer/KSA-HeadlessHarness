using HeadlessHarness.Core;
using HeadlessHarness.Harness;
using KSA;

namespace HeadlessHarness.SelfTests;

// The comms rules under the Require Signal rule, on a probe far beyond the range of the home body's
// ground stations. Without a link it has NoSignal authority (Vehicle.ComputeAuthority), and
// CommsRules.SasHoldsWithoutSignal decides whether it keeps its Auto attitude
// (Vehicle.HoldWithoutSignal). A range scale large enough, with the line of sight check off, gives the probe a link. Each scope
// puts the rules back. Opt-in, because the harness runs with the rule off by default.
public sealed class CommsRulesTest : IHarnessTest
{
    private const double ProbeAltitudeM = 800_000_000.0;
    // One step gathers the links, the next shows them, the third computes the authority from them, and
    // the fourth applies what Vehicle.HoldWithoutSignal queued.
    private const int Steps = 4;

    public string Name => "comms-rules";

    public bool OptIn => true;

    public int Run(HeadlessSession session)
    {
        CelestialSystem system = session.System;
        HashSet<string> preexisting = TestSupport.CollectVehicleIds(system);
        SimDriver driver = session.CreateDriver();
        CommsRules before = Universe.Rules.Comms;
        HarnessChecks t = new(Name);
        CheckTokens(t);
        try
        {
            using (TestSupport.UseRules(requireSignal: true))
            {
                Vehicle? probe = ControlTestVehicles.Spawn(Name, system, "HarnessCommsProbe", ProbeAltitudeM, ControlTestVehicles.ProbeCorePart);
                if (probe == null)
                {
                    t.Skip("no probe core part or home body");
                    return t.Finish();
                }

                probe.FlightComputer.AttitudeMode = FlightComputerAttitudeMode.Auto;
                using (TestSupport.UseCommsRules(CommsRulesLibrary.NewGame))
                {
                    driver.Step(1.0, Steps);
                    t.Check("default rules, no link: no signal, SAS holds",
                        TestSupport.GetAuthority(probe) == ControlAuthority.NoSignal &&
                        probe.FlightComputer.AttitudeMode == FlightComputerAttitudeMode.Auto);
                    CommsSignal explained = TestSupport.ExplainSignal(probe);
                    t.Info($"no link: status {explained.Status}, hops {explained.Hops}, station {explained.Station?.Key ?? "none"}, occluder {explained.Occluder?.Id ?? "none"}");
                }

                using (TestSupport.UseCommsRules(CommsRulesLibrary.NewGame with { SasHoldsWithoutSignal = false }))
                {
                    driver.Step(1.0, Steps);
                    t.Check("SAS hold off: no signal, SAS lets go",
                        TestSupport.GetAuthority(probe) == ControlAuthority.NoSignal &&
                        probe.FlightComputer.AttitudeMode == FlightComputerAttitudeMode.Manual);
                }

                using (TestSupport.UseCommsRules(CommsRulesLibrary.NewGame with { RangeScale = 100f, LineOfSight = false }))
                {
                    bool linked = TestSupport.WaitForSignal(driver, probe, SignalStatus.Connected, 1.0, 10.0);
                    // Vehicle.UpdateControl runs before CommsNetwork.Update in the same apply, so the
                    // authority follows the new link one step later.
                    driver.Step(1.0);
                    CommsSignal signal = TestSupport.GetSignal(probe);
                    t.Info($"range x100: status {signal.Status}, hops {signal.Hops}, station {signal.Station?.Key ?? "none"}");
                    t.Check("range x100 without line of sight: connected with full authority",
                        linked && TestSupport.GetAuthority(probe) == ControlAuthority.Full);
                }

                CheckLinkScope(t, driver, probe);
                CheckFrozenStations(t, session);

                t.Check("comms scopes put the rules back", Universe.Rules.Comms == before);
            }
        }
        finally
        {
            Universe.Rules.Comms = before;
            TestSupport.DespawnNewVehicles(system, preexisting);
            TestSupport.ClearAlerts();
            TestSupport.ResetSimulationSpeed();
        }
        return t.Finish();
    }

    private static void CheckTokens(HarnessChecks t)
    {
        CommsRules parsed = HeadlessSession.ParseCommsRules("signal,signaldelay=on,minelevation=12.5,controlreach=0");
        t.Check("tokens set signal delay, elevation and control reach",
            parsed == CommsRulesLibrary.NewGame with { SignalDelay = true, StationMinElevationDegrees = 12.5f, ControlPointReachKm = 0f },
            HeadlessSession.DescribeComms(parsed));
        t.Check("the game accepts the parsed rules", parsed.Check() == CommsRulesProblem.None);
        foreach (string bad in new[] { "signaldelay=maybe", "minelevation=46", "minelevation=-1", "controlreach=-1", "controlreach=NaN", "controlreach=Infinity" })
        {
            bool refused = false;
            try
            {
                HeadlessSession.ParseCommsRules(bad);
            }
            catch (InvalidOperationException)
            {
                refused = true;
            }
            t.Check($"token '{bad}' is refused", refused);
        }
    }

    private static void CheckFrozenStations(HarnessChecks t, HeadlessSession session)
    {
        using IDisposable comms = TestSupport.UseCommsRules(CommsRulesLibrary.NewGame with { LineOfSight = true });
        SimDriver turning = session.CreateDriver();
        turning.StepOrbits = true;
        turning.Step(10.0, 7);
        t.Check("turning planets: no warning", !turning.WarnedFrozenStations);

        SimDriver frozen = session.CreateDriver();
        frozen.Step(10.0, 5);
        t.Check("planets frozen for 50 s: no warning", !frozen.WarnedFrozenStations);
        frozen.Step(10.0, 2);
        t.Check("planets frozen for 70 s: warning", frozen.WarnedFrozenStations);
    }

    private static void CheckLinkScope(HarnessChecks t, SimDriver driver, Vehicle probe)
    {
        using CommsLinkScope link = TestSupport.UseCommsLink();
        link.Up(rangeScale: 100f);
        t.Check("link scope up: full authority",
            TestSupport.WaitForAuthority(driver, probe, ControlAuthority.Full, 1.0, 10.0) &&
            TestSupport.GetSignalStatus(probe) == SignalStatus.Connected);
        link.Down();
        t.Check("link scope down: no signal",
            TestSupport.WaitForAuthority(driver, probe, ControlAuthority.NoSignal, 1.0, 10.0) &&
            TestSupport.GetSignalStatus(probe) != SignalStatus.Connected);

        // As after a universe load, which replaces the rules.
        Universe.Rules.Comms = CommsRulesLibrary.NewGame with { };
        link.Up(rangeScale: 100f);
        t.Check("link scope up after the rules were replaced: full authority",
            TestSupport.WaitForAuthority(driver, probe, ControlAuthority.Full, 1.0, 10.0));
    }
}
