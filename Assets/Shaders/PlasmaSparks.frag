#version 450
#extension GL_GOOGLE_include_directive : require

// Falling Star - debris streaks ("sparks"), fragment stage.
// Output is additive HDR radiance; the pipeline blends One/One on RGB.

#include "Content/FallingStar/PlasmaParams.glsl"
#include "Content/FallingStar/PlasmaSparks.glsl"

layout(location = 0) centroid in vec4 vSpark;

layout(location = 0) out vec4 outColor;

void main()
{
    outColor = fsSparkFragment(vSpark);
}
