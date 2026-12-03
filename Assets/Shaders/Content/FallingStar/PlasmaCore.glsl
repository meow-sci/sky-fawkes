// Falling Star - plasma sheath core.
//
// Portable GLSL: this file is consumed unchanged by the Vulkan stage wrappers
// (#version 450) and by the WebGL2 look-dev harness (#version 300 es), so it
// sticks to the common subset: explicit float literals, no implicit int/float
// conversions, no stage built-ins and no layout qualifiers.
//
// The including file must declare these parameters (push-constant block members
// or plain uniforms) before including this file. Together they are exactly 128
// bytes, the push-constant budget, so the effect needs no descriptor sets:
//
//   mat4  uModelToClip;  mesh frame -> clip space
//   vec4  uCamPhase;     xyz camera position (mesh frame, m)   w animation phase
//   vec4  uFlowTrail;    xyz downstream flow direction (unit)  w trail length (m)
//   vec4  uBody;         sheath draw (fsPlasmaVertex):
//                          x reference radius (m)   y distance from the origin to
//                          the foremost point along the flow axis (m)
//                          z shock standoff (m)     w how strongly the
//                          sheltered side gathers toward the flow axis (0..1)
//                        wake draw (fsWakeVertex): the body's cross-section seen
//                        along the flow, as an ellipse in the fsFlowFrame basis:
//                          x major semi-axis (m)    y minor semi-axis (m)
//                          z angle of the major axis from e1 (rad)
//                          w station along the flow axis where the wake leaves
//                            the body: its widest section (m, from the origin)
//   uvec4 uPacked;       x shock-layer radiance   y wake radiance
//                        z hull incandescence     (shared-exponent HDR colours)
//                          in the wake draw, which has no hull to light: where
//                          the wake leaves the body, see fsWakeLeave
//                        w tuning bits, see fsTune* below
//
// The mesh frame has the body centre at its origin. The animation phase is the
// time integral of the streak scroll speed (radii per second), wrapped by the
// CPU; one unit is one body radius of streak travel.
//
// Vertex attributes (see FsVertexResult fsPlasmaVertex):
//   position, normal    mesh frame; normals are smooth (welded) so displaced
//                       shells stay watertight
//   expPos, expNeg      xyz: baked flow exposure toward +X/+Y/+Z and -X/-Y/-Z
//                       expPos.w: sharpness 0 (flat) .. 1 (tight nose or edge)
//                       expNeg.w: reserved
//
// Two draws share these parameters and the fragment stage (two more, the
// streamers of PlasmaStreamers.glsl and the debris streaks of
// PlasmaSparks.glsl, use the parameters and their own stages):
//   sheath  the vehicle's hull mesh, instanced once per layer. Layer 0 is the
//           skin (hull incandescence); layers 1..N-1 are plasma shells that
//           stand off the windward side and spill a short way downstream.
//   wake    a generated lattice (no vertex buffers), instanced once per shell:
//           nested ragged tubes that neck in behind the body and fade out.
// The fragment stage reads only the phase, the flow direction, uBody.x (a
// body radius in both draws) and uPacked.

#ifndef FALLING_STAR_PLASMA_CORE
#define FALLING_STAR_PLASMA_CORE

// Height of the skin layer above the aero mesh: this many metres, and for a
// small body no more than this share of its radius. The aero mesh follows the
// vehicle's colliders, which sit close to, but not exactly on, the visible
// hull; where the hull stands out further than the lift it hides the skin.
const float FS_SKIN_LIFT = 0.10;
const float FS_SKIN_LIFT_SHARE = 0.03;
// Upper bound for emitted radiance, comfortably inside the scene format.
const float FS_MAX_RADIANCE = 4096.0;
const vec3 FS_LUMA = vec3(0.2126, 0.7152, 0.0722);
// Faint glow carried by every sheath surface, lit or not.
const float FS_FLOOR_GLOW = 0.02;

// Wake lattice: quads around the column x quads along it, six vertices each.
const int FS_WAKE_SEGMENTS = 24;
const int FS_WAKE_RINGS = 20;
const int FS_WAKE_VERTEX_COUNT = FS_WAKE_SEGMENTS * FS_WAKE_RINGS * 6;
// Distance from separation to the wake neck, in major semi-axes.
const float FS_WAKE_NECK_AT = 1.5;
// The column comes up from nothing over this many major semi-axes behind the
// body, the innermost tube first and the outermost last. The gas leaving the
// hull's own surfaces is drawn by the streamers (PlasmaStreamers.glsl), which
// are the wake's root; a column lit from its first ring on would show that
// ring as a rim wherever the body does not fill the column's outline.
const float FS_WAKE_RISE_INNER = 0.9;
const float FS_WAKE_RISE_OUTER = 2.2;
// How far the wake's shading normal follows the lattice's own folds (1) and
// not a clean tube's (0).
const float FS_WAKE_OWN_NORMAL = 0.85;
// The column's brightness across its width follows the chord through it (0 at
// the edge, 1 through the middle) times this, capped at 1: full brightness
// over the middle of the column and a soft fall over its outer quarter.
const float FS_WAKE_CHORD_GAIN = 1.5;

