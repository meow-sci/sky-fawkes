# Rendering research: custom-shader meshes in KSA's 3D scene

Target: KSA build **2026.11.25.5949** (`repos/ksa-game-assemblies`, commit `618c2a1370df423099e297b20382aa419a4b04d3`). Worked example: purr2d2 at `f81951d3cd329add26201e5130b0dd4c6eb25d5e` (2026-11-25), which targets the same build.

Path conventions: decomp paths are relative to `repos/ksa-game-assemblies/current/decomp/`, stock GLSL/XML paths are relative to `repos/ksa-game-assemblies/current/Content/`, purr2d2 paths are relative to `repos/purr2d2/`. `file:N` means line N; `file:N-M` is a range.

Labels: **VERIFIED** = read in the decompiled source, shipped GLSL, or purr2d2 source at the cited lines. **INFERENCE** = reasoning from those sources that was not observed directly. **RUNTIME** = can only be confirmed by running the game (GPU validation layers, RenderDoc, frame timing). None of this was run in-game. purr2d2's own records (`docs/COMPATIBILITY.md:163`, `docs/ACCEPTANCE.md`) list native visual acceptance for 5949 as pending, so its runtime behaviour is reported, not verified here.

Other sources:
- The `ksa-coffer` skill is pinned to build 5554, so its line numbers are stale. It was used only for technique names, re-checked against 5949: the `RenderTranslucencyPass` postfix is the coffer's recommended custom-pass hook, and its `RenderGame` transpiler recipe is broken in 5949.
- The older `ksa` skill references are for build 5801 and served as orientation.
- No third-party code was copied.

---

## 1. Frame and pass structure

### 1.1 Frame order (main thread), VERIFIED

`Program.OnFrame(double currentPlayerTime, double dtPlayer)` (`KSA/Program.cs:2610-2710`) runs these steps in order:

1. `PrepareFrame` (`:2615`): waits for and applies the previous frame's jobs, applies input, then starts the next frame's simulation jobs.
2. `PrepareImGui` (`:2633`), `OnFrameEditor(dtPlayer)` (`:2634`; private, and runs in flight too: purr2d2 postfixes it for per-frame preparation), `OnFrameViewports` (`:2635`), the UI callbacks, then `ImGui.Render()` (`:2658`). The method returns at `:2660` while nothing is loaded.
3. `SafeDisposeBufferWrapper.CheckQueuedBuffers()` and `RetiredResourceQueue.CheckQueued()` (`:2687-2688`), then `StreamingUploader?.Poll()`.
4. `OnFrameController`, `LightSystem.ClearLights()` (`:2693`), `LightSystem.OnFrame(...)`, `OnFrameCelestials`.
5. `OnPreRender(dtPlayer)` (`:2748-2813`) gathers volumetric-exhaust instances per vehicle (`vehicle.AddVolumetricExhaustInstances`), updates exhaust lights and trails, spawns and updates particles, then calls `_renderer.TryAcquireNextFrame()` (`:2792`). That call waits on the frame-slot fence (`Core/Renderer.cs:397-400`).
6. `Render(...)` (`:2815-2853`) does ocean readback, then `UpdateShaderData(dtPlayer, view)` for every view (`:2833-2837`), then `UpdateRenderingResources(ResourceFrameIndex)` (`:2840`), then `RenderGame` (flight) or `RenderEditor` (editor) (`:2843-2850`).
7. `PostRender` (`:2712-2746`) submits the frame (`TrySubmitFrame`). If needed it calls `RebuildRenderer()` (`:2727-2734`). It then advances `ResourceFrameIndex = (ResourceFrameIndex + 1) % MaxFramesInFlight` (`:2735`) and calls `SuperMeshRenderSystem.OnFrameEnd()`.

`UpdateRenderingResources(int frameIndex)` (`:4769-4899`, public) runs these steps:

- It fills the per-view global UBO data for every `viewport.RendersThisFrame()` (`:4775-4790`).
- It updates vehicle part instance data with `vehicle.UpdateRenderData(viewport, frameIndex)` for every visible viewport, skipping `KittenEva` (`:4800-4820`).
- It submits explosion lights.
- It calls `LightSystem.WriteForwardLights(viewport, ref GlobalShaderBindings.LightingData(slot))` per visible view (`:4863-4871`), then `LightSystem.UpdateRenderResources`.

`Renderer.MaxFramesInFlight = 2` (`Core/Renderer.cs:27`).

### 1.2 Renderer type and targets, VERIFIED

- **Forward renderer with depth+normal prepass.** It is not a G-buffer deferred renderer. `PrePassRenderer.Render` (`KSA/PrePassRenderer.cs:278-325`) draws planet, parts, static objects, generic meshes, splines and SuperMesh opaque geometry into `OpaquePrePassData`. That is a `MultiRenderTarget` with `A2B10G10R10UNormPack32` normals, `R8UNorm` roughness and renderer depth (`KSA/PrePassData.cs:39-48`). Next it draws a translucent prepass. Clustered light culling, AO and screen cloud shadows then consume the prepass (`Program.cs:5222-5242`). `PrePassRenderer.CopyDepthImageToSrc` (`PrePassRenderer.cs:327-358`, called at `Program.cs:5297`) copies the prepass depth into the main offscreen depth (MSAA attachment when enabled). The forward opaque pass then *loads* that depth (`Program.cs:5299-5311`, depth `LoadOp.Load`, color `Clear`).
- **HDR color target**: `public readonly VkFormat ColorFormat = VkFormat.B10G11R11UfloatPack32;` (`Program.cs:230`). The target is `_offscreenTarget = new RenderTarget(_renderer, "Main Offscreen Target", extent, ColorFormat, _renderer.DepthFormat, 1, GameSettings.GetSampleCount())` (`Program.cs:1611-1620`). The format has **no alpha channel**, is unsigned (negative output is invalid), and stores 6/6/5-bit mantissas.
- **Depth**: `new Renderer(_window, VkFormat.D32SFloat, ...)` (`Program.cs:885`). Depth uses **reverse-Z**:
  - The clear depth is `0f` (`Program.cs:5305-5309`, `4983-4988`).
  - Every stock depth state uses `VkCompareOp.GreaterOrEqual` (`KSA/RenderingPresets.cs:14-38`; SuperMesh PBR `SuperMeshRenderSystem.cs:575-577`).
  - The viewport depth range is 0..1 (`Program.SetViewport`, `Program.cs:4911-4929`).
  - MSAA depth resolve uses `VkResolveModeFlags.MaxBit` (`KSA.Rendering/RenderTarget.cs:100`), which keeps the nearest sample under reverse-Z.

  For the projection matrix, infinite far plane and near-plane details, see §4.
- **MSAA**: `GameSettings.AntiAliasingMethod` defaults to `MultisampleX2` (`KSA/GameSettings.cs:1455`). The setting maps to 1/2/4/8 samples (`GameSettings.cs:3325-3339`). On AMD 5000/6000-series GPUs it is forced to CMAA2, which is single-sample post-process AA (`GameSettings.cs:2980-3000`). `RenderTarget` exposes these members (`RenderTarget.cs:36-61`):
  - `ColorImage`/`DepthImage`: the single-sample "output" or resolve images.
  - `ColorAttachment`/`DepthAttachment`: the MSAA image when multisampled, otherwise the output.
  - `ColorMsaa`/`DepthMsaa`.
  - `Samples`.
- **Rendering API**: dynamic rendering (`vkCmdBeginRendering`) and synchronization2 barriers (`BarrierBatch`, `PipelineBarrier2`) everywhere. Pipelines are created with `VkPipelineRenderingCreateInfo` through `RenderTarget.SetupGraphicsPipeline(ref VkGraphicsPipelineCreateInfo)` (`RenderTarget.cs:361-400`). That call fills the color, depth and stencil formats and `RasterizationSamples = Samples`, and sets `RenderPass = NullHandle`.

### 1.3 Main view pass order (`Program.RenderGame`, `Program.cs:5157-5497`), VERIFIED

| # | Step | Lines |
|---|---|---|
| 0 | Secondary viewports are rendered first: `RenderViewport(cmd, viewport, frame)` for each visible non-main view | 5173-5184 |
| 1 | `SuperMeshRenderSystem.ClearBuckets(main)`, Kitten/EVA `UpdateRenderData`, parachutes, seated crew | 5188-5203 |
| 2 | Planet mesh generation and clutter update (compute) | 5211-5220 |
| 3 | Depth/normal **prepass**, cloud screen shadows, AO, clustered-light shadow and compute passes, volumetric-trail shadow cascades, terrain sun shadow, CSM cascades | 5221-5283 |
| 4 | Clear the offscreen depth, then `PrePassRenderer.CopyDepthImageToSrc` | 5287-5297 |
| 5 | **Opaque forward pass** (`_offscreenTarget.BeginRendering`, color clear, depth load): stars, sun, distant celestials, `GenericMeshRenderer`, `SplineRenderer`, `PartModelRenderer.ColorData`, static objects, rings, planet, `SuperMeshRenderSystem.RenderMainPass`, gizmos, blended static objects. `EndRendering` resolves MSAA | 5299-5357 |
| 6 | Particle simulation plus **opaque particles** | 5359-5360 |
| 7 | Barrier color and depth to sampled. **Ocean** (`_oceanRenderer.Render`), which writes ocean depth (per purr2d2) | 5361-5376 |
| 8 | **Atmosphere + clouds composition** (`_planetTransparenciesRenderer.Render`, compute; samples scene depth) | 5378-5391 |
| 9 | Barrier color and depth back to attachment. **Volumetric exhausts** (`_volumetricExhaustRenderer.Render`) | 5392-5401 |
| 10 | `_transparenciesMsaaResolve.ApplyTransparenciesMsaaIfEnabled(...)` (see §1.5) | 5402 |
| 11 | `PartModelGlass` color, raytraced translucent (IVA) | 5403-5407 |
| 12 | **`SuperMeshRenderSystem.RenderTranslucencyPass(RenderedViewport, cmd, useCustomRenderPass: true)`**: purr2d2's hook and the recommended falling-star hook | 5408-5411 |
| 13 | **Translucent particles** `ParticleSystem.WriteCommandsColorTranslucent` | 5412 |
| 14 | `ResolveAttachments(cmd, inResolveDepth: false)` (MSAA color is resolved to `ColorImage`) | 5413 |
| 15 | Underwater composition | 5414-5418 |
| 16 | **Sunbloom** (lens flare/sun bloom) then **overall bloom** (main view only) | 5419-5425 |
| 17 | Part selection outline, `SingleToMultisamplePass` (copies the resolved color back into the MSAA attachment), orbit lines, gizmos, resolve again, grid, radiation belts, gauges | 5426-5457 |
| 18 | AA prepare (CMAA2), HDR scene composite, swapchain pass with the **tonemap composite** plus ImGui, HDR present | 5458-5493 |

**Secondary viewports** (`Program.RenderViewport`, `Program.cs:4931-5104`) use a shorter pipeline:

