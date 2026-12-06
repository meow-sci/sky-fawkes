// Sky Fawkes - plasma sheath core.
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
//   vec4  uFlowTrail;    xyz downstream flow direction (unit)  w trail length
//                        as drawn (m; the sheath has none and does not read
//                        it), see sfTuneKept; negative when the camera sits
//                        inside the vehicle (sfFromInside)
//   vec4  uBody;         sheath draw (sfPlasmaVertex):
//                          x reference radius (m)   y distance from the origin to
//                          the foremost point along the flow axis (m)
//                          z shock standoff (m)     w unused
//                        wake draw (sfWakeVertex): the body's cross-section seen
//                        along the flow, as an ellipse in the sfFlowFrame basis:
//                          x major semi-axis (m)    y minor semi-axis (m)
//                          z angle of the major axis from e1 (rad)
//                          w station along the flow axis where the wake leaves
//                            the body: its widest section (m, from the origin)
//   uvec4 uPacked;       x shock-layer radiance   y wake radiance
//                        z hull incandescence     (shared-exponent HDR colours)
//                          in the wake draw, which has no hull to light: where
//                          the wake leaves the body, see sfWakeLeave
//                        w tuning bits, see sfTune* below
//
// The mesh frame has the body centre at its origin. The animation phase is the
// time integral of the streak scroll speed (radii per second), wrapped by the
// CPU; one unit is one body radius of streak travel.
//
// Vertex attributes (see SfVertexResult sfPlasmaVertex):
//   position, normal    mesh frame; normals are smooth (welded) so displaced
//                       shells stay watertight
//   expPos, expNeg      xyz: baked flow exposure toward +X/+Y/+Z and -X/-Y/-Z
//                       expPos.w: sharpness 0 (flat) .. 1 (tight nose or edge)
//                       expNeg.w: the shells' shape (ShellShape), two numbers of four
//                         bits: high, the sharpness averaged over the neighbouring
//                         vertices, which the shells stand off by; low, the outline
//                         spread, which their outline fade starts from
//
// Two draws share these parameters and the fragment stage (two more, the
// streamers of PlasmaStreamers.glsl and the debris streaks of
// PlasmaSparks.glsl, use the parameters and their own stages):
//   sheath  the vehicle's hull mesh, instanced once per layer. Layer 0 is the
//           skin (hull incandescence); layers 1..N-1 are plasma shells that
//           stand off the windward side and end at the shoulder.
//   wake    a generated lattice (no vertex buffers; the vertex index is the
//           lattice point, see sfWakeLatticeVertex), instanced once per shell:
//           nested ragged tubes that neck in behind the body and fade out.
// The fragment stage reads only the phase, the flow direction, uBody.x (a
// body radius in both draws) and uPacked.

#ifndef SKY_FAWKES_PLASMA_CORE
#define SKY_FAWKES_PLASMA_CORE

// Height of the skin layer above the aero mesh: this many metres, and for a
// small body no more than this share of its radius. The aero mesh follows the
// vehicle's colliders, which sit close to, but not exactly on, the visible
// hull; where the hull stands out further than the lift it hides the skin.
const float SF_SKIN_LIFT = 0.10;
const float SF_SKIN_LIFT_SHARE = 0.03;
// Upper bound for emitted radiance, comfortably inside the scene format.
const float SF_MAX_RADIANCE = 4096.0;
const vec3 SF_LUMA = vec3(0.2126, 0.7152, 0.0722);
// Faint glow carried by every sheath surface, lit or not.
const float SF_FLOOR_GLOW = 0.02;
// Heating of the sharpest edge facing the flow head-on; a flat face gets
// SF_HEAT_BLUNT. Nothing is hotter.
const float SF_HEAT_BLUNT = 0.55;
const float SF_HEAT_SHARP = 1.75;
// A shell is shaded by its smooth vertex normals, but its outline runs along
// edges of the mesh, where the facing (the cosine between the normal and the
// view) can still be as much as the vertex's outline spread (ShellShape.Spread)
// instead of 0. Shaded on the facing alone, every shell ended in a hard line
// there at most of its brightness (several times what the display shows), and
// the stacked shells read as separate layers. So the facing is measured from the
// spread up, which puts the shell's limb just inside its outline and its end on
// it, and it comes up from nothing over this much of that range: the inner,
// crisper shells (the first) over more, the soft outer ones over less.
const float SF_SHELL_RAMP_INNER = 0.2;
const float SF_SHELL_RAMP_OUTER = 0.05;

