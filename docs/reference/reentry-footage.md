# Re-entry footage: what the real thing looks like

Two recordings of real atmospheric entries were studied so that nobody has to open them again:

- **SpaceX** — a SpaceX Starship exterior camera on the protected (leeward) side, 84.8 s, 1412x790. A flap and the
  hull are in view; later the glow surrounds the whole ship. An on-screen readout gives mission time, speed and
  altitude, so the clip runs in real time (video 00:00 = T+00:46:21, 26 723 km/h, 100 km; video 01:24 =
  T+00:47:45, 26 759 km/h, 85 km).
- **Artemis** — an Artemis crew handheld camera inside the capsule, pointed out of a window, 158.8 s, 1608x1196. It
  mostly shows the glowing wake behind the vehicle. There is no clock on screen; it is assumed to run in real time.

The stills in [`frames/`](frames/) are third-party footage, kept here only as a visual reference. Every cell in a
strip is one **source frame**, labelled with its time in the video (`mm:ss.sss`) and its index in the strip.
Times in this document are video times (`01:14` = 74 s into the clip).

Each claim is marked as one of:

- **Measured** — a number computed from pixels, with the method and crop given (crops are `x,y,w,h` in source
  pixels of that video).
- **Seen** — what is visible in the named still.
- **Interpretation** — my reading of what is seen; may be wrong.

Section F is the short version for whoever writes the renderer. Section G says how to apply the same measures to
captures from the game.

---

## Frame cadence (read this before any per-frame number)

**Measured.** Both files are variable-frame-rate screen recordings (container time base 1/120 s, average ~31
fps). Decoding every frame and comparing each with the previous one (mean absolute luma difference at 96x54):

- Distinct frames per second, per 10 s block: 29.5–30.1 in both videos, everywhere. The underlying footage is
  **~30 fps**; one source frame = **~33 ms**.
- Exact duplicates (difference < 0.3/255) exist and were removed before every measurement:
  - SpaceX 00:00–00:10.15: recorded at ~60 fps, every source frame appears twice.
  - SpaceX 00:54.5–00:56.5: the stream stalls repeatedly (frozen for up to ~0.2 s).
  - Artemis 00:08.2–00:10: doubled frames; Artemis 01:29.0–01:29.7: frozen.
  - Elsewhere, isolated single repeats (one every few seconds).
- After removing duplicates, consecutive frames always differed (smallest difference 3.3/255 in the plasma
  stretches, against about 0.05/255 for true repeats), so no further hidden duplicates were found.

All "lag k" numbers below are in **source frames** (lag 1 = 33 ms, lag 10 = 0.33 s, lag 30 = 1 s).

---

## A. Timelines

Overview sheets: [`spacex-0000-0124-timeline-every-2s.jpg`](frames/spacex-0000-0124-timeline-every-2s.jpg),
[`spacex-0001-0044-views.jpg`](frames/spacex-0001-0044-views.jpg) (full frames, 00:01–00:44),
[`artemis-0045-0210-views.jpg`](frames/artemis-0045-0210-views.jpg) (full frames, 00:45–02:10),
[`artemis-0000-0118-timeline-every-2s.jpg`](frames/artemis-0000-0118-timeline-every-2s.jpg),
[`artemis-0120-0238-timeline-every-2s.jpg`](frames/artemis-0120-0238-timeline-every-2s.jpg).

### SpaceX (altitude from the on-screen readout)

| Video time | Alt. | What is visible |
|---|---|---|
| 00:00–00:06.3 | 100–99 km | Camera 1: flap and hull against daylit ocean and clouds. Web-player controls overlaid until ~00:05. A faint pink tint appears at the flap tip at ~00:02 and grows by 00:04–00:06. 00:05.0–00:06.3: heavy compression blocking (stream damage). Cut at 00:06.32. |
| 00:06.3–00:21.5 | 99–96 km | Camera 2: hull on the left, a flap; a **smooth, steady, translucent salmon-pink sheet** trails from the flap tip and the hull edge across the frame. Clouds show through it. Ocean and clouds slide past (the ship turns relative to the ground). [`spacex-0015-flap-sheet-steady-strip-8f.jpg`](frames/spacex-0015-flap-sheet-steady-strip-8f.jpg) |
| 00:21.5–00:24 | 96 km | Gradual change of view (looks like a dissolve between two camera feeds). |
| 00:24–00:47 | 96–92 km | Camera 3: looking along the top of the hull, flap pointing up. The glow comes from *behind* the vehicle (the windward side) as rays, with dark shadow wedges cast by the flap. It brightens steadily; from ~00:43 the glow next to the flap **bursts and flickers frame to frame**. [`spacex-0045-flap-bursts-strip-8f.jpg`](frames/spacex-0045-flap-bursts-strip-8f.jpg), [`spacex-0047-flap-bursts-strip-8f.jpg`](frames/spacex-0047-flap-bursts-strip-8f.jpg) |
| 00:47–00:51.7 | 92–91 km | The whole frame fills with pink-beige light; curved streamers leave hull edges and protrusions. [`spacex-0050-hull-streamers-strip-8f.jpg`](frames/spacex-0050-hull-streamers-strip-8f.jpg) |
| 00:51.7–01:04 | 91–89 km | Camera 4: a bright pink-white sheet along a hull edge, flap at top left; the background is filled with glow whose colour jumps (pink, beige, brown, violet) — mostly the camera (section B.5). Stalls at 00:54.5–00:56.5. [`spacex-0047-0108-views.jpg`](frames/spacex-0047-0108-views.jpg) |
| 01:04.2–01:11 | 89–88 km | Transmission damage: horizontal smeared bands over most of the picture. Not usable. [`spacex-0005-0071-camera-changes-and-dropouts.jpg`](frames/spacex-0005-0071-camera-changes-and-dropouts.jpg) |
| 01:11–01:24.8 | 88–85 km | Clean again: hull at left, flap; background now black. Violet-pink glow wraps the hull edge and flap, with wisps radiating outward that **change completely every frame**. A few small debris streaks (section C). [`spacex-0114-flap-glow-strip-12f.jpg`](frames/spacex-0114-flap-glow-strip-12f.jpg) |

