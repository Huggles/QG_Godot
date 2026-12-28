using Godot;

/// <summary>3D particles that stop, fade and disappear together with the 2D ones they copy.</summary>
public partial class MirroredParticles : CpuParticles3D
{
    public CpuParticles2D Source { get; init; }

    public override void _Process(double delta)
    {
        if (!IsInstanceValid(Source))
        {
            QueueFree();
            return;
        }
        if (!OneShot && !Source.Emitting) Emitting = false;
        Transparency = 1f - Source.Modulate.A;
    }
}
