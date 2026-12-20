# Changelog

All notable changes to Infinite Ammo. Versions are the `PluginVersion` in `InfiniteAmmoPlugin.cs`
(the single source of truth); each release is published via `release.ps1`.

## 1.6.4

- **Moved `PreventRTB` to Drone Tweaks.** Removed `PilotSwitchStatePatch` from Infinite Ammo;
  RTB blocking now lives in `NuclearOption-DroneTweaks` (`PreventRTB = true`). Infinite Ammo
  still keeps friendly Q-FD drones' weapons, countermeasures, and fuel topped up.

## 1.6.3

- **Blocked drone RTB transitions directly.** Added Harmony `Prefix` on `Pilot.SwitchState` that
  cancels switching to `pilot.AILandingState` for tracked friendly Q-FD drones (covering low-fuel,
  `TargetSearchResults.outOfAmmo`, and no-target timeout triggers in `AIPilotCombatModes.NoTarget`).
- **Fixed JATO burn wait calculation.** `HandleJato` used `Mathf.Max(ignitionDelay, burnTime)`
  instead of `ignitionDelay + burnTime`, allowing early mid-burn rearm.

## 1.6.2

- **Added `InfiniteDrones` (default `true`).** Scans for friendly Q-FD drone `Aircraft` every
  0.5 s and keeps their weapon stations, countermeasures, and fuel topped up so they stay on
  station and do not RTB for low ammo or fuel. Singleplayer only.

## 1.6.1

- **Capacitor `extraCapacitance` fix.** `PowerSupply.SetFullyCharged()` only assigns `maxCharge`
  and ignores `extraCapacitance` (added by capacitor/generator pods), which could pin the gauge
  below actual capacity (e.g. 402 kJ). `PowerSupplyPatch` (`FixedUpdate`) and `PowerSupplyDrawPatch`
  (`DrawPower`) now set `charge = maxCharge + extraCapacitance` directly via reflection.

## 1.6.0

Consolidated release rolling up all `1.5.x` fixes verified against game 0.35 (`Assembly-CSharp.dll`):

- **Q-FD drones (`MountedUnit`) launch again after rearm.** `WeaponStation.Rearm(int)` only rewinds
  `weaponIndex` for `MountedMissile`; `MountedUnit` stations now rewind `weaponIndex` to `0` with
  `AssessAmmo()` + `Updated()`.
- **Capacitor stays full under heavy draw.** Added `PowerSupply.DrawPower` Harmony `Prefix`
  alongside `PowerSupply.FixedUpdate` so `Laser`, `JammingPod`, and `RadarJammer` always draw from
  a full capacitor.
- **JATO post-burn refill & HUD state.** Rearms only after `ignitionDelay + burnTime + 0.5 s`,
  rewinds `weaponIndex` to `0`, clears `ws.Reloading`, and calls `AssessAmmo()`, `AccountAmmo()`,
  and `Updated()`.
- **Hot-path cleanup & weapon audit.** Early-exit `IsExcluded` on empty `WeaponExclusions`,
  replaced `List.Exists` delegate with `HasWeaponType<T>`, and audited all transitive `Weapon`
  and `Countermeasure` subclasses in `Assembly-CSharp.dll`.
- **README & release cleanup.** Fixed manual download URL to point to this fork, consolidated
  fork fixes, and added fork maintainer to Credits.

## 1.5.8

- **Fixed JATO HUD state after refill.** Rewinds `weaponIndex` to `0` and clears `ws.Reloading`
  alongside `AssessAmmo()`, `AccountAmmo()`, and `Updated()` so the station state matches a full
  `WeaponStation.Rearm` immediately without cycling weapons.

## 1.5.7

- **Fixed capacitor getting stuck empty under heavy power draw.** Added a Harmony `Prefix` on
  `PowerSupply.DrawPower` alongside `PowerSupply.FixedUpdate` so the local aircraft's capacitor is
  topped up immediately before every draw as well as every fixed step.