Speed on the readout rises slightly (26 723 to 26 759 km/h) over the clip.

### Artemis

| Video time | What is visible |
|---|---|
| 00:00–00:10 | Earth below the horizon, a large **diffuse peach glow** filling the upper half, brightest in a soft vertical column. No fine structure. |
| 00:10–00:20 | The glow concentrates into a bright cream-white curling filament with faint ring structure (a swirl), slowly evolving. [`artemis-0014-swirl-strip-every-3rd-frame.jpg`](frames/artemis-0014-swirl-strip-every-3rd-frame.jpg) |
| 00:20–00:25 | A bright column with bubbly inner texture, surrounded by a fan of fine curved streaks converging on it. Horizontal line pattern across the whole picture (camera, see B.5). [`artemis-0021-streak-fan-strip-8f.jpg`](frames/artemis-0021-streak-fan-strip-8f.jpg) |
| 00:25–00:47 | The head of the column saturates to white with ragged flame-like edges. Camera white balance turns sky and Earth purple, so colours here are unreliable. Fixed bright glints on the window at ~00:33 (not debris). [`artemis-0003-0033-views.jpg`](frames/artemis-0003-0033-views.jpg) |
| ~00:47 | **Spark streams start**: two persistent "beams" of yellow-white streaks, one from the lower-left corner of the window, one from the right edge, both pointing at the glow. A dark tumbling flake crosses the view at 00:47.96–00:48.12. [`artemis-0047-0159-spark-streams-and-sun.jpg`](frames/artemis-0047-0159-spark-streams-and-sun.jpg) |
| 00:48–01:02 | Wake now orange/yellow-white flames with ragged tongues, strongly smeared by hand shake. The cited stretch 00:54–01:00 is here. [`artemis-0056-wake-strip-8f.jpg`](frames/artemis-0056-wake-strip-8f.jpg) |
| 01:02–01:50 | Camera turned: horizon runs down the left side, sun enters at the right (~01:04), grey sky. Wake: bright rounded yellow-white head with flame tongues above it. Spark streams continue. [`artemis-0130-wake-strip-8f.jpg`](frames/artemis-0130-wake-strip-8f.jpg) |
| 01:50–02:00 | Sun in the lower part of the window, glare. Streams fade from view. |
| 02:00–02:38 | Earth with clouds on the right, dark region on the left of the window, orange wake at top left. **Single sparks and spark showers** cross the dark region. [`artemis-0232-single-sparks-strip-8f.jpg`](frames/artemis-0232-single-sparks-strip-8f.jpg) |

Neither video shows the glow starting from nothing or dying away: SpaceX starts at its first faint onset and
ends with the glow at its strongest; Artemis starts and ends with the glow present.

---

## B. Motion of the glow

### B.1 Summary

- **Measured.** In the violent stretches the fine structure of the glow is **replaced every source frame**: no
  correlation is left after 33 ms beyond the part that is fixed to the vehicle (the overall shape). Nothing in
  the glow could be tracked from one frame to the next.
- **Measured.** What persists is the **envelope**: where the glow is bright and where it is dark. Raw
  frame-to-frame correlation of the picture is 0.8–0.9 at every lag up to 1 s.
- **Measured.** It is not violent everywhere: early in the entry (SpaceX 00:06–00:22, 99–96 km; Artemis
  00:00–00:17) the glow is smooth and nearly static.
- **Interpretation.** At ~7.4 km/s the gas crosses a 50 m vehicle in ~7 ms, a fifth of a frame. Anything carried
  by the flow is gone before the next frame; a 30 fps camera samples an unrelated pattern each time, inside an
  envelope fixed to the vehicle. "Smooth, slowly flowing" is right for the onset and wrong for the main heating
  phase.

### B.2 Frame-change ratio (the simple measure, comparable to game captures)

**Method.** Luma `Y` per pixel of a fixed crop, duplicates removed, frames `t` and `t+k`:
`R(k) = sum |Y(t+k) - Y(t)| / sum max(Y(t+k), Y(t))`, averaged over `t`. Lag 1 is the per-frame change; if
`R(1)` is already equal to `R(10)`, the picture is fully renewed within one frame.

**Measured** (values hardly depend on resolution: full and quarter resolution agree within 0.005):

| Footage, crop | frames | R(1) | R(2) | R(3) | R(5) | R(10) |
|---|---|---|---|---|---|---|
| SpaceX 01:14.0, glow right of the flap `430,30,480,580` | 12 | 0.19 | 0.17 | 0.18 | 0.20 | 0.17 |
| SpaceX 01:14.0, flap and glow `250,0,750,650` | 12 | 0.16 | 0.15 | 0.15 | 0.17 | 0.17 |
| SpaceX 01:13–01:20, `430,30,480,580` | 210 | 0.23 | 0.22 | 0.23 | 0.23 | 0.23 |
| SpaceX 01:13–01:20, `250,0,750,650` | 210 | 0.18 | 0.18 | 0.18 | 0.18 | 0.18 |
| SpaceX 00:12–00:14, steady flap sheet `300,120,220,520` | 60 | 0.021 | 0.032 | 0.038 | 0.044 | 0.054 |
| Artemis 00:56.0, wake `300,0,800,400` | 12 | 0.059 | 0.061 | 0.056 | 0.060 | 0.068 |
| Artemis 00:54–01:00, wake `300,0,800,400` | 180 | 0.057 | 0.060 | 0.063 | 0.069 | 0.084 |
| Artemis 00:54–01:00, wider `100,0,1200,480` | 180 | 0.061 | 0.065 | 0.068 | 0.073 | 0.087 |
| Artemis 01:26–01:32, wake head `400,0,450,380` | 166 | 0.039 | 0.040 | 0.041 | 0.042 | 0.049 |
| Artemis 00:12–00:16, swirl `400,0,800,420` | 120 | 0.014 | 0.018 | 0.021 | 0.025 | 0.029 |
| Artemis 00:56–00:58, right spark stream `1050,380,550,280` | 60 | 0.17 | 0.19 | 0.20 | 0.20 | 0.20 |

