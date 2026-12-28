shader_type spatial;
render_mode unshaded, depth_draw_never, shadows_disabled;

// See-through clouds over the 3D board: one plane, with the view ray marched down through the layer below it.
#include "Clouds3D.gdshaderinc"

uniform vec2 board_size = vec2(40.0, 20.89);
uniform vec2 sun_shift; // ground distance sunlight covers per unit it falls
uniform float opacity = 0.5;

const int STEPS = 10;
const float EDGE_FADE = 2.0; // world units over which clouds dissolve at the frame

varying vec3 world;

void vertex() {
	world = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
}

void fragment() {
	vec3 ray = normalize(world - CAMERA_POSITION_WORLD);
	ray /= max(-ray.y, 0.2);
	float jitter = fract(52.9829189 * fract(dot(FRAGCOORD.xy, vec2(0.06711056, 0.00583715))));
	float clear = 1.0;
	vec3 light = vec3(0.0);
	for (int i = 0; i < STEPS; i++) {
		float down = (float(i) + jitter) / float(STEPS);
		vec2 at = world.xz + ray.xz * down * CLOUD_DEPTH;
		// Flat below, billowing on top: high up only the heart of a cloud is left.
		float inside = cloud_at(at, TIME) - (1.0 - down) * 0.16;
		float dense = smoothstep(0.0, 0.10, inside) * smoothstep(1.0, 0.85, down);
		if (dense <= 0.0) continue;
		float toward_sun = cloud_at(at - sun_shift * 0.35, TIME) - (1.0 - down) * 0.16;
		float lit = clamp(0.75 + (inside - toward_sun) * 5.0 - down * 0.3, 0.0, 1.0);
		float taken = clear * (1.0 - exp(-dense * 5.0 / float(STEPS)));
		light += mix(vec3(0.50, 0.56, 0.66), vec3(1.0, 0.98, 0.94), lit) * taken;
		clear -= taken;
	}
	float cover = 1.0 - clear;
	vec2 rim = smoothstep(vec2(0.0), vec2(EDGE_FADE), min(world.xz, board_size - world.xz));
	ALBEDO = light / max(cover, 0.001);
	ALPHA = cover * opacity * rim.x * rim.y;
}
