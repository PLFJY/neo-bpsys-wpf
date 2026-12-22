# Helix3D Role Switch: GPU MMU Fault, Process Lockup, and System Freeze After Kill

- Report date: 2026-12-22 (Australia/Sydney)
- Scope: `Built-inPlugins/neo-bpsys-wpf.Helix3D`, Helix Toolkit Nex 1.4.0, and the parts of the neo-bpsys-wpf host involved with 3D windows and plugins
- Constraint: static audit only. No plugin run, no loading of 斗牛士/喧嚣, no GPU trigger, no process kill on the reporting machine
- Evidence directory: `C:\Users\wszwb\Documents\Helix3D-deadlock-evidence\`
- Earlier report: [helix3d-model-switch-gpu-deadlock-report.md](helix3d-model-switch-gpu-deadlock-report.md)
- Line numbers refer to the fixed working tree unless marked "pre-fix"

## 0. Summary

1. The directly observed failure is at the GPU layer. `nvlddmkm` logged `MMU Fault` and `Multiple Warp Errors` on several SMs at 06:28:15.121–.123. An earlier `id=153`, `GPUID: 100` event was logged at 06:28:14.626. The preview package wrote `sur:2=斗牛士.png` at 06:28:14.592. The 34 ms gap is a time anchor; it does not prove causation. [Fact + Inference]
2. The initial trigger of the MMU Fault was not established by the static audit. The Nex source audit verified the skinning implementation in Nex 1.4.0 as correct: `>64` joints only adds palette compute workgroups, and dispatch, BDA, push constants, bounds checks, and barriers are sound. The fault cannot be attributed to the model or its joint count. No evidence links the PBR defect to the MMU Fault either. [Fact]
3. The unresponsive process is explained by infinite waits on the render path after the GPU error, such as `WaitAll` in `PBRPropertyData.Update`, `WaitForIdle` on the WPF interop copy path, and `vkWaitForFences(..., ulong.MaxValue)`. Rendering shares the UI thread, so the UI thread stops. The 41 threads all waiting, `Responding=False`, and CPU time stuck at 45.984 s are consistent with this mechanism. There is no managed stack, so the exact wait point is not proven. [Inference]
4. The audit confirmed defects in the plugin, and this change fixes them: `SetRuntimeCharacterAsync` did not take `_loadGate` and did not discard stale requests; the PBR pool anchor reserved only 64 slots, so when two engines held more than 63 live materials, the other engine's `PBRPropertyData` threw an out-of-range exception during partial upload; failure, timeout, light switching, and first-load release order were wrong, with resource leaks; several fire-and-forget `CommitAsync` calls in the editor could reload concurrently. Nex has confirmed upstream defects of its own: a process-wide PBR event bus without engine identity, stale state after a range exception, leaked command buffers and locks when a frame throws after acquiring them, waits without timeout or device-lost handling, a WPF render callback without exception protection, and a teardown deadlock. [Fact]
5. The three questions are answered in Section 10. Code paths explain high GPU utilization, but the 99.7–99.8% counter values have no timestamp and conflict with the 06:33:57 `nvidia-smi` result (33%, PID 38804 absent), so sustained 99.8% utilization cannot be asserted. The evidence does not support a conclusion that only NVIDIA cards are affected. A system freeze after killing the process cannot be proved from static code; the event log shows KP41/6008 and one restart initiated by `shutdown.exe`, but no process-kill record and no crash dump. [Fact + Inference + Unverified]
6. This fix touches two plugin files only. The root-cause fix for the MMU Fault belongs to Helix Toolkit Nex upstream and the driver layer. Raising the PBR pool to 2048 is a mitigation for the Nex defect, not a root-cause fix.

## 1. Evidence levels

Three labels are used throughout:

- [Fact]: read directly from source, documentation, event logs, or file contents at the cited location.
- [Inference]: supported by code paths or timing, without a runtime trace, stack, or dump.
- [Unverified]: requires runtime data, upstream comparison, cross-driver/vendor testing, or more logging.

The incident left no managed exception log and no crash dump. The plugin does not write import or render diagnostics by default. Which resource, command, or frame triggered the MMU Fault cannot be reconstructed from the current material.

## 2. Evidence baseline

### 2.1 Timeline

| Time (local) | Event | Source | Level |
| --- | --- | --- | --- |
| 06:26:48 | `neo-bpsys-wpf.exe` starts, PID 38804 | `process.txt`, `app-latest.txt` | Fact |
| 06:27:33 | Last application log entry (tutorial playback); no managed exception after it | `app-latest.txt` | Fact |
| 06:28:14.592 | Active package written with `PreviewCharacters` `sur:1=幸运儿.png`, `sur:2=斗牛士.png` (`UpdatedUtc=2026-12-21T19:28:14.5923275Z`) | `aca2-package-before-fix.json` | Fact |
| 06:28:14.626 | `nvlddmkm id=153`: `Error occurred on GPUID: 100` (line 26) | `system-gpu-events-full.txt` | Fact |
| 06:28:15.121–.123 | `MMU Fault` / `Multiple Warp Errors` and ESR data on several SMs | `system-gpu-events-full.txt` | Fact |
| 06:28:15.133 | `nvlddmkm id=153`: `Error occurred on GPUID: 100` | `system-gpu-events-full.txt` | Fact |
| 06:33:57 | `nvidia-smi`: GPU-Util 33%, PID 38804 not in the process list | `nvidia-smi.txt` | Fact |
| 06:35:05 | `gpu-counters.txt` modification time; contents 99.8 / 99.7, no embedded timestamp | file metadata, `gpu-counters.txt` | Fact |
| 06:39:09 | `User32 1074`: `shutdown.exe` initiates a restart | `System.evtx` | Fact |
| 06:43:02 | System boots | `System.evtx` | Fact |
| 06:43:14 | `Kernel-Power 41` | `System.evtx` | Fact |
| 06:43:48 | `EventLog 6008`: previous shutdown was unexpected, recorded time 06:33:59 | `System.evtx` | Fact |

Earlier events of the same type occurred at 04:37:01.560–04:37:02.071 and 05:41:24.404–05:41:24.905. The user associated them with switching to 喧嚣; the logs contain no process or window identity, so that link remains the user's account. [Fact + Unverified]

The render debug log `helix3d-render-debug.log` has 1121 lines. The last tick is 02:53:23.416 (tick 129841, `models=6 imported=6 lights=2`). At 03:46:54.652 it records `character bp:sur:3 -> 斗牛士.png`, followed at 03:46:58.188 by a switch back to `调香师.png`. The line comes from `Helix3DFrontWindow.xaml.cs:431` and is written only after `SetRuntimeCharacterAsync` returns true, so the fact that 斗牛士 loaded successfully in the front window at 03:46 is established. The tick line is sampled only when `DebugLogging` is on and `_frameCount % 120 == 1` (`SceneRenderer.cs:1993`); no ticks after 02:53 do not prove the front window was not rendering at 06:28.

### 2.2 GPU events

Sample lines from the 06:28 group in `system-gpu-events-full.txt`:

```
06:28:14.626 nvlddmkm id=153 \Device\Video3 Error occurred on GPUID: 100
06:28:15.121 nvlddmkm id=13  \Device\Video3 Graphics SM Warp Exception on (GPC 1, TPC 1, SM 0): MMU Fault
06:28:15.122 nvlddmkm id=13  \Device\Video3 Graphics SM Global Exception on (GPC 2, TPC 2, SM 0): Multiple Warp Errors
06:28:15.123 nvlddmkm id=13  \Device\Video3 Graphics SM Global Exception on (GPC 4, TPC 5, SM 0): Multiple Warp Errors
```

The 06:28 errors cover SMs including GPC 0 TPC 3, GPC 1 TPC 1, GPC 1 TPC 4, GPC 2 TPC 2, GPC 3 TPC 0, GPC 3 TPC 4, GPC 4 TPC 1, and GPC 4 TPC 5. The "GPC 3 TPC 5" line in the earlier report belongs to the 05:41 group. [Fact]

Among 87 related events, 79 are `nvlddmkm` (73 id 13, 6 id 153) and 8 are `Kernel-Power` (2×521, 2×125, 4×41). The event log covers up to 07:43:55. No new `nvlddmkm` entry appears after 06:28:15.133, and the 06:28 window has no BugCheck, WER, 4689, 1000, or 1001 events. [Fact]

### 2.3 Process and counters

From `process.txt` and `threads.txt`:

| Item | Value |
| --- | --- |
| PID / start | 38804 / 06:26:48 |
| Responding | False |
| CPU time | 45.984 s |
| Working set / private memory | 752.06 MB / 995.24 MB |
| Handles | 1506 |
| Threads | 41, all Wait; top four CPU times 20.0156, 8.9531, 2.5313, 1.5781 s |

`gpu-counters.txt` line 1 shows `pid_38804` graphics engine at 99.8 and line 7 at 99.7; all other engines are 0.0. The file has no embedded timestamp. Mapping the two values to 06:33 and 06:35 is an inference from the earlier report; the file modification time is 06:35:05. [Fact + Inference]

`nvidia-smi.txt` has a header time of 06:33:57: NVIDIA-SMI/KMD 621.40, CUDA UMD 13.5, RTX 4080, 57.44 °C, 43.47 W, 2294/12282 MiB, GPU-Util 33%, and PID 38804 is absent from the process list. It coexists with the 99.7/99.8% counter values. The contradiction must be kept; quoting 99.8% alone is not acceptable. [Fact]

### 2.4 Models and package

| Character (catalog entry) | Structure |
| --- | --- |
| 斗牛士.png (Sur) | 3 materials, doubleSided=true, baseColor + normal, six 1024² RGB textures; one skin with 88 joints, no skeleton |
| 喧嚣.png (Hun) | four 1024² RGBA textures, no normal, 4 materials with KHR_materials_specular; two skins (114 and 3 joints), no skeleton; one prim with COLOR_0/1 |
| 幸运儿.png (Sur) | two skins, skeleton=2 (40 and 15 joints); 1024² + 512² RGB; TANGENT present |

`skin-catalog.txt` has 86 entries: 51 models have at least one skin without a skeleton, and 35 have skeletons on every skin. The catalog lists 23 models with more than 64 joints, including 斗牛士 (88), 喧嚣 (114), 女王蜂 (101), 牙医 (301), 台球手 (143), 愚人金 (115), and 跛脚羊 (170). "More than 64 joints" is therefore not unique to 斗牛士 and 喧嚣. [Fact]

The incident package `aca2-package-before-fix.json` has the same SHA256 as the copy `aca2-package.json`. The repaired `after-fix.json` has the same SHA256 as the current active package (`1EF1922F...`), with `sur:2=幸运儿.png`; the active package modification time is 06:34:19. The catalog's camp field assigns 斗牛士 to Sur and 喧嚣 to Hun. Changing `sur:2` to `斗牛士.png` was an editor save action, not a model/slot mismatch. [Fact]

### 2.5 Kill and system-freeze evidence gaps

The event log shows a restart initiated by `shutdown.exe` at 06:39:09, a boot at 06:43:02, KP41 at 06:43:14, and a 6008 at 06:43:48 stating the previous unexpected shutdown at 06:33:59. It has no process-kill record, no crash dump, and no driver log from the moment of the freeze. The 06:33:59 shutdown time also precedes the modification times of the evidence files and the repaired package (06:34:19, 06:34:37, 06:34:46, 06:35:05). The cause is unexplained; it may reflect a last heartbeat time. [Fact + Unverified]

## 3. Architecture and documentation check

### 3.1 Solution and projects

The solution is `neo-bpsys-wpf.slnx`. The host project `neo-bpsys-wpf/neo-bpsys-wpf.csproj` uses WPF, Generic Host, and DI. Since v3 no SDK NuGet package is published; plugins compile through `ProjectReference` plus an explicit `PluginSdk.targets` import. Helix3D lives in `Built-inPlugins/neo-bpsys-wpf.Helix3D/`, targets `net10.0-windows` x64, and references `HelixToolkit.Nex.Wpf 1.4.0`, `HelixToolkit.Nex.glTF 1.4.0`, `AssimpNetter 6.0.6`, `SixLabors.ImageSharp 3.2.1`, and `PixiEditor.ColorPicker 3.4.2.3`. Main files:

- Entry and manifest: `Plugin.cs`, `manifest.yml`
- Models and catalog: `Models.cs`, `Assets/characters_catalog.json`
- Services: `Services/{GltfPreprocessor,ModelFilePreprocessor,AssetLibraryService,PackageService,VulkanStartupGuard,Helix3DSettingsService}.cs`
- Rendering: `Controls/{SceneRenderer.cs,HelixSceneView.xaml.cs,HelixRendererEffect.cs}`
- Windows: `Views/{Helix3DPage,Helix3DEditorWindow,Helix3DFrontWindow,Helix3DEditorLauncherWindow}.xaml.cs`

`manifest.yml` declares `id: top.plfjy.bpsys.Helix3D`, `entranceAssembly: neo-bpsys-wpf.Helix3D.dll`, `apiVersion: 3.0.0.0`, and `version: 1.0.0.0`. The runtime character catalog comes from the host's copied `neo-bpsys-wpf/Resources/Scene3D/characters_catalog.json`, with 87 entries. [Fact]

### 3.2 Plugin entry and lifecycle

`Plugin.cs:15` `Initialize(HostBuilderContext, IServiceCollection)` first calls `VulkanStartupGuard.TryRunProbe()`, then registers settings, asset library, and package services. It registers the backend page with `AddBackendPage<Helix3DPage, Helix3DPageViewModel>()` and the front entry points with `AddFrontedWindow<Helix3DFrontWindow, ...>()` and `AddFrontedWindow<Helix3DEditorLauncherWindow, ...>()`.

The host calls `PluginService.InitializePlugins(context, services)` at `neo-bpsys-wpf/App.Services.xaml.cs:336`, before Host Build. Starting at `neo-bpsys-wpf/Services/PluginService.cs:27`, the host handles staged over-install, enumerates and validates manifests, checks apiVersion, loads assemblies, creates the plugin, and calls `Initialize` inside a plugin scope. Plugins are fully trusted, have no sandbox or hot reload, and require a restart after install or update. Plugin configuration lives in `%APPDATA%\neo-bpsys-wpf\PluginConfigs\{pluginId}`, separate from the install directory. [Fact]

The editor window does not use the host's fronted window service. `Views/Helix3DPage.xaml.cs:772-786` `OnOpenEditor` creates and shows a `Helix3DEditorWindow` directly, and the window manages its own lifetime. The front window is created by `FrontedWindowService`. When both are visible, each owns a `SceneRenderer`, hence its own Nex `Engine`, `WorldDataProvider`, and PBR material pool. [Fact]

### 3.3 UI thread, render path, and scheduling

`SceneRenderer.Initialize` (now `Controls/SceneRenderer.cs:189`) gets the adapter LUID from `new D3D11DeviceManager()`, creates a headless Vulkan context with `EnableValidation=false`, `EnableExternalMemoryWin32=true`, and `RequiredDeviceLuid` pointing at the D3D device, then builds the `Engine` with the WPF interop target, ACES tone mapping, and optional SMAA/FXAA/Bloom/SSAO. It creates the world, root node, camera, and `RenderClient` (constructed at `SceneRenderer.cs:246`).

`RenderClient.Update` calls `owner.Tick(deltaTime)` from the Nex WPF interop render loop on the WPF control's Dispatcher, the UI thread. `Tick` calls `ProcessRetiredImports()` and `ApplyIdleClips()` (`SceneRenderer.cs:1989-1992`). GPU scene operations, per-frame CPU-side waits, and WPF message processing therefore share one UI thread. [Fact]

Import runs in two stages: parsing and mesh/texture preparation run in `Task.Run`, and `Complete(world)` returns to the UI thread via `ConfigureAwait(true)`, as required by the comment about ownership of the UI/render thread. Texture readiness waits on `result.WhenTexturesReadyAsync().WaitAsync(TextureUploadTimeout)`, with a 45 s timeout. [Fact]

`LoadSceneAsync` serializes on `_loadGate` (`SemaphoreSlim(1,1)`). Before this fix `SetRuntimeCharacterAsync` did not take that lock. The first `LoadSceneAsync` owns the engine lifetime; later scene changes use `ApplySceneUpdatesAsync` incrementally without releasing the whole scene. The comment explains why: Nex 1.3 caches texture handles and mipmap tasks, so releasing a node and re-importing the same file in one engine can wait forever. `RemoveRuntimeModel` puts the old model into `_retiredImports`, and `ProcessRetiredImports` calls `WaitForIdle()` after three frames before disposing. These workarounds are preserved. [Fact]

### 3.4 Scene loading and character mapping

Editor `ReloadAsync` (`Views/Helix3DEditorWindow.xaml.cs:316`) calls `ApplyCharacterTransformToPreviews()`, awaits `Scene.LoadSceneAsync(_package.Scene, _assets)`, then iterates `_editorPreview` and awaits `Scene.Renderer.SetRuntimeCharacterAsync(key, preview.AssetId, preview.Transform, true)` for each slot. An unloaded scene takes the full path in `LoadSceneAsync`: clear, resolve visible models, prepare and import, wait for textures, `CreateModelSlot`, sync lights, set shot and idle action, update shadows. A loaded scene takes `ApplySceneUpdatesAsync`: remove slots not in the target list without the `editor-preview:` prefix, reuse nodes for the same asset, otherwise remove and re-import, then sync lights, camera shot, and shadows. [Fact]

Preview slots are fixed at `editor-preview:sur:0..3` (x = 4.15 - i × 1.05) and `editor-preview:hunter` (x = -0.55). Defaults are 幸运儿.png and 厂长.png. A custom character is used only when `PreviewCharacters[key]` exists, the catalog hits, and `IsHunterCamp(entry.Camp)` matches the slot; otherwise the default applies. `IsHunterCamp` accepts Chinese "监管" as well as `hun`/`hunter`. `ChangePreviewCharacterAsync` (`Helix3DEditorWindow.xaml.cs:401-435`) checks camp, confirms the slot exists, downloads the asset, writes `_package.Scene.PreviewCharacters[previewKey]`, updates the preview, and awaits `CommitAsync`. `CommitAsync` (now `:2462-2478`) saves the package, reloads the scene, and refreshes status. [Fact]

Front window `SyncCharactersCoreAsync` uses `bp:sur:0..3` and `bp:hunter` and passes an `overrideKey` to reuse the editor's per-slot offsets. Missing or not-installed characters are removed and auto-downloaded as needed. `RequestSync` coalesces requests with `_syncVersion` and serializes its own sync with `_syncGate` (`Views/Helix3DFrontWindow.xaml.cs:313-458`). [Fact]

### 3.5 GPU resource creation and release

Creation: `SceneRenderer.Initialize` establishes the Vulkan context, Engine, World, and root. `InstallSharedPbrPoolAnchor` (now `SceneRenderer.cs:265-286`) creates PBR material objects once, keeps only the one with the largest `Index` as `_pbrEventAnchor`, and disposes the rest immediately, so an index sent by another engine over the process-wide event bus cannot exceed this engine's pool. `CreateModelSlot` (now `:528`) adds the wrapper, fit, and root node, records the `ImportResult`, material defaults, and slot. `CreateShadowLayers` (now `:564-630`) creates 1, 5, or 9 ellipse layers depending on shadow quality, each with a new `Geometry` and PBR material, attached to the root and recorded in `slot.ShadowLayers`.

Release: `RemoveRuntimeModel` (now `:1363` onwards) removes nodes and shadow layers from `_models` and the scene tree, then queues the `ImportResult` and shadow layers in `_retiredImports`; after three frames `ProcessRetiredImports` (`:1428`) calls `WaitForIdle()` and disposes. `ReleaseSceneNodes` (`:2489-2528`) is called only from `ClearScene` (`:2531`), that is, first load or explicit clear. `Dispose` (`:2549`) deliberately skips Nex native teardown because `Engine.Teardown`/`ImportResult.Dispose` after the viewport has detached was observed to deadlock or crash since Nex 1.3; native resources are left to process exit. This workaround is preserved and should not be "fixed". [Fact]

### 3.6 Exceptions and logging

The plugin logs through `SceneRenderer.Dbg` (`SceneRenderer.cs:169`). Load and import paths distinguish `IOException`/`InvalidDataException`/`NotSupportedException` from general exceptions; release paths often swallow native dispose exceptions with empty catch blocks. Editor async entry points write exceptions to `StatusText`; `CommitAsync` writes "保存失败：". Front sync failures go to `Log` and `RendererStatus`. Host `FrontedWindowService.ShowWindowSafelyAsync` catches and shows an error dialog, and `LoadFrontedContentAfterShowAsync` logs a warning. `neo-bpsys-wpf/App.xaml.cs:483-490` `OnDispatcherUnhandledException` only writes diagnostics and does not set `e.Handled`; an unhandled exception on that path would be expected to crash the process rather than hang it. [Fact]

The application log has no business entries after 06:27:33 and no exceptions. The plugin does not write import or render diagnostics by default, so nothing was recorded around 06:28 about model imports, material allocation, or waits. [Fact]

### 3.7 Documentation check

1. The online plugin page `https://docs.bpsys.plfjy.top/dev/plugin/plugin-development` returns HTTP 200. Its footer points to `main/src/dev/plugin/plugin-development.md`, and it covers the v3 contract. It matches `docs/plugin/plugin-development.md` and `docs/plugin/plugin-system.md`: no SDK NuGet package since v3, `ProjectReference` plus `PluginSdk.targets`, apiVersion `3.0.0.0`, `FrontedWindowBase` with `[FrontedWindowInfo]`, window IDs such as `plugin:{PackageId}/{AttributeId}`, `ExtensionData` preserved for missing plugins and skipped at runtime, restart required after install or update. The page has no Helix3D- or Nex-specific content.
2. The Helix Toolkit NEX API page `https://helix-toolkit.github.io/helix-toolkit-nex/api/index.html` returns HTTP 200. It is an assembly/namespace index listing 21 assemblies such as `HelixToolkit.Nex`, `Engine`, `Rendering`, `Material`, `Wpf`, and `Graphics.Vulkan`. It shows no version, commit, or source link, and cannot answer implementation questions such as whether PBR events are process-wide, whether waits are cancellable, or how teardown behaves.
3. `docs/scene3d/rendering.md` describes the Web/Three.js renderer (`EnvironmentPreset`, `SceneConfigurations/<scene-id>/rendering.json`, PCF shadows, `EffectComposer` order) and is not the Helix3D Nex/Vulkan implementation. It cannot support any conclusion here. That is a documentation gap. The rules in `docs/architecture/threading-dispatcher-and-async.md` about returning UI updates to the Dispatcher, not holding locks across long waits, catching exceptions in `async void`, and unsubscribing do apply.