These agree with an independent check of the same measure on twelve frames (about 0.16 for SpaceX at 01:14 and
about 0.06 for Artemis at 00:56).

Reading the table:

- SpaceX 01:13–01:20: `R(1)` = `R(10)` — saturated after one frame.
- Artemis 00:54–01:00: a jump to ~0.06 within one frame, then a slow rise to ~0.085 over 0.3 s. Part of each
  frame is new; the rest changes slowly.
- The Artemis numbers are lowered by the camera. 9–18% of the crop is clipped to white and cannot change, and
  the exposure is long enough to smear. Hand shake raises them. So the Artemis value is a lower bound for the
  wake's own change rate, and it is not directly comparable to a clean render. Use SpaceX for the close glow and
  the shape of the Artemis curve (big step, then slow drift) for the far wake.

### B.3 Correlation of the fluctuating part (fixed camera: SpaceX)

**Method.** Per pixel, subtract the mean over ±15 frames (±0.5 s). Then correlate the remaining "fluctuation"
images of frames `t` and `t+k` over the crop. The values are slightly negative by construction (about -1/31).
Grid cells of 10 px (40 px gives the same).

**Measured:**

| SpaceX stretch, crop | lag 1 | lag 2 | lag 3 | lag 5 | lag 15 | fluctuation rms / local mean |
|---|---|---|---|---|---|---|
| 01:12.5–01:24.5, glow right of flap `430,30,480,580` | -0.06 | -0.02 | -0.04 | -0.03 | -0.11 | 27% |
| same, bright band above hull `40,40,300,110` (7% clipped) | -0.03 | -0.03 | -0.04 | -0.10 | -0.17 | 12% |
| same, along flap edge `330,120,150,360` | -0.06 | -0.03 | -0.03 | -0.05 | -0.13 | 15% |
| 00:40–00:47, bursting glow left of flap `150,330,250,270` | 0.17 | 0.13 | 0.04 | -0.03 | -0.02 | 20% |
| 00:40–00:47, glow right of flap `620,330,380,310` | 0.38 | 0.24 | 0.15 | 0.06 | -0.10 | 7% |

- 01:12–01:24: zero at lag 1, so the frame-to-frame structure is new every frame.
- 00:40–00:47: decorrelates within **2–5 frames (66–165 ms)**. Moving clouds behind it add some correlation, so
  the true value is lower still.
- 00:10–00:20, the steady sheet: can't be isolated because ground motion dominates, but its brightness changes by
  only 0.4% per frame (B.4).

**Drift search.** For each pair of frames the fluctuation images were also compared at every shift up to ±120
px. At lag 1 the best shift scores no higher than at lag 3 or lag 30, which is the chance level (SpaceX
01:12.5–01:18.5, `430,30,900,600`, 20 px cells). **Measured:** no structure survives one frame while moving
less than ~120 px per frame (~3600 px/s, ~2.5 frame widths per second). Either it moves faster than that or it
does not last a frame. No speed of the gas itself can be read from this footage.

### B.4 Brightness flicker of the whole glow

**Method.** Mean luma of a fixed crop per source frame. Detrend by subtracting a ±1 s running mean. The figures
are standard deviation and rms frame-to-frame step, both as % of the mean, plus the autocorrelation of the
detrended series. A reference region (lit hull, Earth or sky) is used to check for auto-exposure.

**Measured:**

| Stretch, crop | sd | step rms | lag-1 autocorr | 0.2–2 s component | notes |
|---|---|---|---|---|---|
| SpaceX 01:12.5–01:24.5, glow `430,30,480,580` | 14% | 20% | 0.04 | 5.5% | divided by hull brightness: sd 11%, step 16% |
| SpaceX same, bright band above hull | 8.6% | 12% | 0.07 | 3.5% | partly clipped, so an underestimate |
| SpaceX same, **hull lit by the glow** `20,220,230,400` | 3.9% | 4.7% | 0.28 | 1.9% | slow drift 63–118% over 12 s |
| SpaceX 00:40–00:47, left of flap | 15% | 23% | -0.13 | 4.7% | reference (clouds) steps only 0.4% |
| SpaceX 00:10–00:20, steady sheet | 1.1% | 0.4% | 0.93 | 1.0% | slow change 76–128% over 10 s |
| Artemis 00:02–00:10, diffuse glow | 1.2% | 0.7% | 0.86 | 1.1% | |
| Artemis 00:12–00:46 (three stretches) | 0.5–0.9% | 0.6–0.8% | 0.15–0.75 | 0.2–0.7% | head 4–18% clipped |
| Artemis 00:54–01:00, wake `300,0,800,400` | 5.0% | 3.1% | 0.81 | 4.1% | autocorr 0.40 at lag 5, 0.08 at lag 10 |
| Artemis 01:26–01:34, head | 1.2% | 1.7% | -0.04 | 0.4% | 8% clipped |
| Artemis 02:00–02:08, head | 6.4% | 3.6% | 0.83 | 4.7% | autocorr ~0 by lag 5 |

- **SpaceX, close glow, violent phase.** Brightness jumps at random every frame: no memory from one frame to the
  next. The size is ±14% (sd), and successive frames differ by 20% rms. There is hardly any slower "pulsing"
  (about 5%).