- No depth/normal prepass. Only a clutter depth prepass, when terrain is shown (`:4969-4975`).
- The opaque pass (`:4977-5044`), then atmosphere and clouds (`:5045-5049`), then sunbloom (`:5050-5059`), then `SingleToMultisamplePass` (`:5061-5068`).
- **`RenderTranslucencyPass(..., useCustomRenderPass: true)`** (`:5071`), then orbit lines, gizmos and resolve (`:5072-5080`).
- AA prepare and the per-viewport composite into `viewport.MainTarget` (`:5090-5103`).
- No volumetric exhaust, no particle passes and no overall bloom in secondary views.

**Editor** (`Program.RenderEditor`, `Program.cs:5499-5637`) runs these passes: prepass, opaque pass, `RenderTranslucencyPass(..., true)` (`:5584`), gizmos, resolve, sunbloom, overall bloom, composite. It has no atmosphere, exhaust or particles.

### 1.4 Post-processing, exposure and radiance scale, VERIFIED unless marked

- **Tonemap**: the `Content/Core/Shaders/PostProcess/composite.frag:30-48` push constant block supplies tonemapper index, exposure and gamma. Output is SDR through `tonemapSwitch(...)`, or GT7 for HDR displays. `CompositeData` (`KSA/CompositeData.cs`) is filled once in `Program.SetTonemapperSettings()` (`Program.cs:5778-5786`) from `GameSettings.Current.Graphics.TonemapExposure`, default **1.25** (`GameSettings.cs:392`, user range 0.001-10000 `:2268`). Exposure is **fixed: there is no auto-exposure or eye adaptation.** `MeshDrawContext.CamExposure` is hard-coded `1f` (`SuperMeshRenderSystem.cs:424`). Every tonemapper multiplies `color * exposure` first (`PostProcess/Tonemapping/Tonemapping.glsl:5-102`).
- **Bloom** (`KSA/OverallBloomRenderer.cs`): main view (and editor) only, run on the resolved `ColorImage` after translucents (`Program.cs:5425`).
  - **Threshold bloom**: Kawase, threshold **3.0** linear luminance, compared before exposure. `_blurThreshold = 3f` (`:30`); test `dot(rgb, lum) < blurThreshold` (`PostProcess/kawase_downsample_with_thresholds.comp:97-101`). Final add scalar 0.34 (`:26`); on by default with `GameSettings.Graphics.ThresholdBloom` (`GameSettings.cs:382-383`).
  - **Global bloom**: blur scalar 0.1, lerped (`:20`, `:52`, `:193`); on by default.
  - Secondary viewports get sunbloom only (`Program.cs:5058`).
- **Practical HDR scale for emissive effects** (INFERENCE, consistent with purr2d2):
  - Scene radiance is linear with exposure 1.25. Values around 1 display as mid/bright tones. Anything above luminance 3 feeds the threshold bloom.
  - purr2d2's blade uses `color.a = 8` as an HDR multiplier on a saturated tint, with a white core of `1.5 * 8 = 12` (`src/Rendering/SaberRenderer.cs:379`; `Assets/Shaders/Content/Purr2D2/SaberRibbonFragment.glsl:39-43`). Its sparks use up to 9 (`SaberRenderer.cs:343`). Its docs say "the halo is visible without bloom; the game's bloom can add further spill" (`docs/research-rendering.md:11`).
  - For plasma, target **~0.3-1.2 per channel** in the soft outer sheath and trail. That range keeps its hue: it stays below display white and below the bloom threshold. Use **~3-10** in the stagnation/shock core, which blooms and clips white-hot. Scale both by a user "intensity" multiplier. §1.5 gives the tonemapper numbers behind this.
  - See §1.5 for the stock exhaust plume's own emission constants.
- B10G11R11 tops out near 65,000 and has coarse precision. Additive stacking of many overlapping layers is cheap but quantised. Avoid relying on tiny increments.

### 1.5 Stock plumes, transparencies and radiance constants

**Tonemapper**, VERIFIED unless marked:
- The default is `Tonemapper.Hable` (`GameSettings.cs:388-389`).
- The curve is built from default `HableFilmicToneCurve.UserCurveParams()` in `Program.SetTonemapperSettings` (`Program.cs:5778-5786`).
- It is normalised so the white point maps to 1 (`KSA/HableFilmicToneCurve.cs:261-268`), then applied per channel and clamped to [0,1] (`Content/Core/Shaders/PostProcess/Tonemapping/HableTonemapping.glsl:40-51`).
- INFERENCE from those default parameters: display white is reached at about **1.17 linear per channel**, which is a white point of about 1.47 after the 1.25 exposure.
- Because clipping is per channel, an orange emitter above about 1.2 drifts toward yellow-white. That is a desirable look for a stagnation core, but not for the outer sheath.

**Scene reference radiances**, VERIFIED unless marked:
- The sun colour is (1,1,1) (`StellarBodyTemplate.cs:19`; set at `Program.cs:3310`).
- Direct PBR lighting is `(kD*albedo/PI + spec) * NdotL * sunColor`, with `PbrExposure = 1` (`Content/Core/Shaders/Common/Lighting.glsl:116-118`; `Program.cs:1471`). INFERENCE: sunlit diffuse hulls sit at about 0.1-0.3 linear.
- Emissive maps reach about 1.6 (`Lighting.glsl:13`).
- **Stock hull heat glow** is `pow(LUT(temp), 2) * 2.25`, so it is at most 2.25 (`Content/Core/Shaders/Mesh/MeshIndirect.frag:298-305`). falling-star's sheath should sit on top of this; it should not replace it.
- **Explosions**: `Content/Core/ExplosionAssets.xml:19-21` carries this author note: "Emission 6 reads orange at a distance in daylight; 9 clips to white and 4 turns brown." This is the best stock calibration point for a hot orange additive emitter, and it matches the 3-10 core range.

**Volumetric exhaust** (`KSA/VolumetricExhaustRenderer.cs`), VERIFIED:
- It runs at step 9 of §1.3. It is a **rasterised raymarch**: plume bounding meshes are drawn into private reduced-resolution targets. Those targets are RGBA16F colour, R8 transmittance, R16F depth and RG16F interval, combined with weighted-blended order-independent transparency (`:2201-2217`, `:2260-2266`; `VolumetricExhaust.frag:479-500`).
- Compute passes then run in this order (`:1245-1257`):
  1. Depth downscale.
  2. Order-independent normalise, deep-composited with clouds.
  3. Denoise and upscale.
  4. Optional refraction copy (§5.3).
  5. `Upscaling/Compose.comp`.
- Emission is `shockCoherence * emissiveDensity * emissiveBrightness * gradient`, integrated along the ray (`VolumetricExhaust.frag:137-146, 405-406, 583`).
- Asset `Emission` brightness is 50-1000 (`Content/Core/ExhaustAssets.xml:17, 335, 718, 1101`). INFERENCE: plume cores land at about 10-100+ linear.
- Main view only. This is a far heavier technique than falling-star needs. **Do not copy it for version 1**.

**`TransparenciesMsaaResolve`** (`KSA.Rendering.Atmosphere.Rendering/TransparenciesMsaaResolve.cs`), VERIFIED:
- **The problem it solves**: clouds, ocean and exhaust are computed once per pixel by compute shaders. With MSAA on, compute cannot write the MSAA colour directly.
- **Side buffers**: those effects therefore write a side colour buffer and a coloured transmittance buffer (B10G11R11). The buffers are cleared each frame to 0 and (1,1,1) (`:115-120, 393-412`).
- **The resolve**: `ApplyTransparenciesMsaaIfEnabled` (`Program.cs:5402`) writes `sample = sample*T + color` into every MSAA sample, taking the depth-closest 3×3 neighbour (`TransparenciesMsaaResolve.comp:24-77`).
- **Fallback**: without `shaderStorageImageMultisample` it draws two full-screen quads, one multiplicative and one additive (`:277, 292`).
- **Without MSAA** it returns early (`:303`), and the effects `imageStore` straight into `ColorImage` instead (`Upscaling/Compose.comp:77-83`).
- **Consequence for falling-star**:
  - By the time the translucency postfix runs, the MSAA colour attachment *already contains* atmosphere, clouds and exhaust, in both the MSAA and non-MSAA cases. Additive raster there is correct and simple.
  - Do **not** write into the transparency buffers. They are consumed before the hook, exist only with MSAA, and a pure emitter has T = 1 anyway.

---

## 2. How purr2d2 injects its draws (worked example), VERIFIED from purr2d2 source

### 2.1 Hooks (Harmony, installed in `SaberRenderer.Initialize`, `src/Rendering/SaberRenderer.cs:70-89`)

| Target | Kind | Purpose |
|---|---|---|
| `SuperMeshRenderSystem.ClearBuckets(IViewport)` | postfix `AfterClearBuckets` (`:568-580`) | Clears this viewport's per-view blade list (keyed by `viewport.ShaderSlot`). Re-submits detached sabers for `ViewportType.Main or Secondary` views, outside the editor. Called once per view per frame before any of that view's passes (`Program.cs:5189`, `4947`, `5515`). |
| `SuperMeshRenderSystem.RenderTranslucencyPass(IViewport, CommandBuffer, bool)` | postfix `AfterTranslucencyPass(IViewport viewport, CommandBuffer commandBuffer, bool useCustomRenderPass)` (`:582-587`) | **The draw.** Records into the frame's primary command buffer for that view. |
| `Program.UpdateRenderingResources(int)` | prefix `BeforeRenderResources` (`:589-594`) | Submits point lights after `LightSystem.ClearLights` and before `WriteForwardLights` (§7). |
| `Program.Dispose()` | prefix `BeforeProgramDispose` (`:596`) | GPU teardown before KSA destroys the device. |
| `OceanRenderer.PerformScreenCopy(CommandBuffer, IViewport)` postfix + `SunbloomRenderer.Render(CommandBuffer, IViewport, int)` prefix | water path (`SaberRenderer.Water.cs:56-71`) | Captures ocean context and draws blades late over water. Specialised; falling-star does not need it at first. |

Per-frame CPU preparation runs in a postfix on private `Program.OnFrameEditor(double)` (`src/Runtime/GameHooks.cs:33-34` → `SaberRuntime.Frame` → `_renderer.ConfigureVfx(...); _renderer.Prepare();`, `src/Runtime/SaberRuntime.cs:197-199`). That runs every frame on the main thread, outside command recording, before `OnPreRender`.

### 2.2 Recording inside the translucency postfix (`SaberRenderer.DrawPass`, `:264-320`)

- **Command buffer**: the `CommandBuffer` argument of `RenderTranslucencyPass`. It is the frame's single primary buffer, already recording. purr2d2 never allocates, begins or submits its own.
- **Rendering scope**: with `useCustomRenderPass == true` (every stock caller; `Program.cs:5071`, `5410`, `5584`), KSA has already called `EndRendering()` before the postfix runs (`SuperMeshRenderSystem.cs:508-517`). purr2d2 therefore:
  1. Forces barriers: `BarrierBatch` with `color` → `ImageBarrierInfo.Presets.ColorAttachmentReadWrite` and `depth` → `DepthStencilAttachmentReadWrite`, both `inForceBarrier: true`, then `SubmitAndFlush(commands)` (`:284-288`).
  2. Begins its own dynamic rendering on **`target.ColorAttachment` / `target.DepthAttachment`**. These are the MSAA images when MSAA is on. Both use `LoadOp.Load`/`StoreOp.Store` and `ResolveMode.None`; stencil is attached when `depth.HasStencil`; render area is `new VkRect2D(target.Extent)` (`:290-317`).
  3. Draws, then `EndRendering()` in `finally` (`:317-319`).
  4. Leaves the MSAA resolve to KSA (`Program.cs:5413`, `5080`), so the effect is included in bloom and AA.

  With `useCustomRenderPass == false` the caller still owns an open scope; purr2d2 then only appends draws (`:276-280`). No stock caller passes `false` in 5949.