// Gust clock units per body radius of gas travel (the phase): about three a
// second at the usual streaming speed.
const float FS_GUST_RATE = 0.04;

// Reference pair for fsFlowFrame (unit, mutually perpendicular).
const vec3 FS_FRAME_A = vec3(0.36, 0.48, 0.8);
const vec3 FS_FRAME_B = vec3(0.8, -0.6, 0.0);

// ---------------------------------------------------------------------------
// Packed parameters
// ---------------------------------------------------------------------------

// Shared-exponent HDR colour: three 9-bit mantissas and a 5-bit exponent.
vec3 fsUnpackColor(uint v)
{
    float scale = exp2(float(v >> 27) - 24.0);
    return vec3(float(v & 511u), float((v >> 9) & 511u), float((v >> 18) & 511u)) * scale;
}

// Tuning bits:  0-3 shell count + 1               4-9 raggedness
//             10-15 streak contrast             16-21 wake neck ratio
//             22-29 random seed                 30-31 reserved
float fsTuneLayers()   { return max(float(uPacked.w & 15u), 2.0); }
float fsTuneRagged()   { return float((uPacked.w >> 4) & 63u) * (1.0 / 63.0); }
float fsTuneContrast() { return float((uPacked.w >> 10) & 63u) * (1.0 / 63.0); }
float fsTuneNeck()     { return float((uPacked.w >> 16) & 63u) * 0.025; }
float fsTuneSeed()     { return float((uPacked.w >> 22) & 255u); }

// Wake draw only. A body flying at an angle has its sheltered side on a slant,
// and the wake leaves it all along that slant: on a plane through the flow
// axis, never behind the wake station (uBody.w).
//   bits 0-9, 10-19   slope of that plane along the major and the minor axis,
//                     metres along the flow per metre across; 511 is level
//   bits 20-31        how far upstream of the wake station the plane crosses
//                     the flow axis, in major semi-axes
const float FS_WAKE_SLOPE_MAX = 4.0;
const float FS_WAKE_RISE_MAX = 8.0;
vec3 fsWakeLeave()
{
    uint v = uPacked.z;
    return vec3(
        (float(v & 1023u) - 511.0) * (FS_WAKE_SLOPE_MAX / 511.0),
        (float((v >> 10) & 1023u) - 511.0) * (FS_WAKE_SLOPE_MAX / 511.0),
        float(v >> 20) * (FS_WAKE_RISE_MAX / 4095.0));
}
// Where a streamline leaves the body, along the flow from the origin, given
// its place across the flow in metres along the major and the minor axis and
// the same place pulled inside the body's outline. Past the outline there is
// no body to end: on the side where the slant runs downstream it simply
// carries on, and on the other side, where it would climb upstream past the
// body's foremost end into air the body never touched, it stays level.
float fsWakeStation(vec2 across, vec2 inside, float major)
{
    vec3 leave = fsWakeLeave();
    return uBody.w + min(dot(leave.xy, inside) - leave.z * major, 0.0) + max(dot(leave.xy, across - inside), 0.0);
}

// Animation. The phase counts body radii of gas travel: the CPU advances it
// at the streaming speed, tens of radii a second. The gust clock, derived
// from it, drives the shape of the envelope: tongues, bulges and the whip of
// the tail.
float fsPhase()        { return uCamPhase.w; }
float fsSlowClock()    { return fsPhase() * FS_GUST_RATE; }

// ---------------------------------------------------------------------------
// Lattice noise
// ---------------------------------------------------------------------------

uint fsScramble(uint x)
{
    x = (x ^ (x >> 15)) * 0x2c1b3c6dU;
    x = (x ^ (x >> 12)) * 0x297a2d39U;
    return x ^ (x >> 15);
}

float fsUnit(uint h)
{
    return float(h >> 8) * (1.0 / 16777216.0);
}

// Random value in [0,1) for a point, stable across GPUs (integer hashing).
float fsRandom(vec3 p, float salt)
{
    ivec3 c = ivec3(floor(p));
    uint h = fsScramble(uint(c.z) + uint(int(salt * 977.0)));
    h = fsScramble(uint(c.y) + h);
    h = fsScramble(uint(c.x) + h);
    return fsUnit(h);
}