- **SpaceX, light on the hull.** The light the glow throws on the hull flickers only about a quarter as much
  (4.7% per frame). **Interpretation:** the hull sees the sum of many independent patches of glow, which
  averages out.
- **Artemis wake.** The total brightness hardly flickers (1–4% per frame). The slower 5–6% swings over 0.15–0.3
  s at 00:54–01:00 and 02:00–02:08 are at the rate of hand shake and may be the wake moving in and out of the
  crop. The violence in Artemis is in the texture, not in the total light; clipping hides most of the core's
  variation.
- **Auto-exposure.** It is not behind the SpaceX per-frame flicker: the hull reference steps 4.7% while the glow
  steps 20%, and auto-exposure does not produce white noise.

### B.5 Spatial character, and what is the camera

**Seen / measured, SpaceX 01:11–01:24.** The glow is a bright band hugging the hull edge and the flap (clipped to
white in 7–72% of that band), plus soft wisps radiating outward with dark gaps between them.

- Wisp size: roughly 20–60 px across and 100–300 px long, against a flap about 260 px long.
- Extent: wisps reach 400–600 px from the hull edge, about 1.5–2.5 flap lengths, then fade into black.
- Texture: smooth gradients inside each wisp, no fine grain.

Spatial correlation of the fluctuation images (01:12.5–01:20.5, 5 px cells):

- Horizontally it stays above 0.9 out to 40 px and above 0.5 beyond 120 px.
- Vertically it falls to 0.5 at 60 px and 0.2 at 95 px.

So the fluctuations are streaks at least 2:1 long, lying roughly along the outward flow on that side of the
flap. **Uncertain:** some of the horizontal stretch may be rolling-shutter banding, which a source that changes
during the readout would produce. Row profiles taken from separate column ranges correlate 0.56–0.81 and decay
over ~100 px of row offset. That fits either broad horizontal wisps or banding, and I could not tell them apart.
[`spacex-0114-flap-glow-strip-5f-with-diff.jpg`](frames/spacex-0114-flap-glow-strip-5f-with-diff.jpg) shows the
frame differences: change everywhere in the glow, in blobs and radial streaks.

**Seen, SpaceX 00:43–00:48.** Bursts: plumes fan out from the flap root in different directions each frame. Dark
wedges between them sweep around; the flap shadows the glow behind it. Stable bright core, jumping edges.

**Seen, SpaceX 00:50.** Curved comet-like streamers 100–200 px long and 20–30 px wide start at hull edges and
protrusions. Their positions shift a little each frame and they come and go.

**Seen, Artemis.**

- Early (00:00–00:20): a diffuse glow, then a slowly turning filament.
- 00:20–00:25: a fan of fine (2–5 px) curved streaks converging on the bright column. It is the most
  "fluid-looking" moment in either video, and it changes slowly.
- From 00:48: flame-like, ragged, clumpy tongues 30–80 px wide and 100–200 px long on a column ~300 px wide. A
  saturated head has a rounded lower boundary. The difference images
  ([`artemis-0130-wake-strip-5f-with-diff.jpg`](frames/artemis-0130-wake-strip-5f-with-diff.jpg)) show the
  change concentrated in the tongues and at the rim of the head.

Shift-compensated correlation of spatially high-passed frames (frame minus a 7-cell box blur, best match within
±50–64 px to cancel hand shake):

| Artemis stretch | lag 1 | lag 3 | lag 8 | lag 15 | lag 30 |
|---|---|---|---|---|---|
| 00:12–00:17 swirl | 0.81 | 0.77 | 0.72 | 0.67 | 0.47 |
| 00:20.5–00:25.5 fan | 0.36 | 0.36 | 0.33 | 0.26 | 0.09 |
| 00:54–01:00 flames | 0.43 | 0.40 | 0.34 | 0.26 | 0.13 |
| 01:26–01:32 head | 0.48 | 0.47 | 0.41 | 0.31 | 0.24 |
| 02:00–02:06 head | 0.33 | 0.29 | 0.15 | 0.18 | 0.10 |
| SpaceX 01:12.5–01:18.5 (for comparison) | 0.06 | 0.07 | 0.05 | 0.05 | 0.04 |

**Interpretation.** In the Artemis wake, about half of the fine detail is new each frame. The other half is the
outline, the edges and dirt on the window, which change over 0.5–1+ s. The swirl phase is the exception: slow.

**Camera, not plasma (do not imitate):**

- SpaceX:
  - The player overlay (00:00–00:05) and the readout band at the bottom (y > ~650).
  - Compression blocking (00:05–00:06.3), stalls (00:54.5–00:56.5) and transmission smearing (01:04–01:11).
  - A fixed white speck on the lens at 00:40.
  - Exposure and white-balance steps. At 00:51.7–00:51.9 the background darkens within 0.2 s. At
    00:56.7–00:57.1 the mean colour of the filled background goes (124,94,92), then (155,120,91), then
    (87,62,46) within 0.4 s, followed by a slow recovery over 3–4 s.
  - **Probably camera:** the black background after 01:11 (exposure reduced for the bright glow) and part of
    the horizontal stretching (rolling shutter).
- Artemis:
  - Hand shake: 10–50 px between frames, with horizontal smear at 00:54–01:00.
  - A horizontal line pattern over the whole picture at 00:20–00:23.
  - White balance turning everything purple from ~00:25 to ~00:50.
  - The head clipped to white (63–98% of the head boxes).
  - A greenish halo ring around the head (01:30), sun glare and flare (01:04–02:00), window dirt specks, and
    fixed glints on the window at 00:33
    ([`artemis-0033-window-glints-not-debris-strip-12f.jpg`](frames/artemis-0033-window-glints-not-debris-strip-12f.jpg):
    they stay put for 12 frames).

**Camera look that may be worth keeping:** clipping of the core to white with colour surviving only at the
edges, and a soft bloom around very bright areas.

