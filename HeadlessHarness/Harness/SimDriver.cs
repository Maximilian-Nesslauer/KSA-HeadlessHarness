using HarmonyLib;
using HeadlessHarness.Core;
using KSA;

namespace HeadlessHarness.Harness;

// Deterministic fixed-step driver. Bypasses the wall-clock loop (App.Run / Program.PrepareFrame)
// by hand-building each SimStep, so stepping is reproducible on a fixed machine. Collapses the
// game's double-buffered solver pipeline into a synchronous Execute -> Wait -> Apply per stage.
//
// Not Universe.GetJobSimStep, which scales the frame delta by simulation speed and the fraction the
// solvers achieved; both would make a step depend on how fast the machine ran the previous one.
//
// PrepareFrame also waits on JobSystems.NearestOrbitAndPerformanceWorker and on the renderer's
// previous present. Neither is mirrored, because only Program queues UI and editor jobs on that
// worker and headless there is nothing to present.
public sealed partial class SimDriver
{
    // Internal in the game, so it is bound by name. HarnessMain.ValidateSession creates a driver right
    // after bring-up, which makes a rename fail the run before any test starts.
    private static Action? _flushDirtyResourceManagers;
    private static FrameSpan<Vehicle>? _vehiclesInFrame;

    // Off by default: frozen celestials are fine for short vehicle tests, and cheaper. A test with the
    // Require Signal rule needs it for a vehicle near the ground (WarnFrozenStations).
    public bool StepOrbits { get; set; }

    // On by default, unlike StepOrbits: it costs an empty-list check without a deployed canopy, and
    // it drains the cloth acquire queue a parachute fills on deploy or deserialize. Cloth is visual
    // only, so skipping it changes the canopy pose a test can read, not the trajectory.
    public bool StepCloth { get; set; } = true;

    // Monotonic sim-time cursor. Seeded from Universe.GetElapsedTime() at construction.
    public UniverseTime Elapsed { get; private set; }

    // Created via HeadlessSession.CreateDriver so the cursor always starts at the universe's
    // current sim time; an arbitrary seed would desync SimStep times from the loaded state.
    internal SimDriver(UniverseTime start)
    {
        _flushDirtyResourceManagers ??=
            AccessTools.Method(typeof(PartTree), "FlushDirtyResourceManagers", Type.EmptyTypes)?.CreateDelegate<Action>()
            ?? throw new InvalidOperationException(
                "[HeadlessHarness] PartTree.FlushDirtyResourceManagers not found - game version may have changed.");
        _vehiclesInFrame ??=
            AccessTools.Field(typeof(Program), "_vehiclesInFrame")?.GetValue(null) as FrameSpan<Vehicle>
            ?? throw new InvalidOperationException(
                "[HeadlessHarness] Program._vehiclesInFrame not found - game version may have changed.");
        Elapsed = start;
    }

