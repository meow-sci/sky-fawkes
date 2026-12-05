// Sky Fawkes - debris streaks ("sparks").
//
// Bits of ablator and insulation breaking off the hot windward surfaces and streaming away as short bright streaks
// that die out within a fraction of a second. Stateless: nothing is simulated on the CPU. Every spark is one
// instance of a camera-facing quad whose path is a pure function of the animation phase and a few integer hashes.
//
// Portable GLSL, under the same rules as PlasmaCore.glsl (explicit float literals, no implicit int/float
// conversions, no stage built-ins, no layout qualifiers). The including file declares the push-constant parameters
// (see PlasmaCore.glsl) before including this file. The spark draw uses them as:
//
//   uModelToClip   mesh frame -> clip space
//   uCamPhase      xyz camera position (mesh frame, m); w animation phase, the only clock here (one unit is one
//                  body radius of streak travel)
//   uFlowTrail     xyz downstream flow direction (unit); w the spark-length setting, 0..10: how far back along
//                  its path a spark's tail reaches, over SF_SPARK_BLUR (1 is the calibrated look)
//   uBody          x reference (body) radius R (m)   y size of one pixel at clip w = 1 (m)
//                  z shock standoff (m)              w spark rate 0..10: a life happens with a chance of this
//                                                      times the square of the emitter's heating, capped at 1
//   uPacked        x shock-layer radiance (the hot head)   y wake radiance (the tail), both already scaled by the
//                  spark-brightness setting   z the spark-size setting, 0..10, as the bits of a float (1 is the
//                  calibrated width)   w tuning bits (the seed)
//
// Draw SF_SPARK_VERTEX_COUNT vertices per instance, one instance per emitter. The four vertex attributes are the
// sheath's, bound at instance rate: each instance reads one emitter, a copy of a hull vertex appended after the
// mesh's own vertices. The instance index (which includes the draw's firstInstance) is used only as a random seed.
//
// Each instance is a slot with its own period and offset. Every period a new life starts; it happens only if a
// random number is below the spark rate times the square of the local heating of the emitter, so sparks leave
// windward, exposed and sharp places. A living spark starts at the emitter, lifted by the shock standoff, is caught by the flow and
// swept downstream while it drifts out across the flow, flaring up and then dying away within a fraction of a
// second. It is drawn as a comet: a white-hot head with a short ember-coloured tail, longer the faster it goes.
// On some lives two smaller pieces leave the same place at the same moment in other directions: a shower. A few
// emitters are streams: they shed several times a second, three pieces at a time.

#extension GL_GOOGLE_include_directive : require

#ifndef SKY_FAWKES_PLASMA_SPARKS
#define SKY_FAWKES_PLASMA_SPARKS

#include "PlasmaCore.glsl"

// Streaks per emitter: the spark itself and two shower companions, each a quad of two triangles.
const int SF_SPARK_QUADS = 3;
// Vertices per instance: SF_SPARK_QUADS * 6 (PlasmaPushBuilder.SparkVertexCount).
const int SF_SPARK_VERTEX_COUNT = 18;

// Set to 1 to draw every emitter as a steady dot where it sits on the hull (to check the emitters).
#define SF_SPARK_SHOW_EMITTERS 0

// Heating of an emitter, as the sheath's vertex stage computes it (sfPlasmaVertex).
const float SF_SPARK_HEAT_EXPONENT = 0.8;   // pow(windward cosine, this)
const float SF_SPARK_HEAT_BLUNT = 0.55;     // factor at sharpness 0 ...
const float SF_SPARK_HEAT_SHARP = 1.75;     // ... and at sharpness 1
const float SF_SPARK_HEAT_FULL = 0.8;       // heating from which an emitter sheds at the full spark rate; below it
                                            // the chance falls with the square, so sparks come off leading edges
                                            // and noses far more than off flat faces