These documents do not cover Nex 1.4.0's process-wide PBR event bus, infinite waits, WPF interop waits, mipmap cache, teardown deadlock, or deferred-release design. Platform docs confirm the plugin integration contract; Helix3D's key constraints exist only in source and comments in `SceneRenderer.cs`. This audit therefore relies on the Nex v1.4.0 source (tag `v1.4.0`, commit `3876748883007972abdde61651f32e20cafd8ee7`, audit copy `%TEMP%\nex-repo\Source\HelixToolkit-Nex`), and treats the source-comment workarounds as behavior that must not regress.

## 4. Trigger chain

The sequence runs from user action to system symptom. Confirmed steps are marked as facts; code-path derivations are marked as inference.

1. The user selects 斗牛士 in the editor. `ChangePreviewCharacterAsync` checks camp and slot, downloads the asset, writes `PreviewCharacters.sur:2=斗牛士.png`, and `CommitAsync` saves the package and calls `ReloadAsync`. The package is written at 06:28:14.592. [Fact]
2. `ReloadAsync` calls `LoadSceneAsync`. The editor has already done its first load, so this takes the incremental `ApplySceneUpdatesAsync` path; after that it loops `SetRuntimeCharacterAsync` to rebuild preview slots. The first load already created the headless Vulkan context, Engine, and PBR anchor. [Fact]
3. `SetRuntimeCharacterAsync` removes the old model. It goes into `_retiredImports` and is disposed only by `ProcessRetiredImports` after three frames and `WaitForIdle`. The 斗牛士 glTF is then prepared and imported: parsing on the thread pool, `Complete(world)` on the UI thread, waiting for textures (up to 45 s), `CreateModelSlot`, and `CreateShadowLayers` creating shadow geometry and PBR materials. Before this fix these steps shared no mutex with `LoadSceneAsync` and checked no request version, so rapid switching or a save-triggered reload could interleave. [Fact]
4. The render loop drives `Tick` every frame: `ProcessRetiredImports` releases due resources, `ApplyIdleClips` updates animation, `RenderClient` drives Nex rendering. Nex unconditionally runs palette and vertex compute passes with a full-stage barrier for every skinned or deformed entity each frame; material changes trigger `WaitAll` in `PBRPropertyData.Update`; WPF interop calls `WaitForIdle` and copies the whole frame when copy is required. With editor and front window both visible, both engines do this. [Fact (code path); GPU load is inference]
5. If the front window exists, it also syncs characters on shared-data events. The two engines have separate PBR pools but subscribe to one static `EventBus`. Before this fix the anchor reserved 64 slots (indices 0–63), kept index 63, and let the other 63 be reused last-in-first-out. When an engine had 64 live non-anchor materials, or when glTF materials pushed the total past 63, the new material got index 64 or higher. If the other engine's pool was smaller, its `PBRPropertyData.Update` passed the out-of-range index to `UploadDynamic` and threw `ArgumentOutOfRangeException`. The throw happens after `Renderer.Render` has acquired a command buffer, so submit never runs, the command buffer and `SubmitLock` are never returned, and `_updatedProps` is not cleared, so the next update throws again. [Fact (code path)]
6. Between 06:28:14.626 and 06:28:15.133 the driver logs `GPUID: 100` and multi-SM `MMU Fault` and `Multiple Warp Errors`. The GPU error is directly observed; the initial trigger is not located. Three mechanisms close in time to the switch remain candidates: disposing a resource that may still be in use or uploading during a concurrent reload; Win32 external memory plus D3D11/WPF `D3DImage` interop under driver 621.40; PBR out-of-range exceptions causing a half-submitted frame and polluted state. None is proven. The skinning implementation for >64 joints is verified correct and the model data shows no invalid values. [Fact + Inference + Unverified]
7. After the GPU error the relevant Vulkan fences stop signalling. The render path on the UI thread may block in `WaitAll` in `PBRPropertyData.Update`, in `WaitForIdle` on the WPF copy path, or in `VulkanImmediateCommands`' `vkWaitForFences` with `ulong.MaxValue`. All 41 threads waiting, `Responding=False`, and CPU time stuck at 45.984 s match an indefinitely blocked UI render thread. Without a stack the exact wait point is unproven. [Inference]
8. After the user killed the process, `shutdown.exe` started a restart at 06:39:09, followed by KP41 and 6008. There is no log of the kill itself. Failure to reclaim the device context or a driver recovery hang while the GPU is in an error state could explain the system freeze, but this is operating system and driver behavior. Static code cannot prove it, and the 06:33:59 / 06:34:19 timing conflict remains unresolved. [Inference + Unverified]