// Wake lattice: quads around the column x quads along it, six vertices each.
// Everything that shapes the column is noise sampled at the lattice's points,
// so the lattice has to be several points to a noise cell both ways (see
// SF_WAKE_LOBES, SF_WAKE_TONGUES, SF_WAKE_BULGE). With fewer, the bulges came
// out as flat panels with straight edges metres long, and changed shape from
// one frame to the next as they streamed past the points.
const int SF_WAKE_SEGMENTS = 32;
const int SF_WAKE_RINGS = 48;
const int SF_WAKE_VERTEX_COUNT = SF_WAKE_SEGMENTS * SF_WAKE_RINGS * 6;
// The lattice's points: every streamline at every ring, the first and the last
// included. The game's draw is indexed (PlasmaPushBuilder.WakeLatticeIndices),
// so each point is worked out once and not once for each of the six triangles
// that meet at it.
const int SF_WAKE_POINT_COUNT = SF_WAKE_SEGMENTS * (SF_WAKE_RINGS + 1);
// Rings crowd toward the body, where the column changes shape fastest: ring k
// of n sits at the share (k / n) ^ this of its streamline.
const float SF_WAKE_CROWD = 1.7;
// Distance from separation to the wake neck, in major semi-axes, and the
// width of the column there relative to the body's cross-section.
const float SF_WAKE_NECK_AT = 1.5;
const float SF_WAKE_NECK = 0.55;
// Brightness coordinate along a streamline of the wake column: its share of the
// streamline to this power, so it rises quickly behind the body.
const float SF_WAKE_LEE = 0.7;
// The column comes up from nothing over this many major semi-axes behind the
// body, the innermost tube first and the outermost last. The gas leaving the
// hull's own surfaces is drawn by the streamers (PlasmaStreamers.glsl), which
// are the wake's root; a column lit from its first ring on would show that
// ring as a rim wherever the body does not fill the column's outline.
const float SF_WAKE_RISE_INNER = 0.9;
const float SF_WAKE_RISE_OUTER = 2.2;
// The column's brightness across its width follows the chord through it (0 at
// the edge, 1 through the middle) times this, capped at 1: full brightness
// over the middle of the column and a soft fall over its outer quarter.
const float SF_WAKE_CHORD_GAIN = 1.5;
// The column also fades toward its real outline: where the cosine between
// its surface and the line of sight, over the sine between the line of sight
// and the flow, falls below SF_WAKE_LIMB, to nothing at SF_WAKE_LIMB_GONE.
// The outline of a lattice runs along its edges, whose points face the eye by
// up to half the turn between two streamlines (sin 5.6 degrees = 0.098 with
// 32): a fade that ended at 0 left up to a third of the glow on that edge.
const float SF_WAKE_LIMB = 0.45;
const float SF_WAKE_LIMB_GONE = 0.1;
// A lattice point is dark when any triangle that meets at it is turned away
// from the camera, and comes up to its own brightness as the least square-on
// of those triangles reaches this cosine to the view (see sfWakeVertex).
const float SF_WAKE_EDGE = 0.08;
// How many bulges the column has around it (a noise frequency on the unit
// circle; the circle is 2 pi times this many noise cells round). Several
// streamlines share one: a column whose every streamline had its own width
// was creased from end to end, and a crease on the outline is a hard edge
// that nothing can fade.
const float SF_WAKE_LOBES = 1.1;
// The same for the tongues: runs of streamlines that reach further than their
// neighbours. A streamline with a length of its own made the column a zig-zag
// of facets; the fine wisps at the tips are the fragment stage's (fray).
const float SF_WAKE_TONGUES = 1.25;
// Noise cells per ring of the lattice along the column, for its bulges and
// for the whip of its tail: 4.5 and 7 rings to a cell.
const float SF_WAKE_BULGE = 0.22;
const float SF_WAKE_WHIP = 0.14;

// Gust clock units per body radius of gas travel (the phase): about three a
// second at the usual streaming speed.
const float SF_GUST_RATE = 0.04;

// Reference pair for sfFlowFrame (unit, mutually perpendicular).
const vec3 SF_FRAME_A = vec3(0.36, 0.48, 0.8);
const vec3 SF_FRAME_B = vec3(0.8, -0.6, 0.0);

// ---------------------------------------------------------------------------
// Packed parameters
// ---------------------------------------------------------------------------

// Shared-exponent HDR colour: three 9-bit mantissas and a 5-bit exponent.
vec3 sfUnpackColor(uint v)
{
    float scale = exp2(float(v >> 27) - 24.0);
    return vec3(float(v & 511u), float((v >> 9) & 511u), float((v >> 18) & 511u)) * scale;
}

// Tuning bits:  0-3 shell count + 1               4-9 raggedness
//             10-15 streak contrast             16-23 share of the trail cut off
//             24-31 random seed
float sfTuneLayers()   { return max(float(uPacked.w & 15u), 2.0); }
float sfTuneRagged()   { return float((uPacked.w >> 4) & 63u) * (1.0 / 63.0); }
float sfTuneContrast() { return float((uPacked.w >> 10) & 63u) * (1.0 / 63.0); }
float sfTuneSeed()     { return float(uPacked.w >> 24); }
// The share of the trail that is drawn, 1/255 .. 1. A trail-length setting
// below 1 ends the wake column and the streamers sooner and squeezes nothing:
// uFlowTrail.w is the length drawn, and brightness, colour and shape are laid
// out over the whole length, uFlowTrail.w over this share, of which the draw
// covers the first part. At a setting of 1 or more this is exactly 1.
float sfTuneKept()     { return 1.0 - float(min((uPacked.w >> 16) & 255u, 254u)) * (1.0 / 255.0); }
// The trail's length as drawn (m): the magnitude of uFlowTrail.w in the wake
// and streamer draws.
float sfTrailLength()  { return abs(uFlowTrail.w); }
// Whether the camera sits inside the vehicle this trail belongs to, looking out
// through its windows (IVA): the wake and streamer draws then carry their length
// as a negative number. The rules that dim gas next to the camera are made for a
// camera outside, sitting in or beside the wake behind the vehicle, where that
// gas would wash out the vehicle; from the cabin there is no vehicle to see and
// that gas is what fills the windows, so they are left out.
bool sfFromInside()    { return uFlowTrail.w < 0.0; }
// How much of its brightness a trail keeps toward the place where it is cut:
// `at` is a coordinate that would reach 1 at the tip of the whole trail and
// reaches `end` where this one ends. The whole trail dims as 1 - at; a cut one
// does the same, less what would be left at the cut, taken off toward it, so
// it ends in nothing there and is hardly changed near the body. With nothing
// cut off (end = 1) this is 1 - at.
float sfTrailDim(float at, float end)
{
    float toCut = min(at / end, 1.0);
    toCut *= toCut;
    return max(1.0 - at - (1.0 - end) * toCut * toCut, 0.0);
}

