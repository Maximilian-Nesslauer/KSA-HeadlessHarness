# Vehicle control, rules, probe power and avionics

Since KSA 2026.11.16.5901 a vehicle can lose control. After every solver apply, `Vehicle.UpdateControl` computes `Vehicle.ComputeControl(pod crew, probe core power)`: a command pod with an able kitten or a powered probe core gives control, anything else gives one of the `VehicleControl` reasons (`NoCrew`, `CrewIncapacitated`, `ProbeCoreUnpowered`, `ProbeCoreOff`, `ProbeCoreFailed`, `ProbeCoreStormStandby`, `ProbeCoreRebooting`). On the step a vehicle loses control, `Vehicle.ReleaseFlightComputer` queues its Auto attitude and burn modes back to Manual through `InputEvents.FlightComputerInputBuffer`, which the next `SimDriver.Step` drains at its top. Nothing on the solver path reads `IsControllable`, so the manual throttle stays, and a test that writes `BurnMode = Auto` after the loss keeps flying.

Since KSA 2026.12.7.6067 control also has an authority. `Vehicle.UpdateControl` computes `Vehicle.ComputeAuthority(control, pod crew, signal, Rules.RequireSignal)`: with the Require Signal rule on, a vehicle without able crew and without a comms link to a ground station or a control point (a crewed vehicle within `CommsRules.ControlPointReachKm`) has only `NoSignal` authority. It refuses commands and new burns (`CommandDelay.ReachOf`), and `Vehicle.HoldWithoutSignal` acts unless an Auto burn is loaded: it shuts a manual engine down and moves an Auto attitude with a track target to its attitude frame, or sets the attitude to Manual when `CommsRules.SasHoldsWithoutSignal` is off. `Vehicle.IsControllable` is `Authority == ControlAuthority.Full`. The harness turns the rule off by default (`KSA_HEADLESS_RULES` token `signal` turns it on), so `CommsNetwork.Update` stops tracking and every vehicle with control has full authority.

The helpers below live in `TestSupport` (`HeadlessHarness/Harness/TestSupport.Control.cs`) and `SimDriver` (`SimDriver.StepLimit.cs`).

## Control

| API | What it does |
| --- | --- |
| `TestSupport.GetControl(vehicle)` | The game's own verdict from the last `UpdateControl` (private `Vehicle._control`). Reads `Controllable` before the first step. |
| `TestSupport.IsControllable(vehicle)` | `vehicle.IsControllable`, including a forced answer. |
| `TestSupport.GetAuthority(vehicle)` | `vehicle.Authority` (`Full`, `NoSignal` or `None`), including a forced answer. |
| `TestSupport.GetSignalStatus(vehicle)` | `vehicle.Signal.Status`: `NotTracked` while the rule is off, else the link state of the last comms solve. |
| `TestSupport.PredictControl(vehicle)` | Predicts the verdict of the next step without side effects: pod crew per habitat zone, probe core power (switch, charge, failed or rebooting avionics), then `Vehicle.ComputeControl`. Returns a `ControlExpectation` with `Expected`, `Predicted`, `Pod`, `Probe` and `Reason`. A storm standby is not predicted. |
| `TestSupport.EnsureControllable(vehicle)` | Seats crew in every free seat (`VehicleSpawner.SeatRandomCrew`), refills every battery, and returns `PredictControl` with `CrewSeated` and `BatteriesRefilled`. It does not step. |
| `TestSupport.ForceControllable(params Vehicle[])` | An `IDisposable` scope in which `Vehicle.Authority` answers `Full` (so `IsControllable` true) for these vehicles only. Scopes nest per vehicle. |

`ForceControllable` is a postfix on the `Vehicle.Authority` getter and on `CommandDelay.ReachOf`, which answers `OnBoard` for a forced vehicle, so it accepts burns without a link. `UpdateControl` reads that getter before and after it recomputes control, so a forced vehicle never sees the transition and is never released, and with full authority `Vehicle.UpdateSignalControl` does not hold it for a missing signal; its Auto modes stay, and the loss alert and the simulation speed reset of that transition do not happen. On dispose, a vehicle that the game holds uncontrollable gets the release once (`Vehicle.ReleaseFlightComputer`), as on the step it would have lost control, so its Auto modes go to Manual at the next step.

Limits: `GetControl`, `Vehicle.NoControlTooltip` and the probe power warning (`UpdateProbePowerWarning`) still see the real state. A `KittenEva` overrides `Authority` and is refused with an `ArgumentException`. The debug flag `Vehicle._overrideIsControllable` is not used: it is global and also changes `HasControlModule`, which `SolidRocket` and `PartFailure` read.