- **Viewport and scissor**: `Program.SetViewport(commands)` (`:326`). It sets the dynamic viewport and scissor to `RenderedViewport.Size`, depth 0..1 (`Program.cs:4911-4929`). `RenderedViewport` is the view being rendered (`Program.cs:4933`, `5185`).
- **Camera matrices**: `var camera = viewport.GetCamera(); var projection = camera.MVP.viewProjection;` (`:324-325`). This is a `float4x4` view-projection for that viewport in **camera-relative (Ego) space**. Every draw builds a `double4x4` model matrix in Ego coordinates, packs it to float, and pre-multiplies (row-vector convention): `Mvp = float4x4.Pack(in model) * projection` (`:438`, `:491`, `:516`). Vehicle-attached effects use `vehicle.GetMatrixAsmb2Ego(camera)` and `part.MatrixAsmb2Ego(in vehicleMatrix)` (`:455-456`). Culling uses `camera.IsSphereOutsideFrustum(centerEgo, radius)` (`:396`). Pixel size uses `camera.MVP.projection.M22` and `viewport.OffscreenTarget.Extent` (`:403-404`).
- **Draws**: bufferless. `commands.BindPipeline(VkPipelineBindPoint.Graphics, pipeline)`, `commands.PushConstants(_layout, VertexBit | FragmentBit, ByteSize.Zero, push)` with a 128-byte struct, then `commands.Draw(vertexCount, instanceCount, 0, 0)`. Geometry is generated from `gl_VertexIndex`/`gl_InstanceIndex` (`:445-448`, `:496-498`; `SaberRenderer.Sparks.cs:144-155`).

### 2.3 Pipelines and layouts (`SaberRenderer.Prepare`/`BuildPipeline`, `:92-148`, `:218-262`)

- `Program.GetRenderer()` returns `Core.Renderer` (`Program.cs:642`). `renderer.Device` is a `DeviceEx`.
- **Layout**: one `VkPushConstantRange { StageFlags = VertexBit|FragmentBit, Offset = ByteSize.Zero, Size = ByteSize.Of<GlowPush>() }`. Created with `renderer.Device.CreatePipelineLayout(default(ReadOnlySpan<VkDescriptorSetLayout>), new ReadOnlySpan<VkPushConstantRange>(ref range), null)` (`:114-121`). No descriptor sets.
- **Pipeline** (`:218-262`):
  - Shader stages from `ModLibrary.Get<ShaderReference>("Purr2D2_Glow_Vert")?.Shader` (a `VkShaderModule?`), `Name = Presets.Entrypoint.Main`.
  - `DynamicState = renderer.DynamicStateInfo` (viewport + scissor, `Core/Renderer.cs:77-81`, `153-157`).
  - `ViewportState = renderer.ViewportState`.
  - An empty `VkPipelineVertexInputStateCreateInfo`, deliberately stack-local.
  - `InputAssemblyState = Presets.InputAssembly.TriangleStrip`.
  - `RasterizationState = Presets.Rasterization.Fill.CullNone`.
  - **`DepthStencilState = RenderingPresets.ReverseZDepthStencil.DepthTestNoWrite`** (test on, write off, `GreaterOrEqual`; `RenderingPresets.cs:32-38`).
  - A one-attachment `ColorBlendState`.
  - Then **`target.SetupGraphicsPipeline(ref info)`** injects the dynamic-rendering formats and the sample count of that viewport's target. Created with `renderer.Device.CreateGraphicsPipeline(default(VkPipelineCache), info, null)`.
- **Blend** (`src/Rendering/SaberBlendState.cs`): `One + One` additive on RGB, `ColorWriteMask = R|G|B`, alpha untouched. purr2d2 avoids `RenderingPresets.BlendState.BlendAdditive`, whose destination factor is `DstAlpha` (`docs/research-rendering.md:13`). Copy this blend.
- **Cache key**: pipelines are cached per `(VkSampleCountFlags Samples, VkFormat Color, VkFormat Depth)` read from each visible `viewport.OffscreenTarget`. That means `target.Samples`, `target.ColorImage?.Format` and `target.DepthImage?.Format` (`:43`, `:124-144`, `:215-216`). Views can differ: crew portraits, camera windows and the main view with MSAA. Resizes do not invalidate pipelines (`docs/research-rendering.md:37`). The draw looks up the current key and **skips the view** if no pipeline exists yet (`:266-267`). `Prepare()` creates it on the next frame. No pipeline is ever created inside recording.
- **Water variant** (`SaberRenderer.Water.cs:123-211`): it shows the descriptor path for sampling scene depth. It binds `GlobalShaderBindings.DescriptorSetLayout` at set 0 and its own set with a `CombinedImageSampler` (depth) and a `UniformBuffer`. Sets come from `device.CreateDescriptorPool`/`AllocateDescriptorSets` (`:126-136`). It uses one host-visible UBO slot per frame in flight (`renderer.Allocator.CreateBuffer(new BufferEx.CreateInfo{...UniformBufferBit, HostVisible|HostCoherent})`, `.Map()`, stride aligned to `Utils.MinUniformBufferOffsetAlignment`, `:138-145`). Descriptor writes go through `Device.UpdateDescriptorSets` per frame index (`:234-240`). It also shows that pipelines can supply their own `VkPipelineRenderingCreateInfo` instead of `SetupGraphicsPipeline` (`:187-209`).

### 2.4 Resource lifetime

- No per-frame GPU allocations, no waits and no uploads in the draw callback (`docs/research-rendering.md:37`). The saber path owns no vertex buffers at all.
- Shader modules belong to `ModLibrary`. KSA destroys every `ShaderReference.Shader` in `Program.Dispose` (`Program.cs:1551-1556`), so the mod must never destroy them. Modules the mod compiles itself with `ShaderModuleUtils.FromString` (water) are the mod's to destroy (`SaberRenderer.Water.cs:338-339`).
- **Shutdown**: a prefix on `Program.Dispose` calls `device.WaitIdle()` and destroys pipelines and layouts (`SaberRenderer.cs:596-626`). That runs before `Program.Dispose` (`Program.cs:1475-1584`) tears down viewports, SuperMesh and the device. The StarMap `Unload` hook runs after the device is gone and must not touch the GPU (`src/Mod.cs:67-86`; `docs/research-rendering.md:39`).
- **Renderer rebuild** (`Program.RebuildRenderer`, `Program.cs:5668-5776`; triggered by resize, MSAA change or settings) calls `Device.WaitIdle()`, rebuilds targets with possibly new sample counts, and rebuilds stock systems. purr2d2 does nothing special. A new sample count produces a new cache key, so new pipelines are built next frame and old ones stay cached. Rebuild happens in `PostRender` or at the start of `Render`, never during recording.
- **Errors**: every hook is wrapped in try/catch. A GPU-path exception latches `_gpuFailed = true` and logs once (`:582-587`, `:561-566`), so a broken pipeline cannot crash the frame loop.

---

## 3. Shader assets

### 3.1 Declaration and loading, VERIFIED

- **XML tag**: `contentTagTable.Bind("Shader", typeof(ShaderReference), ModLibrary.AllFiles)` (`KSA/GameContentTags.cs:28`). The class is `public class ShaderReference : FileReference, IComboable` (`KSA/ShaderReference.cs:21`). The only XML attributes are `Id` (`KSA/SerializedId.cs:13-18`), `Test`, and `[XmlAttribute("Path")] public string LocalPath` (`KSA/FileReference.cs:10-11`). There is **no** stage, define or entry-point attribute. The entry point is always `"main"` (`RenderCore/ShaderModuleUtils.cs:67,89`), and an unknown attribute is a content error (`KSA/ContentDeserializer.cs:86`).
- **Mod wiring**: `mod.toml` `assets = [...]` (`[TomlField("assets")]`, `KSA/Mod.cs:56-57`) lists the asset XML files. Each must have an `<Assets>` root (`KSA/ContentLoader.cs:239-292`).
- **Path resolution**: `Path` resolves relative to the **mod root** (the folder holding mod.toml), not relative to the XML file. The chain is `ModPath => Mod.GetPath(LocalPath)` (`FileReference.cs:16`), and `GetPath` is `Path.Combine(DirectoryPath, localPath)` (`Mod.cs:294-297`). Hence purr2d2's `Path="Assets/Shaders/SaberGlow.vert"` (`Assets/purr2d2.xml:57-60`). Mods are searched in `Content/<id>` and then `<Documents>/mods/<id>` (`ContentLoader.cs:197-211`).
- **Ids are global**: one `KeyHash` namespace shared by all file kinds and all mods, where the first row wins (`ContentLoader.cs:513`). Prefix every Id, e.g. `FallingStar_PlasmaShell_Vert`.
- **Stage** comes **only from the file extension**, via `ShaderModuleUtils.ShaderStageFromFileExtension` (`ShaderModuleUtils.cs:160-177`). The match is case-sensitive:
  - `.vert`, `.frag`, `.comp`, `.geom`, `.tesc`, `.tese`, and the ray-tracing extensions are accepted.
  - Anything else throws `ArgumentOutOfRangeException`.

  **A `.glsl` file can therefore never be a `<Shader>` entry point.** purr2d2 uses `.glsl` only for *headers*: entry points are `SaberGlow.vert`/`.frag`, and they `#include "Content/Purr2D2/SaberVfxCommon.glsl"`.
- **Compilation timing**: compiled **eagerly during `ModLibrary.LoadAll`** at boot (`Program.cs:1026`) on thread-pool workers (`ContentLoader.cs:99-109`, `466-493`). The chain is `ShaderReference.DoLoad` → `Compile()` → `ShaderModuleUtils.FromFile` (`ShaderReference.cs:74-107`, `154-166`). Compilation is not lazy, and there is no on-disk SPIR-V cache: GLSL is recompiled every launch. Only the `VkPipelineCache` persists, to `<Documents>/PipelineCache.bin` (`Program.cs:886-889`). That cache is exposed as `public VkPipelineCache PipelineCache` on the renderer (`Core/KSADeviceContextEx.cs:95`), and mods can pass it to `CreateGraphicsPipeline` instead of `default` (INFERENCE: standard Vulkan usage).
- **Obtaining the module in C#**: `ModLibrary.TryGet<ShaderReference>("Id", out var r)` (`KSA/ModLibrary.cs:700`), then `r.Shader` (`public VkShaderModule? Shader { get; private set; }`, `ShaderReference.cs:36`). It is `null` if compilation failed. `ModLibrary.Get<T>(id)` **throws** on a missing Id (`ModLibrary.cs:953-962`); purr2d2's `?.` never fires and only its try/catch protects it. The game owns and destroys these modules (`Program.cs:1551-1556`). `ShaderReference.CompileVariantWithCustomOptions(CompileOptions)` (`ShaderReference.cs:109-126`) returns a **caller-owned** variant, e.g. with macro defines.
- **Compile errors**: during load they are caught, `LoadFailed = true` is set, and a content error `"Load threw ShaderCompilationException: <first line>"` is recorded (`ContentLoader.cs:105-117`, `386-401`) and printed after `LoadAll` (`ModLibrary.cs:617-638`). The reference stays registered with `.Shader == null`. Ad-hoc `ShaderModuleUtils.FromString/FromFile` throw `ShaderCompilationException` and its siblings, with the shaderc log as the message (`ShaderModuleUtils.cs:65-128`).
- **Hot reload**: inert in this build. `ShaderReloader` is constructed (`Program.cs:1441`) but never enabled (`KSA.AssetReloader/ShaderReloader.cs`).

