#version 450
#extension GL_GOOGLE_include_directive : require

// Falling Star - streamers (the gas leaving the hull), vertex stage.
// Drawn instanced, one instance per root. The four attributes are the sheath's, bound at instance rate: each
// instance reads one root, a point of the hull's surface (the draw's firstInstance is the first root). The corners
// of the ribbon come from gl_VertexIndex; gl_InstanceIndex is only a random seed.

#include "Content/FallingStar/PlasmaParams.glsl"
#include "Content/FallingStar/PlasmaStreamers.glsl"

layout(location = 0) in vec3 inPosition;
layout(location = 1) in vec3 inNormal;
layout(location = 2) in vec4 inExpPos;
layout(location = 3) in vec4 inExpNeg;

layout(location = 0) out vec4 vRibbon;
layout(location = 1) out vec4 vLane;

void main()
{
    FsStreamerResult r = fsStreamerVertex(inPosition, inNormal, inExpPos, inExpNeg, gl_VertexIndex, gl_InstanceIndex);
    gl_Position = r.clip;
    vRibbon = r.ribbon;
    vLane = r.lane;
}