// Wake draw only. A body flying at an angle has its sheltered side on a slant,
// and the wake leaves it all along that slant: on a plane through the flow
// axis, never behind the wake station (uBody.w).
//   bits 0-9, 10-19   slope of that plane along the major and the minor axis,
//                     metres along the flow per metre across; 511 is level
//   bits 20-31        how far upstream of the wake station the plane crosses
//                     the flow axis, in major semi-axes
const float SF_WAKE_SLOPE_MAX = 4.0;
const float SF_WAKE_RISE_MAX = 8.0;
vec3 sfWakeLeave()
{
    uint v = uPacked.z;
    return vec3(
        (float(v & 1023u) - 511.0) * (SF_WAKE_SLOPE_MAX / 511.0),
        (float((v >> 10) & 1023u) - 511.0) * (SF_WAKE_SLOPE_MAX / 511.0),
        float(v >> 20) * (SF_WAKE_RISE_MAX / 4095.0));
}
// Where a streamline leaves the body, along the flow from the origin, given
// its place across the flow in metres along the major and the minor axis and
// the same place pulled inside the body's outline. Past the outline there is
// no body to end: on the side where the slant runs downstream it simply
// carries on, and on the other side, where it would climb upstream past the
// body's foremost end into air the body never touched, it stays level.
float sfWakeStation(vec2 across, vec2 inside, float major)
{
    vec3 leave = sfWakeLeave();
    return uBody.w + min(dot(leave.xy, inside) - leave.z * major, 0.0) + max(dot(leave.xy, across - inside), 0.0);
}

// Animation. The phase counts body radii of gas travel: the CPU advances it
// at the streaming speed, tens of radii a second. The gust clock, derived
// from it, drives the shape of the envelope: tongues, bulges and the whip of
// the tail.
float sfPhase()        { return uCamPhase.w; }
float sfSlowClock()    { return sfPhase() * SF_GUST_RATE; }

// ---------------------------------------------------------------------------
// Lattice noise
// ---------------------------------------------------------------------------

uint sfScramble(uint x)
{
    x = (x ^ (x >> 15)) * 0x2c1b3c6dU;
    x = (x ^ (x >> 12)) * 0x297a2d39U;
    return x ^ (x >> 15);
}

float sfUnit(uint h)
{
    return float(h >> 8) * (1.0 / 16777216.0);
}

// Random value in [0,1) for a point, stable across GPUs (integer hashing).
float sfRandom(vec3 p, float salt)
{
    ivec3 c = ivec3(floor(p));
    uint h = sfScramble(uint(c.z) + uint(int(salt * 977.0)));
    h = sfScramble(uint(c.y) + h);
    h = sfScramble(uint(c.x) + h);
    return sfUnit(h);
}

// The weight of a lattice coordinate's fraction: level at both ends, to the
// second derivative.
float sfFade(float f)
{
    return f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
}

// One layer of the lattice sfNoise3 reads: the four values round the cell `c`
// of the layer whose hash is `layer` (sfScramble of its third lattice
// coordinate), blended across the cell by the weights `w`. sfNoise3 is two of
// these blended along the third coordinate, so a stage that knows a point's
// first two coordinates before the third can work the layers out ahead: the
// streamers' vertex stage does it for their fragment stage, which is the
// largest part of what the effect costs (PlasmaStreamers.glsl).
float sfNoiseLayer(ivec2 c, vec2 w, uint layer)
{
    uint y0 = sfScramble(uint(c.y) + layer);
    uint y1 = sfScramble(uint(c.y + 1) + layer);
    uint x0 = uint(c.x);
    uint x1 = uint(c.x + 1);

    float n00 = sfUnit(sfScramble(x0 + y0));
    float n10 = sfUnit(sfScramble(x1 + y0));
    float n01 = sfUnit(sfScramble(x0 + y1));
    float n11 = sfUnit(sfScramble(x1 + y1));
    return mix(mix(n00, n10, w.x), mix(n01, n11, w.x), w.y);
}

// sfNoise3 at a point whose third coordinate is already resolved: the hashes
// of its two layers and the weight between them.
float sfNoiseBetween(vec2 p, uint lower, uint upper, float weight)
{
    vec2 cell = floor(p);
    vec2 f = p - cell;
    vec2 w = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
    ivec2 c = ivec2(cell);
    return mix(sfNoiseLayer(c, w, lower), sfNoiseLayer(c, w, upper), weight);
}

// Trilinear value noise in [0,1).
float sfNoise3(vec3 p)
{
    vec3 cell = floor(p);
    vec3 f = p - cell;
    vec3 w = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
    ivec3 c = ivec3(cell);

    float a = sfNoiseLayer(c.xy, w.xy, sfScramble(uint(c.z)));
    float b = sfNoiseLayer(c.xy, w.xy, sfScramble(uint(c.z + 1)));
    return mix(a, b, w.z);
}

// ---------------------------------------------------------------------------
// Vertex stage
// ---------------------------------------------------------------------------

struct SfVertexResult
{
    vec4 clip;      // clip-space position
    vec4 flowPos;   // xyz position in the flow-aligned frame, in body radii; w trail fraction
    vec4 shade;     // x glow  y wash  z layer coordinate  w share of the volume glow removed
                    //   (sheath: 1 on the skin layer; wake: the column coming up behind the
                    //   body, and dimming for a camera inside the tube)
    vec3 normal;    // shading normal (mesh frame)
    vec3 toCam;     // vector to the camera (mesh frame)
    float outline;  // sheath: the facing below which a shell is dark (its outline
                    //   spread); wake: -1, no outline fade
};

