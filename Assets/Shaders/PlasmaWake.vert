#version 450
#extension GL_GOOGLE_include_directive : require

// Falling Star - wake column, vertex stage.
// No vertex buffers: the lattice is generated from the vertex index. Drawn
// instanced, one instance per nested tube; shares Plasma.frag.

#include "Content/FallingStar/PlasmaParams.glsl"
#include "Content/FallingStar/PlasmaCore.glsl"

layout(location = 0) out vec4 vFlowPos;
layout(location = 1) out vec4 vShade;
layout(location = 2) out vec3 vNormal;
layout(location = 3) out vec3 vToCam;

void main()
{
    FsVertexResult r = fsWakeVertex(gl_VertexIndex, float(gl_InstanceIndex));
    gl_Position = r.clip;
    vFlowPos = r.flowPos;
    vShade = r.shade;
    vNormal = r.normal;
    vToCam = r.toCam;
}
