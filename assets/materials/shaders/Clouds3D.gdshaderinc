// The 3D board's drifting clouds, shared by the clouds and the shadows they cast.
uniform sampler2D cloud_noise : filter_linear_mipmap, repeat_enable;

const float CLOUD_BASE = 1.5;     // world units above the sea
const float CLOUD_DEPTH = 0.7;
const float CLOUD_TILE = 26.0;    // world units per repeat of the noise
const float CLOUD_COVER = 0.585;  // noise level a cloud starts at: higher is a clearer sky

// Whole repeats per hour, as TIME starts over after an hour.
const vec2 CLOUD_DRIFT = vec2(36.0, 9.0) / 3600.0;
const vec2 CLOUD_CHURN = vec2(54.0, -18.0) / 3600.0;

// How far inside a cloud a point is, below 0 for clear sky.
float cloud_at(vec2 world, float time) {
	vec2 p = world / CLOUD_TILE;
	float shape = texture(cloud_noise, p - CLOUD_DRIFT * time).r;
	float detail = texture(cloud_noise, p * 4.0 - CLOUD_CHURN * 2.0 * time).r;
	return shape + (detail - 0.5) * 0.22 - CLOUD_COVER;
}