// Clock, in phase units. The phase advances at the streaming speed, some 50 to 100 units a second.
const float SF_SPARK_PERIOD_MIN = 90.0;     // a slot starts a new life every 90..300 units (roughly 1.2 to 3.8 s)
const float SF_SPARK_PERIOD_MAX = 300.0;
const float SF_SPARK_LIFE_MIN = 45.0;       // a spark lives 45..180 units (roughly 0.6 to 2.3 s), never past its period
const float SF_SPARK_LIFE_MAX = 180.0;
// Streams: a few emitters shed in quick succession, three pieces at a time, each gone before the next leaves.
const float SF_SPARK_STREAM_SHARE = 0.08;   // share of the emitters
const float SF_SPARK_STREAM_PERIOD = 0.3;   // their period relative to the others

// Path; lengths in body radii.
const float SF_SPARK_SPEED_MIN = 0.12;      // final speed downstream, in streaming speeds (radii per phase unit)
const float SF_SPARK_SPEED_MAX = 0.48;
const float SF_SPARK_ACCEL_TIME = 12.0;     // travel = speed * t^2 / (t + this): from rest toward the final speed
const float SF_SPARK_SPREAD_MIN = 0.15;     // final drift across the flow
const float SF_SPARK_SPREAD_MAX = 1.3;
const float SF_SPARK_SPREAD_TIME = 40.0;    // drift = spread * (1 - exp(-t / this))
const float SF_SPARK_SIDEWAYS = 0.45;       // random sideways part of the drift direction (0: straight out)

// Showers: on some lives two smaller, shorter-lived pieces leave with the spark.
const float SF_SPARK_SHOWER = 0.3;          // share of lives that are showers
const float SF_SPARK_PIECE_SIZE = 0.6;      // size of a companion piece relative to a spark
const float SF_SPARK_PIECE_LIFE = 0.6;      // and its lifetime

// Streak.
const float SF_SPARK_BLUR = 3.0;            // the tail is where the spark was this many phase units ago
const float SF_SPARK_MIN_LENGTH = 0.07;     // radii
const float SF_SPARK_WIDTH = 0.012;         // half-width in radii at size 1
const float SF_SPARK_MIN_PIXELS = 1.2;      // and never less than this many pixels, so a far spark stays a clean line
const float SF_SPARK_SIZE_MIN = 0.5;
const float SF_SPARK_SIZE_MAX = 2.0;
const float SF_SPARK_NEAR_FADE = 1.5;       // radii: sparks closer to the camera than this fade out ...
const float SF_SPARK_NEAR_GONE = 0.3;       // ... and are gone at this many radii
const float SF_SPARK_MAX_SETTING = 10.0;    // the spark-length and spark-size settings are 0..this

// Brightness.
const float SF_SPARK_FADE_IN = 0.03;        // share of the life spent flaring up
const float SF_SPARK_FLICKER_DEPTH = 0.5;   // a tumbling bit: brightness swings between 1 - depth and 1
const float SF_SPARK_FLICKER_MIN = 0.1;     // flicker frequency, cycles per phase unit (roughly 8 to 25 a second)
const float SF_SPARK_FLICKER_MAX = 0.32;

// Colour and shape of the comet.
const float SF_SPARK_GAIN = 7.0;            // radiance of the head over the luminance of the wake colour
const float SF_SPARK_HEAD_WHITE = 0.8;      // the hot head: shock colour pushed this far toward white
const float SF_SPARK_ACROSS_FALLOFF = 4.0;  // exp(-this * across^2)
const float SF_SPARK_TAIL_EXPONENT = 1.6;   // along^this: brightest at the head, fading toward the tail end
const float SF_SPARK_TAIL_WIDTH = 0.35;     // width of the tail end relative to the head
const float SF_SPARK_HEAD_AT = 0.86;        // the head is brightest here (0 tail end .. 1 front) and rounded off ahead

// Hash salts.
const uint SF_SPARK_SLOT_SALT = 0x9e3779b9u;
const uint SF_SPARK_CLOCK_SALT = 0x27d4eb2du;
const uint SF_SPARK_LIFE_SALT = 0x85ebca6bu;
const uint SF_SPARK_DRAW_SALT = 0x68e31da4u;
const uint SF_SPARK_PIECE_SALT = 0x7feb352du;

// Geometry guards.
const float SF_SPARK_TAU = 6.2831853;
const float SF_SPARK_MIN_RADIUS = 1.0e-3;   // m, as PlasmaPushBuilder floors the reference radius
const float SF_SPARK_EPSILON = 1.0e-6;      // shortest direction that is normalised as it is
const vec4 SF_SPARK_CLIPPED = vec4(0.0, 0.0, 2.0, 1.0); // outside the clip volume for either depth convention