// Orthonormal frame across the flow. It is the minimal rotation carrying
// SF_FRAME_A onto the flow direction, applied to SF_FRAME_B, so it turns
// smoothly with the flow everywhere except at flow == -SF_FRAME_A (an oblique
// direction no vehicle axis lines up with). The CPU uses the same construction
// (SkyFawkes.Geometry.FlowFrame) to describe the wake cross-section.
void sfFlowFrame(vec3 flow, out vec3 e1, out vec3 e2)
{
    float k = dot(flow, SF_FRAME_B) / max(1.0 + dot(flow, SF_FRAME_A), 1.0e-4);
    e1 = normalize(SF_FRAME_B - (SF_FRAME_A + flow) * k);
    e2 = cross(flow, e1);
}

// Baked non-local flow exposure, stored as an ambient cube: one value per signed
// mesh axis saying how open the vertex is toward a flow arriving from that axis.
float sfExposure(vec3 upstream, vec3 expPos, vec3 expNeg)
{
    vec3 sq = upstream * upstream;
    vec3 pick = step(vec3(0.0), upstream);
    return dot(sq, mix(expNeg, expPos, pick));
}

SfVertexResult sfPlasmaVertex(vec3 position, vec3 normal, vec4 expPos, vec4 expNeg, float layerIndex)
{
    SfVertexResult r;

    vec3 flow = uFlowTrail.xyz;
    vec3 upstream = -flow;
    float radius = max(uBody.x, 1.0e-3);
    float layers = sfTuneLayers();
    float time = sfSlowClock();

    // Layer 0 is the skin (hull incandescence + boundary layer). The rest fan
    // out from a tight hot core (s -> 0) to a loose cool envelope (s -> 1).
    float skin = 1.0 - step(0.5, layerIndex);
    float s = clamp((layerIndex - 0.5) / max(layers - 1.0, 1.0), 0.0, 1.0);

    float facing = dot(normal, upstream);
    float open = sfExposure(upstream, expPos.xyz, expNeg.xyz);
    float windward = max(facing, 0.0);
    // Heating follows local inclination and is concentrated on tight radii:
    // noses and leading edges run hotter than flat acreage.
    float heat = pow(windward, 0.8) * open * mix(SF_HEAT_BLUNT, SF_HEAT_SHARP, expPos.w);

    // How far the surface has turned away from the flow: 0 up to the shoulder,
    // 1 where it faces downstream. The shock layer ends over that range; what
    // leaves the body from there on is drawn by the streamers.
    float lee = (1.0 - smoothstep(-0.55, 0.12, facing)) * (1.0 - skin);

    // Flow-aligned frame.
    vec3 e1;
    vec3 e2;
    sfFlowFrame(flow, e1, e2);

    vec3 rel = position;
    vec2 lane = vec2(dot(rel, e1), dot(rel, e2)) / radius;

    // Hot gas spilling off the nose washes down the flanks and cools as it goes.
    float fromNose = max(dot(rel, flow) + uBody.y, 0.0) / radius;
    float wash = exp(-0.45 * fromNose) * open;

    // Shock layer: stand the surface off along its normal; the skin layer hugs
    // the hull.
    float seed = sfTuneSeed() + layerIndex * 3.0;
    float standoff = uBody.z * mix(0.3, 1.25, s);
    // Tight radii carry a thin shock layer; a slow undulation keeps stacked
    // shells from reading as parallel offsets. The sharpness is the one
    // averaged over the neighbours: the vertex's own jumps from vertex to
    // vertex and would give each shell a saw-toothed outline.
    uint shape = uint(clamp(expNeg.w, 0.0, 1.0) * 255.0 + 0.5);
    float shellSharpness = float(shape >> 4u) * (1.0 / 15.0);
    float ripple = sfNoise3(position * (2.2 / radius) + vec3(seed * 1.7, time * 0.6, seed));
    standoff *= mix(1.0, 0.4, shellSharpness) * mix(0.6, 1.4, ripple);
    standoff = mix(standoff, min(SF_SKIN_LIFT, SF_SKIN_LIFT_SHARE * radius) + 0.06 * uBody.z, skin);
    float lift = standoff * (1.0 - 0.75 * lee) * mix(1.0, 1.4, 1.0 - windward);

    vec3 world = rel + normal * lift;

    // Streamline coordinate: distance from the stagnation region, measured
    // outward across the windward face and then downstream.
    vec3 lifted = world - flow * dot(world, flow);
    float sigma = (dot(world, flow) + length(lifted)) / radius;

    r.clip = uModelToClip * vec4(world, 1.0);
    r.flowPos = vec4(lane, sigma, lee);
    r.shade = vec4(SF_FLOOR_GLOW + heat, wash, s, skin);
    r.normal = normal;
    r.toCam = uCamPhase.xyz - world;
    r.outline = float(shape & 15u) * (1.0 / 15.0);
    return r;
}

// ---------------------------------------------------------------------------
// Wake vertex stage
// ---------------------------------------------------------------------------

// The wake column is generated from the vertex index alone: SF_WAKE_SEGMENTS
// streamlines around the flow axis, each a strip of SF_WAKE_RINGS quads. Every
// streamline has its own length, so the column ends in ragged wisps, and each
// instance is one of several nested tubes (tight bright core to wide dim
// envelope). Two numberings: sfWakeLatticeVertex takes the lattice point
// (SF_WAKE_POINT_COUNT of them, drawn with an index buffer), sfWakeVertex the
// corner of a triangle list of SF_WAKE_VERTEX_COUNT vertices without one.
// Column width in major radii at a distance x (major radii) behind the wake
// station: the flow closes to a neck, then spreads slowly.
float sfWakeWidth(float x)
{
    return mix(0.95, SF_WAKE_NECK, smoothstep(0.0, SF_WAKE_NECK_AT, x)) + 0.045 * max(x - SF_WAKE_NECK_AT, 0.0);
}