// Trilinear value noise in [0,1).
float fsNoise3(vec3 p)
{
    vec3 cell = floor(p);
    vec3 f = p - cell;
    vec3 w = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
    ivec3 c = ivec3(cell);

    uint z0 = fsScramble(uint(c.z));
    uint z1 = fsScramble(uint(c.z + 1));
    uint y00 = fsScramble(uint(c.y) + z0);
    uint y10 = fsScramble(uint(c.y + 1) + z0);
    uint y01 = fsScramble(uint(c.y) + z1);
    uint y11 = fsScramble(uint(c.y + 1) + z1);
    uint x0 = uint(c.x);
    uint x1 = uint(c.x + 1);

    float n000 = fsUnit(fsScramble(x0 + y00));
    float n100 = fsUnit(fsScramble(x1 + y00));
    float n010 = fsUnit(fsScramble(x0 + y10));
    float n110 = fsUnit(fsScramble(x1 + y10));
    float n001 = fsUnit(fsScramble(x0 + y01));
    float n101 = fsUnit(fsScramble(x1 + y01));
    float n011 = fsUnit(fsScramble(x0 + y11));
    float n111 = fsUnit(fsScramble(x1 + y11));

    float a = mix(mix(n000, n100, w.x), mix(n010, n110, w.x), w.y);
    float b = mix(mix(n001, n101, w.x), mix(n011, n111, w.x), w.y);
    return mix(a, b, w.z);
}

// ---------------------------------------------------------------------------
// Vertex stage
// ---------------------------------------------------------------------------

struct FsVertexResult
{
    vec4 clip;      // clip-space position
    vec4 flowPos;   // xyz position in the flow-aligned frame, in body radii; w trail fraction
    vec4 shade;     // x glow  y wash  z layer coordinate  w share of the volume glow removed
                    //   (sheath: 1 on the skin layer; wake: the column coming up behind the
                    //   body, and dimming for a camera inside the tube)
    vec3 normal;    // shading normal (mesh frame)
    vec3 toCam;     // vector to the camera (mesh frame)
};

// Orthonormal frame across the flow. It is the minimal rotation carrying
// FS_FRAME_A onto the flow direction, applied to FS_FRAME_B, so it turns
// smoothly with the flow everywhere except at flow == -FS_FRAME_A (an oblique
// direction no vehicle axis lines up with). The CPU uses the same construction
// (FallingStar.Geometry.FlowFrame) to describe the wake cross-section.
void fsFlowFrame(vec3 flow, out vec3 e1, out vec3 e2)
{
    float k = dot(flow, FS_FRAME_B) / max(1.0 + dot(flow, FS_FRAME_A), 1.0e-4);
    e1 = normalize(FS_FRAME_B - (FS_FRAME_A + flow) * k);
    e2 = cross(flow, e1);
}

// Baked non-local flow exposure, stored as an ambient cube: one value per signed
// mesh axis saying how open the vertex is toward a flow arriving from that axis.
float fsExposure(vec3 upstream, vec3 expPos, vec3 expNeg)
{
    vec3 sq = upstream * upstream;
    vec3 pick = step(vec3(0.0), upstream);
    return dot(sq, mix(expNeg, expPos, pick));
}