## 1.5.6

- **Fixed Q-FD drones (`MountedUnit`) staying unlaunchable after rearm.** `WeaponStation.Rearm(int)`
  only rewinds its private `weaponIndex` cursor for `MountedMissile`, so after the last drone
  launched, `MountedUnit.Rearm` respawned the drones on the pylon with full ammo but left
  `weaponIndex` parked past `Weapons.Count`. `weaponIndex` is now rewound to `0` (followed by
  `AssessAmmo()` and `Updated()`) after rearming a `MountedUnit` station.

## 1.5.5

- **Hot-path cleanup & weapon audit:** early-exit `IsExcluded` when `WeaponExclusions` is empty and
  replace `List.Exists` delegate check in `Update()` with `IsJatoStation(ws)` to eliminate per-frame
  allocations. Audited all `Weapon` and `Countermeasure` subclasses in `Assembly-CSharp.dll`
  (`ChaffEjector`, `FlareEjector`, `RadarJammer`, `Gun`, `JammingPod`, `Laser`, `MissileLauncher`,
  `MountedJATO`, `MountedMissile`, `MountedRadar`, `MountedTroops`, `MountedUnit`, `SlingloadHook`,
  `SpecialFlareEjector`, `SpecialSmokeEjector`, `UnitCargo`) — all expendable armaments and
  power-draw systems are covered.
- **README cleanup:** fixed manual download link to point to this fork, consolidated `v1.5.4` under
  `Fork fixes`, and added fork maintainer to Credits.

## 1.5.4

- **Capacitor and Q-FD weapons now treated like lasers:** electrical capacitor is pinned at 100% 
  via `InfiniteECM` (already active by default), and per-station rearm loop now ensures Q-FD 
  (A2A/A2G) weapon types also receive infinite ammo refills when empty, analogous to laser 
  capacitor treatment. Previously these weapon types were not being refilled in the per-station 
  loop.

## 1.5.3

- **JATO counter refreshes after the refill.** The cockpit weapon status updates only from
  `WeaponStation.OnUpdated`, and the JATO refill bypassed it, so the counter kept showing 0
  after the rocket was armed again. The station is now notified (`Updated()`) right after the
  refill. The 0 shown at ignition is still the game's own accounting while the rocket burns —
  with 1.5.2 the refill waits for that burn to end, and now the display follows it.

## 1.5.2

- **JATO refills after its burn, and can never run infinitely.** Instead of excluding JATO
  outright, a fired JATO station is rearmed only once its burn is over: the mod records
  `ignitionDelay + burnTime + 0.5 s` (both private fields, read once by reflection) the first
  time it sees the rocket spent, and rearms after that deadline. Mid-burn rearm is impossible,
  so the boost always ends; once refilled it arms again for the next trigger.
- `WeaponExclusions` now defaults to empty (JATO no longer needs excluding). It still works
  for any other weapon you want the mod to leave alone.

## 1.5.1

- **JATO no longer boosts forever.** `MountedJATO.Rearm` sets `fired = false` and `ammo = 1`, so the
  rearm loop restarted the rocket while its `Thrust` coroutine was still burning. New
  `WeaponExclusions` config (default `JATO`) lists case-insensitive substrings matched against the
  weapon type name and `WeaponInfo.weaponName`; excluded stations are never rearmed, so the rocket
  burns its normal time and cuts off. Infinite ammo still applies to everything else. Add or remove
  tokens to include or exclude other weapons.

## 1.5.0

- **Game 0.35 cargo rework: dropped cargo refills again.** 0.35 replaced `MountedCargo` with
  `UnitCargo` bays — deploying a carried unit removes it from the bay permanently, and
  `Weapon.Rearm` is a no-op for `UnitCargo`, so the old restore path (re-enable pod + reset
  `weaponIndex`) has nothing to act on. Cargo stations now rebuild each bay from its own
  definition list (`GetCargoDefinitions()` still holds the full original load after deployment):
  snapshot, clear, re-add every unit, re-derive ammo via the game's own private `UpdateAmmo`,
  rewind `weaponIndex`, then let station `Rearm(0)` recompute totals. The existing
  wait-for-all-cargo-stations-empty + `CargoReloadDelay` separation guard is unchanged.
  Built and checked against game 0.35.2. (Fork release by shadow01148.)