### 3.2 `#include` resolution, VERIFIED

- shaderc's include callback is `ShaderC.Callbacks.ResolveInternal` (`Brutal.ShaderCApi/ShaderC.cs:247-285`). It resolves **only relative to the requesting file's directory**: `Utf8.Path.Combine(Utf8.Path.GetDirectoryName(requestingSource), source)` (`:253`).
  - There are no global include directories.
  - `<>` and `""` behave the same.
  - The include depth limit is 200.
  - Nested headers resolve relative to themselves.
- `#extension GL_GOOGLE_include_directive : require` is optional. 243 of the 251 stock entry files that include headers omit it. purr2d2 declares it anyway, which is harmless.
- **The "Content" quirk**: after each include, `ShaderReference.OnIncludeResolved` (`ShaderReference.cs:128-152`) calls `ShaderReloader.GetModPath` (`ShaderReloader.cs:49-53`), which does `Substring(fullPath.IndexOf("Content"))`. If the path has no `Content` segment, this throws. The throw is caught and logged as an error, but **the compile still succeeds**; only dependency bookkeeping is affected. purr2d2 therefore keeps its headers under `Assets/Shaders/Content/Purr2D2/` and includes them as `"Content/Purr2D2/X.glsl"` from `Assets/Shaders/*.vert` (`docs/research-rendering.md:29-33`; checked by `tools/check_saber_shaders.py:71-109`). Copy this layout to avoid a spurious error line per include. (INFERENCE: on macOS an install path inside an app bundle, `.../Contents/...`, also matches `IndexOf("Content")` and silently gives a wrong key. That is still harmless.)
- **Stock headers** (`Content/Core/Shaders/Common/Camera.glsl` etc.) can only be included through a path relative to the including file. That path is not portable for a mod in `Documents/mods/<id>`. There are two workable options:
  1. Do not include stock headers. Re-declare the few needed blocks yourself (recommended for falling-star, which needs only push constants plus optionally one sampler).
  2. Use purr2d2's water technique. Flatten your own includes in C#, then compile with `ShaderModuleUtils.FromString(device, utf8Source, stage, options, debugName: stockRef.ModPath + "\0")`, where `stockRef` is a stock `ShaderReference` such as `"UnderwaterPostProcessCompute"`. shaderc then resolves the remaining native includes beside that stock shader (`src/Rendering/SaberRenderer.Water.cs:153-164`; `src/Rendering/SaberWaterShaderSource.cs`). The resulting module is mod-owned and must be destroyed by the mod.
- The top-level `Content/*.glsl` files (`AtmosphereData.glsl`, `AtmosphereFunctions.glsl`, `CloudFunctions.glsl`, `SegmentData.glsl`, ...) are unreferenced duplicates of headers under `Content/Core/Shaders/**`. Some of their own relative includes would not resolve from that location. **Do not include them.**

### 3.3 Compile options and dialect, VERIFIED

- `ShaderModuleUtils.Init(VulkanHelpers.Api.VERSION_1_4, raytracing)` sets the target env to Vulkan 1.4 / SPIR-V 1.6 (`ShaderModuleUtils.cs:24-55`). It defines only `RAY_QUERIES_SUPPORTED` when supported, and sets no optimization flag or `-g`. Per-pipeline macros (`INSTANCED`, ...) are added by stock C# through `CloneDefaultCompileOptions()` + `AddMacroDefinition(...)` (e.g. `SuperMeshRenderSystem.cs:562-563`).
- Stock GLSL uses `#version 450` (261 files) or `#version 460` (28 files). Extensions are rare:
  - `GL_EXT_nonuniform_qualifier`, `GL_EXT_samplerless_texture_functions` and subgroup extensions.
  - A few `GL_EXT_scalar_block_layout` / `GL_EXT_buffer_reference` uses, in ground-clutter compute only.

  The game ships **tessellation** shaders (`Shaders/Planet/PlanetTess*.tesc/.tese`, `Water/Geometry/OceanTess*`) but **no geometry shaders**. For device-feature availability see §8.
- `Content/Core/DefaultAssets.xml` declares 244 stock `<Shader>` rows, e.g. `<Shader Id="DistantSphereVert" Path="Shaders/DistantSphere.vert" />` (`:53`).
- **Recommendation**:
  - Use `#version 450` and plain GLSL with push constants.
  - Validate offline with `glslangValidator -V --target-env vulkan1.2` or `vulkan1.3`, as purr2d2 does (`tools/check_saber_shaders.py:112-141`).
  - Check that the reflected push-constant layout matches the C# struct.

---

## 4. Camera and space conventions

### 4.1 Ego space and vehicle frames, VERIFIED

- **Ego** = camera position as origin, with **ECL axes** (no rotation):
  - `Camera.EclToEgo(p) = p - PositionEcl` (`KSA/Camera.cs:241-251`).
  - `public double3 GetPositionEgo(IPosition)` subtracts in double, and uses physics-bubble-local positions for vehicles in the same bubble (`Camera.cs:254-267`).
  - The **view matrix is rotation only**: `_vp.view = CreateFromQuaternion(Ego2View)`, `_vp.viewProjection = view * projection` (`Camera.cs:501-506`).
  - View axes are forward −Z, right +X, up +Y (`Camera.cs:75-79`): right-handed, OpenGL-style view space.
- `public ViewProjection MVP => _vp;` (`Camera.cs:65`). `KSA/ViewProjection.cs:6-14` defines `struct ViewProjection { float4x4 view; float4x4 projection; float4x4 viewProjection; }`. Near and far are `Camera.NearPlane => 0.1f` and `FarPlane => 1.4959786E+11f`, which is 1 AU (`Camera.cs:29-31, 69-71`).
- **Vehicle → Ego**:
  - `public double4x4 GetMatrixAsmb2Ego(Camera camera)` and `GetMatrixAsmb2Ego(double3 bodyPositionEgo)` (`KSA/Vehicle.cs:1539-1550`) compute `CreateFromQuaternion(Asmb2Ego) * CreateTranslation(bodyPositionEgo - CenterOfMassAsmb.Transform(Asmb2Ego))`.
  - `Asmb2Ego`/`Body2Ego` equal `Body2Cce` (`Vehicle.cs:577-601`).
  - Per part: `public double4x4 MatrixAsmb2Ego(ref readonly double4x4 matrixVehicleAsmb2Ego)` (`KSA/Part.cs:1291`).
  - In the editor, the edited craft uses `Editor.EditingSpace.GetMatrixAsmb2Ego(MainViewport.GetCamera())` (`Program.cs:4823`).
- **Culling**:
  - `public bool IsSphereOutsideFrustum(double3 positionEgo, double radius)` (`Camera.cs:555-567`).
  - `Vehicle.IsLargeEnoughToRender(Camera)`, which skips sub-pixel vehicles (`Vehicle.cs:4923-4927`).
  - `Vehicle.BoundingSphereRadiusBody` (`:620`).
  - Stock culling centre `GetPositionEgo(this) + MassToGeometryAsmb.Transform(Asmb2Ego)` with `Props.ComputeBoundingSphereRadiusAsmb()` (`Vehicle.cs:2693-2694`).
- **Matrix convention**: Brutal.Numerics uses **row vectors** (`v * M`). Translation lives in row W (`double4x4.cs:935-943`), `float4.Transform` multiplies by rows (`float4.cs:2390-2396`), and products compose left-to-right, so the order is `model * viewProj`. Matrices are uploaded raw and GLSL multiplies `M * v`; the memory layouts coincide, e.g. `Mesh/MeshIndirect.vert:78,111` does `worldMatrix * vec4(localPos,1)` then `global.camera.viewProjection * world`.
- **Precision recipe** (VERIFIED as stock practice). Compose the vehicle matrix in **double** Ego, `Pack` it to float, then multiply by the float view-projection:
  - `PartTreeRenderData.cs:2302` does `float4x4.Pack(in inMatrixVehicleAsmb2Ego)`, then `ModelMatrix = partInAsmb * vehicleAsmb2Ego` (`:2366`).
  - purr2d2 does `float4x4.Pack(in model) * camera.MVP.viewProjection` (`SaberRenderer.cs:438`).

  Because Ego is camera-relative, float error stays at the camera-to-vehicle distance scale. For falling-star:
  - Store mesh vertices in **vehicle assembly space** (metres, float).
  - Push `asmb2Clip = float4x4.Pack(vehicle.GetMatrixAsmb2Ego(camera)) * camera.MVP.viewProjection`, plus the camera position in assembly space (from `Invert(asmb2Ego)`) for view-dependent terms.

### 4.2 Projection and depth, VERIFIED

- `RenderCore/ReverseDepthBufferUtils.cs:8-37` `CreatePerspectiveFieldOfViewReverseZ`:
  - `M11 = cot(fov/2)/aspect`.
  - `M22 = −cot(fov/2)`: **the Vulkan Y flip is baked into the projection**, and the viewport keeps positive height (`Program.cs:4911-4929`).
  - `M33 = n/(f−n)`, `M34 = −1`, `M43 = n·f/(f−n)`, `M44 = 0`.

  This is **reverse-Z with a finite but astronomically far plane** (0.1 m to 1 AU): near maps to 1, far to about 0, and NDC z ≈ n/viewDepth.
  - Linear view depth from a depth sample: `viewZ = n·f/(d·(f−n)+n)`, as in `Common/SceneDepthTest.glsl:6-18`. A sample `d <= 0` means sky.
  - Simplified form: `viewZ ≈ nearPlane / d` (`Particles/Render/Volumetric.frag:100-104`).
- There is **one projection per camera per view**, with no near/far depth partitions for planets versus vehicles. A few far-object shaders write `gl_FragDepth` themselves (`StaticCelestialDistance.frag:67-71`).
- The default FOV is 50°.
- **No TAA and no projection jitter.** The only Halton/jitter is inside cloud upscaling. CMAA2 is a post-process (INFERENCE from a code search, high confidence).
- **Winding**: stock part pipelines use `FrontFace = CounterClockwise, CullMode = BackBit` with this projection (`KSA/PartModelRenderer.cs:197-200`; SuperMesh `SuperMeshRenderSystem.cs:568-569`). Use the same front face for shells built from part geometry.

### 4.3 Global per-view UBO, VERIFIED