FsVertexResult fsPlasmaVertex(vec3 position, vec3 normal, vec4 expPos, vec4 expNeg, float layerIndex)
{
    FsVertexResult r;

    vec3 flow = uFlowTrail.xyz;
    vec3 upstream = -flow;
    float radius = max(uBody.x, 1.0e-3);
    float layers = fsTuneLayers();
    float time = fsSlowClock();
    float ragged = fsTuneRagged();
    float neck = fsTuneNeck();

    // Layer 0 is the skin (hull incandescence + boundary layer). The rest fan
    // out from a tight hot core (s -> 0) to a loose cool envelope (s -> 1).
    float skin = 1.0 - step(0.5, layerIndex);
    float s = clamp((layerIndex - 0.5) / max(layers - 1.0, 1.0), 0.0, 1.0);

    float facing = dot(normal, upstream);
    float open = fsExposure(upstream, expPos.xyz, expNeg.xyz);
    float windward = max(facing, 0.0);
    // Heating follows local inclination and is concentrated on tight radii:
    // noses and leading edges run hotter than flat acreage.
    float heat = pow(windward, 0.8) * open * mix(0.55, 1.75, expPos.w);

    // Leeward surfaces are drawn out downstream: lee runs 0 at the shoulder to
    // 1 at the tip of each streak.
    float lee = (1.0 - smoothstep(-0.55, 0.12, facing)) * (1.0 - skin);

    // Flow-aligned frame.
    vec3 e1;
    vec3 e2;
    fsFlowFrame(flow, e1, e2);

    vec3 rel = position;
    vec2 lane = vec2(dot(rel, e1), dot(rel, e2)) / radius;

    // Hot gas spilling off the nose washes down the flanks and cools as it goes.
    float fromNose = max(dot(rel, flow) + uBody.y, 0.0) / radius;
    float wash = exp(-0.45 * fromNose) * open;

    // Streak reach: a ragged component fixed to the body plus a slow flicker.
    // Both vary smoothly across the flow, so neighbouring vertices travel
    // together and the surface stretches into strands instead of tearing.
    float seed = fsTuneSeed() + layerIndex * 3.0;
    float rag = fsNoise3(vec3(lane * 3.5, seed * 0.37 + 11.0));
    rag = clamp(rag * 1.6 - 0.3, 0.0, 1.0);
    // Tongues lick out and fall back several times a second, with a finer,
    // faster flutter on top.
    float flicker = fsNoise3(vec3(lane * 2.3, time * 1.7 + seed));
    float flutter = fsNoise3(vec3(lane * 5.1 + 3.0, time * 5.0 + seed));
    float reach = mix(1.0 - ragged, 1.0, rag) * mix(0.55, 1.0, 0.6 * flicker + 0.4 * flutter);

    float trailLen = uFlowTrail.w * mix(0.25, 1.0, pow(s, 1.3)) * reach;
    float travel = trailLen * lee * mix(lee, 1.0, 0.35);

    // Shock layer: stand the surface off along its normal; the skin layer hugs
    // the hull.
    float standoff = uBody.z * mix(0.3, 1.25, s);
    // Tight radii carry a thin shock layer; a slow undulation keeps stacked
    // shells from reading as parallel offsets.
    float ripple = fsNoise3(position * (2.2 / radius) + vec3(seed * 1.7, time * 0.6, seed));
    standoff *= mix(1.0, 0.4, expPos.w) * mix(0.6, 1.4, ripple);
    standoff = mix(standoff, min(FS_SKIN_LIFT, FS_SKIN_LIFT_SHARE * radius) + 0.06 * uBody.z, skin);
    float lift = standoff * (1.0 - 0.75 * lee) * mix(1.0, 1.4, 1.0 - windward);

    rel += normal * lift;
    vec2 across = vec2(dot(rel, e1), dot(rel, e2));
    float along = dot(rel, flow) + travel;

    // Wake column: leeward geometry is gathered into a tube around the flow
    // axis that necks in behind the body and then slowly spreads.
    float r0 = length(across);
    vec2 dir = across / max(r0, 1.0e-4);
    float column = radius * mix(neck, neck * 1.45 + 0.2, s) * (1.0 + 0.4 * lee);
    // Only a compact body draws its streamers together. The parts of a
    // sprawling craft, and whatever lies well outside the body's own radius,
    // trail straight back: gathered, they would stretch into sheets.
    float gather = smoothstep(0.0, 0.65, lee) * 0.82 * clamp(uBody.w, 0.0, 1.0)
        * (1.0 - smoothstep(1.3, 2.6, r0 / radius));
    float r1 = mix(r0, column, gather);
    // The streamers whip sideways: a wave that runs downstream and grows toward the tip.
    vec2 sway = vec2(
        fsNoise3(vec3(seed, along / radius * 0.35 - time * 1.3, 1.5)) - 0.5,
        fsNoise3(vec3(seed, along / radius * 0.35 - time * 1.3, 7.5)) - 0.5);
    across = dir * r1 + sway * radius * 0.6 * lee * lee;

    vec3 world = e1 * across.x + e2 * across.y + flow * along;

    // Along the trail the surface is a tube around the flow axis.
    vec3 radial = normal - flow * dot(normal, flow);
    vec3 shadeNormal = normalize(mix(normal, radial + flow * 1.0e-4, smoothstep(0.0, 0.3, lee)));

    // Streamline coordinate: distance from the stagnation region, measured
    // outward across the windward face and then downstream.
    float sigma = along / radius + r1 / radius;

    r.clip = uModelToClip * vec4(world, 1.0);
    r.flowPos = vec4(lane, sigma, lee);
    r.shade = vec4(FS_FLOOR_GLOW + heat, wash, s, skin);
    r.normal = shadeNormal;
    r.toCam = uCamPhase.xyz - world;
    return r;
}

