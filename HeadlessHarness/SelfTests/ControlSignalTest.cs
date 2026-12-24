using HeadlessHarness.Core;
using HeadlessHarness.Harness;
using KSA;

namespace HeadlessHarness.SelfTests;

// The Require Signal rule with no comms link. A probe far beyond the range of the home body's ground
// stations has NoSignal authority (Vehicle.ComputeAuthority): it keeps its Auto attitude with the default
// CommsRules.SasHoldsWithoutSignal, and Vehicle.HoldWithoutSignal shuts its manual engine down because no
// Auto burn is loaded. Control points are off, or the crewed pod next to it could give it a link. A crewed pod at the same distance keeps full
// control and its engine. ForceControllable gives the probe full authority, and with the rule off
// CommsNetwork.Update stops tracking and full control returns. Opt-in, because the harness runs
// with the rule off by default.
public sealed class ControlSignalTest : IHarnessTest
{
    // Altitudes above the home body: beyond the Moon and inside the sphere of influence, far past
    // the range of a probe core antenna to a ground station with the default CommsRules.
    private const double ProbeAltitudeM = 800_000_000.0;
    private const double PodAltitudeM = 800_100_000.0;
    // One step gathers the links, the next shows them, the third computes the authority from them, and
    // the fourth applies what Vehicle.HoldWithoutSignal queued.
    private const int Steps = 4;

    public string Name => "control-signal";

    public bool OptIn => true;

    public int Run(HeadlessSession session)
    {
        CelestialSystem system = session.System;
        HashSet<string> preexisting = TestSupport.CollectVehicleIds(system);
        SimDriver driver = session.CreateDriver();
        bool ok = true;
        try
        {
            using (TestSupport.UseRules(requireSignal: true))
            using (TestSupport.UseCommsRules(CommsRulesLibrary.NewGame with { ControlPointReachKm = 0f }))
            {
                Vehicle? probe = ControlTestVehicles.Spawn(Name, system, "HarnessSignalProbe", ProbeAltitudeM, ControlTestVehicles.ProbeCorePart);
                Vehicle? pod = ControlTestVehicles.Spawn(Name, system, "HarnessSignalPod", PodAltitudeM, ControlTestVehicles.PodPart);
                if (probe == null || pod == null)
                    return 0;
                VehicleSpawner.SeatRandomCrew(pod);
                probe.FlightComputer.AttitudeMode = FlightComputerAttitudeMode.Auto;
                // Throttle 0, so the engine switch is the only thing that changes.
                TestSupport.SetManualControlInputs(probe, 0f, engineOn: true);
                TestSupport.SetManualControlInputs(pod, 0f, engineOn: true);

                driver.Step(1.0, Steps);
                SignalStatus status = TestSupport.GetSignalStatus(probe);
                HarnessLog.Line($"[{Name}] probe signal {status}, authority {TestSupport.GetAuthority(probe)}, control {TestSupport.GetControl(probe)}.");
                ok &= Check("probe has no link", status is not (SignalStatus.Connected or SignalStatus.NotTracked));
                ok &= Check("probe core powered (Controllable)", TestSupport.GetControl(probe) == VehicleControl.Controllable);
                ok &= Check("probe has no signal authority", TestSupport.GetAuthority(probe) == ControlAuthority.NoSignal && !TestSupport.IsControllable(probe));
                ok &= Check("probe keeps Auto attitude", probe.FlightComputer.AttitudeMode == FlightComputerAttitudeMode.Auto);
                ok &= Check("probe manual engine shut down", !TestSupport.GetManualControlInputs(probe).EngineOn);
                ok &= Check("crewed pod keeps full control", TestSupport.GetAuthority(pod) == ControlAuthority.Full);
                ok &= Check("crewed pod keeps its engine on", TestSupport.GetManualControlInputs(pod).EngineOn);

                using (TestSupport.ForceControllable(probe))
                {
                    driver.Step(1.0);
                    ok &= Check("forced probe has full authority", TestSupport.GetAuthority(probe) == ControlAuthority.Full);
                }
                driver.Step(1.0);
                ok &= Check("after the forced scope: no signal again, Auto attitude kept",
                    TestSupport.GetAuthority(probe) == ControlAuthority.NoSignal &&
                    probe.FlightComputer.AttitudeMode == FlightComputerAttitudeMode.Auto);
            }

            driver.Step(1.0);
            Vehicle? after = FindVehicle(system, "HarnessSignalProbe");
            if (after != null)
            {
                ok &= Check("rule off: signal not tracked", TestSupport.GetSignalStatus(after) == SignalStatus.NotTracked);
                ok &= Check("rule off: full authority", TestSupport.GetAuthority(after) == ControlAuthority.Full);
            }
        }
        finally
        {
            TestSupport.DespawnNewVehicles(system, preexisting);
            TestSupport.ClearAlerts();
            TestSupport.ResetSimulationSpeed();
        }

        HarnessLog.Line($"[{Name}] {TestSupport.Verdict(ok)}");
        return ok ? 0 : 1;
    }

    private static Vehicle? FindVehicle(CelestialSystem system, string id)
    {
        for (int i = 0; i < system.Count; i++)
        {
            if (system.GetIndex(i) is Vehicle vehicle && vehicle.Id == id)
                return vehicle;
        }
        return null;
    }

    private bool Check(string what, bool pass)
    {
        HarnessLog.Line($"[{Name}] {what}: {TestSupport.Verdict(pass)}");
        return pass;
    }
}
