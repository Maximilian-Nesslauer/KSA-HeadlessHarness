using HeadlessHarness.Core;
using HeadlessHarness.Harness;
using KSA;

namespace HeadlessHarness.SelfTests;

// The comms rules under the Require Signal rule, on a probe far beyond the range of the home body's
// ground stations. CommsRules.LossLeaves decides what a vehicle without a link keeps
// (Vehicle.ComputeAuthority): Full keeps full authority, NoControl leaves only uploaded burns. A
// range scale large enough, with the line of sight check off, gives the probe a link. Each scope
// puts the rules back. Opt-in, because the harness runs with the rule off by default.
public sealed class CommsRulesTest : IHarnessTest
{
    private const double ProbeAltitudeM = 800_000_000.0;
    private const int Steps = 3;

    public string Name => "comms-rules";

    public bool OptIn => true;

    public int Run(HeadlessSession session)
    {
        CelestialSystem system = session.System;
        HashSet<string> preexisting = TestSupport.CollectVehicleIds(system);
        SimDriver driver = session.CreateDriver();
        CommsRules before = Universe.Rules.Comms;
        HarnessChecks t = new(Name);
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

                using (TestSupport.UseCommsRules(CommsRulesLibrary.NewGame))
                {
                    driver.Step(1.0, Steps);
                    t.Check("default rules, no link: attitude only", TestSupport.GetAuthority(probe) == ControlAuthority.AttitudeOnly);
                    CommsSignal explained = TestSupport.ExplainSignal(probe);
                    t.Info($"no link: status {explained.Status}, hops {explained.Hops}, station {explained.Station?.Key ?? "none"}, occluder {explained.Occluder?.Id ?? "none"}");
                }

                using (TestSupport.UseCommsRules(CommsRulesLibrary.NewGame with { LossLeaves = SignalLossControl.Full }))
                {
                    driver.Step(1.0, Steps);
                    t.Check("loss leaves Full: full authority without a link",
                        TestSupport.GetAuthority(probe) == ControlAuthority.Full && TestSupport.GetSignalStatus(probe) != SignalStatus.Connected);
                }

                using (TestSupport.UseCommsRules(CommsRulesLibrary.NewGame with { LossLeaves = SignalLossControl.NoControl }))
                {
                    driver.Step(1.0, Steps);
                    t.Check("loss leaves NoControl: uploaded burns only", TestSupport.GetAuthority(probe) == ControlAuthority.UploadedBurnsOnly);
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
}
