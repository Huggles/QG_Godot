shader_type spatial;
render_mode unshaded, cull_front;
#include "res://assets/materials/shaders/Piece3DBurn.gdshaderinc"

// The black shell round a 3D piece, so it stands out on ground of its own color.
uniform float grow = 0.013;

void vertex() {
	model_position = VERTEX;
	VERTEX += NORMAL * grow;
}

void fragment() {
	ALBEDO = vec3(0.0);
	if (burn > 0.0 && unburnt() < 0.0) discard;
}