- C#: `KSA/GlobalShaderBindings.cs`.
  - Set layout `GlobalShaderBindings.DescriptorSetLayout` (`:57`) and per-view set `VkDescriptorSet DescriptorSet(int viewportIndex)` (`:63`, current frame).
  - Binding 0 is the per-view `Global` UBO. Binding 1 is session constants. **Binding 2 is the `SunTransmittance` storage buffer**, new in 5949, fragment and compute stages only (`:128-154`).
  - There are 8 view slots per frame in flight (`:162-181`).
  - Writable data is filled each frame in `UpdateRenderingResources` (`Program.cs:4774-4790`): `ref UboCameraData CameraData(int slot)` (`:78`) and `LightingData/CelestialData/VesselData` (`:83-96`).
- `UboCameraData` (`KSA/UboCameraData.cs:6-48`) matches GLSL `struct Camera` in `Content/Core/Shaders/Common/Global.glsl:16-39`:
  - `viewProjection, view, projection, inverseView, inverseProjection` (all `mat4`)
  - `vec4 cameraPosition`, which is **absolute ECL packed to float** (lossy; `Program.cs:3261-3286`). In shaders the camera is at the origin.
  - `nearPlane, farPlane, aspectRatio, screenWidth, screenHeight, pbrExposure, time, simSpeed, frame, sdfResolution, deltaTime, pad0`
  - `mat4 galacticPlane`, `vec4 starObserver`
- The block is `layout(set = SET_GLOBAL, binding = 0) uniform Global { Camera camera; GlobalLighting lighting; Celestial celestial; Vessel vessel; } global;` (`Global.glsl:188-194`). `Common/Camera.glsl` simply includes `Global.glsl`.
- **Mods can bind it.** `GridPass` builds a layout `{GlobalShaderBindings.DescriptorSetLayout, own}` and binds `GlobalShaderBindings.DescriptorSet(viewport.ShaderSlot)` at set 0 (`KSA/GridPass.cs:123-126, 494`). Particles (`ParticleRenderer.cs:265`) and purr2d2's water path (`SaberRenderer.Water.cs:146-152, 299-302`) do the same.
- **Caveat**: including stock `Global.glsl` from a mod has the include-path portability problem described in §3.2. falling-star needs only the view-projection (already in push constants) and maybe `nearPlane`, so **push constants alone are recommended**. Re-declare a minimal `Global` block if binding the set is ever necessary; its std140 layout must match exactly, so copying is fragile across builds.

### 4.4 Viewports, VERIFIED

- `KSA/IViewport.cs:9-62` declares `int ShaderSlot`, `ViewportType Type`, `ViewportOptionFlags OptionFlags`, `ViewportLightMode LightMode`, `bool Visible`, `CameraMode Mode`, `RenderTarget OffscreenTarget`, `RenderTarget? MainTarget`, `int2 Size` and `Camera GetCamera()`.
- Helpers (`ViewportEx.cs:54-95`): `HasAll`, `HasAny`, `Is(type)`, `IsMain()`, and `RendersThisFrame()` (visible, or a part thumbnail).
- `ViewportType { Main, Secondary, PartThumbnail, CharacterPortrait }`.
- `ViewportRegistry.MAX_VIEWPORTS = 8`, `ViewportRegistry.Views`. Allocation is sealed after boot.
- The game creates all 8 views at boot (`Program.cs:1033-1050`):
  - **Main**, with every option flag.
  - **1 PartThumbnail**.
  - **4 Secondary**, 500², with atmosphere/terrain/clouds but not `UseShadows`.
  - **2 CharacterPortrait**, 128², flags `RenderVehicles|RenderPartModels` only, fixed camera, 42° FOV.
- Secondary and portrait views own an offscreen target with **the same color/depth formats and their own sample count**, plus an LDR `MainTarget` (`KSA.Rendering/ViewportRenderSurface.cs:91-108`).
- **Hook coverage**: `RenderTranslucencyPass` runs for Main (`Program.cs:5410`), every visible Secondary and CharacterPortrait (`:5071`), and the editor (`:5584`). **Part thumbnails never reach it** (`KSA.Rendering.Thumbnails/ThumbnailRenderer.cs:120-195`).
- **Recommended falling-star view filter**: `viewport.Visible && (viewport.Type is Main or Secondary) && viewport.HasAny(ViewportOptionFlags.RenderVehicles) && !Program.EditorFlag`. This skips portraits (the camera is inside the capsule) and the editor.

---

## 5. Scene depth and color sampling

### 5.1 Depth test against the scene, VERIFIED

- **Depth test without writes is the established pattern.** Use `RenderingPresets.ReverseZDepthStencil.DepthTestNoWrite` (`GreaterOrEqual`, write off; `RenderingPresets.cs:32-38`) while rendering into the view's `DepthAttachment` with `LoadOp.Load`. purr2d2 does this (§2.2). The effect is occluded by hulls, terrain, ocean surface (ocean writes depth before this stage, per purr2d2 `docs/ACCEPTANCE.md:82`) and every other opaque.
- **It is not occluded by atmosphere, clouds or volumetric exhaust**, which do not write depth. Atmosphere/clouds are a full-screen compute composite at step 8; the glow is added *after* it, so it is neither fogged nor hidden by clouds. A vehicle seen from far away through clouds will therefore glow through them. purr2d2 accepts this for small local effects (`docs/research-rendering.md:15`). For distant re-entries, attenuate intensity yourself, e.g. by distance or by sampling sun transmittance (see Risks).

### 5.2 Sampling scene depth (soft intersection fade), VERIFIED template

There are three ways to do it.

1. **Stock template: `KSA.Rendering.Particles/ParticleRenderer.cs:208-280`** (the `_useDepthTexture` path). This is the cleanest pattern to copy:
   - Attach `offscreenTarget.DepthAttachment` with `ImageLayout = VkImageLayout.DepthReadOnlyOptimal`, and keep depth test on with writes off.
   - Barriers when MSAA is on: `DepthMsaa → ImageBarrierInfo.Presets.DepthStencilAttachmentReadF`, and `DepthImage` (the resolved single-sample image) → `DepthSampledReadF`.
   - Barriers when MSAA is off, where it is the same image: `DepthImage → DepthStencilAttachmentReadF`, a read-only layout that allows attachment and sampling at once.
   - Bind a point-clamp `sampler2D` of `DepthImage` in `DepthReadOnlyOptimal` and draw.
   - Afterwards, restore both images to `DepthStencilAttachmentReadWrite` with another `BarrierBatch`.
   - `RenderImage` tracks its own layout through `BarrierBatch.Add(RenderImage, ImageBarrierInfo)`, so stock passes that follow still get correct barriers.
   - The preset layouts are at `KSA.Rendering/ImageBarrierInfo.cs:25-45`.
   - No stock particle currently enables `useDepthTexture`, so this path is **untested in shipping content**. Treat it as RUNTIME-risky and validate with the validation layer.
2. **Main view only: the prepass depth**, `Program.Instance.PrePassRenderer.OpaquePrePassData.DepthTextureForSampling`. This is a separate, resolved single-sample image (`KSA/PrePassData.cs:20-31`; `Program.cs:168`), left in `DepthSampledReadVfc` by `PrePassRenderer.EndRendering` (`PrePassRenderer.cs:273-276`). It contains planet, parts, static objects and SuperMesh opaques, but not ocean.
   - With MSAA off, `CopyDepthImageToSrc` moves it to `DepthStencilAttachmentRead`, a read-only layout, at `PrePassRenderer.cs:355`. A `BarrierBatch.Add(img, DepthSampledReadF)` before use covers both cases.
   - It never aliases the attachment being depth-tested, so there is no layout conflict.
   - Secondary views have no such prepass.
3. **Sampled depth used by `Common/SceneDepthTest.glsl`** (`Grid.frag`, `RadiationBelt.frag`). It runs after resolve with *no* depth attachment (`KSA/GridPass.cs:131-135, 469-495`). This is only useful for full-screen or post-resolve passes.

**Recommendation**: version 1 uses hard depth test only. The shell sits off the hull, so hull intersections are rare, and a fresnel/rim term already softens silhouettes. Add option 1 later for terrain contact (landing through plasma is not a thing) or for close camera intersection, costing one descriptor set and one sampled read per fragment.

### 5.3 Sampling scene color (heat haze / refraction), VERIFIED

- Stock exhaust refraction uses the private `Program._refractionColorCopyTarget` (`Program.cs:140, 1631-1632`): main-view size, `ColorFormat`, 4 mips, shared with the ocean.
  - It is filled only when the exhaust renderer has refraction instances: `PerformScreenCopy` → `CopyScreenColor.comp` copies the post-atmosphere color, then `ExhaustBlurMipGenerator.Generate` blurs mips 1-3 (`VolumetricExhaustRenderer.cs:1252-1256, 1330-1349`; `ExhaustBlurMipGenerator.cs:153-206`).
  - The image is left in `General` layout.
  - Its contents are stale on frames without exhaust refraction or ocean, and it does not exist for secondary views.
- **For falling-star heat haze**, make your **own copy**:
  - Copy the resolved `viewport.OffscreenTarget.ColorImage` (usage `Sampled|Storage|ColorAttachment`, `RenderTarget.cs:113`) into a mod-owned half-resolution image, with a compute or blit pass.
  - Do it *inside the translucency postfix before opening the rendering scope*, then sample it in the plasma pass.
  - **Without MSAA**, `ColorImage` *is* the attachment, so it already holds opaque + atmosphere + clouds + exhaust.
  - **With MSAA**, `ColorImage` holds only the step-5 opaque resolve. Atmosphere, clouds and exhaust live in the transparency side buffers until step 10 writes them into the MSAA samples (§1.5). Stock `CopyScreenColor.comp` compensates by compositing those private buffers (`VolumetricExhaustRenderer.cs:1330-1351`).
  - A mod can get the complete background instead with `vkCmdResolveImage` from `ColorMsaa` into its own single-sample image. VERIFIED: `ColorMsaa` usage is `ColorAttachment | TransferSrc` plus `Storage` when `shaderStorageImageMultisample` is supported. It has **no `SampledBit`** (`RenderTarget.cs:165-168`), so it cannot be sampled directly.
  - It costs one copy per frame per view and a resize-tracked image. **Defer this to a later version**. Mark as INFERENCE/RUNTIME until prototyped.
  - Ordering: drawing after the copy and into the MSAA attachment, then letting KSA resolve, keeps the haze inside bloom and AA.

---

## 6. Dynamic mesh data: sources, upload and lifetime

### 6.1 Where vehicle geometry lives, VERIFIED

- **Part → mesh**: a part's visible meshes are `MeshViewModule`s: `public MeshReference MeshView` (`KSA/MeshViewModule.cs:6, 15`). The stock iteration pattern appears in `Part.ComputeSubPartBoundingBox` (`KSA/Part.cs:1747-1783`):
  - `foreach part in SubParts`
  - `foreach m in part.Modules.Get<MeshViewModule>()`
  - `m.MeshView.HostMesh.TryGetVertexList(MeshAttribute.Position, out NativeStrideList v)` → `v.ToSpan<float3>()`
  - transform by `float4x4.Pack(part.MatrixAsmb2VehicleAsmb)`

  Related members:
  - Vehicle parts are `Vehicle.Parts` (`PartTree`, `KSA/Vehicle.cs:786`) and `PartTree.Parts` (`ReadOnlySpan<Part>`, `KSA/PartTree.cs:168`).
  - `Part.SubParts` (`Part.cs:1172`).
  - `Part.MatrixAsmb2VehicleAsmb` (`:808`; includes scale) and `ComputeMatrixAsmb2VehicleAsmb()` (`:1301`).
