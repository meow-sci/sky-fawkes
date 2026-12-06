// Sky Fawkes - streamers: the gas leaving the hull.
//
// Wherever a surface faces downstream with nothing standing behind it, the hot gas that has come round the body
// leaves it and trails away. Each streamer is one soft ribbon rooted at a point of the hull's own surface, running
// downstream from there and facing the camera. Because the roots lie on the surface, the near wake starts exactly on
// the hull whatever its shape and attitude, and every part of a craft made of many parts trails its own. Behind a
// compact hull the streamers close in on the flow axis as the wake column does (PlasmaCore.glsl) and merge into it.
// Stateless: a streamer is a pure function of its root, the animation phase and a few integer hashes.
//
// Portable GLSL, under the same rules as PlasmaCore.glsl (explicit float literals, no implicit int/float
// conversions, no stage built-ins, no layout qualifiers). The including file declares the push-constant parameters
// (see PlasmaCore.glsl) before including this file. The streamer draw uses them as:
//
//   uModelToClip   mesh frame -> clip space
//   uCamPhase      xyz camera position (mesh frame, m); w animation phase
//   uFlowTrail     xyz downstream flow direction (unit); w length of the longest streamers as drawn (m), negative
//                  when the camera sits inside the vehicle (sfFromInside, sfTrailLength)
//   uBody          x major semi-axis of the wake column (m): the length scale of the closing-in
//                  y half-width of a streamer where it leaves the hull (m)
//                  z height of the root above the surface (m)
//                  w how strongly the streamers close in on the flow axis (0..1), as the sheath's
//   uPacked        x shock-layer radiance (the root)   y wake radiance (the rest), already scaled for the
//                  thickness of gas one streamer stands for   w tuning bits (contrast, trail cut, seed)
//
// Draw SF_STREAMER_VERTEX_COUNT vertices per instance, one instance per root. The four vertex attributes are the
// sheath's, bound at instance rate: each instance reads one root, a point of the hull's surface appended after the
// mesh's own vertices and the spark emitters. Its normal is the flat normal of the triangle it lies on. The
// instance index (which includes the draw's firstInstance) is used only as a random seed.

#extension GL_GOOGLE_include_directive : require

#ifndef SKY_FAWKES_PLASMA_STREAMERS
#define SKY_FAWKES_PLASMA_STREAMERS

#include "PlasmaCore.glsl"

// Quads along one streamer, and vertices per instance: six per quad (PlasmaPushBuilder.StreamerVertexCount).
const int SF_STREAMER_SEGMENTS = 8;
const int SF_STREAMER_VERTEX_COUNT = 48;

// Which surfaces shed: the cosine between the surface normal and the downstream direction. The bake uses the same
// two to tell which roots lie on a wall (StreamerRoots.WallFrom and WallFull; tools/check_shaders.py compares them).
const float SF_STREAMER_FACE_MIN = 0.04;    // below this the surface lies along the flow and sheds nothing
const float SF_STREAMER_FACE_FULL = 0.2;    // from this on it sheds in proportion to the cosine
const float SF_STREAMER_LEAST = 0.02;       // a root shedding less than this share draws nothing

// Shape; lengths relative to the longest streamer, widths to the root half-width.
const float SF_STREAMER_SHORT = 0.22;       // the shortest streamers; most are short, a few run the whole length
const float SF_STREAMER_CROWD = 1.6;        // segments crowd toward the root: distance = length * t^this
const float SF_STREAMER_ROOT_WIDTH = 0.55;  // half-width at the root ...
const float SF_STREAMER_TIP_WIDTH = 2.1;    // ... and at the tip: the gas spreads as it goes
const float SF_STREAMER_WANDER = 2.6;       // sideways wander at the tip, in root half-widths
const float SF_STREAMER_NEAR = 1.4;         // roots farther from the flow axis than this many major semi-axes ...
const float SF_STREAMER_FAR = 2.8;          // ... close in less, and beyond this not at all

