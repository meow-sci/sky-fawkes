#version 450
#extension GL_GOOGLE_include_directive : require

// Sky Fawkes - debris streaks ("sparks"), fragment stage.
// Output is additive HDR radiance; the pipeline blends One/One on RGB.

#include "Content/SkyFawkes/PlasmaParams.glsl"
#include "Content/SkyFawkes/PlasmaSparks.glsl"

layout(location = 0) centroid in vec4 vSpark;

layout(location = 0) out vec4 outColor;

void main()
{
    outColor = fsSparkFragment(vSpark);
}
