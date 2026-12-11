using System;
using System.Collections.Generic;
using RocketPod.Ballistics;
using Shared.Ballistics;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace RocketPod.Hud
{

    public enum HudAnchor
    {

        RightBelowWeapons,

        TopRight,

        LowerRight,

        TopLeft,

        LowerLeft,
    }

    internal enum HudMode
    {

        Direct,

        Artillery,
    }

    internal sealed class TenpinHud : MonoBehaviour
    {
        private const float ReferenceHeight = 1080f;

        private Canvas? _canvas;
        private HudVectorGraphic? _vec;
        private readonly List<TextMeshProUGUI> _texts = new List<TextMeshProUGUI>();
        private TMP_FontAsset? _font;
        private float _nextFontSearch;
        private bool _fontSearched;

        private HudMode _mode = HudMode.Direct;

        internal struct Firing
        {

            public bool Valid;

            public bool OnTarget;

            public float Miss;

            public float RangeError;

            public float Tolerance;

            public bool InReach;

            public float BearingOff;

            public float Time;

            public bool Fresh => Valid && UnityEngine.Time.time - Time < 0.25f;
        }

        internal static Firing Solution;

        private static void PublishSolution(bool onTarget, bool inReach, float miss,
                                            float rangeError, float tolerance,
                                            Aircraft aircraft, Vector3 launch, Vector3 target)
        {
            Solution = new Firing
            {
                Valid = true,
                OnTarget = onTarget,
                InReach = inReach,
                Miss = miss,
                RangeError = rangeError,
                Tolerance = tolerance,
                BearingOff = BearingOff(aircraft, launch, target),
                Time = Time.time,
            };
        }

        private static float BearingOff(Aircraft aircraft, Vector3 launch, Vector3 target)
        {
            Vector3 toTarget = target - launch;
            toTarget.y = 0f;
            if (toTarget.sqrMagnitude < 1e-6f) return 0f;

            Vector3 nose = aircraft.transform.forward;
            nose.y = 0f;
            if (nose.sqrMagnitude < 1e-6f) return 0f;

            return Vector3.Angle(nose, toTarget);
        }

        private static float SignedRangeError(Vector3 launch, Vector3 impact, Vector3 target)
        {
            Vector3 toTarget = target - launch;
            toTarget.y = 0f;
            if (toTarget.sqrMagnitude < 1e-6f) return 0f;

            Vector3 axis = toTarget.normalized;
            Vector3 toImpact = impact - launch;
            toImpact.y = 0f;

            return Vector3.Dot(toImpact, axis) - toTarget.magnitude;
        }

        private Vector3 _impactSmoothed;
        private bool _hasImpact;

        private bool _designationHasHeight;

        private bool _presentable = true;

        private readonly System.Collections.Generic.Dictionary<Missile, TrajectorySolver.RoundSpec>
            _specs = new System.Collections.Generic.Dictionary<Missile, TrajectorySolver.RoundSpec>();

        private Vector3 _groundDesignation;
        private bool _hasGroundDesignation;
        private float _designationRadius;

        private readonly DesignationMapMarker _mapMarker = new DesignationMapMarker();

        private float _maxRange;
        private float _nextMaxRange;

        private static bool _loggedFontMissing;

        private void OnEnable()
        {
            UnityEngine.SceneManagement.SceneManager.activeSceneChanged += OnSceneChanged;
        }

        private void OnDisable()
        {
            UnityEngine.SceneManagement.SceneManager.activeSceneChanged -= OnSceneChanged;
        }

        private void OnSceneChanged(UnityEngine.SceneManagement.Scene from,
                                    UnityEngine.SceneManagement.Scene to)
        {
            ClearDesignation("scene changed");
            _hasImpact = false;
            _specs.Clear();
            _maxRange = 0f;
            Hide();
        }

        private static bool InPlay()
        {
            try
            {
                if (GameplayUI.GameIsPaused) return false;

                GameState state = GameManager.gameState;
                if (state != GameState.SinglePlayer && state != GameState.Multiplayer &&
                    state != GameState.Editor)
                    return false;

                GameplayUI? ui = SceneSingleton<GameplayUI>.i;
                if (ui != null && ui.gameplayCanvas != null && !ui.gameplayCanvas.enabled)
                    return false;
            }
            catch
            {

                return false;
            }
            return true;
        }

        private void Update()
        {
            try
            {
                if (!InPlay())
                {

                    Hide();
                    return;
                }

                if (Input.GetKeyDown(Plugin.HudModeKey.Value)) ToggleMode();

                if (Plugin.TiltAssist.Value && Input.GetKeyDown(Plugin.TiltAssistKey.Value))
                    PilotPlayerState_PlayerAxisControls_TiltAssistPatch.Toggle();

                if (Input.GetKeyDown(Plugin.ReleaseAssistKey.Value))
                    WeaponManager_Fire_ReleaseAssistPatch.Toggle();

                HandleDesignateInput();
                Draw();

                if (!_presentable) HideVisuals();

                DrawMapMarker();
            }
            catch (Exception ex)
            {
                Hide();
                Plugin.Log.LogError($"[Tenpin] HUD failed and was hidden this frame: {ex}");
            }
        }

        private void ToggleMode()
        {

            if (!OurWeaponSelected(out _, out _)) return;

            _mode = _mode == HudMode.Direct ? HudMode.Artillery : HudMode.Direct;
            _hasImpact = false;
            Plugin.Log.LogInfo($"[Tenpin] HUD mode: {_mode}");
        }

        private void Draw()
        {
            if (!OurWeaponSelected(out Aircraft aircraft, out WeaponStation station))
            {
                Hide();
                return;
            }

            Camera cam = Camera.main;
            if (cam == null) { Hide(); return; }

            EnsureCanvas();
            if (_vec == null) return;

            TrajectorySolver.RoundSpec? spec = ResolveSpec(station);
            if (spec == null) { Hide(); return; }

            Vector3 launch = aircraft.transform.GlobalPosition().AsVector3();
            Vector3 inherited = NoseReferenced(aircraft);
            Vector3 velocity = inherited + aircraft.transform.forward * EjectionSpeed(station);

            float step = Mathf.Max(1f, Plugin.HudStepScale.Value);
            TrajectorySolver.Result r = ImpactOnTerrain(spec, launch, velocity, step);

            if (!r.Hit) { Hide(); return; }

            float launchSpeed = aircraft.rb.velocity.magnitude;
            float lerpRate = LowSpeedLaunch.PipperLerpRate(launchSpeed);

            Vector3 target = r.ImpactPoint + inherited * 0.3f;
            _impactSmoothed = _hasImpact
                ? Vector3.Lerp(_impactSmoothed, target, lerpRate * Time.deltaTime)
                : target;
            _hasImpact = true;

            Vector3 world = new GlobalPosition(_impactSmoothed.x, _impactSmoothed.y, _impactSmoothed.z)
                .ToLocalPosition();

            Vector3 toPoint = (world - cam.transform.position).normalized;
            Vector3 screen = cam.WorldToScreenPoint(world);
            bool impactVisible =
                Vector3.Dot(toPoint, cam.transform.forward) >= 0.5f && screen.z > 0f;

            if (_mode == HudMode.Direct && !impactVisible) { Hide(); return; }

            Color hud = HudColor();
            float px = Screen.height / ReferenceHeight;

            _vec.enabled = true;
            _vec.Begin();

            float slant = (world - cam.transform.position).magnitude;
            float cep = EffectiveCep(slant);
            var pip = new Vector2(screen.x, screen.y);

            if (_mode == HudMode.Direct)
                DrawDirect(cam, pip, world, cep, hud, px, r, station, aircraft, launch, velocity, spec);
            else
                DrawArtillery(cam, pip, impactVisible, cep, hud, px, r, station, aircraft, launch, velocity, spec);

            _vec.End();
        }

        private static TrajectorySolver.Result ImpactOnTerrain(
            TrajectorySolver.RoundSpec spec, Vector3 launch, Vector3 velocity, float step) =>
            TerrainImpact.Solve(spec, launch, velocity, step,
                                AimpointChannel.TrySampleGroundHeight,
                                Plugin.SampleTerrainHeight.Value);

        private void DrawDirect(Camera cam, Vector2 pip, Vector3 world, float cep,
                                Color hud, float px, TrajectorySolver.Result r,
                                WeaponStation station, Aircraft aircraft,
                                Vector3 launch, Vector3 velocity,
                                TrajectorySolver.RoundSpec spec)
        {
            if (_vec == null) return;

            Color cue = hud;
            bool designated = TryGetDesignation(aircraft, station, r.TimeOfFlight, out Vector3 dtarget);
            bool onTarget = false;
            bool inReach = true;
            float missDist = 0f;

            if (designated)
            {
                dtarget.y = TargetHeight(dtarget);

                Vector3 miss = r.ImpactPoint - dtarget;
                miss.y = 0f;
                missDist = miss.magnitude;

                Vector3 flat = dtarget - launch;
                flat.y = 0f;

                float maxRange = MaxRangeThrottled(spec, launch, aircraft, velocity);
                inReach = maxRange <= 0f || flat.magnitude <= maxRange;
                float tol = ReleaseTolerance(cep, _designationRadius);
                onTarget = inReach && missDist <= tol;

                PublishSolution(onTarget, inReach, missDist,
                                SignedRangeError(launch, r.ImpactPoint, dtarget), tol,
                                aircraft, launch, dtarget);

                cue = onTarget ? FireCue(hud) : inReach ? hud : Warn(hud);
            }

            const int segments = 32;
            var ring = new Vector2[segments];
            bool ringOk = true;
            for (int i = 0; i < segments; i++)
            {
                float t = i / (float)segments * Mathf.PI * 2f;
                Vector3 p = world + new Vector3(Mathf.Cos(t), 0f, Mathf.Sin(t)) * cep;
                Vector3 s = cam.WorldToScreenPoint(p);
                if (s.z <= 0f) { ringOk = false; break; }
                ring[i] = new Vector2(s.x, s.y);
            }
            if (ringOk) _vec.Polyline(ring, 1.6f * px, Fade(cue, 0.45f), closed: true);

            Vector2? fpm = FlightPathMarkerScreen(cam);
            if (fpm.HasValue)
            {
                Vector2 d = fpm.Value - pip;
                if (d.magnitude > 34f * px)
                {
                    Vector2 from = pip + d.normalized * (16f * px);
                    Vector2 to = fpm.Value - d.normalized * (12f * px);
                    _vec.Line(from, to, 1.4f * px, Fade(hud, 0.7f));
                }
            }

            float rad = 5.5f * px;
            _vec.Circle(pip, rad, 2.1f * px, cue);
            _vec.Line(pip + new Vector2(0f, rad * 1.55f), pip + new Vector2(0f, rad * 2.4f), 2f * px, cue);
            _vec.Line(pip - new Vector2(0f, rad * 1.55f), pip - new Vector2(0f, rad * 2.4f), 2f * px, cue);
            _vec.Line(pip + new Vector2(rad * 1.55f, 0f), pip + new Vector2(rad * 2.4f, 0f), 2f * px, cue);
            _vec.Line(pip - new Vector2(rad * 1.55f, 0f), pip - new Vector2(rad * 2.4f, 0f), 2f * px, cue);

            if (designated && TryProject(cam, dtarget, out Vector2 dscreen))
            {
                float d = 7f * px;
                var diamond = new[]
                {
                    dscreen + new Vector2(0f, d), dscreen + new Vector2(d, 0f),
                    dscreen - new Vector2(0f, d), dscreen - new Vector2(d, 0f),
                };
                _vec.Polyline(diamond, 1.8f * px, cue, closed: true);
            }

            int i2 = 0;
            Vector2 org = PanelOrigin(px);
            _panelOriginX = org.x;
            _panelBottomY = org.y;
            SetText(ref i2, pip + new Vector2(20f * px, -14f * px), $"ToF {r.TimeOfFlight:0.0}", cue, px);
            SetText(ref i2, pip + new Vector2(20f * px, -30f * px), $"CEP {cep:0}", Fade(hud, 0.75f), px);
            SetText(ref i2, org, "AGR-31 CCIP", hud, px);
            TiltIndicator(ref i2, org, hud, px);
            SetText(ref i2, org - new Vector2(0f, 18f * px),

                    $"RDY {station.Ammo}  RPL {station.FullAmmo}", Fade(hud, 0.75f), px);

            if (designated)
            {
                SetText(ref i2, org - new Vector2(0f, 36f * px),
                        $"MISS {missDist:0}", Fade(hud, 0.6f), px);

                if (!inReach)
                    SetText(ref i2, Centre(px, 0f), "OUT OF REACH", Warn(hud), px);
                else if (onTarget)
                    SetText(ref i2, Centre(px, 0f), "FIRE", FireCue(hud), px);
            }

            HideTextsFrom(i2);
        }

        private void DrawArtillery(Camera cam, Vector2 pip, bool impactVisible, float cep,
                                   Color hud, float px, TrajectorySolver.Result r,
                                   WeaponStation station, Aircraft aircraft,
                                   Vector3 launch, Vector3 velocity,
                                   TrajectorySolver.RoundSpec spec)
        {
            if (_vec == null) return;

            int i2 = 0;
            Vector2 org = PanelOrigin(px);
            float left = org.x;
            float top = org.y;
            _panelOriginX = left;
            _panelBottomY = top;
            SetText(ref i2, new Vector2(left, top), "AGR-31 CCRP", hud, px);
            SetText(ref i2, new Vector2(left, top - 18f * px),

                    $"RDY {station.Ammo}  RPL {station.FullAmmo}", Fade(hud, 0.75f), px);
            TiltIndicator(ref i2, new Vector2(left, top), hud, px);

            float maxRange = MaxRangeThrottled(spec, launch, aircraft, velocity);

            bool designated = TryGetDesignation(aircraft, station, r.TimeOfFlight, out Vector3 target);

            if (designated)
            {
                target.y = TargetHeight(target);

                Vector3 flat = target - launch;
                flat.y = 0f;
                float rangeToTarget = flat.magnitude;

                Vector3 miss = r.ImpactPoint - target;
                miss.y = 0f;
                float missDist = miss.magnitude;
                float tolerance = ReleaseTolerance(cep, _designationRadius);
                bool inReach = maxRange > 0f && rangeToTarget <= maxRange;
                bool onTarget = inReach && missDist <= tolerance;

                float signedError = SignedRangeError(launch, r.ImpactPoint, target);

                PublishSolution(onTarget, inReach, missDist, signedError, tolerance,
                                aircraft, launch, target);

                Color cue = onTarget ? FireCue(hud) : hud;

                AimDirector(ref i2, org, px, hud, cue, signedError, rangeToTarget,
                            maxRange, tolerance, missDist, inReach, aircraft, launch,
                            target, spec, velocity);

                bool toScale = FootprintRing(cam, target, cep, Fade(cue, 0.85f), 1.7f * px, out float ringScale);
                FootprintRing(cam, target, cep * 2.08f * ringScale, Fade(cue, 0.40f), 1.3f * px, out _);

                bool haveTarget = TryProject(cam, target, out Vector2 tgt);

                bool targetHidden = haveTarget && (_coasting || Hidden(cam, target));
                if (haveTarget)
                {
                    float d = 7f * px;
                    var diamond = new[]
                    {
                        tgt + new Vector2(0f, d), tgt + new Vector2(d, 0f),
                        tgt - new Vector2(0f, d), tgt - new Vector2(d, 0f),
                    };

                    if (targetHidden) DashedPolyline(diamond, 1.8f * px, cue, 3f * px);
                    else _vec.Polyline(diamond, 1.8f * px, cue, closed: true);

                    if (_hasLead && TryProject(cam, _leadFrom, out Vector2 was) &&
                        (tgt - was).magnitude > 10f * px)
                    {
                        float t = 4f * px;
                        _vec.Polyline(new[] { was - new Vector2(t, 0f), was + new Vector2(t, 0f) },
                                      1.4f * px, Fade(cue, 0.55f));
                        _vec.Polyline(new[] { was - new Vector2(0f, t), was + new Vector2(0f, t) },
                                      1.4f * px, Fade(cue, 0.55f));
                        DottedLine(was, tgt, 1.2f * px, Fade(cue, 0.5f), 4f * px, 5f * px);
                    }
                }

                if (impactVisible)
                {
                    ImpactCross(pip, cue, px, onTarget);

                    if (haveTarget && (pip - tgt).magnitude > 26f * px)
                        DottedLine(pip, tgt, 1.4f * px, Fade(cue, 0.85f), 5f * px, 6f * px);
                }

                SetText(ref i2, new Vector2(left, top - 36f * px),
                        $"RNG {rangeToTarget / 1000f:0.0}  MAX {maxRange / 1000f:0.0}",
                        inReach ? Fade(hud, 0.75f) : Warn(hud), px);

                Vector3 bearing = flat.sqrMagnitude > 1e-4f ? flat.normalized : Vector3.forward;
                float alongError = Vector3.Dot(miss, bearing);
                float crossError = Vector3.Dot(miss, Vector3.Cross(Vector3.up, bearing));

                SetText(ref i2, new Vector2(left, top - 54f * px),
                        $"{(alongError >= 0f ? "LONG" : "SHORT")} {Mathf.Abs(alongError):0} " +
                        $"{(crossError >= 0f ? "R" : "L")} {Mathf.Abs(crossError):0}",
                        Fade(hud, 0.75f), px);

                SetText(ref i2, new Vector2(left, top - 72f * px),
                        $"CEP {cep:0}{(toScale ? "" : " *")}", Fade(hud, 0.6f), px);

                if (!inReach)
                    SetText(ref i2, Centre(px, 0f), "OUT OF REACH", Warn(hud), px);
                else if (onTarget)
                    SetText(ref i2, Centre(px, 0f), "FIRE", FireCue(hud), px);

                if (targetHidden)
                {
                    SetText(ref i2, Centre(px, 22f * px),
                            "TARGET BEHIND COVER", Fade(hud, 0.7f), px);
                }

                Magnifier(ref i2, cam, target, cep, missDist, tolerance, cue, hud, px);
            }
            else
            {
                SetText(ref i2, new Vector2(left, top - 36f * px),
                        $"MAX {maxRange / 1000f:0.0}", Fade(hud, 0.75f), px);
                SetText(ref i2, new Vector2(left, top - 54f * px),
                        $"NO DESIGNATION - LOCK A UNIT OR {Plugin.HudDesignateKey.Value} ON THE MAP",
                        Fade(hud, 0.6f), px);
            }

            if (Plugin.HudMaxRangeArc.Value && maxRange > 0f)
                ReachArc(cam, launch, aircraft.transform.forward, maxRange, Fade(hud, 0.35f), 1.2f * px);

            HideTextsFrom(i2);
        }

        private float TargetHeight(Vector3 target)
        {
            if (_designationHasHeight)
            {

                if (Plugin.SampleTerrainHeight.Value &&
                    Mathf.Abs(target.y - _lastLoggedHeight) > 25f)
                {
                    _lastLoggedHeight = target.y;
                    bool got = AimpointChannel.TrySampleGroundHeight(target, out float ground);
                    Plugin.Log.LogInfo(
                        $"[Tenpin] Locked target at {target.y:F0} m; ground under it " +
                        (got ? $"reads {ground:F0} m" : "FAILED, would read 0 m") + ".");
                    Plugin.Log.LogInfo(
                        "[Tenpin] Aiming at the unit's own height, " +
                        $"{Mathf.Abs(target.y - (got ? ground : 0f)):F0} m from the old aimpoint.");
                }

                return target.y;
            }

            if (!Plugin.SampleTerrainHeight.Value) return 0f;

            if (AimpointChannel.TrySampleGroundHeight(target, out float h)) return h;

            if (!_loggedSampleFail)
            {
                _loggedSampleFail = true;

                Plugin.Log.LogWarning(
                    "[Tenpin] The ground under the designated point could not be sampled.");
            }

            return target.y;
        }

        private bool _loggedSampleFail;
        private float _lastLoggedHeight = float.NegativeInfinity;

        private Vector3 _leadFrom;
        private bool _hasLead;

        private Vector3 _lostPos;
        private Vector3 _lostVelocity;
        private float _lostRadius;
        private float _lostAt = float.NegativeInfinity;
        private bool _coasting;

        private const float LostTrackHoldSeconds = 20f;

        private bool TryGetDesignation(Aircraft aircraft, WeaponStation station,
                                       float timeOfFlight, out Vector3 target)
        {
            target = default;
            _designationRadius = 0f;
            _hasLead = false;
            _coasting = false;

            Unit? locked = SelectedTarget(aircraft, station);
            if (locked != null)
            {
                Vector3 nowAt = locked.transform.GlobalPosition().AsVector3();

                _lostPos = nowAt;
                _lostVelocity = locked.rb != null ? locked.rb.velocity : Vector3.zero;
                _lostRadius = Mathf.Max(0f, locked.maxRadius);
                _lostAt = Time.time;

                target = TargetLead.PredictPosition(locked, timeOfFlight, out _);

                if ((target - nowAt).sqrMagnitude > 1f)
                {
                    _leadFrom = nowAt;
                    _hasLead = true;
                }

                _designationRadius = Mathf.Max(0f, locked.maxRadius);

                _designationHasHeight = true;
                return true;
            }

            if (Plugin.HudLostTrackLead.Value
                && _lostAt > float.NegativeInfinity
                && Time.time - _lostAt <= LostTrackHoldSeconds
                && _lostVelocity.sqrMagnitude > 1f)
            {
                float coasted = (Time.time - _lostAt) + Mathf.Max(0f, timeOfFlight);

                _leadFrom = _lostPos + _lostVelocity * (Time.time - _lostAt);
                target = _lostPos + _lostVelocity * coasted;

                _hasLead = (target - _leadFrom).sqrMagnitude > 1f;
                _coasting = true;

                _designationRadius = _lostRadius;

                _designationHasHeight = true;
                return true;
            }

            if (_hasGroundDesignation)
            {

                target = _groundDesignation;
                _designationHasHeight = false;
                return true;
            }
            return false;
        }

        private void DrawMapMarker()
        {
            if (!_hasGroundDesignation || !OurWeaponSelected(out _, out _))
            {
                _mapMarker.Hide();
                return;
            }
            _mapMarker.Show(_groundDesignation);
        }

        internal void ClearDesignation(string why)
        {
            if (!_hasGroundDesignation) return;
            _hasGroundDesignation = false;
            _designationRadius = 0f;

            _mapMarker.Destroy();
            Plugin.Log.LogInfo($"[Tenpin] Ground designation cleared ({why}).");
        }

        private static Unit? SelectedTarget(Aircraft aircraft, WeaponStation station)
        {
            try
            {
                List<Unit>? list = aircraft.weaponManager?.GetTargetList();
                if (list != null)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        Unit u = list[i];
                        if (u != null && !u.disabled) return u;
                    }
                }
            }
            catch {  }

            try { return station.GetStationTarget(); }
            catch { return null; }
        }

        private void HandleDesignateInput()
        {
            if (!OurWeaponSelected(out _, out _)) return;

            if (ClearPressed())
            {

                ClearDesignation("untargeted");
                return;
            }

            if (!Input.GetKeyDown(Plugin.HudDesignateKey.Value)) return;

            DynamicMap? map = SceneSingleton<DynamicMap>.i;
            if (map == null) return;
            if (!DynamicMap.mapMaximized) return;
            if (!map.IsCursorInMapRectangle()) return;
            if (!map.TryGetCursorCoordinates(out GlobalPosition p)) return;

            _groundDesignation = p.AsVector3();
            _hasGroundDesignation = true;
            Plugin.Log.LogInfo(
                $"[Tenpin] Ground designation set at {_groundDesignation.x:0}, {_groundDesignation.z:0}.");
        }

        private static bool ClearPressed()
        {
            try
            {
                Rewired.Player? input = GameManager.playerInput;
                if (input == null) return false;
                return input.GetButtonTimedPressUp("Cancel", 0f, PlayerSettings.clickDelay)
                    || input.GetButtonTimedPressDown("Cancel", PlayerSettings.pressDelay);
            }
            catch
            {

                return false;
            }
        }

        private float _zoomSmoothed;

        private const float ZoomDamping = 4f;

        private const float MagnifierRangeMultiplier = 6f;

        private void Magnifier(ref int index, Camera cam, Vector3 target, float cep,
                               float missDist, float tolerance, Color cue, Color hud, float px)
        {
            if (_vec == null || !Plugin.HudMagnifier.Value) return;

            float trigger = tolerance * Mathf.Max(1f, Plugin.HudMagnifierTriggerFactor.Value)
                          * MagnifierRangeMultiplier;
            if (missDist > trigger) return;

            if (!TryProject(cam, target, out Vector2 tgt)) return;

            Vector3 impactGlobal = _impactSmoothed;
            Vector3 impactLevelled = new Vector3(impactGlobal.x, target.y, impactGlobal.z);
            float dh = impactGlobal.y - target.y;

            if (!TryProject(cam, impactLevelled, out Vector2 imp)) return;

            float size = Mathf.Max(60f, Plugin.HudMagnifierPixels.Value) * px;
            float half = size * 0.5f;

            var centre = MagnifierCentre(px, half, _panelBottomY);

            if (!TryProject(cam, target + new Vector3(cep * 2.08f, 0f, 0f), out Vector2 edge)) return;
            float outerPx = (edge - tgt).magnitude;
            if (outerPx < 1e-3f) return;

            float missPx = (imp - tgt).magnitude;
            float fillRing = half * 0.62f / outerPx;
            float fitBoth = missPx > 1e-3f ? half * 0.80f / missPx : fillRing;

            float zoomWanted = Mathf.Clamp(Mathf.Min(fitBoth, fillRing), 1f, 400f);

            if (_zoomSmoothed <= 0f) _zoomSmoothed = zoomWanted;
            _zoomSmoothed = Mathf.Exp(Mathf.Lerp(
                Mathf.Log(_zoomSmoothed), Mathf.Log(zoomWanted),
                1f - Mathf.Exp(-ZoomDamping * Time.unscaledDeltaTime)));

            float zoom = _zoomSmoothed;

            Vector2 Map(Vector2 p) => centre + (p - tgt) * zoom;

            float t = 10f * px;
            Color frame = Fade(hud, 0.5f);
            foreach (var (cx, cy) in new[] { (-1f, -1f), (1f, -1f), (1f, 1f), (-1f, 1f) })
            {
                var corner = centre + new Vector2(cx * half, cy * half);
                _vec.Line(corner, corner - new Vector2(cx * t, 0f), 2.0f * px, frame);
                _vec.Line(corner, corner - new Vector2(0f, cy * t), 2.0f * px, frame);
            }

            MappedGroundRing(cam, target, cep, Map, Fade(cue, 0.95f), 2.6f * px, half, centre);
            MappedGroundRing(cam, target, cep * 2.08f, Map, Fade(cue, 0.55f), 2.0f * px, half, centre);

            float d = 7f * px;
            _vec.Polyline(new[]
            {
                centre + new Vector2(0f, d), centre + new Vector2(d, 0f),
                centre - new Vector2(0f, d), centre - new Vector2(d, 0f),
            }, 2.4f * px, cue, closed: true);

            if (TryProject(cam, target + new Vector3(0f, Mathf.Max(cep, 5f), 0f), out Vector2 up))
            {
                Vector2 stalk = (up - tgt) * zoom;
                float len = stalk.magnitude;
                if (len > 1e-3f)
                {

                    Vector2 dir = stalk / len;
                    _vec.Line(centre, centre + dir * Mathf.Min(len, half * 0.35f),
                              1.6f * px, Fade(cue, 0.55f));
                }
            }

            Vector2 mapped = Map(imp);
            Vector2 clamped = new Vector2(
                Mathf.Clamp(mapped.x, centre.x - half, centre.x + half),
                Mathf.Clamp(mapped.y, centre.y - half, centre.y + half));
            float a = 8f * px;
            _vec.Line(clamped + new Vector2(-a, 0f), clamped + new Vector2(a, 0f), 2.5f * px, cue);
            _vec.Line(clamped + new Vector2(0f, -a), clamped + new Vector2(0f, a), 2.5f * px, cue);

            float ringPx = outerPx * zoom;
            if (missPx * zoom > ringPx)
            {
                float lead = Mathf.InverseLerp(ringPx, ringPx * 3f, missPx * zoom);
                _vec.Line(centre, clamped, 1.2f * px, Fade(cue, 0.20f + 0.25f * lead));
            }

            string dhText = Mathf.Abs(dh) >= 1f ? $"  dh {dh:+0;-0}" : "";
            SetText(ref index, new Vector2(centre.x - half, centre.y - half - 16f * px),
                    $"x{zoom:0}  CEP {cep:0}  miss {missDist:0}{dhText}", Fade(hud, 0.75f), px);
        }

        private void MappedGroundRing(Camera cam, Vector3 centre, float radius,
                                      Func<Vector2, Vector2> map, Color color, float width,
                                      float half, Vector2 panelCentre)
        {
            if (_vec == null || radius <= 0f) return;

            const int segments = 40;
            var run = new List<Vector2>();
            for (int i = 0; i <= segments; i++)
            {
                float a = (i % segments) / (float)segments * Mathf.PI * 2f;
                Vector3 p = centre + new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a)) * radius;

                bool ok = TryProject(cam, p, out Vector2 s);
                Vector2 m = ok ? map(s) : default;
                if (ok && Mathf.Abs(m.x - panelCentre.x) <= half && Mathf.Abs(m.y - panelCentre.y) <= half)
                {
                    run.Add(m);
                    continue;
                }
                if (run.Count > 1) _vec.Polyline(run.ToArray(), width, color);
                run.Clear();
            }
            if (run.Count > 1) _vec.Polyline(run.ToArray(), width, color);
        }

        private void DottedLine(Vector2 a, Vector2 b, float width, Color color,
                                float dash, float gap)
        {
            if (_vec == null) return;

            Vector2 d = b - a;
            float len = d.magnitude;
            if (len < 1e-3f) return;

            Vector2 dir = d / len;
            float stride = Mathf.Max(1f, dash + gap);
            for (float s = 0f; s < len; s += stride)
            {
                float e = Mathf.Min(s + dash, len);
                _vec.Line(a + dir * s, a + dir * e, width, color);
            }
        }

        private void GroundRing(Camera cam, Vector3 centre, float radius, Color color, float width)
        {
            if (_vec == null || radius <= 0f) return;

            const int segments = 40;
            var pts = new Vector2[segments];
            for (int i = 0; i < segments; i++)
            {
                float t = i / (float)segments * Mathf.PI * 2f;
                Vector3 p = centre + new Vector3(Mathf.Cos(t), 0f, Mathf.Sin(t)) * radius;
                if (!TryProject(cam, p, out pts[i])) return;
            }
            _vec.Polyline(pts, width, color, closed: true);
        }

        private bool FootprintRing(Camera cam, Vector3 centre, float radius, Color color,
                                   float width, out float scale)
        {
            scale = 1f;
            if (_vec == null || radius <= 0f) return true;

            if (!TryProject(cam, centre, out Vector2 mid)) return true;
            if (!TryProject(cam, centre + new Vector3(radius, 0f, 0f), out Vector2 edge))
                return true;

            float minPx = Mathf.Max(0f, Plugin.HudFootprintMinPixels.Value) *
                          (Screen.height / ReferenceHeight);
            float actual = (edge - mid).magnitude;

            bool toScale = true;
            if (minPx > 0f && actual > 0.01f && actual < minPx)
            {
                scale = minPx / actual;
                radius *= scale;
                toScale = false;
            }

            GroundRing(cam, centre, radius, color, width);
            return toScale;
        }

        private const int MaxDashesPerPolyline = 2000;
        private static bool _loggedDashBudget;

        private void DottedPolyline(IList<Vector2> pts, float width, Color color,
                                    float dash, float gap)
        {
            if (_vec == null || pts.Count < 2) return;

            float stride = Mathf.Max(1f, dash + gap);
            float phase = 0f;

            int budget = MaxDashesPerPolyline;

            for (int i = 0; i < pts.Count - 1; i++)
            {
                Vector2 a = pts[i];
                Vector2 b = pts[i + 1];
                float len = (b - a).magnitude;
                if (len < 1e-3f) continue;

                Vector2 dir = (b - a) / len;
                float s = 0f;
                while (s < len)
                {
                    if (--budget <= 0)
                    {
                        if (!_loggedDashBudget)
                        {
                            _loggedDashBudget = true;

                            Plugin.Log.LogWarning(
                                "[Tenpin] A dotted polyline hit its dash budget " +
                                $"({MaxDashesPerPolyline}) and was cut short.");
                        }
                        return;
                    }

                    float cycle = phase % stride;
                    if (cycle < dash)
                    {
                        float run = Mathf.Min(dash - cycle, len - s);
                        _vec.Line(a + dir * s, a + dir * (s + run), width, color);
                        s += run; phase += run;
                    }
                    else
                    {
                        float skip = Mathf.Min(stride - cycle, len - s);
                        s += skip; phase += skip;
                    }
                }
            }
        }

        private void ReachArc(Camera cam, Vector3 from, Vector3 heading, float radius,
                              Color color, float width)
        {
            if (_vec == null) return;

            Vector3 flat = new Vector3(heading.x, 0f, heading.z);
            if (flat.sqrMagnitude < 1e-6f) return;
            flat.Normalize();

            const int steps = 24;

            float halfSweep = Mathf.Clamp(Plugin.HudReachArcDegrees.Value, 2f, 90f);

            var run = new List<Vector2>();
            for (int i = 0; i <= steps; i++)
            {
                float deg = -halfSweep + (2f * halfSweep) * (i / (float)steps);
                Vector3 dir = Quaternion.AngleAxis(deg, Vector3.up) * flat;
                Vector3 p = from + dir * radius;
                p.y = 0f;

                if (TryProject(cam, p, out Vector2 s))
                {
                    run.Add(ClampToScreenBox(s));
                    continue;
                }
                if (run.Count > 1) DottedPolyline(run, width, color, 9f, 7f);
                run.Clear();
            }
            if (run.Count > 1) DottedPolyline(run, width, color, 9f, 7f);
        }

        private static bool Hidden(Camera cam, Vector3 global)
        {
            if (!Plugin.HudTerrainCheck.Value) return false;

            Vector3 local = new GlobalPosition(global.x, global.y + 4f, global.z)
                .ToLocalPosition();
            return TerrainMasking.IsHidden(cam, local);
        }

        private void DashedPolyline(Vector2[] points, float width, Color color, float dash)
        {
            if (_vec == null) return;

            for (int i = 0; i < points.Length; i++)
            {
                Vector2 a = points[i];
                Vector2 b = points[(i + 1) % points.Length];
                float len = (b - a).magnitude;
                if (len < 1e-3f) continue;

                Vector2 dir = (b - a) / len;
                for (float t = 0f; t < len; t += dash * 2f)
                {
                    float end = Mathf.Min(t + dash, len);
                    _vec.Line(a + dir * t, a + dir * end, width, color);
                }
            }
        }

        private void ImpactCross(Vector2 at, Color hud, float px, bool onTarget)
        {
            if (_vec == null) return;

            float gap = 5f * px;
            float arm = 14f * px;
            float w = 2.1f * px;

            _vec.Line(at + new Vector2(gap, 0f), at + new Vector2(arm, 0f), w, hud);
            _vec.Line(at - new Vector2(gap, 0f), at - new Vector2(arm, 0f), w, hud);
            _vec.Line(at + new Vector2(0f, gap), at + new Vector2(0f, arm), w, hud);
            _vec.Line(at - new Vector2(0f, gap), at - new Vector2(0f, arm), w, hud);
            if (!onTarget) return;

            float b = 11f * px;
            var box = new[]
            {
                at + new Vector2(-b, -b), at + new Vector2(b, -b),
                at + new Vector2(b, b), at + new Vector2(-b, b),
            };
            _vec.Polyline(box, w, hud, closed: true);
        }

        private static Vector2 ClampToScreenBox(Vector2 s)
        {
            float mx = Screen.width, my = Screen.height;
            return new Vector2(Mathf.Clamp(s.x, -mx, 2f * mx),
                               Mathf.Clamp(s.y, -my, 2f * my));
        }

        private static bool TryProject(Camera cam, Vector3 global, out Vector2 screen)
        {
            screen = default;
            Vector3 local = new GlobalPosition(global.x, global.y, global.z).ToLocalPosition();
            Vector3 s = cam.WorldToScreenPoint(local);
            if (s.z <= 0f) return false;
            screen = new Vector2(s.x, s.y);
            return true;
        }

        private float MaxRangeThrottled(TrajectorySolver.RoundSpec spec, Vector3 launch,
                                        Aircraft aircraft, Vector3 velocity)
        {
            if (Time.unscaledTime < _nextMaxRange && _maxRange > 0f) return _maxRange;
            _nextMaxRange = Time.unscaledTime + 0.5f;

            try
            {
                _maxRange = TrajectorySolver.MaxRange(
                    spec, launch, aircraft.transform.forward, velocity.magnitude,
                    groundY: 0f, wind: default, stepDegrees: 10f);
            }
            catch (Exception ex)
            {
                _maxRange = 0f;
                Plugin.Log.LogError($"[Tenpin] Max-range sweep failed: {ex.Message}");
            }
            return _maxRange;
        }

        private static float ReleaseTolerance(float cep, float targetRadius = 0f)
        {
            float configured = Plugin.HudReleaseToleranceMeters.Value;
            float accuracy = configured > 0f ? configured : cep;
            if (!Plugin.HudTargetSizeTolerance.Value) return accuracy;
            return accuracy + Mathf.Max(0f, targetRadius);
        }

        private static Vector2 Centre(float px, float dy)
            => new Vector2(Screen.width * 0.5f - 70f * px, Screen.height * 0.5f + dy - 90f * px);

        private const float BlockWidth = 330f;

        private void AimDirector(ref int i, Vector2 org, float px, Color hud, Color cue,
                                 float signedError, float rangeToTarget, float maxRange,
                                 float tolerance, float missDist, bool inReach,
                                 Aircraft aircraft, Vector3 launch, Vector3 target,
                                 TrajectorySolver.RoundSpec spec, Vector3 velocity)
        {
            if (_vec == null || !Plugin.HudDirector.Value) return;

            float now = Time.unscaledTime;
            if (now >= _directorNextSolve)
            {
                _directorNextSolve = now + Mathf.Max(0.1f, Plugin.HudDirectorInterval.Value);

                float? want = TrajectorySolver.SolveLaunchElevation(
                    spec, launch, aircraft.transform.forward, velocity.magnitude,
                    rangeToTarget, groundY: target.y, loft: true);

                _directorDelta = want.HasValue ? want.Value - FlightPathAngle(aircraft) : float.NaN;
            }

            float top = org.y - ReadoutLines * LineStep * px;

            string range = $"RNG {rangeToTarget / 1000f:0.0} km";
            string reach = maxRange > 0f ? $"  MAX {maxRange / 1000f:0.0} km" : "";
            SetText(ref i, new Vector2(org.x, top), range + reach, Fade(hud, 0.8f), px);

            string error = Mathf.Abs(signedError) < 1f
                ? "ON RANGE"
                : (signedError > 0f ? $"SHORT {signedError:0} m" : $"LONG {-signedError:0} m");

            SetText(ref i, new Vector2(org.x, top - 18f * px), error,
                    missDist <= tolerance ? FireCue(hud) : hud, px);

            if (!float.IsNaN(_directorDelta))
            {
                string act = Mathf.Abs(_directorDelta) < 0.2f
                    ? "HOLD"
                    : (_directorDelta > 0f ? $"PULL {_directorDelta:0.0} deg"
                                           : $"PUSH {-_directorDelta:0.0} deg");
                SetText(ref i, new Vector2(org.x, top - 36f * px), act,
                        Mathf.Abs(_directorDelta) < 0.2f ? FireCue(hud) : cue, px);
            }
            else if (!inReach)
            {
                SetText(ref i, new Vector2(org.x, top - 36f * px), "OUT OF REACH",
                        Warn(hud), px);
            }

            float scale = Mathf.Max(tolerance * 4f, 200f);
            float half = 90f * px;
            var mid = new Vector2(org.x + half, top - 58f * px);

            _vec.Line(mid - new Vector2(half, 0f), mid + new Vector2(half, 0f), 1.3f * px,
                      Fade(hud, 0.5f));
            _vec.Line(mid - new Vector2(0f, 5f * px), mid + new Vector2(0f, 5f * px), 1.3f * px,
                      Fade(hud, 0.7f));

            float x = Mathf.Clamp(-signedError / scale, -1f, 1f) * half;
            var caret = mid + new Vector2(x, 0f);
            _vec.Line(caret + new Vector2(0f, 9f * px), caret - new Vector2(0f, 9f * px),
                      2.2f * px, missDist <= tolerance ? FireCue(hud) : cue);
        }

        private static float FlightPathAngle(Aircraft aircraft)
        {
            Vector3 v = aircraft.rb != null ? aircraft.rb.velocity : aircraft.transform.forward;
            var flat = new Vector3(v.x, 0f, v.z);
            if (flat.sqrMagnitude < 1e-4f) return 0f;
            return Mathf.Atan2(v.y, flat.magnitude) * Mathf.Rad2Deg;
        }

        private float _directorNextSolve;
        private float _directorDelta = float.NaN;

        private const float LineStep = 18f;

        private const int ReadoutLines = 5;

        private void TiltIndicator(ref int i, Vector2 org, Color hud, float px)
        {
            var parts = new List<string>(2);
            bool live = false;

            if (WeaponManager_Fire_ReleaseAssistPatch.Armed) parts.Add("AUTO RELEASE");

            if (Plugin.TiltAssist.Value &&
                PilotPlayerState_PlayerAxisControls_TiltAssistPatch.Armed)
            {
                live = PilotPlayerState_PlayerAxisControls_TiltAssistPatch.Engaged;

                parts.Add(live ? "AUTO PITCH: ON" : "AUTO PITCH: READY");
            }

            if (parts.Count == 0) return;

            SetText(ref i, org + new Vector2(0f, 22f * px),
                    string.Join("   ", parts.ToArray()),
                    live ? FireCue(hud) : Fade(hud, 0.75f), px);
        }

        private static Vector2 PanelOrigin(float px)
        {
            float margin = 40f * px;
            float w = BlockWidth * px;
            float right = Screen.width - margin - w;
            float top = Screen.height - 60f * px;

            return Plugin.HudPanelAnchor.Value switch
            {

                HudAnchor.RightBelowWeapons => new Vector2(right, Screen.height * 0.72f),
                HudAnchor.TopRight          => new Vector2(right, top),
                HudAnchor.LowerRight        => new Vector2(right, Screen.height * 0.42f),
                HudAnchor.LowerLeft         => new Vector2(margin, Screen.height * 0.42f),
                _                           => new Vector2(margin, top),
            };
        }

        private static Vector2 MagnifierCentre(float px, float half, float panelBottomY)
        {
            Vector2 origin = PanelOrigin(px);

            float below = Mathf.Min(panelBottomY - 22f * px, origin.y - 90f * px);

            float y = below - half;
            y = Mathf.Max(y, half + 20f * px);
            return new Vector2(origin.x + half, y);
        }

        private static Color Warn(Color hud)
            => Theme(t => t.Warning, Color.Lerp(hud, new Color(1f, 0.72f, 0.1f, 1f), 0.8f));

        private static Color FireCue(Color hud)
            => Theme(t => t.Alert, Color.Lerp(hud, new Color(1f, 0.2f, 0.12f, 1f), 0.85f));

        private static Color Theme(Func<NuclearOption.UIStyleSystem.ColorTheme, Color> pick,
                                   Color fallback)
        {
            try
            {
                Color c = pick(NuclearOption.UIStyleSystem.ThemeManager.Active.ColorTheme);
                return new Color(c.r, c.g, c.b, 1f);
            }
            catch
            {
                return fallback;
            }
        }

        private static float EffectiveCep(float slantRange)
        {
            float cep = slantRange * (Plugin.DispersionMilliradians.Value / 1000f);
            float floor = Plugin.MinDispersionMeters.Value;
            float ceiling = Plugin.MaxDispersionMeters.Value;
            if (floor > 0f) cep = Mathf.Max(cep, floor);
            if (ceiling > 0f) cep = Mathf.Min(cep, ceiling);
            return cep;
        }

        private static Vector3 NoseReferenced(Aircraft aircraft)
        {
            Vector3 v = aircraft.rb.velocity;

            float below = Plugin.HudNoseAimBelowKph.Value;
            if (below <= 0f) return v;

            float kph = v.magnitude * 3.6f;
            if (kph >= below + NoseAimBlendKph) return v;

            Vector3 flat = new Vector3(v.x, 0f, v.z);
            Vector3 noseFlat = new Vector3(aircraft.transform.forward.x, 0f,
                                           aircraft.transform.forward.z);
            if (noseFlat.sqrMagnitude < 1e-6f) return v;

            Vector3 substituted = noseFlat.normalized * flat.magnitude;
            substituted.y = v.y;

            float blend = 1f - Mathf.Clamp01((kph - below) / Mathf.Max(NoseAimBlendKph, 0.01f));
            return Vector3.Lerp(v, substituted, blend);
        }

        private const float NoseAimBlendKph = 40f;

        private static Color HudColor()
        {
            return new Color(
                PlayerSettings.hudColorR / 255f,
                PlayerSettings.hudColorG / 255f,
                PlayerSettings.hudColorB / 255f,
                1f);
        }

        private static Color Fade(Color c, float a) => new Color(c.r, c.g, c.b, a);

        private static Vector2? FlightPathMarkerScreen(Camera cam)
        {
            FlightHud? fh = SceneSingleton<FlightHud>.i;
            if (fh == null || fh.velocityVector == null) return null;
            Vector3 p = fh.velocityVector.transform.position;
            return new Vector2(p.x, p.y);
        }

        private static float EjectionSpeed(WeaponStation station)
        {

            try
            {
                foreach (Weapon w in station.Weapons)
                {
                    if (w is TenpinLauncher tl) return tl.ejectionVelocity.z;
                }
            }
            catch {  }
            return 0f;
        }

        private bool OurWeaponSelected(out Aircraft aircraft, out WeaponStation station)
        {
            aircraft = null!;
            station = null!;

            if (!Plugin.HudEnabled.Value) return false;

            CombatHUD? hud = SceneSingleton<CombatHUD>.i;
            if (hud == null || hud.aircraft == null || hud.aircraft.disabled) return false;

            WeaponStation? ws = hud.GetWeaponStation();
            if (ws == null || ws.WeaponInfo == null) return false;
            if (!PluginInfo.IsOurWeaponName(ws.WeaponInfo.weaponName)) return false;
            if (ws.Ammo <= 0) return false;

            _presentable = true;

            if (Plugin.HudHideWithGear.Value && hud.aircraft.gearDeployed)
                _presentable = false;

            if (Plugin.HudCockpitOnly.Value &&
                CameraStateManager.cameraMode != CameraMode.cockpit)
                _presentable = false;

            aircraft = hud.aircraft;
            station = ws;
            return true;
        }

        private TrajectorySolver.RoundSpec? ResolveSpec(WeaponStation station)
        {
            GameObject? go = station?.WeaponInfo?.weaponPrefab;
            Missile? prefab = go != null ? go.GetComponent<Missile>() : null;

            if (prefab == null)
            {

                WarnOnce("nospec",
                    $"[Tenpin] The selected station's WeaponInfo " +
                    $"('{station?.WeaponInfo?.weaponName ?? "null"}') names no round prefab, " +
                    "so there is no flight model to solve and the HUD is drawing nothing. " +
                    "Check WeaponInfo.weaponPrefab on that weapon.");
                return null;
            }

            if (!_specs.TryGetValue(prefab, out TrajectorySolver.RoundSpec cached))
            {
                TrajectorySolver.RoundSpec? made =
                    RoundSpecFactory.FromMissile(prefab, Plugin.Log);
                if (made == null) return null;
                cached = made;
                _specs[prefab] = cached;

                Plugin.Log.LogInfo(
                    $"[Tenpin] HUD flight model solved from '{prefab.name}', which " +
                    $"'{station?.WeaponInfo?.weaponName}' fires.");
            }
            return cached;
        }

        private static readonly System.Collections.Generic.HashSet<string> _warned =
            new System.Collections.Generic.HashSet<string>();

        private static void WarnOnce(string key, string message)
        {
            if (!_warned.Add(key)) return;
            Plugin.Log.LogWarning(message);
        }

        private void EnsureCanvas()
        {
            if (_canvas != null) return;

            var go = new GameObject("TenpinHud");
            go.transform.SetParent(transform, worldPositionStays: false);

            _canvas = go.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;

            _canvas.sortingOrder = 50;

            var vecGo = new GameObject("Strokes");
            vecGo.transform.SetParent(go.transform, worldPositionStays: false);
            _vec = vecGo.AddComponent<HudVectorGraphic>();
            _vec.raycastTarget = false;
            Stretch(_vec.rectTransform);
        }

        private static void Stretch(RectTransform rt)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
            rt.pivot = Vector2.zero;
        }

        private float _panelOriginX = float.NaN;
        private float _panelBottomY;

        private void SetText(ref int index, Vector2 at, string content, Color color, float px)
        {
            if (!float.IsNaN(_panelOriginX) && Mathf.Abs(at.x - _panelOriginX) < 1f)
                _panelBottomY = Mathf.Min(_panelBottomY, at.y);

            TextMeshProUGUI? t = TextAt(index);
            if (t == null) { index++; return; }

            t.enabled = true;
            t.text = content;
            t.color = color;
            t.fontSize = 15f * px;
            t.rectTransform.anchoredPosition = at;
            index++;
        }

        private TextMeshProUGUI? TextAt(int index)
        {
            while (_texts.Count <= index)
            {
                TMP_FontAsset? font = Font();
                if (font == null) return null;

                var go = new GameObject($"Text{_texts.Count}");
                go.transform.SetParent(_canvas!.transform, worldPositionStays: false);
                var t = go.AddComponent<TextMeshProUGUI>();
                t.font = font;
                t.raycastTarget = false;
                t.alignment = TextAlignmentOptions.BottomLeft;

                t.fontStyle = FontStyles.Bold;
                Material mat = t.fontMaterial;
                mat.SetFloat(ShaderUtilities.ID_OutlineWidth, 0.16f);
                mat.SetColor(ShaderUtilities.ID_OutlineColor, new Color(0f, 0f, 0f, 0.85f));
                mat.SetFloat(ShaderUtilities.ID_FaceDilate, 0.08f);
                t.enableWordWrapping = false;

                RectTransform rt = t.rectTransform;
                rt.anchorMin = Vector2.zero;
                rt.anchorMax = Vector2.zero;
                rt.pivot = Vector2.zero;
                rt.sizeDelta = new Vector2(420f, 26f);

                _texts.Add(t);
            }
            return _texts[index];
        }

        private TMP_FontAsset? Font()
        {
            if (_font != null) return _font;
            var now = Time.unscaledTime;
            if (now < _nextFontSearch && _nextFontSearch - now <= 2f) return null;
            _nextFontSearch = now + 2f;
            var hud = FlightHud.i;
            var label = hud != null ? hud.GetComponentInChildren<TextMeshProUGUI>(true) : null;
            _font = label != null ? label.font : TMP_Settings.defaultFontAsset;
            if (_font != null) return _font;

            var any = UnityEngine.Object.FindObjectOfType<TextMeshProUGUI>();
            if (any != null && any.font != null)
            {
                _font = any.font;
                return _font;
            }

            if (!_fontSearched && Time.timeSinceLevelLoad > 20f)
            {
                _fontSearched = true;
                if (!_loggedFontMissing)
                {
                    _loggedFontMissing = true;

                    Plugin.Log.LogWarning(
                        "[Tenpin] No font to borrow, so the HUD text will not render.");
                }
            }
            return null;
        }

        private void HideTextsFrom(int index)
        {
            for (int i = index; i < _texts.Count; i++)
            {
                if (_texts[i] != null) _texts[i].enabled = false;
            }
        }

        private void Hide()
        {
            Solution.Valid = false;
            _hasImpact = false;
            _mapMarker.Hide();
            HideVisuals();
        }

        private void HideVisuals()
        {
            if (_vec != null)
            {
                _vec.Begin();
                _vec.End();
                _vec.enabled = false;
            }
            HideTextsFrom(0);
        }
    }
}