- **`MeshReference`** (`KSA/MeshReference.cs`) holds:
  - `MeshAsset[] HostPrimitives` (`:44`; `HostMesh => HostPrimitives[0]`): **CPU copies retained after load**, which is how stock reads bounds at runtime.
  - `double3[][] PositionsCompare` (`:30`): triangle soup for comparisons.
  - `DeviceMeshInterleaved[] DeviceMeshesInterleaved` (`:41`).
  - `SimpleVkMesh[] DevicePrimitives` (`:56`).
  - `BoundingSphereRadius`, `BoundsCenter`, `BoundsRadius` (`:21-27`).
  - Load and bind are at `:74` and `:164`.
- `MeshAsset : Mesh<MeshAttribute>` (`RenderCore/MeshAsset.cs:6`). `Mesh<TKey>` (`Brutal.Render.Mesh/Mesh.cs:9-50`) has these members:
  - `NativeStrideList? IndexBuffer`, `IndexCount`
  - `TryGetVertexList(TKey, out NativeStrideList)`
  - `Span<T> GetVertexSpan<T>(TKey)`
- `MeshAttribute`: `Position = 0`, `Normal = 1`, ..., `Interleaved = 8` (`RenderCore/MeshAttribute.cs:3-13`).
- **The GPU side of stock part meshes** is the global `DeviceMeshInterleaved.Shared` vertex and index allocation (`KSA/DeviceMeshInterleaved.cs:33-67`):
  - Layout: pos `R32G32B32SFloat` @0, normal @12, uv `R32G32SFloat` @24, **stride 32**; indices are uint32 (`:144-154`, `:180`; pipeline vertex input `KSA/PartModelRenderer.cs:203-204`).
  - Each mesh exposes `VerticesOffset`, `VertexStride`, `IndicesOffset`, `IndicesStride`, `IndexCount` (`:105-125`).
  - Stock draws with `vertexOffset = VerticesOffset / VertexStride` and `firstIndex = IndicesOffset / IndicesStride` (`KSA/PartModel.cs:495-534`).
  - `Shared.BindBuffers(cmd)` binds them (`:92-96`).
  - **Never construct a `DeviceMeshInterleaved` at runtime.** The constructor advances static size counters that were already consumed by the one-time `Shared.Build` (`:131-189`). purr2d2 warns about this too.
- Stock part pipelines use `CullMode = BackBit`, `FrontFace = CounterClockwise` (`PartModelRenderer.cs:197-200`).

### 6.2 Buffer, staging and upload APIs, VERIFIED

**Allocator**
- `renderer.Allocator` is `KsaVmaAllocator` (VMA; `Core/KSADeviceContextEx.cs:69`; `KSA/KsaVmaAllocator.cs:49-93`).
- `renderer.Device` also implements `IBufferAllocator`, but makes **one `vkAllocateMemory` per buffer** (`DeviceEx.cs:158-180`). **Always pass `r.Allocator`.**
- To create a buffer: `public static BufferEx CreateBuffer(this IBufferAllocator, BufferEx.CreateInfo)` (`Brutal.VulkanApi.Abstractions/BufferExExtensions.cs:5`).
  - `CreateInfo` fields (`BufferEx.cs:8-88`): `required string Name`, `ByteSize BufferSize`, `VkBufferUsageFlags BufferUsage`, `MemoryPreference AllocPreference {None, PreferGpu, PreferCpu}`, `VkMemoryPropertyFlags AllocRequiredProperties/AllocPreferredProperties`, ...
  - Map with `.Map()` → `MappedMemory` (`AsSpan<T>()`, `Flush()`, `Unmap()`).
  - `BufferEx.Dispose()` frees **immediately**.
- INFERENCE: host-visible requests get `HOST_ACCESS_RANDOM` (`KsaVmaAllocator.cs:259-262`), so on discrete GPUs they land in system RAM rather than BAR. Keep meshes that are drawn every frame **device-local**, and upload them by staging.

**`SimpleVkMesh`** (`RenderCore.Mesh/SimpleVkMesh.cs`) is the ready-made device-local mesh:
- `SimpleVkMesh(IVulkanContext vk, int vertexCount, int indexCount, IBufferAllocator? customAllocator = null)` (`:99`).
- `void SetVertices<T>(StagingPool, MeshAttribute attribute, Span<T> vertices, CommandBuffer sharedCommandBuffer = default, ...) where T : unmanaged` (`:234`). The length must equal `VertexCount`.
- `void SetIndices(StagingPool, Span<int> indices, CommandBuffer sharedCommandBuffer = default, ...)` (`:282`), uint32.
- `void BindVertexStream(CommandBuffer, MeshAttribute, int binding)` (`:289`) and `void BindIndices(CommandBuffer)` (`:299`).
- `Dispose()` (`:143`).
- Buffers are sized once. To grow, create a new mesh and retire the old one.

**`StagingPool`** (`Brutal.VulkanApi.Abstractions/StagingPool.cs`):
- Create with `r.Allocator.CreateStagingPool(r.Graphics, 1)` (`StagingPoolExtensions.cs:5`) or `r.CreateStagingPool()` (`Core/ImGuiPlanet.cs:19`).
- `NextCommandBuffer()` returns an **un-begun** command buffer.
- `AddStagingBuffer(...)`, `Submit()`, `Wait()`.
- `Dispose()` = submit + wait on **its own fence** + free. That is a short CPU wait, not a device idle.

**Stock upload idiom** (`DeviceMeshInterleaved.cs:202-249`):
```
using (var sp = r.Allocator.CreateStagingPool(r.Graphics, 1)) {
  var cb = sp.NextCommandBuffer(); cb.Begin(VkCommandBufferUsageFlags.OneTimeSubmitBit);
  mesh.SetVertices<ShellVertex>(sp, MeshAttribute.Interleaved, verts, cb);
  mesh.SetIndices(sp, indices, cb);
  cb.End();
} // Dispose submits on the graphics queue and waits for this upload only
```
- Run it on the **main thread, outside frame recording**: in the `OnFrameEditor` postfix or a `UpdateRenderingResources` prefix. `Queue.Submit` takes an internal lock (`Brutal.VulkanApi/Queue.cs:77-83`).
- `VkUtils.StageAndUploadToBuffer(...)` (`RenderCore/VkUtils.cs:82, 101`) never begins a default command buffer, so always pass one you have begun.

**Per-frame ring buffers**:
- `TransientVkBuffer(IVulkanContext, ByteSize size, ByteSize alignment, IBufferAllocator, VkBufferUsageFlags usage = UniformBufferBit)` (`RenderCore.Systems/TransientVkBuffer.cs:23`) is host-visible and persistently mapped.
  - `Allocate(ByteSize, out ByteSize offset)` (`:37`); `ResetForSwapchain(int currentImage, int imageCount)` (`:54`).
  - Use it with `ResetForSwapchain(Program.ResourceFrameIndex, Renderer.MaxFramesInFlight)` for per-frame instance or UBO data.
- The stock `Program.Instance.RenderGlobals.TransientUniformBuffer` is 4 MiB per frame, UBO only, and reset in `PostRender`.
- `Utils.MinUniformBufferOffsetAlignment` and `Utils.MaxPushConstantsSize` (`KSA.Rendering/Utils.cs:58, 62`).
- `Utils.LARGEST_PUSH_CONSTANT_BLOCK_BYTES = 128` (`:64`).

### 6.3 Deferred destruction, VERIFIED

- `RetiredResourceQueue.Retire(IDisposable)` (`KSA.Rendering/RetiredResourceQueue.cs:24`) stamps the current frame. `CheckQueued()` (`:61`, called each frame at `Program.cs:2688`) disposes the resource once `MaxFramesInFlight` frames have passed or all frame fences have signalled. Use it whenever a shell mesh is replaced or its vehicle disappears.
- `SafeDisposeBufferWrapper(BufferEx, ulong frameAllocated)` (`KSA.Rendering/SafeDisposeBufferWrapper.cs:45`): set `LastFrameUsed = renderer.FrameCount` before `Dispose()`, or the buffer is freed on the next tick. Prefer `RetiredResourceQueue`.
- `CheckQueued` runs only while a game is loaded (after the `:2660` early return). `ForceFlush` runs in `Program.Dispose` and on system swap (`Program.cs:1571, 1580, 1933-1934`). In the mod's `Program.Dispose` prefix, call `WaitIdle()` and dispose everything directly.

### 6.4 Instancing

- Stock parts use indirect instanced draws with an SSBO of `PerInstanceData` (`PartModel.cs:383-394`). falling-star does not need this. There is one shell per vehicle, and only re-entering vehicles qualify, so expect 0-10 draws per view.
- Push constants per draw are cheaper than maintaining a descriptor-backed instance buffer. Reconsider only if the mod should glow hundreds of debris pieces. Then use a `TransientVkBuffer` storage ring plus one descriptor set per frame slot, and index by `gl_InstanceIndex`.

---

## 7. Lights and particles (optional companions)

### 7.1 Dynamic lights, VERIFIED

- `public static ILightSystem LightSystem` (`Program.cs:152`). It is `ClusteredLightSystem` in the main view and forward elsewhere.
- `void CreateLightInstance(Light inLight, IViewport inViewport)` (`KSA.Rendering.Lighting/ILightSystem.cs:22`).
- `public static Light CreatePointLight(double3 inPosition, float inRange, float3 inColor, float inIntensity = 1f, ELightFlags inFlags = ELightFlags.None)` (`KSA.Rendering.Lighting/Light.cs:38`). The position is **Ego metres for that viewport's camera**.
- **Falloff**: `Color·Intensity/d² × saturate(1−(d/Range)⁴)`; `Range` is a hard cutoff (`Content/Core/Shaders/Lighting/PunctualLighting.glsl:51-79`).
- **Calibration examples**: cockpit lights have range 1.5-2.5 and intensity 2; the editor floodlight has 380 m and 10000 (`VehicleEditor.cs:6217`).
- **When to submit**: lights are cleared every frame at `Program.cs:2693`. Submit in a **prefix on `Program.UpdateRenderingResources(int)`** for each visible viewport whose `LightMode != None`, as purr2d2's `SubmitLights` and stock `ExplosionFlashSystem.SubmitLights` do (`Program.cs:4857`). They are consumed by `WriteForwardLights` at `:4869`.
- **Caps**:
  - Up to 256 lights per viewport list.
  - The forward UBO keeps only the top 8 by `Intensity·Range²/|pos|²` in clustered views, and 1-16 in forward views (`ClusteredLightSystem.cs:913-966`; `UboLightingData.cs:10`).
  - Thumbnails have `LightMode = None`.
- **Use for falling-star**: one non-shadowing warm point light per glowing vehicle, a few radii ahead of the nose. It lights the hull and nearby clouds or terrain cheaply. Do not set `CastsShadows`, which costs shadow-atlas slots and passes.

### 7.2 Particles, VERIFIED