// The share of its streamline at which ring `row` (0..SF_WAKE_RINGS) sits.
float sfWakeSpan(float row)
{
    return pow(row / float(SF_WAKE_RINGS), SF_WAKE_CROWD);
}

// How far streamline `line` (0..SF_WAKE_SEGMENTS-1) of tube `layerIndex`
// reaches, as a share of the tube's length: tongues of several streamlines
// lick out and fall back a few times a second.
float sfWakeReach(int line, float layerIndex)
{
    float angle = float(line) * (6.2831853 / float(SF_WAKE_SEGMENTS));
    vec2 around = vec2(cos(angle), sin(angle));
    float seed = sfTuneSeed() + layerIndex * 3.0 + 40.0;
    float time = sfSlowClock();
    float rag = sfNoise3(vec3(around * SF_WAKE_TONGUES + seed, time * 2.4));
    float flicker = sfNoise3(vec3(around * (0.8 * SF_WAKE_TONGUES), time * 4.0 + seed));
    return mix(1.0 - sfTuneRagged(), 1.0, rag) * mix(0.7, 1.1, flicker);
}

// One point of the lattice: streamline `line` of tube `layerIndex`, which
// reaches `reach` of the tube's length (sfWakeReach), at ring `row`.
struct SfWakePoint
{
    vec3 world;     // mesh frame, m
    vec3 across;    // its part across the flow
    float along;    // and along it
    float x;        // distance behind where the streamline leaves the body, major semi-axes
    vec2 around;    // unit direction of the streamline around the column
    float span;     // share of its whole streamline, 0 at the body .. 1 at the
                    // tip; a trail cut short ends before 1 (sfTuneKept)
};

SfWakePoint sfWakePoint(int line, float row, float layerIndex, float reach)
{
    SfWakePoint p;

    float angle = float(line) * (6.2831853 / float(SF_WAKE_SEGMENTS));
    vec3 flow = uFlowTrail.xyz;
    float major = max(uBody.x, 1.0e-3);
    float minor = max(uBody.y, 1.0e-3);
    float shells = max(sfTuneLayers() - 1.0, 1.0);
    float s = clamp((layerIndex + 0.5) / shells, 0.0, 1.0);
    float time = sfSlowClock();
    float kept = sfTuneKept();

    vec3 e1;
    vec3 e2;
    sfFlowFrame(flow, e1, e2);
    float ca = cos(uBody.z);
    float sa = sin(uBody.z);
    vec3 axisMajor = e1 * ca + e2 * sa;
    vec3 axisMinor = e2 * ca - e1 * sa;

    float seed = sfTuneSeed() + layerIndex * 3.0 + 40.0;
    vec2 around = vec2(cos(angle), sin(angle));
    // The rings cover the streamline as it is drawn.
    float drawn = reach * sfWakeSpan(row);
    float run = sfTrailLength() * mix(0.35, 1.0, pow(s, 1.3)) * drawn;
    // The point's share of its whole streamline, and of a streamline of full
    // length: its real distance behind the body over the length of the whole
    // tube. A trail cut short stops before either reaches 1.
    float span = sfWakeSpan(row) * kept;
    float share = drawn * kept;
    float tube = mix(0.6, 1.35, s);
    // Every streamline starts where the body ends for it.
    float root = sfWakeWidth(0.0) * tube;
    vec2 outline = around * vec2(major, minor);
    float along = sfWakeStation(outline * root, outline * min(root, 0.95), major) + run;

    // Width: a little inside the body's outline where the flow separates, a
    // neck about a diameter downstream where it closes in, then a slow spread.
    float x = run / major;
    float width = sfWakeWidth(x) * tube;
    // The column's shape is a matter of where a point is, not of which
    // streamline brought it there: the bulges and the whip below are read at
    // the point's real distance behind the body, counted in rings of a
    // streamline of full length. So a tongue that licks out lights more of the
    // column without dragging its bulges along, and the bulges are as long as
    // the lattice is fine there: short near the body, long down the tail.
    float at = pow(share, 1.0 / SF_WAKE_CROWD) * float(SF_WAKE_RINGS);
    // The tube bulges and pinches so it never reads as a clean surface; the
    // bulges stream down it.
    float wobble = sfNoise3(vec3(around * SF_WAKE_LOBES + seed, at * SF_WAKE_BULGE - time * 3.0));
    width *= mix(1.0, 0.55 + 0.9 * wobble, smoothstep(0.0, 1.5, x));

    // The tail whips: a wave that runs down the column.
    vec2 sway = vec2(
        sfNoise3(vec3(seed, at * SF_WAKE_WHIP - time * 1.3, 1.5)) - 0.5,
        sfNoise3(vec3(seed, at * SF_WAKE_WHIP - time * 1.3, 7.5)) - 0.5);
    vec3 across = axisMajor * (around.x * major * width) + axisMinor * (around.y * minor * width);
    across += (e1 * sway.x + e2 * sway.y) * (major * 0.6 * share * share);

    p.world = across + flow * along;
    p.across = across;
    p.along = along;
    p.x = x;
    p.around = around;
    p.span = span;
    return p;
}