## 1.4.0

- **New `InfiniteECM` toggle (default on): the capacitor stays pinned at exactly 100%.** The ECM
  jammer is a `Countermeasure`, but its `ammo` is a constant 1 and it never overrides
  `Countermeasure.Rearm`, so the rearm loop was a no-op for it. What actually runs down is the
  shared electrical capacitor — `RadarJammer.Fire()` draws from it every frame it is held, and
  `PowerSupply.GetPowerAvailable` curves off as charge falls, fading the jamming. Implemented as a
  Harmony prefix on `PowerSupply.FixedUpdate` rather than a call from `Update`: the cockpit
  CAPACITOR gauge only refreshes on `onChargeChanged`, which fires from inside `FixedUpdate` after
  that step's draw, so topping up anywhere else leaves the readout flickering at 98–99% while
  jamming. Scoped by reference to the local aircraft, so AI keep their normal power budget.
  (Harmony ships with BepInEx 5 — no new dependency.)
- **Dropped cargo can be released more than once.** 1.3.1 restored the pods and their ammo count but
  they still would not drop again. `WeaponStation.LaunchMount` fires `Weapons[weaponIndex]` then
  increments, and returns immediately once `weaponIndex >= Weapons.Count`; `WeaponStation.Rearm`
  only rewinds that cursor inside its `MountedMissile` branch, and cargo takes the other branch. The
  cursor stayed parked past the end forever. It is private, so it is now rewound by reflection after
  a cargo rearm, with a load-time warning if the field ever disappears.
- **Cargo no longer respawns into the path of the pod behind it.** Cargo reappears *on the pylon*,
  so replenishing a station the moment it emptied could put a pod back in the way of one still
  queued to drop — release B, B respawns, release A, A strikes B on the way out and damages the
  aircraft. Cargo now waits until **every** cargo station on the airframe is clear (pods are often
  one-per-station, so a per-station check was not enough), then waits out the new
  **`CargoReloadDelay`** (default 1s) so the last one falling away has separated. Cargo also ignores
  `KeepConsumablesTopped` outright — instant top-up is precisely the collision case. An explicit
  per-type entry in `WeaponReloadTimers` still overrides the delay.

## 1.3.1

- **No more "Refueled by …" spam on the HUD.** `Aircraft.SetFuelLevel` only prints the action
  report when the refueler is non-null, so we now pass `null` — the same call the game itself makes
  when setting fuel at spawn. Tanks still fill; the message is gone entirely.
- **Fixed the perpetual refuel loop.** If `FuelRefillTarget` sat at or barely above `FuelThreshold`,
  the tanks refilled to exactly the trigger point and re-triggered on the next frame — refueling
  every frame forever. The refill target is now floored at `FuelThreshold + 5%`.
- **Dropped cargo can actually be used again.** 1.3.0 restored cargo visually but it stayed
  unusable. `MountedCargo.Fire()` sets `ammo = 0`, and `MountedCargo.Rearm` never puts it back — it
  only re-enables the GameObject and restores mass/drag/RCS. `WeaponStation.AccountAmmo()` sums the
  raw `ammo` field, so the station still reported `Ammo == 0`, and `WeaponStation.Ready()` requires
  `Ammo > 0` — the pod reappeared on the pylon and could never be dropped again. `GetAmmoLoaded()`
  *is* overridden correctly (`fired ? 0 : 1`), so the field is now re-derived from it after rearm.

## 1.3.0

