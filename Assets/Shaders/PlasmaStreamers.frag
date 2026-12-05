#version 450
#extension GL_GOOGLE_include_directive : require

// Sky Fawkes - streamers (the gas leaving the hull), fragment stage.
// Output is additive HDR radiance; the pipeline blends One/One on RGB.

#include "Content/SkyFawkes/PlasmaParams.glsl"
#include "Content/SkyFawkes/PlasmaStreamers.glsl"

layout(location = 0) centroid in vec4 vRibbon;
layout(location = 1) centroid in vec4 vLane;
layout(location = 2) flat in vec4 vBroadNear;
layout(location = 3) flat in float vBroadLast;
layout(location = 4) flat in vec4 vBillowNear;
layout(location = 5) flat in vec3 vBillowFar;
layout(location = 6) flat in ivec2 vFrom;
layout(location = 7) flat in uvec2 vFineLayers;
layout(location = 8) flat in float vFineWeight;

layout(location = 0) out vec4 outColor;

void main()
{
    outColor = sfStreamerFragment(vRibbon, vLane, vBroadNear, vBroadLast, vBillowNear, vBillowFar, vFrom, vFineLayers, vFineWeight);
}