- `Program.Instance.ParticleSystem = new ParticleSystem<ParticleUpdateData, ParticleRenderData>(128, 512)` (`Program.cs:1266`): **128 pooled emitters** of up to 512 particles each.
- `public bool GetAndInitializeEmitters(string modLibraryId, out List<ParticleEmitter<...>.Handle> handles)` (`KSA.Rendering.Particles/ParticleSystem.cs:259`) returns false when the pool is exhausted.
- **Template**: `Vehicle.SpawnThrusterSparks` (`Vehicle.cs:6852-6876`). Set `LocalOffset` (assembly space), `Context.Vehicle`, and `Origin = vehicle.BubbleOrigin`, then call `vehicle.AddEmitter(handle)`.
- The asset schema is `<ParticleEmitter>` (`Content/Core/ParticleEmitterAssets.xml:70-102`; fields in `ParticleEmitterReference.cs:61-135`).
- Particles are main view only, and turned off when `Graphics.Particles` is disabled.
- **Use for falling-star**: ablation sparks and embers in the wake, as a later add-on. The 128-emitter pool is shared with engines and explosions, so budget 1-2 emitters per vehicle.

---

## 8. Portability and performance

### 8.1 Device and MoltenVK

- VERIFIED:
  - Vulkan 1.4 is requested (`Program.cs:885`).
  - On macOS the instance adds `VK_KHR_portability_enumeration` and the portability flag, and the device chains the portability subset when it is present (`Brutal.VulkanApi.Abstractions/VulkanHelpers.cs:173-231`; `Core/KSADeviceContextEx.cs:325-335`).
  - Device features **mirror what the GPU reports** (`KSADeviceContextEx.cs:225-242`): `GeometryShader`, `TessellationShader`, `WideLines`, `ShaderStorageImageMultisample`, `FillModeNonSolid`, ...
  - Dynamic rendering and synchronization2 come from Vulkan 1.3 core features (`:284-311`).
  - There are no other Mac-specific paths.
- **Geometry shaders**: the shipped content has none. The global descriptor layout omits the geometry stage (`GlobalShaderBindings.cs:128-132`). INFERENCE: MoltenVK does not expose geometry shaders. **Do not use them.**
- **Tessellation**: stock planet and ocean use it, gated on support (`GameSettings.cs:471`, `PlanetRenderer.cs:1956`). INFERENCE: MoltenVK supports it with Metal-specific limits. Not needed: the shell resolution is fixed by the baked mesh.
- **Wide lines and MSAA storage images**: assume they are missing on Mac. The `TransparenciesMsaaResolve` fallback path covers stock code.
- **Push constants**: Vulkan guarantees 128 B, and stock caps at 128 (`Utils.LARGEST_PUSH_CONSTANT_BLOCK_BYTES`). Stay at ≤128 B.
- **Vertex formats**: use `R32G32B32SFloat` and `R16G16B16A16Snorm`, which are universally supported vertex formats (INFERENCE from the Vulkan required-format table). Avoid `A2B10G10R10SnormPack32` for vertices, which is optional.

### 8.2 Rebuilds, resizes and views

- `Program.RebuildRenderer` (`Program.cs:5668-5776`) runs on resize or MSAA change, outside recording, after `Device.WaitIdle()`. Key pipelines by `(Samples, ColorFormat, DepthFormat)` of each `viewport.OffscreenTarget`, as purr2d2 does (§2.3). Then a sample-count change just builds a new pipeline next frame.
- Viewports can differ in sample count: the main view versus 500² secondary views and 128² portraits. Thumbnails never reach the hook. Skip portraits and the editor.
- **Pipeline cache**: pass `PipelineCaches.Shared` (`Core/PipelineCaches.cs:7`; used by `GenericMeshRenderer.cs:315` and `PartModelRenderer.cs:218`) instead of `default`. It is persisted to `<Documents>/PipelineCache.bin` (`Program.cs:886-894`).

### 8.3 Performance guidance (INFERENCE unless marked)

- **CPU**:
  - Zero allocations per frame. One push-constant block and one indexed draw per glowing vehicle per view.
  - Matrix composition in double, then `Pack` (§4.1).
  - Rebuild a shell only on structural change, never every frame. Bake it on a worker thread; upload on the main thread.
- **GPU vertex cost**: cap the shell at about 10-30k vertices per vehicle with vertex-clustering decimation in the bake. The shell does not need hull detail.
- **GPU fragment cost**: this is the real cost. When the camera is close, an inflated shell can cover most of the screen.
  - Use `CullMode = BackBit` (CCW front, §4.2). Only the outer surface shades, so there is no double overdraw.
  - Keep the fragment shader cheap: a fresnel/rim term, 2-3 octaves of value noise, and an analytic falloff. Use no texture taps, or one small noise texture.
  - MSAA shades once per pixel (no sample shading), so MSAA x2 costs only coverage.
  - Fade by projected size, and drop the shell for sub-pixel vehicles. Draw a cheap bufferless streak instead (purr2d2 technique), so distant "falling stars" stay visible even when `Vehicle.IsLargeEnoughToRender` (`Vehicle.cs:4923-4927`) culls the vehicle itself.
- **Bloom**: it exists only in the main view and editor. In secondary views the core will look harder-edged. That is acceptable.
- **Output**: B10G11R11 has no negatives, no NaN tolerance and coarse mantissas. Clamp shader output to `[0, 6e4]`, guard against NaN, and use additive One/One.
- **Validation**: run once with the Khronos validation layer and sync validation on. Use RenderDoc to confirm the draws land between the translucency pass and the resolve (RUNTIME).

---

## Recommended recipe for falling-star

The design is two draws per glowing vehicle per view, both additive into the scene HDR target after the stock translucency pass:

1. **Shell**: an inflated, smoothed-normal copy of the vehicle's hull.
2. **Wake**: the same mesh stretched downstream in the vertex shader.

Both are depth-tested against the scene and write no depth. All per-draw data travels in push constants.

### R1. Hooks (Harmony; parameter names must match)

| Hook | Kind | Work |
|---|---|---|
| `Program.OnFrameEditor(double)` (private; `Program.cs:2634`, runs every frame) | postfix | CPU prep. Select vehicles in static `Program.VehiclesInFrame` (`ReadOnlySpan<Vehicle>`, `Program.cs:547`) with re-entry intensity > ε. Detect structural changes, kick off or collect worker bakes, upload finished bakes (§6.2), retire old meshes. Ensure a pipeline exists for each visible `viewport.OffscreenTarget` key. purr2d2 equivalent: `GameHooks.cs:33-34` → `SaberRuntime.Frame`. |
| `Program.UpdateRenderingResources(int)` (`Program.cs:4769`) | prefix | Optional point lights per visible viewport (§7.1). |
| `SuperMeshRenderSystem.RenderTranslucencyPass(IViewport viewport, CommandBuffer commandBuffer, bool useCustomRenderPass)` (`SuperMeshRenderSystem.cs:456`) | postfix | **The draw**, recorded into the supplied command buffer. Runs for Main (`Program.cs:5410`), Secondary/Portrait (`:5071`) and the Editor (`:5584`). Filter to `viewport.Visible && !Program.EditorFlag && viewport.Type is Main or Secondary` (the purr2d2 filter, `SaberRenderer.cs:573`; `Program.EditorFlag` at `Program.cs:232`). |
| `Program.Dispose()` | prefix | `device.WaitIdle()`, then destroy pipelines, layouts and meshes. Never destroy `ShaderReference.Shader` modules. Do not use the StarMap `Unload` hook for GPU work. |
| (optional) `Program.RebuildRenderer()` | postfix | Not required when pipelines are keyed by sample count. Use it to drop per-view images, e.g. a later heat-haze copy. |

Wrap every hook in try/catch. On the first GPU-path exception, latch "disabled" and log once (purr2d2 `_gpuFailed`).

### R2. Pipeline (one per `(Samples, ColorFormat, DepthFormat)` × {shell, wake})

- Stages: `ShaderReference.Shader` from `ModLibrary.TryGet<ShaderReference>("FallingStar_Shell_Vert", out var r)`, and likewise for the frag, with `Name = Presets.Entrypoint.Main`. If any is null, disable the effect.
- `DynamicState = renderer.DynamicStateInfo` and `ViewportState = renderer.ViewportState`.
- `InputAssemblyState = Presets.InputAssembly.TriangleList`.
- `RasterizationState`: `Fill`, `CullMode = BackBit`, `FrontFace = CounterClockwise`.
  - Wake: `CullNone` if the stretched geometry folds.
  - IVA: consider `FrontBit` so the shell is seen from inside (RUNTIME look test).
- **`DepthStencilState = RenderingPresets.ReverseZDepthStencil.DepthTestNoWrite`** (GreaterOrEqual, no writes).
- **Blend**: a custom attachment state, not the `RenderingPresets` additive preset.
  - `BlendEnable = true`
  - `SrcColor = One`, `DstColor = One`, `ColorOp = Add`
  - `SrcAlpha = Zero`, `DstAlpha = One`
  - `ColorWriteMask = R|G|B`
  - Why not a stock preset: `RenderingPresets.BlendState.BlendAdditive` uses `Presets.BlendAttachment.BlendColorAdditive`, whose `DstColorBlendFactor = DstAlpha` (`Brutal.VulkanApi.Abstractions/Presets.cs:76-86`). INFERENCE: that is effectively One/One on this alpha-less format, but it is fragile. `KSA.Rendering.Utils.BlendAlphaAdditive` (`Utils.cs:66-82`) is a true One/One alternative, but it writes A as well.
- Vertex input (`Brutal.VulkanApi.Abstractions/VertexInput.cs`): `new VertexInput(1, 2).AddBinding(0, ByteSize(24), VkVertexInputRate.Vertex).AddAttribute(0, 0, R32G32B32SFloat, 0).AddAttribute(1, 0, R32G32B32SFloat, 12)`. Dispose it after creation, as `PartModelRenderer.cs:203-204` does. A compact alternative is 20 B: normal as `R16G16B16A16Snorm` at 12, with `.w` = a per-vertex "nose-ness" weight precomputed in the bake.
- Layout: `renderer.Device.CreatePipelineLayout(default, [new VkPushConstantRange{ StageFlags = VertexBit|FragmentBit, Offset = 0, Size = 128 }], null)`. No descriptor sets in version 1.
- Call `target.SetupGraphicsPipeline(ref info)` with the viewport's `OffscreenTarget`. Create with `renderer.Device.CreateGraphicsPipeline(PipelineCaches.Shared, info, null)`.
- Create pipelines only in the prep hook. The draw hook skips a view whose key has no pipeline yet.

### R3. Push constants (≤128 B, one block for both draws)

```
struct PlasmaPush            // std430-compatible, 128 B
{
    float4x4 AsmbToClip;     // 64: float4x4.Pack(vehicle.GetMatrixAsmb2Ego(cam)) * cam.MVP.viewProjection
    float4   CamPosAsmb;     // 16: xyz camera position in vehicle assembly space (from inverse of Asmb2Ego); w = inflate metres
    float4   FlowDirAsmb;    // 16: xyz unit air-relative velocity in assembly space; w = wake length metres
    float4   Color;          // 16: rgb linear tint (temperature ramp); a = intensity (HDR multiplier)
    float4   Params;         // 16: x = time (s, wrapped to 256 s), y = seed, z = boundsRadius, w = view fade (projected size/distance)
}
```

