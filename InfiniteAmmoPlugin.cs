using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using NuclearOption.Networking;

namespace InfiniteAmmoBepInEx
{
    // Faithful BepInEx 5 port of "Infinite Ammo" by DaBlackPantha (originally a MelonLoader mod).
    // Singleplayer only — rearm/refuel writes are server-authoritative and ignored on multiplayer servers.
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class InfiniteAmmoPlugin : BaseUnityPlugin
    {
        public const string PluginGuid    = "com.dablackpantha.infiniteammo";
        public const string PluginName    = "Infinite Ammo";
        public const string PluginVersion = "1.6.6";

        // Original mod only acted while this scene was active.
        private const string TargetScene = "GameWorld";

        // Per-ammo-type reload timers (seconds to wait after a station runs dry before rearming).
        // Bound lazily the first time each ammo type is seen, so the .cfg lists exactly the weapons
        // and countermeasures you actually fly with. 0 = rearm instantly (original behavior).
        private const string WeaponTimerSection = "WeaponReloadTimers";
        private const string CmTimerSection     = "CountermeasureReloadTimers";
        private readonly Dictionary<string, ConfigEntry<float>> _weaponTimers = new Dictionary<string, ConfigEntry<float>>();
        private readonly Dictionary<string, ConfigEntry<float>> _cmTimers     = new Dictionary<string, ConfigEntry<float>>();

        // Per-station / per-dispenser pending rearm deadlines (Time.time at which the reload fires).
        // Keyed by the live object so two stations of the same type reload independently.
        private readonly Dictionary<WeaponStation, float> _weaponDeadlines = new Dictionary<WeaponStation, float>();
        private readonly Dictionary<Countermeasure, float> _cmDeadlines    = new Dictionary<Countermeasure, float>();

        // Built lazily inside OnGUI (GUI.skin is only valid there).
        private GUIStyle _countdownStyle;

        // WeaponStation.weaponIndex is private and is the cursor LaunchMount walks through a cargo
        // station's pods. Nothing public rewinds it, so cargo is one-shot without reflection.
        private static readonly System.Reflection.FieldInfo WeaponIndexField =
            typeof(WeaponStation).GetField("weaponIndex",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        // Game 0.35 cargo rework: UnitCargo.UpdateAmmo() is private and re-derives `ammo` from the live
        // carried-units list (and re-points shownDefinition).
        private static readonly System.Reflection.MethodInfo UnitCargoUpdateAmmoMethod =
            typeof(UnitCargo).GetMethod("UpdateAmmo",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        // The local aircraft's power supply, republished every Update; null when ECM is off or we
        // are not in a flight. Read by PowerSupplyPatch below.
        private static PowerSupply _localPower;

        private Harmony _harmony;

        private ConfigEntry<bool>  _enableWeapons;
        private ConfigEntry<bool>  _enableCountermeasures;
        private ConfigEntry<bool>  _enableFuel;
        private ConfigEntry<bool>  _enableEcm;
        private ConfigEntry<bool>  _enableDrones;
        private readonly HashSet<Aircraft> _trackedDrones = new HashSet<Aircraft>();
        private readonly HashSet<string> _loggedDroneNames = new HashSet<string>();
        // Captured once from Encyclopedia so drones can be matched by definition reference
        // (the game's own asset identity) instead of a display name.
        private static AircraftDefinition _droneDefinition;
        private float _nextDroneScan;
        private ConfigEntry<float> _fuelThreshold;
        private ConfigEntry<float> _fuelRefillTarget;
        private ConfigEntry<bool>  _keepTopped;
        private ConfigEntry<float> _reloadTimer;
        private ConfigEntry<float> _cargoDelay;
        private ConfigEntry<string> _weaponExclusions;
        private ConfigEntry<bool>  _verbose;
        private ConfigEntry<bool>  _showCountdown;

        private void Awake()
        {
            _enableWeapons         = Config.Bind("General", "InfiniteWeapons",         true,  "Rearm ALL weapon stations (including linked guns and AI-gunner stations) when they run dry. Singleplayer only.");
            _enableCountermeasures = Config.Bind("General", "InfiniteCountermeasures", true,  "Rearm ALL countermeasure dispensers (flares, chaff, etc.) when they run dry. Singleplayer only.");
            _enableFuel            = Config.Bind("General", "InfiniteFuel",            true,  "Refuel when fuel reaches the threshold.");
            _enableEcm             = Config.Bind("General", "InfiniteECM",             true,  "Pin the aircraft's electrical capacitor at 100% so the ECM jammer never runs down. Note the capacitor is shared, so this also keeps every other electrical system fully supplied. Singleplayer only.");
            _enableDrones          = Config.Bind("General", "InfiniteDrones",          true,  "Rearm and refuel friendly AI Q-4D Hammerhead drone aircraft so they stay on station and do not RTB for ammo/fuel. Singleplayer only.");
            _fuelThreshold         = Config.Bind("General", "FuelThreshold",           0.05f, "Refuel when the ACTUAL fuel ratio (0..1) drops to/below this. Default 0.05 (5%).");
            _fuelRefillTarget      = Config.Bind("General", "FuelRefillTarget",        0.10f, "Top the tanks back up to this ratio (0..1) when refueling. Default 0.10 (10%). Set to 1.0 for full tanks. Keep this above FuelThreshold.");
            _keepTopped            = Config.Bind("General", "KeepConsumablesTopped",   false, "When true, top up ANY station/countermeasure that is below full every frame (counters never appear to drop). When false (default), only refill when fully empty. Singleplayer only.");
            _reloadTimer           = Config.Bind("General", "ReloadTimer",             0f,    "Global seconds to wait after ANY station/dispenser runs dry before rearming it. Applies to every ammo type unless overridden by a per-type entry in the WeaponReloadTimers/CountermeasureReloadTimers sections. 0 = rearm instantly (original behavior). Singleplayer only.");
            _cargoDelay            = Config.Bind("General", "CargoReloadDelay",        1f,    "Seconds to wait after the LAST cargo item on the aircraft is released before respawning any of it. Cargo reappears on the pylon, so replenishing too eagerly drops a pod into the path of the one behind it. Cargo always waits for every cargo station to be empty and ignores KeepConsumablesTopped; a per-type entry in WeaponReloadTimers still overrides this. Singleplayer only.");
            _weaponExclusions      = Config.Bind("General", "WeaponExclusions",        "","Comma-separated substrings of weapon type or weapon names that are NEVER rearmed. Empty by default: JATO is handled specially (it refills only after its burn finishes, so it can never run infinitely). Add a token to exclude a weapon entirely.");
            _verbose               = Config.Bind("Debug",   "VerboseLogging",          false,"Log every rearm/refuel action (the original's debug logs were empty stubs).");
            _showCountdown         = Config.Bind("Debug",   "ShowReloadCountdown",     false, "Draw an on-screen overlay (top-left) listing each pending reload and the seconds remaining until it fires. Singleplayer only.");

            _harmony = new Harmony(PluginGuid);
            _harmony.PatchAll(typeof(PowerSupplyPatch));
            _harmony.PatchAll(typeof(PowerSupplyDrawPatch));

            // The one thing here that can break silently on a game update: if WeaponStation renames
            // or removes weaponIndex, the lookup returns null, cargo goes back to being single-use
            // and nothing else misbehaves. Say so once at load rather than leaving it to be
            // rediscovered in the air. (PatchAll above throws loudly on its own if PowerSupply moves.)
            if (WeaponIndexField == null)
                Logger.LogWarning("WeaponStation.weaponIndex not found — dropped cargo will rearm but stay single-use. The game's WeaponStation layout likely changed; this mod needs an update.");

            SceneManager.sceneLoaded += OnSceneLoaded;
            Logger.LogInfo($"{PluginName} v{PluginVersion} loaded — SINGLEPLAYER ONLY. Rearm/refuel writes are server-authoritative and are ignored on multiplayer servers.");
        }

        private void OnDestroy()
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
            _localPower = null;
            _trackedDrones.Clear();
            _harmony?.UnpatchSelf();
        }

        // Mirrors the original OnSceneWasLoaded(buildIndex, sceneName) gate.
        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            // Only reset on a fresh GameWorld load — an additive/unrelated scene load must NOT wipe
            // the in-progress reload countdowns of the flight that's already running.
            //
            // This deliberately does NOT latch a "scene is loaded" flag that Update() gates on.
            // v0.34.0's MapLoader returns AlreadyLoaded and fires NO sceneLoaded event when you
            // switch missions/maps inside the world, so any such flag goes stale and silently
            // kills the whole mod with zero log output. GetLocalAircraft() below is the real
            // gate — it already returns false in menus. Worst case here is stale deadlines
            // (fail-soft) rather than a dead plugin (fail-dead).
            if (scene.name == TargetScene)
            {
                _weaponDeadlines.Clear();
                _cmDeadlines.Clear();
                _jatoDeadlines.Clear();
                _trackedDrones.Clear();
                _nextDroneScan = 0f;
            }
        }

        private void Update()
        {
            // Cleared first so the ECM patch goes dormant the moment we leave a flight, rather than
            // holding a stale supply from the previous aircraft.
            _localPower = null;
            if (!GameManager.GetLocalAircraft(out Aircraft aircraft) || aircraft == null)
            {
                // No aircraft to possess (dead, ejected, spectating a drone): keep friendly
                // drones rearmed anyway, keyed off the player's HQ instead of a local airframe.
                if (_enableDrones.Value && GameManager.GetLocalHQ(out var hq) && hq != null)
                    UpdateDrones(null, hq);
                return;
            }

            // The instigator is only ever used for attribution ("Chaff rearmed by {unitName}").
            // Unit is a NetworkBehaviour, so `new Unit { ... }` built a component with no
            // GameObject — Unity logs a "created using the 'new' keyword" warning every frame and
            // hands the game an object its own null checks treat AS null. Aircraft derives from
            // Unit, so the player's own aircraft is a real, live instigator for free.
            Unit instigator = aircraft;

            // --- Weapons: loop ALL stations (covers linked guns and AI-gunner stations) ---
            if (_enableWeapons.Value)
            {
                // Cargo respawns ON the pylon, so replenishing a station the moment IT empties can
                // put a pod back into the path of one still queued behind it: drop B, B respawns,
                // drop A, A strikes B on the way out. Pods are also commonly one-per-station, so a
                // per-station empty check is not enough — hold off until every cargo station on the
                // airframe is clear, then wait out CargoReloadDelay so the last one falling away has
                // separated. GetAmmoLoaded() reads the live per-weapon state (fired ? 0 : 1) rather
                // than the cached Ammo field, so this needs no AccountAmmo pre-pass.
                bool cargoAloft = false;
                foreach (var s in aircraft.weaponStations)
                    if (s != null && s.Cargo && s.GetAmmoLoaded() > 0) { cargoAloft = true; break; }

                foreach (var ws in aircraft.weaponStations)
                {
                    // Cargo stations are NOT skipped: game 0.35 reworked cargo into UnitCargo bays
                    // (one Weapon per bay, each carrying a list of CarriedUnits it deploys one by one).
                    // Refilling them is handled separately below (RefillCargo) — Weapon.Rearm is a
                    // no-op for UnitCargo, so the station Rearm() call only recomputes ammo totals.
                    // Note: jettisoned drop TANKS are not stations at all (FuelTank MonoBehaviours
                    // in aircraft.fuelTanks) — once released they are gone, and the fuel path just
                    // refills whichever tanks remain on the airframe.
                    if (ws == null) continue;

                    // WeaponStation.Ammo/FullAmmo are CACHED ints. The game only recomputes them
                    // (via AccountAmmo) for a station that is actively firing or selected — and on
                    // the client path UpdateLastFired just does "Ammo -= roundsFired", which can drift.
                    // So a linked / non-selected gun stays at a stale, non-zero Ammo even when its
                    // real per-weapon ammo is empty, and an "== 0" test never fires for it (the bug:
                    // only the selected gun refilled). Recompute from the live per-weapon ammo first
                    // so empty detection is accurate for EVERY station.
                    ws.AccountAmmo();
                    if (ws.FullAmmo <= 0) continue;

                    // Exclusion list (empty by default). Excluded stations are left alone entirely.
                    if (IsExcluded(ws))
                    {
                        _weaponDeadlines.Remove(ws);
                        continue;
                    }

                    // JATO: MountedJATO.Rearm sets fired=false and ammo=1, so rearming it while its
                    // Thrust coroutine is still burning restarts the rocket and the boost never ends.
                    // Rearm it only once the burn is over (ignition delay + burn time + margin), so
                    // each rocket gets one normal burn and then refills for the next trigger.
                    if (HasWeaponType<MountedJATO>(ws))
                    {
                        HandleJato(ws);
                        _weaponDeadlines.Remove(ws);
                        continue;
                    }

                    // Cargo deliberately ignores KeepConsumablesTopped — topping it up mid-salvo is
                    // exactly the collision above.
                    bool needs = ws.Cargo
                        ? !cargoAloft
                        : (_keepTopped.Value ? ws.Ammo < ws.FullAmmo : ws.Ammo <= 0);
                    if (!needs)
                    {
                        // Refilled (by us or otherwise) — cancel any pending reload.
                        _weaponDeadlines.Remove(ws);
                        continue;
                    }

                    string weaponName = WeaponName(ws);
                    float timer;
                    if (ws.Cargo)
                    {
                        // Cargo never rearms instantly and does not follow the global ReloadTimer —
                        // it needs separation time. An explicit per-type entry still wins.
                        float perType = GetTimer(_weaponTimers, WeaponTimerSection, weaponName);
                        timer = perType < 0f ? _cargoDelay.Value : perType;
                    }
                    else
                    {
                        // KeepConsumablesTopped means "instant top-up": it overrides the reload delay
                        // so ammo never visibly sits below full waiting on a timer.
                        timer = _keepTopped.Value ? 0f : ResolveTimer(_weaponTimers, WeaponTimerSection, weaponName);
                    }
                    if (!ReadyToRearm(_weaponDeadlines, ws, timer))
                        continue;

                    int before = ws.Ammo;
                    if (ws.Cargo)
                    {
                        // Game 0.35 cargo rework: a cargo station's Weapons are UnitCargo bays.
                        // Deploying removes the CarriedUnit from the bay for good, and Weapon.Rearm
                        // is a no-op for UnitCargo — so there is nothing to "re-enable". Refill by
                        // rebuilding each bay from its own definition list (deploying never removes
                        // entries from GetCargoDefinitions(), so the full original load is still
                        // there to copy), then let station Rearm(0) recompute FullAmmo/Ammo totals.
                        RefillCargoStation(ws);
                    }
                    else
                    {
                        // Game v0.34.0 changed Rearm() -> Rearm(int ammoToRearm). The arg is a QUANTITY
                        // TO ADD, not a target, and the belt-gun path does `ammo + ammoToRearm` with no
                        // clamp to capacity — so pass the deficit. Passing FullAmmo overfills any station
                        // that isn't already empty.
                        // ponytail: Rearm splits the amount evenly across Weapons.Count, which is exact
                        // only when the whole station is dry (the default Ammo <= 0 path). With
                        // KeepConsumablesTopped, an unevenly-drained multi-gun station can overshoot on
                        // one barrel; it self-corrects over frames. Rearm each Weapon individually if
                        // that ever actually matters.
                        ws.Rearm(ws.FullAmmo - before);
                        if (HasWeaponType<MountedUnit>(ws))
                        {
                            // WeaponStation.Rearm only rewinds weaponIndex for MountedMissile, leaving
                            // MountedUnit (Q-4D drones) parked past the end and unlaunchable after rearm.
                            WeaponIndexField?.SetValue(ws, 0);
                            ws.AssessAmmo();
                            ws.Updated();
                        }
                    }

                    Verbose($"Rearmed {aircraft.definition.name}'s {weaponName} ({before}/{ws.FullAmmo} -> {ws.Ammo})");
                }
            }
            else if (_weaponDeadlines.Count > 0) _weaponDeadlines.Clear();  // feature off mid-flight: drop stale deadlines

            // --- Countermeasures: enumerate ALL dispensers on the aircraft ---
            // Note: Countermeasure.maxAmmo is private in subclasses (set from initial ammo in Awake).
            // Rearm() is virtual and already no-ops when already full, so calling it when
            // KeepConsumablesTopped is true is safe and correct even without a public FullAmmo.
            if (_enableCountermeasures.Value)
            {
                foreach (var cm in aircraft.GetComponentsInChildren<Countermeasure>(true))
                {
                    if (cm == null) continue;
                    // When topping: call Rearm() unconditionally (it no-ops when already full).
                    // When not topping: only call when fully empty.
                    bool needs = _keepTopped.Value ? true : cm.ammo == 0;
                    if (!needs)
                    {
                        _cmDeadlines.Remove(cm);
                        continue;
                    }

                    float timer = _keepTopped.Value ? 0f : ResolveTimer(_cmTimers, CmTimerSection, CmName(cm));
                    if (!ReadyToRearm(_cmDeadlines, cm, timer))
                        continue;

                    cm.Rearm(aircraft, instigator);
                    Verbose($"Rearmed {aircraft.definition.name}'s {cm.displayName} countermeasure.");
                }
            }
            else if (_cmDeadlines.Count > 0) _cmDeadlines.Clear();  // feature off mid-flight: drop stale deadlines

            // Drop deadlines whose station/dispenser is gone after a mid-flight respawn/aircraft swap, so
            // the overlay never shows frozen ghost rows and stale objects aren't kept alive by the map.
            // WeaponStation is a plain (non-Unity) class, so detect it by absence from the live list;
            // Countermeasure is a Component, so a destroyed one reads == null via Unity's override.
            PruneAbsent(_weaponDeadlines, aircraft.weaponStations);
            PruneAbsent(_jatoDeadlines, aircraft.weaponStations);
            PruneDead(_cmDeadlines);

            // --- Fuel ---
            // IMPORTANT: aircraft.fuelLevel is NOT the current fuel gauge. It is the target fill ratio
            // that Refuel() tops the tanks up to (SetFuelLevel calls fuelTank.Refuel(fuelLevel)), and it
            // is set once at spawn — it does not drop as you burn fuel. The original mod compared this
            // setpoint to the threshold, so it never fired once the plane spawned with more than the
            // threshold's worth of fuel — that's the "won't refill" bug. The real current ratio is
            // GetFuelLevel() (sum of tank levels / capacity). We trigger off that, then write our desired
            // target into fuelLevel so Refuel fills the tanks back up to it.
            if (_enableFuel.Value)
            {
                float currentFuel = aircraft.GetFuelLevel();
                if (currentFuel <= _fuelThreshold.Value)
                {
                    // Always leave headroom above the trigger. If FuelRefillTarget is configured at
                    // or barely above FuelThreshold, the tanks refill to exactly the trigger point
                    // and re-trigger on the very next frame — a permanent refuel loop.
                    // ponytail: fixed 5% floor rather than a config knob; it only ever engages on a
                    // setting that was already broken.
                    float target = Mathf.Max(_fuelRefillTarget.Value, _fuelThreshold.Value + 0.05f);
                    aircraft.fuelLevel = target;
                    // NOT `instigator`. Aircraft.SetFuelLevel prints "Refueled by <name>" to the HUD
                    // for 5s whenever the refueler is non-null, so every top-up spammed the action
                    // report. Passing null takes the same code path (the game itself calls
                    // SetFuelLevel(null) on spawn) minus the message.
                    aircraft.Refuel(null);
                    Verbose($"Refueled {aircraft.definition.name} from {currentFuel:P0} up to {target:P0}");
                }
            }

            // --- ECM ---
            // RadarJammer is a Countermeasure, but its ammo is a constant 1 and Countermeasure.Rearm
            // is an empty base method it never overrides — so the loop above does nothing for it.
            // What actually depletes is the shared electrical capacitor: RadarJammer.Fire() calls
            // powerSupply.DrawPower(powerUsage) every frame it's held, and PowerSupply.GetPowerAvailable
            // curves off as charge falls, so jamming intensity fades.
            //
            // Only publish WHICH supply to top up here; PowerSupplyPatch does the topping. Refilling
            // from Update leaves the cockpit gauge showing 98-99% while jamming: ChargeIndicator is
            // event-driven off onChargeChanged, which PowerSupply fires from inside FixedUpdate
            // AFTER that step's draw. The patch runs before the body so the event carries a full
            // capacitor. Scoped by reference so AI aircraft keep their normal power budget.
            _localPower = _enableEcm.Value ? aircraft.GetPowerSupply() : null;

            // --- Drones: keep friendly Q-4D drones armed and fueled to prevent ammo/fuel RTB ---
            if (_enableDrones.Value)
                UpdateDrones(aircraft, aircraft.NetworkHQ);
            else if (_trackedDrones.Count > 0)
                _trackedDrones.Clear();
        }

        // Matches the 0.35 UCAV (Q-4D Hammerhead, internal UCAV1) by definition reference first:
        // that reference is the game's own asset identity and survives name/localisation changes.
        // The unit name stays as a fallback for definitions not present in Encyclopedia.
        private static bool IsFriendlyDrone(Aircraft a)
        {
            if (a == null || a.definition == null) return false;

            if (_droneDefinition == null)
            {
                var enc = Encyclopedia.i;
                if (enc != null && enc.aircraft != null)
                {
                    foreach (var def in enc.aircraft)
                    {
                        if (def == null || string.IsNullOrEmpty(def.unitName)) continue;
                        if (def.unitName.IndexOf("Q-4D", System.StringComparison.OrdinalIgnoreCase) >= 0
                         || def.unitName.IndexOf("Hammerhead", System.StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            _droneDefinition = def;
                            break;
                        }
                    }
                }
            }
            if (_droneDefinition != null && ReferenceEquals(a.definition, _droneDefinition)) return true;

            string name = a.definition.unitName;
            return !string.IsNullOrEmpty(name)
                && (name.IndexOf("Q-4D", System.StringComparison.OrdinalIgnoreCase) >= 0
                 || name.IndexOf("Hammerhead", System.StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private void UpdateDrones(Aircraft local, FactionHQ hq)
        {
            if (hq == null) return;
            if (Time.time >= _nextDroneScan)
            {
                _nextDroneScan = Time.time + 0.5f;
                _trackedDrones.Clear();
                foreach (var a in FindObjectsOfType<Aircraft>())
                {
                    if (a == null || a == local || a.NetworkHQ != hq) continue;
                    if (!IsFriendlyDrone(a)) continue;
                    _trackedDrones.Add(a);
                    if (_loggedDroneNames.Add(a.definition.unitName ?? a.name) && _verbose.Value)
                        Verbose($"Tracking friendly drone {a.name} ({a.definition.unitName}, "
                            + $"matched by {(ReferenceEquals(a.definition, _droneDefinition) ? "definition reference" : "name")}).");
                }
            }

            List<Aircraft> dead = null;
            foreach (var d in _trackedDrones)
            {
                if (d == null) { (dead ?? (dead = new List<Aircraft>())).Add(d); continue; }

                if (d.weaponStations != null)
                {
                    foreach (var ws in d.weaponStations)
                    {
                        if (ws == null) continue;
                        ws.AccountAmmo();
                        // Ammo is the cached sum of the raw weapon fields; GetAmmoLoaded() is the
                        // live state the HUD readout uses. Either one being empty means the
                        // station needs a refill, otherwise a stale cache can leave the HUD at
                        // "0 / N" forever while this loop thinks the station is full.
                        int loaded = ws.GetAmmoLoaded();
                        if (ws.FullAmmo > 0 && (ws.Ammo <= 0 || loaded <= 0))
                        {
                            int before = ws.Ammo;
                            // Same treatment as the player's aircraft: UnitCargo bays must be
                            // rebuilt (Weapon.Rearm is a no-op for them), everything else rearms.
                            if (ws.Cargo)
                            {
                                RefillCargoStation(ws);
                            }
                            else
                            {
                                ws.Rearm(Mathf.Max(ws.FullAmmo - ws.Ammo, ws.FullAmmo - loaded));
                                if (HasWeaponType<MountedUnit>(ws))
                                {
                                    WeaponIndexField?.SetValue(ws, 0);
                                    ws.AssessAmmo();
                                }
                                ws.Updated();
                            }
                            if (_verbose.Value) Verbose($"  rearmed {WeaponName(ws)} ({before} -> {ws.Ammo})");
                        }
                    }
                }

                foreach (var cm in d.GetComponentsInChildren<Countermeasure>(true))
                    if (cm != null && cm.ammo == 0)
                        cm.Rearm(d, d);

                if (d.GetFuelLevel() <= _fuelThreshold.Value)
                {
                    d.fuelLevel = Mathf.Max(_fuelRefillTarget.Value, _fuelThreshold.Value + 0.05f);
                    d.Refuel(null);
                }
            }
            if (dead != null)
                foreach (var d in dead) _trackedDrones.Remove(d);
        }

        // Per-station time at which a fired JATO may be rearmed (end of its burn).
        private readonly Dictionary<WeaponStation, float> _jatoDeadlines = new Dictionary<WeaponStation, float>();

        private static readonly System.Reflection.FieldInfo JatoIgnitionDelayField =
            typeof(MountedJATO).GetField("ignitionDelay",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        private static readonly System.Reflection.FieldInfo JatoBurnTimeField =
            typeof(MountedJATO).GetField("burnTime",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        private static bool HasWeaponType<T>(WeaponStation ws) where T : Weapon
        {
            if (ws.Weapons == null) return false;
            foreach (var w in ws.Weapons)
                if (w is T) return true;
            return false;
        }

        private void HandleJato(WeaponStation ws)
        {
            if (JatoIgnitionDelayField == null || JatoBurnTimeField == null) return;

            bool anyFired = false;
            foreach (var w in ws.Weapons)
            {
                if (!(w is MountedJATO jato)) continue;
                // Still armed (never fired / already refilled): nothing to do.
                if (jato.GetAmmoLoaded() > 0)
                {
                    _jatoDeadlines.Remove(ws);
                    return;
                }
                anyFired = true;
            }

            if (!anyFired) return;

            if (!_jatoDeadlines.TryGetValue(ws, out float due))
            {
                float burn = 0f;
                foreach (var w in ws.Weapons)
                {
                    if (!(w is MountedJATO jato)) continue;
                    float delay = (float)JatoIgnitionDelayField.GetValue(jato);
                    float duration = (float)JatoBurnTimeField.GetValue(jato);
                    burn = Mathf.Max(burn, delay + duration);
                }

                float extra = GetTimer(_weaponTimers, WeaponTimerSection, WeaponName(ws));
                if (extra < 0f) extra = _reloadTimer.Value;

                // +0.5s margin so the last fixed step and particle shutdown finish before Rearm.
                _jatoDeadlines[ws] = Time.time + burn + 0.5f + Mathf.Max(0f, extra);
                return;
            }

            if (Time.time < due) return;

            _jatoDeadlines.Remove(ws);
            foreach (var w in ws.Weapons)
                if (w is MountedJATO jato) jato.Rearm(1, ws);
            WeaponIndexField?.SetValue(ws, 0);
            ws.AssessAmmo();
            ws.AccountAmmo();
            ws.Reloading = false;
            ws.Updated();
            Verbose("JATO burn finished; rearmed " + WeaponName(ws) + ".");
        }

        // True when any weapon on this station matches a token of WeaponExclusions, by type name
        // (MountedJATO) or by WeaponInfo name. Tokens are case-insensitive substrings; empty ones ignored.
        private bool IsExcluded(WeaponStation ws)
        {
            if (_weaponExclusions == null || string.IsNullOrWhiteSpace(_weaponExclusions.Value)
                || ws == null || ws.Weapons == null) return false;

            var tokens = _weaponExclusions.Value.Split(',');
            foreach (var w in ws.Weapons)
            {
                if (w == null) continue;
                string typeName = w.GetType().Name;
                string infoName = w.info != null ? w.info.weaponName : null;
                foreach (var raw in tokens)
                {
                    string token = raw.Trim();
                    if (token.Length == 0) continue;
                    if (typeName.IndexOf(token, System.StringComparison.OrdinalIgnoreCase) >= 0
                        || (!string.IsNullOrEmpty(infoName)
                            && infoName.IndexOf(token, System.StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        // Rebuilds one UnitCargo bay to its original load: snapshot the definition list (Clear() empties
        // that same list), clear the bay, re-add every definition, then re-derive `ammo` the way the game
        // itself does after spawning a loadout. Returns false when the bay has no loadout to restore.
        private static bool RefillCargo(UnitCargo uc)
        {
            var defs = uc.GetCargoDefinitions();
            if (defs == null || defs.Count == 0) return false;

            var snapshot = new List<UnitDefinition>(defs);
            uc.Clear(false);
            int added = 0;
            foreach (var def in snapshot)
                if (uc.TryAddUnit(def)) added++;
            if (added == 0) return false;

            if (UnitCargoUpdateAmmoMethod != null)
                UnitCargoUpdateAmmoMethod.Invoke(uc, null);
            else
                uc.ammo = added;
            return true;
        }

        // Shared bay refill: rebuild every UnitCargo weapon on the station, rewind the launch
        // cursor the game never rewinds for cargo, then let the station recompute its totals.
        private void RefillCargoStation(WeaponStation ws)
        {
            bool restoredCargo = false;
            foreach (var w in ws.Weapons)
                if (w is UnitCargo uc && RefillCargo(uc)) restoredCargo = true;
            if (restoredCargo)
            {
                // LaunchMount skips empty bays by advancing weaponIndex; once every bay is
                // past the end it stays parked there and no further drop reaches a weapon.
                WeaponIndexField?.SetValue(ws, 0);
                ws.AssessAmmo();   // re-points WeaponInfo at Weapons[0]
            }
            ws.Rearm(0);
        }

        // Resolves the effective reload delay for an ammo type: the per-type override if set (>= 0),
        // otherwise the global ReloadTimer. Per-type default -1 = "inherit the global".
        private float ResolveTimer(Dictionary<string, ConfigEntry<float>> cache, string section, string ammoName)
        {
            float perType = GetTimer(cache, section, ammoName);
            return perType < 0f ? _reloadTimer.Value : perType;
        }

        // Lazily binds (and caches) the per-type reload timer, so the .cfg lists exactly the types you
        // fly with. Default -1 = inherit the global ReloadTimer; 0 = always instant; >0 = explicit delay.
        // Cache is keyed by the raw name (cheap per-frame lookup); the bind key is sanitized only once.
        private float GetTimer(Dictionary<string, ConfigEntry<float>> cache, string section, string ammoName)
        {
            if (string.IsNullOrEmpty(ammoName)) ammoName = "Unknown";
            if (!cache.TryGetValue(ammoName, out var entry))
            {
                entry = Config.Bind(section, SanitizeKey(ammoName), -1f,
                    "Seconds to wait after this ammo type runs dry before rearming it. -1 = inherit the global ReloadTimer; 0 = always instant; >0 = explicit delay. Singleplayer only.");
                cache[ammoName] = entry;
            }
            return entry.Value;
        }

        // BepInEx 5 throws ArgumentException for config keys containing = [ ] \ " ' tab/newline or
        // leading/trailing whitespace. Game weapon names rarely hit this, but one that did would throw
        // every frame inside Update. Runs once per new name (at bind time), so no per-frame allocation.
        private static string SanitizeKey(string name)
        {
            name = name.Trim();
            var sb = new System.Text.StringBuilder(name.Length);
            foreach (char c in name)
                sb.Append("=[]\\\"'\t\n\r".IndexOf(c) >= 0 ? '_' : c);
            return sb.Length == 0 ? "Unknown" : sb.ToString();
        }

        // Single source of truth for display/lookup names, shared by the config binder and the overlay
        // so the label a user sees always matches the config section key they must edit.
        private static string WeaponName(WeaponStation ws)
            => (ws != null && ws.WeaponInfo != null && !string.IsNullOrEmpty(ws.WeaponInfo.weaponName))
                ? ws.WeaponInfo.weaponName : "Unknown";

        private static string CmName(Countermeasure cm)
            => (cm != null && !string.IsNullOrEmpty(cm.displayName)) ? cm.displayName : "Unknown";

        // Removes deadline entries whose Unity component key was destroyed (== null via Unity's override).
        // Only allocates the temp list on the rare frames where something actually died.
        private static void PruneDead<T>(Dictionary<T, float> deadlines) where T : Object
        {
            if (deadlines.Count == 0) return;
            List<T> dead = null;
            foreach (var key in deadlines.Keys)
                if (key == null) (dead ?? (dead = new List<T>())).Add(key);
            if (dead != null)
                foreach (var key in dead) deadlines.Remove(key);
        }

        // WeaponStation is a plain serializable class (not a Unity Object), so a stale one can't be
        // detected by == null — prune it by absence from the current aircraft's live station list.
        private static void PruneAbsent(Dictionary<WeaponStation, float> deadlines, List<WeaponStation> live)
        {
            if (deadlines.Count == 0) return;
            List<WeaponStation> dead = null;
            foreach (var key in deadlines.Keys)
                if (key == null || !live.Contains(key)) (dead ?? (dead = new List<WeaponStation>())).Add(key);
            if (dead != null)
                foreach (var key in dead) deadlines.Remove(key);
        }

        // Returns true when the item should rearm THIS frame. timer<=0 fires immediately. Otherwise the
        // first dry frame arms a deadline and we wait it out; true once Time.time passes it (deadline cleared).
        private static bool ReadyToRearm<T>(Dictionary<T, float> deadlines, T item, float timer)
        {
            if (timer <= 0f) return true;

            if (!deadlines.TryGetValue(item, out float due))
            {
                deadlines[item] = Time.time + timer;
                return false;
            }
            if (Time.time < due) return false;

            deadlines.Remove(item);
            return true;
        }

        // On-screen overlay: lists each station/dispenser currently waiting on its reload timer and the
        // seconds remaining. Only entries with an armed deadline appear (i.e. timer > 0 and currently dry).
        private void OnGUI()
        {
            if (!_showCountdown.Value) return;
            if (_weaponDeadlines.Count == 0 && _cmDeadlines.Count == 0) return;
            // GUI.Label with an explicit Rect only paints on Repaint; skipping the other event passes
            // avoids rebuilding the string several times per frame (Layout + every input event).
            if (Event.current.type != EventType.Repaint) return;

            if (_countdownStyle == null)
            {
                _countdownStyle = new GUIStyle(GUI.skin.label) { fontSize = 14, richText = false };
                _countdownStyle.normal.textColor = Color.white;
            }

            float now = Time.time;
            var sb = new System.Text.StringBuilder("Pending reloads (SINGLEPLAYER ONLY):\n");
            foreach (var kv in _weaponDeadlines)
                sb.Append("  ").Append(WeaponName(kv.Key)).Append(": ").Append(Mathf.Max(0f, kv.Value - now).ToString("0.0")).Append("s\n");
            foreach (var kv in _cmDeadlines)
                sb.Append("  ").Append(CmName(kv.Key)).Append(": ").Append(Mathf.Max(0f, kv.Value - now).ToString("0.0")).Append("s\n");

            int lines = _weaponDeadlines.Count + _cmDeadlines.Count + 1;
            GUI.Label(new Rect(12f, 12f, 460f, 8f + lines * 18f), sb.ToString(), _countdownStyle);
        }

        private void Verbose(string msg)
        {
            if (_verbose.Value) Logger.LogInfo(msg);
        }

        // Tops the local aircraft's capacitor up immediately BEFORE PowerSupply.FixedUpdate runs.
        // That ordering is the whole point: FixedUpdate adds the alternator's charge, clamps to
        // maxCharge, then fires onChargeChanged — the only thing that refreshes the cockpit
        // CAPACITOR gauge. Topping up anywhere else (Update/LateUpdate) still leaves the readout
        // showing the value measured after that step's DrawPower, so it sits at 98-99% while
        // jamming instead of exactly 100%.
        // Runs on every PowerSupply in the scene, so the reference check is what keeps AI aircraft
        // on their normal power budget; it is a null field until Update publishes a live one.
        private static readonly System.Reflection.FieldInfo PowerChargeField =
            typeof(PowerSupply).GetField("charge",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        private static readonly System.Reflection.FieldInfo PowerMaxChargeField =
            typeof(PowerSupply).GetField("maxCharge",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        private static readonly System.Reflection.FieldInfo PowerExtraCapField =
            typeof(PowerSupply).GetField("extraCapacitance",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        private static void RefillPower(PowerSupply ps)
        {
            // SetFullyCharged() only assigns maxCharge and ignores extraCapacitance.
            if (PowerChargeField != null && PowerMaxChargeField != null && PowerExtraCapField != null)
            {
                float max = (float)PowerMaxChargeField.GetValue(ps);
                float extra = (float)PowerExtraCapField.GetValue(ps);
                PowerChargeField.SetValue(ps, max + extra);
            }
            else
            {
                ps.SetFullyCharged();
            }
        }

        [HarmonyPatch(typeof(PowerSupply), "FixedUpdate")]
        private static class PowerSupplyPatch
        {
            private static void Prefix(PowerSupply __instance)
            {
                if (_localPower != null && ReferenceEquals(__instance, _localPower))
                    RefillPower(__instance);
            }
        }

        [HarmonyPatch(typeof(PowerSupply), "DrawPower")]
        private static class PowerSupplyDrawPatch
        {
            private static void Prefix(PowerSupply __instance)
            {
                if (_localPower != null && ReferenceEquals(__instance, _localPower))
                    RefillPower(__instance);
            }
        }
    }
}
