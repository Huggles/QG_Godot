shader_type spatial;
#include "res://assets/materials/shaders/Piece3DBurn.gdshaderinc"

// The coin a 3D piece stands on: faction paint, with the bullseye in the middle while the unit is a target.
uniform vec3 paint : source_color = vec3(1.0);
uniform sampler2D bullseye : source_color, filter_linear_mipmap_anisotropic, repeat_disable;
uniform bool is_target = false;
uniform vec3 tint : source_color = vec3(1.0);
uniform float glow = 0.0;
uniform vec3 border_color : source_color = vec3(1.0);
uniform float border_glow = 0.0; // 0-1, the light along the coin's edge

const float FACE = 0.965; // PieceMeshes.BuildCoin
const float RING = 0.80;  // the bullseye ends and the plain paint starts here
const vec2 ART_CENTER = vec2(0.4985, 0.480); // of the disc within Target_Unit.png
const float ART_RADIUS = 0.464;

varying float facing_up;

void vertex() {
	model_position = VERTEX;
	facing_up = NORMAL.y;
}

void fragment() {
	float r = length(model_position.xz) / FACE;
	vec3 color = paint * 0.62;
	float border = 1.0;
	if (facing_up > 0.99) {
		float soft = max(fwidth(r), 0.004);
		vec2 uv = ART_CENTER + model_position.xz / (FACE * RING) * ART_RADIUS;
		vec3 middle = is_target ? texture(bullseye, uv).rgb : paint * 0.55;
		color = mix(middle, paint, smoothstep(RING - soft, RING + soft, r));
		float groove = 1.0 - smoothstep(0.012, 0.012 + soft, abs(r - RING));
		float lip = smoothstep(0.975 - soft, 0.975, r);
		color *= 1.0 - 0.8 * max(groove, lip);
		border = smoothstep(0.90, 0.97, r);
	}
	ALBEDO = color * tint;
	EMISSION = color * tint * glow + border_color * border * border_glow * 1.3;
	ROUGHNESS = 0.5;
	METALLIC = 0.1;
	if (burn > 0.0) {
		float left = unburnt();
		if (left < 0.0) discard;
		ALBEDO = mix(ALBEDO * (1.0 - 0.7 * burn), vec3(0.01), 1.0 - smoothstep(0.0, 1.0, left));
		EMISSION = vec3(1.0, 0.22, 0.02) * 3.0 * (smoothstep(0.05, 0.3, left) - smoothstep(0.3, 0.9, left));
	}
}
