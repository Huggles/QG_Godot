using Godot;

/// <summary>3D particles that stop and disappear together with the 2D ones they copy.</summary>
public partial class MirroredParticles : CpuParticles3D
{
    public CpuParticles2D Source { get; init; }

    public override void _Process(double delta)
    {
        if (!IsInstanceValid(Source)) QueueFree();
        else if (!OneShot && !Source.Emitting) Emitting = false;
    }
}