// Brightness.
const float SF_STREAMER_GAIN = 0.11;        // radiance of one streamer's root over the wake radiance
const float SF_STREAMER_RISE = 0.22;        // share of the whole streamer over which it comes up from nothing
const float SF_STREAMER_DECAY = 3.0;        // exp(-this * t): hot where it leaves, a long faint tail
const float SF_STREAMER_END_ON = 0.55;      // looking along the flow, brightness grows up to 1 / this
const float SF_STREAMER_BRIGHTEST = 2.4;    // the most the vertex stage hands on (1.3 / END_ON)
const float SF_STREAMER_NEAR_FADE = 1.2;    // major semi-axes: streamers closer to the camera than this fade ...
const float SF_STREAMER_NEAR_GONE = 0.15;   // ... and are gone at this

// Hash salts.
const uint SF_STREAMER_SLOT_SALT = 0x7f4a7c15u;
const uint SF_STREAMER_DRAW_SALT = 0x68e31da4u;

const float SF_STREAMER_EPSILON = 1.0e-6;
const vec4 SF_STREAMER_CLIPPED = vec4(0.0, 0.0, 2.0, 1.0); // outside the clip volume for either depth convention

struct SfStreamerResult
{
    vec4 clip;    // clip-space position
    vec4 ribbon;  // x across the ribbon -1..1, y along it 0 (root)..1 (tip), z brightness, w the streamer's own
                  // random number 0..1 (how fast its pattern runs, how soon its colour relaxes)
    vec4 lane;    // xy the root's place across the flow (major semi-axes), z distance along the flow (major
                  // semi-axes), w a second random number 0..1
    // The same for every corner of one quad of the ribbon (the entry stages hand these on flat): the fragment
    // stage's three noise patterns, as far as they can be worked out before the place along the streamer is known.
    vec4 broadNear;    // sfNoiseLayer of the broad pattern for the lattice layers from.x .. from.x + 3
    float broadLast;   // .. and from.x + 4
    vec4 billowNear;   // the same for the billow pattern, layers from.y .. from.y + 3
    vec3 billowFar;    // .. and from.y + 4 .. from.y + 6
    ivec2 from;        // the first lattice layer of each table: where the quad's near end lies
    uvec2 fineLayers;  // the fine pattern's third coordinate is the streamer's own: the hashes of its two layers
    float fineWeight;  // and the weight between them
};

// Where the fragment stage reads its patterns. Two of the three are fixed across a streamer and stream along it:
// their first two coordinates are the root's, the third is the place along the streamer less the scroll. Their
// lattice layers are therefore the same for every pixel of the streamer, and the vertex stage blends each layer
// once (sfNoiseLayer) instead of every pixel hashing its eight lattice points: SF_STREAMER_BROAD_LAYERS of the
// broad pattern and SF_STREAMER_BILLOW_LAYERS of the billow, from the layer where the near end of the quad lies.
// Every quad of a ribbon has tables of its own (all six of its corners work out the same ones, so it does not
// matter which corner a triangle takes its flat values from), and they need to cover that quad only. The longest
// quad, the last, is 1 - (7/8)^1.6 = 0.19 of the streamer. n layers are n - 1 cells, less the part of a cell where
// the quad starts, so five cover a quad of a streamer up to 3 / (0.19 * 0.22) = 70 major semi-axes long for the
// broad pattern and seven up to 5 / (0.19 * 0.4) = 65 for the billow; the longest streamers are 57 (5.2 times their
// width, 1.1 for the longest of them, at a trail-length setting of 10). Twelve layers, as many as when the tables
// started at the root and covered 13. A pixel past the tables (a value that interpolation took a little outside
// the quad) works its noise out in full.
const float SF_STREAMER_BROAD_ACROSS = 2.6;
const float SF_STREAMER_BROAD_SHIFT = 17.0;
const float SF_STREAMER_BROAD_ALONG = 0.22;
const float SF_STREAMER_BILLOW_ACROSS = 1.3;
const float SF_STREAMER_BILLOW_SHIFT = 5.0;
const float SF_STREAMER_BILLOW_ALONG = 0.4;
const float SF_STREAMER_FINE_OWN = 29.0;
const int SF_STREAMER_BROAD_LAYERS = 5;
const int SF_STREAMER_BILLOW_LAYERS = 7;

// How fast a streamer's patterns run along it: each at its own speed.
float sfStreamerScroll(float own)
{
    return sfPhase() * mix(1.25, 0.75, own);
}

