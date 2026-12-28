shader_type spatial;
render_mode unshaded, blend_add, depth_draw_never, shadows_disabled, cull_disabled;

// The light a target's coin throws round itself. Lies flat at the coin's edge; the coin hides the middle.
uniform vec3 color : source_color = vec3(1.0);
uniform float strength = 0.0;

const float COIN = 0.625; // the coin's radius within this quad: 1 / Piece3D.HaloSize

void fragment() {
	float r = length(UV * 2.0 - 1.0);
	float fade = 1.0 - smoothstep(COIN * 0.95, 1.0, r);
	ALBEDO = color * strength;
	ALPHA = fade * fade;
}
