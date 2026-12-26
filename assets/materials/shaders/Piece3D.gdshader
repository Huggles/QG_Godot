shader_type spatial;
#include "res://assets/materials/shaders/Piece3DBurn.gdshaderinc"

uniform vec3 albedo : source_color = vec3(1.0);

void vertex() {
	model_position = VERTEX;
}

void fragment() {
	ALBEDO = albedo;
	ROUGHNESS = 0.6;
	METALLIC = 0.08;
	if (burn > 0.0) {
		float left = unburnt();
		if (left < 0.0) discard;
		float flicker = 0.75 + 0.25 * sin(TIME * 23.0 + model_position.x * 30.0);
		ALBEDO = mix(albedo * (1.0 - 0.7 * burn), vec3(0.01), 1.0 - smoothstep(0.0, 1.0, left));
		EMISSION = vec3(1.0, 0.22, 0.02) * 3.0 * flicker * (smoothstep(0.05, 0.3, left) - smoothstep(0.3, 0.9, left));
	}
}
