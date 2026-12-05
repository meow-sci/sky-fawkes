#version 450
#extension GL_GOOGLE_include_directive : require

// Sky Fawkes - wake column, vertex stage.
// No vertex buffers: the lattice is generated from the vertex index, which
// is the lattice point (the draw is indexed, so each point is worked out
// once). Drawn instanced, one instance per nested tube; shares Plasma.frag.

#include "Content/SkyFawkes/PlasmaParams.glsl"
#include "Content/SkyFawkes/PlasmaCore.glsl"

layout(location = 0) out vec4 vFlowPos;
layout(location = 1) out vec4 vShade;
layout(location = 2) out vec3 vNormal;
layout(location = 3) out vec3 vToCam;
layout(location = 4) out float vOutline;

void main()
{
    SfVertexResult r = sfWakeLatticeVertex(gl_VertexIndex, float(gl_InstanceIndex));
    gl_Position = r.clip;
    vFlowPos = r.flowPos;
    vShade = r.shade;
    vNormal = r.normal;
    vToCam = r.toCam;
    vOutline = r.outline;
}