// ---------------------------------------------------------------------------
// Wake vertex stage
// ---------------------------------------------------------------------------

// The wake column is generated from the vertex index alone: FS_WAKE_SEGMENTS
// streamlines around the flow axis, each a strip of FS_WAKE_RINGS quads. Every
// streamline has its own length, so the column ends in ragged wisps, and each
// instance is one of several nested tubes (tight bright core to wide dim
// envelope). Draw FS_WAKE_VERTEX_COUNT vertices as a triangle list.
// Column width in major radii at a distance x (major radii) behind the wake
// station: the flow closes to a neck, then spreads slowly.
float fsWakeWidth(float x, float neck)
{
    return mix(0.95, neck, smoothstep(0.0, FS_WAKE_NECK_AT, x)) + 0.045 * max(x - FS_WAKE_NECK_AT, 0.0);
}

// One point of the lattice: streamline `line` (0..FS_WAKE_SEGMENTS-1) of tube
// `layerIndex`, at the share `span` (0 at the body .. 1 at the tip) of its length.
struct FsWakePoint
{
    vec3 world;     // mesh frame, m
    vec3 across;    // its part across the flow
    float along;    // and along it
    float x;        // distance behind where the streamline leaves the body, major semi-axes
    vec2 around;    // unit direction of the streamline around the column
};

FsWakePoint fsWakePoint(int line, float span, float layerIndex)
{
    FsWakePoint p;

    float angle = float(line) * (6.2831853 / float(FS_WAKE_SEGMENTS));
    vec3 flow = uFlowTrail.xyz;
    float major = max(uBody.x, 1.0e-3);
    float minor = max(uBody.y, 1.0e-3);
    float shells = max(fsTuneLayers() - 1.0, 1.0);
    float s = clamp((layerIndex + 0.5) / shells, 0.0, 1.0);
    float time = fsSlowClock();
    float neck = fsTuneNeck();

    vec3 e1;
    vec3 e2;
    fsFlowFrame(flow, e1, e2);
    float ca = cos(uBody.z);
    float sa = sin(uBody.z);
    vec3 axisMajor = e1 * ca + e2 * sa;
    vec3 axisMinor = e2 * ca - e1 * sa;

    // Streamline length: every streamline has its own, and tongues of several
    // streamlines lick out and fall back a few times a second.
    float seed = fsTuneSeed() + layerIndex * 3.0 + 40.0;
    vec2 around = vec2(cos(angle), sin(angle));
    float rag = fsRandom(vec3(float(line) + 0.5, layerIndex + 0.5, 0.5), seed);
    rag = mix(rag, fsNoise3(vec3(around * 2.9 + seed, time * 2.4)), 0.65);
    float flicker = fsNoise3(vec3(around * 2.3, time * 4.0 + seed));
    float reach = mix(1.0 - fsTuneRagged(), 1.0, rag) * mix(0.7, 1.1, flicker);
    float run = uFlowTrail.w * mix(0.35, 1.0, pow(s, 1.3)) * reach * span;
    float tube = mix(0.6, 1.35, s);
    // Every streamline starts where the body ends for it.
    float root = fsWakeWidth(0.0, neck) * tube;
    vec2 outline = around * vec2(major, minor);
    float along = fsWakeStation(outline * root, outline * min(root, 0.95), major) + run;

    // Width: a little inside the body's outline where the flow separates, a
    // neck about a diameter downstream where it closes in, then a slow spread.
    float x = run / major;
    float width = fsWakeWidth(x, neck) * tube;
    // Streamlines wander a little so the tube never reads as a clean surface.
    float wobble = fsNoise3(vec3(around * 2.6 + seed, x * 0.45 - time * 3.0));
    width *= mix(1.0, 0.55 + 0.9 * wobble, smoothstep(0.0, 1.5, x));

    // The tail whips: a wave that runs down the column.
    vec2 sway = vec2(
        fsNoise3(vec3(seed, x * 0.35 - time * 1.3, 1.5)) - 0.5,
        fsNoise3(vec3(seed, x * 0.35 - time * 1.3, 7.5)) - 0.5);
    vec3 across = axisMajor * (around.x * major * width) + axisMinor * (around.y * minor * width);
    across += (e1 * sway.x + e2 * sway.y) * (major * 0.6 * span * span);

    p.world = across + flow * along;
    p.across = across;
    p.along = along;
    p.x = x;
    p.around = around;
    return p;
}

// Rings crowd toward the body, where the column changes shape fastest.
float fsWakeSpan(int ring)
{
    return pow(float(ring) / float(FS_WAKE_RINGS), 1.7);
}

