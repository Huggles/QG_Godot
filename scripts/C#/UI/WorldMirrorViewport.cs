using Godot;

/// <summary>
/// Makes this SubViewport render the same 2D world as the viewport it is displayed in, turning it
/// into a second view of the board rather than an empty world of its own.
///
/// Every Viewport constructs its own World2D, so a SubViewport left alone renders only its own
/// children — a picture-in-picture set up that way shows nothing but whatever was parented under it.
/// World2D is a runtime object owned by the root Window and cannot be referenced from a .tscn, so
/// the hand-off has to happen in code.
///
/// Owns the whole cull-mask contract that goes with that, because sharing the world also pulls in
/// every CanvasLayer in it — the HUD, and this viewport's own container, which would then render
/// itself recursively. The layers below are the two halves of the answer: what this viewport renders,
/// and what the main window viewport does not.
/// </summary>
public partial class WorldMirrorViewport : SubViewport
{
    /// <summary>Bit 1 — the world. Every board node's default, rendered by both viewports.</summary>
    public const uint WorldLayer = 1;

    /// <summary>
    /// Bit 2 — the HUD. Carried by the Interface/modal/toast CanvasLayers so this viewport does not
    /// render the user interface it is displayed inside.
    /// </summary>
    public const uint UiLayer = 2;

    /// <summary>
    /// Bit 3 — drawn in this viewport and NOWHERE else. What a unit's indicator sits on while it
    /// belongs to the focus view alone: the main window viewport has this bit stripped from its cull
    /// mask below, so a node here is invisible on the board while still being drawn in the PiP.
    ///
    /// Culling is hierarchical — a CanvasItem is drawn only if it AND every parent shares a bit with
    /// the mask — so an indicator on this layer under a UnitScene on <see cref="WorldLayer"/> is drawn
    /// by a mask of WorldLayer|FocusOnlyLayer and pruned by a mask without bit 3.
    /// </summary>
    public const uint FocusOnlyLayer = 4;

    /// <summary>Bit 4: the 2D board's root. The main window drops it while <see cref="Board3D"/> draws the board; this view shows the 3D board too then.</summary>
    public const uint BoardRootLayer = 8;

    private const uint FlatMask = WorldLayer | FocusOnlyLayer | BoardRootLayer;

    private Camera3D _camera; // only while the board is in 3D

    public override void _Ready()
    {
        // GetParent() first: Node.GetViewport() called on a Viewport returns *itself*, so going
        // straight to GetViewport() here would assign this viewport's own world back to itself.
        Viewport main = GetParent().GetViewport();
        World2D = main.World2D;

        // Set here rather than in the .tscn because the second line cannot be: the root Window's cull
        // mask is runtime state with no project setting behind it, and stripping the bit there is what
        // makes FocusOnlyLayer mean "focus only" at all.
        CanvasCullMask = FlatMask;
        main.CanvasCullMask &= ~FocusOnlyLayer;
    }

    /// <summary>Follows the board into 3D and back. The Camera2D stays what aims this view either way.</summary>
    public override void _Process(double delta)
    {
        Board3D board = Board3D.Active;
        if (board != null != (_camera != null)) Show3D(board != null);
        if (_camera != null && GetCamera2D() is { } flat && GetParent<Control>().IsVisibleInTree())
            board.AimFocusCamera(_camera, flat.GlobalPosition, Size.Y / flat.Zoom.Y);
    }

    /// <summary>The 3D world needs no hand-off: a viewport without one of its own uses its parent's.</summary>
    private void Show3D(bool shown)
    {
        Disable3D = !shown;
        Msaa3D = shown ? Msaa.Msaa4X : Msaa.Disabled;
        CanvasCullMask = shown ? 0 : FlatMask;
        if (shown)
        {
            _camera = Board3D.MakeFocusCamera();
            AddChild(_camera);
            _camera.MakeCurrent();
        }
        else
        {
            _camera.QueueFree();
            _camera = null;
        }
    }
}
