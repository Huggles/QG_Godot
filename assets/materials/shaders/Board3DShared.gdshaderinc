// What both looks of the 3D board share: country glow and tactical stripes, waves and cloud shadows. The two come
// from `palette`: one column per country (id + 1; 0 is ground no country owns), row 0 the glow (strength in alpha), rows 1-3 the
// stripes, rows 4-9 the factions holding it (realistic look only): opaque in a home space, half so elsewhere.
uniform sampler2D id_map : filter_nearest, repeat_disable;
uniform sampler2D palette : source_color, filter_nearest, repeat_disable;
uniform sampler2D wave_normals : hint_normal, filter_linear_mipmap, repeat_enable;
uniform vec2 map_size = vec2(4000.0, 2089.0);
uniform bool waves = false; // swell and whitecaps on the water
uniform float cloud_shade = 0.0; // how dark the clouds' shadows are
const float FOAM_RARITY = 0.58; // noise level a whitecap starts at: higher is fewer
uniform vec2 sun_shift; // ground distance sunlight covers per unit it falls

#include "Clouds3D.gdshaderinc"

const float EDGE_PX = 16.0;
const float STRIPE_PX = 56.0;

int id_at(vec2 uv) {
	return int(texture(id_map, uv).r * 255.0 + 0.5);
}

vec3 stripe_at(int id, vec2 uv, vec3 ground) {
	vec4 first = texelFetch(palette, ivec2(id, 1), 0);
	if (first.a < 0.5) return ground;
	int count = 1 + int(texelFetch(palette, ivec2(id, 2), 0).a > 0.5) + int(texelFetch(palette, ivec2(id, 3), 0).a > 0.5);
	float band = floor(dot(uv * map_size, vec2(0.7071)) / STRIPE_PX);
	vec3 stripe = texelFetch(palette, ivec2(id, 1 + int(mod(band, float(count)))), 0).rgb;
	return mix(ground * 0.4, stripe * 0.5, 0.8);
}

// The four nearest id texels, blended, so country edges are not stair-stepped. Returns the striped ground.
vec3 country_colors(vec2 uv, vec3 albedo, out vec4 glow, out int lit) {
	ivec2 last = textureSize(id_map, 0) - 1;
	vec2 texel = uv * vec2(textureSize(id_map, 0)) - 0.5;
	vec2 part = fract(texel);
	vec3 ground = vec3(0.0);
	glow = vec4(0.0);
	lit = 0;
	for (int i = 0; i < 4; i++) {
		ivec2 corner = ivec2(i % 2, i / 2);
		float weight = (corner.x == 1 ? part.x : 1.0 - part.x) * (corner.y == 1 ? part.y : 1.0 - part.y);
		int id = int(texelFetch(id_map, clamp(ivec2(floor(texel)) + corner, ivec2(0), last), 0).r * 255.0 + 0.5);
		ground += stripe_at(id, uv, albedo) * weight;
		vec4 own = id > 0 ? texelFetch(palette, ivec2(id, 0), 0) : vec4(0.0);
		glow += vec4(own.rgb * own.a, own.a) * weight;
		if (own.a > 0.01) lit = id;
	}
	return ground;
}

// A soft fill, brighter along the inside of the country's edge.
vec3 country_glow(vec2 uv, vec4 glow, int lit, float time) {
	if (lit == 0) return vec3(0.0);
	float edge = 0.0;
	for (int i = 0; i < 24; i++) {
		float angle = TAU * (float(i) + float(i / 8) * 0.33) / 8.0;
		float radius = EDGE_PX * float(1 + i / 8) / 3.0;
		edge += float(id_at(uv + vec2(cos(angle), sin(angle)) * radius / map_size) != lit);
	}
	edge = clamp(edge / 9.0, 0.0, 1.0);
	float pulse = mix(0.55, 1.0, 0.5 + 0.5 * sin(time * 4.0));
	return glow.rgb * pulse * (0.14 + edge * 1.0);
}

float cloud_shadow(vec2 ground_at, float height, float time) {
	return 1.0 - smoothstep(-0.02, 0.12, cloud_at(ground_at - sun_shift * (CLOUD_BASE - height), time)) * cloud_shade;
}

// One train of rolling waves: its slope in xy, and in z how close to a crest (0-1). Speed is in waves per hour, whole as TIME starts over then.
vec3 wave_train(vec2 at, vec2 heading, float wavelength, float per_hour, float bend, float time) {
	float phase = TAU * (dot(at, heading) / wavelength - per_hour / 3600.0 * time) + bend;
	return vec3(heading * cos(phase), 0.5 + 0.5 * sin(phase));
}

// The slope of the water, coloring its waves in. Foam only forms where `open_sea` is 1.
vec2 water_slope(vec2 uv, float open_sea, float time, inout vec3 albedo) {
	vec2 p = uv * map_size / 420.0;
	vec2 a = texture(wave_normals, p + vec2(time * 0.010, time * 0.006)).xy * 2.0 - 1.0;
	vec2 b = texture(wave_normals, p * 1.7 - vec2(time * 0.008, time * 0.011)).xy * 2.0 - 1.0;
	vec2 slope = (a + b) * 0.16;
	if (waves) {
		vec2 at = uv * map_size / 100.0;
		vec2 bend = texture(wave_normals, at / 11.0 + vec2(time * 0.0025, 0.0)).xy * 2.0 - 1.0;
		vec3 swell = wave_train(at, vec2(0.94, 0.34), 1.15, 900.0, bend.x * 9.0, time);
		vec3 chop = wave_train(at, vec2(0.77, -0.64), 0.62, 1500.0, bend.y * 9.0, time);
		// Waves come in groups, with calmer water between.
		float group = smoothstep(0.30, 0.65, texture(cloud_noise, at / 14.0 - vec2(time * 0.004, 0.0)).r);
		slope -= (swell.xy * 0.22 + chop.xy * 0.12) * mix(0.35, 1.0, group);
		float crest = swell.z * 0.7 + chop.z * 0.3;
		albedo *= 1.0 + (crest - 0.5) * 0.45 * mix(0.35, 1.0, group);
		float ragged = texture(cloud_noise, at * vec2(0.55, 0.9) - vec2(time * 0.02, 0.0)).r;
		float foam = smoothstep(0.82, 0.98, crest) * smoothstep(FOAM_RARITY, FOAM_RARITY + 0.18, ragged) * group;
		albedo = mix(albedo, vec3(0.80, 0.88, 0.92), foam * 0.6 * open_sea);
	}
	return slope;
}
