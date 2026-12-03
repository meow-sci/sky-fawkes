#version 450
#extension GL_GOOGLE_include_directive : require

// Falling Star - streamers (the gas leaving the hull), fragment stage.
// Output is additive HDR radiance; the pipeline blends One/One on RGB.

#include "Content/FallingStar/PlasmaParams.glsl"
#include "Content/FallingStar/PlasmaStreamers.glsl"

layout(location = 0) centroid in vec4 vRibbon;
layout(location = 1) centroid in vec4 vLane;

layout(location = 0) out vec4 outColor;

void main()
{
    outColor = fsStreamerFragment(vRibbon, vLane);
}
