shader_type spatial;
// COLOR holds how far a point is from each side of its triangle (PieceMeshes.Part), in model units.
#include "res://assets/materials/shaders/Piece3DBurn.gdshaderinc"

uniform vec3 albedo : source_color = vec3(1.0);

void vertex() {
	model_position = VERTEX;
}

void fragment() {
	// A painted miniature: shaded low down, brighter on top, dry-brushed edges, and a satin shine.
	vec3 up = normalize((VIEW_MATRIX * vec4(0.0, 1.0, 0.0, 0.0)).xyz);
	float top = clamp(dot(NORMAL, up), 0.0, 1.0);
	float patches = burn_noise(model_position * 11.0) * 0.6 + burn_noise(model_position * 34.0) * 0.4;
	float low = 1.0 - smoothstep(0.0, 0.42, model_position.y);
	float side = min(COLOR.r, min(COLOR.g, COLOR.b));
	float px = fwidth(side);
	float worn = 1.0 - smoothstep(0.004, max(0.013, px * 1.5), side - 0.004 * patches);
	float recess = 1.0 - smoothstep(0.01, 0.06, side);
	vec3 paint = albedo * mix(0.42, 1.12, top) * mix(0.80, 1.14, patches);
	paint *= 1.0 - 0.55 * low;
	paint *= 1.0 - 0.18 * recess;
	paint = mix(paint, albedo * 1.35 + vec3(0.10, 0.095, 0.08), worn * mix(0.45, 0.8, patches));
	ALBEDO = paint;
	ROUGHNESS = mix(0.32, 0.55, patches);
	SPECULAR = 0.6;
	METALLIC = 0.1;
	if (burn > 0.0) {
		float left = unburnt();
		if (left < 0.0) discard;
		float flicker = 0.75 + 0.25 * sin(TIME * 23.0 + model_position.x * 30.0);
		ALBEDO = mix(albedo * (1.0 - 0.7 * burn), vec3(0.01), 1.0 - smoothstep(0.0, 1.0, left));
		EMISSION = vec3(1.0, 0.22, 0.02) * 3.0 * flicker * (smoothstep(0.05, 0.3, left) - smoothstep(0.3, 0.9, left));
	}
}
