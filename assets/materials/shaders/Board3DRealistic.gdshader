shader_type spatial;

// The 3D board's realistic look, on both the land mesh and the water plane: the coast in `field_map` decides what is
// land, so the shoreline is as sharp as the screen and the two meshes agree where they cross.
#include "Board3DShared.gdshaderinc"

uniform sampler2D field_map : filter_linear, repeat_disable;  // map pixels to the coast (land +), a land border, a sea border
uniform sampler2D ground_map : source_color, filter_linear, repeat_disable; // open ground, sandiness in alpha
uniform sampler2D forest_map : source_color, filter_linear, repeat_disable; // trees, their cover in alpha

varying float height;
varying vec2 ground_at;

// Seamless noise, spread to about 0-1, repeating every `size` map pixels.
float noise(vec2 at, float size) {
	return smoothstep(0.2, 0.8, texture(cloud_noise, at / size).r);
}

vec2 bumps(vec2 at, float size) {
	return texture(wave_normals, at / size).xy * 2.0 - 1.0;
}

vec3 srgb(float r, float g, float b) {
	return pow(vec3(r, g, b), vec3(2.2));
}

const float HOLDER_BAND_PX = 32.0;
const int HOLDER_ROW = 4, HOLDER_ROWS = 6;

// The color of the factions holding a country, in slanted bands when there are several. Alpha as in the palette, 0 for nobody.
vec4 holder_color(int id, vec2 at, float px) {
	if (id == 0) return vec4(0.0);
	int count = 0;
	while (count < HOLDER_ROWS && texelFetch(palette, ivec2(id, HOLDER_ROW + count), 0).a > 0.25) count++;
	if (count == 0) return vec4(0.0);
	float across = dot(at, vec2(0.7071)) / HOLDER_BAND_PX;
	int band = int(mod(floor(across), float(count)));
	vec4 here = texelFetch(palette, ivec2(id, HOLDER_ROW + band), 0);
	vec4 next = texelFetch(palette, ivec2(id, HOLDER_ROW + (band + 1) % count), 0);
	float soft = clamp(max(px, 1.5) / HOLDER_BAND_PX, 0.0, 1.0);
	return mix(here, next, smoothstep(1.0 - soft, 1.0, fract(across)));
}

void vertex() {
	height = VERTEX.y;
	ground_at = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xz;
}