struct SfSparkResult
{
    vec4 clip;   // clip-space position
    vec4 spark;  // x across the streak -1..1, y along it 0 (tail)..1 (head), z brightness, w heat: 1 when the
                 // spark breaks off, cooling to 0 when it dies
};

// Hash of a spark slot (instance index) and the vehicle's seed: fixes the slot's period and offset.
uint sfSparkSlot(uint instanceIndex, uint seed)
{
    return sfScramble(sfScramble(instanceIndex * SF_SPARK_SLOT_SALT + seed) + SF_SPARK_CLOCK_SALT);
}

// Hash of one life: (instance index, cycle, seed).
uint sfSparkLife(uint instanceIndex, uint cycle, uint seed)
{
    return sfScramble(sfScramble(sfScramble(instanceIndex) + cycle * SF_SPARK_LIFE_SALT) + seed);
}

// The k-th random number in [0,1) drawn from a hash.
float sfSparkRandom(uint h, uint k)
{
    return sfUnit(sfScramble(h + k * SF_SPARK_DRAW_SALT));
}

// Local heating of the emitter, as in sfPlasmaVertex: inclination to the flow, baked exposure, sharpness.
float sfSparkHeat(vec3 normal, vec3 flow, vec4 expPos, vec4 expNeg)
{
    vec3 upstream = -flow;
    float windward = max(dot(normal, upstream), 0.0);
    float heat = pow(windward, SF_SPARK_HEAT_EXPONENT) * sfExposure(upstream, expPos.xyz, expNeg.xyz)
        * mix(SF_SPARK_HEAT_BLUNT, SF_SPARK_HEAT_SHARP, expPos.w);
    return clamp(heat, 0.0, 1.0);
}

// The spark-length and spark-size settings (1: the calibrated look), held to their range: a value that is not a
// finite number gives 1.
float sfSparkSetting(float value)
{
    return value >= 0.0 && value <= SF_SPARK_MAX_SETTING ? value : (value > SF_SPARK_MAX_SETTING ? SF_SPARK_MAX_SETTING : (value < 0.0 ? 0.0 : 1.0));
}
float sfSparkLengthSetting() { return sfSparkSetting(uFlowTrail.w); }
float sfSparkSizeSetting()   { return sfSparkSetting(uintBitsToFloat(uPacked.z)); }

// Where a spark is t phase units after it broke off (mesh frame, m).
vec3 sfSparkPath(vec3 start, vec3 flow, vec3 drift, float radius, float speed, float spread, float t)
{
    float travel = radius * speed * t * t / (t + SF_SPARK_ACCEL_TIME);
    float away = radius * spread * (1.0 - exp(-t / SF_SPARK_SPREAD_TIME));
    return start + flow * travel + drift * away;
}