- **Fixes the mod being completely dead on Nuclear Option v0.34.0.** The patch changed
  `WeaponStation.Rearm()` to `WeaponStation.Rearm(int ammoToRearm)`. The old compiled call site
  referenced an overload that no longer exists, so Mono threw `MissingMethodException` on entry to
  `Update()` — which aborted the *entire* update body. That is why weapons, countermeasures **and**
  fuel all stopped at once rather than just ammo. It was invisible in `LogOutput.log` because
  BepInEx's `WriteUnityLog` defaults to `false`, so the exception never reached the file.
  The new argument is a **quantity to add**, not a target, and the belt-gun path does
  `ammo + ammoToRearm` with no clamp — so we pass the deficit (`FullAmmo - Ammo`). Passing
  `FullAmmo` would overfill any station that was not already empty.
- **Dropped cargo (ammo boxes / pods) is now restored.** Cargo stations were previously skipped
  outright. `MountedCargo.Rearm` re-enables the jettisoned object and restores the hardpoint's
  mass, drag and RCS. Jettisoned drop *tanks* are unaffected — they are `FuelTank` components, not
  weapon stations, and are gone once released; the fuel path refills the tanks that remain.
- **No longer constructs a phantom `Unit` every frame.** `Unit` is a `NetworkBehaviour`, so
  `new Unit { ... }` produced a component with no GameObject — Unity logged a "created using the
  'new' keyword" warning each frame and handed the game an object its own null checks treat *as*
  null. The player's own aircraft (an `Aircraft`, which derives from `Unit`) is now the instigator.
- **The scene gate can no longer silently kill the mod.** `Update()` previously returned early
  unless a flag set by `sceneLoaded` matched `"GameWorld"`, and that flag was reassigned on *every*
  scene load. v0.34.0's `MapLoader` returns `AlreadyLoaded` and fires no `sceneLoaded` event when
  switching missions in-world, which would strand the flag. The scene hook now only clears stale
  reload deadlines; `GameManager.GetLocalAircraft` is the real gate, as it already returns false
  outside a flight. Fail-soft instead of fail-dead.

## 1.1.0

- **Rearms ALL weapon stations, not just the currently selected one.** Previously, linked guns on
  multi-weapon mounts and any station not currently selected by the player would run dry and never
  refill. Now every station on `aircraft.weaponStations` is checked and rearmed when empty. This
  also covers AI-gunner stations on multi-crew aircraft — the gunner's gun now refills even though
  the player never selects it.
- **Rearms ALL countermeasure dispensers.** The original implementation only rearmed the active
  countermeasure. All dispensers (via `GetComponentsInChildren<Countermeasure>`) now refill
  individually when empty.
- **Switched entry point to `GameManager.GetLocalAircraft`.** Replaced the brittle
  `GameObject.Find("Player(Clone)")` + `GetComponent<Player>()` chain with the MP-aware
  `GameManager.GetLocalAircraft(out Aircraft aircraft)` call — this is the correct API for
  accessing the local player's aircraft and is null-safe across scene transitions.
- **Added `KeepConsumablesTopped` toggle** (`General/KeepConsumablesTopped`, default `false`).
  When enabled, all stations and countermeasures are topped up the moment any ammo drops below
  full, rather than waiting for zero. Useful for sustained fire drills.
- **Louder singleplayer-only messaging.** The load log now reads:
  `"Infinite Ammo v1.1.0 loaded — SINGLEPLAYER ONLY. Rearm/refuel writes are ignored on multiplayer servers."`

## 1.0.0

- Initial faithful BepInEx 5 port of DaBlackPantha's MelonLoader "Infinite Ammo" mod.
- Config: `InfiniteWeapons`, `InfiniteCountermeasures`, `InfiniteFuel`, `FuelThreshold`,
  `FuelRefillTarget`, `VerboseLogging`.
- Fixed the fuel-refill trigger: the original compared the wrong value (`fuelLevel` setpoint
  instead of `GetFuelLevel()` actual ratio), so tanks never topped up after spawn. This port
  uses `GetFuelLevel()` as the trigger and writes `fuelLevel` as the refill target.
