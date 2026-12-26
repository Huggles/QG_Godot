// Burns a 3D piece away along a ragged glowing edge, from the bottom up: the counterpart of Burn.gdshader.
uniform float burn : hint_range(0.0, 1.0) = 0.0;
uniform vec3 noise_offset = vec3(0.0);

const float BURN_EDGE = 0.14;

varying vec3 model_position;

float burn_hash(vec3 p) {
	p = fract(p * vec3(0.1031, 0.1030, 0.0973));
	p += dot(p, p.yxz + 33.33);
	return fract((p.x + p.y) * p.z);
}

float burn_noise(vec3 p) {
	vec3 cell = floor(p);
	vec3 w = smoothstep(0.0, 1.0, fract(p));
	vec2 e = vec2(0.0, 1.0);
	vec4 low = vec4(burn_hash(cell), burn_hash(cell + e.yxx), burn_hash(cell + e.xyx), burn_hash(cell + e.yyx));
	vec4 high = vec4(burn_hash(cell + e.xxy), burn_hash(cell + e.yxy), burn_hash(cell + e.xyy), burn_hash(cell + e.yyy));
	vec4 plane = mix(low, high, w.z);
	return mix(mix(plane.x, plane.y, w.x), mix(plane.z, plane.w, w.x), w.y);
}

// How far this point is from the hole's rim: below 0 it is gone, above 1 untouched.
float unburnt() {
	vec3 p = model_position * 9.0 + noise_offset;
	float noise = burn_noise(p) * 0.65 + burn_noise(p * 2.3) * 0.35;
	float field = mix(noise, clamp(model_position.y / 0.45, 0.0, 1.0), 0.35);
	return (field - mix(-BURN_EDGE, 1.0, burn)) / BURN_EDGE;
}