## Game rules

| API | What it does |
| --- | --- |
| `TestSupport.UseRules(radiation: null, lifeSupport: null, requireSignal: null)` | An `IDisposable` scope that sets the named rules on `Universe.Rules` and restores the values it found. Every game check reads the rules per call, so a change takes effect at the next step. |
| `TestSupport.GetRunRules()` | The rules this run chose with `KSA_HEADLESS_RULES` (with `settings`: the start rules of the profile's settings file). |
| `TestSupport.RestoreRunRules()` | Puts `Universe.Rules` back to the run's choice, for example after `Universe.DeserializeSave` replaced them with those of a save. |
| `TestSupport.UseCommsRules(comms)` | An `IDisposable` scope that sets `Universe.Rules.Comms` and restores the rules it found. Build the value from the game's default: `CommsRulesLibrary.NewGame with { RangeScale = 2f }`. |

The run's comms rules are the game's new-game default (`CommsRulesLibrary.NewGame`: Core's `CommsRules.xml` unless a mod adds its own) with the values that `KSA_HEADLESS_RULES` names (`sashold=`, `los=`, `rangescale=`, `stationscale=`, `relaypower=`, `signaldelay=`, `minelevation=`, `controlreach=`). The bring-up applies them after the system load and after every universe load, and the runner puts them back after each test.

## Comms

With the Require Signal rule on, `CommsNetwork.Update` (run by `Universe.ApplyVehicleSolvers`) gathers the links of every vehicle once per step and shows the result of the step before, which the driver waits for (`JobSystems.CommsSolver`). A change of a position or a rule reaches the signal after two steps. `Vehicle.UpdateControl` runs before `CommsNetwork.Update` in the same apply, so the authority follows one step after the signal, and what `Vehicle.HoldWithoutSignal` queues applies one step after that.

A test of a vehicle near the ground needs `driver.StepOrbits = true`, and two steps before it reads a position on the ground. With `StepOrbits` off, which is the default, the planets do not turn, so the ground stations stand still while the vehicle moves on with the spin of the planet. It then sinks below the minimum elevation of its station (5 degrees by default, `CommsRules.StationMinElevationDegrees`) and loses the signal. The driver logs one line when it has stepped 60 s like that with the Require Signal rule and the line of sight check on.

| API | What it does |
| --- | --- |
| `TestSupport.GetSignalStatus(vehicle)` | `vehicle.Signal.Status`. |
| `TestSupport.GetSignal(vehicle)` | The whole `CommsSignal`: status, the vehicle it relays through (`Via`), the ground station it ends at (`Station`), the body that blocks it (`Occluder`) and `Hops`. |
| `TestSupport.ExplainSignal(vehicle)` | `CommsNetwork.Explain`: for a lost link, the reason the game shows (occluder or out of range). |
| `TestSupport.WaitForSignal(driver, vehicle, status, dt, maxSimSeconds)` | Steps until the signal has the status; false with a log line when it does not. |
| `TestSupport.WaitForAuthority(driver, vehicle, authority, dt, maxSimSeconds)` | Steps until the vehicle has the authority, which follows the signal; false with a log line when it does not. |
| `TestSupport.UseCommsLink()` | An `IDisposable` scope that turns Require Signal on and switches the link with `Up(rangeScale)` and `Down()`. It works by range alone, without the line of sight check, so the position of the vehicle does not matter. The other comms rules are the game's new-game default with Signal Delay off, and a test changes them through `Rules`. After a universe load call `Up` or `Down` again, because the load replaces the rules. |

## Probe power

A probe core is a `PowerConsumer` with `PowerSwitch` set on a part with a `Control` module outside any habitat zone. The stock small probe core (`CoreCommandC_Prefab_ProbeCoreSmallA`) has a 2500 J battery and draws 3 W, about 833 s.

| API | What it does |
| --- | --- |
| `TestSupport.SetProbeDraw(vehicle, watts)` | Sets `PowerConsumer.Consumed` of every probe core. |
| `TestSupport.SetProbeMode(vehicle, mode)` | Sets `PowerConsumer.Mode` (`Off`, `Auto`, `On`) of every probe core. |
| `TestSupport.ProbeForecast(vehicle)` / `ProbeForecast(vehicle, part)` | `PowerForecast.Compute` for the first probe core's circuit (or the part's): charge, draw, supply, `Remaining`, the numbers the game's warning uses. Null without a probe core. |
| `TestSupport.RefillBatteries(vehicle)` | Fills every battery with `Battery.Refill`. |
| `TestSupport.GetBatteryCharge(vehicle)` | Joules in every battery. |

A battery write goes into the part tree's state list. The solver copies that list into a fresh buffer at the start of each step and copies the result back on apply, so a write between two `SimDriver` steps, also before the first one, is what the next step starts from. `control-helpers` checks both.

## Avionics

Avionics only matter while the radiation rule is on (`Vehicle.ComputeHold`).

| API | What it does |
| --- | --- |
| `TestSupport.SetAvionicsDose(vehicle, grays)` | Sets `Avionics.DoseGy` of every avionics module. |
| `TestSupport.FailAvionics(vehicle)` | Sets the dose to `ToleranceGy`, which `Avionics.ComputeHealth` reports as `Failed`. |
| `TestSupport.TriggerReboot(vehicle)` / `TriggerReboot(vehicle, seconds)` | Sets `Avionics.RebootUntil` to now plus 30 s (`Avionics.REBOOT_SECONDS`) or the given time, as a radiation upset does. |
| `TestSupport.SeedUpsets(seed)` | An `IDisposable` scope that seeds every vehicle's upset `Random` from its id and the seed at its next roll, then restores the previous choice and random generators. Dispose nested scopes in reverse order. |
| `TestSupport.UpsetSeed` | The seed in use, or null for the game's unseeded `Random`. |

The radiation rule rolls avionics upsets in the private `Vehicle.RollUpset` from `Vehicle._upsetRandom`, which the game creates with no seed. A prefix on `RollUpset` places a `Random` seeded from the vehicle id and the run's seed first, so a radiation run repeats.

## Missions

`TestSupport.SetMission(vehicle, plan)` and `GetMission(vehicle)` set and read `PartTree.VehicleMission` (a `VehicleMissionPlan`), which the arrival tracking of the system records progress for (`ArrivalService.Update`, called by `CelestialSystem.UpdatePerFrameData`), and the life support forecast plans supplies with. The plan is stored as given; null removes it.

## Step limits

The game asks the next step not to pass a time (`Universe.LimitNextStep`) for the probe power warning and the run-out a second after it, the next life support rung, the life support forecast level and the next crew dose threshold. `Universe.GetJobSimStep` shortens a frame to that time; `SimDriver` ignores it unless asked.

| API | What it does |
| --- | --- |
| `SimDriver.NextGameStepLimit` | The time the game asked the next step not to pass (`Universe._stepLimitTime`), or null. `Universe.ApplyVehicleSolvers` clears it before the vehicles set it again, so between steps it holds the requests of the last step. |
| `driver.ClipToGameStepLimit` | Off by default. On, `Step(dt)` ends at that limit when it lies inside the step, as `GetJobSimStep` does. Loop on `driver.Elapsed`, not on a step count. |
| `driver.LastStepClipped` | Whether the last step was shortened. |

## Hygiene

`TestSupport.ClearAlerts()` empties the static `TimedAlert` list, which only the UI prunes. `TestSupport.ResetSimulationSpeed()` calls `Universe.ResetSimulationSpeed` (stops an auto warp, speed 1); a loss of control and the probe power warning set the speed to 1 as well.

## Environment variables

| Variable | Effect |
| --- | --- |
| `KSA_HEADLESS_SEED` | Seed of the avionics upsets. An integer, or `off` for the game's unseeded `Random`. Unset: 0. Anything else is an infrastructure failure. |

## Example

```csharp
Vehicle vehicle = VehicleSpawner.SpawnFromSave(saveId, system, home, "MyTest", orbit);
using IDisposable rules = TestSupport.UseRules(radiation: true);
using IDisposable seed = TestSupport.SeedUpsets(42);
ControlExpectation control = TestSupport.EnsureControllable(vehicle);
if (!control.Expected)
    HarnessLog.Line($"[my-test] SKIP: no control ({control.Reason}).");

// A long Auto flight that must not stop because a probe core reboots.
using (TestSupport.ForceControllable(vehicle))
{
    driver.ClipToGameStepLimit = true;
    UniverseTime end = driver.Elapsed + 3600.0;
    while (driver.Elapsed < end)
        driver.Step(60.0);
}
```

`examples/HarnessConsumerExample/ExampleControlTest.cs` is a complete test.

## Self-tests

- `control-truth-table` (default): `Vehicle.ComputeControl` over every pod crew and probe core power pair against a written table, the enum sizes, and the reflection keys of this page.
- `control-force` (default): an uncrewed pod stays controllable and on Auto attitude while forced and is released on dispose; a free one is released at once.
- `control-helpers` (default): the rules scope, battery writes before and between steps, the forecast, the power switch, failed avionics and a reboot, the prediction of `EnsureControllable`, seeded upsets, missions and the hygiene helpers.
- `control-probe-power` (opt-in): a probe-only vehicle runs its battery flat in 1 s steps; the loss lands within 5 s of `PowerForecast.Remaining`, the Auto modes go to Manual one step later, the manual throttle stays. Then 600 s steps with `ClipToGameStepLimit` find the loss within 5 s as well.
- `comms-rules` (opt-in): the tokens for signal delay, elevation and control reach set their rules and refuse bad values; with the rule on and no link, the authority is `NoSignal` and the Auto attitude stays, and with `SasHoldsWithoutSignal` off it goes to Manual; a range scale of 100 without the line of sight check gives the probe a link; `UseCommsLink` switches the link, also after the rules were replaced; the driver warns about planets that stand still; the scopes put the rules back.
- `control-signal` (opt-in): with the Require Signal rule on, a probe 800000 km above the home body has no link (control points are off) and gets `NoSignal` authority but keeps its Auto attitude, while its manual engine is shut down; after a forced scope it is back at `NoSignal` and keeps Auto attitude; a crewed pod at the same distance keeps full authority; `ForceControllable` gives the probe full authority; with the rule off again the signal is `NotTracked` and the authority full.
- `control-reboot` (opt-in): with radiation on, a triggered reboot drops a probe-only vehicle's control for 30 s and its Auto attitude, while a crewed pod with the same probe core keeps both.

The tests build their vehicles from the stock parts `CoreCommandC_Prefab_ProbeCoreSmallA` and `CoreCommandB_Prefab_SmallLanderA` and skip when the loaded content lacks them.

## Maintenance on game update

- Comms: `GameRules.Comms` (`CommsRules`: `SasHoldsWithoutSignal`, `LineOfSight`, `RangeScale`, `GroundStationScale`, `RelayPower`, `SignalDelay`, `StationMinElevationDegrees`, `ControlPointReachKm`, and `SignalStrength` and `LinkBudget`, which have no token) and `CommsRulesLibrary.NewGame`, the default `Universe.CreateSystem` copies; `Vehicle.Signal` (`CommsSignal`) and `CommsNetwork.Explain`.
- Patch targets, installed at bring-up by `HeadlessSession.InstallControlPatches`: a postfix on the getter of `Vehicle.Authority` (declared on `Vehicle`; `KittenEva` overrides it), a postfix on `CommandDelay.ReachOf(Vehicle, GameRules)` (Harmony injects `vehicle` by name), and a prefix on the private `Vehicle.RollUpset` (Harmony injects only `__instance`).
- Reflection keys, bound on first use: `Vehicle._control` (`VehicleControl`), `Vehicle._upsetRandom` (`Random`), `Vehicle.ReleaseFlightComputer()` and the static `Universe._stepLimitTime` (`UniverseTime`). `control-truth-table` binds all four in the default run.
- Assumptions: `Vehicle.UpdateControl` reads the `Authority` getter before and after it writes `_control` and `_authority` and releases only on the change to `None`; `IsControllable`, `ControlsLockout` and the flight computer lockouts read `Authority`; `InputEvents.BurnUpdateData.Apply`, `Vehicle.UpdateSignalControl` and the command buffers read `CommandDelay.ReachOf`; `ReleaseFlightComputer` releases only through the input buffer; every reader of `IsControllable` runs on the main thread. `RollUpset` creates its `Random` lazily on a null field and is the only reader. `Universe.ApplyVehicleSolvers` resets `_stepLimitTime` before `UpdatePerFrameData`, and `Universe.GetJobSimStep` clips with `next > limit && limit > previous`. `Avionics.IsRebooting` compares with `Universe.GetElapsedSeconds`. A battery state written into `PartTree.Batteries` between steps is what the next step reads (`ModuleStateful` `StateUpdater.GetNewStates` after `VehicleUpdateData.Prepare`). `GameRules` holds only `Radiation`, `LifeSupport`, `RequireSignal` and `Comms`. The control rule table of `control-truth-table` and the enums `CommandPodCrew`, `ProbeCorePower`, `VehicleControl`.
- `PredictControl` mirrors `Vehicle.ScanControls`, `ComputeHold`, `ScanProbeCore` and the crew count of `CreditCrewStats`; a change there shows up as a failing prediction in `control-helpers`.