// sfNoise3(whole), where whole.z = along and the vertex stage has blended the lattice layers `from` .. `from` + 4 of
// the cell whole.xy lies in: the first four in `near`, the fifth in `last` (the broad pattern). Picked from a vector,
// not from an array, which a GPU may keep in memory.
float sfStreamerLayered(vec4 near, float last, int from, float along, vec3 whole)
{
    float cell = floor(along);
    int at = int(cell) - from;
    if (at >= 0 && at <= SF_STREAMER_BROAD_LAYERS - 2)
    {
        float next = at < 3 ? near[at + 1] : last;
        return mix(near[at], next, sfFade(along - cell));
    }
    return sfNoise3(whole);
}

// The same for `from` .. `from` + 6, the first four in `near` and the rest in `far` (the billow).
float sfStreamerLayered(vec4 near, vec3 far, int from, float along, vec3 whole)
{
    float cell = floor(along);
    int at = int(cell) - from;
    if (at >= 0 && at <= SF_STREAMER_BILLOW_LAYERS - 2)
    {
        float layers[7] = float[7](near.x, near.y, near.z, near.w, far.x, far.y, far.z);
        return mix(layers[at], layers[at + 1], sfFade(along - cell));
    }
    return sfNoise3(whole);
}

// The lattice cell `across` lies in and the weights across it: what sfNoise3 works out first from a point's first
// two coordinates.
void sfStreamerCell(vec2 across, out ivec2 c, out vec2 w)
{
    vec2 cell = floor(across);
    vec2 f = across - cell;
    w = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
    c = ivec2(cell);
}

// Lattice layer `layer` blended over that cell.
float sfStreamerLayer(ivec2 c, vec2 w, int layer)
{
    return sfNoiseLayer(c, w, sfScramble(uint(layer)));
}

// The k-th random number in [0,1) of a streamer.
float sfStreamerRandom(uint h, uint k)
{
    return sfUnit(sfScramble(h + k * SF_STREAMER_DRAW_SALT));
}

// Whether the way out is clear for a root, 0..1: its baked openness, asked for the downstream direction. The six
// values answer for flows along the mesh's axes; in between they are blended by the fourth power of the direction's
// components, more sharply than sfExposure blends them for the sheath. A root on a wall is shut along the wall and
// open across it (StreamerRoots.ShutWalls), and with the squares it came back in from the first degree of turn: a
// capsule 30 degrees off the flow had a quarter of the streamers on its side again. With the fourth power that is
// a tenth, a half at 45 degrees and nine tenths at 60.
float sfStreamerClear(vec3 flow, vec3 expPos, vec3 expNeg)
{
    vec3 weight = flow * flow;
    weight *= weight;
    vec3 pick = step(vec3(0.0), flow);
    return dot(weight, mix(expNeg, expPos, pick)) / max(weight.x + weight.y + weight.z, SF_STREAMER_EPSILON);
}

// How much gas leaves the hull at a root, 0..1: the surface must face downstream, and nothing may stand behind it.
// Every root stands for the same area of hull, and the column of gas leaving that area is as wide as the area looks
// from downstream: the cosine. So a slanted surface, which has more roots under every square metre of wake, sheds
// less from each, and the wake behind a hull is as bright at an angle as end-on.
float sfStreamerLeaving(vec3 normal, vec3 flow, vec4 expPos, vec4 expNeg)
{
    float facing = dot(normal, flow);
    // The baked exposure answers "how open is this point toward a flow arriving from there"; asked for the
    // downstream direction it says whether the way out is clear. A root's own copy of it is also shut toward the
    // directions in which the hull carries on beside it (StreamerRoots.ShutWalls): the gas streams on along such
    // a wall and leaves the hull where the wall ends.
    float clear = sfStreamerClear(flow, expPos.xyz, expNeg.xyz);
    return smoothstep(SF_STREAMER_FACE_MIN, SF_STREAMER_FACE_FULL, facing) * clamp(facing, 0.0, 1.0) * clamp(clear, 0.0, 1.0);
}