// The lattice point of streamline `line` (0..SF_WAKE_SEGMENTS-1) at ring `row`
// (0..SF_WAKE_RINGS) of tube `layerIndex`.
SfVertexResult sfWakePointVertex(int line, int row, float layerIndex)
{
    SfVertexResult r;

    vec3 flow = uFlowTrail.xyz;
    float major = max(uBody.x, 1.0e-3);
    float minor = max(uBody.y, 1.0e-3);
    float shells = max(sfTuneLayers() - 1.0, 1.0);
    float s = clamp((layerIndex + 0.5) / shells, 0.0, 1.0);

    vec3 e1;
    vec3 e2;
    sfFlowFrame(flow, e1, e2);
    float ca = cos(uBody.z);
    float sa = sin(uBody.z);
    vec3 axisMajor = e1 * ca + e2 * sa;
    vec3 axisMinor = e2 * ca - e1 * sa;

    float reach = sfWakeReach(line, layerIndex);
    SfWakePoint here = sfWakePoint(line, float(row), layerIndex, reach);
    float span = here.span;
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
    nextLine -= (nextLine / SF_WAKE_SEGMENTS) * SF_WAKE_SEGMENTS;
    int lastLine = line + SF_WAKE_SEGMENTS - 1;
    lastLine -= (lastLine / SF_WAKE_SEGMENTS) * SF_WAKE_SEGMENTS;
    float rowUp = float(min(row + 1, SF_WAKE_RINGS));
    float rowDown = float(max(row - 1, 0));
    float reachNext = sfWakeReach(nextLine, layerIndex);
    float reachLast = sfWakeReach(lastLine, layerIndex);
    vec3 atNext = sfWakePoint(nextLine, float(row), layerIndex, reachNext).world;
    vec3 atLast = sfWakePoint(lastLine, float(row), layerIndex, reachLast).world;
    vec3 atUp = sfWakePoint(line, rowUp, layerIndex, reach).world;
    vec3 atDown = sfWakePoint(line, rowDown, layerIndex, reach).world;
    // Across both neighbours each way: where two facets meet at a ridge this
    // is their mean, which is what lets a ridge on the outline fade.
    vec3 toNextLine = atNext - atLast;
    vec3 toOtherRow = atUp - atDown;
    vec3 clean = normalize(axisMajor * (around.x * minor) + axisMinor * (around.y * major));
    vec3 own = cross(toNextLine, toOtherRow);
    float ownLength = length(own);
    own = ownLength > 1.0e-9 ? own / ownLength : clean;
    own *= dot(own, clean) < 0.0 ? -1.0 : 1.0;

    // Brightness coordinate along the streamline: rises quickly behind the
    // body and tails off slowly (see the trail term of the fragment stage).
    float lee = pow(span, SF_WAKE_LEE);

    r.clip = uModelToClip * vec4(world, 1.0);
    r.flowPos = vec4(vec2(dot(across, e1), dot(across, e2)) / major, (along + length(across)) / major, lee);
    // A camera sitting inside this tube looks along its wall, which would fill
    // the view with glow: dim the tube so the vehicle ahead stays readable.
    // From the cabin of the vehicle itself (sfFromInside) that glow is what the
    // windows show, and nothing is dimmed.
    float tube = mix(0.6, 1.35, s);
    float tubeLength = max(sfTrailLength() * mix(0.35, 1.0, pow(s, 1.3)), 1.0e-3);
    float camAlong = dot(uCamPhase.xyz, flow);
    vec3 camAcross = uCamPhase.xyz - flow * camAlong;
    vec2 camPlace = vec2(dot(camAcross, axisMajor), dot(camAcross, axisMinor));
    float camRun = camAlong - sfWakeStation(camPlace, camPlace, major);
    float camX = camRun / major;
    float camWidth = max(sfWakeWidth(max(camX, 0.0)) * tube, 1.0e-3);
    float camRadius = length(camPlace / vec2(major, minor)) / camWidth;
    float inside = sfFromInside() ? 0.0 : (1.0 - smoothstep(0.8, 1.7, camRadius)) * smoothstep(-1.0, 0.5, camX)
        * (1.0 - smoothstep(0.85, 1.15, camRun / tubeLength));
    float comeUp = smoothstep(0.0, mix(SF_WAKE_RISE_INNER, SF_WAKE_RISE_OUTER, s), x);
    // The chord below runs out at the outline of a straight tube seen from the
    // side. This tube flares, sways and folds, and far down the wake the camera
    // looks along it, so its real outline lies elsewhere and would show as an
    // edge: fade toward that outline too.
    vec3 toEye = uCamPhase.xyz - world;
    vec3 eye = toEye / max(length(toEye), 1.0e-6);
    float eyeAlong = dot(eye, flow);
    float eyeAcross = sqrt(max(1.0 - eyeAlong * eyeAlong, 0.0));
    // The mean normal fades a smooth outline, but where the tube folds
    // sharply the lattice's own outline runs through points whose mean normal
    // still faces the camera, and the glow would stop there at a hard edge.
    // The outline of the lattice is exactly the set of edges between a
    // triangle that faces the camera and one that does not, so a point that
    // touches both kinds is on it: such a point is dark, and the glow fades to
    // nothing along every outline however sharp the fold. The six triangles
    // that meet at a point, in order around it (a quad is cut from its corner
    // (1,0) to (0,1), so two of them reach the diagonal neighbours):
    vec3 spokes[7] = vec3[7](
        atNext - world,
        atUp - world,
        sfWakePoint(lastLine, rowUp, layerIndex, reachLast).world - world,
        atLast - world,
        atDown - world,
        sfWakePoint(nextLine, rowDown, layerIndex, reachNext).world - world,
        atNext - world);
    float least = 1.0;
    float most = -1.0;
    for (int k = 0; k < 6; k++)
    {
        vec3 facet = cross(spokes[k], spokes[k + 1]);
        float area = length(facet);
        // At the first and the last ring some of the six do not exist.
        if (area > 1.0e-9)
        {
            float facing = dot(facet, eye) / area;
            least = min(least, facing);
            most = max(most, facing);
        }
    }
    // All toward the camera, all away from it (the far wall of the tube), or
    // some of each: zero in the last case, and continuous into it.
    float square = least > most ? 1.0 : max(max(least, -most), 0.0);
    float edge = clamp(square / SF_WAKE_EDGE, 0.0, 1.0);
    float limb = smoothstep(SF_WAKE_LIMB_GONE, SF_WAKE_LIMB, abs(dot(own, eye)) / max(eyeAcross, 0.05)) * edge;
    r.shade = vec4(0.0, 0.0, s, 1.0 - (1.0 - 0.8 * inside) * comeUp * limb);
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
    vec2 roundNormal = vec2(dot(clean, axisMajor) * major, dot(clean, axisMinor) * minor);
    vec2 roundView = vec2(dot(viewAcross, axisMajor) / major, dot(viewAcross, axisMinor) / minor);
    float chord = abs(dot(roundNormal, roundView)) / max(length(roundNormal) * length(roundView), 1.0e-9);
    chord = min(chord * SF_WAKE_CHORD_GAIN, 1.0);
    vec3 viewDir = viewLength > 1.0e-6 ? viewAcross / viewLength : clean;
    r.normal = viewLength > 1.0e-6 ? viewDir * chord + cross(flow, viewDir) * sqrt(max(1.0 - chord * chord, 0.0)) : clean;
    r.toCam = toCam;
    r.outline = -1.0;
    return r;
}

