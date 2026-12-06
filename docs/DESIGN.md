# Sky Fawkes design

Sky Fawkes draws atmospheric-entry plasma for Kitten Space Agency (KSA) vessels: a glowing shock layer, streaks
spilling off the hull, a long ragged wake and a hot hull, all driven by the atmosphere the vessel is actually
flying through. Its mod id is `sky-fawkes`, which is the name in the manifest, in file and folder names and in
the rest of this document; its assembly and namespace are `SkyFawkes`, and its commands on the test bridge start
with `skyfawkes.`.

This document is the specification the code follows. Background research, with sources, is in `docs/research/`:

| File | Covers |
| --- | --- |
| `research/mod-structure.md` | Project scaffold, StarMap loader contract, hooks, settings and UI conventions, check tooling |
| `research/rendering.md` | KSA render passes, injecting draws, shaders, pipelines, mesh upload, lights |
| `research/aero-mesh.md` | The game's aero mesh: data, access, threading, frames |
| `research/atmosphere-data.md` | Atmosphere and mixture data, per-vehicle flight state, equilibrium gas tables |
| `research/entry-physics.md` | Heating, shock-layer state, visibility, colour by composition |

What real entries look like, measured from two recordings (how fast the glow changes, the debris streaks, the
colours), with stills, is in `docs/reference/reentry-footage.md`. The motion of the effect and the debris streaks
were set against it (2, 4.4).

Target: KSA build 2026.11.25.5949, StarMap.API 0.5.4, Lib.Harmony 2.4.2, .NET 10.

## 1. Rules

- Performance matters more than accuracy. Per vehicle and frame the CPU does a few dozen floating-point
  operations plus one loop over the plasma mesh vertices; the GPU does four small instanced draws.
- Everything is original work: code, shaders and assets are written for this mod.
- Code under `src/Core/` is plain .NET (BCL and `System.Numerics` only). It must never reference `KSA`,
  `Brutal.*`, `StarMap` or `HarmonyLib`, because the check project links it without the game.
- Hooks are Harmony prefixes and postfixes only, never transpilers. Every hook body is wrapped in `try`/`catch`;
  an exception must never reach the game loop. The first GPU-path failure latches the effect off and is logged
  once.
- What has been run inside the game, and what has not, is in section 9. Anything that can only be confirmed
  there and has not been stays listed as open.

## 2. What is drawn

