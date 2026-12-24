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

    // Steps until the vehicle has the given authority. Returns false, with a log line, when it does
    // not within maxSimSeconds. After a change of the link it takes three steps: one gathers the links,
    // one shows them and one computes the authority. What Vehicle.HoldWithoutSignal queues for a lost
    // signal applies in the step after that.
    public static bool WaitForAuthority(SimDriver driver, Vehicle vehicle, ControlAuthority authority, double dt, double maxSimSeconds) =>
        driver.StepUntil(() => vehicle.Authority == authority, dt, maxSimSeconds,
            () => $"'{vehicle.Id}' authority {vehicle.Authority} (signal {vehicle.Signal.Status}), waited for {authority}");

    // Turns Require Signal on and lets the test switch the link of its vehicles, until the scope is
    // disposed. The link starts up.
    public static CommsLinkScope UseCommsLink() => new CommsLinkScope();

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

// Switches the comms link by range alone. Without the line of sight check, which also covers the
// minimum elevation of a ground station, a probe in low orbit has a link wherever it is, and a tiny
// range scale takes the link away from every vehicle. The rest is the game's new-game default with
// Signal Delay off.
public sealed class CommsLinkScope : IDisposable
{
    // CommsRules.Repair accepts only a positive scale, so the link is cut with a tiny one.
    private const float NoRange = 1e-9f;

    private readonly IDisposable _requireSignal;
    private readonly CommsRules _before;
    private bool _disposed;

    internal CommsLinkScope()
    {
        _requireSignal = TestSupport.UseRules(requireSignal: true);
        _before = Universe.Rules.Comms;
        Rules = CommsRulesLibrary.NewGame with { LineOfSight = false, SignalDelay = false };
        Up();
    }

    // The comms rules in use. A change takes effect at the next step.
    public CommsRules Rules { get; }

    // A probe beyond the range of its antenna needs a larger scale.
    public void Up(float rangeScale = 1f) => SetRange(rangeScale);

    public void Down() => SetRange(NoRange);

    // Sets the rules again as well, because a universe load (Universe.DeserializeSave) replaces them.
    private void SetRange(float rangeScale)
    {
        Rules.RangeScale = rangeScale;
        Universe.Rules.Comms = Rules;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Universe.Rules.Comms = _before;
        _requireSignal.Dispose();
    }
}