// Lattice point `pointIndex` (0..SF_WAKE_POINT_COUNT-1): ring by ring, the
// streamlines of one ring in order. The index buffer that makes the triangles
// of it is PlasmaPushBuilder.WakeLatticeIndices.
SfVertexResult sfWakeLatticeVertex(int pointIndex, float layerIndex)
{
    int row = pointIndex / SF_WAKE_SEGMENTS;
    return sfWakePointVertex(pointIndex - row * SF_WAKE_SEGMENTS, row, layerIndex);
}

// Corner `vertexIndex` (0..SF_WAKE_VERTEX_COUNT-1) of the same lattice as a
// triangle list without an index buffer: six corners to a quad, which costs
// six times the work for the same picture. The look-dev harness draws this
// way.
SfVertexResult sfWakeVertex(int vertexIndex, float layerIndex)
{
    int quad = vertexIndex / 6;
    int corner = vertexIndex - quad * 6;
    int ring = quad / SF_WAKE_SEGMENTS;
    int segment = quad - ring * SF_WAKE_SEGMENTS;
    // Two triangles per quad: (0,0) (1,0) (0,1) and (0,1) (1,0) (1,1).
    int du = (corner == 1 || corner == 4 || corner == 5) ? 1 : 0;
    int dv = (corner == 2 || corner == 3 || corner == 5) ? 1 : 0;
    int line = segment + du;
    line -= (line / SF_WAKE_SEGMENTS) * SF_WAKE_SEGMENTS;
    return sfWakePointVertex(line, ring + dv, layerIndex);
}

// ---------------------------------------------------------------------------
// Fragment stage
// ---------------------------------------------------------------------------