// One corner (vertexIndex 0..SF_STREAMER_VERTEX_COUNT-1) of the ribbon of one root (instanceIndex). A root that
// sheds nothing puts every corner on one point outside the clip volume, so it draws nothing.
SfStreamerResult sfStreamerVertex(vec3 position, vec3 normal, vec4 expPos, vec4 expNeg, int vertexIndex, int instanceIndex)
{
    SfStreamerResult r;
    r.clip = SF_STREAMER_CLIPPED;
    r.ribbon = vec4(0.0);
    r.lane = vec4(0.0);
    r.broadNear = vec4(0.0);
    r.broadLast = 0.0;
    r.billowNear = vec4(0.0);
    r.billowFar = vec3(0.0);
    r.from = ivec2(0);
    r.fineLayers = uvec2(0u);
    r.fineWeight = 0.0;

    vec3 flow = uFlowTrail.xyz;
    float leaving = sfStreamerLeaving(normal, flow, expPos, expNeg);
    if (!(leaving > SF_STREAMER_LEAST))
    {
        return r;
    }

    float major = max(uBody.x, 1.0e-3);
    float rootWidth = max(uBody.y, 1.0e-4);
    float gather = clamp(uBody.w, 0.0, 1.0);
    float time = sfSlowClock();

    uint h = sfScramble(uint(instanceIndex) * SF_STREAMER_SLOT_SALT + uint(sfTuneSeed()));
    float longness = sfStreamerRandom(h, 0u);
    float fatness = sfStreamerRandom(h, 1u);
    float glowing = sfStreamerRandom(h, 2u);
    float own = sfStreamerRandom(h, 3u);
    float other = sfStreamerRandom(h, 4u);

    int index = vertexIndex - (vertexIndex / SF_STREAMER_VERTEX_COUNT) * SF_STREAMER_VERTEX_COUNT;
    int quad = index / 6;
    int corner = index - quad * 6;
    // Two triangles per quad: (0,0) (1,0) (0,1) and (0,1) (1,0) (1,1) in (across, along).
    int du = (corner == 1 || corner == 4 || corner == 5) ? 1 : 0;
    int dv = (corner == 2 || corner == 3 || corner == 5) ? 1 : 0;
    // The strip covers the streamer as it is drawn: `drawn` of the length in uFlowTrail.w. t and u are the
    // point's place on the whole streamer, which a trail cut short (sfTuneKept) stops before the tip.
    float strip = float(quad + dv) / float(SF_STREAMER_SEGMENTS);
    float drawn = pow(strip, SF_STREAMER_CROWD);
    float t = strip * pow(sfTuneKept(), 1.0 / SF_STREAMER_CROWD);
    float u = pow(t, SF_STREAMER_CROWD);

    vec3 e1;
    vec3 e2;
    sfFlowFrame(flow, e1, e2);

    // The root: on the surface, lifted a little so the ribbon is not cut off by it.
    vec3 start = position + normal * max(uBody.z, 0.0);
    float startAlong = dot(start, flow);
    vec3 startAcross = start - flow * startAlong;
    float fromAxis = length(startAcross) / major;
    vec2 place = vec2(dot(startAcross, e1), dot(startAcross, e2)) / major;

    // Length: every streamer has its own, and tongues of neighbouring streamers lick out and fall back together.
    float tongue = sfNoise3(vec3(place * 2.3 + 5.0, time * 3.0 + own * 7.0));
    float reach = mix(SF_STREAMER_SHORT, 1.0, longness * longness) * mix(0.7, 1.1, tongue) * mix(0.55, 1.0, sqrt(leaving));
    float run = sfTrailLength() * reach * drawn;
    float x = run / major;

    // Behind a compact body the flow closes in on the axis, as the wake column does; what leaves a part standing
    // well away from the axis goes straight back.
    float closing = gather * (1.0 - smoothstep(SF_STREAMER_NEAR, SF_STREAMER_FAR, fromAxis));
    float width = mix(1.0, sfWakeWidth(x) / sfWakeWidth(0.0), closing);
    // It wanders: a wave running downstream that neighbours share, growing toward the tip.
    vec2 wander = vec2(
        sfNoise3(vec3(place * 1.9 + 3.0, x * 0.9 - time * 2.2)) - 0.5,
        sfNoise3(vec3(place * 1.9 + 9.0, x * 0.9 - time * 2.2 + 5.0)) - 0.5);
    vec3 world = flow * (startAlong + run) + startAcross * width
        + (e1 * wander.x + e2 * wander.y) * (rootWidth * SF_STREAMER_WANDER * u);

    // A ribbon facing the camera. Seen along the flow it has no length on screen and any direction across will do.
    vec3 toCamera = uCamPhase.xyz - world;
    float camDistance = max(length(toCamera), SF_STREAMER_EPSILON);
    vec3 side = cross(flow, toCamera);
    float sideLength = length(side);
    float sinAxis = sideLength / camDistance;
    side = sinAxis > 1.0e-4 ? side / sideLength : e1;
    float halfWidth = rootWidth * mix(SF_STREAMER_ROOT_WIDTH, SF_STREAMER_TIP_WIDTH, pow(u, 0.6)) * mix(0.7, 1.35, fatness);
    float across = float(du) * 2.0 - 1.0;
    world += side * (across * halfWidth);

    // Looking along the flow the line of sight runs through more glowing gas. A streamer passing right by the
    // camera would fill the view, unless the camera sits in the vehicle's own cabin (sfFromInside), where filling
    // its windows is what the streamer should do.
    float brightness = leaving * mix(0.55, 1.3, glowing) / max(sinAxis, SF_STREAMER_END_ON);
    if (!sfFromInside())
    {
        brightness *= smoothstep(SF_STREAMER_NEAR_GONE * major, SF_STREAMER_NEAR_FADE * major, camDistance);
    }

    r.clip = uModelToClip * vec4(world, 1.0);
    r.ribbon = vec4(across, t, brightness, own);
    r.lane = vec4(place, (startAlong + run) / major, other);

    // The fragment stage's patterns (sfStreamerFragment), as far as they are the same for the whole quad: from the
    // quad's near end, the same for its six corners.
    float scroll = sfStreamerScroll(own);
    float nearRun = sfTrailLength() * reach * pow(float(quad) / float(SF_STREAMER_SEGMENTS), SF_STREAMER_CROWD);
    float nearAlong = (startAlong + nearRun) / major;
    r.from = ivec2(
        int(floor(nearAlong * SF_STREAMER_BROAD_ALONG - scroll * SF_STREAMER_BROAD_ALONG)),
        int(floor(nearAlong * SF_STREAMER_BILLOW_ALONG - scroll * SF_STREAMER_BILLOW_ALONG)));
    ivec2 c;
    vec2 w;
    sfStreamerCell(place * SF_STREAMER_BROAD_ACROSS + own * SF_STREAMER_BROAD_SHIFT, c, w);
    int b = r.from.x;
    r.broadNear = vec4(sfStreamerLayer(c, w, b), sfStreamerLayer(c, w, b + 1), sfStreamerLayer(c, w, b + 2), sfStreamerLayer(c, w, b + 3));
    r.broadLast = sfStreamerLayer(c, w, b + 4);
    sfStreamerCell(place * SF_STREAMER_BILLOW_ACROSS + own * SF_STREAMER_BILLOW_SHIFT, c, w);
    int l = r.from.y;
    r.billowNear = vec4(sfStreamerLayer(c, w, l), sfStreamerLayer(c, w, l + 1), sfStreamerLayer(c, w, l + 2), sfStreamerLayer(c, w, l + 3));
    r.billowFar = vec3(sfStreamerLayer(c, w, l + 4), sfStreamerLayer(c, w, l + 5), sfStreamerLayer(c, w, l + 6));
    float fineOwn = own * SF_STREAMER_FINE_OWN;
    float fineCell = floor(fineOwn);
    r.fineLayers = uvec2(sfScramble(uint(int(fineCell))), sfScramble(uint(int(fineCell) + 1)));
    r.fineWeight = sfFade(fineOwn - fineCell);
    return r;
}

