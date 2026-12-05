#version 450
#extension GL_GOOGLE_include_directive : require

// Sky Fawkes - plasma sheath, vertex stage.
// Drawn instanced: the instance index is the layer (0 = skin, 1.. = shells).

#include "Content/SkyFawkes/PlasmaParams.glsl"
#include "Content/SkyFawkes/PlasmaCore.glsl"

layout(location = 0) in vec3 inPosition;
layout(location = 1) in vec3 inNormal;
layout(location = 2) in vec4 inExpPos;
layout(location = 3) in vec4 inExpNeg;

layout(location = 0) out vec4 vFlowPos;
layout(location = 1) out vec4 vShade;
layout(location = 2) out vec3 vNormal;
layout(location = 3) out vec3 vToCam;
layout(location = 4) out float vOutline;

void main()
{
    SfVertexResult r = sfPlasmaVertex(inPosition, inNormal, inExpPos, inExpNeg, float(gl_InstanceIndex));
    gl_Position = r.clip;
    vFlowPos = r.flowPos;
    vShade = r.shade;
    vNormal = r.normal;
    vToCam = r.toCam;
    vOutline = r.outline;
}