// Returns additive radiance (rgb); alpha is unused.
vec4 sfPlasmaFragment(vec4 flowPos, vec4 shade, vec3 normal, vec3 toCam, float outlineSpread)
{
    // What arrives here can lie far outside what the vertex stage wrote: a
    // multisampled pixel that a sliver of a triangle only partly covers may be
    // shaded at its centre, outside the triangle, and a sliver seen edge-on
    // turns that small step into a huge one. One such pixel at thousands of
    // times the intended brightness blooms into a flash that lasts a frame.
    // The entry stage asks for centroid sampling; this is the second fence.
    float glow = clamp(shade.x, 0.0, SF_FLOOR_GLOW + SF_HEAT_SHARP);
    float heat = max(glow - SF_FLOOR_GLOW, 0.0);
    float wash = clamp(shade.y, 0.0, 1.0);
    float lee = clamp(flowPos.w, 0.0, 1.0);
    float s = clamp(shade.z, 0.0, 1.0);
    float skin = clamp(shade.w, 0.0, 1.0);
    // Where nothing is added. Below, the plasma is multiplied by 1 - skin and
    // every term of it by 1 - lee or by the trail's fade, which is 0 at lee 1;
    // the skin's glow is multiplied by skin and every term of it by heat. So
    // this is exactly what the rest would return, without its three noise
    // lookups: for the skin layer over every surface the flow does not heat
    // (the whole lee side), for a shell over a surface turned right away from
    // the flow, and for the wake column where its outline fade is complete.
    if ((skin == 1.0 || lee == 1.0) && (skin == 0.0 || heat == 0.0))
    {
        return vec4(0.0, 0.0, 0.0, 1.0);
    }
    float layers = sfTuneLayers();
    vec3 shockColor = sfUnpackColor(uPacked.x);
    vec3 wakeTint = sfUnpackColor(uPacked.y);
    vec3 hullColor = sfUnpackColor(uPacked.z);

    vec3 n = normalize(normal);
    vec3 v = normalize(toCam);
    float ndv = abs(dot(n, v));
    float rim = 1.0 - ndv;

    // Streak lanes are fixed in angle around the flow axis and scroll along the
    // streamline coordinate, so they radiate from the stagnation region and
    // then run straight down the wake.
    // The gas streams by at many body radii a second. Inner shells run faster
    // than outer ones, so the pattern shears and never repeats as a whole.
    float scroll = sfPhase() * mix(1.25, 0.75, s);
    float axisDist = length(flowPos.xy);
    vec2 dir = flowPos.xy / max(axisDist, 0.12);
    float sigma = flowPos.z;
    // A slow billow bends the lanes so they never read as ruled lines.
    float billow = sfNoise3(vec3(flowPos.xy * 1.3 + s * 5.0, sigma * 0.4 - scroll * 0.4));
    vec2 laneDir = dir + (billow - 0.5) * 0.45;
    float broad = sfNoise3(vec3(laneDir * 2.6 + s * 17.0, sigma * 0.22 - scroll * 0.22));
    float fine = sfNoise3(vec3(laneDir * 5.5 + s * 41.0, sigma * 0.4 - scroll * 0.4));
    // Surges: whole tongues of brighter and dimmer gas racing down the flow.
    float surge = clamp((billow - 0.5) * 2.4 + 0.5, 0.0, 1.0);
    // Only the wake column's vertices carry no floor glow.
    float wakeDraw = 1.0 - step(0.5 * SF_FLOOR_GLOW, glow);
    // Soft wisps with dark gaps between them rather than even strands.
    float lanes = smoothstep(0.22, 0.78, broad);
    float filament = 1.0 - abs(2.0 * fine - 1.0);
    filament *= filament;
    // The stagnation region is a smooth cap; streaks develop away from it.
    float developed = smoothstep(0.05, 0.55, axisDist + lee);
    float contrast = sfTuneContrast() * mix(0.35, 1.0, developed);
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
    // Limb-brightened like a thin radiating shell, but dissolving at the
    // silhouette so stacked shells read as a soft volume instead of outlines.
    // Inner layers keep a crisper shock front; outer layers are the soft halo.
    // The silhouette is where the mesh's outline runs (SF_SHELL_RAMP_INNER).
    // Measured from the spread, the facing covers a narrower range of the
    // shell, which on a curved surface takes about spread squared of its
    // light; the division puts that back.
    float outline = clamp(outlineSpread, -1.0, 0.95);
    float facing = outline < 0.0 ? ndv : clamp((ndv - outline) / (1.0 - outline), 0.0, 1.0);
    float limb = 1.0 - facing;
    float ramp = outline < 0.0 ? 1.0 : smoothstep(0.0, mix(SF_SHELL_RAMP_INNER, SF_SHELL_RAMP_OUTER, s), facing);
    float kept = 1.0 / (1.0 - max(outline, 0.0) * max(outline, 0.0));
    float edge = pow(facing, mix(0.25, 0.9, s)) * ramp;
    float shell = (0.25 + 1.7 * limb * limb) * edge * kept;
    // Wake: centre-brightened column that dims toward each streak tip, or
    // toward the place where the trail-length setting cuts it short.
    float fade = sfTrailDim(lee, pow(sfTuneKept(), SF_WAKE_LEE));
    // Seen from the side the column dissolves at its silhouette; seen along the
    // flow the line of sight runs through more glowing gas, so it brightens.
    float axial = dot(v, uFlowTrail.xyz);
    float sinAxis = sqrt(max(1.0 - axial * axial, 0.0));
    float side = min(ndv / max(sinAxis, 0.05), 1.0);
    // Toward the outline the glow runs out smoothly, not on a straight ramp
    // that ends in a visible line.
    side = side * side * (3.0 - 2.0 * side);
    // Only the wake column gets the boost; the sheath's short streamers would
    // turn into a glare of rays.
    float column = side * (0.45 + 0.75 * side) / mix(1.0, max(sinAxis, 0.55), wakeDraw);
    // Wake column: hot where the gas leaves the body, then an exponential
    // decay, so the trail keeps a gradient (white root, coloured body, faint
    // tail) even when its radiance is far above what the display can show.
    // The sheath has no trail: what leaves the body is the streamers'.
    float trailWake = 0.3 * (1.0 - exp(-20.0 * lee)) * exp(-2.5 * lee) * fade;
    // The root of the wake burns steadily; the surges build up downstream.
    float trail = wakeDraw * trailWake * fray * mix(1.0, mix(0.45, 1.6, surge), smoothstep(0.02, 0.3, lee));
    // Gas right in front of a camera sitting in or beside the wake would fill
    // the view: let it thin out near the eye, over a few body radii. Not from
    // the vehicle's own cabin (sfFromInside), whose windows it fills.
    float reference = max(uBody.x, 1.0e-3);
    if (!sfFromInside())
    {
        trail *= smoothstep(0.3 * reference, 4.0 * reference, length(toCam));
    }

    float core = mix(1.6, 0.55, s);
    // The wake leaves the body at the shock-layer colour and relaxes to its own.
    float relax = smoothstep(0.0, 0.55, lee + 0.25 * s);
    float wakeLuma = dot(wakeTint, SF_LUMA);
    vec3 wakeColor = mix(shockColor * (wakeLuma / max(dot(shockColor, SF_LUMA), 1.0e-6)), wakeTint, relax);
    // Cooling gas deepens in colour: toward the tips the wake keeps its hue
    // and gains saturation, so it is whitest where it is brightest.
    vec3 cooled = wakeTint * wakeTint;
    cooled *= wakeLuma / max(dot(cooled, SF_LUMA), 1.0e-6);
    wakeColor = mix(wakeColor, cooled, 0.6 * smoothstep(0.12, 0.7, lee));
    vec3 plasma = shockColor * (body * shell) + wakeColor * (trail * column);
    plasma *= streak * core * (1.0 - skin) / max(layers - 1.0, 1.0);

    // Skin layer: incandescent hull plus a thin boundary-layer film.
    vec3 hull = hullColor * (heat * heat);
    vec3 film = shockColor * (heat * (0.25 + 0.75 * rim) * 0.5 * streak);
    vec3 skinColor = (hull + film) * skin;

    // The scene target is an unsigned packed-float format: keep the result
    // finite, non-negative and inside its range.
    vec3 radiance = clamp(plasma + skinColor, vec3(0.0), vec3(SF_MAX_RADIANCE));
    // A comparison with NaN is false, so this also rejects undefined results.
    if (!(radiance.r + radiance.g + radiance.b <= 3.0 * SF_MAX_RADIANCE))
    {
        radiance = vec3(0.0);
    }
    return vec4(radiance, 1.0);
}

#endif