Four additive draws per glowing vehicle per view, all recorded after the game's translucency pass into the
scene HDR target (before the game's MSAA resolve, bloom and tone mapping), depth-tested against the scene without
writing depth. The main view from inside a vehicle (IVA) is recorded earlier, just before the window glass (3).

**Sheath.** The vehicle's aero mesh, prepared once per mesh (section 5.1), drawn instanced once per layer. The
vertex shader does all the shaping:

- Layer 0 is the *skin*: it hugs the hull, 10 cm above the aero mesh (3 % of the body radius where that is
  less), and carries hull incandescence plus a thin boundary-layer film.
- Layers 1..N-1 are *shells*, from a tight bright one to a loose dim one, pushed out along the smooth normal by
  the shock standoff. They are the shock layer and end at the shoulder, where the surface turns away from the
  flow. The first versions also drew the sheltered side's vertices downstream to make the near wake; those
  stretched triangles were the sheets and spikes seen on angled and sprawling craft (9.1) and are gone. What
  leaves the hull is the streamers' (below).
- A shell stands off less over tight radii, by a sharpness averaged over each vertex's neighbours three times
  (`ShellShape.Sharpness`): the vertex's own sharpness jumps from one vertex to the next on a mesh of uneven
  panels, and shells pushed out by it had saw-toothed outlines, a tooth at every other vertex, longer the thicker
  the shock layer.
- A shell fades out at its outline. It is shaded by its smooth vertex normals, but its outline on screen runs
  along edges of the mesh, through vertices whose normals can be well short of edge-on: on the launcher's
  panels, the facing (the cosine between normal and view) there was up to a half instead of 0, so every shell
  ended in a hard line at most of its brightness and the stack read as separate layers. Each vertex carries its
  *outline spread*, the sine of half the largest angle between its normal and a neighbour's
  (`ShellShape.Spread`), the most the facing can be where the outline passes; the fragment stage measures the
  facing from the spread up, so that each shell's limb lies just inside its outline and its brightness reaches
  nothing on it, comes up over the first 0.2 (inner shells) to 0.05 (outer) of that range, and is divided by
  one minus the spread squared, about what the narrower range takes from a curved surface's light.
- Heating per vertex is local inclination to the flow, times the baked flow exposure (parts shadowed from the
  airflow by other parts do not glow), times a sharpness term (noses and leading edges run hotter).

**Wake.** Two draws: the *streamers*, which are the gas leaving the hull's own surfaces (below), and the *column*,
which is the trail they merge into. The column is a lattice generated in the vertex shader from the vertex index
(no vertex buffers), 32 streamlines around by 48 rings along, drawn instanced once per nested tube. The vertex
index is the lattice point (1568 of them) and one index buffer, shared by every wake draw, makes the 9216 triangle
corners of them (`PlasmaPushBuilder.WakeLatticeIndices`), so a point is worked out once and not once for each of
the six corners that meet at it. Its cross-section is the hull's outline seen along the
flow, approximated by an ellipse; it starts where the hull ends for each streamline (below), necks in about a
diameter behind it (to 0.55 of the body's width, `SF_WAKE_NECK`), then spreads slowly and frays into wisps of different lengths. This is the part that reads as
a falling star from a distance.

The column has no rim and no hard sides:

- It comes up from nothing over 0.9 (innermost tube) to 2.2 (outermost) major semi-axes behind where it starts. A
  column lit from its first ring on shows that ring as an edge wherever the body does not fill the ellipse, which
  is nearly always once a hull flies at an angle. What is next to the hull is drawn by the streamers.
- Across its width its brightness follows the chord through it, 1.5 times the chord's share of the diameter and
  at most 1: full over the middle, a soft fall over the outer quarter. For an elliptical column the chord is the
  cosine between the view and the surface normal after both are taken to the frame in which the ellipse is a
  circle. With the plain cosine the broad side of a flat column (a long hull flying broadside, seen from above)
  stayed bright up to a straight edge one lattice segment wide.
- It also fades toward its real outline. The chord runs out at the outline of a straight tube seen from the
  side; this tube flares, sways and bulges, and far down the wake the camera looks along it, so its outline lies
  elsewhere. Each vertex takes the lattice's own normal from its neighbours on both sides, around and along, and
  fades as the cosine between that and the line of sight, over the sine between the line of sight and the flow,
  falls from 0.45 to 0.1, where nothing is left. The fade does not wait for 0: the outline of a lattice runs along
  its edges, whose points still face the eye by up to half the turn between two streamlines, and a fade that ended
  at 0 left up to a third of the glow on that edge.
- A point on the lattice's own outline is dark, whatever its normal says. That normal is a mean, and where the
  tube folds sharply the outline runs through points whose mean still faces the camera by 20 degrees: the glow
  stopped there at a hard edge, stepped at the `low` profile and a straight line with multisampling (9.1). The
  outline of a lattice is exactly its edges between a triangle that faces the camera and one that does not, so
  each point looks at the six triangles that meet at it (two of them reach its diagonal neighbours, since a quad
  is cut from corner to corner): if they do not all face the same way the point is on the outline and gets no
  glow, and otherwise it comes up to its own brightness as the least square-on of them reaches a cosine of 0.08
  to the view. The glow therefore fades to nothing along every outline however sharp the fold, and a sheet seen
  edge-on, which used to show as a thin dashed line, draws nothing. Seven points of the lattice are worked out
  for each vertex instead of five.
- The trail-length setting stretches the column above 1 and cuts it short below 1. Brightness along a streamline
  is a matter of the share of the streamline covered (white-hot near the body, then an exponential decay to the
  tip), and the fade-in behind the body is a matter of distance, so a column simply drawn at half its length
  would have its bright part squeezed toward the body and into that fade-in: on a craft whose streamlines start
  along a deep slant it lost most of its glow (9.1). So below 1 the length drawn is the setting's share of the
  length at 1, and brightness, colour, bulges, sway and fraying are laid out over the length at 1, of which the
  rings cover the first part: what remains is what the whole column shows there. A cut column must still end
  in nothing, so the dimming toward the tip, `1 - lee`, becomes `1 - lee - (1 - end)·(lee/end)^4`, with `end` the
  value of `lee` at the cut: zero at the cut, and up to half-way to it less than 0.06 below the whole column's
  (`sfTrailDim`; it is `1 - lee` when nothing is cut). The streamers are cut the same way. The share cut off
  travels in the tuning bits (2.2) in steps of 1/255, the length drawn in `uFlowTrail.w` exactly, so the end of
  the trail moves smoothly with the setting.
- Toward any outline the fragment stage lets the glow run out smoothly (a smoothstep of the cosine), not on a
  straight ramp that ends in a visible line.
- Everything that shapes it is noise read at the lattice's points, and the lattice is several points to a noise
  cell both ways: about seven bulges around the column (4.6 streamlines each), tongues of four streamlines that
  reach further than their neighbours, and along the column a bulge every 4.5 rings and a whip every 7. With a
  width or a length of its own for every streamline the tube was creased from end to end, and a crease that lies
  on the outline is a hard edge that no fade can soften: one facet faces the camera and the next does not. With
  20 rings the bulges were as long as the rings were apart: they came out as flat panels with straight edges
  metres long, which changed shape from one frame to the next as they streamed past the points (9.1).
- Its shape is a matter of where a point is, not of which streamline brought it there. The bulges and the whip
  are read at the point's real distance behind the body, counted in rings of a streamline of full length, so a
  tongue that licks out lights more of the column without dragging its bulges along. Counting in rings rather
  than metres makes the bulges as long as the lattice is fine: short next to the body, long down the tail. The
  fine wisps at the tips are the fragment stage's.

The sheath and the wake share a fragment stage: streak noise that runs along streamlines, limb-brightened shells
that dissolve at the silhouette, and a wake that relaxes from the shock-layer colour to its own. Three
view-dependent rules keep the wake readable from the chase camera, which usually sits in or near it:

- seen along the flow the column brightens (longer path through glowing gas), by at most 1.8 times;
- a tube that contains the camera is dimmed to a fifth, so the vehicle ahead is not washed out;
- wake gas within four body radii of the camera thins out, instead of filling the view with a few large bright
  polygons.

The last two, and the streamers' fade near the camera, are for a camera outside the vehicle. From the vehicle's own
cabin (the main view in IVA, 3) the camera sits inside its own wake tube and within a body radius of everything,
so they would leave the windows almost black; there the vehicle's wake and streamers are drawn without them (the
length in `uFlowTrail.w` is then negative, 2.2) and the window fills with the moving glow of the gas beside it.

Along its length the wake is hottest where the gas leaves the body and then decays exponentially, so it keeps a
gradient (white root, coloured body, faint tail) even when its radiance is far above what the display can show.
Toward its tips the wake keeps its hue and gains saturation, so it is whitest where it is brightest.

*Where the wake starts.* Flying along its axis a hull ends at its base, and the wake starts on the plane across the
flow at the *wake station*: the most downstream vertex among those near the outline of the wake's ellipse. A vertex
outside 0.9 of the ellipse counts in full and one inside 0.54 of it not at all; between the two it counts as if it
lay upstream by a share of the body's length, so that a part swinging out toward the outline as the craft turns
takes the station with it gradually. Flying at an angle the same hull has its sheltered side on a slant, and a wake
that started on one plane across the flow would hang off the downstream tip with empty space between it and the
rest of the hull. So the footprint also measures that slant: the least-squares plane through every surface that
faces downstream, each weighted by its area, by how squarely it faces downstream and by how open it is in that
direction (pulled slightly toward level, so a body with no width in a direction has no slope in it; slope at most
4). The wake starts upstream of that plane by the spread of those surfaces about it. On a plain hull the spread is
small and the start lies on the sheltered side. On a craft whose sheltered side is not one surface (a station's
booms and modules) it is metres, and the start lies in the hollow between the parts, which then stand in the wake
instead of in front of a gap. Both the plane and the spread are sums over the whole mesh, so they follow a turning
craft steadily. An earlier version fitted the plane to the rearmost vertex of each cell of an 8 x 8 grid and
touched it against the vertices outside 0.9 of the ellipse; one vertex changing cells or crossing that line moved
the start of the station's wake by 36 m between 40 and 41 degrees of pitch. Each
streamline of the wake starts on the plane at its own place across the flow, and never behind the wake station;
the outer tubes, which are wider than the body, carry the slant on past the outline. A body flying along an axis
of symmetry measures a slope of zero and gets the flat start. A streamline never starts upstream of the plane's
height at the outline it belongs to, so the slant cannot carry the wider tubes forward past the hull. The column
is still one for the whole craft.

*Gathering.* Behind a hull the flow closes in on the axis, and the streamers (below) are drawn together as the
column is. Around a craft made of far-flung parts that would pull each part's wake toward the middle, so the
*gathering strength* falls from 1 to 0 as the craft's frontal area falls below about half of its bounding ellipse
(wake scale 0.7 down to 0.45). Those streamers trail straight back.

**Streamers.** Wherever a surface faces downstream with nothing standing behind it, the gas that has come round
the body leaves it and trails away. Each streamer is one soft ribbon, eight quads long, rooted at a point of the
hull's own surface (a *root*, 2.3), running downstream from there and turned to face the camera. Because the roots
lie on the surface, the near wake starts on the hull whatever its shape and attitude, with no plane, rim or
outline to fit, and every part of a craft made of many parts trails its own. The draw is instanced once per root
and reads it through the sheath's vertex stream bound at instance rate, as the sparks read their emitters.

- *What sheds.* A root sheds in proportion to the cosine between its surface (the flat normal of the triangle it
  lies on) and the downstream direction, from a cosine of 0.04 on, times the baked flow exposure asked for the
  downstream direction, which says whether the way out is clear. Every root stands for the same area of hull, and
  the gas leaving that area is as wide as the area looks from downstream, so a slanted side, which has more roots
  under each square metre of wake, sheds less from each: the wake behind a hull is as bright at an angle as
  end-on. A root shedding less than 2 % draws nothing (its corners collapse outside the clip volume).
- *Walls.* Gas that streams along a surface does not leave it there; it leaves where the surface ends. A capsule
  entering heat shield first has a side wall leaning 20 degrees away from the flow for 3.5 m, and the rule above
  alone started a short streamer at every root along it: from the side the wake was a row of bright fans, each
  starting afresh behind the last, where the gas from the shield's shoulder should stream past in one piece. So a
  root on a *wall* (a surface whose cosine to the downstream direction is above 0.04 and below 0.5 to 0.8) sheds
  only where the hull stops carrying on beside it: within half a spacing of the wall's trailing end it sheds as
  before, a spacing or more up the wall it sheds nothing. A base (a cosine of 0.8 or more) always sheds. The rule
  is baked into the root's own six openness values (2.3), one for a flow along each of the mesh's axes each way,
  and the streamer stage blends them by the fourth power of the downstream direction's components
  (`sfStreamerClear`; the sheath blends its exposure by the squares). The sharper blend is for the wall: it is
  shut along itself and open across, and with the squares a capsule 30 degrees off the flow had a quarter of
  its side's streamers back. With the fourth power it has a tenth, half at 45 degrees and nine tenths at 60. For
  a flow along an axis, or halfway between two, the two blends are the same.
- *Shape.* Most streamers are short and a few run the whole length (4.4); tongues of neighbours lick out and fall
  back together. The ribbon is 0.55 root half-widths wide where it leaves and 2.1 at its tip, wanders by up to
  2.6, and its quads crowd toward the root. Behind a compact hull it closes in on the flow axis exactly as the
  column does (the same width function, scaled by the gathering strength), so the two merge; a root more
  than 1.4 to 2.8 major semi-axes from the axis trails straight back.
- *Width.* The half-width at the root is 0.9 times the root spacing on the hull, so neighbours overlap into a
  continuous sheet with streaks in it. A view that draws fewer of the roots (section 6) widens them by the square
  root of the ratio.
- *Brightness.* Thin gas glows in proportion to its depth, and a streamer stands for a column about as deep as it
  is wide. Its radiance is the wake radiance times its root half-width over a quarter of the craft's width across
  the flow (the geometric mean of the column's semi-axes), within 0.35 to 2.5, times a gain of 0.11. So a hull
  with many narrow streamers and one with few wide ones trail equally bright wakes, and a 60 m craft is not
  brighter than a 6 m one. Along its length a streamer comes up over its first fifth (the hull's own glow is the
  sheath's), then decays as `exp(-3t)·(1-t)`; looking along the flow it brightens by up to 1.8 times, and it fades
  out within 1.2 major semi-axes of the camera.
- *Colour and motion.* The column's: the shock-layer colour at the wake's luminance where it leaves, relaxing to
  the wake colour and deepening as it cools; filaments that stream along it at the phase rate, each streamer at
  its own speed, and fraying into wisps toward the tip.
- *Where the noise is worked out.* The fragment stage reads three noise patterns, and they were most of what the
  whole effect cost: 42 integer hashes for every pixel a ribbon covers, and ribbons lie many deep. Two of the
  three (the broad pattern and the billow) are fixed across a streamer and stream along it: two of their three
  coordinates are the root's, the same for every pixel of the streamer. `sfNoise3` is a blend, along its third
  coordinate, of lattice layers each blended over the first two (`sfNoiseLayer`), so the vertex stage blends the
  layers each quad of a ribbon can reach, from the layer its near end lies in, and hands them to the fragment
  stage as `flat` varyings; a pixel only blends the two layers it lies between. All six corners of a quad work
  out the same tables, so it does not matter which corner a triangle takes its flat values from. The longest
  quad, the last, is 0.19 of the streamer, and five layers of the broad pattern and seven of the billow cover a
  quad of a streamer up to 70 and 65 major semi-axes long; the longest streamers are 57, at a trail-length
  setting of 10. (Tables taken from the root instead covered 13 semi-axes, and a long trail's far end worked its
  noise out in full.) The third pattern varies across the ribbon, but
  its third coordinate is the streamer's own number, so the vertex stage hashes its two layers and a pixel does
  the rest (`sfNoiseBetween`). A pixel past the tables works its noise out in full, as before. Twelve hashes a
  pixel are left of the 42. The values are the same function of the same numbers; what can differ is the last
  bit of a sum (9.1 has the count of pixels this moves).

Every number is a named constant at the top of `PlasmaStreamers.glsl`, except the width, length and brightness
rules, which are in `LookTuning` and `PlasmaPushBuilder`, and the wall rule's, which are in `StreamerRoots`.

**Motion.** Everything that moves is a function of one clock, the *phase*: body radii of gas travel, which the
CPU advances at the scroll rate (4.4) at the speed the simulation runs (`AnimationClock`): slower than real time
in slow motion, faster under time warp up to ten times real time, held at ten times for any faster warp, and
stopped while the simulation is paused. The cap is where the motion stops reading as motion: at ten times the
sparks' flicker (8 to 25 cycles a second at 1x) is already faster than most frames. The recordings in
`docs/reference` show a smooth, steady glow at onset and, at full heating, detail that is new in every 30 fps
frame while the outline stays put. So nothing here drifts slowly:

- The streak noise of the fragment stage streams along the streamlines at the phase rate, tens of body radii a
  second once the glow is established. Inner shells run faster than outer ones (1.25 to 0.75 times), so the
  pattern shears and never repeats as a whole. Broad features (soft wisps with dark gaps between them) still read
  as streaming; fine ones change too fast to follow and flicker.
- Surges, tongues of brighter and dimmer gas, race down the wake. The root burns steadily; they build up
  downstream. The outer shells of the wake break into separate tongues well before its tip.
- The shape moves on the *gust clock*, 0.04 times the phase (about three units a second): streamlines of the
  wake and the streamers lick out and fall back several times a second, bulges run down the column, and the
  tail whips sideways as a wave travelling downstream.

Measured in the game (9.1) with the measure of `docs/reference` section G, the lit picture changes by 8 to 10 %
from one 30 fps frame to the next at 60 km and 7 km/s; the recordings give 6 % for a far wake and 16 to 23 % for
the glow right at a hull. The total brightness is deliberately steadier than in the recordings (about 2 %
against 5 to 15 %): a large bright area flashing at random several times a second is unpleasant, and for some
people unsafe, on a screen. The violence is in the structure.

**Sparks.** Debris streaks: bits of ablator and insulation breaking off the hot leading edges and streaming
away. Nothing is simulated on the CPU; every spark is a pure function of the phase and a few integer hashes. The
draw is instanced once per emitter, eighteen vertices each: three camera-facing quads built from the vertex
index, the spark itself and two shower pieces. Each instance reads one *emitter*, a copy of a hull vertex
appended after the mesh's own vertices (2.3), through the sheath's vertex stream bound at instance rate. The
instance index is used only as a random seed. Above a debris setting of 1 there can be more slots than emitters:
the draw is then made again over the same emitters, up to four times in all, each copy with the vehicle's seed
plus 101 times its number (`PlasmaLookSolver.SparkCopySeed`), so the sparks of each copy are their own.

- Every instance is a slot with its own period (90 to 300 phase units, a second or more) and offset. Each period
  a new life starts. It happens only if a random number is below the spark rate (4.4) times the square of the
  emitter's heating (the sheath's inclination, exposure and sharpness term, full from 0.8), so sparks leave
  leading edges and noses far more than flat faces, and never the lee side. Slots whose emitter is not heated
  draw nothing. The rate is at most 1 at a debris setting of 1; above that it goes on rising with the setting, so
  less heated places shed as well.
- A spark lives 45 to 180 phase units (roughly 0.6 to 2.3 s). It starts at the emitter lifted by the standoff, is
  caught by the flow and swept downstream toward 0.12 to 0.48 times the streaming speed, and drifts out across
  the flow by up to 1.3 body radii. It flares up at once, flickers like a tumbling bit, and fades slowly, cooling
  from white to the ember colour.
- On three lives in ten two smaller, shorter-lived pieces leave the same place at the same moment in other
  directions: a shower. About one emitter in twelve is a *stream*: its period is 0.3 times as long and it always
  sheds three pieces.
- The streak runs from where the spark is to where it was 3 phase units earlier, so it is a dot when it leaves
  and stretches as it picks up speed. It is never thinner than about a pixel (the draw is given the size of a
  pixel) and fades out within 1.5 body radii of the camera. The spark-length setting scales those 3 phase units
  and the shortest streak (0 draws dots), and the spark-size setting its width; the spark-brightness setting
  scales both colours below (0 skips the draw).
- Its own fragment stage draws a comet: a rounded head as wide as the streak, the shock colour pushed most of the
  way to white, and a tail that narrows and fades in the ember colour (the wake colour, more saturated). Both are
  scaled to 7 times the luminance of the wake colour, so the head clips to white and blooms.

The lifetimes and speeds were set by eye in the game, longer and slower than the one to five frames a spark
lasts in the recordings: seen from a chase camera a spark that vanishes in a tenth of a second reads as a
flicker, not as something breaking away.

Every number is a named constant at the top of `PlasmaSparks.glsl`.

Of the push constants the sheath and wake fragment stage reads only the phase, the flow direction, `uBody.x` (a
body radius in both draws) and `uPacked`; the spark fragment stage reads only `uPacked`, the streamer fragment
stage the phase and `uPacked`.

### 2.1 Shader files

| File | Role |
| --- | --- |
| `Assets/Shaders/Content/SkyFawkes/PlasmaCore.glsl` | All shading logic, portable GLSL (also compiled as GLSL ES 3.00 by the look-dev harness) |
| `Assets/Shaders/Content/SkyFawkes/PlasmaParams.glsl` | The push-constant block |
| `Assets/Shaders/Plasma.vert` | Sheath vertex stage (`SkyFawkes_Plasma_Vert`) |
| `Assets/Shaders/PlasmaWake.vert` | Wake vertex stage (`SkyFawkes_PlasmaWake_Vert`) |
| `Assets/Shaders/Plasma.frag` | Fragment stage of the sheath and the wake (`SkyFawkes_Plasma_Frag`) |
| `Assets/Shaders/Content/SkyFawkes/PlasmaSparks.glsl` | Spark logic, in the same portable GLSL; includes `PlasmaCore.glsl` for its helpers. The look-dev harness does not draw sparks yet |
| `Assets/Shaders/PlasmaSparks.vert` | Spark vertex stage (`SkyFawkes_PlasmaSparks_Vert`) |
| `Assets/Shaders/PlasmaSparks.frag` | Spark fragment stage (`SkyFawkes_PlasmaSparks_Frag`) |
| `Assets/Shaders/Content/SkyFawkes/PlasmaStreamers.glsl` | Streamer logic, likewise; the look-dev harness does not draw streamers either |
| `Assets/Shaders/PlasmaStreamers.vert` | Streamer vertex stage (`SkyFawkes_PlasmaStreamers_Vert`) |
| `Assets/Shaders/PlasmaStreamers.frag` | Streamer fragment stage (`SkyFawkes_PlasmaStreamers_Frag`) |
| `Assets/sky-fawkes.xml` | Declares the seven shader assets |

KSA compiles them at boot (Vulkan 1.4, SPIR-V 1.6, optionally with `RAY_QUERIES_SUPPORTED` defined) and resolves
an include relative to the including file. Entry stages write `#include "Content/SkyFawkes/<file>"`; a shared
file includes a sibling by its bare name. Every file with an include needs
`#extension GL_GOOGLE_include_directive : require`.

### 2.2 Push constants (128 bytes, both stages, no descriptor sets)

`SkyFawkes.Gpu.PlasmaPush` in `src/Core/Gpu/` mirrors the GLSL block exactly.

| Offset | GLSL member | Content |
| --- | --- | --- |
| 0 | `mat4 uModelToClip` | Mesh frame to clip space (row-vector C# matrix uploaded as is) |
| 64 | `vec4 uCamPhase` | xyz camera position in the mesh frame (m); w animation phase |
| 80 | `vec4 uFlowTrail` | xyz unit downstream flow direction (mesh frame); w wake length as drawn (wake, m), length of the longest streamers as drawn (streamers, m), the spark-length setting (sparks, 0 to 10) or 0 (sheath). In the wake and streamer draws a negative w (at least 1e-6 below 0, `PlasmaPushBuilder.TrailLength`) says the camera sits inside this vehicle, and the length is its magnitude (`sfTrailLength`, `sfFromInside`; 2) |
| 96 | `vec4 uBody` | Sheath: reference (body) radius, front extent, shock standoff (m), 0. Wake: major and minor semi-axis of the wake column (m), major-axis angle (rad), wake station (m). Sparks: reference radius (m), size of one pixel at clip w = 1 (m), shock standoff (m), spark rate (0 to 10: the chance per emitter and period at a heating of 1, capped at 1 per emitter in the shader). Streamers: major semi-axis of the wake column (m), half-width of a streamer at its root (m), height of the root above the surface (0.3 half-widths, m), gathering strength (0 to 1) |
| 112 | `uvec4 uPacked` | Shock, wake and hull radiance as shared-exponent HDR colours; tuning bits. In the wake and streamer draws both radiances are scaled by the trail-brightness setting, in the streamer draw also by the streamers' thickness (2), and the hull's is 0. In the spark draw both are scaled by the spark-brightness setting, and the hull colour's place holds the spark-size setting (0 to 10) as the bits of a float. In the wake draw, which has no hull to light, the hull colour's place holds where the wake starts: bits 0-9 and 10-19 the slope along the major and the minor axis (511 is level, one step 4/511), bits 20-31 how far upstream of the wake station the plane crosses the flow axis, in major semi-axes (one step 8/4095) |

- The **mesh frame** is the vehicle assembly frame translated so the plasma mesh's bounds centre is the origin.
- **Radiance** values are linear scene-referred RGB with the intensity folded in. `PlasmaPacking.PackRadiance`
  packs them (9-bit mantissas, shared 5-bit exponent).
- **Tuning bits**: 0-3 shell count + 1 (sheath: its layer count; wake: tubes + 1; sparks and streamers: 2, unused), 4-9
  raggedness, 10-15 streak contrast, 16-23 the share of the trail that the trail-length setting cuts off (steps of
  1/255; 0 at a setting of 1 or more), 24-31 seed. The sparks use the seed. A word of zeros but for the layer count
  is a trail of full length.
- The **phase** is the time integral of the scroll rate (4.4; body radii per second), wrapped at 32768 by the
  CPU (once in some minutes at full rate, once in some tens of seconds at ten times: every pattern jumps once,
  which the motion hides). It advances with real (player) time times the speed the simulation reaches, capped at
  10 (2, Motion; 5.2).
- Rarefaction is folded in by the CPU: it thickens the standoff and lowers the streak contrast.
- `PlasmaPushBuilder.Sheath/Wake/Sparks/Streamers` build the block from `PlasmaFrameParams` (per vehicle and
  frame) plus the per-view matrix, camera position, brightness factor, layer count (sheath and wake), pixel size
  (sparks) and root half-width (streamers).

### 2.3 Vertex format (sheath, sparks and streamers)

`SkyFawkes.Geometry.PlasmaVertex`, 32 bytes, one binding (per vertex for the sheath, per instance for the
sparks and the streamers):

| Location | Offset | Format | Content |
| --- | --- | --- | --- |
| 0 | 0 | `R32G32B32_SFLOAT` | Position, mesh frame (already relative to the mesh centre) |
| 1 | 12 | `R32G32B32_SFLOAT` | Smooth unit normal |
| 2 | 24 | `R8G8B8A8_UNORM` | Flow exposure toward +X, +Y, +Z; sharpness |
| 3 | 28 | `R8G8B8A8_UNORM` | Flow exposure toward -X, -Y, -Z; the shell shape (`ShellShape.Pack`): the averaged sharpness in the high four bits (nearest of 16 steps), the outline spread in the low four (rounded up) |

Indices are 32-bit. The wake draw has no vertex input, only an index buffer of its own, which the renderer makes
once (`PlasmaPushBuilder.WakeLatticeIndices`, 9216 indices over 1568 lattice points):
`DrawIndexed(PlasmaPushBuilder.WakeVertexCount, tubes, 0, 0, 0)`.

**Appended emitters.** `SparkEmitters.Append` adds up to 256 copies of hull vertices after the mesh's own vertices
in the same vertex buffer; no index refers to them, so the sheath never draws them. The plasma mesh records where
they start (the original vertex count) and how many there are. Choosing them:

- Each vertex weighs `(0.25 + sharpness) · (0.05 + mean of its six exposure bytes / 255) · sqrt(vertex area)`;
  a weight that is not finite or below zero counts as 0.
- With more vertices of positive weight than 256, weighted systematic sampling along the vertex order picks at
  `(k + 0.5) · W / 256` of the cumulative weight `W`; a vertex picked twice counts once. With fewer, every vertex
  of positive weight is an emitter. A mesh with no weight at all gets none.
- The chosen emitters are shuffled by an integer hash, so any first n of them are spread over the whole hull.
  The same mesh always gives the same emitters in the same order.

The spark draw binds the same buffer at instance rate and starts at the first emitter:
`Draw(PlasmaPushBuilder.SparkVertexCount, sparks, 0, firstInstance: emitterStart)`, where `sparks` is the smaller
of the quality's spark count and the emitter count. Spark k reads emitter `emitterStart + k`; `gl_InstanceIndex`
includes `firstInstance`, which only changes the random seed.

**Appended roots.** `StreamerRoots.Append` then adds the streamers' roots after the emitters, in the same format.
A root is a point of the surface, not a vertex, so a large flat panel carries as many per square metre as a
finely meshed curve:

- A triangle weighs its area times `min(1, 0.04 + openness)`, with openness the mean over its corners of their
  most open exposure direction: a surface buried between parts gets almost none.
- The count is the weighted area over 0.81 m² (a spacing of 0.9 m), kept within 64 to 384. Root k lies at
  `(k + 0.5) / count` of the cumulative weight, at a point inside that triangle chosen by an integer hash. The
  recorded *spacing* is the square root of the weighted area per root (1.2 m for the game's launcher, 4.0 m for a
  60 m craft at the 384 limit).
- A root's normal is the flat normal of its triangle, not a smooth vertex normal: whether a surface faces
  downstream is decided per face, so the wake leaves a flat base and not the rounded edge next to it. Its
  exposure bytes are blended from the triangle's corners.
- `StreamerRoots.ShutWalls` then shuts the roots on walls (section 2, *Walls*). For each root and each of the six
  directions along the mesh's axes, taken as downstream, with f the cosine between the root's normal and that
  direction: the surface is a wall by `smoothstep(0.04, 0.2, f) · (1 − smoothstep(0.5, 0.8, f))` (`WallFrom`,
  `WallFull`, `BaseFrom`, `BaseFull`; the first two are the streamer stage's own facing thresholds, and
  `tools/check_shaders.py` compares them), and the hull *carries on* by how far it reaches farther along the
  direction within one spacing to the side of the root (`BesideRadius`). Hull more than 4 spacings on
  (`CarriesOnMost`) is another part, not this wall, and is not counted. The root's exposure byte for the direction
  is multiplied by `1 − wall · smoothstep(0.5, 1, reach in spacings)` (`CarriesOnFrom`, `CarriesOnFull`): it is
  only ever lowered. The hull is sampled at its triangles' corners and, in a triangle with edges longer than half
  a spacing, inside it (at most 8 steps an edge). Only the roots' copies change; the mesh's vertices, which the
  sheath and the wake station read, keep their exposure. `skyfawkes.state` reports the roots changed as
  `streamers.walled`: 53 of the capsule's 64, and 306 of the launcher's 384, because the flanks of a round tank
  are walls for a flow across it. The pass added 17 ms to the launcher's bake (22 to 40 ms), 10 ms to
  `flexo-1i`'s and 25 ms to the station's.
- Shuffled by an integer hash like the emitters, so any first n are spread over the whole hull.

The streamer draw: `Draw(PlasmaPushBuilder.StreamerVertexCount, streamers, 0, firstInstance: rootStart)`, with
`rootStart` the emitter start plus the emitter count.

### 2.4 Radiance scale

The game renders linear HDR, applies a fixed exposure of 1.25 and a filmic curve that is nearly linear and clips
each channel at about 1.17 scene units; its bloom picks up pixels above luminance 3. So:

- 0.2 to 1.0 keeps its hue (sheath, wake);
- 1.2 to 3 clips toward white (stagnation region at peak heating);
- above 3 blooms.

`tools/preview` reproduces that display transform, so previews show what the game would show for the same
numbers.

## 3. Frame flow

All of this is on the main thread except the mesh bake.

1. **Frame hook** (`Program.OnFrameEditor(double)` postfix), outside command recording:
   1. `PlasmaRenderer.BeginFrame(mayDraw)`: clear the draw list, make sure pipelines exist for every visible view
      target. After a frame that submitted nothing that check is made in one frame of eight (6, *Pipelines*).
   2. Hand every mesh whose copy the GPU has finished to its effect and retire the mesh it replaces (5.1).
   3. For every vehicle in `Program.VehiclesInFrame`: sample the flight state (5.2), evaluate the entry model
      (section 4), update the vehicle's effect state (smoothing, wall temperature, phase), keep its plasma mesh
      current (5.1), and submit a draw item if anything is visible. That list is every vehicle of the star
      system, so the order of the tests is for the ones that will not glow: a vehicle that is not flown, has no
      effect and either touches the ground or is outside an atmosphere returns before anything is sampled, and
      one that is slow with a cold wall returns before the entry model.
   4. Collect finished mesh bakes and start their uploads.

   With nothing glowing the whole hook takes about 2 microseconds and allocates nothing (9.1); the scenario
   `hook-cost.json` holds it to that.
2. **Light hook** (`Program.UpdateRenderingResources(int)` prefix): optional point lights per glowing vehicle; from
   a vehicle's own cabin, lights at its windows instead (6, Lights).
3. **Draw hook** (`SuperMeshRenderSystem.RenderTranslucencyPass(IViewport viewport, CommandBuffer commandBuffer,
   bool useCustomRenderPass)` postfix), inside the frame's command buffer: for each view, cull and draw. In a
   frame with nothing submitted the light and draw hooks return at their first test.

   A view from inside a vehicle (`ViewportEx.RendersInterior()`: the main view in IVA) is drawn from a second
   site instead, a `PartModelGlass.Shared.WriteCommandsColor(CommandBuffer, IViewport, int)` prefix. The game
   calls that once a frame for the main view only (`Program.RenderGame`), after the atmosphere, clouds and
   exhausts and just before it draws the window glass, which writes depth and blends over the colour target.
   Drawn after the translucency pass, the plasma outside a window was rejected by the glass's depth; drawn before
   it, the plasma shows through the window, dimmed by the glass as the stars are. The prefix stamps the frame
   (`Program.FrameNumber`), and the postfix then leaves the main view alone, so no view is drawn twice
   (`skyfawkes.state`: `renderer.drawsBeforeGlassLastFrame` of `drawsLastFrame`). Every other main view keeps the
   postfix: seen from outside, the plasma lies in front of the vehicle's glass, which drawn after it would cover
   it. In the same interior view the wake of the vehicle the camera sits in (`camera.Following`) is drawn at one
   depth just beyond the vehicle (the distance from the camera to the plasma mesh's centre, plus 1.25 bound radii
   and 0.5 m): its draw matrix keeps clip x, y and w and sets clip z to that depth times w. The wake column runs
   through the afterbody, which from outside hides it; from the cabin the near part of the column lay in front of
   the far walls and was drawn over them. At the flattened depth it is drawn only where the scene lies beyond the
   vehicle, which from the cabin is through the windows, and never over the walls or the window frames. The
   wake's shaders read no depth (no `gl_FragCoord`). The sheath, streamers and sparks lie outside the hull and
   keep their depth, so they still cover the vehicle's own hull where a window shows it; switched off one at a
   time from the capsule's seat, none of them showed inside (9.1). Other vehicles in the same view are drawn as
   in any view. `PlasmaRenderer.InteriorViews = false` (a field, set through `reflect.set`, not a setting) draws
   interior views as before, for comparisons.
4. **Shutdown** (`Program.Dispose()` prefix): wait for the device to idle, destroy pipelines, layout and meshes.

### 3.1 In the game's profiler

The game has a profiler of its own (View > Profiler), and the mod has rows in it (`src/Rendering/GameProfiler.cs`),
so a player can see what the effect costs on their machine and settings beside everything else the game does. On
the main thread: `SkyFawkes.Frame` for the frame hook, a row of its own at the top of the frame; `SkyFawkes.Lights`
for the light hook, under the game's `UpdateRenderingResources`; `SkyFawkes.Draw` for the draw hook, under
`RecordCommandBuffer` (and `RecordSuperMeshTranslucencyPass` for the main view; directly under
`RecordCommandBuffer` from the glass prefix in IVA), added up over the views. On the
GPU: `Sky Fawkes Plasma`, from before the mod's barrier to after its pass, for every view that draws. The names
follow the game's: type and step on the main thread, words on the GPU.

- The rows are tags registered once at load (`Profiler.GetOrRegisterTag`). A zone is opened with
  `Profiler.MainThread.Begin`/`End` and, on the GPU, `Profiler.Gpu.Begin`/`End` around the plasma's commands (two
  timestamps, as the game's `TagRegion` writes). The game's profiler throws at the end of its frame when a zone is
  left open, so every zone is closed in a `finally`; a zone the profiler refuses switches the rows off for the
  session and says why in `skyfawkes.state`.
- The game records only while the Profiler window is open (`IsActive`). Before anything else a hook reads that
  flag, which the game itself reads many times a frame, just before; with the window closed nothing of the mod's
  rows is touched, no timestamp is written, and the hooks cost what they did without the rows (9.1).
- The bake runs on a worker of the mod's and is in no row: it is not frame time. The mod's GPU memory is in the
  game's `MeshBuffer` VRAM row with every other `SimpleVkMesh`.
- `skyfawkes.state` reports `gameProfiler`: whether the rows are registered, whether the main thread and the GPU
  are recorded, and for each row the last complete frame and the average over the frames the profiler keeps (about
  300), with the average of the whole frame beside it, read from the profiler's own frames. The scenario
  `game-profiler.json` opens the window, checks every row and closes it.

## 4. Entry model (`src/Core/Physics`, pure)

The physics comes from `research/entry-physics.md`; section numbers below refer to it. Its central point: plasma
visibility is not a heating threshold. It is set by the shock-layer temperature, the emitting column and the
composition, so a 3 km/s flight is hot but dark, and a gas giant stays dark until about 20 km/s.

### 4.1 Inputs

- **Free stream**: density, pressure, temperature, speed of sound, air-relative speed.
- **Atmosphere**: mixture id and components as (chemical formula, mole fraction). The ten species the game ships
  are N2, O2, Ar, CO2, SO2, H2O, CO, H2, He and CH4; the model also knows NH3, Ne, Kr and Xe, and has a fallback
  for anything else (molar mass from parsing the formula).
- **Shock gas**: an `IShockGas` giving the equilibrium post-shock temperature and density for a stagnation
  enthalpy and pressure, and the frozen enthalpy at a temperature. At runtime it wraps the game's own
  per-atmosphere equilibrium table (`AtmosphericMixture.ComputeEquilibriumState`, built by the developers with
  CEA and Saha solvers). `StaircaseShockGas` is the pure fallback (research section 3.1 and 3.2) used by checks,
  previews, and whenever the game call fails.
- **Body**: effective nose radius and body radius, from the plasma mesh footprint (5.1).

### 4.2 Per-atmosphere constants (built once per mixture, cached by id)

Mean molar mass, mass fractions, Sutton-Graves constant from the mixture rule `1/K² = Σ c_i/K_i²` (research 1.1,
with the Lennard-Jones and √M fallbacks), frozen `c_p`, collision diameter, the species' dissociation steps and
emission modes (research 3.1 and 5.4).

### 4.3 Per frame

1. Post-shock pressure `p_s = p + ρV²` and stagnation enthalpy `h0 = h(T∞) + V²/2`.
2. `T_s` and `ε = ρ∞/ρ_s` from the shock gas. No plasma maths runs below Mach 2.5 or when `T_s` < 2000 K.
3. Dissociation progress of every parent species at (`T_s`, `p_s`) from the logistic forms of research 3.1/5.4;
   they gate the emission modes (molecular bands die as the molecule dissociates, atomic lines need atoms, CN and
   C2 need carbon and nitrogen from two parents).
4. Emission sum `S = Σ x·η·gate·exp(−θ/T_s)` and its tint (intensity-weighted mode tints, blended toward the
   blackbody colour of `T_s` above 9000 K).
5. Brightness `L = log10(ρ·R_n/M̄ · S)`, `B = saturate((L − L0)/(L1 − L0))` with `L0 = −12.5`, `L1 = −5.0`.
   B is deliberately logarithmic: the physical range spans seven decades.
6. Convective heating `q_c = k·sqrt(ρ/R_n)·V³·max(0, 1 − c_p·T_w/(V²/2 + c_p·T∞))`.
7. Wall temperature: `T_eq = min((q_c/(0.85·σ))^¼, T_s, 3800 K)`, approached with a time constant (8 s heating,
   14 s cooling, in simulation time) kept in the vehicle's effect state.
8. Shock standoff `Δ = 0.78·ε·R_n`; mean free path `λ = M̄/(√2·π·d²·N_A·ρ)`; rarefaction `3λ/(Δ + 3λ)`.

`EntryModel.Evaluate` returns these as an `EntryState` (also shown in the settings window's diagnostics).

Three points go beyond the research notes:

- **Trace carbon.** The carbon radicals (CH, CN, C2) are scaled by `x_C³/(x_C³ + 0.015³)`, with `x_C` the carbon
  atoms per molecule of mixture. Without it the game's 420 ppm of CO2 turns Earth entries CN-violet and a few
  tenths of a percent of methane makes the gas giants glow at 15 km/s; real trace radicals radiate far below
  equilibrium. Titan (5.7 % methane), Mars and Venus are unaffected.
- **Density ratio.** The shock gas gives a density at the stagnation pressure; `ε` then comes from the momentum
  quadratic of research 3.2, which matters below about 3 km/s.
- **Below Mach 2.5** the shock gas is not consulted: the shock temperature is the frozen total temperature, so a
  slow, hot vehicle can still show hull glow without plasma.

### 4.4 Look mapping (`PlasmaLookSolver`, pure)

Turns an `EntryState`, the body footprint and the user's look settings into the appearance half of
`PlasmaFrameParams`. Defaults (all tunable constants live in one place, `LookTuning`):

| Output | Rule |
| --- | --- |
| Shock radiance | `tint · 12·B^1.2 · intensity` (0.76 at B 0.1, 4.2 at B 0.42, 9.2 at B 0.8), at the colour-saturation setting (below) |
| Wake radiance | `mix(tint, afterglow, 0.55·mix(0.25, 1, dense)) · 16·B^1.2 · intensity`, with `dense = saturate((log10 ρ + 5.5)/2)` as for the streak contrast: the afterglow needs collisions, so in thin air the wake keeps the shock layer's colour (one pink family at 85 to 100 km, as recorded) and takes its own as the air thickens. The afterglow tint is the composition's low-excitation colour (air: NO+O orange; CO2: blue; N2+CH4: CN red-violet; H2: Balmer pink) plus an orange soot term that grows with wall temperature |
| Hull radiance | Blackbody colour of `T_w` times its luminance in scene units (`6·exp(25924·(1/2042 − 1/T_w))`, 1 unit ≈ 10⁵ cd/m²), compressed above 1 by `1 + 1.5·log10`, times the hull-glow setting. About 0.06 at 1500 K, 1 at 1800 K, 3.4 at 2400 K |
| Standoff | `max(2.5·Δ + 3λ, 0.07·R_ref)`, capped at `0.6·R_ref` (the physical layer is too thin to read at game camera distances) |
| Wake column | The bounding ellipse of the cross-section seen along the flow, shrunk by the wake scale (below) |
| Wake length | `R_major · (6 + 34·B) · (1 + 0.8·saturate((V − 9000)/5000)) · trail setting`, with `R_major` the wake column's major semi-axis: the length drawn |
| Streamer length | `sqrt(R_major · R_minor) · (1.6 + 3.6·B) · trail setting`: the longest streamers; a long hull flying broadside is not given streamers as long as it is wide |
| Streak contrast | `c = mix(0.45, 0.9, saturate((log10 ρ + 5.5)/2)) · (1 − 0.7·rarefaction)`, then by the streakiness setting `s` (0 to 2): `c·s` up to 1, `c + (1 − c)·(s − 1)` above (`Streaky`): 0 an even glow, 2 full contrast |
| Raggedness | `mix(0.45, 0.25, rarefaction)` |
| Trail cut | `1 − min(trail setting, 1)`: the share of the wake's and the streamers' length that is cut off. The look is laid out over the length at a setting of 1 (2) |
| Spark rate | `smoothstep(700 K, 1800 K, T_w) · smoothstep(0, 3 kPa, ρV²/2) · (1 − smoothstep(0.1, 0.5, rarefaction)) · debris setting`, clamped to 0..10 (at most 1 at the default setting of 1), times `smoothstep(0.004, 0.1, B)`: 0 while no plasma is drawn (sparks take the shock and wake colours) and coming in with it. Every edge is an estimate. The slots drawn are the quality's spark count times the debris setting above 1 (`SparkSlots`), at most 4 times 256 |
| Scroll rate | `6 + 42·smoothstep(0.05, 0.25, B) + 48·B` radii per second: calm at onset (9 at B 0.06), turbulent once the glow is established (61 at B 0.27, 78 at B 0.63), times the flow-speed setting (0 to 4). It sets the pace of all motion (2) |
| Colour saturation | The shock and wake radiance, and the colour of the lights, at the same luminance (Rec. 709, the shaders' `SF_LUMA`) with the saturation scaled by the setting (0 to 3; `Saturated`): 0 grey, 1 the gas's own colour exactly. The lights keep the brightness of the gas's own colour |
| Light | `LightGain · peak(shock radiance) · light-strength setting` (0 to 10), the gas's own, before saturation |
| Advanced look multipliers | Trail brightness (wake and streamer draws), spark brightness, spark length, spark size: 0 to 10, applied in `PlasmaPushBuilder` and the spark shader. Shock layer: the drawn standoff is the standoff times 0.5 to 2 (`DrawnStandoff`); the shells are the hull pushed out along its normals, and thicker than 2 they stand off its large flat faces as flat panels with straight edges (the launcher's nose and booster ends, seen in the game at 3 and 4). Every one is 1 for the calibrated look, and at 1 the frame is bit for bit what it was without them |
| Visible | B > 0.004 or hull radiance above 0.01 |

Body size comes from the frontal area `A` (exposed projected area facing the flow), not from the span:

- `R_ref`, the **body radius**, is the radius of the disc of area `A`, kept within 0.25 to 1 times the cross radius
  (the largest distance of any vertex from the flow axis). For a body of revolution flying along its axis the two
  are the same. A fin, wing, panel or landing leg seen edge-on adds span but hardly any area, so it does not
  stretch the standoff or the lights.
- The **wake scale** is `clamp(sqrt(A / (π · major · minor)), 0.35, 1)`, with `major` and `minor` the semi-axes of
  the bounding ellipse of the cross-section. The wake column keeps the body's proportions at the size of what
  actually blocks the flow, and leaves the body no further back than the rearmost vertex at the rim of that column
  (2, "Where the wake starts").
- The effective nose radius is `R_n = R_ref · clamp((1.5·bluntness)^2.4, 0.08, 3)`: a sphere gives its own radius,
  a blunt heat shield about 2.4 times its base radius (Apollo), a pointed nose a small fraction.

This rule exists because of the game's mesher: run on finned and winged vehicles (section 8), the span-based sizes
of the first version gave a finned launcher a 3.7 m "body" for a 1.5 m hull, flared its streamers outward and
tripled its wake.

### 4.5 Expected looks (acceptance targets for the checks)

| Case | Expectation |
| --- | --- |
| Earth, 7.5 km/s at 70 km, R_n 1 m | B ≈ 0.4, pink to orange-pink, hull about 1900 K |
| Earth, 7.4 km/s at 100 km, R_n 4.5 m | Onset: B ≈ 0.01, diffuse |
| Earth, 10.5 km/s at 60 km (lunar return) | B ≈ 0.8, lavender-white |
| Earth, 2 km/s anywhere; 3 km/s at 40 km | No plasma; at 3 km/s a dull-orange nose once the wall has heated |
| Mars, 5.5 km/s at 30 km | B ≈ 0.4, blue |
| Titan, 5.1 km/s | B ≈ 0.8, violet (CN) |
| Jupiter, 15 km/s | Dark |
| Jupiter, 39 to 47 km/s | Saturated, magenta-white to blue-white |

## 5. Runtime (`src/Runtime`, `src/Mod.cs`)

### 5.1 Plasma mesh lifecycle

- Source: `vehicle.Parts.Aerodynamics?.Mesh` (`KSA.Aero.AeroMesh`), polled once per frame per vehicle; change is
  detected by reference identity of the `AeroMesh` (the wrapper object is recycled). Only the managed, immutable
  members are read: `Vertices`, `SolidPanels`, `SheetPanels`. `Surface` and `GetSurfaceFlow()` are pool-backed
  native memory shared with physics workers and must not be touched.
- The mesh is null for at least a frame after every structural change in flight: keep drawing the previous plasma
  mesh until the new one is ready. Drop it when the vehicle is disposed.
- On change, copy positions and triangulate solids and sheets on the main thread (cheap), then bake on a worker:
  `PlasmaMeshBuilder.Build(positions, solidIndices, sheetIndices, options)` (welding, sheet slabs, refinement,
  rounding, smooth normals, sharpness), `FlowExposureBaker.Bake`, `PlasmaVertexPacker.Pack`, `SparkEmitters.Select` and
  `StreamerRoots.Append` (2.3), which writes the mesh's vertices, the emitters and the roots into one array. At
  most two bakes run at once; a newer mesh cancels an older bake of the same vehicle.
- What the bake spends its time on was reworked without changing a byte of what it makes. The wall search of the
  streamer roots (`StreamerRoots.ShutWalls`) takes the triangles in runs of 32 and passes over a run whose joint
  box misses the root's cube; the triangles of every other run are tested and sampled in their own order, as
  before. Refinement notes which edges of each triangle are split while it measures them, where it used to look
  every edge up again twice. Rounding sorts each vertex's short list of neighbours on its own, where it sorted
  all the directed edges together. `tests/core/OriginalGeometry.cs` keeps the routines these replaced, and the
  checks run old and new on the same input and want the same bytes; a change to what one of them does is made
  to its copy as well. In the game `flexo-1i` now bakes in 71 to 74 ms where it took 122 to 125 (9.1).
- Refinement splits every edge longer than 8 % of the mesh's rough radius, with that limit kept within 0.25 to
  1 m (`PlasmaMeshOptions.ForBounds`), and stops before 40 000 triangles. The upper limit matters for large
  craft: the sheath displaces vertices, so with 5 m edges (what 8 % gave a 63 m craft) its shells were a few flat
  facets per module. At 1 m that craft has 19 000 vertices and bakes in 65 to 85 ms on a worker.
- Rounding. The game's aero mesh has panels about an eighth of the vehicle's section wide and follows the parts'
  colliders (8.1). The launcher's are 0.9 m wide and its mesh stands for its hull. `flexo-1i`'s are 4.9 m wide:
  1266 vertices for a 63 m craft, a faceted envelope that stands metres clear of the visible hull in places,
  because a collider is often the convex hull of a part that is not convex. Shells standing off such a mesh
  looked like crumpled foil, and no change to the standoff or the shading helped: with the standoff near zero
  the picture was the same, since the facets are the mesh's own and refinement adds vertices but no shape. So
  the builder measures the panel width of what it is given (the mean edge of its triangles, weighted by their
  area, before refinement) and, above 1.5 m, smooths the refined mesh: 48 passes, each moving every vertex half
  the way to the mean of its neighbours and then 0.526 of the way back out from the mean of the moved ones.
  The second step undoes the shrinkage of the first for shapes much larger than an edge and not for creases, so
  panels round off and the body keeps its size (a 12 m cube keeps its volume within 1 % and its faces within
  15 cm). The strength rises smoothly from none at 1.5 m to full at 3.5 m; a mesh below 1.5 m is left bit for
  bit as it was, because the skin layer has to stay on the hull it stands for. The price of rounding is paid at
  sharp rims the mesh had right: on plain eight-sided tanks 6 to 20 m across, full strength moves the surface
  4 to 10 cm on average and pulls the end rims 0.3 m inside, where the visible hull hides the skin layer and
  the tightest shells. Panels 3.5 m wide are themselves 0.3 m off a round hull, which is where the two errors
  meet. `skyfawkes.state` reports `meshPanel` and `meshRounding`. Rounded, `flexo-1i` baked in about 120 ms, and
  bakes in 71 to 74 ms since the bake's searches were reworked (above).
- The upload of a finished bake is started on the main thread in the frame hook (`PlasmaRenderer.CreateMesh`)
  and not waited for: the copy is handed to the GPU with the staging memory it reads, and the effect goes on
  drawing what it drew. At the start of each later frame `PlasmaMeshes.AdoptUploads` asks, without waiting,
  whether the copy is done (`PlasmaGpuMesh.PollUpload`); when it is, the effect gets the mesh and the one it
  replaces is retired through the game's `RetiredResourceQueue`, before that frame's draw list is made. As a
  rule that is the next frame, the frame the mesh was first drawn in when the upload was waited for. Waiting held
  the main thread for as long as the GPU was busy with what it already had: 0.2 to 0.6 ms as a rule, and 10 to
  17 ms three times in some 45 uploads, each the first after a craft was launched (9.1). Because the swap now
  happens before the draw list is made, a rebake no longer leaves one frame in which the old mesh is already
  retired and the vehicle is drawn with its wake column alone. `skyfawkes.state` reports
  `meshBakes.uploadFrames` (frames from the start of an upload to its mesh being handed over, last and longest)
  and `renderer.uploadMilliseconds` (what starting it cost the main thread).
- Each frame `FlowFootprintCalculator.Compute(mesh, flow, exposure)` gives the cross radius, front extent,
  bounding ellipse, wake station, the slant of the sheltered side (2), frontal area and bluntness for the current
  flow direction, from which the body
  radius and wake scale of 4.4 follow. It is recomputed only
  when the smoothed flow direction has turned by more than half a degree. That is on the main thread and takes
  three passes over the vertices, so a tumbling craft of many parts pays for it in most frames: 0.20 to 0.22 ms
  for the 19 000 vertices of `flexo-1i` (9.1). The first pass keeps where each vertex lies in the flow's frame
  for the other two, in an array borrowed from the pool; every sum adds the same terms in the same order, and a
  check compares the result with the routine it replaced, bit for bit.
- While no plasma mesh exists (first frames, colliderless vehicles, failed builds) the vehicle gets a wake only,
  with the footprint of its bounding box (`Vehicle.BoundingBoxHalfExtentsAsmb` about
  `Props.GeometricCenterAsmb`).
- Effect state lives in a `ConditionalWeakTable<Vehicle, VehicleEffect>` plus a list for sweeping. A vehicle gets
  one only once it reaches Mach 2.5 in an atmosphere (or is being previewed); it is swept, and its GPU mesh
  retired, 10 s after its wall has cooled or it was last in frame, or when the vehicle is disposed.
- Per-world state (effects, bakes, atmosphere cache) is reset on `Program.OnGameLoaded` and whenever
  `Universe.CurrentSystem` changes.

### 5.2 Flight-state sampling

Per `research/atmosphere-data.md`, "Recommended data path":

- Body `vehicle.Parent`; atmosphere `body.GetPhysicalAtmosphere()` (re-fetched every frame); skip when null, when
  `Height <= 0`, or when the barometric altitude is above `Height` (values outside are stale).
- Density, pressure, temperature and speed of sound from `vehicle.PhysicsEnvironment` when it belongs to this
  body and the density is positive, otherwise from `atm.ComputeConditionsAtAltitude(alt)` and
  `Mixture.ComputeSpeedOfSound(T)`.
- Air-relative velocity `vehicle.GetSurfaceVelocityCci()`, rotated to assembly axes
  (`.Transform(body.GetCci2Cce()).Transform(vehicle.Body2Cce.Inverse())`). The flow direction is its negation,
  normalised, low-pass filtered (0.1 s). The sample keeps the velocity in the body's inertial axes and its
  length; the rotation is done only for a vehicle that has passed the speed test
  (`FlightSampler.AirVelocityAsmb`).
- A vehicle that is not the controlled one and has no effect is asked only whether it touches ground or water
  (one field) or is outside an atmosphere (`FlightSampler.NotFlyingInAir`: the tests of the sample on the same
  values, the cheapest first) before anything else is read.
- Mixture components from `atm.Mixture.Components` (`component.Gas.Substance.Id`, `MoleFraction`); the
  per-mixture constants are cached by `Mixture.Id` and cleared when a game is loaded.
- Vehicles in ground contact are skipped.
- Time bases: the wall temperature advances with the simulation step (`Universe.GetLastSimStep().DeltaTime`,
  counted once per new step, so it is zero while paused and scales with time warp); the streak phase advances
  with player time times the speed the simulation reaches, `Universe.GetSimulationSpeed()` times
  `Universe.GetAchivedSpeedFraction()` (the share of the set speed that the game's simulation keeps up with, 1
  unless its steps take longer than a frame), from 0 to 10 (`AnimationClock`, `src/Core/Physics`). Taken once a
  frame from the speed and not from the simulation step, it moves on evenly in every frame, where a new step is
  not applied in every frame. The smoothing of the flow direction and the sweeping of effects that are no longer
  needed stay in player time. A test can step the phase while paused: the agent command
  `skyfawkes.animate {seconds}` (`src/Runtime/AgentCommands.cs`) queues seconds that the next frame applies to
  every vehicle's phase as they are, so pictures a known time apart can be taken with nothing else changing.
  `skyfawkes.state` reports the clock as `animation`: its speed in the last frame, the rate measured over the last
  second of real time, the cap, and the game's set speed and share reached.

### 5.3 Settings (`src/Core/Settings`, JSON at `<mod folder>/settings.json`)

Plain object with defaults, `Validate()` clamps, atomic save, debounced autosave, as purr2d2 does.

| Setting | Default | Range |
| --- | --- | --- |
| Enabled | true | |
| Intensity | 1.0 | 0 to 10 |
| Trail length | 1.0 | 0 to 10; above 1 the wake and the streamers stretch, below 1 they end sooner and are otherwise as at 1 |
| Hull glow | 1.0 | 0 to 10 |
| Debris streaks | 1.0 | 0 to 10; scales the spark rate (0 turns the sparks off), and above 1 the number of slots drawn as well (4.4) |
| Quality | Medium | Low (4 layers, 3 tubes, bake 64, 48 sparks, 128 streamers), Medium (6, 4, 96, 96, 256), High (8, 5, 128, 192, 384) |
| Cast light | true | |
| Preview | off | Forces an entry on the controlled vehicle from a speed (0.5 to 50 km/s) and a density (1e-7 to 1 kg/m³) slider and a flow direction (along the velocity, nose first, tail first, belly first), for looking at the effect without flying one. Uses the body's atmosphere, or Earth air where there is none. Never saved as on |
| Debug timings | false | |
| Gas from | each vehicle's own body | A diagnostic: the id of a body of the current star system that has an atmosphere. Every effect then takes its gas (the mixture: composition, colour, Sutton-Graves constant, shock gas) from that body's atmosphere, and its flight (speed, density, temperature, speed of sound) from the vehicle's own; the preview takes the chosen gas too. Resolved once for each choice and star system. Never saved; `skyfawkes.settings gasBody=` (`""` for each vehicle's own; another id is refused with the list), and `skyfawkes.state` reports `gas.body`, `gas.fault`, `gas.bodies` and `controlled.gasBody` |

The four look values go up to 10, more than any look they were tuned for: at an intensity of 6.5 the plasma is
white, at a trail length of 10 the launcher's wake runs 3 km. Nothing checks that such values look like anything
real; they are there for whoever wants them.

Nine more, the *advanced look*, are each 1 for the calibrated look, and at 1 they change nothing, to the bit
(`LookSettings`, 4.4 for what each does; the window's "Reset advanced look" and `skyfawkes.settings
resetAdvancedLook=true` put all nine back):

| Setting | Default | Range |
| --- | --- | --- |
| Colour saturation | 1.0 | 0 (grey) to 3 |
| Trail brightness | 1.0 | 0 to 10 (0 leaves the shock layer and the hull) |
| Shock layer | 1.0 | 0.5 to 2, the drawn thickness of the shock layer |
| Streakiness | 1.0 | 0 (an even glow) to 2 (full contrast) |
| Flow speed | 1.0 | 0 (still) to 4 |
| Light strength | 1.0 | 0 to 10 |
| Spark brightness | 1.0 | 0 to 10 (0 draws no sparks) |
| Spark length | 1.0 | 0 (dots) to 10 |
| Spark size | 1.0 | 0 to 10 (never thinner than about a pixel) |

`skyfawkes.settings` takes and echoes each by its camel-case name (`saturation`, `trailBrightness`,
`shockThickness`, `streakiness`, `flowSpeed`, `lightStrength`, `sparkBrightness`, `sparkLength`, `sparkSize`).
`skyfawkes.state` reports what they act on for the controlled vehicle: `shockColor` and `wakeColor` (the
radiance's colour, brightest channel 1), `trailRadiance`, `drawnStandoff`, `streakContrast`, `scrollRate` and
`lightIntensity` (0 without Cast light).

### 5.4 UI

- A submenu in the Mods menu of the game's menu bar: Mods > Sky Fawkes, holding "Enabled", ticked while the
  effect is on and greyed out until the runtime is ready, and "Settings", ticked while the settings window is
  open. A click on either changes it and closes the menu.
  - Mods is the menu StarMap draws for the entries mods register with its menu service
    (`IModMenuService.AddModMenuItem`). That service adds a plain item and nothing else: no submenu, no tick, no
    greyed-out state. So the mod does not register with it. It draws its submenu itself, from a postfix on
    `Program.DrawProgramMenusHook()`, inside `BeginMenu("Mods")`: Dear ImGui appends to a menu already begun in
    the same frame under the same label, so the submenu lands in StarMap's menu below the other mods' entries
    when there are any, and makes the Mods menu when StarMap has drawn none.
  - While the Mods menu is open the mod tells the viewport that the menu bar is in use
    (`IGameViewportLifecycle.SetMenuBarInUse`), as each of the game's own menus does. Without it, with the
    game's "Auto-Hide Menu Bar" setting on, the bar and the menu with it go away as soon as the pointer moves
    down onto the entries.
  - `skyfawkes.state` reports `menu.installed`, `menu.barShown` and `menu.open` (the last two for the frame just
    drawn) and `settingsWindow`; `skyfawkes.settings window=` shows or hides the window.
- A settings window in `[StarMapAfterGui]` following the `imgui-design` skill: look controls, preview controls,
  and a diagnostics section for the controlled vehicle (atmosphere, speed, Mach, density, heating in W/cm², shock
  temperature, brightness B, wall temperature, spark rate and sparks submitted, mesh vertex and triangle counts,
  bake time, draws last frame, last error, "Copy diagnostics").
  - The look values and the preview's speed and density are drag fields (`ImGui.DragFloat`): dragged, 0.01 a
    point for the look values and along a logarithmic scale for the preview's, or double-clicked (or
    Ctrl-clicked) to type a value, which is held to the field's range. A line under "Effect" says so.
  - The diagnostics section opens with "Gas from" (5.3), a list of "Each vehicle's own body" and the bodies of
    the star system that have an atmosphere, in the system's order; a fault (no such body, no atmosphere) is shown
    in red under it. `skyfawkes.state` reports `diagnosticsOpen`, whether the section was open when the window
    was last drawn.
  - "Advanced look", a section that starts closed between the look values and the preview, holds the nine
    settings of 5.3 as drag fields like the look values, each with a tooltip, and "Reset advanced look", greyed
    out while all nine are 1. `skyfawkes.state` reports `advancedLookOpen`.

### 5.5 Loader contract

`[StarMapMod] SkyFawkes.Mod` with `[StarMapBeforeMain]`, `[StarMapAfterGui]` and `[StarMapUnload]` only, and a
public constructor without parameters: the mod takes none of StarMap's services. It is built against StarMap.API
0.5.4; an older loader has not been tried. The "all mods loaded" moment is taken from the mod's own postfix on
`ModLibrary.LoadAll(IContentLoadProgress)`, installed in BeforeMain, because StarMap releases up to 0.5.2 cannot
forward `ImmediateLoad`/`AllModsLoaded` on this game build. The Unload hook runs after the device is gone and must
not touch the GPU.

Other hooks: `Program.OnGameLoaded()` postfix (reset per-world caches), `SaveSystemRestart.RestartInto(string,
string)` prefix (flush settings), and `Program.DrawProgramMenusHook()` postfix (the menu, 5.4). The menu hook has
a Harmony id of its own, so it stays when the others are removed after a failed initialization and the settings
window that shows the fault can be opened again.

## 6. Renderer (`src/Rendering`)

`PlasmaRenderer` owns every Vulkan object the mod creates. Recipe and API references: `research/rendering.md`
sections 2, 4, 6 and R1 to R8.

- **Pipelines**: four per `(Samples, ColorFormat, DepthFormat)` of a view's `OffscreenTarget` (sheath, wake,
  sparks, streamers), created in the frame hook only, never while recording. A view whose pipelines do not exist yet
  is skipped for that frame. The check that they exist and are current reads the seven shader assets and every
  view's target, some thirty objects the game has long pushed out of the processor's caches, and was most of
  what a frame with nothing glowing cost. So after a frame in which nothing was submitted `BeginFrame` makes it in
  one frame of eight, once the pipelines exist; the first submission after such frames makes it in `Submit`, so
  no draw is recorded with pipelines that were not checked in the same frame. All four: triangle list, no culling, depth test `GreaterOrEqual` without writes
  (`RenderingPresets.ReverseZDepthStencil.DepthTestNoWrite`), blend One/One on RGB with the alpha write masked
  off, `target.SetupGraphicsPipeline(ref info)`, one pipeline layout with a single 128-byte push-constant range
  for both stages. The sheath binds `PlasmaVertex` per vertex, the sparks and the streamers bind the same four
  attributes per instance (`VkVertexInputRate.Instance`, stride 32), the wake has no vertex input.
- **Shader modules** belong to the game's shader assets and are never destroyed by the mod. The game replaces an
  asset's module when it recompiles the file and destroys the old one at once, so `EnsurePipelines` reads the seven
  modules from the assets in every frame that draws (and in one of eight of the others); when one has changed, the pipelines go to `RetiredResourceQueue` and are
  built again from the new modules. A failure latched in pipeline creation is retried once the modules change.
  This is what lets a shader be edited while the game runs (`harness/docs/BRIDGE.md`, shaders without a restart).
- **Draw** (per view): filter `viewport.Visible && !Program.EditorFlag && Type is Main or Secondary`; per item
  build the mesh-to-clip matrix `Translate(meshCentre) * vehicle.GetMatrixAsmb2Ego(camera) * camera.MVP.viewProjection`
  (row vectors), the camera position in the mesh frame (the camera is the Ego origin), cull with
  `camera.IsSphereOutsideFrustum`, pick layer counts from the projected size, then barrier, `BeginRendering` with
  Load/Store on the target's colour and depth attachments, `Program.SetViewport`, draw (every sheath, then
  every wake column, then every streamer draw, then every spark draw), `EndRendering` in `finally`.
- **Draws that add nothing are not made.** Every term of the wake column and of a streamer is multiplied by the
  wake colour, and every term of a sheath shell by the shock colour. Both are black while a hull still glows
  after its plasma has gone (and at an Intensity of 0 with hull glow on), so then the column and the streamers
  are left out and the sheath is drawn with one instance, its skin (`PlasmaPacking.IsBlack` on the packed word
  the draw would have been given). Inside the shared fragment stage the same reasoning returns black before the
  three noise lookups wherever every term is multiplied by an exact zero: the skin layer over a surface the flow
  does not heat, a shell over a surface turned right away from the flow, the column where its outline fade is
  complete.
- **Interpolation overshoot.** With multisampling a pixel that a triangle only partly covers is shaded at its
  centre, which can lie outside the triangle; for a sliver seen edge-on that small step in the picture is a huge
  one across the triangle, and what the fragment stage receives lies far outside what the vertex stage wrote.
  One such pixel came out thousands of times too bright and bloomed into a white flash for a frame (9.1). Every
  fragment input is therefore declared `centroid`, and each fragment stage clamps what it reads to the range the
  vertex stage can produce. A new varying needs both, unless it is `flat` (the streamers' noise tables): that is
  one vertex's value and cannot overshoot.
- **Level of detail**: the sheath is skipped below about 3 pixels of projected radius (the wake still draws);
  layer and tube counts fall with projected size. The sparks are skipped when the hull spans less than about 24
  pixels (twice the projected radius), when the spark rate or the spark-brightness setting is 0, or when the mesh
  has no emitters; otherwise the
  instance count is the vehicle's slot count (4.4), at most the emitter count times four, drawn as one draw per
  emitter count's worth (2, Sparks). The streamers are skipped when the hull
  spans less than 12 pixels; from 120 pixels on the count is the quality's streamer count, capped by the root
  count, and in between it follows the size (never fewer than 24), with the roots drawn made wider to cover the
  same surface (2). A vehicle drawn with the wake only (no plasma mesh yet) has neither sparks nor streamers.
- **Meshes**: `SimpleVkMesh` with `renderer.Allocator`, uploaded through a short-lived `StagingPool`; replaced
  meshes go to `RetiredResourceQueue`. The copy is submitted and not waited for; the mesh keeps the pool until
  `PollUpload` finds the copy done and is drawable from then (5.1). A mesh released before that waits for its
  copy first. The wake's index buffer is one more such mesh, made with the pipelines and waited for, once.
- **Lights**: two unshadowed point lights per glowing vehicle, one ahead of the nose in the shock colour and one
  at the wake neck in the wake colour, each with intensity `0.5 · radiance · R²` (the game's punctual lights fall
  off as intensity / distance²), times a flicker. The flicker (`LightFlicker`, pure) is a sum of six sines of the
  effect's phase, so it pauses with the game and runs at its speed: three slow surges (0.6 to 1.8 Hz at peak
  heating) carry 70% of the swing and three faster terms (5 to 11 Hz) jitter on top. Each term makes a whole number
  of cycles in the phase's wrap, so the mean is exactly the solved level and nothing jumps at the wrap; each
  vehicle and light has its own phases and slightly different frequencies, and a vehicle's two lights share none.
  How deep it swings follows the glow's turbulence: none at its onset, a smooth steady sheet, rising like the
  scroll rate to 25% either way once turbulent. A steady light reads as a lamp, not a fire.
- **Lights from the cabin.** In the main view from inside a vehicle (IVA) that vehicle's two lights would stand
  ahead of its nose and behind its tail and light the cabin through its walls. It is lit through its windows
  instead: one light just outside each of the four windows nearest the camera, in the colour the windows show (half
  shock, half wake) and at the wake's radiance L. The windows are found in the vehicle's window glass
  (`PartModelGlassModule`) from the triangles the game keeps of the glass mesh on the CPU
  (`MeshReference.PositionsCompare`), once per mesh (`WindowShapes`, pure): one part may hold all of a cabin's
  windows, so a window is a set of triangles joined by shared corners, panes whose middles are within 0.1 m are one
  window, and its size r² = a·b (the semi-axes of the ellipse of the same spread in its plane, so both faces and
  both panes count once). A light of intensity π·L·r² stands one radius outside the middle of the glass along its
  normal: that gives the window's own irradiance at the glass (π·L) and far from it (π·L·r²/d²). Each window
  flickers on its own, twice as deep as the vehicle's lights and with as much jitter as surge, since a window shows
  a small patch of gas close by: from the seat of the test capsule the window's brightness changes by a quarter
  between frames at 30 a second. With the game's ray tracing of the cabin on (Graphics, IVA ray tracing; off by
  default), the cabin takes its direct light only from the ray tracer's own list (`LightModule.PointLightsRayTrace`,
  read and cleared later in the same frame, as the cabin's lamps are), so the lights go there too. Its lights do not
  fall off, so each is given the window's irradiance at the seat, a disc's π·L·r²/(r² + d²), over π, times 0.25,
  which makes the light the windows add below them, over the window's own brightness, what it is without ray
  tracing (0.12, measured); its range is 0.3 m, as the ray tracer's stand-in for bounced light in reflections lights
  everything within range and outshone the plasma in the glass. Neither kind casts shadows: a shadowed light in the
  ray tracer cost 7 ms a frame at 5120 x 2104 (9.1). Standing outside the glass, a light still lights only what
  faces the window; the walls around it face the other way.

## 7. Source map

```text
src/
  Mod.cs                         StarMap entry
  Core/                          plain .NET, linked into the checks
    Geometry/                    plasma mesh build, flow exposure bake, footprint, flow frame, vertex packing,
                                 spark emitters, streamer roots, a cabin's windows from its glass
    Gpu/                         PlasmaPush, PlasmaPacking, PlasmaFrameParams, PlasmaPushBuilder
    Physics/                     species data, shock gas, entry model, palette, look mapping, animation clock,
                                 the lights' flicker
    Settings/                    settings model and autosaver
  Runtime/                       hooks, per-vehicle state, sampling, mesh lifecycle, UI
    AeroMeshExtractor.cs         the only reader of the game's aero mesh; also compiled into the aero host tool
  Rendering/                     PlasmaRenderer; GameProfiler (the rows in the game's profiler)
Assets/                          sky-fawkes.xml, shaders
tests/core/                      console check project (PASS lines, non-zero exit on failure)
tests/shared/                    procedural shapes, atmosphere fixtures and the reader for the game's aero mesh export
tools/
  preview/                       WebGL2 look-dev harness driven by headless Chrome (not a game harness)
  PreviewData/                   exports meshes prepared by the real geometry code
  PreviewScenarios/              exports looks computed by the real entry model
  check_shaders.py               glslc, spirv-val, push-constant layout against the C# struct
  validate.py                    stage layout, manifest, asset paths, version agreement
  check-release-archive.py       zip content equals the stage
  release-metadata.sh            release version, tag and channel from the branch and the workflow run number
  stamp-release-version.py       writes that version into the project file and mod.toml in the CI checkout
  publish-release.sh             creates the GitHub release with the archive and its checksum
  release-retention.py           picks the old releases of a channel to delete
  check-release-policy.py        tests the four release scripts and the archive check offline
  inspect_host.cs                Harmony targets and entry contract against the game DLLs
  aero_host.py, AeroHost/        the game's aero mesher run from the DLLs, its output through the mod's mesh path
```

## 8. Verification without the game

| Check | Command |
| --- | --- |
| Core logic | `dotnet run --project tests/core/SkyFawkes.CoreChecks.csproj -c Release` |
| Build against the game DLLs | `dotnet build SkyFawkes.slnx -c Release` (0 warnings) |
| Shaders | `python3 tools/check_shaders.py` |
| Stage and archive | `python3 tools/validate.py --stage`, `python3 tools/check-release-archive.py` |
| Release rules | `python3 tools/check-release-policy.py` |
| Hook signatures | `dotnet run --file tools/inspect_host.cs -- <KSA.dll> <SkyFawkes.dll>` |
| Aero mesh path | `python3 tools/aero_host.py` |
| Look | `dotnet run --project tools/PreviewData -c Release`, `dotnet run --project tools/PreviewScenarios -c Release`, `python3 tools/preview/render.py --sheet` |

`tools/check_all.sh` runs all of these except the look renders.

### 8.1 The game's aero mesher without the game

`tools/aero_host.py` compiles `tools/AeroHost` with the mod's core and `src/Runtime/AeroMeshExtractor.cs` against
the game DLLs and runs it as a console program: no game process, window or GPU. It builds vehicle shape sets,
runs them through the game's own `AerodynamicsBuilder` (the build a part tree starts), then through the code the
mod runs in flight: extraction, `PlasmaMeshBuilder`, `FlowExposureBaker`, `PlasmaVertexPacker`,
`FlowFootprintCalculator`. It checks, per vehicle: finite geometry, bounds, outward normals at all six extremes,
the baked exposure against exact rays on the game's panels from six directions, footprints for three flight
attitudes, the body radius, and that the export reads back as the same mesh. `KSA.dll` is IL-only but flagged
x64; on other machines the script loads a copy with neutral header flags from `artifacts/` (ignored, never
shipped).

What the vehicles are: four **stand-ins** (capsule, finned launcher with boosters, winged glider, boxy lander)
assembled from the game's collider kinds (box, sphere, capsule, cylinder, convex hull) at stock-like sizes, using
the game's own shape conventions. They are not stock parts: the parts' collision hulls ship with the game's
binary assets, which the DLL snapshot does not contain. The mesher, panel layout, junctions between parts, thin
plates and triangulation are the game's.

Each mesh is exported to `artifacts/aero/` with the game's own writers, in the format of its `dumpaero` terminal
command. `tools/PreviewData` and `tools/PreviewScenarios` pick the exports up (`scenarios.aero.json`: every mesh
nose first, tail first and belly first at 40 degrees), so they can be rendered:

```text
python3 tools/aero_host.py
dotnet run --project tools/PreviewData -c Release
dotnet run --project tools/PreviewScenarios -c Release
python3 tools/preview/render.py --scenarios artifacts/preview/scenarios.aero.json --sheet --cols 3 --name aero
```

**Real vehicles.** In the game, the terminal command `dumpaero` writes the edited or controlled vehicle's aero
mesh (`.obj`) and shapes (`.shapes.json`) to `<Documents>/exports/aero/`. Copy that folder anywhere and run
`python3 tools/aero_host.py --dumps <folder>` to put the real shapes through the mesher and every check above;
the preview tools take the folder with `--aero <folder>` (or drop the `.obj` files into `artifacts/aero/`).
The preview assumes nose +X and belly +Z in the vehicle frame.

What the mesher showed about its own output, which the effect inherits because it follows the aero mesh:

- Panels are about an eighth of the vehicle's section wide (0.4 to 0.65 m for these vehicles), far coarser than
  the visible hull. The mod refines edges but cannot add shape the panels do not have. In the game the
  launcher's panels measure 0.92 m by the builder's measure (5.1) and those of the two large craft of 9.1,
  4.8 to 4.9 m; above 1.5 m the mod rounds the mesh.
- A shape thinner than a quarter of a panel becomes a zero-thickness plate (fins, wings); a plate can stop short
  of its free edges (the launcher's fins by 0.35 m, two thirds of a panel).
- A solid between a quarter and one panel width thick can vanish away from where it joins other parts: a 12 cm
  thick box wing of 5.5 m half span was meshed only out to 2.7 m, around its junctions with the fuselage and
  nacelles. (The stand-in glider now uses a 7 cm wing, which the mesher treats as a plate.)
- Junctions between parts are bumpy patches, not fillets.

### 8.2 Releases

`.github/workflows/release.yml` builds the mod on GitHub and publishes it, the same way purr2d2 does.

- A push to `main` publishes the release `MAJOR.RUN.0`. A push to any other branch publishes the prerelease
  `MAJOR.RUN.0-beta`, which is never marked as the latest release. A pull request into `main` builds and checks
  and publishes nothing; one from a fork runs only the offline policy tests, because it has no access to the
  game's assemblies. The workflow can also be started by hand for a branch.
- `MAJOR` is the number in `release-major.txt`; raising it is a manual edit. `RUN` is the workflow's run number,
  one counter across all branches, so the workflow file must not be deleted and recreated. The version is
  stamped into `SkyFawkes.csproj` and `mod.toml` in the CI checkout and is never committed.
- The workflow starts only when a file that goes into the shipped mod changes: `src/**/*.cs`, `Assets/**` except
  Markdown, the project, solution and build property files, the package lock file, `mod.toml`, `LICENSE`,
  `release-major.txt` and the two scripts that decide the version.
- The build job checks out the private `ksa-game-assemblies` repository at a pinned commit (KSA
  2026.11.25.5949) with the `KSA_GAME_ASSEMBLIES_PAT` secret and points `KSA_DLL_DIR` at it. It then builds the
  solution with the package lock file enforced, and runs `tools/validate.py --source --stage`, the core checks,
  `tools/inspect_host.cs` and `tools/check-release-archive.py`. It does not compile the shaders or run the aero
  mesh host: the first needs the Vulkan SDK, and neither has been run on Linux. `tools/check_all.sh` on a
  developer's machine is what covers them.
- The release holds `sky-fawkes-<version>.zip` and its `.sha256`. A run repeated for a tag that already has a
  release leaves that release as it is. After publishing, older releases are deleted with their tags: the ten
  newest stay on the `main` channel and the five newest on the beta channel, which all branches share.

## 9. In the game

### 9.1 What has been run

Through the harness (`harness/docs/HARNESS.md`), on one machine: macOS on Apple silicon with the community port of
build 2026.11.25.5949, in December 2026. The vehicle is the game's shipped 90-part launcher (the design named
`Rocket`, and `Gemini7`, which is the same vehicle), both the one in the game's starting scene and one launched
fresh from its design. Where it says so, also two craft of the user's, built in the game's editor from stock parts
and kept in `tests/game/vehicles`: `flexo-1i`, 63 m long and 57 m across, and `purrpose-two-1a`, a station of 4310
parts. The runs below that name `purrpose-two-2a` were made on an earlier copy of that station, which also carried
a few seats from another mod (4315 parts); that copy is retired and the test instance loads no mod but this one.
`purrpose-two-1a` has been spawned and held at 60 km and 7 km/s at 45 and 90 degrees of pitch: its mesh is ready
with 17 933 vertices, panels of 4.82 m and rounding 1, its wake's numbers at 45 degrees are within one per cent of
the earlier copy's (major 45.9 m against 46.0, rise 88.0 against 87.5), and the two pictures show the same
attached column. Nothing else was re-run on it. Profile `low` unless it says otherwise.

- **It loads and draws.** `tests/game/scenarios/smoke.json`: the mod is ready, the renderer reports no failure,
  and across every run below the game log has no error from the mod. The draw into the reopened scene target
  works on this driver. Vulkan validation layers were not on.
- **Fixed entry conditions** (`entry-conditions.json`, engines first, held in place for a few seconds each):

  | Altitude, speed | Mach | Shock temperature | Brightness | Drawn |
  | --- | --- | --- | --- | --- |
  | 80 km, 7.8 km/s | 27.6 | 5890 K | 0.37 | yes |
  | 60 km, 7.0 km/s | 22.2 | 6290 K | 0.63 | yes |
  | 45 km, 5.0 km/s | 15.3 | 5460 K | 0.68 | yes |
  | 20 km, 0.6 km/s | 2.0 | none | 0 | no |

- **A whole entry** (`entry-flight.json`: from 110 km at 7.7 km/s and 2.5 degrees below the horizon, attitude held
  engines first, run at 8x): the wall temperature rose from 1000 K at 90 km to 1510 K at 70 km, 2050 K at 50 km and
  2370 K at 35 km, where the vehicle pulled 2.6 g; brightness went from 0.21 to 0.93; nothing was drawn once the
  vehicle was below Mach 2.
- **The aero mesh of a stock vehicle.** The mesh state is `Ready` for the launcher in every run, and for the
  pieces it broke into in one of them.
- **A launched design** (`launched-design.json`): launched from its design, in one piece on the pad, moved to
  60 km and 7 km/s, drawn both engines first and nose first.
- **Shader modules replaced while running** (section 6): after `shader.reload` the pipelines were rebuilt and the
  next frame drew the new code; a shader that did not compile left the old picture.
- **The `high` profile** (the game's default graphics, 1280x720): one condition, 60 km and 7 km/s, with the effect
  on, without its light, and off.
- **Day and night.** The conditions above are on the day side (local solar time 9 to 10); the 60 km condition has
  also been drawn on the night side.
- **Motion** (`entry-motion.json`, and the same by hand): held at 60 km and 7 km/s on the night side, paused, with
  `skyfawkes.animate` stepping the phase by 1/30 s between pictures. Change of the lit picture from one frame
  to the next, by the measure of `docs/reference/reentry-footage.md` section G on a crop around the vehicle and
  its wake (stars and hull included, which lowers the figure): 0.03 before the motion was reworked, 0.08 to 0.10
  after; 0.05 at 86 km and 7.4 km/s; 0.004 at 98 km, where the glow is meant to be calm. Total brightness varied
  by 1 to 2 % over twelve frames. The same measure on the recordings: 0.06 (far wake) and 0.16 to 0.23 (glow at
  a hull).
- **Sparks.** Drawn at 75 km and below in those conditions and in the whole entry of `entry-flight.json` (spark
  rate 0.0004 at 90 km, 0.74 at 70 km, 1 at 50 km and 35 km, 0 below Mach 2). The instance-rate binding with a
  non-zero `firstInstance` works on this driver: with every emitter drawn as a steady dot (the
  `SF_SPARK_SHOW_EMITTERS` switch in `PlasmaSparks.glsl`) the dots sit all over the hull from three sides, not on
  the first vertices of the mesh. Lifetime and speed were then set with a person watching the game window.
- **Flying at an angle, first with the column alone** (the launcher held at 60 km and 7 km/s, turned 0, 20, 35,
  55, 75 and 90 degrees from tail first, seen from the side and from three quarters): before the column's start
  followed the hull's slant, a gap opened between the hull and a wake that began on a flat rim at its downstream
  tip (seen by the user in the first build, and again here in an entry left to tumble). With the slant the gap
  closed. `skyfawkes.state` gives the measured slant (`controlled.wake`): slope 0.14 at 0 degrees, 1.03 at 20,
  0.81 at 35, 0.40 at 55, 0.07 at 75, -0.16 at 90; the launcher is thicker at its engines, so these are below the
  cotangent of the angle.
- **An independent pass over that state** (a separate agent given the task and not the author's conclusions; the
  `high` profile; the launcher, a kitten on EVA and `flexo-1i`; about 290 pictures over tail first, nose first, 20,
  45 and 90 degrees, two compound angles, day and night, 85 to 45 km, tumbling and a break-up). It found the
  column's limits: on the sprawling craft the wake hung from a flat rim narrower than the craft and outlying
  parts had none; on the single hull at an angle the column showed flat sheets with straight edges, and a tube rim
  from above when flying broadside; the big craft's sheath was faceted into spikes and shards. It also found what
  is listed below as not acted on. Nothing crashed. These are what the streamers, the column's soft start and
  chord profile, and the finer mesh for large craft (2, 5.1) were made for.
- **Flying at an angle, with the streamers** (held at 60 km and 7 km/s on the day side unless it says otherwise;
  views from the side, from three quarters upstream and downstream, and from above):
  - the launcher turned 0, 20, 45 and 90 degrees from tail first; 40 degrees in pitch and in yaw together; nose
    first at 30 degrees; 20 degrees on the night side; 45 degrees at 85 km and 7.4 km/s. The wake leaves the hull
    along the whole of its sheltered side at each, with no rim and no straight-edged sheet; tail first looks as
    before. `skyfawkes.state` reports 256 roots at a spacing of 1.22 m and streamers 15 to 21 m long;
  - `flexo-1i` turned 0, 45 and 90 degrees in pitch and 90 in yaw. Every module trails its own wake from its own
    surfaces and they merge into the column; the plasma mesh has 19 027 vertices and 38 046 triangles (1266
    vertices before the edge limit), 256 roots at a spacing of 4.0 m, streamers 80 to 88 m long;
  - motion at 45 degrees on the night side, six pictures 1/30 s apart: the lit picture changes by 0.08 to 0.10 a
    frame and the total brightness varies by 1 % (range 2.9 %), as tail first.
- **The one-frame flash** (the `high` profile, which multisamples; the launcher tail first on the night side,
  seen from three quarters downstream, sparks off): of 90 pictures 1/30 s apart, several showed a white dot with
  a blocky bloom halo at the same place beside the hull, each for one frame, 22 frames apart in one pair. It is
  the interpolation overshoot of section 6. With centroid sampling and the clamps, 90 more pictures of the same
  view show none. The `low` profile turns the game's anti-aliasing off, which is why only the independent pass
  had seen it; players with the game's default graphics would have.
- **Without the sheath's own trails, and with the smoother column** (the `high` profile, 2560x1440; the launcher
  on the night side tail first, at 45 and 90 degrees, nose first and nose first at 30 degrees, from the side,
  from three quarters upstream and downstream, and from above): compared on the same paused frame by hot reload,
  the picture without the trails differs little, and at twice the size the column's outline is soft where it
  had stepped, straight-edged bands. `flexo-1i` at the `low` profile, as above: the craft's structure shows
  through, each windward module carries its own shock cap, and the spikes and sheets between modules are gone.
  `smoke`, `entry-conditions`, `entry-motion` and `launched-design` pass on this build.
- **Rounding of wide panels** (5.1; `low` profile, 60 km and 7 km/s, tail first, at 45 and 90 degrees in pitch
  and 90 in yaw, from the side, from above and from three quarters upstream and downstream). `flexo-1i` (panels
  4.86 m, rounding 1): seen from upstream flying broadside, the shock caps that were crystals of flat facets
  with bright straight outlines are soft lobes; the other views keep their look. `purrpose-two-2a` (17 932
  vertices, panels 4.81 m, rounding 1): every windward module carries its own cap, the streamers leave each
  module and merge into the column at every attitude, no gap and no straight edge. The launcher reports panels
  of 0.92 m and rounding 0, and looks as before at 45 degrees.
- **The cost on the station.** The game alone loads the GPU fully there (19 W with the effect on or off), so the
  frame rate shows it instead: uncapped, 40.8 frames a second with the effect against 42.1 without, tail first
  from the side, and 40.3 against 41.9 close and downstream of the broadside station; about 0.8 ms a frame. The
  frame hook's CPU time: 0.011 ms on average. The bake of its mesh takes 260 ms on a worker.
- **A second independent pass** (a separate agent given the task and not the author's conclusions, after the
  rounding of wide panels; 1083 pictures). The launcher, `flexo-1i` and `purrpose-two-2a`, each held at 60 km and
  7 km/s unless it says otherwise: 13 attitudes (pitch 0 to 135, yaw 45 and 90, pitch with yaw and with roll,
  nose first) from four views each; altitudes from 95 to 35 km and speeds from 2.7 to 10.5 km/s, day and night;
  cameras from 0.8 to 6 radii away, from above, from inside the wake and from straight downstream; pitch in
  steps of 1 to 5 degrees from 0 to 90; every look setting at its ends; and at the `high` profile 90 pictures
  1/30 s apart of each craft. It reported no renderer failure, no error of the mod in the logs, no isolated
  point flash and no black blotch. What it found wrong and what became of it:

  - The station's column jumped as the craft turned and stood off behind a dark band at `trailLength` 0.5;
    its head stood apart from the craft at 90 degrees of yaw. Fixed: the next entry.
  - The column's outline was made of flat panels with straight edges that changed in every frame, and showed
    as flat sheets from above and from behind. Fixed: "The column's flat panels" below.
  - The sparks started at more than half their full rate where the glow goes out. Fixed: below.
  - Left as they are, in the list after this one: the pink film and bright rim on every edge of the hull, which
    the hull glow and light settings do not change; white at 10.5 km/s; a pink head with a peach wake between
    75 and 45 km; a combed look to the wake's streaks; the glow next to the hull nearly still while the far
    wake churns, the reverse of the recordings.
- **Where the wake starts on a turning craft** (2; `low` profile, night side, 60 km and 7 km/s, held). The second
  independent pass found the station's column jumping: its start moved 36 m between 40 and 41 degrees of
  pitch, and stood off below the broadside station behind a dark band at `trailLength` 0.5. With the start
  measured from all sheltered surfaces: `purrpose-two-2a` at 0, 20, 33, 38, 40, 41, 43, 60 and 90 degrees of
  pitch from the side, the column starts among the modules at each and moves evenly from one to the next (the
  reported rise goes 96.6, 94.7, 91.7 m over 40, 41, 43 degrees); broadside at `trailLength` 0.5, 1 and 2 the
  column is attached at all three; at 90 degrees of yaw seen from above the bright head with a gap behind it is
  gone; tail first from three quarters downstream the column covers the lower boom it used to start behind. The
  launcher at 0, 20, 45, 70 and 90 degrees from the side and from three quarters downstream, and `flexo-1i` at
  0, 20, 30, 35, 60 and 90 from the side, look as they did. On `flexo-1i` in 2 degree steps from 0 to 40 the
  rise still moves by up to 8 m in a step (26 to 19 to 11 m over the first 4 degrees, 8 to 31 m between 24 and
  32), without a jump: a far part of a long craft swinging through the rim of the wake's ellipse.
- **The column's flat panels** (2; the `high` profile, 2560x1440, the launcher tail first at 60 km and 7 km/s
  on the night side, sparks off, seen from three quarters downstream at three radii; 90 pictures 1/30 s of the
  effect's clock apart, the same run as the second independent pass made). That pass found the column's outline
  made of flat translucent panels with straight edges up to 240 pixels long that changed shape in every picture,
  worst next to the hull. With the lattice of 32 by 48, the tongues several streamlines wide and the shape read
  at each point's own distance: the same view shows curved, soft-edged folds in every one of the 90 pictures and
  no straight edge. The pictures still differ from one to the next as much as before (mean difference between
  consecutive pictures 0.187 of the brighter one, against 0.175): that is the speed of the bulges, the tongues
  and the surges, which was asked for, and at 30 pictures a second it is more than a picture can follow.
  `flexo-1i` at 45 degrees from three quarters downstream, 40 pictures: the same. At the `low` profile the
  launcher broadside from above, at pitch 60 and yaw -30 from three quarters downstream, tail first from the
  side and from straight downstream at 0 and 45 degrees; `flexo-1i` in six views and `purrpose-two-2a` in six
  (side, above, three quarters upstream and downstream, at 0, 40, 45 and 90 degrees of pitch and 90 of yaw): no
  flat sheet and no gap. From straight downstream of the launcher flying tail first, with the camera inside the
  column, the nearest tube still shows a faint many-sided outline below the hull.
- **The cost of the finer lattice** (the launcher, `low` profile, 60 fps). The effect on against off, twice each
  per view, in watts of GPU power: tail first 0.9 and 0.4, broadside 1.7 and 0.6, close and downstream of the
  broadside hull 1.8 and 1.4, then 1.7 and 1.4 in a second round; the effect-off figure itself moved between 5.0
  and 7.7 W during the run, so these say only that the cost is of the size it was (0.5, 0.9 and 1.3 W). The
  lattice's own share, measured by hot-reloading a vertex stage that does 2.4 times the work: 0.3 and 0.2 W
  more in the close view, so about 0.1 W for the work it does now.
- **The sparks where the glow goes out** (4.4; `low` profile, the launcher tail first held at 35 km on the night
  side, the speed stepped down from 4500 to 2700 m/s with six seconds at each). The second independent pass
  found the sparks starting at more than half their full rate (0.55) at a brightness of 0.018, with hardly any
  glow to belong to. With the rate tied to the brightness: 0.58 at 3000 m/s (brightness 0.14), 0.54 at 2900
  (0.097), 0.41 at 2850 (0.073), 0.21 at 2800 (0.048), 0.10 at 2775 (0.034), 0.03 at 2750 (0.019), none at 2725
  (0.003, below the drawing line) and at 2700.
- **Other bodies** (`low` profile, the launcher, day side, held tail first and then at 45 degrees, seen from the
  side and from three quarters downstream; the altitude at each body is the one where the brightness is 0.7 at
  the speed given, found by bisection, or the lowest one tried where the air is too thin for that). The gas came
  from the game's equilibrium table for every one of them, with no fault reported, and the column and the
  streamers were attached at both attitudes on all of them.

  | Body | Speed, km/s | Altitude, km | Density, kg/m3 | Brightness | Spark rate | Colour of head and wake |
  | --- | --- | --- | --- | --- | --- | --- |
  | Venus | 11 | 109.2 | 6.0e-6 | 0.70 | 0.03 | violet |
  | Earth | 7.5 | 55.4 | 5.3e-4 | 0.70 | 1 | pink head, peach wake |
  | Mars | 5.8 | 31.9 | 8.0e-4 | 0.70 | 1 | blue-white |
  | Io | 8 | 2.5 | 6.8e-9 | 0.12 | 0 | faint violet-blue; the hull is not hidden |
  | Jupiter | 47 | 243.7 | 1.1e-6 | 0.70 | 0.36 | white with a pink edge |
  | Saturn | 27 | 282.3 | 7.5e-5 | 0.70 | 1 | magenta |
  | Titan | 6 | 503.9 | 3.4e-6 | 0.70 | 0.001 | violet |
  | Uranus | 22 | 77.4 | 1.9e-2 | 0.71 | 1 | pink-white |
  | Neptune | 25 | 220.0 | 4.8e-5 | 0.70 | 1 | pink-white |
  | Triton | 6 | 3.6 | 8.8e-5 | 0.51 | 0.55 | salmon |
  | Pluto | 10 | 7.5 | 4.4e-5 | 0.57 | 0.81 | pink-white |

  The colours are what the pictures show, not checked against anything. Nobody has judged whether a body's
  colour is right; the same pink-white on three of them is the emission of hot hydrogen and nitrogen saturating.
- **The stored scenarios after all of the above** (`low` profile): `smoke`, `entry-conditions`, `entry-motion`,
  `entry-flight` and `launched-design` ran with every expectation met, and again, with `large-craft`, after the
  change to the column's outline below, and once more, with `trail-length`, after the change to the trail-length
  setting.
- **The large craft from the repository's own files** (`large-craft.json`; `low` profile, night side, 60 km and
  7 km/s, each craft launched from its design and held tail first, at 45 degrees of pitch and broadside, seen from
  the side). Run in an instance deployed from `tests/game/vehicles` with no mod but this one. `flexo-1i`: 428
  parts, a mesh of 19 027 vertices with panels of 4.86 m and rounding 1, the wake starting 13.5, 27.0 and 16.2 m
  along the flow. `purrpose-two-1a`: 4310 parts, 17 929 vertices, panels of 4.81 m, rounding 1, the wake starting
  83.5, 50.0 and 13.4 m along. 123 steps in 36 s, every expectation met in two runs; the column is attached to the
  craft in all six pictures.
- **A third independent pass** (a separate agent given the task and not the author's conclusions, after the three
  fixes above; about 300 pictures in 37 minutes of game time, `low` profile unless it says otherwise, night side,
  60 km and 7 km/s held unless it says otherwise). The launcher in 12 attitudes, `flexo-1i` in 11 and the station
  (`purrpose-two-1a`) in 10: nose first,
  roll with pitch and yaw together, 2 to 8 degrees, 88 to 93, 115 to 165, each from three to five cameras. Pitch
  sweeps in steps of 0.5 or 1 degree: `flexo-1i` 0 to 5 and 30 to 60, the station 6 to 22 and 82 to 98, the
  launcher 0 to 6 and 134 to 150. Thirty frames 1/30 s apart of each craft, and four each of the launcher and
  `flexo-1i` at the `high` profile. `trailLength` 0.5, 1 and 2 and quality Low and High on `flexo-1i`,
  `trailLength` on the station. The onset from 97 to 80 km, the fade at 35 km from 3300 to 2650 m/s, and a whole
  deceleration of the launcher from 75 km with the attitude held at 15 degrees and time at 4x. The launcher at an
  angle over Mars, Venus, Jupiter and Titan, `flexo-1i` over Mars. The wake stayed attached in every attitude and
  on every body, no sweep showed a jump in the numbers or the pictures, every block its flash measure flagged
  was a spark, and the renderer reported no failure. What it found and what became of it:

  - The glow of the column's outer sheets often ended at a hard edge, straight or stepped, and sheets seen
    edge-on showed as thin dashed lines: on all three craft, in a third to half of the frames from 2.5 radii,
    and as straight lines at the `high` profile too. Fixed: the next entry.
  - At `trailLength` 0.5 the station at 30 degrees of pitch and 20 of roll keeps little of its wake: next to the
    hull the picture is a third as bright as at 1, where `flexo-1i` loses a sixth. The column's brightness runs
    along each streamline's own length, so half the length brings the bright part twice as close to where the
    streamline starts, and on this craft at this attitude the streamlines start along a slant 108 m deep (three
    major semi-axes): the bright part of many of them now lies inside the craft's own length. Fixed: "The
    trail-length setting below 1", below.
  - At the fade the sparks keep their full rate down to a brightness of 0.1, by when the glow is faint: at 35 km
    and 2950 m/s they are the most prominent thing in the picture. Left as it is (a matter of taste; in the list
    below).
  - Numbers that wobble without showing: on `flexo-1i` the wake's start slides 16 m between 0 and 3.5 degrees of
    pitch (smoothly), and `gather` goes up and down by 0.05 between 36 and 40 degrees; on the launcher between 2
    and 3.5 degrees the ellipse's axes are nearly equal and swap, so the slopes change sign while the start moves
    0.2 m.
  - Not covered by that pass: a deceleration of `flexo-1i`; the station at `high`, on other bodies and at quality
    Low and High; daylight; views from below and from beyond 4 radii; sweeps in yaw or roll; cost.
- **The column's hard outline** (2; the same frozen frames with the old and the new shader, swapped by
  `shader.reload` with the simulation paused, stepping the effect 1/30 s between pairs). The launcher at 25
  degrees of pitch and 30 of roll from 2.5 radii, 10 pairs at `low` and 4 at `high` (2560x1440); `flexo-1i` at 40
  degrees, 6 pairs; the station at 30 degrees of pitch and 20 of roll, 6 pairs. Where the old picture has a
  stepped or straight edge from glow to black, or a thin bright line along a fold, the new one fades over several
  pixels and the line is gone; elsewhere the pictures are the same, and the mean brightness of the whole picture
  is 0.99 of what it was on all three craft. A cheaper form that asked only the four neighbours already worked
  out left a faint line in one of the three frames looked at closely and was dropped. Cost: GPU power at 60 fps with the old and the new
  shader alternating gave +0.75, +0.28 and +0.30 W in one run and +0.4, -1.0 and +1.5 W in another, so the
  measurement does not resolve it; from the earlier test of the lattice (2.4 times the vertex work for 0.2 to
  0.3 W) the two extra points should cost under 0.1 W.
- **The trail-length setting below 1** (2; `low` profile, night side, 60 km and 7 km/s held, sparks off; the same
  frozen frames with two shaders swapped by `shader.reload`: the one that cuts the trail and one that reads the
  cut as none, which squeezes the trail as before). The station at 30 degrees of pitch and 20 of roll from
  150/20/3, 90/10/3 and 90/10/8 (azimuth, elevation, radii), `flexo-1i` at 40 degrees and the launcher at 25
  degrees of pitch and 30 of roll from 140/20/2.5 and 90/10/5, at settings of 1, 0.5 and 0.25, and both of the
  latter at 2; the launcher at 0.1 and 0 as well.

  - At 0.5 and 0.25 the squeezed trail is a thin, dim column and the cut one is the trail of setting 1 ended
    sooner, bright next to the hull and fading out softly at the cut on all three craft. Mean level of the whole
    picture, of 255, at 1, at 0.5 squeezed and cut, at 0.25 squeezed and cut: the station from 150/20/3 28.4,
    16.6 and 20.9, 13.7 and 17.1; `flexo-1i` from 140/20/2.5 48.0, 29.9 and 42.4, 18.3 and 33.6; the launcher
    from 140/20/2.5 39.5, 24.9 and 38.1, 15.8 and 28.7.
  - At 1 and at 2 the two shaders give the same picture: on the launcher from one camera not a pixel differs,
    and in the other views between 70 and 1561 of two million pixels differ, by 1 or 2 levels of 255 for all but
    a few and by 8 at most. In the two views mapped (the station and `flexo-1i` from the side) those pixels lie
    along the planet's limb, where the game's own picture differs from shot to shot, and not in the glow. So
    the look at the default setting is what it was.
  - At 0.1 the streamers are shorter than they are wide and show as short dashes across the flow, as they did
    before the change (then as thin slanted lines). At 0 nothing trails and the hull's own glow is all there is.
  - `tests/game/scenarios/trail-length.json` holds the launcher at this condition and reads the state at 1, 0.5,
    0.25 and 2: wake 176, 88, 44 and 352 m long, streamers 19.8, 9.9, 4.9 and 39.5 m, cut 0, 0.5, 0.75 and 0.
  - Not looked at: the `high` profile, daylight, other bodies, quality Low and High, a craft slowing down.
- **The Mods > Sky Fawkes menu** (5.4; `low` profile, StarMap 0.5.4, the scene the game starts in). The menu
  was opened and clicked with the bridge's `ui.pointer`, which sends pointer events to the game's ImGui; no hand
  was on the mouse. `tests/game/scenarios/mods-menu.json` repeats all of this except the shared menu.
  - Alone: the bar shows File, Universe, View, HUD, Mods; a click on Mods shows one entry, "Sky Fawkes", with a
    submenu arrow; the pointer on it opens "Enabled" with a tick and "Settings" without one.
  - A click on Enabled closed the menu and `skyfawkes.state` gave `enabled` false; reopened, the entry had no
    tick; a second click gave true. A click on Settings gave `settingsWindow` true and the window "Sky Fawkes |
    Settings" was in the picture; reopened, Settings had a tick; a second click closed the window.
  - With the game's "Auto-Hide Menu Bar" setting on (set through `reflect.set`): the bar was not drawn with the
    pointer in the middle of the window and was drawn with it on the top line; with Mods clicked and the
    pointer moved down onto "Sky Fawkes" the bar and the submenu stayed for the 60 frames waited, and a click on
    Enabled worked.
  - Shared: in a build made for this test only, the mod also registered a plain entry with StarMap's menu
    service, standing in for another mod. Mods then showed that entry and "Sky Fawkes" below it in one menu;
    the submenu opened and Enabled worked from it; a click on the other entry ran its action.
  - Earlier, when the mod had two plain entries registered with StarMap's service, this document said the game
    hides its menu bar until the pointer is at the top of the window. That holds only with "Auto-Hide Menu Bar"
    on; the test instance has it off, and its bar is in every picture taken with the interface.
  - All eight stored scenarios ran on this build with every expectation met and no exception in the logs.
- **After the rename to Sky Fawkes** (`low` profile). The harness installed the mod as `sky-fawkes` and removed
  the folder of the old id from its instance; the mod loaded and came up ready with its two Mods menu entries;
  all seven stored scenarios ran with every expectation met, once after the rename and once after the shaders'
  identifiers changed their prefix; `shader.reload mod=sky-fawkes` reloaded the seven shaders; the logs of the
  runs held no exception. Without the game: each of the seven shader stages, compiled in both macro variants
  from the sources before the rename and from the sources after it and stripped of names, is the same file byte
  for byte, so the rename changed no shader code.
- **Colour over altitude** (held engines first on the night side): pink head and pink wake at 98, 92 and 86 km
  and 7.4 km/s; a salmon-orange wake at 75 km; white head and cream wake at 60 km and 10.5 km/s.
- **Cost.** Average GPU power at 60 fps, 1920x1080 framebuffer, `low` profile, camera three body radii from the
  vehicle at 60 km and 7 km/s: 6.0 W with the effect off, 6.9 W with it on. The reworked wake shader against the
  one before it (same scene, hot-reloaded): 6.91 W against 6.90 W. Sparks on, off, and doubled at High quality:
  6.7 to 7.1 W, which is the scatter of the measurement. The frame time cannot show any of this here (the game
  stays locked to the display).

  With the streamers (the launcher, another run; the effect-off figure moves by up to 0.8 W between views and
  runs, so only differences within a run count): tail first 8.1 W on against 7.6 W off; broadside 8.5 to 8.6 W on
  against 7.2 W off. With the camera 1.5 radii away and downstream of a broadside hull, where the wake fills
  much of the picture, 10.1 W on against 8.0 W off; the streamer draw alone, switched off and on by hot reload in
  that view, 9.9 W against 10.0 W. So the streamers cost about a tenth of a watt and the close-up cost was the
  column's and the sheath's overdraw, as before them.

  Without the sheath's own trails (another run): the launcher tail first 6.1 W on against 5.6 W off, broadside
  6.4 W against 5.5 W, close and downstream 7.3 W against 6.0 W. The effect's cost fell from 1.4 to 0.9 W
  broadside and from 2.2 to 1.3 W close up; those stretched triangles were most of the sheath's fill.
  `flexo-1i` (38 046 triangles in the sheath), camera two radii away: tail first 9.2 W on against 7.7 W off, at
  45 degrees 9.7 W against 7.7 W, close and downstream 8.4 W against 6.8 W, and 9.3 W there at High quality. The
  frame hook's CPU time with that craft: 0.013 ms on average, 0.036 ms at most in a second.

Seen in those pictures and not yet acted on:

- At about Mach 8 and 30 km the brightness is 0 and nothing is drawn although the wall is near 1300 K, so the
  hull's own glow disappears together with the plasma.
- At 15 degrees angle of attack, close-ups at twice the resolution show dark patches in the sheath that follow
  the aero mesh's panels.
- Saturation. At 60 km and 10.5 km/s everything near the hull is white; a kitten on EVA is a white egg at any
  condition; the shock caps of `flexo-1i`'s windward modules clip to white at 7 km/s.
- The shock caps of the two large craft stand where the aero mesh is, which is metres clear of the visible hull
  around parts whose colliders are much larger than what is drawn (reels, trusses, ring segments). The glow of
  the skin layer floats there too.
- Thin air. At 85 km the sheath is an even matte pink that shows the mesh's flat panels, and the wake at an angle
  is an even pink band with faint stripes.
- One frame of dark blotches on the hull's glow in a strip at the `high` profile (the independent pass): the
  fast streak pattern of the skin layer opening over a dark hull, not a fault in the picture. Not changed.
- Where the visible hull stands further out than the skin layer's lift, the hull hides the skin and the tanks of
  the launcher show dark patches in their glow at 45 degrees. Raising the lift from 3 to 10 cm shrank them.
- `flexo-1i` broadside seen from above, with the camera two radii away: the far streamers read as a fan of
  straight rays.
- Pieces of a broken-up vehicle go dark below about 30 km while still fast (the first item above, seen again).
- From the second independent pass. A pink film covers the hull with a bright rim 12 to 16 pixels wide on every
  edge of its outline, at `hullGlow` 0 and with the light off as well: it is the sheath's skin and innermost
  shells, not the hull's own glow. Between 75 and 45 km the head is pink and the wake peach, two colours with
  no blend between them. The wake's streaks are even and parallel enough to look combed. Next to the hull the
  glow hardly moves while the far wake churns; the recordings show the reverse, and the wake's speed was asked
  for. With the camera inside the wake a dark wedge with a straight edge crosses the picture (it may be the
  planet's edge). At 0.8 radii from `flexo-1i` the shock cap is a flat pink plate with a stepped outline. Seen
  from straight downstream the wake is about half as bright as from the side. The station by day at 90 km wears
  a flat salmon curtain. A vehicle parked in orbit stays in `skyfawkes.state` with `secondsSinceNeeded` 0.
  Not looked at by that pass: a kitten on EVA, the fade on the two large craft, and a craft slowing down on its
  own.
- From the third independent pass. At the fade the sparks outlast the glow: full rate at a brightness of 0.1. On the station the upper boom and the upstream
  modules trail little glow and the column hangs below the boom, and on `flexo-1i` there is a dark stretch
  between the front module and the next: those surfaces are sheltered by other parts. The white root of the
  launcher's wake swells and shrinks fourfold in area between consecutive frames, which is the motion asked for.
  The first picture after `vehicle.spawn`, `vehicle.control` or a `camera.orbit` given while paused is taken
  from a different camera angle than the ones after it (the game or the harness, not the mod).
- **A capsule, heat shield first** (`capsule.json`; the design `simple-capsule-1`, five stock parts, kept in
  `tests/game/vehicles`; held at 60 km and 7 km/s on the night side and paused; `low` profile, and once at
  `high`). The user's report was a row of hot spots along the capsule's side, each the start of a trail, where a
  smooth stream from the heat shield was expected. In the game it was found by drawing the same paused frame
  with the streamer draw switched off (a shader hot reload): without the streamers the side shows one stream
  from the shield's shoulder back; with them, a fan starting at every root along the side wall. With the wall
  rule (2, *Walls*) the state reads 64 roots 0.58 m apart, 53 of them walled, and the four pictures from the side
  show the stream from the shoulder and no row of starts; the streamers that remain are a soft glow at the
  capsule's rear end. Heat shield last, the shield is the base and sheds over its whole face. The mesh bakes in
  21 to 23 ms, as before.
- **The capsule off the flow** (single commands, `low` profile, from the side and from above, paused): at 15, 30,
  45 and 60 degrees of pitch. At 30 degrees the same frame was drawn with the openness blended by the squares
  and by the fourth power (a hot reload between the two pictures): the difference is light taken away over the
  side wall and none added anywhere. `capsule.json` keeps the two views at 30 degrees. At 45 and 60 degrees the
  lee side sheds along its length, as a base does.
- **The other vehicles with the wall rule** (`low` profile): `smoke`, `entry-conditions`, `launched-design`,
  `trail-length`, `entry-motion`, `entry-flight` and `large-craft` were run again and pass with their
  expectations unchanged; `mods-menu` was not run again. The launcher has 306 of its 384 roots walled,
  `flexo-1i` 359 and the station 334 of 384 each. Their pictures at the stored views (the launcher engines first
  at 60 km and at 25 degrees of pitch with 30 of roll; the two large craft tail first, at 45 degrees and
  broadside) were put beside those taken before the change and are the same in character. Those views are from
  five radii or more; nothing closer was compared.

- **What the effect costs, in frame time** (the launcher `Rocket`, `low` profile, held at 60 km and 7 km/s on
  the night side and paused). From here on cost is the time it adds to a frame; the watt figures above are the
  records of earlier runs. The game's window is set to 2560 x 1052 points, a framebuffer of 5120 x 2104, so that
  the GPU and not the display sets the frame rate (65 to 68 frames a second), and `bridge.frameTimes frames=240
  uncapped=true` gives the frame time. One reading drifts by 0.1 to 0.5 ms within minutes when anything else
  uses the machine, which a video and a screen-sharing program did during these runs, so every figure is the
  median of the differences of two states switched back and forth eight times; a single difference lay within
  0.3 ms of its median. Effect on against off, in milliseconds a frame, the build before this work (`4e43c9e`)
  and the one after it, each in a session of its own:

  | View | Before | After |
  | --- | --- | --- |
  | Broadside, camera 1.5 radii away and downstream (pitch 90, azimuth 150, elevation 10) | 3.22 | 2.02 |
  | 45 degrees to the flow, 2 radii (azimuth 95, elevation 5) | 1.84 | 1.34 |
  | Tail first, 3 radii (azimuth 95, elevation 5) | 1.00 | 0.71 |
  | Broadside as above, Intensity 0 with the hull still hot (the hull's glow alone) | 2.98 | 0.09 |

  A second session of the build after gave 1.86, 1.42, 0.73 and 0.14. At 1920 x 1080 the frame rate is the
  display's, with or without the effect, so nothing was measured there; the parts of these costs that are work
  per pixel are about a fifth of the above at that size, by the count of pixels.
- **Where that went** (a build with a switch between the old way of drawing and the new, since removed; the same
  paused frames, an earlier session in which readings repeated within 0.02 ms). Frame time with the old shaders
  and draws, then with each change added: broadside 17.30, with the wake's lattice indexed 17.22, with the
  streamers' noise tables 16.37, with the pixels that add nothing left out 16.29; at 45 degrees 16.05, 15.96,
  15.42, 15.37; tail first 14.60, 14.49, 14.47 (the last step was not measured there). The hull's glow alone:
  17.68 and 14.81, with one draw recorded in place of three. The streamers' vertex stage does more than it did
  and costs the same: with the camera 80 radii away, where nothing is left but vertex work, the old and the new
  streamer shaders switched ten times differ by a median of 0.000 ms (-0.05 to +0.04).
- **That the picture is the same** (the same paused frame drawn with the old shaders and the new by a hot reload,
  full-size pictures of 10 772 480 pixels compared pixel for pixel, with two pictures of the same shaders as the
  measure of what differs anyway). The indexed lattice: no pixel differs. The pixels left out: none. The
  streamers' tables: 3 pixels differ by one step of 255 in the close broadside view, 2 of them because the old
  shader read values that are constant over a streamer through interpolation and one from the rounding of
  arithmetic done in another order; none differ broadside from 6 radii or at 20 degrees of pitch from 2.5. In
  four views with the planet's limb in the picture (0, 45, 135 and 180 degrees of pitch) two pictures of the
  same shaders differ in 600 to 4500 pixels along the limb, old against new is at that level, and away from the
  limb 7 to 22 pixels differ by one or two steps, which cannot be told from the limb's own. What the bake and
  the footprint make was not compared by picture: `tests/core` compares their bytes with what the routines they
  replaced make.
- **The main thread** (`debugTimings` on, averages over 600 to 900 frames; `hook-cost.json` keeps the first three
  as expectations). With nothing glowing, the launcher on the pad and one more vehicle: the frame hook takes
  0.0022 to 0.0025 ms before this work and 0.0016 to 0.0027 ms after it, which these readings cannot tell apart:
  on a quiet machine the idle hook was at two microseconds already. The light and draw hooks take nothing. With
  twelve capsules parked in orbit as well: 0.0020 to 0.0024 ms after, not measured before. With the launcher
  parked in orbit and its hull still cooling (the idle part of `hook-cost.json`): 0.0055 to 0.0062 ms while the
  check of the pipelines followed whether an effect existed, 0.0040 in one run now that it follows whether
  anything was submitted. The time is cache misses more than instructions: while another program was compiling
  on every core the same hook took 0.007 to 0.012 ms, and timers inside it gave 0.0007 for the settings and the
  simulation step, 0.0043 for the check of the pipelines, 0.0019 for two vehicles and 0.0003 for bakes and
  sweeping; that check is the one now made in one idle frame of eight. Glowing: the frame hook 0.0083 ms before
  (one reading) and 0.0105 to 0.0118 after, where the time after also holds the reading of the thread's
  allocation counter and the closing of the frame's record, which exist only while the timings are on; the light
  and draw hooks 0.019 to 0.025 ms (not measured before). The hooks
  allocate nothing: 0 bytes over 600 to 900 frames idle, glowing, and with 14 vehicles; 123 kB once in the first
  frames after the game starts; 5.3 kB once, with a peak of 0.12 ms, a second after a setting is changed (the
  settings file).
- **Turning a large craft** (`flexo-1i`, 19 027 vertices, held at 60 km and 7 km/s and turned a degree at a time,
  a hundred times): the footprint is worked out again at every half degree, and the frame hook's peak in those
  frames was 0.25 to 0.29 ms with the three separate passes and is 0.20 to 0.22 ms now.
- **Mesh uploads** (the launcher, the capsule and `flexo-1i` baked again and again by changing the Quality; the
  two large craft in `large-craft.json`). While the upload was waited for, timers gave the wait 0.17 to 0.61 ms,
  and 9.6, 11.6 and 17.4 ms for three uploads in about 45, each the first after a craft had been launched and
  placed. Now starting an upload takes 0.03 to 0.12 ms, and 1.1 ms at the longest in each of two runs of
  `large-craft.json`; every one of more than 60 was handed to its effect in the next frame
  (`meshBakes.uploadFrames` 1), the station's among them. A copy that takes the GPU longer than a frame was not
  seen.
- **Bakes** (`bakeMilliseconds`, on a worker, so none of it is frame time): the launcher 16 to 25 ms before and
  12 to 23 after; the capsule 4.8 to 5.4 and 3.0 to 5.2; `flexo-1i` 122 to 125 and 71 to 74, and 92 for the
  first of a session; the station 104 for its first, not measured before.
- **The stored scenarios on the build after this work** (`low` profile): `smoke`, `hook-cost`, `capsule`,
  `entry-conditions`, `entry-flight`, `entry-motion`, `launched-design`, `mods-menu`, `trail-length` and
  `large-craft` pass with their expectations unchanged, twice: once before the last two changes (the check of
  the pipelines following what was submitted, a world reset disowning uploads under way) and once after. `hook-cost.json` is new: 0 bytes allocated over 600
  frames with nothing glowing and over 600 with the launcher glowing, the light and draw hooks at 0 with nothing
  submitted, and one draw with the Intensity at 0 under a hot hull.
- **The rows in the game's profiler** (3.1; `low` profile, the launcher held at 60 km and 7 km/s on the night side,
  paused, broadside from 1.5 radii; `game-profiler.json`, 44 checks, and the same by hand). With the Profiler
  window open, at a 5120 x 2104 framebuffer, the GPU row `Sky Fawkes Plasma` averaged 1.67, 1.87 and 1.87 ms over
  the profiler's 300 frames, in a GPU frame of 18.1 ms, where the effect on against off adds 1.85 to 2.02 ms to
  the frame time in three sessions: on this driver the row is what the effect costs the GPU. The main-thread rows
  were `SkyFawkes.Frame` 0.021 to 0.034 ms, `SkyFawkes.Lights` 0.002 to 0.005 and `SkyFawkes.Draw` 0.043 to 0.075,
  0 bytes allocated, more than the mod's own timings give (frame hook 0.011) because the game's profiler and its
  window run in the same frames. The pictures show the rows in the window's CPU statistics and the GPU block
  beside the game's passes. With the window closed: the reading of the profiler's flag, switched on and off six
  times in one session of a scratch build, changed the idle frame hook by a median of -0.0001 ms (-0.0034 to
  +0.0006); with the launcher glowing, all four checks switched off and on six times changed the frame hook by
  +0.0009 ms (-0.0021 to +0.0025) and the light and draw hooks by -0.0013 (-0.0089 to +0.0071), together -0.0007;
  and the effect on against off cost 1.85 ms in the broadside view. Across separate sessions the idle hook's
  average moves between 0.0045 and 0.0093 ms with the build before the rows and the build with them alike, more
  than a build changes it, which is why the comparisons were made in one session. On that day every hook time
  was about three times what the same build gave the day before (idle 0.007 against 0.002, glowing 0.034 against
  0.011), with both builds: the machine, not the change.
- **The motion at the game's speed** (2, Motion; `low` profile, the launcher held at 60 km and 7 km/s on the night
  side; `animation-speed.json`, 78 steps). Set to 1x, 0.25x, 4x, 10x, 50x, 1000x and paused, the clock's rate
  measured over a second of real time was 1, 0.25, 3.99, 9.96, 10, 10 and 0 seconds of motion per second, the
  game reached 0.9997 to 1 of the speed it was set to throughout, and the effect was drawn at every speed. The
  picture at 10x is the effect as at 1x with a hotter hull, which heats in game time. On the same build `smoke`,
  `hook-cost`, `game-profiler`, `capsule`, `entry-conditions`, `entry-flight`, `entry-motion`, `launched-design`,
  `trail-length` and `large-craft` pass with their expectations unchanged; `hook-cost` gave the idle frame hook
  0.0102 and 0.0071 ms in two runs and the glowing one 0.025, 0 bytes, within what the build before gave on a
  busy machine (0.0045 to 0.0093 idle). `mods-menu` failed in 3 of 6 runs, in different steps (a click on Mods
  that did not open the menu, a click on Enabled that did not take), where the build before passed 3 runs of 3
  in the same hour. The change reads two numbers of the game's in the frame hook and nothing on the menu's
  path; a real pointer over the window spoils that scenario (`harness/docs/HARNESS.md`), and whether one did
  here is not known.
- **The settings fields, larger values and the gas body** (5.3, 5.4; `low` profile, the launcher held at 60 km
  and 7 km/s on the night side). `settings-fields.json` (128 steps) works the window with the pointer and
  `ui.keys`: Intensity double-clicked and 6.5 typed gives 6.5, 25 typed into Trail length gives 10, Hull glow
  dragged 100 points from 1 gives 2, 10 typed into Debris gives 10, 3 typed and left with Escape leaves it at 10,
  and Mars picked from Diagnostics > Gas from gives Mars's gas over Earth; the pictures show the fields and the
  open list. With debris at 10 the spark rate was 7.5 to 9.4 against 0.3 to 0.9 at 1, and the launcher's wake
  311.7 m at a trail length of 1 and 3117.1 m at 10. One paused frame at debris 1, 3 and 10: rate 0.33, 0.99 and
  3.31, 96, 288 and 960 spark instances, 4, 5 and 7 draws in the frame (one, two and four spark draws); there are
  visibly more streaks at each step. Before the extra spark draws, when the slots stopped at the launcher's 256
  emitters, 10 showed hardly more than 3. `gas-body.json` (145 steps) gives each of the eleven bodies with an
  atmosphere in turn, the state naming that body's mixture with the flight still Earth's, and a picture of each:
  B 0.97 for Venus's gas, 0.66 Earth, 0.96 Mars, 0.81 Io, 1 Titan, 0.68 Triton, 0.76 Pluto, and 0 for Jupiter,
  Saturn, Uranus and Neptune, whose hydrogen and helium reach a shock of 2000 to 2200 K at 7 km/s against 6100 to
  6400 K for the rest. The colours: Venus, Mars and Io blue-violet, Titan and Pluto violet, Earth and Triton pink.
  An unknown body is refused with the list, and `""` gives each vehicle its own again. On the same build all
  fourteen scenarios pass, `mods-menu` among them, and `hook-cost` gave the frame hook 0.0039 ms idle and 0.011
  glowing, 0 bytes.
- **The streamers' noise tables for each quad** (2, "Where the noise is worked out"; `low` profile, the launcher
  held at 60 km and 7 km/s on the night side and paused). Tables taken from the root covered 13 major semi-axes
  of streamer; at a trail length of 10 the launcher's longest streamer is 268 m, 24 semi-axes of 11 m, so its far
  half worked its noise out in full. Full-size pictures against the tables from the root: with eight layers of
  each pattern for each quad, at 1920 x 1080, 0 of 2.07 million pixels differ at a trail length of 1 and 6, by
  1/255, at 10; with the five and seven kept, at 5120 x 2104, 14 of 10.8 million differ by 1/255 at 1 and 0 at
  10. Two pictures of the same shaders: 0. The frame time
  did not move: at a trail length of 10, in a view from 25 hull radii with the whole trail on screen, -0.008 ms
  (the effect costs 0.21 ms in that view); from 2 radii, at 1 and at 10, +0.004 and +0.010 to +0.017 ms, and
  -0.015 with the two shader sets swapped, where two runs of the same shaders gave -0.002. Eight layers of each
  pattern for each quad gave +0.02 ms at 1 and were cut to five and seven. Kept because the tables now cover
  every trail the settings allow, not for speed.
- **The advanced look settings** (4.4, 5.3; `low` profile, the launcher held at 60 km and 7 km/s on the night
  side and paused). `advanced-look.json` (161 steps) sets each low and high: saturation 0 gives a grey shock and
  wake colour ([1, 1, 1]) at the same light, 3 a deeper one ([1, 0, 0.09] against [1, 0.23, 0.33]); trail
  brightness 0 and 3 give a trail radiance of 0 and 3 times 9.66 with the shock layer unchanged; the shock layer
  at 0.5 and 2 draws a standoff of 0.57 and 2.27 m for 1.13; streakiness 0 and 2 give a contrast of 0 and 1 for
  0.90; light strength 0 and 5 give a light of 0 and 5 times 7.25; spark brightness 0 draws no sparks, and
  brighter, longer and wider sparks and dots are drawn from as many slots; flow speed 0 and 4 give a scroll rate
  of 0 and 4 times 79.5 radii a second. After "Reset advanced look" every value of the state is what it was
  before, to the last digit. At the calibrated values the frame is the same, pixel for pixel, as before the
  settings (0 of 2.07 million pixels differ). The shock layer was first allowed up to 4: from 2.5 on its
  shells showed spikes and flat panels, so it stops at 2. The spikes were the shells' saw-toothed outlines
  (next entry, now gone); with them gone, 3 and 4 still stand off the launcher's nose and booster ends as flat
  panels with straight edges, so it still stops at 2. In the window (`settings-fields.json`, now 175 steps) Advanced look opens, 0.5 typed into colour
  saturation and 2 into spark size give 0.5 and 2, and "Reset advanced look" puts both back to 1 and leaves the
  debris value as it was. On the same build all fifteen scenarios pass (`advanced-look` new among them), and
  `hook-cost` gave the frame hook 0.0096 ms idle and 0.019 glowing, 0 bytes.
- **The shells' outlines** (2, Sheath; `low` profile, the launcher held at 60 km and 7 km/s on the night side
  and paused, chase view). Reported as three or four separate layers with hard edges, and sharp edges at the
  outer boundary, most visible with a thick shock layer. Drawing one draw at a time in the same frame put both
  in the shells: with them off, neither showed. Two causes. The spikes, a tooth at every other vertex along the
  boosters' windward edges, went away when the sharpness was left out of the standoff and not when the ripple
  or the windward and lee terms were: the vertex's own sharpness jumps between neighbours. The layers were each
  shell's outline, drawn at most of its brightness where the mesh's outline cut it off. With the averaged
  sharpness and the fade from the outline spread, at shock layer 1 and 2: no teeth, no stepped outlines, and
  the shells blend; the boosters' ends keep a softer trace of the stack at 2. A fade from a fixed facing (0.1
  to 0.3, 0.15 to 0.4, 0.2 to 0.55) left the coarse ends hard; one from the spread without the remapping took
  15 to 18 % of the light. As kept, the mean brightness of the region round the launcher is 69.9 against 76.0
  before at 1, and 78.7 against 86.8 at 2; the light that went was in the hard outlines and the bloom they fed
  (a picture of the difference shows it there), and a ramp of 0.1 to 0 kept only 0.6 more. The wake's
  patch is unchanged (158.7 to 161.4). The frame time did not move: +0.004 ms median over eight alternations
  at 2560 x 1052. `capsule`, `entry-conditions` and `large-craft` pass with their expectations unchanged, and
  their pictures (the capsule's heat shield, the large craft broadside and tail first) look as before with
  softer shell edges.
- **The harness's pointer and a resting mouse.** With the game window focused and the real cursor resting
  anywhere, `settings-fields` and `mods-menu` failed at nearly every pointer step: the game's ImGui backend sends
  the real cursor's position every frame while its window is focused and it has not seen the cursor come in
  (`KSA.ImGuiBackendGlfwImpl`), so each move of `ui.pointer` held for one frame. A bigger or narrower window did
  not help (resizing under a resting cursor sends no enter). `ui.pointer` now tells the backend the cursor is
  in (BRIDGE.md, "Menus and windows without a mouse"), and both scenarios passed in fresh games with the cursor
  resting as before (175 and 104 steps). This is most likely why `mods-menu` failed in half its runs on an
  earlier build (below, 9.2).
- **The plasma from the cabin (IVA)** (3, Draw hook). The capsule `simple-capsule-1` held at 60 km and 7 km/s on
  the night side, heat shield first, paused, seen from its seat; `low` profile, `high` (MSAA x2,
  `Program.IsRaytracingActive` false), and once `high` with `graphics.IVARayTracing` on (it read true). Reported:
  the windows showed no plasma. Draws switched off one at a time in the game showed why: the window glass, drawn
  before the translucency pass and writing depth, hid all of it, and the only draw that showed inside the cabin
  was the capsule's own wake column, over its far walls (the skin, shells, streamers and sparks did not). Each
  picture was compared with the same frame with the effect off, the plasma's light off, over the window opening
  (a mask of the plasma seen through it: 261 092 pixels at 1920 x 1080, 461 225 at 2560 x 1440). Before and
  after, on the final build: `low` +0.69 against +9.64 of 255 on average; `high` +0.70 against +8.69; ray
  tracing on +0.83 against +5.19. Before, 371 002, 395 243 and 440 467 pixels changed outside the opening, up to
  9 steps (the wake over the walls); after, only near it and by 1 to 4 steps, which is the game's bloom of the
  brighter window: with `GlobalBloom` and `ThresholdBloom` off (`high`) not one pixel changed outside it. The
  window frame itself takes no plasma (picture of the rim). Two pictures of the same state: 0 pixels. The
  plasma's animation differs from one launch to the next, so averages only compare within one session. With the
  light on the window gains as much, and the cabin is lit pink by the plasma's point lights as before (9.2).
  From outside the glass site draws nothing (`drawsBeforeGlassLastFrame` 0), and the frame with
  `InteriorViews` on and off differs as two pictures of one state do: at six chase angles (two of them again on
  the final build) 305 to 1964 pixels of up to 21 steps along the horizon at elevation 5, none at 40 and at -60. The frame has 4 draws from outside
  and from the seat, all 4 from the glass site in IVA, so none is drawn twice; `iva.json` (new, 46 steps)
  checks that in each profile. Frame time (2560 x 1052, paused, 8 alternations of 240 frames, `InteriorViews`
  off against on): +0.27 ms from the seat, where the plasma behind the window is now shaded; on the build before
  the last change, the whole effect cost 0.80 ms there (1.03 from outside) and the switch -0.03 ms outside. On the build with every draw of the camera's vehicle
  flattened, all fifteen stored scenarios pass (`capsule`'s optional last step failed only because the vehicle
  controlled before it was a capsule of the same name, which it replaced); on the final build `iva`,
  `hook-cost` (frame hook 0.003 ms idle, 0.011 glowing, render hooks 0.0245, 0 bytes) and `game-profiler`
  pass. Tried and left out: drawing every main view before the glass (from outside, glass between the camera and
  the plasma would then dim it; no difference was measured, but the interior view is the one that needs it); a
  cut in the wake shader at less than one major semi-axis behind where the column leaves the hull, which removed
  the intrusion too but changes a shader and the wake's look.
- **The window's glow and the cabin's light from the seat (IVA)** (2, view-dependent rules; 6, Lights). The same
  capsule and state as above. Reported: through the window the plasma was faint, and the light in the cabin did
  not vary. The window: with the wake's and streamers' rules for a camera outside switched off in the game one at a
  time, the wake tube's dimming and the near thinning were what left the window dark from the seat (the seat is
  inside the tube and within a body radius of the gas); from the vehicle's own cabin they are now off. Over the
  opening the plasma adds +142 of 255 on average (1 020 430 pixels at 3840 x 2104, `low`, the light off), against
  +9.6 before; from outside the picture is the old shaders' (A/B below). Looking out (`camera.turn` pitch 20, a
  new bridge command) the window is filled with the moving glow and its streaks. The lights: the capsule's two
  windows are one glass mesh, whose bounds centre on the wall between them; split by `WindowShapes` they are two
  windows of radius 0.195 m, 0.58 and 1.02 m from the seat (`skyfawkes.state` `renderer.windows`). With the
  vehicle's two lights the cabin was lit through its walls, the walls beside the window brightest; at the windows,
  without ray tracing, what faces a window is lit and the frame around it is not, and the window stays the
  brightest thing in view. With the game's ray tracing of the cabin on (the profile `high-rt`; the game's default
  is off), the vehicle's lights did not reach the cabin at all (the ray tracer takes its own list); now they do.
  The light the windows add below them, over the window's brightness (linear, the median of six moments): 0.121
  without ray tracing, 0.088 with it (0.308 before the gain of 0.25 was set; 0.073 with shadows). The flicker,
  from 40 frames 1/30 s apart: the cabin's light varies by 10% (standard deviation) and 9% from frame to frame
  without ray tracing, 17% and 14% with it, against the window's own 27% and 24%. Frame time (2560 x 1052, a
  render of 5120 x 2104, paused, 8 alternations of 240 frames; the previous commit's build against this one, each
  deployed in turn):

  | From the seat | previous | this |
  | --- | --- | --- |
  | Lights, without ray tracing (Cast light off against on) | +0.31 ms | +0.36 ms |
  | The effect without lights (Enabled off against on) | +0.72 ms | +0.68 ms |
  | Lights, with ray tracing | +0.82 ms | +1.03 ms |
  | The effect without lights, with ray tracing | +0.73 ms | +0.70 ms |

  In the ray tracer each window light with shadows cost 7.1 and 6.7 ms (two: 38.0 to 52.6 ms), both without
  0.29 ms, so they have none. From outside (chase camera, 4 radii) the previous commit's shaders against these:
  +0.000 ms, and the pictures differ by as much as two pictures of the old shaders do (3659 against 3729 pixels,
  up to 7 and 8 steps); the lights cost -0.007 ms there. `hook-cost` passes (frame hook 0.0085 ms idle, 0.020
  glowing, render hooks 0.033, 0 bytes); from the seat the render hooks take 0.035 ms on average with 0 bytes
  allocated over 604 frames. `iva.json` passes (66 steps; now also the window, the lit cabin, and no window
  lights from outside), and so do all sixteen stored scenarios on the final build, in one fresh `low` game.
- **Tried and left out, because the frame time did not move**: sharing the third lattice coordinate's hashes
  between the two noise lookups of a streamer that use the same one (0.00 ms); fragment stages built for each
  draw, without the branches of the others (0.03 to 0.05 ms, for one more asset a draw); leaving the scene
  target open instead of opening it again for the plasma (0.0); the plasma's two lights (0.04); half as many
  hashes in the wake column's sway (nothing once the lattice was indexed); working the streamers' tables out
  for one vertex of each triangle only (the stage costs nothing measurable as it is).

### 9.2 Open

- Frame time was measured on one machine (Apple silicon, MoltenVK) at one framebuffer size, with the launcher.
  Not measured: another GPU or driver, the two large craft, a vehicle in motion, more than one glowing vehicle,
  and 1920 x 1080, where the display sets the frame rate.
- A mesh upload that the GPU takes longer than a frame to copy was never seen, so the frames in which an effect
  goes on drawing what it drew before were not looked at; neither was a world reset or a shutdown with an upload
  under way.
- The build after the performance work was not compared with the one before it by picture across two sessions.
  The shader and draw changes were compared in one session (9.1); the changes on the CPU side rest on the byte
  comparisons in `tests/core`.
- That a rebake used to leave one frame drawn with the wake column alone (5.1) comes from reading the code. That
  frame was never caught in a picture, before the change or after it.
- How the motion looks under time warp, from 2x to the cap at 10x, where the sparks' flicker is faster than the
  frames, was not looked at, on screen or on video: only the clock's rate was measured (9.1). A simulation that
  falls behind the speed it is set to, which slows the motion with it, was not seen: the launcher kept up at
  1000x. Why `mods-menu` failed in half its runs on that build was not established then; a resting cursor with
  the game focused (9.1, the harness's pointer) does exactly that, and `ui.pointer` no longer lets it.
- The look values above the old maximums (intensity and trail length above 3, hull glow and debris above 2) were
  looked at in still pictures of the launcher only. What four spark draws of up to 256 instances each cost the
  frame was not measured, nor what a trail of 10 looks like behind a large craft. The preview's speed and density
  fields were not worked in the game, by drag or by typing, and the preview was not run with a chosen gas.
- A failure latched while creating pipelines is not retried when the shaders change, although section 6 says it
  is: the frame hook returns on `PlasmaRenderer.Failed` before it reaches `BeginFrame`, which is where the retry
  is. Found by reading during the performance work, not provoked in the game, and not changed.
- An effect whose hull is warmer than its surroundings is kept, with its GPU mesh, for as long as that lasts:
  minutes in a vacuum, where a wall at 370 K cools slowly toward 250 K, though nothing shows below about 1000 K.
  It costs a microsecond or so a frame. Dropping it sooner would start the next heating from a colder wall.
- The draw has been run on one driver only (9.1), and never with validation layers; the barrier and
  `BeginRendering` behaviour when re-opening the scene target after the stock pass is otherwise verified by code
  reading (pattern proven by purr2d2 on earlier builds).
- Winding and depth conventions are sidestepped (no culling, depth test only), but the skin layer sits 10 cm
  off the aero mesh, which follows colliders rather than the visible hull: expect places where hull glow hides
  inside the model or floats off it (9.1 has one). Not examined part by part.
- The glow is added after the atmosphere composite, so it is not dimmed by clouds or haze in front of it. Not
  looked at from below a cloud deck.
- Brightness calibration (`L0`, `L1`, the radiance scale) and every emitter efficiency are estimates; they are
  gathered in `LookTuning` and the species table for tuning by eye. The pictures of 9.1 exist; nobody has tuned
  against them.
- Whether vehicles outside the physics bubble publish aero meshes promptly; how long the null gap lasts after
  staging.
- The aero meshes of stock vehicles other than the launcher, and of any design built in the editor. `dumpaero`
  exports still let the headless tools (8.1) run on real shapes.
- Keyframe-animated deployables do not rebuild the aero mesh, so the sheath ignores them.
- The view from the cabin (3, 9.1) was run with one vehicle, the capsule, from its first seat, paused, on the
  night side. Not looked at: other crewed parts and their windows, a cockpit that sees its own hull through
  the window (a winged vehicle's nose), the day side, free flight with the view turning, another glowing
  vehicle near the camera's, and a vehicle whose visible hull reaches further than 1.25 bound radii and 0.5 m
  from its plasma mesh's centre, where the flattened wake would again be drawn over it. The free camera placed
  inside a hull, where the game draws no interior, was left out of this work on purpose.
- The plasma lights: their intensity scale was derived from the game's light shader; from outside they have not
  been looked at since. They cast no shadows, so from outside they also light surfaces the hull would shade. From
  the seat they were looked at in one cabin (the capsule's, 9.1), from pictures and frame series, not from video at
  the full frame rate. Not tried: windows held by more than one glass part, a cabin whose window glass is not a
  `PartModelGlassModule`, glass of instruments inside a cabin (anything of 3 cm radius or more counts as a
  window), the kittens in their seats, and the day side, where the sun through the window competes. With the
  game's ray tracing of the cabin switched while the game runs, the game itself leaves the cabin unlit until it is
  restarted (it asks for a restart), and the window lights reach it no more than the sun does.
- Assumed vehicle axes for the preview's direction choice: +X nose, +Z belly.
- Whether the mod's folder is found through `ModLibrary.Find("sky-fawkes")` (it falls back to the assembly's
  directory), and that `Program.Dispose` runs before the loader's unload hook.
- The look was calibrated in `tools/preview`, which reproduces the game's exposure, tone curve and bloom from the
  decompiled shaders; the two have not been compared side by side for one condition.
- The Mods > Sky Fawkes menu has been worked only by pointer events sent to the game's ImGui (9.1), not by a
  hand on a real mouse, and not by keyboard. Not tried: the menu beside a real second mod's entries (a stand-in
  entry of this mod's own was used), the menu bar of a second viewport window, the menu while the vehicle editor
  is open, the menu after a failed initialization (it is meant to stay, with Enabled greyed out), and a loader
  older than StarMap 0.5.4.
- More than one glowing vehicle at once, and the settings window. Other bodies have been run for one vehicle in
  two attitudes each (9.1); what their colours should be has not been looked into.
- Windows and Linux.
- Sprawling craft. Two have been run (9.1), both of one user's making. One wake column still serves the whole
  craft, sized to what blocks the flow, so it is narrower than the craft; the streamers carry the parts outside
  it. The root limit puts roots 4 to 6 m apart on them, which is coarse for their smaller modules.
- Craft between the launcher and those two in size, whose panels are 1.5 to 3.5 m wide and whose mesh is
  rounded in part (5.1): at their sharp rims the skin layer may sit below the visible hull. None was available.
- The streamers in free flight (every run above held the vehicle in place), on a winged vehicle, with several
  glowing vehicles in view, and the two large craft at the `high` profile.
- The wall rule (2, *Walls*) is baked for flows along the mesh's axes and blended in between, so it is exact only
  along an axis. A surface that lies along an axis (the side of a tank) is no wall for any of the six directions,
  so at an angle of attack its lee side sheds along its whole length, as it did before the rule. The flanks of a
  round part wider than about 1.5 spacings, from about 55 degrees off its rear line, are shut for a flow across
  it: an estimated 13 to 20 % of such a part's streamers, not measured. Not run: a capsule in free flight, a
  capsule whose long axis is not an axis of its mesh, a close view of the launcher's flanks or trailing end, and
  the capsule's motion from stepped pictures.
- On the capsule the glow round the heat shield's rim has a faceted outline (the aero mesh's panels there), and
  the shield's face has a small darker diamond at its centre. Both seen, neither changed or looked into.
- The motion and the sparks have been judged from stepped pictures of one vehicle in two attitudes (engines
  first, and 45 degrees for the streamers) and by one person watching the window; not on a winged vehicle or a
  capsule, and not at frame rates other than 30 and 60.
- Sparks leave emitters on anything that is heated: an engine bell flying first sheds like a heat shield. There
  is no notion of what a part is made of.
- At lunar-return speed the recordings show a white-yellow wake core with orange tongues; the mod's wake there
  is white with cream tips. Not changed.
- The recordings show the hull on the lee side dark and lit by the gas; the mod's sheath puts a faint film of
  glow on flanks that lie along the flow. Not changed.
