shader_type spatial;

// The 3D board's land and water. Both draw the painted map; per-country glow and tactical stripes come
// from `palette`: one column per country (id + 1; 0 is none), row 0 the glow (strength in alpha), rows 1-3 the stripes.
uniform sampler2D map_texture : source_color, filter_linear_mipmap_anisotropic, repeat_disable;
uniform sampler2D id_map : filter_nearest, repeat_disable;
uniform sampler2D border_map : filter_linear, repeat_disable; // 255ths: map pixels to the nearest land border
uniform sampler2D palette : source_color, filter_nearest, repeat_disable;
uniform sampler2D wave_normals : hint_normal, filter_linear_mipmap, repeat_enable;
uniform vec2 map_size = vec2(4000.0, 2089.0);
uniform bool is_water = false;
uniform bool waves = false; // swell and whitecaps on the water
uniform float cloud_shade = 0.0; // how dark the clouds' shadows are
uniform float foam_rarity = 0.52; // noise level a whitecap starts at: higher is fewer
uniform vec2 sun_shift; // ground distance sunlight covers per unit it falls

#include "Clouds3D.gdshaderinc"

const float EDGE_PX = 16.0;
const float STRIPE_PX = 56.0;
const float BORDER_PX = 3.5;
const float HEIGHT_CELL_PX = 4.0; // BoardTerrain.Cell


varying float height;
varying vec2 ground_at;

int id_at(vec2 uv) {
	return int(texture(id_map, uv).r * 255.0 + 0.5);
}

vec3 stripe_at(int id, vec2 uv, vec3 ground) {
	vec4 first = texelFetch(palette, ivec2(id, 1), 0);
	if (id == 0 || first.a < 0.5) return ground;
	int count = 1 + int(texelFetch(palette, ivec2(id, 2), 0).a > 0.5) + int(texelFetch(palette, ivec2(id, 3), 0).a > 0.5);
	float band = floor(dot(uv * map_size, vec2(0.7071)) / STRIPE_PX);
	vec3 stripe = texelFetch(palette, ivec2(id, 1 + int(mod(band, float(count)))), 0).rgb;
	return mix(ground * 0.4, stripe * 0.5, 0.8);
}

// One train of rolling waves: its slope in xy, and in z how close to a crest (0-1). Speed is in waves per hour, whole as TIME starts over then.
vec3 wave_train(vec2 at, vec2 heading, float wavelength, float per_hour, float bend) {
	float phase = TAU * (dot(at, heading) / wavelength - per_hour / 3600.0 * TIME) + bend;
	return vec3(heading * cos(phase), 0.5 + 0.5 * sin(phase));
}

void vertex() {
	height = VERTEX.y;
	ground_at = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xz;
}

void fragment() {
	vec3 albedo = texture(map_texture, UV).rgb;

	ROUGHNESS = 0.95;
	SPECULAR = 0.2;

	if (is_water) {
		vec2 p = UV * map_size / 420.0;
		vec2 a = texture(wave_normals, p + vec2(TIME * 0.010, TIME * 0.006)).xy * 2.0 - 1.0;
		vec2 b = texture(wave_normals, p * 1.7 - vec2(TIME * 0.008, TIME * 0.011)).xy * 2.0 - 1.0;
		vec2 slope = (a + b) * 0.16;
		if (waves) {
			vec2 at = UV * map_size / 100.0;
			vec2 bend = texture(wave_normals, at / 11.0 + vec2(TIME * 0.0025, 0.0)).xy * 2.0 - 1.0;
			vec3 swell = wave_train(at, vec2(0.94, 0.34), 1.15, 900.0, bend.x * 9.0);
			vec3 chop = wave_train(at, vec2(0.77, -0.64), 0.62, 1500.0, bend.y * 9.0);
			// Waves come in groups, with calmer water between.
			float group = smoothstep(0.30, 0.65, texture(cloud_noise, at / 14.0 - vec2(TIME * 0.004, 0.0)).r);
			slope -= (swell.xy * 0.22 + chop.xy * 0.12) * mix(0.35, 1.0, group);
			float crest = swell.z * 0.7 + chop.z * 0.3;
			// The painted sea borders stay free of foam.
			float open_sea = smoothstep(0.04, 0.16, dot(albedo, vec3(0.333)));
			albedo *= 1.0 + (crest - 0.5) * 0.45 * mix(0.35, 1.0, group);
			float ragged = texture(cloud_noise, at * vec2(0.55, 0.9) - vec2(TIME * 0.02, 0.0)).r;
			float foam = smoothstep(0.82, 0.98, crest) * smoothstep(foam_rarity, foam_rarity + 0.18, ragged) * group;
			albedo = mix(albedo, vec3(0.80, 0.88, 0.92), foam * 0.6 * open_sea);
		}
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

	// The four nearest id texels, blended, so country edges are not stair-stepped.
	ivec2 last = textureSize(id_map, 0) - 1;
	vec2 texel = UV * vec2(textureSize(id_map, 0)) - 0.5;
	vec2 part = fract(texel);
	vec3 ground = vec3(0.0);
	vec4 glow = vec4(0.0);
	int lit = 0;
	for (int i = 0; i < 4; i++) {
		ivec2 corner = ivec2(i % 2, i / 2);
		float weight = (corner.x == 1 ? part.x : 1.0 - part.x) * (corner.y == 1 ? part.y : 1.0 - part.y);
		int id = int(texelFetch(id_map, clamp(ivec2(floor(texel)) + corner, ivec2(0), last), 0).r * 255.0 + 0.5);
		ground += stripe_at(id, UV, albedo) * weight;
		vec4 own = id > 0 ? texelFetch(palette, ivec2(id, 0), 0) : vec4(0.0);
		glow += vec4(own.rgb * own.a, own.a) * weight;
		if (own.a > 0.01) lit = id;
	}
	float shade = smoothstep(-0.02, 0.12, cloud_at(ground_at - sun_shift * (CLOUD_BASE - height), TIME));
	ALBEDO = ground * (1.0 - shade * cloud_shade);

	// Glow: a soft fill, brighter along the inside of the country's edge.
	if (lit > 0) {
		float edge = 0.0;
		for (int i = 0; i < 24; i++) {
			float angle = TAU * (float(i) + float(i / 8) * 0.33) / 8.0;
			float radius = EDGE_PX * float(1 + i / 8) / 3.0;
			edge += float(id_at(UV + vec2(cos(angle), sin(angle)) * radius / map_size) != lit);
		}
		edge = clamp(edge / 9.0, 0.0, 1.0);
		float pulse = mix(0.55, 1.0, 0.5 + 0.5 * sin(TIME * 4.0));
		EMISSION = glow.rgb * pulse * (0.14 + edge * 1.0);
	}
}
