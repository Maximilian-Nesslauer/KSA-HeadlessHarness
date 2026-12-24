using KSA;

namespace HeadlessHarness.Harness;

// The comms state of vehicles and the comms rules. CommsNetwork.Update, run by
// Universe.ApplyVehicleSolvers, gathers the links of a step and shows the solve of the step before, so a
// vehicle's Signal is one SimDriver.Step old. It is NotTracked while GameRules.RequireSignal is off.
public static partial class TestSupport
{
    // The whole link state of the last shown solve (Vehicle.Signal): status, the vehicle it relays through,
    // the ground station it ends at, the body that blocks it, and the number of hops.
    public static CommsSignal GetSignal(Vehicle vehicle) => vehicle.Signal;

    // The link state with the reason the game shows for a lost link (CommsNetwork.Explain), for
    // example the occluding body or the station that is out of range.
    public static CommsSignal ExplainSignal(Vehicle vehicle) => CommsNetwork.Explain(vehicle);

    // Steps until the vehicle's signal has the given status. Returns false, with a log line, when it
    // does not within maxSimSeconds. Universe.ApplyVehicleSolvers runs Vehicle.UpdateControl before
    // CommsNetwork.Update, so the vehicle's authority follows the new status one step later.
    public static bool WaitForSignal(SimDriver driver, Vehicle vehicle, SignalStatus status, double dt, double maxSimSeconds) =>
        driver.StepUntil(() => vehicle.Signal.Status == status, dt, maxSimSeconds,
            () => $"'{vehicle.Id}' signal {vehicle.Signal.Status}, waited for {status}");

    // Sets Universe.Rules.Comms to the given rules until the scope is disposed, then restores the
    // rules it found. The next step gathers with them, and the step after shows the result.
    // Build the rules from the game's default: CommsRulesLibrary.NewGame with { RangeScale = ... }.
    public static IDisposable UseCommsRules(CommsRules comms)
    {
        ArgumentNullException.ThrowIfNull(comms);
        GameRules rules = Universe.Rules;
        CommsScope scope = new CommsScope(rules.Comms);
        rules.Comms = comms with { };
        return scope;
    }

    private sealed class CommsScope : IDisposable
    {
        private readonly CommsRules _comms;
        private bool _disposed;

        public CommsScope(CommsRules comms) => _comms = comms;

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            Universe.Rules.Comms = _comms;
        }
    }
}