// One corner (vertexIndex 0..SF_SPARK_VERTEX_COUNT-1) of the streaks of one emitter (instanceIndex). A streak that
// is not alive puts every corner on one point outside the clip volume, so it draws nothing.
SfSparkResult sfSparkVertex(vec3 position, vec3 normal, vec4 expPos, vec4 expNeg, int vertexIndex, int instanceIndex)
{
    SfSparkResult r;
    r.clip = SF_SPARK_CLIPPED;
    r.spark = vec4(0.0);

    float radius = max(uBody.x, SF_SPARK_MIN_RADIUS);
    vec3 flow = uFlowTrail.xyz;
    uint slotIndex = uint(instanceIndex);
    uint seed = uint(sfTuneSeed());
    int index = vertexIndex - (vertexIndex / SF_SPARK_VERTEX_COUNT) * SF_SPARK_VERTEX_COUNT;
    int quad = index / 6;
    int corner = index - quad * 6;

    // The slot's clock.
    uint slot = sfSparkSlot(slotIndex, seed);
    float stream = step(sfSparkRandom(slot, 2u), SF_SPARK_STREAM_SHARE);
    float period = mix(SF_SPARK_PERIOD_MIN, SF_SPARK_PERIOD_MAX, sfSparkRandom(slot, 0u))
        * mix(1.0, SF_SPARK_STREAM_PERIOD, stream);
    float cycles = max(uCamPhase.w, 0.0) / period + sfSparkRandom(slot, 1u);
    float cycle = floor(cycles);
    float age = (cycles - cycle) * period;

    // This life: does it happen? Only the hottest places, leading edges and noses, shed at the full rate.
    uint life = sfSparkLife(slotIndex, uint(cycle), seed);
    float heat = sfSparkHeat(normal, flow, expPos, expNeg);
    float shed = min(heat / SF_SPARK_HEAT_FULL, 1.0);
    float chance = uBody.w * shed * shed;
    // The spark itself, or a smaller companion piece when this life is a shower.
    uint piece = life;
    float scale = 1.0;
    float lasting = 1.0;
    if (quad > 0)
    {
        chance *= max(step(sfSparkRandom(life, 8u), SF_SPARK_SHOWER), stream);
        piece = sfScramble(life + uint(quad) * SF_SPARK_PIECE_SALT);
        scale = SF_SPARK_PIECE_SIZE;
        lasting = SF_SPARK_PIECE_LIFE;
    }
    float lifetime = mix(SF_SPARK_LIFE_MIN, SF_SPARK_LIFE_MAX, sfSparkRandom(piece, 1u)) * lasting;
    lifetime = min(lifetime, 0.95 * period);
#if SF_SPARK_SHOW_EMITTERS
    chance = 1.0 - step(0.5, float(quad));
    age = 0.0;
    lifetime = 1.0;
#endif
    float a = age / lifetime;
    if (!(sfSparkRandom(life, 0u) < chance) || a > 1.0)
    {
        return r;
    }

    float speed = mix(SF_SPARK_SPEED_MIN, SF_SPARK_SPEED_MAX, sfSparkRandom(piece, 2u));
    float spread = mix(SF_SPARK_SPREAD_MIN, SF_SPARK_SPREAD_MAX, sfSparkRandom(piece, 3u));
    float size = mix(SF_SPARK_SIZE_MIN, SF_SPARK_SIZE_MAX, sfSparkRandom(piece, 4u)) * scale;
    float angle = SF_SPARK_TAU * sfSparkRandom(piece, 5u);
    float flickerRate = mix(SF_SPARK_FLICKER_MIN, SF_SPARK_FLICKER_MAX, sfSparkRandom(piece, 6u));
    float flickerOffset = sfSparkRandom(piece, 7u);

    // Drift across the flow: straight out from the surface plus a random sideways part, which also picks a
    // direction where the surface faces the flow head-on.
    vec3 e1;
    vec3 e2;
    sfFlowFrame(flow, e1, e2);
    vec3 drift = normal - flow * dot(normal, flow) + (e1 * cos(angle) + e2 * sin(angle)) * SF_SPARK_SIDEWAYS;
    drift /= max(length(drift), SF_SPARK_EPSILON);

    // Head where the spark is now, tail where it was a moment ago (the spark-length setting sets how long ago).
    float lengthSetting = sfSparkLengthSetting();
    vec3 start = position + normal * uBody.z;
    vec3 head = sfSparkPath(start, flow, drift, radius, speed, spread, age);
    vec3 tail = sfSparkPath(start, flow, drift, radius, speed, spread, max(age - SF_SPARK_BLUR * lengthSetting, 0.0));
    vec3 axis = head - tail;
    float streak = length(axis);
    vec3 dir = streak > SF_SPARK_EPSILON ? axis / streak : flow;

    // A ribbon facing the camera; seen end-on, any direction across the streak will do. It is never thinner than
    // a pixel or so, and then no shorter than it is wide. The spark-size setting scales its width, the spark-length
    // setting the shortest it is drawn.
    vec3 toCamera = uCamPhase.xyz - head;
    float camDistance = length(toCamera);
    vec3 side = cross(dir, toCamera);
    float sideLength = length(side);
    vec3 helper = abs(dir.x) < 0.9 ? vec3(1.0, 0.0, 0.0) : vec3(0.0, 1.0, 0.0);
    side = sideLength > SF_SPARK_EPSILON * max(camDistance, SF_SPARK_MIN_RADIUS) ? side / sideLength
        : normalize(cross(dir, helper));
    float pixel = max((uModelToClip * vec4(head, 1.0)).w, 0.0) * max(uBody.y, 0.0);
    float halfWidth = max(SF_SPARK_WIDTH * size * sfSparkSizeSetting() * radius, SF_SPARK_MIN_PIXELS * pixel);
    tail = head - dir * max(streak, max(SF_SPARK_MIN_LENGTH * lengthSetting * radius, 3.0 * halfWidth));

    // Two triangles: (0,0) (1,0) (0,1) and (0,1) (1,0) (1,1) in (across, along).
    int du = (corner == 1 || corner == 4 || corner == 5) ? 1 : 0;
    int dv = (corner == 2 || corner == 3 || corner == 5) ? 1 : 0;
    float across = float(du) * 2.0 - 1.0;
    float along = float(dv);
    vec3 world = mix(tail, head, along) + side * (across * halfWidth);

    // Flares up, then dies away; a tumbling bit flickers.
    float fade = 1.0 - a;
    float flicker = 1.0 - SF_SPARK_FLICKER_DEPTH * (0.5 + 0.5 * sin(SF_SPARK_TAU * (age * flickerRate + flickerOffset)));
    float brightness = fade * mix(fade, 1.0, 0.5) * smoothstep(0.0, SF_SPARK_FADE_IN, a) * size * flicker;
#if SF_SPARK_SHOW_EMITTERS
    brightness = 1.0;
#endif
    // A spark passing right by the camera would sweep a bright bar across the view.
    brightness *= smoothstep(SF_SPARK_NEAR_GONE * radius, SF_SPARK_NEAR_FADE * radius, camDistance);

    r.clip = uModelToClip * vec4(world, 1.0);
    r.spark = vec4(across, along, brightness, sqrt(fade));
    return r;
}