FsVertexResult fsWakeVertex(int vertexIndex, float layerIndex)
{
    FsVertexResult r;

    int quad = vertexIndex / 6;
    int corner = vertexIndex - quad * 6;
    int ring = quad / FS_WAKE_SEGMENTS;
    int segment = quad - ring * FS_WAKE_SEGMENTS;
    // Two triangles per quad: (0,0) (1,0) (0,1) and (0,1) (1,0) (1,1).
    int du = (corner == 1 || corner == 4 || corner == 5) ? 1 : 0;
    int dv = (corner == 2 || corner == 3 || corner == 5) ? 1 : 0;
    int line = segment + du;
    line -= (line / FS_WAKE_SEGMENTS) * FS_WAKE_SEGMENTS;
    int row = ring + dv;
    float span = fsWakeSpan(row);

    vec3 flow = uFlowTrail.xyz;
    float major = max(uBody.x, 1.0e-3);
    float minor = max(uBody.y, 1.0e-3);
    float shells = max(fsTuneLayers() - 1.0, 1.0);
    float s = clamp((layerIndex + 0.5) / shells, 0.0, 1.0);
    float neck = fsTuneNeck();

    vec3 e1;
    vec3 e2;
    fsFlowFrame(flow, e1, e2);
    float ca = cos(uBody.z);
    float sa = sin(uBody.z);
    vec3 axisMajor = e1 * ca + e2 * sa;
    vec3 axisMinor = e2 * ca - e1 * sa;

    FsWakePoint here = fsWakePoint(line, span, layerIndex);
    vec3 world = here.world;
    vec3 across = here.across;
    float along = here.along;
    float x = here.x;
    vec2 around = here.around;

    // The surface's own normal, from its neighbours on the lattice. The tube is
    // ragged and wandering, so it folds over itself; with the normal of a clean
    // tube the fragment stage could not dissolve those folds at their edges and
    // each would show as a flat polygon.
    int nextLine = line + 1;
    nextLine -= (nextLine / FS_WAKE_SEGMENTS) * FS_WAKE_SEGMENTS;
    int otherRow = row < FS_WAKE_RINGS ? row + 1 : row - 1;
    vec3 toNextLine = fsWakePoint(nextLine, span, layerIndex).world - world;
    vec3 toOtherRow = (fsWakePoint(line, fsWakeSpan(otherRow), layerIndex).world - world) * (row < FS_WAKE_RINGS ? 1.0 : -1.0);
    vec3 clean = normalize(axisMajor * (around.x * minor) + axisMinor * (around.y * major));
    vec3 own = cross(toNextLine, toOtherRow);
    float ownLength = length(own);
    own = ownLength > 1.0e-9 ? own / ownLength : clean;
    own *= dot(own, clean) < 0.0 ? -1.0 : 1.0;

    // Brightness coordinate along the streamline: rises quickly behind the
    // body and tails off slowly (see the trail term of the fragment stage).
    float lee = pow(span, 0.7);

    r.clip = uModelToClip * vec4(world, 1.0);
    r.flowPos = vec4(vec2(dot(across, e1), dot(across, e2)) / major, (along + length(across)) / major, lee);
    // A camera sitting inside this tube looks along its wall, which would fill
    // the view with glow: dim the tube so the vehicle ahead stays readable.
    float tube = mix(0.6, 1.35, s);
    float tubeLength = max(uFlowTrail.w * mix(0.35, 1.0, pow(s, 1.3)), 1.0e-3);
    float camAlong = dot(uCamPhase.xyz, flow);
    vec3 camAcross = uCamPhase.xyz - flow * camAlong;
    vec2 camPlace = vec2(dot(camAcross, axisMajor), dot(camAcross, axisMinor));
    float camRun = camAlong - fsWakeStation(camPlace, camPlace, major);
    float camX = camRun / major;
    float camWidth = max(fsWakeWidth(max(camX, 0.0), neck) * tube, 1.0e-3);
    float camRadius = length(camPlace / vec2(major, minor)) / camWidth;
    float inside = (1.0 - smoothstep(0.8, 1.7, camRadius)) * smoothstep(-1.0, 0.5, camX)
        * (1.0 - smoothstep(0.85, 1.15, camRun / tubeLength));
    float comeUp = smoothstep(0.0, mix(FS_WAKE_RISE_INNER, FS_WAKE_RISE_OUTER, s), x);
    r.shade = vec4(0.0, 0.0, s, 1.0 - (1.0 - 0.8 * inside) * comeUp);
    // Seen from the side, a column of thin glowing gas is brightest through
    // its middle and fades to nothing at its edges, as the chord through its
    // cross-section does. For an elliptical column that chord is the cosine
    // between the view and the surface normal once both are taken to the frame
    // in which the ellipse is a circle; with the true cosine the broad side of
    // a flat column would stay bright right up to a hard edge. The fragment
    // stage reads the cosine off the normal, so it gets the normal that has it.
    vec3 toCam = uCamPhase.xyz - world;
    vec3 viewAcross = toCam - flow * dot(toCam, flow);
    float viewLength = length(viewAcross);
    vec3 normal = mix(clean, own, FS_WAKE_OWN_NORMAL);
    vec2 roundNormal = vec2(dot(normal, axisMajor) * major, dot(normal, axisMinor) * minor);
    vec2 roundView = vec2(dot(viewAcross, axisMajor) / major, dot(viewAcross, axisMinor) / minor);
    float chord = abs(dot(roundNormal, roundView)) / max(length(roundNormal) * length(roundView), 1.0e-9);
    chord = min(chord * FS_WAKE_CHORD_GAIN, 1.0);
    vec3 viewDir = viewLength > 1.0e-6 ? viewAcross / viewLength : clean;
    r.normal = viewLength > 1.0e-6 ? viewDir * chord + cross(flow, viewDir) * sqrt(max(1.0 - chord * chord, 0.0)) : clean;
    r.toCam = toCam;
    return r;
}