---

## C. Break-away debris, sparks and streamers

Three kinds were found. None of them looks like a smooth stream of particles drifting along a trail.

### C.1 Artemis: persistent spark streams ("beams"), 00:47 to ~01:50

Stills: [`artemis-0058-spark-stream-right-strip-8f.jpg`](frames/artemis-0058-spark-stream-right-strip-8f.jpg),
[`artemis-0052-spark-stream-left-strip-8f.jpg`](frames/artemis-0052-spark-stream-left-strip-8f.jpg),
[`artemis-0047-0159-spark-streams-and-sun.jpg`](frames/artemis-0047-0159-spark-streams-and-sun.jpg).

- **Seen.**
  - Where they are: two fixed bands, one entering at the lower-left corner of the window and one at the right
    edge. Both are aligned on the glowing wake and keep their places in the picture for about a minute.
  - Make-up: each band is a spray of many thin straight streaks (rough visual count 10–30 per frame). Most are
    yellow-white. Some have a brighter **cyan-white or white end, on the end away from the wake**, with the
    streak trailing toward the wake (00:58.650 in the strip shows this best).
  - Renewal: the set of streaks is different in every frame.
  - Lengths: individual streaks 50–400 px (3–25% of the 1608 px frame width). The band as a whole is 300–700 px
    long and 60–150 px wide, fanning slightly.
- **Measured.**
  - Every frame is new: high-passed correlation inside the right band is 0.09 at lag 1 and 0.03–0.08 at lags
    2–5, against 0.4–0.5 for the wake.
  - Bursts on top of the steady spray, counted where the yellow excess (R-B) of the band region rises above its
    own 1 s running median:
    - 00:52–01:04: 3.0 bursts/s; 75% last 1 frame, 22% 2 frames, 3% 3 frames; median spacing 275 ms (10–90%:
      100–633 ms).
    - 01:25–01:37: 3.8–4.9 bursts/s, most lasting 1 frame, some 2–5; median spacing 175–258 ms.
    - The same detector on a nearby region without a band: 0.1/s.
  - Colour: band mean (203,188,127); brightest pixels (249,237,157); cyan-white ends (216,232,205).
- **Interpretation.** These are most likely streams of glowing particles (heat-shield material) shed from fixed
  places upstream of the window and carried past it into the wake. The evidence: the fine streaks are renewed
  every frame, some have distinct ends, and dark solid debris appears inside the same stream (C.3). An
  alternative, sun glare in the window panes smeared by vibration, cannot be fully excluded. The streams start
  just before the sun enters the view and fade when the sun moves to the bottom. Direction of travel cannot be
  read from single-frame streaks.

### C.2 Artemis: single sparks and spark showers, mostly 02:00 to the end

Stills: [`artemis-0232-single-sparks-strip-8f.jpg`](frames/artemis-0232-single-sparks-strip-8f.jpg) (tight
crop), [`artemis-0215-spark-shower-strip-6f.jpg`](frames/artemis-0215-spark-shower-strip-6f.jpg),
[`artemis-0224-spark-shower-strip-6f.jpg`](frames/artemis-0224-spark-shower-strip-6f.jpg).

- **Seen, single sparks (02:32.45–02:32.69).**
  - Shape: comet-like, with a small bright head (warm white or yellow) and a short orange tail. Straight, no
    visible curvature.
  - Length: 30–140 px (2–9% of frame width).
  - Head and tail: the bright end is away from the wake; the tail points toward it (right or up-right in this
    view).
  - Life: each is visible in **one frame**, and cannot be matched to anything in the next frame.
  - How many: 0–2 per frame. One frame (02:32.450) instead holds a cluster of ~8 tiny orange sparks, each
    5–20 px.
- **Seen, showers (02:15.53–02:15.68, 02:24.19–02:24.32).**
  - Shape: a fan of many fine amber-orange streaks from a common point at the edge of the bright area, spreading
    down-left. Fan opening roughly 15–25°, length up to ~480 px (30% of frame width).
  - Life: the bright shower lasts **1–2 frames**. The next frame keeps a few separate streaks or dots, then
    nothing. A new shower may follow 2–4 frames later.
- **Measured** (02:05–02:38.8, the dark region at the left of the window, about 380x1000 px or ~20% of the
  frame; small-spot detector, see section G):
  - About 1 clear spark event per second (32 events with high contrast in 33.8 s). 11% of frames contain at
    least one candidate.
  - Showers of 3–8 sparks within one or two frames about every 3–4 s (at 02:09.4, 02:10.1, 02:11.25,
    02:15.56–02:15.68, 02:16.05, 02:24.2–02:24.32, 02:31.1–02:31.4, 02:32.45–02:32.62, 02:36.08).
  - Colours: heads (252,229,194) and (250,240,122); background (60–70,52–56,56–61). The tails are orange.
- **Interpretation.** Bits of hot ablator burning as they fall away. The cluster-then-singles pattern looks like
  a chunk breaking into fragments that fade within ~50–100 ms.

### C.3 Artemis: dark flakes

Still: [`artemis-0048-dark-flake-strip-8f.jpg`](frames/artemis-0048-dark-flake-strip-8f.jpg).

- **Seen.** At 00:47.96–00:48.12 a black irregular flake about 60–100 px across crosses the lower right of the
  view for **6 frames**, tumbling (its outline changes every frame). Three or four smaller dark specks travel
  with it, and glowing streaks of the right-hand stream show above it.
- **Measured.** It moves about 110 px per frame (≈3300 px/s ≈ 2 frame widths per second). Its path curves from
  leftward to downward.
- **Interpretation.** A piece of material close to the window, not glowing. Dark specks of this kind recur
  (e.g. 00:21.09) but are rare.

### C.4 SpaceX: rare one-frame streaks and dots, 01:11–01:24.8