void fragment() {
	vec2 at = UV * map_size;
	float px = max(length(dFdx(at)), length(dFdy(at))); // map pixels per screen pixel
	vec3 field = texture(field_map, UV).rgb;
	// Small bays and headlands the outlines do not have.
	float coast = field.r + (noise(at, 210.0) - 0.5) * 5.0 + (noise(at, 70.0) - 0.5) * 2.5;
	float land = smoothstep(-0.8 * max(px, 0.8), 0.8 * max(px, 0.8), coast);
	float north = smoothstep(420.0, 60.0, at.y); // how cold it is

	vec3 up = normalize((VIEW_MATRIX * vec4(0.0, 1.0, 0.0, 0.0)).xyz);
	vec2 tilt = vec2(0.0);
	vec3 soil = vec3(0.0);
	vec3 sea = vec3(0.0);

	if (land > 0.0) {
		// Climates blend along ragged edges.
		vec2 climate_uv = (at + (vec2(noise(at, 900.0), noise(at.yx + 300.0, 900.0)) - 0.5) * 110.0 + (vec2(noise(at, 260.0), noise(at.yx, 260.0)) - 0.5) * 40.0) / map_size;
		vec4 ground = texture(ground_map, climate_uv);
		vec4 forest = texture(forest_map, climate_uv);
		float broad = noise(at + 500.0, 1300.0), patches = noise(at, 330.0), grain = noise(at, 95.0);
		soil = ground.rgb * mix(0.78, 1.22, broad * 0.4 + patches * 0.4 + grain * 0.2);

		// Dunes run across the sand.
		vec2 dunes = bumps(at * mat2(vec2(0.8, 0.6), vec2(-1.5, 2.0)), 150.0);
		tilt += dunes * ground.a * 0.35 + bumps(at, 190.0) * 0.12;
		soil *= 1.0 + dunes.x * ground.a * 0.18;

		// Woods: ragged patches of dark, bumpy canopy.
		float clumps = noise(at + 40.0, 38.0);
		float trees = patches * 0.30 + noise(at + 170.0, 150.0) * 0.25 + grain * 0.2 + clumps * 0.25;
		float cover = smoothstep(0.82 - forest.a * 0.75, 1.12 - forest.a * 0.75, trees);
		vec2 canopy = bumps(at, 46.0) + bumps(at + 90.0, 21.0) * 0.6;
		soil = mix(soil, forest.rgb * (0.85 + 0.35 * canopy.x + 0.3 * (broad - 0.5)), cover * 0.9);
		tilt += canopy * cover * 0.3;

		// Rock on slopes and heights, snow on the highest tips with more of it in the north and less in the tropics.
		float steep = 1.0 - clamp(dot(NORMAL, up), 0.0, 1.0);
		vec2 crag = bumps(at, 170.0) + bumps(at, 61.0) * 0.8;
		float mountain = smoothstep(0.17, 0.32, height + (grain - 0.5) * 0.08);
		vec3 rock = mix(srgb(0.44, 0.39, 0.34), srgb(0.55, 0.50, 0.44), grain) * mix(vec3(1.0), ground.rgb * 3.0, 0.35);
		soil = mix(soil, rock, clamp(mountain * 0.65 + smoothstep(0.10, 0.4, steep) * 0.5, 0.0, 0.95));
		tilt += crag * mountain * 0.6;
		float open_ground = smoothstep(2.0, 6.0, field.g);
		float line = height + (crag.x + crag.y) * 0.10 - steep * 0.2 + north * 0.08 - smoothstep(900.0, 1150.0, at.y) * smoothstep(1950.0, 1700.0, at.y) * 0.07
			+ smoothstep(420.0, 180.0, distance(at, vec2(1430.0, 580.0))) * 0.08; // Europe's low ranges keep their snow
		soil = mix(soil, vec3(0.72, 0.76, 0.82), smoothstep(0.34, 0.50, line) * 0.65 * open_ground);
		soil = mix(soil, vec3(0.58, 0.63, 0.68), smoothstep(190.0, 20.0, at.y + (patches - 0.5) * 150.0) * (0.35 + 0.45 * clumps));

		// Beaches, thinner in the cold.
		float beach = smoothstep(5.0, 0.5, coast + (grain - 0.5) * 4.0) * mix(0.65, 0.25, north);
		soil = mix(soil, srgb(0.76, 0.68, 0.50), beach);
	}

	if (land < 1.0) {
		float depth = max(-coast, 0.0) + (noise(at, 420.0) - 0.5) * 14.0 * smoothstep(4.0, 30.0, -coast);
		vec3 deep = mix(srgb(0.09, 0.22, 0.32), srgb(0.10, 0.25, 0.33), north);
		vec3 shelf = mix(srgb(0.13, 0.35, 0.43), srgb(0.16, 0.34, 0.41), north);
		vec3 shallow = mix(srgb(0.36, 0.63, 0.62), srgb(0.32, 0.48, 0.52), north);
		sea = mix(shallow, shelf, smoothstep(0.0, 16.0, depth));
		sea = mix(sea, deep, smoothstep(10.0, 95.0, depth));
		sea *= mix(0.86, 1.14, noise(at, 1700.0) * 0.6 + noise(at, 500.0) * 0.4);
		// Surf washing in and out.
		float reach = 2.2 + 1.3 * sin(TIME * 0.9 + noise(at, 300.0) * 12.0);
		float surf = smoothstep(1.4, 0.0, abs(depth - reach)) * smoothstep(0.35, 0.7, noise(at + TIME * 1.5, 60.0));
		sea = mix(sea, vec3(0.75, 0.82, 0.84), surf * 0.55);
		tilt = mix(water_slope(UV, smoothstep(12.0, 30.0, depth), TIME, sea), tilt, land);
	}

	vec3 albedo = mix(sea, soil, land);
	ROUGHNESS = mix(0.32, 0.95, land);
	SPECULAR = mix(0.5, 0.15, land);
	NORMAL = normalize(NORMAL + (VIEW_MATRIX * vec4(tilt.x, 0.0, tilt.y, 0.0)).xyz);

	// A wash of the colors of the factions in a land country, strongest along the border and stronger still in home spaces.
	vec4 holder = holder_color(id_at(UV), at, px);
	float is_home = step(0.75, holder.a);
	float edge = min(field.g, max(coast, 0.0));
	float gray = dot(holder.rgb, vec3(0.333));
	vec3 wash = max(mix(holder.rgb, vec3(gray), mix(0.15, -0.25, is_home)), 0.0) * (mix(0.25, 0.42, is_home) + 1.4 * dot(albedo, vec3(0.333)));
	float strength = mix(mix(0.52, 0.64, is_home), mix(0.88, 0.96, is_home), smoothstep(24.0, 3.0, edge));
	albedo = mix(albedo, wash, step(0.25, holder.a) * strength * land);

	vec4 glow;
	int lit;
	albedo = country_colors(UV, albedo, glow, lit);

	// Borders keep at least a pixel and a half on the screen.
	float thin = max(1.6, px * 0.9);
	float land_line = smoothstep(thin + max(px, 0.7), thin, field.g) * land;
	float halo = smoothstep(13.0, 2.0, field.g) * land;
	albedo *= 1.0 - halo * 0.30;
	albedo = mix(albedo, vec3(0.012, 0.010, 0.008), land_line * 0.92);
	float sea_line = smoothstep(thin + max(px, 0.7), thin, field.b) * (1.0 - land);
	albedo *= 1.0 - smoothstep(9.0, 2.0, field.b) * (1.0 - land) * 0.4;
	albedo = mix(albedo, vec3(0.42, 0.52, 0.56), sea_line * 0.6);
	float shore = smoothstep(max(px, 1.0) * 1.6, 0.0, abs(coast));
	albedo *= 1.0 - shore * 0.45;

	ALBEDO = albedo * cloud_shadow(ground_at, height, TIME);
	EMISSION = country_glow(UV, glow, lit, TIME);
}