## 5. Problem locations

### 5.1 Plugin

| Location | Method / symbol | Pre-fix lines | Post-fix lines | Role and defect |
| --- | --- | --- | --- | --- |
| `Built-inPlugins/neo-bpsys-wpf.Helix3D/Controls/SceneRenderer.cs` | `SetRuntimeCharacterAsync` | 1146-1210 | 1197-1268 | Character import entry; no `_loadGate`, no per-key request version; stale requests could overwrite newer slots |
| same | `InstallSharedPbrPoolAnchor` | 251-271 | 265-286 | Per-engine PBR anchor; 64 slots insufficient with two engines and multi-shadow models |
| same | `LogPbrPoolHeadroom` | none | 287-299 | New; logs a Dbg warning when live materials reach 2032 |
| same | `LoadSceneAsync` | 282-343 | 310-368 | First load; on texture timeout or `CreateModelSlot` exception `result` was neither disposed nor added to `_imports` |
| same | `ApplySceneUpdatesAsync` | 345-410 | 381-435 | Incremental update; failure paths could dispose early or leak import results |
| same | `SyncLights` | 412-465 | 447-486 | Light sync; old light disposed without waiting first |
| same | `CreateModelSlot` | 493-525 | 528 onwards | Slot creation; overwrote `_models[key]`; now removes the old slot first |
| same | `CreateShadowLayers` | 527-580 | 564-630 | Shadow layers; an exception mid-way leaked created Geometry and PBR materials |
| same | `RemoveModelSlot` / `RemoveRuntimeModel` | 1277 onwards | 1371 / 1363 onwards | Slot removal; `RemoveRuntimeModel` now invalidates the same-key request first |
| same | `RetireImport` / `RetireNode` / `DisposeModelNode` / `ProcessRetiredImports` | 1295-1314 | 1389-1466 | Deferred reclaim; now unifies imports, shadow layers, and nodes; explicitly releases the Geometry/material that `MeshNode.Dispose` leaves |
| same | `UpdateRuntimeCharacterTransform` | 1824-1834 | 1976-1980 | Preview transform; now guards `_disposed`/`_world` |
| same | `ReleaseSceneNodes` | 2337-2373 | 2489-2528 | Scene clear; previously disposed `_imports` before `WaitForIdle` |
| same | `Dispose` | 2393-2409 | 2549 | Deliberately skips Nex teardown; kept |
| `Built-inPlugins/neo-bpsys-wpf.Helix3D/Views/Helix3DEditorWindow.xaml.cs` | `ReloadAsync` | 314-337 | 316-341 | Reload; now holds `_reloadGate` and checks `_closed` |
| same | `CommitAsync` and `_ = CommitAsync(...)` sites | 2457-2470, 2070/2131/2165/2231/2242/2303/3148 | 2462-2478 | Save and reload; now holds `_commitGate`; call sites remain fire-and-forget |
| `Built-inPlugins/neo-bpsys-wpf.Helix3D/Views/Helix3DPage.xaml.cs` | `OnOpenEditor` | 772-786 | unchanged | Editor window created directly by the page, outside the host window service |
| `Built-inPlugins/neo-bpsys-wpf.Helix3D/Views/Helix3DFrontWindow.xaml.cs` | `RequestSync` / `SyncCharactersCoreAsync` | 313-458 | unchanged | Front sync serialized with `_syncVersion`/`_syncGate`; shares the PBR event bus with the other engine |

