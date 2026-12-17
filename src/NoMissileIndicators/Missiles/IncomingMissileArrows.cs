using System.Collections.Generic;
using System.Reflection;
using NoMissileIndicators.Tracking;
using HarmonyLib;
using NuclearOption.PhysicalHUD;
using UnityEngine;
using UnityEngine.UI;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;

namespace NoMissileIndicators.Missiles;

/// <summary>
/// One arrow on a ring around the screen centre per incoming missile outside the view, so it can be found and shot down.
/// Only missiles the game already warns you about count (<see cref="MissileWarning.knownMissiles"/>), and each arrow
/// points where the game's own flashing HUD marker for that missile sits (<see cref="MissileTrack"/>), so the arrows
/// reveal nothing the HUD doesn't. Each arrow is a copy of the game's own off-screen target arrow from
/// <see cref="CombatHUD"/>, so it shares the HUD canvas, sprite, and visibility. It flashes as the game's missile warning does.
/// The ProjectWingman style draws a <see cref="WingmanSphere"/> plate toward every warned missile instead, in one
/// <see cref="WingmanSphereGraphic"/> beside the target arrow.
/// </summary>
internal sealed class IncomingMissileArrows
{
    private static readonly FieldInfo? TargetArrowField = AccessTools.DeclaredField(typeof(CombatHUD), "targetArrow");

    private readonly ModSettings _settings;
    private readonly List<Image> _arrows = new();
    private readonly KnownPositions _known = new();
    private CombatHUD? _hud;
    private Image? _source;
    private readonly List<WingmanShape> _shapes = new();
    private WingmanSphereGraphic? _sphere;
    private IndicatorStyle _style;

    public IncomingMissileArrows(ModSettings settings) => _settings = settings;

    /// <summary>False when this game version has no <c>CombatHUD.targetArrow</c> to copy: no missile arrows.</summary>
    public static bool ArrowFieldFound => TargetArrowField is not null;

    public void Render()
    {
        if (_style != _settings.Style.Value)
        {
            Reset();
            _style = _settings.Style.Value;
        }

        var hud = SceneSingleton<CombatHUD>.i;
        if (hud == null || !EnsureSource(hud))
        {
            // Leaving the mission destroys the HUD, and our arrows with it: touching one now would throw.
            Reset();
            return;
        }

        var shown = 0;
        var camera = SceneSingleton<CameraStateManager>.i?.mainCamera;
        var aircraft = hud.aircraft;
        if (_settings.ShowMissileArrows.Value && aircraft != null && !aircraft.disabled && camera != null && !HudHidden() &&
            aircraft.GetMissileWarningSystem() is { } warning)
        {
            var halfScreen = new NumericsVector2(Screen.width * 0.5f, Screen.height * 0.5f);
            var focalPixels = halfScreen.Y / Mathf.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad);
            var ringRadius = Screen.height * _settings.RingSize.Value / 100f;
            // The game's flash for a locked missile's notch indicator (ThreatItem.AnimateItem): yellow to red, about 3 Hz.
            var flashing = Color.Lerp(_settings.FlashColor.Value, _settings.MissileArrowColor.Value, Mathf.Sin(Time.timeSinceLevelLoad * 20f) + 0.5f);
            var sphere = _style == IndicatorStyle.ProjectWingman ? Sphere() : null;
            // The sphere's plates sit at its rim on every side, so it stops short of the screen's top and bottom.
            var sphereRadius = Mathf.Min(ringRadius, halfScreen.Y * 0.85f);
            sphere?.Clear();
            foreach (var missile in warning.knownMissiles)
            {
                if (missile == null || missile.disabled)
                {
                    continue;
                }

                var state = MissileTrack(hud, missile, out var global);
                if (!_known.TryResolve(missile.persistentID.Id, state, new NumericsVector3(global.x, global.y, global.z), out var known))
                {
                    continue;
                }

                var local = camera.transform.InverseTransformPoint(new GlobalPosition(known.X, known.Y, known.Z).ToLocalPosition());
                var cameraSpace = new NumericsVector3(local.x, local.y, local.z);
                if (sphere != null)
                {
                    _shapes.Clear();
                    WingmanSphere.Build(cameraSpace, sphereRadius, _shapes);
                    sphere.Add(_shapes, state == TrackState.Live ? 1f : 0.5f); // the game fades an outdated marker to half
                    shown++;
                    continue;
                }

                if (ScreenEdge.OnScreen(cameraSpace, halfScreen, focalPixels))
                {
                    continue;
                }

                var pin = ScreenEdge.Pin(cameraSpace, halfScreen, ringRadius);

                var arrow = Arrow(shown++);
                arrow.transform.position = new Vector3(halfScreen.X + pin.X, halfScreen.Y + pin.Y, 0f);
                arrow.transform.localEulerAngles = new Vector3(0f, 0f, Mathf.Atan2(pin.Y, pin.X) * Mathf.Rad2Deg - 90f);
                var color = flashing;
                if (state != TrackState.Live)
                {
                    color.a *= 0.5f; // the game fades an outdated HUD marker to half, too
                }

                arrow.color = color;
                arrow.enabled = true;
            }
        }