Stills: [`spacex-0112-0117-debris-streaks-3x3f.jpg`](frames/spacex-0112-0117-debris-streaks-3x3f.jpg) (1:1-ish
crops, previous / event / next frame),
[`spacex-0115-twin-debris-streaks-strip-8f.jpg`](frames/spacex-0115-twin-debris-streaks-strip-8f.jpg),
[`spacex-0118-debris-dot-strip-6f.jpg`](frames/spacex-0118-debris-dot-strip-6f.jpg).

**Seen and measured.** Six events in 13.3 s, about **0.5 per second**, never more than two at once:

| Time | Where (source px) | Look | Frames visible | Motion |
|---|---|---|---|---|
| 01:12.817 | ~(825–885, 245) | thin straight streak ~60 px, near horizontal | 1 | not trackable |
| 01:13.28–01:13.34 | ~(190, 27→6) top edge | faint 2–3 px dot | 3 | up, ~10 px/frame |
| 01:15.850 | ~(626, 234) | streak ~40 px | 1 | not trackable |
| 01:15.884 | (938–1028, 269–290) and (1141–1239, 392–423) | **two parallel streaks** 90–100 px, falling 13–18° to the right, bluish-white (80,84,109) on black (7,0,0) | 1 | not trackable |
| 01:17.08–01:17.15 | ~(540–640, 40–70) | streak ~45–50 px with a brighter lower-left end, faint, then bright, then faint | 3 | up-right ~45 px/frame (≈1350 px/s ≈ 1 frame width/s) |
| 01:18.21–01:18.28 | (310,119)→(359,71)→(406,44) | bluish-white dot (192,176,207) on pink glow, slightly elongated | 2–3 | up-right ~50 px/frame (≈1500 px/s) |

- Size: the streaks are 0.15–0.4 of the flap's length (~260 px in this view).
- Brightness: they are much dimmer than the glow core and visible only against the dark background. Their colour
  is bluish-white, cooler than the violet-pink glow.
- Origin: none is visible. They appear in the dark area right of the flap, or just beyond the flap tip.
- End: they fade out; none was seen to flare.
- **Interpretation.** Small fragments (tile or other material from upstream) seen mostly as motion blur. In the
  one case that could be followed for three frames (01:17.1), the streak length (~47 px) about equals the
  distance moved per frame. That suggests the exposure is close to the whole frame time, so streak length ≈
  speed x 33 ms. The one-frame streaks would then be pieces that are luminous for about one frame or cross
  the view at a steep angle. I could not determine the exposure time for certain.

### C.5 SpaceX: streamers attached to the hull (not break-away)

Still: [`spacex-0050-hull-streamers-strip-8f.jpg`](frames/spacex-0050-hull-streamers-strip-8f.jpg).

**Seen, 00:47–00:51.** Curved, brighter streamers 100–200 px long start at fixed points on the hull edge and
protrusions and bend away downstream. They flicker and shift each frame but stay anchored to their points.
**Interpretation:** local flow disturbances behind surface features, not debris. They are a cheap and convincing
detail: short luminous tails anchored at hull features.

---

## D. Other aspects

### D.1 Colours (measured, median over ~1 s of frames; values are 8-bit sRGB from the video; `p95` = brightness
95th-percentile pixel; "clipped" = share of pixels at 250+ in any channel)

| Where | Video time / alt. | Mean RGB | p95 RGB | clipped |
|---|---|---|---|---|
| SpaceX flap sheet, next to hull edge | 00:12 / 98 km | (221,153,145) | (253,186,174) | 55% |
| SpaceX flap sheet, middle | 00:12 | (180,131,130) | (230,164,158) | 2% |
| SpaceX flap sheet, outer edge (over ocean) | 00:12 | (94,84,94) | (105,95,102) | 0% |
| SpaceX glow beside flap, bright | 00:45 / 92 km | (185,112,92) | (215,129,104) | 0% |
| SpaceX glow behind flap, flickering | 00:45 | (134,91,84) | (200,136,120) | 5% |
| SpaceX frame-filling glow | 00:50 / 91 km | (156,122,102) | (157,125,102) | 0% |
| SpaceX streamer at hull edge | 00:50 | (209,154,158) | (232,167,167) | 0% |
| SpaceX band above hull | 01:14–01:16 / 87 km | (245,207,224) | (252,252,252) | 72% |
| SpaceX wisps beside flap | 01:14–01:16 | (137,97,118) | (202,140,165) | 1% |
| SpaceX outer glow | 01:14–01:16 | (33,23,30) | (47,34,44) | 0% |
| SpaceX hull lit by glow | 01:14–01:16 | (84,69,88) | (124,111,129) | 0% |
| Artemis diffuse glow, centre / side / far side | 00:03 | (220,178,149) / (128,94,67) / (74,52,41) | | 0% |
| Artemis swirl filament / beside it / edge | 00:14 | (251,240,210) / (215,185,158) / (125,99,87) | | 81% / 0 / 0 |
| Artemis head / fan streaks / sky (purple: white balance) | 00:30 | (250,248,251) / (185,176,179) / (130,103,121) | | 84% / 0 / 0 |
| Artemis flame core / orange tongues | 00:56 | (250,236,195) / (212,153,93) | (253,250,210) / (252,189,102) | 87% / 15% |
| Artemis head / tongues / sky | 01:30 | (252,251,241) / (247,229,175) / (112,118,126) | | 98% / 63% / 0 |
| Artemis head / tongues | 02:10 | (251,235,181) / (221,191,154) | | 83% / 1% |

- **SpaceX, measured.** One hue family per moment: salmon-pink early, salmon-orange around 92 km, violet-pink at
  87 km. Core and edge differ mainly in brightness, and the edge is slightly bluer. At 01:14 the R:G:B
  proportions are 1:0.71:0.86 in the wisps and 1:0.70:0.91 at the edge.