// ---------------------------------------------------------------------------
// Fragment stage
// ---------------------------------------------------------------------------

// Returns additive radiance (rgb); alpha is unused.
vec4 fsPlasmaFragment(vec4 flowPos, vec4 shade, vec3 normal, vec3 toCam)
{
    float glow = shade.x;
    float heat = max(glow - FS_FLOOR_GLOW, 0.0);
    float wash = shade.y;
    float lee = flowPos.w;
    float s = shade.z;
    float skin = shade.w;
    float layers = fsTuneLayers();
    vec3 shockColor = fsUnpackColor(uPacked.x);
    vec3 wakeTint = fsUnpackColor(uPacked.y);
    vec3 hullColor = fsUnpackColor(uPacked.z);

    vec3 n = normalize(normal);
    vec3 v = normalize(toCam);
    float ndv = abs(dot(n, v));
    float rim = 1.0 - ndv;

    // Streak lanes are fixed in angle around the flow axis and scroll along the
    // streamline coordinate, so they radiate from the stagnation region and
    // then run straight down the wake.
    // The gas streams by at many body radii a second. Inner shells run faster
    // than outer ones, so the pattern shears and never repeats as a whole.
    float scroll = fsPhase() * mix(1.25, 0.75, s);
    float axisDist = length(flowPos.xy);
    vec2 dir = flowPos.xy / max(axisDist, 0.12);
    float sigma = flowPos.z;
    // A slow billow bends the lanes so they never read as ruled lines.
    float billow = fsNoise3(vec3(flowPos.xy * 1.3 + s * 5.0, sigma * 0.4 - scroll * 0.4));
    vec2 laneDir = dir + (billow - 0.5) * 0.45;
    float broad = fsNoise3(vec3(laneDir * 2.6 + s * 17.0, sigma * 0.22 - scroll * 0.22));
    float fine = fsNoise3(vec3(laneDir * 5.5 + s * 41.0, sigma * 0.4 - scroll * 0.4));
    // Surges: whole tongues of brighter and dimmer gas racing down the flow.
    float surge = clamp((billow - 0.5) * 2.4 + 0.5, 0.0, 1.0);
    // Only the wake column's vertices carry no floor glow.
    float wakeDraw = 1.0 - step(0.5 * FS_FLOOR_GLOW, glow);
    // Soft wisps with dark gaps between them rather than even strands.
    float lanes = smoothstep(0.22, 0.78, broad);
    float filament = 1.0 - abs(2.0 * fine - 1.0);
    filament *= filament;
    // The stagnation region is a smooth cap; streaks develop away from it.
    float developed = smoothstep(0.05, 0.55, axisDist + lee);
    float contrast = fsTuneContrast() * mix(0.35, 1.0, developed);
    // The compressed gas ahead of a windward face glows evenly; streaks belong
    // to the flow leaving it.
    contrast *= 1.0 - 0.7 * min(heat, 1.0) * (1.0 - lee);
    float streak = mix(1.0, lanes * (0.5 + 1.5 * filament) * 1.8, contrast);

    // The wake frays into wisps toward the tip of each streak, and its outer
    // shells break into separate tongues well before that.
    float frayAt = lee * 1.15 + 0.35 * s * wakeDraw * smoothstep(0.05, 0.4, lee);
    float fray = smoothstep(frayAt - 0.4, frayAt + 0.1, broad * 0.45 + fine * 0.3 + surge * 0.25);
    fray = mix(1.0, fray, contrast);

    // Shock layer on the body: limb-brightened thin shell.
    float body = (1.0 - lee) * (glow + 0.2 * wash * (1.0 - min(heat, 1.0)));
    // Limb-brightened like a thin radiating shell, but dissolving at the exact
    // silhouette so stacked shells read as a soft volume instead of outlines.
    // Inner layers keep a crisp shock front; outer layers are the soft halo.
    float edge = pow(ndv, mix(0.25, 0.9, s));
    float shell = (0.25 + 1.7 * rim * rim) * edge;
    // Wake: centre-brightened column that dims toward each streak tip.
    float fade = 1.0 - lee;
    // Seen from the side the column dissolves at its silhouette; seen along the
    // flow the line of sight runs through more glowing gas, so it brightens.
    float axial = dot(v, uFlowTrail.xyz);
    float sinAxis = sqrt(max(1.0 - axial * axial, 0.0));
    float side = min(ndv / max(sinAxis, 0.05), 1.0);
    // Only the wake column gets the boost; the sheath's short streamers would
    // turn into a glare of rays.
    float column = side * (0.45 + 0.75 * side) / mix(1.0, max(sinAxis, 0.55), wakeDraw);
    // Wake column: hot where the gas leaves the body, then an exponential
    // decay, so the trail keeps a gradient (white root, coloured body, faint
    // tail) even when its radiance is far above what the display can show.
    // Sheath streamers instead grow from nothing at the shoulder, so surfaces
    // that merely lie along the flow stay dark.
    float trailWake = 0.3 * (1.0 - exp(-20.0 * lee)) * exp(-2.5 * lee) * fade;
    // They also cool with distance from the nose and in the body's own flow
    // shadow, and a wall that only grazes the flow (lee near 0) sheds nothing,
    // so a long hull is not coated from end to end.
    float trailSheath = lee * smoothstep(0.05, 0.4, lee) * fade * fade * mix(0.15, 1.0, wash);
    // The root of the wake burns steadily; the surges build up downstream.
    float trail = mix(trailSheath, trailWake, wakeDraw) * fray
        * mix(1.0, mix(0.45, 1.6, surge), smoothstep(0.02, 0.3, lee));
    // Gas right in front of a camera sitting in or beside the wake would fill
    // the view: let it thin out near the eye (over a few radii for the wake
    // column, within one radius for the sheath's streamers).
    float reference = max(uBody.x, 1.0e-3);
    trail *= smoothstep(mix(0.1, 0.3, wakeDraw) * reference, mix(0.9, 4.0, wakeDraw) * reference, length(toCam));

    float core = mix(1.6, 0.55, s);
    // The wake leaves the body at the shock-layer colour and relaxes to its own.
    float relax = smoothstep(0.0, 0.55, lee + 0.25 * s);
    float wakeLuma = dot(wakeTint, FS_LUMA);
    vec3 wakeColor = mix(shockColor * (wakeLuma / max(dot(shockColor, FS_LUMA), 1.0e-6)), wakeTint, relax);
    // Cooling gas deepens in colour: toward the tips the wake keeps its hue
    // and gains saturation, so it is whitest where it is brightest.
    vec3 cooled = wakeTint * wakeTint;
    cooled *= wakeLuma / max(dot(cooled, FS_LUMA), 1.0e-6);
    wakeColor = mix(wakeColor, cooled, 0.6 * smoothstep(0.12, 0.7, lee));
    vec3 plasma = shockColor * (body * shell) + wakeColor * (trail * column);
    plasma *= streak * core * (1.0 - skin) / max(layers - 1.0, 1.0);

    // Skin layer: incandescent hull plus a thin boundary-layer film.
    vec3 hull = hullColor * (heat * heat);
    vec3 film = shockColor * (heat * (0.25 + 0.75 * rim) * 0.5 * streak);
    vec3 skinColor = (hull + film) * skin;

    // The scene target is an unsigned packed-float format: keep the result
    // finite, non-negative and inside its range.
    vec3 radiance = clamp(plasma + skinColor, vec3(0.0), vec3(FS_MAX_RADIANCE));
    // A comparison with NaN is false, so this also rejects undefined results.
    if (!(radiance.r + radiance.g + radiance.b <= 3.0 * FS_MAX_RADIANCE))
    {
        radiance = vec3(0.0);
    }
    return vec4(radiance, 1.0);
}

#endif
