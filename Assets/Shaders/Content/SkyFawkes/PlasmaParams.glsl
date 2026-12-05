// Sky Fawkes - per-draw parameters.
//
// One push-constant block shared by both stages; no descriptor sets are used.
// It mirrors SkyFawkes.Rendering.PlasmaPush (128 bytes; member offsets
// 0 / 64 / 80 / 96 / 112). tools/check_shaders.py compares the two layouts.
// The members are documented in PlasmaCore.glsl (and, for the spark draw, in
// PlasmaSparks.glsl).

#ifndef SKY_FAWKES_PLASMA_PARAMS
#define SKY_FAWKES_PLASMA_PARAMS

layout(push_constant, std430) uniform PlasmaPush
{
    mat4 uModelToClip;
    vec4 uCamPhase;
    vec4 uFlowTrail;
    vec4 uBody;
    uvec4 uPacked;
};

#endif