        if (_sphere != null)
        {
            _sphere.Red = _settings.MissileArrowColor.Value;
            _sphere.Yellow = _settings.FlashColor.Value;
            _sphere.PixelScale = Screen.height / 1080f;
            _sphere.Redraw();
            _sphere.enabled = shown > 0;
        }

        for (var i = shown; i < _arrows.Count; i++)
        {
            _arrows[i].enabled = false;
        }
    }

    public void Reset()
    {
        foreach (var arrow in _arrows)
        {
            if (arrow != null)
            {
                Object.Destroy(arrow.gameObject);
            }
        }

        _arrows.Clear();
        if (_sphere != null)
        {
            Object.Destroy(_sphere.gameObject);
        }

        _sphere = null;
        _known.Forget();
        _hud = null;
        _source = null;
    }

    /// <summary>
    /// The position the game's HUD marker for the missile shows (<c>PhysicalHUDMarkerManager</c>): the missile itself
    /// while the faction's track of it is current, the track's last known position once it isn't. A missile the faction
    /// has no track of gets no marker, so it is unknown. The 3D HUD reads the track directly and never updates the
    /// flat HUD's <c>HUDUnitMarker.outdated</c>, so that flag would keep every missile live.
    /// </summary>
    private static TrackState MissileTrack(CombatHUD hud, Missile missile, out GlobalPosition position)
    {
        position = default;
        var hq = hud.aircraft.NetworkHQ;
        var track = hq != null ? hq.GetTrackingData(missile.persistentID) : null;
        if (track is null)
        {
            return TrackState.Unknown;
        }

        position = track.GetPosition();
        return track.Observed() ? TrackState.Live : TrackState.Stale;
    }

    /// <summary>
    /// The pause menu's Hide HUD button disables <c>PhysicalHUDRoot</c> (<c>LeaderboardMenu.OnHideHUDClicked</c>), which
    /// hides the 3D HUD and its missile markers but not the flat canvas the arrows are drawn on. Under the 2D HUD the root
    /// is inactive and the button changes nothing on screen, so neither do the arrows.
    /// </summary>
    private static bool HudHidden()
    {
        var root = SceneSingleton<PhysicalHUDRoot>.i;
        return root != null && root.gameObject.activeSelf && !root.enabled;
    }

    /// <summary>
    /// A new scene brings a new CombatHUD, and the old one took our arrows with it. The arrows share one parent,
    /// so if the first one is gone, they all are.
    /// </summary>
    private bool EnsureSource(CombatHUD hud)
    {
        if (ReferenceEquals(_hud, hud) && _source != null && (_arrows.Count == 0 || _arrows[0] != null) &&
            (_sphere is null || _sphere != null))
        {
            return true;
        }

        Reset();
        if (TargetArrowField?.GetValue(hud) is not Image source)
        {
            return false;
        }

        _hud = hud;
        _source = source;
        return true;
    }

    private WingmanSphereGraphic Sphere()
    {
        if (_sphere != null)
        {
            return _sphere;
        }

        _sphere = new GameObject("NoMissileIndicatorSphere", typeof(RectTransform)).AddComponent<WingmanSphereGraphic>();
        _sphere.gameObject.layer = _source!.gameObject.layer;
        _sphere.transform.SetParent(_source.transform.parent, false);
        _sphere.raycastTarget = false;
        return _sphere;
    }

    private Image Arrow(int index)
    {
        if (index < _arrows.Count)
        {
            return _arrows[index];
        }

        var arrow = Object.Instantiate(_source!, _source!.transform.parent);
        arrow.name = "NoMissileIndicator";
        arrow.raycastTarget = false;
        // The copy takes the target arrow's children too; any label among them would show the target's name.
        foreach (Transform child in arrow.transform)
        {
            Object.Destroy(child.gameObject);
        }

        _arrows.Add(arrow);
        return arrow;
    }
}
