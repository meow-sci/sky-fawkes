#version 450
#extension GL_GOOGLE_include_directive : require

// Sky Fawkes - plasma sheath, fragment stage.
// Output is additive HDR radiance; the pipeline blends One/One on RGB.

#include "Content/SkyFawkes/PlasmaParams.glsl"
#include "Content/SkyFawkes/PlasmaCore.glsl"

layout(location = 0) centroid in vec4 vFlowPos;
layout(location = 1) centroid in vec4 vShade;
layout(location = 2) centroid in vec3 vNormal;
layout(location = 3) centroid in vec3 vToCam;
layout(location = 4) centroid in float vOutline;

layout(location = 0) out vec4 outColor;

void main()
{
    outColor = sfPlasmaFragment(vFlowPos, vShade, vNormal, vToCam, vOutline);
}