### 5.2 Helix Toolkit Nex 1.4.0

Audit copy at `%TEMP%\nex-repo\Source\HelixToolkit-Nex\`, unmodified.

| File | Location | Defect |
| --- | --- | --- |
| `HelixToolkit.Nex.Engine/Data/PBRPropertyData.cs` | 5, 38-44, 45-69, 80-114 | Every engine subscribes to the static `EventBus` `MaterialPropsUpdatedEvent`, which carries only `Index/Operation`, no engine identity; buffer starts at 64; each update calls `WaitAll(reset:false)`; on an out-of-range index `UploadDynamic` throws, and `_updatedProps` and `_lastBufferUpdateTicks` are not cleared |
| `HelixToolkit.Nex.Material/PBRMaterialPropertyManager.cs` | 20-139 (`UploadDynamic` 92-124, range check 112-118) | Throws `ArgumentOutOfRangeException` when `index > _pool.LastObjectIndex` |
| `HelixToolkit.Nex.Material/PBRMaterialProperties.cs` | Create, property setters, Dispose | Publishes Create/Update/TypeChange/Destroy to the static bus |
| `HelixToolkit.Nex.Rendering/Renderer.cs` | 102-133 | Acquires a command buffer at 104; an exception in `RenderContext.BeginFrame` at 114 (which calls `PBRPropertyData.Update`) prevents Submit at 127 |
| `HelixToolkit.Nex.Engine/RenderContext.cs` | 383-392 | `BeginFrame` calls `Data.Update`; the exception is not swallowed |
| `HelixToolkit.Nex.Graphics.Vulkan/VulkanImmediateCommands.cs` | 21, 191-298, 779, 813 | `Acquire` takes `Monitor.Enter(SubmitLock)`, released only by Submit; `KMaxCommandBuffers=32`; `vkWaitForFences(..., ulong.MaxValue)` has no timeout |
| `HelixToolkit.Nex.Engine/Engine.cs` | 379-590 | `WaitForIdle`, `vkDeviceWaitIdle` without device-lost handling |
| `HelixToolkit.Nex.Wpf/HelixViewport.cs` | 65-86, 234-318 | OnRender and RequiresCopy call `WaitForIdle`; `Render` at 252 is outside try, only 258-313 is inside |
| `HelixToolkit.Nex.Graphics/ElementBuffer.cs` | 568-575, 660-665 | Resize disposes the old VkBuffer immediately; the PBR full upload has `WaitAll` before it, other resize sites lack a common wait |
| `HelixToolkit.Nex.Engine/Data/SkinningData.cs` | 135-240 | Every skinned/deformed entity enters the dispatch list each frame unconditionally |
| `HelixToolkit.Nex.Rendering/ComputeNodes/SkinningNode.cs` | 70-74, 104-138 | Per-frame palette + vertex compute with full-stage barrier |
| `HelixToolkit.Nex.Shaders/GpuSkinning.cs` / `Compute/SkinPalette.glsl` | 11, 47-50 / 4, 18-25 | >64-joint grouping is correct; `idx >= jointCount` bounds check present |
| `HelixToolkit.Nex.Rendering/Skinning.cs` | 114-147, 169-202 | `GetPalette` uses `inverseBind * joint`, GLSL uses `joint * inverseBind`; affects CPU picking only |
| `HelixToolkit.Nex.Engine` (`Teardown`) | — | Historical observation: after the viewport detaches, `Engine.Teardown`/`ImportResult.Dispose` may deadlock or crash; no root fix seen in 1.4.0 |

### 5.3 Host and documentation

| File | Location | Conclusion |
| --- | --- | --- |
| `neo-bpsys-wpf/App.Services.xaml.cs` | 336 | Plugins are injected into DI before Host Build |
| `neo-bpsys-wpf/Services/PluginService.cs` | 27-197 | Plugin loading and scope; no Helix3D-specific issue |
| `neo-bpsys-wpf/App.xaml.cs` | 483-490 | `OnDispatcherUnhandledException` logs but does not set `e.Handled` |
| `docs/scene3d/rendering.md` | whole file | Describes Web/Three.js rendering; not applicable to Helix3D |
| `docs/architecture/threading-dispatcher-and-async.md` | — | Threading and async rules apply |

## 6. Root cause

### 6.1 Direct cause

The directly observed failure is a GPU MMU Fault with warp exceptions across several SMs. The package write at 06:28:14.592, the first driver error at 14.626, and the multi-SM errors at 15.121–.123 fall within one second. The driver errors are facts; the initial trigger is not located. The audit excludes two explanations: the skinning implementation has no >64-joint out-of-range fault, and the model and skin data show no invalid values. The PBR range exception explains render-thread exceptions, command-buffer leaks, and a stuck renderer, but no mechanism links it directly to a GPU MMU Fault. It cannot be written as "the PBR defect caused the MMU Fault". [Fact + Inference]

### 6.2 Mechanism of the unresponsive process

Several Nex waits have no timeout: `WaitAll(reset:false)` in `PBRPropertyData.Update`, `Engine.WaitForIdle`, `WaitForIdle` in WPF `HelixViewport`, and `vkWaitForFences(..., ulong.MaxValue)` in `VulkanImmediateCommands`. On device loss or a fence that never signals, these calls do not return, and there is no `VK_ERROR_DEVICE_LOST` branch. The plugin drives rendering on the UI thread, and `Tick` handles reclaim and animation every frame, so once the UI thread stops the window cannot process messages. All 41 threads waiting, `Responding=False`, and CPU time stuck at 45.984 s match this mechanism. Without a stack, the specific blocked call is unproven. [Inference, high confidence]

### 6.3 Confirmed plugin defects

P-1, character switching was not serialized. `SetRuntimeCharacterAsync` did not take `_loadGate` and could interleave with `LoadSceneAsync`, `ApplySceneUpdatesAsync`, and other `SetRuntimeCharacterAsync` calls at await points. `CreateModelSlot` overwrote `_models[key]` directly, so out-of-order imports could leave nodes under `_root` that were in neither `_models` nor `_retiredImports`. Rapid clicks, save-triggered reloads, and closing a window during an import widened the window. Existing logs do not prove such interleaving occurred at 06:28. [Fact (code path); occurrence unverified]

P-2, insufficient PBR anchor headroom. The anchor assumed no engine would hold more than 63 live non-anchor materials. With two engines this is easily exceeded: one model under Soft shadows has 9 shadow materials, and 7 such models make 63; one more model or a multi-material glTF crosses it. An engine with the higher index then sends Update or TypeChange to an engine with a lower index, triggering N-2. This is a confirmed defect in the plugin's mitigation. [Fact]

P-3, failure and timeout resource handling. Before the fix, `SetRuntimeCharacterAsync` called `result.Dispose()` immediately on texture timeout or exception without waiting for uploads and mipmap tasks. `LoadSceneAsync` did not dispose `result` on texture timeout or `CreateModelSlot` exception, and did not add it to `_imports`, leaking it. [Fact]

P-4, release order. `SyncLights` disposed an incompatible old light immediately without waiting or delay. `ReleaseSceneNodes` disposed all `_imports` before `WaitForIdle`. The former could release a resource still in use during a light change; the latter mainly affects first load or explicit clear, where `_imports` is usually empty, but the order was wrong. [Fact]

P-5, concurrent editor submissions. `CommitAsync` saves, reloads, and refreshes status without a mutex. Several fire-and-forget `_ = CommitAsync(...)` calls overlap saves and reloads. `ChangePreviewCharacterAsync` awaits `CommitAsync`, but other entry points are not constrained by it. [Fact]

P-6, two engines sharing the PBR event bus. The editor is created directly by the page and the front window by the host. Each initializes an Engine and subscribes to the same static bus. PBR events carry no engine identity, which is the precursor for the Nex defect to surface under this plugin usage. [Fact]

P-7, `Dispose` skipping teardown is a workaround for a Nex 1.3 historical deadlock, not a defect to fix here. Native resources remaining until process exit cannot be listed as the cause. [Fact]

P-8, the parts already done right and preserved: `LoadSceneAsync` holds the lock; `ApplySceneUpdatesAsync` does not release the whole scene; `RemoveRuntimeModel` defers three frames and waits before dispose; first-load `Complete(world)` runs on the UI thread; the fast path does not rebuild for the same asset and transform. [Fact]

### 6.4 Confirmed upstream defects in Nex

N-1, process-wide PBR broadcast. Each engine's `PBRPropertyData` subscribes to the static `EventBus` `MaterialPropsUpdatedEvent`, which carries only `Index` and `Operation`. `PBRMaterialProperties` publishes on Create, property set, type change, and Dispose. Another engine's index is processed as its own. [Fact]

N-2, range exception and polluted state. In non-full update mode `PBRPropertyData.Update` calls `PBRMaterialPropertyManager.UploadDynamic(_buffer, _updatedProps)`, which throws `ArgumentOutOfRangeException` for `index > _pool.LastObjectIndex`. The throw skips clearing `_updatedProps` and advancing `_lastBufferUpdateTicks`, so the next frame throws again until a Create event triggers a full upload. The exception also propagates from `RenderContext.BeginFrame` to `Renderer.Render`. [Fact]

N-3, full upload and buffer resize. The PBR buffer starts at capacity 64; a full upload writes `LastObjectIndex + 1` elements, and `ElementBuffer.ResizeBuffer` disposes the old buffer immediately on overflow. The PBR path calls `WaitAll` before `Update`, so the old buffer is released while the GPU is idle and this cannot be called an in-flight release. Other resize sites lack a common wait and remain a risk. Raising the PBR pool to 2048 expands the first full-upload capacity once, avoiding repeated runtime resizes on this path. [Fact + Unverified]

N-4, command buffer and lock leak. `Renderer.Render` obtains a command buffer at line 104; `RenderContext.BeginFrame` then calls `PBRPropertyData.Update`. If it throws, Submit at 127 never runs. The command buffer was taken but never returned, and `SubmitLock` taken by `VulkanImmediateCommands.Acquire` is released only on Submit. `KMaxCommandBuffers=32`; when the leak exhausts the pool, `WaitAndRecycleFront` asserts or throws with an empty queue, and frame state is inconsistent. [Fact]

N-5, infinite waits. `vkWaitForFences(..., ulong.MaxValue)`, `vkDeviceWaitIdle`, `Engine.WaitForIdle`, and `WaitAll` in `PBRPropertyData.Update` have no timeout, cancellation, or device-lost branch. `Engine.WaitForIdle` waits only on recorded submit handles, not the handle submitted inside `Renderer.Render`, but the same queue is FIFO, so it still waits behind it. On device error or GPU hang the UI thread may block forever. [Fact]

N-6, missing exception protection in the WPF render callback. `HelixViewport.cs:252` `Render` sits outside try; only the copy path has try. If that path throws a managed exception, the host does not set `e.Handled`, so a crash is the expected outcome. The incident ended in a hang, which points to N-5 instead. This is an exception-safety gap, not the cause of the freeze. [Fact + Inference]

N-7, GPU load. Every skinned or deformed entity runs palette and vertex compute passes each frame unconditionally with a full-stage barrier. Each material change triggers `WaitAll`. WPF interop calls `WaitForIdle` when copy is required. Two visible engines double the work. This is the code-level high-load mechanism. [Fact]

N-8, CPU skinning matrix order differs from GPU. `GetPalette` uses `inverseBind * joint`, GLSL uses `joint * inverseBind`. It affects CPU picking and position queries only, not GPU MMU Faults. [Fact]

N-9, teardown not fixed. `Engine.Teardown`/`ImportResult.Dispose` may deadlock or crash after the viewport detaches, a historical observation since Nex 1.3. The plugin's skipped teardown is a workaround; the real fix belongs upstream. [Fact]

### 6.5 Lifecycle, threading, exceptions, and driver interaction

Resource lifecycle: a role switch completes new imports and old releases within a few frames. Old resources are released after three frames; new resources upload textures, mipmaps, and PBR materials. Before the fix some paths disposed immediately, some before waiting, and some failure branches leaked. The 64-slot PBR anchor limited how many concurrent materials an engine could tolerate. With two engines, material indices in one process affect each other, and the risk is highest when editor and front window run together.

Threading: scene operations run on the UI thread but split at awaits. `_loadGate` protected only the load entry; `SetRuntimeCharacterAsync` and editor commits ran outside it. The fix unifies loading, incremental updates, and role switching behind one renderer lock and adds a per-key request version so the final state matches the last request.

Exceptions: the Nex PBR range exception is thrown after `Renderer.Render` has a command buffer, with no rollback. The WPF `Render` callback calls `WaitForIdle` outside try. The host does not mark unhandled exceptions as handled. Several plugin catches write to status text, some release paths swallow dispose exceptions, and the incident left no managed log for diagnosis.

Driver interaction: the only evidence comes from one Windows machine with an RTX 4080, KMD 621.40, and CUDA UMD 13.5. The plugin creates a headless Vulkan context with `EnableExternalMemoryWin32=true` and the D3D11 adapter LUID, then presents through WPF `D3DImage`. This path uses Vulkan external memory and D3D11/WPF shared surfaces implemented by the driver. Driver 621.40 behavior on this path has no comparison data. The `GPU MMU Fault` message in the event log does not exclude driver, firmware, or hardware involvement. [Unverified]

### 6.6 Claims excluded or unsupported

| Claim | Conclusion |
| --- | --- |
| `skin.skeleton == null` causes Nex skinning out-of-range access | Not valid. `CreateSkeleton` does not read that field, the skinning shaders have bounds checks, and 51 models have a skin without skeleton |
| The >64-joint palette multi-workgroup path has an implementation error | Not valid. The Nex source audit verified group count, dispatch, BDA, push constants, barriers, and the `idx >= jointCount` check |
| Model data or skin indices are invalid | Not found. The 斗牛士, 喧嚣, and 幸运儿 glTF structures were checked offline |
| The PBR defect directly causes the MMU Fault | Unproven. It does explain exceptions, command-buffer leaks, and state pollution |
| It occurs only on NVIDIA cards | Cannot be concluded. Evidence covers one NVIDIA machine |
| GPU utilization was sustained at 99.8% | Cannot be asserted. The counter has no timestamp and conflicts with `nvidia-smi` at 33% with no PID |
| Killing the process always freezes the system | Cannot be proved. No kill record and no dump |

### 6.7 Responsibility boundary

| Owner | Confirmed issue | Handling |
| --- | --- | --- |
| Helix3D plugin (neo-bpsys-wpf) | Role switching not serialized, no stale-request protection; PBR anchor headroom only 64; wrong release order and leaks in failure/timeout/light/first-load paths; concurrent editor submissions | Fixed in the plugin by this change |
| Helix Toolkit Nex 1.4.0 | Process-wide PBR broadcast, range exception and polluted state, command-buffer/lock leak, infinite waits, WPF callback exception safety, resize release, per-frame skinning/full sync, teardown not fixed | Upstream fix; plugin can only mitigate |
| neo-bpsys-wpf host | No confirmed defect. `OnDispatcherUnhandledException` not setting `Handled` is a design choice; `docs/scene3d/rendering.md` not matching Helix3D is documentation debt | Host unchanged; documentation update suggested |
| NVIDIA driver / OS | The MMU Fault is reported by the driver. Compatibility of 621.40 with Win32 external memory/WPF interop is unknown. Post-kill system behavior cannot be proved from code | Needs cross-version and cross-vendor testing |
| User action and assets | Saving `sur:2=斗牛士.png` is a time anchor; models show no confirmed defect | Not used for attribution |

## 7. Trigger conditions and scope

The observed trigger is selecting 斗牛士 in an editor preview slot. The user linked the two earlier events to 喧嚣; the event log has no process attribution. Both characters have more than 64 joints, but so do 23 of 86 catalog models, and the skinning implementation is correct. 斗牛士 also loaded successfully in the front window at 03:46:54. The trigger likely depends on window combination, scene model count, shadow layer count, switch timing, and driver state. It cannot be treated as a character-specific defect. [Fact + Inference]

Possible wider scope: editor and front window open together; scenes with Soft shadows and many models; rapid consecutive character switches or saves; models whose textures time out. The PBR range exception can occur whenever two engines reach the material threshold, regardless of the character name. The editor alone can accumulate materials too, but needs more models or shadow layers to pass 64. [Inference]

Affected modules: the editor, front 3D window, and renderer in `Built-inPlugins/neo-bpsys-wpf.Helix3D`. Other host pages, plugin loading, and data configuration show no damage. The evidence comes from one Windows x64 machine with RTX 4080, KMD 621.40, and CUDA UMD 13.5. Other GPUs, driver versions, and OS versions are unknown.

## 8. Fix and compatibility

### 8.1 Scope and principles

The fix touches two files under `Built-inPlugins/neo-bpsys-wpf.Helix3D/`: `Controls/SceneRenderer.cs` and `Views/Helix3DEditorWindow.xaml.cs`. No host or Nex source/binary changes, no new test project or permanent test, and no git write operations. The principle is to fix confirmed plugin defects and mitigate confirmed Nex defects without changing character, model, scene, animation, shadow, setting, or persistence contracts. The root-cause fix for the MMU Fault is outside what the plugin can do.

### 8.2 Changes

**Serialization and stale requests.** `SetRuntimeCharacterAsync` (`SceneRenderer.cs:1197-1268`) checks readiness, takes a per-key request version, awaits `_loadGate.WaitAsync()`, and releases in finally, sharing the lock with `LoadSceneAsync` and `ApplySceneUpdatesAsync`. After taking the lock and after prepare, import, and texture readiness it checks `_disposed`, `_world`, `_root`, and `IsCurrentCharacterRequest`. Stale results go through `RetireImport` and do not enter the scene. Failures and exceptions are logged and return false. `CreateModelSlot` (`:528`) calls `RemoveModelSlot(key)` before overwriting a key. `RemoveRuntimeModel` invalidates the same-key request first. `UpdateRuntimeCharacterTransform` (`:1976-1980`) gains a `_disposed || _world is null` guard. Fast path and same-asset reuse are kept.

**PBR pool headroom.** `InstallSharedPbrPoolAnchor` (`:265-286`) raises the pool from 64 to `SharedPbrPoolSize = 2048` (`:258`), still keeps only the highest-index anchor, and disposes the rest. `LogPbrPoolHeadroom` (`:287-299`) writes a Dbg warning at 2032 live materials. The comment records the estimate: 150 models × (4 glTF materials + 9 SOFT shadow layers) = 1950, plus anchor and margin. This is a mitigation for Nex, not a root-cause fix; if an engine holds more than 2048 live materials, the Nex defect still appears. Initialization creates 2048 material objects and disposes all but the anchor, and the first PBR full upload capacity grows accordingly; this is a one-time startup cost.

**Failures, timeouts, and release order.** `LoadSceneAsync` (`:310-368`) and `ApplySceneUpdatesAsync` (`:381-435`) track ownership with a local `ImportResult? result`: `_disposed`, failure, or exception goes through `RetireImport`; success clears the local. Removal takes `RemoveModelSlot`. `RetireImport` (`:1389`) skips results already in `_imports` and duplicates, disposes directly when `_disposed`, otherwise queues three frames. `SyncLights` (`:447-486`) hands old lights to `RetireNode`, disposed after three frames and a wait. `CreateShadowLayers` (`:564-630`) manages each layer's Geometry and PBR material with locals and try/finally, transferring ownership only after the node and list entries succeed. `ProcessRetiredImports` (`:1428`) handles retired imports and nodes with at most one `WaitForIdle` per frame, only when something is due. `ReleaseSceneNodes` (`:2489-2528`) collects and clears `_imports`, releases the root, waits, then disposes imports and retired imports/nodes.

**Editor commit serialization.** `_reloadGate` and `_commitGate` (`Helix3DEditorWindow.xaml.cs:45-46`) serialize `ReloadAsync` (`:316-341`) and `CommitAsync` (`:2462-2478`); both check `_closed` at start, after `LoadSceneAsync`, after save, after reload, and before writing status. Save/reload queueing is preserved; rapid submissions queue and the final state is the last submission. Exceptions still go to status, so user-visible errors are not swallowed.

### 8.3 Unchanged

`SceneRenderer.Dispose` still skips Nex teardown. After the first load, updates remain incremental with no full scene release. `RemoveRuntimeModel` keeps the three-frame delay and `WaitForIdle`. Shadow layer count and appearance, model import and cache, animation, transform formulas, catalog and package formats, and settings persistence are unchanged. Host and Nex are unchanged. `RemoveModelSlot` still does not dispose the detached wrapper node, preserving the original ownership behavior.

### 8.4 Residual risks

1. The initial MMU Fault trigger is not located and Nex's infinite waits remain. If the GPU errors again, the plugin cannot unblock the UI thread; the window may hang again.
2. The 2048 anchor is an estimate based on 150 models, 4 materials each, and 9 Soft shadow layers. Exceeding it still triggers the Nex range exception; only a Dbg warning is provided.
3. Old lights in `SyncLights` remain for three frames, so ECS light queries see old and new lights during the transition (a transient double light); if Tick stops, the old entity may remain (independent review finding).
4. If `CreateModelSlot` throws after `_imports.Add` but before writing `_models[key]`, wrapper/fit can become orphan nodes. That path does not dispose the already-held import again, per the existing convention (independent review finding).
5. After the 45 s texture timeout returns, the underlying mipmap task may still run past three frames plus `WaitForIdle`; whether the deferred reclaim is sufficient needs runtime confirmation (independent review finding).
6. The startup and first full-upload cost of 2048 material objects has no measured data.

### 8.5 Compatibility and regression: must not affect existing functionality

This change must not alter existing software behavior. The following baselines are preserved and are regression items:

- Editor defaults remain four survivor slots `editor-preview:sur:0..3` (x = 4.15 - i × 1.05) and one hunter slot `editor-preview:hunter` (x = -0.55), with 幸运儿.png and 厂长.png as defaults. `PreviewCharacters` hit and camp matching rules are unchanged; `IsHunterCamp` still accepts Chinese "监管", `hun`, and `hunter`.
- Character switch save and reload semantics are unchanged: `ChangePreviewCharacterAsync` still checks slot and camp, downloads the asset, writes `PreviewCharacters`, saves, and reloads. Catalog mapping is unchanged: 斗牛士.png is Sur and 喧嚣.png is Hun.
- Scene loading remains full on first load and incremental afterwards; the same asset reuses nodes and refreshes appearance, transform, and shadows; `editor-preview:` keys stay out of the `scene.Models` deletion diff; `RemoveRuntimeModel` still delays three frames and waits before dispose.
- Front window slots, override keys, the `CharacterTransform` + `Calibration` + `CharacterOverrides` transform formula, hunter 1.35 scale and yaw +12, removal and auto-download for missing characters, Entrance/SelectionStart/SelectionLock triggers, and `_syncVersion`/`_syncGate` coalescing all stay.
- Rendering parameters and appearance are unchanged: `RenderQualitySettings` SMAA/FXAA exclusivity, Bloom, SSAO, ACES, exposure, shadow quality and layer count, material appearance, opacity, and animation playback.
- `SceneRenderer.Dispose` still does not call native teardown; close still does `Viewport.Dispose()` then `_renderer.Dispose()`; `ImportPreparedAsync` still runs `Complete(world)` on the UI thread.
- Data contracts are unchanged: `manifest.yml` id, apiVersion, entranceAssembly; all `SceneConfig` fields and persisted format; the 87-entry `characters_catalog.json`; `PluginConfigFolder` and package/asset layout.
- Public method signatures are unchanged, no permanent test was added, and host, Nex, and other plugins were not modified.

Regression points (not run; require a safe test environment): initial editor load; switching to the same character, the same asset in a different slot, or a different camp; rapid consecutive switches and switches back; closing the window or leaving the page during an import; save-triggered reload; front window character switching and re-sync after auto-download; PBR pool warnings with multiple models and Soft shadows; no half-made slots after import failure, texture timeout, or corrupt glTF, and the next load works; light add/remove, shadow toggle and quality changes, animation playback, and settings read/write keep their behavior.

## 9. Evidence and verification

### 9.1 Evidence files

| File | Use |
| --- | --- |
| `process.txt`, `threads.txt` | Process state, CPU, memory, handles, thread wait states |
| `nvidia-smi.txt` | 06:33:57 GPU utilization, VRAM, driver version, and the missing PID 38804 |
| `gpu-counters.txt` | 99.8/99.7 GPU engine counters; no embedded timestamp |
| `gpu-events.txt`, `system-gpu-events-full.txt` | 06:28:14.626–15.133 GPU events, earlier 04:37/05:41 events, KP41/6008 |
| `System.evtx` | 06:39:09 `shutdown.exe` restart, 06:43 KP41/6008, no process-kill record |
| `app-latest.txt` | Start, previous unclean shutdown, last business log time, no exceptions |
| `helix3d-render-debug.log` | Last tick, 03:46:54 successful 斗牛士 load and switch back, tick sampling |
| `aca2-package-before-fix.json`, `aca2-package.json`, `aca2-package-after-fix.json` | Package write time, `sur:2` value, repaired package hash |
| `asset-compare.txt`, `skin-catalog.txt` | Model structure comparison, 86-model skin statistics, 23 models with >64 joints |
| `run-state.json` | Application run state |

Findings from checking the earlier report [helix3d-model-switch-gpu-deadlock-report.md](helix3d-model-switch-gpu-deadlock-report.md): its incident timeline, 06:28 GPU event types, unresponsive state, PBR anchor and release-order defects, and concurrent editor commit defect remain valid. Its numbers, a few event attributions, and the wording about "forced kill causing KP41" and "sustained 99.8%" need correction, and the >64-joint hypothesis should be withdrawn (Section 11).

### 9.2 Static and build verification performed

- The implementation phase ran `dotnet build Built-inPlugins/neo-bpsys-wpf.Helix3D/neo-bpsys-wpf.Helix3D.csproj -c Debug`, exit code 0, 0 errors, 737 pre-existing warnings (nullable, CS1717, ImageSharp license, CS9057).
- The implementation phase ran `git diff --check`, exit code 0, only core.autocrlf LF→CRLF notices. `git diff --stat` showed 2 files, 269 insertions, 104 deletions. `git status --short` showed only the two plugin files modified.
- An independent review passed with no blocking issue. It ran `dotnet build ... -c Debug --no-incremental`, exit code 0, 0 errors, 737 warnings, and `git diff --check`, exit code 0. It checked the absence of duplicate disposal (`ImportResult.Dispose` is idempotent, `Node.Dispose` does not own Geometry/Material, plugin disposal order is correct, `_imports.Contains` prevents duplicates), the fast path, same-asset reuse, animation and shadows, and catalog/package contracts; the working tree had only the two plugin files. It recorded three low-risk residuals: transient double lights, orphan wrapper/fit if `CreateModelSlot` throws, and the mipmap task after texture timeout (Section 8.4).
- No Release build was run. The implementation phase recorded a Release constraint from the ImageSharp license; the contract required Debug only.
- No plugin, application, model, or renderer was run, no GPU was triggered, and process killing was not reproduced. There was no runtime verification. This report does not claim the MMU Fault is fixed or that runtime behavior is verified.

### 9.3 Coverage and gaps

Static coverage: character switching, save/reload, first and incremental loading, deferred reclaim, light sync, shadow layer creation, editor commit, host plugin loading, and unhandled exceptions. Build and independent review covered code correctness, lock pairing, release order, and duplicate disposal. Not covered: GPU behavior, driver interaction, long-run memory/VRAM growth, real concurrent windows, rapid switching of real models, and the completion order of tasks after texture timeout. These need a machine that can tolerate failures and runtime testing.

## 10. Answers to the three questions

### 10.1 Why was the process GPU utilization so high?

The code has paths that generate high load (N-7): all skinned and deformed entities run palette and vertex compute passes with a full-stage barrier every frame; material changes trigger a full-GPU PBR sync; WPF interop waits and copies the whole frame when copy is required; two visible engines each render. More than 64 joints only changes palette from one workgroup to two and is not the main load source. On the other hand, `gpu-counters.txt` 99.8/99.7 has no timestamp, and `nvidia-smi` at 06:33:57 reports 33% with PID 38804 absent. The two conflict. The data supports "a GPU engine counter once recorded near 100%" and cannot support "sustained 99.8%". GPU saturation is likewise not the cause of the MMU Fault; near-full utilization is more likely a symptom of heavy load and the hang. [Fact + Inference + Unverified]

### 10.2 Is it limited to NVIDIA cards?

That cannot be concluded. The evidence comes from one RTX 4080 machine with KMD 621.40 and CUDA UMD 13.5. The plugin has no vendor branches; `VulkanStartupGuard` only probes devices. `nvlddmkm` ids 13/153 and the text "GPU MMU Fault" are NVIDIA driver log formats, not evidence that AMD, Intel, or other drivers would not fail differently. Cross-vendor and cross-driver testing is required. The hypothesis that the MMU Fault relates to 621.40's external memory/WPF interop is also unverified. [Fact + Unverified]

### 10.3 Why did the system freeze after killing the process?

What is confirmed: the process was already unresponsive at 06:28 with all threads waiting; Nex has waits without timeouts under GPU faults; `shutdown.exe` initiated a restart at 06:39:09; KP41 appears at 06:43 and 6008 records an unexpected shutdown (time shown 06:33:59). What is not confirmed is the causal link between the kill action and the system freeze: the event log has no kill record, no crash dump, and no driver log at the moment of the freeze. A reasonable inference is that while the GPU is in an error state, killing the process requires the driver to destroy the device context; if recovery hangs, the system hangs and the user must power off. This is OS and driver recovery behavior and cannot be proved from static code. The 06:33:59 shutdown time also conflicts with the 06:34:19 repaired package write and later evidence file modification times; that needs a separate explanation. [Fact + Inference + Unverified]

## 11. Corrections to the earlier report

| Earlier statement | Checked result |
| --- | --- |
| CPU time 46.20 s | 45.984 s (`process.txt`) |
| 71 threads | 41 (`threads.txt`) |
| 1501 handles | 1506 (`process.txt`) |
| Working set 752.1 MB, private 995.2 MB | 752.06 MB, 995.24 MB |
| 06:28 lacks the opening id153 record | Add 06:28:14.626 id=153 GPUID:100; another id153 at 06:28:15.133 |
| 06:28 includes GPC 3 TPC 5 | That line is from 05:41; the 06:28 SM list is in Section 2.2 |
| 99.7/99.8% are 06:33 and 06:35 samples | The file has no timestamp; sampling time is inferred only from mtime 06:35:05 |
| Quotes only 99.8% | Must also state `nvidia-smi` at 06:33:57 shows 33% and no PID 38804 |
| Forced kill causes Kernel-Power 41 and system freeze | No kill record or dump; downgrade to inference; add the 06:39:09 `shutdown.exe` restart |
| "Updated 07:45" | File modification time 07:38:22 |
| >64 joints is the top root-cause candidate to test | The Nex source audit verified skinning is correct; withdraw; 23/86 catalog models exceed 64 |
| Consider stripping skins and animation as static fallback | Not adopted. It would alter animation and appearance, and the Nex source audit excluded the skinning defect |
| Post-kill freeze explainable at application level | Treat as driver/system recovery behavior; unverified |
| Package `sur:2=斗牛士.png` is a slot mismatch | 斗牛士 is Sur and the slot is sur:2; the write is a save action, not a mismatch |
| No ticks after 02:53 means the front window was not rendering | Ticks are sampled every 120 frames and require DebugLogging; cannot judge 06:28 |

The earlier report's valid parts: the 06:28 GPU event types and timing, unresponsive process with all threads waiting, the 64-slot PBR anchor shortage, missing serialization and failure-path cleanup, the `ReleaseSceneNodes` release order, concurrent editor commits, `docs/scene3d/rendering.md` not applying to Helix3D, and its already-retracted `skeleton` field claim.

## 12. Open items and follow-up

1. Reproduce on an offline test machine and driver environment with Vulkan Validation Layer, RenderDoc, driver debug channels, or `nvidia-smi -q`. Do not reproduce on the current machine.
2. Build a minimal reproduction of the PBR range exception and command-buffer leak and report it to Helix Toolkit Nex: per-engine event isolation, `index > LastObjectIndex` defense with a finally that clears `_updatedProps`, command-buffer/lock recovery when `Renderer.Render` throws, cancellable or timed waits with device-lost handling, deferred resize release, WPF `Render` exception protection, teardown deadlock, plus skinning dirty optimization and the CPU matrix order.
3. Test across GPU vendors and driver versions to evaluate the relationship with 621.40 and Win32 external memory/WPF interop.
4. Continue analyzing the event log and system timeline to explain the 6008 time 06:33:59 versus 06:34:19, and to check the timing between the kill and the freeze.
5. Run the regression matrix at runtime, focusing on PBR pool warnings, reclaim after texture timeout, two engines together, transient double lights on light switch, and the `CreateModelSlot` orphan case.
6. Document Helix3D and Nex constraints and state that `docs/scene3d/rendering.md` applies only to Web rendering, so future audits do not reason from the wrong document.
7. If runtime evidence later links >64 joints or another model feature to the failure, evaluate static fallback before import. Current evidence does not support it.

## 13. Commit message

Chinese canonical version is in the Chinese report (Section 13). English rendering for reference:

Title:

```
fix(Helix3D): serialize character switching, complete GPU resource cleanup, and raise PBR pool headroom
```

Body:

```
After switching a preview character in the Helix3D editor, a GPU MMU Fault was
observed and the process became unresponsive. The static audit did not locate
the initial MMU Fault trigger; the skinning implementation and model data show
no defect, while the process hang is explained by Nex infinite waits after a
GPU error. The plugin had confirmed defects: character switching was not
serialized, PBR anchor headroom was insufficient, failure and timeout paths
handled resources incorrectly, and editor commits could overlap.