- GLSL: `layout(push_constant) uniform PlasmaPush { mat4 asmbToClip; vec4 camPosAsmb; vec4 flowDirAsmb; vec4 color; vec4 params; } pc;` and `gl_Position = pc.asmbToClip * vec4(p, 1)`. This works because a row-vector C# matrix uploaded raw is the column-major GLSL matrix that left-multiplies (§4.1).
- Record with `commandBuffer.PushConstants(layout, VertexBit|FragmentBit, ByteSize.Zero, push)` (`CommandBufferExtensions.cs:96`).
- Do all lighting-independent maths in assembly space. It is float-safe because vertices are within a vehicle-sized range of the origin.
- Use a wrapped clock like purr2d2's `SaberVfx.Clock` (`src/Rendering/SaberVfx.cs:86-102`) to avoid float time precision loss.
- If more parameters are ever needed, move `Color`/`Params` into a per-frame `TransientVkBuffer` UBO ring (§6.2) bound as a dynamic UBO at set 0. Do not exceed 128 B.

### R4. Draw (inside the translucency postfix, per view)

1. Return if the filter fails, there are no glowing vehicles, or no pipeline exists for this target's key.
2. For each glowing vehicle:
   - `cam = viewport.GetCamera()`.
   - Cull with `cam.IsSphereOutsideFrustum(centreEgo, boundsRadius + inflate + wakeLength)` (`Camera.cs:555-567`).
   - Compute the projected size. Under a threshold, queue a streak instead.
3. If anything is visible, run the barriers:
   - `BarrierBatch` with `target.ColorAttachment` → `ImageBarrierInfo.Presets.ColorAttachmentReadWrite`.
   - `target.DepthAttachment` → `DepthStencilAttachmentReadWrite`.
   - Then `SubmitAndFlush(commandBuffer)`, the same as purr2d2 `SaberRenderer.cs:284-288`.
4. Open the scope with `commandBuffer.BeginRendering(...)`:
   - Colour = `ColorAttachment.ImageView`, `ColorAttachmentOptimal`, Load/Store, `ResolveMode.None`.
   - Depth = `DepthAttachment.ImageView`, `DepthStencilAttachmentOptimal` (or `DepthReadOnlyOptimal` with the §5.2 barriers if a depth sampler is added later), Load/Store.
   - Render area = `target.Extent`.
5. `Program.SetViewport(commandBuffer)`.
6. Bind the shell pipeline. Per vehicle: `mesh.BindVertexStream(cmd, MeshAttribute.Interleaved, 0)`, `mesh.BindIndices(cmd)`, push constants, `DrawIndexed(mesh.IndexCount, 1, 0, 0, 0)`.
7. Bind the wake pipeline and repeat with the same mesh.
8. Then streaks: a bufferless `Draw(4, n, 0, 0)` with a strip pipeline.
9. Call `EndRendering()` in `finally`. Leave the resolve, bloom and tonemap to KSA (`Program.cs:5413-5425`).

### R5. Geometry bake (per vehicle, on structural change)

- **When to rebuild**: detect changes cheaply each frame with a signature, e.g. `vehicle.Parts.Count` combined with part instance references or ids. `PartTree` has no public structure version; INFERENCE: `PartTree.NotePartAppended`/`NotePartsRemoved` are internal and could be postfixed instead.
- **Gather on the main thread**: for every part and sub-part with `MeshViewModule`s, read `MeshView.HostMesh` positions and indices plus `part.MatrixAsmb2VehicleAsmb` (§6.1). Copy them into pooled arrays.
- **Process on a worker**:
  1. Transform to assembly space.
  2. Weld by quantised position, e.g. a 1-2 cm grid, so split hard-edge normals merge.
  3. Average area-weighted face normals into smooth normals.
  4. Decimate by vertex clustering to the vertex budget.
  5. Optionally precompute a per-vertex weight.

  Inflation is then `p + n * pc.camPosAsmb.w` in the vertex shader, which avoids rebaking when the inflation distance animates.
- **The vertex frame**: the vertex shader works in **vehicle assembly space**, i.e. relative to the assembly origin, the same frame used by `GetMatrixAsmb2Ego`. Do not bake in centre-of-mass space: `GetMatrixAsmb2Ego` already subtracts `CenterOfMassAsmb` (`Vehicle.cs:1545-1550`).
- **Upload** on the main thread with `SimpleVkMesh` and a short-lived `StagingPool` (§6.2). Then `RetiredResourceQueue.Retire(oldMesh)`.
- **Lifetime**:
  - When a vehicle leaves `VehiclesInFrame` for N seconds, or is destroyed, retire its mesh.
  - On `Program.Dispose`, `WaitIdle` and dispose everything.
  - Key meshes by vehicle object identity with a weak table, so a destroyed vehicle cannot pin memory.

### R6. Shaders (concept only)

- **Shell vertex**:
  - Inflate along the smooth normal. Add low-amplitude animated noise displacement scaled by the flow-facing term `max(dot(n, -flowDir), 0)`, so the bow shock is thicker at the nose.
  - Output the assembly-space position and normal.
- **Shell fragment**:
  - `facing = dot(n, -flowDir)` (stagnation region).
  - `rim = 1 - |dot(n, viewDir)|` (fresnel-like limb glow).
  - Animated value noise for turbulence.
  - `rgb = color.rgb * color.a * f(facing, rim, noise) * params.w`.
  - Clamp to `[0, 6e4]`.
  - Target radiance: about 0.3-1.2 for the sheath and 3-10 at the stagnation point (§1.4/§1.5).
- **Wake vertex**: displace vertices whose normal faces downstream (`dot(n, flowDir) > 0`) along `flowDir * wakeLength * g(dot)`. This stretches the silhouette into a tapered tail. Fade by the stretch parameter.
- **Wake fragment**: lower intensity, with noise scrolling along `flowDir` at a speed tied to `time`.
- **Streak** (distant LOD): a bufferless camera-facing quad strip along the projected flow direction, from `gl_VertexIndex` (purr2d2 technique).

### R7. Asset and file layout

```
falling-star/
  mod.toml                      # assets = ["Assets/falling-star.xml"]
  Assets/
    falling-star.xml            # <Assets> root
    Shaders/
      FallingStarShell.vert
      FallingStarShell.frag
      FallingStarWake.vert
      FallingStarWake.frag
      FallingStarStreak.vert
      FallingStarStreak.frag
      Content/FallingStar/      # headers live under a "Content" segment (§3.2)
        PlasmaCommon.glsl       # push-constant block, noise, temperature ramp
```

```xml
<Assets>
  <Shader Id="FallingStar_Shell_Vert"  Path="Assets/Shaders/FallingStarShell.vert" />
  <Shader Id="FallingStar_Shell_Frag"  Path="Assets/Shaders/FallingStarShell.frag" />
  <Shader Id="FallingStar_Wake_Vert"   Path="Assets/Shaders/FallingStarWake.vert" />
  <Shader Id="FallingStar_Wake_Frag"   Path="Assets/Shaders/FallingStarWake.frag" />
  <Shader Id="FallingStar_Streak_Vert" Path="Assets/Shaders/FallingStarStreak.vert" />
  <Shader Id="FallingStar_Streak_Frag" Path="Assets/Shaders/FallingStarStreak.frag" />
</Assets>
```

- Entry files include the header as `#include "Content/FallingStar/PlasmaCommon.glsl"`. Paths are relative to the mod root, and stage comes from the extension.
- Use `#version 450` and include **no stock headers**.
- Add a build check modelled on purr2d2's `tools/check_saber_shaders.py`:
  - `glslangValidator -V --target-env vulkan1.2`
  - Reflection that asserts the push block is exactly 128 B, with offsets matching the C# struct.
  - The include-layout rule.

### R8. Risks and open questions

| # | Risk | Severity | Mitigation / confirmation |
|---|---|---|---|
| 1 | **Not occluded by clouds or atmosphere.** The glow is added after the atmosphere composite (§5.1), so distant re-entries shine through clouds and are not fogged. | Medium (visual) | Attenuate intensity by camera distance. Later, optionally sample stock sun transmittance or reconstruct haze. RUNTIME look test. |
| 2 | **Harmony on hot render methods.** The `RenderTranslucencyPass` signature or call sites may change in future builds; the coffer's transpiler recipe already broke in 5949 (`BeginRenderPass` is gone). | Medium | Postfix only, never transpile. Verify the signature at load and disable gracefully. Re-check on every KSA bump with the `upgrade-ksa`-style audit. |
| 3 | **Barrier correctness** when re-opening the scope after the stock `EndRendering`, and when interacting with stock `RenderImage` layout tracking. | Medium | Use `BarrierBatch` with `RenderImage` (tracks layouts) and the purr2d2 presets. Run the validation layer with sync validation (RUNTIME). |
| 4 | **Bake cost and hitches** for large vehicles (many parts and vertices), and the CPU wait in `StagingPool.Dispose`. | Medium | Worker-thread bake, decimation budget, upload only on change. Optionally double-buffer uploads one frame late. Measure (RUNTIME). |
| 5 | **Fill rate** when the camera is close to or inside the shell (chase camera, IVA). | Medium | Back-face cull, cheap fragment shader, fade by projected size. Clamp the shell's screen coverage by fading intensity when the camera is within `inflate` of the hull. |
| 6 | **Assumed CPU mesh availability.** `MeshReference.HostPrimitives` is retained today. A future build might free host copies after upload. | Low-Med | Fall back to `PositionsCompare`, or to drawing from `DeviceMeshInterleaved.Shared` per part with 32 B stride and per-part matrices. That fallback inflates along split normals, so shells crack open at hard edges, and welding is impossible in a vertex shader. Use it for prototyping only. |
| 7 | **Sample-count and format variance across views** (MSAA x1/2/4/8; CMAA2 on AMD RDNA1/2; secondary or portrait targets). | Low | Pipeline cache keyed per target. Skip views with no pipeline yet. |
| 8 | **MoltenVK**: no geometry shaders, uncertain tessellation, 128 B push limit, B10G11R11 blending (stock relies on it). | Low | The design uses none of the risky features. Test on Apple Silicon (RUNTIME). |
| 9 | **HDR overflow and NaN** in B10G11R11 (no negatives; NaN poisons bloom). | Low | Clamp and NaN-guard in the fragment shader. |
| 10 | **Intensity physics is out of scope here.** Air-relative velocity, density and heat flux in assembly space come from simulation APIs not covered by this report. | — | Separate research (aero/thermal). Feed `FlowDirAsmb`, `Color`, `Params` from it. |
| 11 | **Shader compile errors are only logged** (first line), and `.Shader` stays null. | Low | Check for null at pipeline build, log the Id, and keep offline validation in the build. |
| 12 | **The stock exhaust plume overlaps the wake visually.** Exhaust is composited before the glow, and both are additive-ish. | Low | Artistic tuning. Consider damping the wake when engines fire retrograde. |
| 13 | **purr2d2's 5949 native acceptance is still pending.** The pattern is proven on earlier builds; for 5949 it is verified by code reading only. | Low | First in-game run is the confirmation (RUNTIME). |
