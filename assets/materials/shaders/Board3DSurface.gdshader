shader_type spatial;

// The 3D board's land and water when they show the painted map.
#include "Board3DShared.gdshaderinc"

uniform sampler2D map_texture : source_color, filter_linear_mipmap_anisotropic, repeat_disable;
uniform sampler2D border_map : filter_linear, repeat_disable; // 255ths: map pixels to the nearest land border
uniform bool is_water = false;

const float BORDER_PX = 3.5;
const float HEIGHT_CELL_PX = 4.0; // BoardTerrain.Cell

varying float height;
varying vec2 ground_at;

void vertex() {
	height = VERTEX.y;
	ground_at = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xz;
}

void fragment() {
	vec3 albedo = texture(map_texture, UV).rgb;

	ROUGHNESS = 0.95;
	SPECULAR = 0.2;

	if (is_water) {
		// The painted sea borders stay free of foam.
		vec2 slope = water_slope(UV, smoothstep(0.04, 0.16, dot(albedo, vec3(0.333))), TIME, albedo);
		NORMAL = normalize((VIEW_MATRIX * vec4(normalize(vec3(slope.x, 1.0, slope.y)), 0.0)).xyz);
		ROUGHNESS = 0.35;
		SPECULAR = 0.5;
	} else {
		vec3 up = normalize((VIEW_MATRIX * vec4(0.0, 1.0, 0.0, 0.0)).xyz);
		float steep = 1.0 - clamp(dot(NORMAL, up), 0.0, 1.0);
		// Snow keeps off the borders and rock only darkens the map, so its own ink stays readable; a soft line backs it up.
		float border = texture(border_map, (UV * map_size / HEIGHT_CELL_PX + 0.5) / vec2(textureSize(border_map, 0))).r * 255.0;
		float open_ground = smoothstep(BORDER_PX * 2.0, BORDER_PX * 7.0, border);
		albedo = mix(albedo, albedo * 0.5, smoothstep(0.12, 0.45, steep) * 0.7 * mix(0.5, 1.0, open_ground));
		// Mountains get crags from the noise, and snow only on the highest tips.
		vec2 crag = texture(wave_normals, UV * map_size / 170.0).xy * 2.0 - 1.0 + (texture(wave_normals, UV * map_size / 61.0).xy * 2.0 - 1.0) * 0.7;
		float mountain = smoothstep(0.20, 0.34, height);
		NORMAL = normalize(NORMAL + (VIEW_MATRIX * vec4(crag.x, 0.0, crag.y, 0.0)).xyz * mountain * mix(0.35, 0.75, open_ground));
		float line = height + (crag.x + crag.y) * 0.12 - steep * 0.2;
		albedo = mix(albedo, albedo * vec3(0.62, 0.60, 0.60), mountain * 0.75);
		albedo = mix(albedo, vec3(0.58, 0.60, 0.63), smoothstep(0.38, 0.50, line) * 0.75 * open_ground);
		albedo *= mix(0.35, 1.0, smoothstep(BORDER_PX * 0.3, BORDER_PX * 1.6, border));
	}

	vec4 glow;
	int lit;
	vec3 ground = country_colors(UV, albedo, glow, lit);
	ALBEDO = ground * cloud_shadow(ground_at, height, TIME);
	EMISSION = country_glow(UV, glow, lit, TIME);
}