Changes:
- Put SetRuntimeCharacterAsync under _loadGate, add per-key request versions so
  stale results never enter the scene; remove the old slot before
  CreateModelSlot overwrites a key; invalidate same-key requests in
  RemoveRuntimeModel.
- Raise the PBR anchor pool of each engine from 64 to 2048 slots, keep the
  highest-index anchor, and log a Dbg warning when live materials approach the
  threshold. This mitigates the Nex process-wide PBR event bus.
- Fix release order in failure, timeout, close, and light-switch paths:
  RetireImport/RetireNode delay three frames and dispose after WaitForIdle;
  shadow layer creation rolls back on exceptions; ReleaseSceneNodes waits
  before disposing imports.
- Serialize editor ReloadAsync and CommitAsync with _reloadGate and
  _commitGate, and skip UI status updates after close.
- Keep Dispose skipping Nex teardown, incremental updates after first load,
  three-frame deferred reclaim, the fast path, animation, shadows, transforms,
  catalog, and package contracts. Existing behavior is unchanged.

Verification:
- dotnet build Built-inPlugins/neo-bpsys-wpf.Helix3D/neo-bpsys-wpf.Helix3D.csproj -c Debug
  (0 errors, 737 warnings); independent review passed with --no-incremental.
- git diff --check passed.
- No application, model, GPU, or process-kill reproduction was run. Root-cause
  fixes for the MMU Fault still belong to Helix Toolkit Nex upstream and the
  driver layer.
```

## 14. Main source links

- [SceneRenderer.cs](../../Built-inPlugins/neo-bpsys-wpf.Helix3D/Controls/SceneRenderer.cs)
- [Helix3DEditorWindow.xaml.cs](../../Built-inPlugins/neo-bpsys-wpf.Helix3D/Views/Helix3DEditorWindow.xaml.cs)
- [Helix3DFrontWindow.xaml.cs](../../Built-inPlugins/neo-bpsys-wpf.Helix3D/Views/Helix3DFrontWindow.xaml.cs)
- [Helix3DPage.xaml.cs](../../Built-inPlugins/neo-bpsys-wpf.Helix3D/Views/Helix3DPage.xaml.cs)
- [Plugin.cs](../../Built-inPlugins/neo-bpsys-wpf.Helix3D/Plugin.cs)
- [PluginService.cs](../../neo-bpsys-wpf/Services/PluginService.cs)
- [App.xaml.cs](../../neo-bpsys-wpf/App.xaml.cs)
- [threading-dispatcher-and-async.md](../architecture/threading-dispatcher-and-async.md)
- [rendering.md](../scene3d/rendering.md)