- **SpaceX, uncertain.** How much of the shift toward violet is the camera: views and exposure change between
  the phases.
- **Artemis, measured.** Warm throughout: peach, then cream-white, then yellow-white core with orange tongues.
  The core is clipped, so its real colour is unknown; orange survives only where the glow is less bright. No
  pink or violet appears except where the whole picture is tinted (00:25–00:50).

### D.2 Shape and extent

- **SpaceX early (00:06–00:22).** A thin translucent sheet attached along the flap tip and the hull edge. It is
  about 100–150 px wide (≈ half to three quarters of the flap's length in that view) and runs out of the frame,
  more than 2.5 flap lengths. Continuous, no gaps.
- **SpaceX 00:24–00:47.** The glow is mostly *behind* the vehicle from this camera (the windward side), showing
  as rays round the hull, with the flap casting dark wedges into it.
- **SpaceX 00:47–01:04.** The camera looks through glowing gas, so the whole field of view is lit.
- **SpaceX 01:11–01:24.** An attached bright band along the hull edge (the brightest part), with wisps out to
  1.5–2.5 flap lengths. No detached shell is visible.
- **Artemis.** A wake column with a rounded bright head and flame tongues; the head is ~300 px wide at 01:30.
  **Interpretation:** the head is where the flow behind the capsule converges (the wake neck). The view does not
  show the capsule, so this is uncertain.

### D.3 Light on the vehicle; incandescence

- **Seen, SpaceX.** The steel hull and flap on the leeward side do not visibly glow by themselves anywhere. They
  are lit by the glow: pink fill on the hull, a bright rim along edges seen against the glow, and specular glints
  on hinges and fittings that flicker with the glow.
- **Measured, SpaceX.** The hull's lighting flickers ~5% per frame, against ~20% for the glow (B.4).
- Hot-surface incandescence of windward tiles or the heat shield cannot be judged: neither camera sees those
  surfaces.

### D.4 Onset and fade

- **SpaceX, seen.** The first pink at the flap tip appears at ~00:02–00:04 (100 km). By 00:06–00:10 (99–98 km)
  the sheet is fully formed, so the onset is gradual over 5–10 s. The sheet's brightness then changes slowly
  (76–128% over 10 s), and the glow gets stronger right up to the end of the clip.
- **Artemis.** The glow is present for the whole clip. The spark streams begin at ~00:47 and are fully present
  within ~1 s.
- Fade-out is not covered by either video.

### D.5 What differs from "a smooth, slowly flowing, fluid-like flame trail"

1. In the main heating phase nothing flows smoothly: the detail is new every 33 ms. Only at onset (SpaceX
   00:06–00:22, Artemis 00:00–00:20) does the glow look smooth and calm.
2. Brightness flickers at random frame to frame (±14%) close to the vehicle, while the outline stays put.
3. Bursts and dark gaps: plumes jump between directions and dark wedges sweep through (SpaceX 00:43–00:48).
4. The far wake is ragged and flame-like (Artemis from 00:48), clipped to white in the core, orange only at the
   edges.
5. Discrete particles: one-frame streaks, sprays and showers that are renewed every frame.

---

## E. Compared with the mod's current look (stills only)

Compared: `.harness/out/entry-flight-20261203-203059/sheet.png`,
`.harness/out/launched-design-20261203-204004/sheet.png`,
`.harness/out/high/on.small.png` (rocket stage entering engines first, chase camera). Mod colours measured from
`on.small.png`:

- engine-end glow (240,209,217), 81% clipped
- hull side (197,124,141)
- halo just outside the glow (52,25,28)
- trail near the hull (220,188,182), 66% clipped
- trail middle (148,101,85)
- trail end (28,18,16)

Differences (look, not motion):

1. **Two colour families in one glow.** The mod pairs a saturated pink head with a peach/orange trail. In each
   reference the head, wisps and wake share one hue family at any moment and differ mainly in brightness (SpaceX
   all pink/violet; Artemis all warm). Pick one family per moment and shift it over the entry.
2. **The trail is made of many fine, parallel, continuous hair-like strands** of even width that fade smoothly.
   The references have soft wisps 20–60 px wide (SpaceX) or ragged clumps 30–80 px wide (Artemis), with dark gaps
   between them, varying in brightness along their length. Fine hair-like streaks appear in the references only
   briefly (Artemis 00:20–00:25) and as particle streaks.
3. **The trail looks the same along its length.** In Artemis the brightest region is a compact head in the wake
   with tongues coming off it. In SpaceX the brightest part is a band hugging the edge, falling off quickly
   outward with wisps.
4. **The head reads as glowing surfaces.** The engine bells and hull look pink and incandescent (hull side
   (197,124,141)), with a red bloom halo around them. In the references the leeward structure stays dark or
   reflective and is lit by the gas: hull (84,69,88) against a glow core of (245,207,224). The bright part is the
   gas, not the metal; edges show as rims against it.
5. **The halo** in the mod is a dim dark-red ring (52,25,28). In SpaceX the glow beyond the bright band is the
   same violet-pink as the core, only dimmer (33,23,30), and it is made of wisps rather than a uniform halo.
6. **No discrete particles** in the mod. The references show sparks and streaks (section C).
7. **Size.** The mod's glow stays within a fraction of a body width of the hull. In SpaceX at 87 km the wisps
   reach 1.5–2.5 flap lengths out; at 91 km the camera is inside luminous gas.
8. **Clipping.** Both the mod and the references clip the core to white; that part matches.

---

## F. What a renderer should do to match this (ranked, cheap first)

1. **Re-seed the detail of the glow every frame in the active phase.** Do not slide a noise texture along the
   trail at a few body lengths per second. Offset the noise lookup by a per-frame random value (or advect it by
   at least one full noise period per frame) so consecutive frames are unrelated. Keep the envelope (mask, shape)
   fixed to the vehicle. Target at 30 fps on a crop of the glow:
   - Close glow at full heating: frame-change ratio `R(1)` ≈ 0.16–0.23, with `R(10)` ≈ `R(1)`.
   - Far wake: `R(1)` ≈ 0.04–0.06 rising to ≈ 0.07–0.09 by lag 10, with about half the fine detail new each
     frame
     and the outline drifting over 0.5–1 s.
   - At 60 fps, re-seed every frame or every second frame; never hold a pattern longer than ~33 ms.
2. **Tie violence to heating.** Onset is a smooth, steady, translucent sheet: `R(1)` ≈ 0.02, brightness steps
   < 1% per frame, little change over seconds. Go through a bursting stage (structure lasting 2–5 frames, plumes
   jumping direction) to full per-frame renewal at peak heating.
3. **Flicker the overall brightness per frame, at random (no smoothing).**
   - Close glow: sd ≈ 10–15% of the mean, frame-to-frame step ≈ 15–20%, plus a slow ~5% component over
     0.2–2 s.
   - Bright core: a bit less, ~8–12%.
   - Light cast on the hull: ~5% per frame.
   - Far wake: ≤ 4% per frame; its life is in the texture, not the total.
4. **Streaky but soft.** Structures elongated along the outward flow (at least 2:1), soft-edged, with dark gaps.
   In SpaceX terms at 1412 px: ~60 px across, 120+ px along, out to 1.5–2.5 flap lengths. Brightest band hugging
   the hull edge. For the far wake: a compact bright head with ragged tongues, clipped core, orange only where
   less bright.
5. **Sparks, as velocity-stretched additive quads with no lighting; lifetime counted in frames:**
   - **Isolated sparks:** ~0.5–1 per second visible in a view. Life **1–3 frames (33–100 ms)**. Straight streak
     2–9% of frame width (0.15–0.5 of a control-surface length). Bright warm-white or yellow head, short orange
     tail pointing downstream. Fade out; no flare.
   - **Showers:** every ~3–4 s, a fan of 3–8 (up to tens of) fine streaks from one point, 15–25° opening,
     up to ~30% of frame width, visible 1–2 frames, then a few leftover dots for a frame.
   - **Persistent streams** from a few fixed points on the windward edge, active for tens of seconds:
     - 10–30 thin streaks per frame, each new every frame, yellow-white (≈ (203,188,127), peaks (249,237,157)),
       occasional cyan-white ends.
     - Plus bursts at **3–5 per second**, 60–75% of them lasting 1 frame and the rest 2–5 frames.
   - On the SpaceX-like vehicle, keep sparks rare and dim (≈0.5/s, ≤2 at once, bluish-white, visible only
     against dark sky).
   - Rare dark tumbling flakes (unlit, ~6 frames, ~2 frame widths per second) are optional.
6. **Colour:** one hue family per moment, changing over the entry.
   - Pink-salmon vehicle: core clipped (245,207,224), wisps (137,97,118), edge (33,23,30); earlier and higher
     (221,153,145) → (180,131,130).
   - Capsule-like warm look: core clipped to cream/yellow-white (250,236,195), tongues (212,153,93) to
     (247,229,175), early diffuse peach (220,178,149).
7. **Do not make the hull itself glow on the leeward side.** Light it with the gas (soft, low flicker), add rims
   where an edge is seen against the glow, and let small glints flicker.
8. **Streamers anchored at hull features** (100–200 px, curved, flickering in place) are a cheap extra that
   matches SpaceX 00:47–00:51.
9. **Optional camera look:** clip to white, mild bloom. Skip rolling-shutter banding, white-balance jumps,
   compression damage and hand shake.

---

## G. How to measure a game capture the same way

- Capture at a known frame rate, at least 30 fps. Drop exact repeats: mean absolute luma difference to the
  previous frame < 0.3/255.
- Pick a fixed crop that holds only glow (no hull, no stars, no UI) and keep it fixed while the camera is.
- **Frame-change ratio** `R(k) = sum|Y(t+k)-Y(t)| / sum max(Y(t+k),Y(t))` for k = 1, 2, 3, 5, 10. Compare
  against the B.2 table, `R(1)` and the shape of `R(k)` both. Resolution barely matters: full and quarter
  resolution differed by < 0.005.
- **Fluctuation correlation:** subtract each pixel's ±15-frame mean, then correlate frame t with t+k. Target ≈ 0
  at lag 1 for the violent phase; 0.2–0.4 at lag 1, falling to 0 by lag 3–5, for the bursting phase.
- **Brightness flicker:** crop mean per frame, detrended with a ±1 s running mean. Report sd/mean, rms of
  frame-to-frame steps / mean, and the lag-1 autocorrelation (≈ 0 means per-frame random).
- **Sparks:** frame minus a 7-frame temporal median, minus a 13-px box blur of that, thresholded. Count small
  connected blobs (2–400 px at half resolution) per second, and how many consecutive frames each appears.

---

## H. Not determined

- **Gas speed.** No structure lasts a frame, so no speed could be read off. The measured bound: nothing
  coherent moves slower than ~2.5 frame widths per second.
- **Exposure time.** Unknown for both cameras, so the meaning of a streak's length (motion during the exposure
  versus the length of a glowing trail) is only inferred, from one SpaceX case.
- **Which way particles travel** in single-frame streaks. Only head-versus-tail brightness is known.
- **Rolling shutter.** How much of the horizontal elongation of the SpaceX fluctuations is rolling-shutter
  banding.
- **The Artemis beams.** Whether they are entirely particles (most likely) or partly sun glare in the window.
- **True colour** of the clipped cores in both videos, and how much of SpaceX's change from salmon to violet is
  the camera's white balance or exposure.
- **Artemis playback speed.** Whether the clip is real time (assumed).
- **Fade-out.** No footage of the glow fading.
