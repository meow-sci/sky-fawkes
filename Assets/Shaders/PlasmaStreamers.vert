#version 450
#extension GL_GOOGLE_include_directive : require

// Sky Fawkes - streamers (the gas leaving the hull), vertex stage.
// Drawn instanced, one instance per root. The four attributes are the sheath's, bound at instance rate: each
// instance reads one root, a point of the hull's surface (the draw's firstInstance is the first root). The corners
// of the ribbon come from gl_VertexIndex; gl_InstanceIndex is only a random seed.

#include "Content/SkyFawkes/PlasmaParams.glsl"
#include "Content/SkyFawkes/PlasmaStreamers.glsl"

layout(location = 0) in vec3 inPosition;
layout(location = 1) in vec3 inNormal;
layout(location = 2) in vec4 inExpPos;
layout(location = 3) in vec4 inExpNeg;

layout(location = 0) out vec4 vRibbon;
layout(location = 1) out vec4 vLane;
layout(location = 2) flat out vec4 vBroadNear;
layout(location = 3) flat out float vBroadLast;
layout(location = 4) flat out vec4 vBillowNear;
layout(location = 5) flat out vec3 vBillowFar;
layout(location = 6) flat out ivec2 vFrom;
layout(location = 7) flat out uvec2 vFineLayers;
layout(location = 8) flat out float vFineWeight;

void main()
{
    SfStreamerResult r = sfStreamerVertex(inPosition, inNormal, inExpPos, inExpNeg, gl_VertexIndex, gl_InstanceIndex);
    gl_Position = r.clip;
    vRibbon = r.ribbon;
    vLane = r.lane;
    vBroadNear = r.broadNear;
    vBroadLast = r.broadLast;
    vBillowNear = r.billowNear;
    vBillowFar = r.billowFar;
    vFrom = r.from;
    vFineLayers = r.fineLayers;
    vFineWeight = r.fineWeight;
}
