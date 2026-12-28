shader_type spatial;
#include "res://assets/materials/shaders/Piece3DBurn.gdshaderinc"

// The coin a 3D piece stands on: faction paint, with a glowing border while the unit is a target.
uniform vec3 paint : source_color = vec3(1.0);
uniform vec3 border_color : source_color = vec3(1.0);
uniform float border_glow = 0.0; // 0-1, the light along the coin's edge
uniform int border_layers = 2;     // only cameras that draw one of these layers see that light

const float FACE = 0.965; // PieceMeshes.BuildCoin
const float RING = 0.80;  // the darker middle ends here
const float GLOW = 0.1;   // keeps the paint readable in the unit's shadow

varying float facing_up;
varying flat float border_light;

void vertex() {
	model_position = VERTEX;
	facing_up = NORMAL.y;
	border_light = (int(CAMERA_VISIBLE_LAYERS) & border_layers) != 0 ? border_glow : 0.0;
}

void fragment() {
	float r = length(model_position.xz) / FACE;
	vec3 color = paint * 0.62;
	float border = 1.0;
	if (facing_up > 0.99) {
		float soft = max(fwidth(r), 0.004);
		color = mix(paint * 0.55, paint, smoothstep(RING - soft, RING + soft, r));
		float groove = 1.0 - smoothstep(0.012, 0.012 + soft, abs(r - RING));
		float lip = smoothstep(0.975 - soft, 0.975, r);
		color *= 1.0 - 0.8 * max(groove, lip);
		border = smoothstep(0.90, 0.97, r);
	}
	ALBEDO = color;
	EMISSION = color * GLOW + border_color * border * border_light * 1.3;
	ROUGHNESS = 0.5;
	METALLIC = 0.1;
	if (burn > 0.0) {
		float left = unburnt();
		if (left < 0.0) discard;
		ALBEDO = mix(ALBEDO * (1.0 - 0.7 * burn), vec3(0.01), 1.0 - smoothstep(0.0, 1.0, left));
		EMISSION = vec3(1.0, 0.22, 0.02) * 3.0 * (smoothstep(0.05, 0.3, left) - smoothstep(0.3, 0.9, left));
	}
}