// Additive radiance of a spark (rgb; alpha unused): a comet. The head is rounded, white-hot (the shock colour
// pushed toward white) and as wide as the streak; the tail narrows and fades behind it in the ember colour, a more
// saturated wake colour, which an ageing spark takes on as a whole.
vec4 sfSparkFragment(vec4 spark)
{
    float along = clamp(spark.y, 0.0, 1.0);
    // Kept in range against interpolation overshoot (see sfPlasmaFragment).
    float brightness = clamp(spark.z, 0.0, SF_SPARK_SIZE_MAX);
    float heat = clamp(spark.w, 0.0, 1.0);

    vec3 shockColor = sfUnpackColor(uPacked.x);
    vec3 wakeTint = sfUnpackColor(uPacked.y);
    // Both ends at the luminance of the wake colour, so the gain sets how far the sparks stand out from the wake.
    float level = dot(wakeTint, SF_LUMA);
    vec3 hot = shockColor * (level / max(dot(shockColor, SF_LUMA), SF_SPARK_EPSILON));
    hot = mix(hot, vec3(level), SF_SPARK_HEAD_WHITE);
    vec3 ember = wakeTint * wakeTint;
    ember *= level / max(dot(ember, SF_LUMA), SF_SPARK_EPSILON);
    float toHead = along * along;
    vec3 color = mix(ember, hot, heat * toHead);

    float across = spark.x / mix(SF_SPARK_TAIL_WIDTH, 1.0, along);
    float profile = exp(-SF_SPARK_ACROSS_FALLOFF * across * across)
        * pow(along / SF_SPARK_HEAD_AT, SF_SPARK_TAIL_EXPONENT) * smoothstep(1.0, SF_SPARK_HEAD_AT, along);

    // The scene target is an unsigned packed-float format: keep the result finite, non-negative and inside its
    // range (as sfPlasmaFragment does).
    vec3 radiance = clamp(color * (SF_SPARK_GAIN * brightness * profile), vec3(0.0), vec3(SF_MAX_RADIANCE));
    // A comparison with NaN is false, so this also rejects undefined results.
    if (!(radiance.r + radiance.g + radiance.b <= 3.0 * SF_MAX_RADIANCE))
    {
        radiance = vec3(0.0);
    }
    return vec4(radiance, 1.0);
}

#endif
