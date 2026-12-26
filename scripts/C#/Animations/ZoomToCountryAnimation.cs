using Godot;
using System.Threading.Tasks;

/// <summary>
/// Smoothly pans and zooms the camera to center on a country.
/// Pair with ReturnCameraAnimation in AfterAnimations to restore the camera afterwards.
/// </summary>
public class ZoomToCountryAnimation : ChangeEventAnimation
{
    private readonly int _countryId;
    private readonly float _targetZoom;

    /// <summary>Whether the last one moved the camera, so <see cref="ReturnCameraAnimation"/> does not undo the player's own panning when it did not.</summary>
    public static bool MovedCamera { get; private set; }

    /// <param name="countryId">The country to zoom to.</param>
    /// <param name="targetZoom">Zoom level to reach (higher = more zoomed in). Defaults to 0.6.</param>
    public ZoomToCountryAnimation(int countryId, float targetZoom = 0.6f)
    {
        _countryId = countryId;
        _targetZoom = targetZoom;
    }

    protected override async Task AnimateForTargetFaction()
    {
        Camera2D camera = InputManager.Current?.Camera;
        // No local camera means nothing to pan - a dedicated server, or a Player scene freed while this
        // was still queued. Pairs with the same guard in ReturnCameraAnimation.
        if (camera == null) return;

        CountryState country = CountryState.ForId(_countryId);
        Vector2 targetPosition = country.CountryScene.GlobalCenter;
        Vector2 targetZoomVec  = new Vector2(_targetZoom, _targetZoom);
        double  duration       = GameSettings.DurationMediumSeconds;

        // In 3D a zoom also tilts the view, which reads as the camera chasing the unit. Stay put when the
        // country is in view already, and otherwise only glide to it.
        if (Board3D.Active is Board3D board)
        {
            MovedCamera = !board.Shows(targetPosition);
            if (!MovedCamera) return;
            targetZoomVec = camera.Zoom;
        }
        MovedCamera = true;

        DebugUtilities.PrintPeer($"{camera}");
        DebugUtilities.PrintPeer($"{camera.GetMultiplayerAuthority()}");
        DebugUtilities.PrintPeer("Zooming to country " + country.Label + " at position " + targetPosition + " with zoom " + _targetZoom);

        Tween tween = camera.CreateTween().SetParallel();
        // global_position, not position: GlobalCenter is a global point and the camera sits under the
        // Player scene, which Game/Players offsets. See InputManager.ApplyCameraBounds.
        tween.TweenProperty(camera, "global_position", targetPosition, duration)
             .SetTrans(Tween.TransitionType.Sine)
             .SetEase(Tween.EaseType.InOut);
        tween.TweenProperty(camera, "zoom", targetZoomVec, duration)
             .SetTrans(Tween.TransitionType.Sine)
             .SetEase(Tween.EaseType.InOut);

        await camera.ToSignal(tween, Tween.SignalName.Finished);
        DebugUtilities.PrintPeer("Finished zooming to country " + country.Label);
        tween.Dispose();
    }
}