// Additive radiance of a streamer (rgb; alpha unused): white-hot at the shock-layer colour where it leaves the
// hull, relaxing to the wake colour and deepening as it cools, soft across, broken into filaments that stream
// along it and fraying into wisps toward the tip.
vec4 sfStreamerFragment(vec4 ribbon, vec4 lane, vec4 broadNear, float broadLast, vec4 billowNear, vec3 billowFar, ivec2 from,
    uvec2 fineLayers, float fineWeight)
{
    float across = clamp(ribbon.x, -1.0, 1.0);
    float t = clamp(ribbon.y, 0.0, 1.0);
    // Kept in range against interpolation overshoot (see sfPlasmaFragment).
    float brightness = clamp(ribbon.z, 0.0, SF_STREAMER_BRIGHTEST);
    float own = clamp(ribbon.w, 0.0, 1.0);

    vec3 shockColor = sfUnpackColor(uPacked.x);
    vec3 wakeTint = sfUnpackColor(uPacked.y);

    // The pattern is fixed to the ribbon across it and streams along it, each streamer at its own speed.
    float scroll = sfStreamerScroll(own);
    float sigma = lane.z;
    // Each is sfNoise3 at the point written out here; the vertex stage has done the part of it that is the same
    // for the whole streamer (sfStreamerVertex).
    float broadAlong = sigma * SF_STREAMER_BROAD_ALONG - scroll * SF_STREAMER_BROAD_ALONG;
    float broad = sfStreamerLayered(broadNear, broadLast, from.x, broadAlong,
        vec3(lane.xy * SF_STREAMER_BROAD_ACROSS + own * SF_STREAMER_BROAD_SHIFT, broadAlong));
    // vec3(across * 1.6 + lane.w * 41.0, sigma * 0.4 - scroll * 0.4, own * SF_STREAMER_FINE_OWN)
    float fine = sfNoiseBetween(vec2(across * 1.6 + lane.w * 41.0, sigma * 0.4 - scroll * 0.4),
        fineLayers.x, fineLayers.y, fineWeight);
    float billowAlong = sigma * SF_STREAMER_BILLOW_ALONG - scroll * SF_STREAMER_BILLOW_ALONG;
    float billow = sfStreamerLayered(billowNear, billowFar, from.y, billowAlong,
        vec3(lane.xy * SF_STREAMER_BILLOW_ACROSS + own * SF_STREAMER_BILLOW_SHIFT, billowAlong));
    float surge = clamp((billow - 0.5) * 2.4 + 0.5, 0.0, 1.0);
    float filament = 1.0 - abs(2.0 * fine - 1.0);
    filament *= filament;
    float contrast = sfTuneContrast() * smoothstep(0.0, 0.25, t);
    float streak = mix(1.0, (0.45 + 1.5 * filament) * 1.25, contrast);

    // It frays into wisps toward the tip.
    float frayAt = t * 1.15;
    float fray = smoothstep(frayAt - 0.4, frayAt + 0.1, broad * 0.45 + fine * 0.3 + surge * 0.25);
    fray = mix(1.0, fray, sfTuneContrast());

    // Soft across; along, it comes up at once where it leaves the hull and dies away slowly. The root burns
    // steadily; the surges build up downstream.
    float soft = 1.0 - across * across;
    float trail = smoothstep(0.0, SF_STREAMER_RISE, t) * exp(-SF_STREAMER_DECAY * t)
        * sfTrailDim(t, pow(sfTuneKept(), 1.0 / SF_STREAMER_CROWD));
    trail *= mix(1.0, mix(0.45, 1.6, surge), smoothstep(0.05, 0.4, t));

    // Colour, as the wake column's: the shock colour at the wake's luminance, relaxing, then deepening.
    float wakeLuma = dot(wakeTint, SF_LUMA);
    vec3 color = mix(shockColor * (wakeLuma / max(dot(shockColor, SF_LUMA), 1.0e-6)), wakeTint, smoothstep(0.0, 0.55, t + 0.25 * own));
    vec3 cooled = wakeTint * wakeTint;
    cooled *= wakeLuma / max(dot(cooled, SF_LUMA), 1.0e-6);
    color = mix(color, cooled, 0.6 * smoothstep(0.12, 0.7, t));

    // The scene target is an unsigned packed-float format: keep the result finite, non-negative and inside its
    // range (as sfPlasmaFragment does).
    vec3 radiance = clamp(color * (SF_STREAMER_GAIN * brightness * trail * soft * soft * streak * fray),
        vec3(0.0), vec3(SF_MAX_RADIANCE));
    // A comparison with NaN is false, so this also rejects undefined results.
    if (!(radiance.r + radiance.g + radiance.b <= 3.0 * SF_MAX_RADIANCE))
    {
        radiance = vec3(0.0);
    }
    return vec4(radiance, 1.0);
}

#endif