    public void Step(double dt)
    {
        BeforeStep(ref dt);
        SimStep step = new SimStep
        {
            PreviousTime = Elapsed,
            NextTime = Elapsed + dt,
            DeltaTime = dt,
        };

        // The game's activation/staging API only enqueues: EngineController.SetIsActive,
        // Decoupler.SetIsActive, and SequenceList.ActivateNextSequence all push into
        // InputEvents.IActivateInputBuffer, which only InputEvents.ApplyInputEvents drains
        // (its sole game call site is Program.PrepareFrame, the wall-clock loop this driver
        // replaces). PrepareFrame drains after the previous frame's solvers apply and before
        // the next Execute; draining at the top of Step keeps that pipeline position AND the
        // game's latency: a command issued between Steps is included in the very next solver
        // pass, like a command issued during a frame's input phase is in the running game.
        // PrepareFrame lets the kFS vessel computers queue their commands right before the drain.
        // It does nothing while KfsPrototype.Enabled is false.
        KSA.Kfs.KfsIntegration.BeforeInputEvents();
        InputEvents.ApplyInputEvents();

        // PrepareFrame runs this for every vehicle right after the drain. It is where an auto burn
        // ends on the main thread: a completed burn is removed from a multi-burn plan, auto-warp
        // stops, and an interstellar brake can be replanned. Without it a finished auto burn stays
        // the plan's first executable burn. The alerts it raises only add to TimedAlert's static
        // list, which nothing draws headless.
        Program.RefreshVehiclesInFrame();
        ReadOnlySpan<Vehicle> vehicles = Program.VehiclesInFrame;
        for (int i = 0; i < vehicles.Length; i++)
            vehicles[i].FlightComputer.RaisePendingAlerts(vehicles[i]);

        // A split, merge or part change only marks the part tree's derived data dirty, and rebuilding
        // that data marks its resource managers dirty. PrepareFrame flushes both here, in that order,
        // so the staging split the drain just made reaches Execute with both already built.
        FlushDirtyPartTrees();

        // Execute queues a single job on JobSystems.VehicleSolver, which is why that is the only
        // scheduler to wait on. The fan-out over contact islands and bubbles on
        // JobSystems.VehicleWorkerPool happens inside that job, and again inside Apply; every
        // batch joins itself.
        //
        // PrepareFrame also sizes the pool's spin-before-park window from the player frame time.
        // Deliberately not mirrored: dt here is SIM seconds with no wall-clock meaning, and the
        // pool's own default keeps workers hot between back-to-back steps.
        Universe.ExecuteNextVehicleSolvers(dt, step);
        JobSystems.VehicleSolver.Wait();

        if (StepOrbits)
        {
            Universe.ExecuteNextOrbitSolvers(dt, step);
            JobSystems.OrbitSolvers.Wait();
            Universe.ApplyOrbitSolvers();
        }

        // ApplyVehicleSolvers refreshes celestial frame caches, so it must see the new orbit state.
        Universe.ApplyVehicleSolvers();

        // Apply gathers the comms nodes and queues their solve on JobSystems.CommsSolver. The next Apply
        // shows the result, and it gathers into the same frame, so the solve has to be done by then.
        // PrepareFrame waits before its apply; waiting here gives the same one step of latency and
        // leaves no job running while a test changes vehicles between Steps.
        JobSystems.CommsSolver.Wait();

        // Last, so canopies are posed from the vehicle state this step just produced. PrepareFrame
        // puts cloth first for the same reason: it kicks off the previous frame's applied state.
        if (StepCloth)
        {
            Universe.ExecuteNextClothSolvers(dt, step);
            JobSystems.ClothSolvers.Wait();
            Universe.ApplyClothSolvers();
        }

        // The game UI reads only after the flush that follows Apply. A test reads between Steps, so
        // the tree changes Apply made (a docking or a part failure) are flushed here too.
        FlushDirtyPartTrees();

        // The game empties the vehicles of the frame at the end of every frame (Program.PostRender), so
        // a vehicle that a test removes between Steps is never read from that list again. Without
        // this, TransferPlanner.PopulateWithTargets and other readers see a removed vehicle whose
        // lookup index is out of range.
        _vehiclesInFrame!.Clear();

        Elapsed = step.NextTime;
        WarnFrozenStations(dt);
        AfterStep(dt);
    }

    private const double FrozenStationsWarnSeconds = 60.0;

    private double _frozenStationsSeconds;

    internal bool WarnedFrozenStations { get; private set; }

    // Celestial.UpdatePerFrameData takes the rotation of a body from the time of its orbit state, which
    // stands still while StepOrbits is off. The ground stations then stand still too, while a vehicle
    // near the ground moves on with the spin of the body, so it sinks below the minimum elevation of
    // its station (CommsRules.StationMinElevationDegrees) and loses a signal it has in the game.
    private void WarnFrozenStations(double dt)
    {
        if (WarnedFrozenStations || StepOrbits || !Universe.Rules.RequireSignal || !Universe.Rules.Comms.LineOfSight)
            return;
        _frozenStationsSeconds += dt;
        if (_frozenStationsSeconds < FrozenStationsWarnSeconds)
            return;
        WarnedFrozenStations = true;
        HarnessLog.Line($"[stepping] Require Signal is on and the planets have stood still for {_frozenStationsSeconds:F0} s, " +
                        "because SimDriver.StepOrbits is off. A vehicle near the ground drifts away from its ground station and can lose the signal.");
    }

    // Extension points for the feature files of this partial class. BeforeStep may shorten dt.
    partial void BeforeStep(ref double dt);

    partial void AfterStep(double dt);

    public void Step(double dt, int count)
    {
        for (int i = 0; i < count; i++)
            Step(dt);
    }

    // Rebuilding the derived data of a part tree starts its aerodynamics build on
    // JobSystems.VehicleWorkerPool (PartTree.RefreshAerodynamics), which no solver wait joins. Physics
    // awaits that build only in an atmosphere (PhysicsStates.ComputeDerivatives). In vacuum the build
    // can still run, or be finished but not yet taken, when the next one starts, and
    // AerodynamicsBuilder.FindReusableWidth then picks a different panel width than after a published
    // build, so the forces of a later atmospheric pass would depend on thread timing. AwaitAerodynamics
    // waits for a running build and publishes a finished one, so every step leaves each tree in the
    // same state.
    private static void FlushDirtyPartTrees()
    {
        PartTree.FlushDirtyDerived();
        _flushDirtyResourceManagers!();
        AwaitAerodynamicsBuilds();
    }

    private static void AwaitAerodynamicsBuilds()
    {
        CelestialSystem? system = Universe.CurrentSystem;
        if (system == null)
            return;
        for (int i = 0; i < system.Count; i++)
        {
            if (system.GetIndex(i) is Vehicle { IsDisposed: false } vehicle)
                vehicle.Parts.AwaitAerodynamics();
        }
    }
}
