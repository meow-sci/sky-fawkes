#version 450
#extension GL_GOOGLE_include_directive : require

// Falling Star - debris streaks ("sparks"), vertex stage.
// Drawn instanced, one instance per spark. The four attributes are the sheath's, bound at instance rate: each
// instance reads one emitter vertex (the draw's firstInstance is the first emitter). The six corners of the
// streak quad come from gl_VertexIndex; gl_InstanceIndex is only a random seed.

#include "Content/FallingStar/PlasmaParams.glsl"
#include "Content/FallingStar/PlasmaSparks.glsl"

layout(location = 0) in vec3 inPosition;
layout(location = 1) in vec3 inNormal;
layout(location = 2) in vec4 inExpPos;
layout(location = 3) in vec4 inExpNeg;

layout(location = 0) out vec4 vSpark;

void main()
{
    FsSparkResult r = fsSparkVertex(inPosition, inNormal, inExpPos, inExpNeg, gl_VertexIndex, gl_InstanceIndex);
    gl_Position = r.clip;
    vSpark = r.spark;
}
