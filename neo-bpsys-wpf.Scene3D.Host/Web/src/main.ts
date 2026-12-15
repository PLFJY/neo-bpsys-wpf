import * as THREE from 'three';
import { TransformControls } from 'three/examples/jsm/controls/TransformControls.js';
import { createEnvironmentRenderer } from './environment';
import { ModelPool, type ModelLease } from './assets';
import { createCharacterRenderer } from './characters';
import type { Camera, Character, Snapshot, State, Vec3 } from './protocol';
import { WeatherRenderer } from './weather';
import { CameraPoseHelper } from './camera-helper';
import { ScenePostProcessing } from './post-processing';
import { renderQuality } from './render-quality';

const preview = location.pathname.endsWith('/preview');
const token = new URLSearchParams(location.hash.slice(1)).get('token');
const renderer = new THREE.WebGLRenderer({ alpha: true, antialias: true, powerPreference: preview ? 'low-power' : 'high-performance' });
renderer.outputColorSpace = THREE.SRGBColorSpace;
renderer.toneMapping = THREE.ACESFilmicToneMapping;
document.body.append(renderer.domElement);
const cameraFade = document.createElement('div');
Object.assign(cameraFade.style, { position: 'fixed', inset: '0', background: '#000', pointerEvents: 'none', opacity: '0', zIndex: '10' });
document.body.append(cameraFade);
const scene = new THREE.Scene();
const broadcastCameraHelper = preview ? new CameraPoseHelper(scene) : null;
const editingCameraHelper = preview ? new CameraPoseHelper(scene, 0x70d9c2) : null;
const environmentRenderer = createEnvironmentRenderer(scene, renderer);
const camera = new THREE.PerspectiveCamera(45, 1, 0.05, 5000);
let postProcessing: ScenePostProcessing | null = null;
try { postProcessing = new ScenePostProcessing(renderer, scene, camera); }
catch (error) { console.error('Optional Scene3D post-processing is unavailable; direct rendering will remain active.', error); }
camera.position.set(0, 3, 10);
camera.lookAt(0, 1, 0);
const ground = new THREE.Mesh(new THREE.PlaneGeometry(200, 200), new THREE.MeshStandardMaterial({ color: 0x363940, roughness: 0.95 }));
ground.rotation.x = -Math.PI / 2;
scene.add(ground);
const pool = new ModelPool(renderer);
const weatherRenderer = new WeatherRenderer(scene, preview);
const characterRenderer = createCharacterRenderer(scene, pool, slot => current?.characters.find(value => value.slot === slot),
  effectiveCharacter, (value, successful) => { reportModelStatus(value, successful); reportEntranceReady(value); });
const characters = characterRenderer.instances;
const modelKeys = characterRenderer.modelKeys;
const failedCharacters = characterRenderer.failed;
let sceneFailed = false;
const cameraSamples: Camera[] = [];
let smoothedDofFocus: number | null = null;
let sceneGeneration = 0;
let sceneKey = '';
let customScene: { root: THREE.Group; release(): void } | null = null;
let current: State | null = null;
let offset = 0;
let socket: WebSocket | null = null;
let lastRendererStatus = '';
let snapshotReady = false;
let draftReady = false;
function canEdit(): boolean { return socket?.readyState === WebSocket.OPEN && snapshotReady && draftReady; }
let retry = 500;
let stopped = false;
const keys = new Set<string>();
let pointer: { x: number; y: number; button: number; slot?: number; start?: DraftTransform } | null = null;
const raycaster = new THREE.Raycaster();
raycaster.layers.enable(1);
camera.layers.enable(1);
// Editing helpers belong only to the private workbench viewport.
const editingGrid = new THREE.GridHelper(40, 80, 0x6e8b99, 0x46545c);
editingGrid.userData.editorHelper = true;
editingGrid.layers.set(1);
let gridSpacing = 0.5;
function setGridSpacing(distance: number): void {
  if (gridSpacing === distance) return;
  gridSpacing = distance;
  const replacement = new THREE.GridHelper(distance * 80, 80, 0x6e8b99, 0x46545c);
  editingGrid.geometry.dispose();
  editingGrid.geometry = replacement.geometry;
  if (Array.isArray(replacement.material)) for (const material of replacement.material) material.dispose();
  else replacement.material.dispose();
}
editingGrid.position.y = 0.005;
editingGrid.visible = false;
if (preview) scene.add(editingGrid);
const slotHelpers = new Map<number, THREE.Group>();
const lightHelpers = new Map<string, THREE.Group>();
const transformControls = new TransformControls(camera, renderer.domElement);
transformControls.enabled = false;
if (preview) scene.add(transformControls.getHelper());
if (preview) {
  const gizmo = transformControls.getHelper();
  gizmo.userData.editorHelper = true;
  gizmo.traverse(node => node.layers.set(1));
  transformControls.getRaycaster().layers.enable(1);
}
let selectedSlot = -1;
let selectedLightId: string | null = null;
let pendingLight: { sequence: number; position: Vec3; target: Vec3 } | null = null;
let queuedLight: { position: Vec3; target: Vec3 } | null = null;
let dragScale = 1;
transformControls.addEventListener('mouseDown', () => {
  pointer = null;
  dragScale = transformControls.object?.scale.x ?? 1;
});
transformControls.addEventListener('objectChange', () => {
  const object = transformControls.object;
  if (!editing || !object) return;
  if (cameraEditing) {
    if (!cameraTarget || !cameraDraftPose || object !== editingCameraHelper?.object) return;
    cameraDraftPose = { position: object.position.toArray(),
      lookDirection: new THREE.Vector3(0, 0, -1).applyQuaternion(object.quaternion).toArray(),
      upDirection: new THREE.Vector3(0, 1, 0).applyQuaternion(object.quaternion).toArray(),
      horizontalFov: cameraDraftPose.horizontalFov };
    queuedCameraPose = cameraDraftPose;
    flushCameraDraft();
    return;
  }
  if (selectedLightId) {
    const light = getEditableLight(selectedLightId);
    if (!(light instanceof THREE.Light)) return;
    const native = light.userData.sceneNativeLight === true;
    const position = (native ? light.position.clone() : light.getWorldPosition(new THREE.Vector3())).toArray() as Vec3;
    const target = light instanceof THREE.DirectionalLight || light instanceof THREE.SpotLight
      ? (native ? light.target.position.clone() : light.target.getWorldPosition(new THREE.Vector3())).toArray() as Vec3 : [0, 0, 0] as Vec3;
    queuedLight = { position, target };
    flushLightDraft();
    return;
  }
  if (selectedSlot < 0) return;
  if (transformControls.mode === 'scale') {
    const values = [object.scale.x, object.scale.y, object.scale.z];
    const value = values.reduce((a, b) => Math.abs(b - dragScale) > Math.abs(a - dragScale) ? b : a, dragScale);
    object.scale.setScalar(THREE.MathUtils.clamp(value, 0.001, 1000));
  }
  const value: DraftTransform = { slot: selectedSlot, position: object.position.toArray(),
    yaw: THREE.MathUtils.radToDeg(object.rotation.y), scale: object.scale.x,
    modelYawOffset: draftTransforms.get(selectedSlot)?.modelYawOffset ?? 0 };
  draftTransforms.set(selectedSlot, value);
  const instance = characters.get(selectedSlot);
  if (instance) instance.state = { ...instance.state, ...value };
  sendTransform(value);
});
function cancelGizmoDrag(): void {
  if (!transformControls.dragging) return;
  transformControls.reset();
  transformControls.pointerUp(null);
}
function slotHelper(slot: number): THREE.Group {
  let helper = slotHelpers.get(slot);
  if (helper) return helper;
  helper = new THREE.Group();
  helper.userData.slot = slot;
  helper.userData.editorHelper = true;
  helper.layers.set(1);
  const ring = new THREE.Mesh(new THREE.RingGeometry(0.48, 0.56, 32), new THREE.MeshBasicMaterial({ color: 0x70d9c2, side: THREE.DoubleSide }));
  ring.rotation.x = -Math.PI / 2;
  ring.position.y = 0.025;
  helper.add(ring);
  const placeholder = new THREE.Mesh(new THREE.SphereGeometry(0.3, 12, 8), new THREE.MeshBasicMaterial({ color: 0x70d9c2, wireframe: true }));
  placeholder.position.y = 0.9;
  helper.add(placeholder);
  helper.traverse(node => node.layers.set(1));
  scene.add(helper);
  slotHelpers.set(slot, helper);
  return helper;
}
function lightHelper(id: string): THREE.Group {
  let helper = lightHelpers.get(id);
  if (helper) return helper;
  helper = new THREE.Group(); helper.userData.lightId = id; helper.userData.editorHelper = true; helper.layers.set(1);
  const marker = new THREE.Mesh(new THREE.SphereGeometry(0.14, 12, 8), new THREE.MeshBasicMaterial({ color: 0xffd36e, depthTest: false }));
  marker.renderOrder = 1001;
  const geometry = new THREE.BufferGeometry();
  geometry.setAttribute('position', new THREE.BufferAttribute(new Float32Array(6), 3).setUsage(THREE.DynamicDrawUsage));
  const line = new THREE.Line(geometry, new THREE.LineBasicMaterial({ color: 0xffd36e, depthTest: false }));
  line.renderOrder = 1000; helper.add(marker, line); helper.traverse(node => node.layers.set(1)); helper.visible = false; scene.add(helper);
  lightHelpers.set(id, helper); return helper;
}
function getEditableLight(id: string): THREE.Light | null {
  const custom = environmentRenderer.getLight(id);
  if (custom) return custom;
  let found: THREE.Light | null = null;
  customScene?.root.traverse(node => {
    if (node instanceof THREE.Light && node.userData.sceneNativeLightId === id) found = node;
  });
  return found;
}
type EditorEnvironment = Omit<Pick<State, 'lighting' | 'rendering' | 'background' | 'weather'>, 'rendering'> & { rendering: State['rendering'] & { shadowLightLimit: number; pointShadowAllowed: boolean } };
let editorSceneVisible: boolean | null = null;
let editorEnvironment: EditorEnvironment | null = null;
function effectiveEnvironment(value: State): EditorEnvironment {
  const selected = editing && editorEnvironment ? editorEnvironment : value;
  const profile = renderQuality(preview ? value.quality.previewPreset : value.quality.outputPreset, preview, preview ? value.quality.previewCustom : value.quality.outputCustom);
  const overrides = new Map(selected.rendering.nativeLightOverrides.map(light => [light.id, light]));
  let hasNativeLights = false;
  customScene?.root.traverse(node => {
    if (!(node instanceof THREE.Light) || node.userData.sceneNativeLight !== true) return;
    const id = node.userData.sceneNativeLightId as string;
    if (overrides.get(id)?.enabled ?? node.userData.sceneOriginalVisible === true) hasNativeLights = true;
  });
  const lightingMode = selected.rendering.lightingMode === 'Auto' ? (hasNativeLights ? 'Native' : 'Custom') : selected.rendering.lightingMode;
  return { ...selected, rendering: { ...selected.rendering, lightingMode, shadowLightLimit: profile.shadowLightLimit, pointShadowAllowed: profile.pointShadowAllowed,
    shadowsEnabled: selected.rendering.shadowsEnabled && profile.shadowLightLimit > 0,
    shadowMapSize: Math.min(selected.rendering.shadowMapSize, profile.shadowMapSize),
    aoEnabled: selected.rendering.aoEnabled && profile.aoAllowed, bloomEnabled: selected.rendering.bloomEnabled && profile.bloomAllowed,
    dofEnabled: selected.rendering.dofEnabled && profile.dofAllowed } };
}
function reportRendererStatus(value: State, environment: EditorEnvironment, profile: ReturnType<typeof renderQuality>): void {
  if (!preview || socket?.readyState !== WebSocket.OPEN) return;
  const status = {
    type: 'rendererStatus', preset: value.quality.previewPreset, maxTextureSize: renderer.capabilities.maxTextureSize,
    halfFloatSupported: renderer.extensions.has('EXT_color_buffer_float'), postProcessingAvailable: postProcessing !== null,
    pixelRatio: renderer.getPixelRatio(), shadowMapSize: Math.min(environment.rendering.shadowMapSize, renderer.capabilities.maxTextureSize),
    shadowsEnabled: environment.rendering.shadowsEnabled, aoEnabled: postProcessing !== null && environment.rendering.aoEnabled,
    bloomEnabled: postProcessing !== null && environment.rendering.bloomEnabled,
    dofEnabled: postProcessing?.isDofEnabled === true && !value.background.transparent,
    profileShadowLimit: profile.shadowLightLimit, pointShadowAllowed: profile.pointShadowAllowed
  };
  const key = JSON.stringify(status);
  if (key === lastRendererStatus) return;
  lastRendererStatus = key;
  socket.send(JSON.stringify(status));
}
type CameraPose = Omit<Camera, 'sampledAt'>;
type CameraTarget = { kind: 'initial' | 'shot' | 'frame'; shotId?: string | null; frameId?: string | null; pose: CameraPose };
let cameraEditing = false;
let cameraTarget: CameraTarget | null = null;
let cameraDraftPose: CameraPose | null = null;

const shadowCenterScratch = new THREE.Vector3();
const shadowPositionScratch = new THREE.Vector3();
const shadowDirectionScratch = new THREE.Vector3();
const shadowLightWorldScratch = new THREE.Vector3();
const shadowTargetWorldScratch = new THREE.Vector3();
const shadowDeltaScratch = new THREE.Vector3();
const shadowDestinationScratch = new THREE.Vector3();
function resolveShadowCenter(rendering: State['rendering']): THREE.Vector3 {
  const center = shadowCenterScratch;
  if (rendering.shadowCenterMode === 'Manual') center.fromArray(rendering.shadowCenter);
  else center.set(0, 0, 0);
  if (rendering.shadowCenterMode !== 'Manual') {
    let count = 0;
    for (const instance of characters.values()) {
      instance.transformRoot.updateWorldMatrix(true, false);
      center.add(instance.transformRoot.getWorldPosition(shadowPositionScratch));
      count++;
    }
    if (count > 0) center.multiplyScalar(1 / count);
    else center.copy(camera.position).addScaledVector(camera.getWorldDirection(shadowDirectionScratch), rendering.shadowCoverage * 0.35);
  }
  const texel = rendering.shadowCoverage / Math.max(1, rendering.shadowMapSize);
  center.set(Math.round(center.x / texel) * texel, Math.round(center.y / texel) * texel, Math.round(center.z / texel) * texel);
  return center;
}

function centerDirectionalShadow(light: THREE.DirectionalLight, center: THREE.Vector3): void {
  light.updateWorldMatrix(true, false); light.target.updateWorldMatrix(true, false);
  light.getWorldPosition(shadowLightWorldScratch);
  light.target.getWorldPosition(shadowTargetWorldScratch);
  shadowDeltaScratch.copy(center).sub(shadowTargetWorldScratch);
  const settings = current?.rendering;
  const texel = settings ? settings.shadowCoverage / Math.max(1, settings.shadowMapSize) : 0.02;
  if (shadowDeltaScratch.lengthSq() < texel * texel * 0.25) return;
  shadowLightWorldScratch.add(shadowDeltaScratch);
  if (light.parent) light.position.copy(light.parent.worldToLocal(shadowLightWorldScratch)); else light.position.copy(shadowLightWorldScratch);
  shadowDestinationScratch.copy(center);
  if (light.target.parent) light.target.position.copy(light.target.parent.worldToLocal(shadowDestinationScratch)); else light.target.position.copy(shadowDestinationScratch);
}
let queuedCameraPose: CameraPose | null = null;
let pendingCamera: { sequence: number; pose: CameraPose } | null = null;
function targetKey(target: CameraTarget | null | undefined): string {
  return target ? `${target.kind}|${target.shotId ?? ''}|${target.frameId ?? ''}` : '';
}
function flushCameraDraft(): void {
  if (!editing || !canEdit() || !cameraTarget || !queuedCameraPose || pendingCamera) return;
  const sequence = ++clientSequence;
  pendingCamera = { sequence, pose: queuedCameraPose };
  queuedCameraPose = null;
  command({ type: 'cameraDraft', target: { kind: cameraTarget.kind, shotId: cameraTarget.shotId ?? null,
    frameId: cameraTarget.frameId ?? null }, pose: pendingCamera.pose, clientSequence: sequence, expectedRevision: draftRevision });
}
function flushLightDraft(): void {
  if (!editing || !canEdit() || !selectedLightId || !queuedLight || pendingLight) return;
  const sequence = ++clientSequence;
  pendingLight = { sequence, ...queuedLight };
  queuedLight = null;
  command({ type: 'lightTransformDraft', lightId: selectedLightId, ...pendingLight,
    clientSequence: sequence, expectedRevision: draftRevision });
}
type DraftTransform = { slot: number; position: Vec3; yaw: number; scale: number; modelYawOffset: number };
let editing = false;
let editEpoch = 0;
let draftRevision = 0;
let clientSequence = 0;
const pendingTransforms = new Map<number, { sequence: number; value: DraftTransform }>();
let draftTransforms = new Map<number, DraftTransform>();
// Apply only after the current drag and all preview edits have been acknowledged.
(window as unknown as { sceneDraftSnapshot: () => unknown }).sceneDraftSnapshot = () =>
  editing && canEdit() && pendingTransforms.size === 0 && !pendingCamera && !queuedCameraPose && !transformControls.dragging && !pointer?.start
    ? { epoch: editEpoch, revision: draftRevision, characters: [...draftTransforms.values()] } : null;
(window as unknown as { sceneObserverSnapshot: () => unknown }).sceneObserverSnapshot = () =>
  editing && canEdit() ? { epoch: editEpoch, position: camera.position.toArray(),
    lookDirection: camera.getWorldDirection(new THREE.Vector3()).toArray(), upDirection: new THREE.Vector3(0, 1, 0).applyQuaternion(camera.quaternion).toArray(),
    horizontalFov: THREE.MathUtils.radToDeg(2 * Math.atan(Math.tan(THREE.MathUtils.degToRad(camera.fov) / 2) * camera.aspect)) } : null;
type DraftAnimationClips = { slot: number; generation: number; idle: number; entrance: number };
type DraftEntranceSettings = Pick<NonNullable<Character['entrance']>, 'effect' | 'duration' | 'easing' | 'playAnimation'>;
type DraftEntranceReplay = { eventId: string; startedAt: number; targets: { slot: number; generation: number }[] };
let draftAnimations = new Map<number, DraftAnimationClips>();
let draftEntranceSettings: DraftEntranceSettings | null = null;
let draftEntranceReplay: DraftEntranceReplay | null = null;
let reportedDraftReplay: string | null = null;
function effectiveCharacter(value: Character): Character {
  if (!editing) return value;
  const transform = draftTransforms.get(value.slot);
  const proposed = draftAnimations.get(value.slot);
  const clips = proposed?.generation === value.generation ? proposed : null;
  let entrance = value.entrance;
  if (entrance && draftEntranceSettings) entrance = { ...entrance, ...draftEntranceSettings, clipIndex: clips?.entrance ?? entrance.clipIndex };
  if (draftEntranceReplay && draftEntranceSettings && draftEntranceReplay.targets.some(target => target.slot === value.slot && target.generation === value.generation))
    entrance = { ...draftEntranceSettings, eventId: draftEntranceReplay.eventId, startedAt: draftEntranceReplay.startedAt, clipIndex: clips?.entrance ?? value.entrance?.clipIndex ?? -1 };
  return { ...value, position: transform?.position ?? value.position, yaw: transform?.yaw ?? value.yaw, scale: transform?.scale ?? value.scale, animation: { ...value.animation, clipIndex: clips?.idle ?? value.animation.clipIndex }, entrance };
}
const webview = (window as unknown as { chrome?: { webview?: { addEventListener: (type: string, listener: (event: MessageEvent) => void) => void; postMessage: (value: unknown) => void } } }).chrome?.webview;
function notifyObserverInteraction(): void {
  if (editing && webview) webview.postMessage({ type: 'observerInteraction', epoch: editEpoch });
}
if (preview && webview) webview.addEventListener('message', event => {
  const observer = event.data as { type?: string; epoch?: number; camera?: Camera; previewPlayback?: boolean };
  if (observer?.type === 'sceneObserver') {
    if (editing && canEdit() && observer.epoch === editEpoch && observer.camera) {
      if (observer.previewPlayback) {
        if (pointer || keys.size || transformControls.dragging) return;
      } else { cancelGizmoDrag(); pointer = null; keys.clear(); }
      applyCamera(observer.camera);
    }
    return;
  }
  const value = event.data as { type?: string; editing?: boolean; epoch?: number; revision?: number; clientSequence?: number; characters?: DraftTransform[];
    environment?: EditorEnvironment | null; sceneVisible?: boolean | null; selectedLightId?: string | null; characterAnimations?: DraftAnimationClips[]; entranceSettings?: DraftEntranceSettings | null; entranceReplay?: DraftEntranceReplay | null; cameraEditing?: boolean; cameraTarget?: CameraTarget | null; cameraEditSequence?: number; cameraEditAccepted?: boolean;
    selectedSlot?: number; mode?: 'translate' | 'rotate' | 'scale'; space?: 'world' | 'local';
    grid?: boolean; snap?: boolean; snapDistance?: number; snapAngle?: number };
  if (value?.type !== 'sceneDraft' || typeof value.editing !== 'boolean' || !Number.isSafeInteger(value.epoch) || !Number.isSafeInteger(value.revision) || !Number.isSafeInteger(value.clientSequence) || !Array.isArray(value.characters)) return;
  // The host can deliver older buffered updates after a newer draft state.
  if (value.epoch! < editEpoch || (value.epoch === editEpoch && value.revision! < draftRevision)) return;
  // Cancel a drag if its slot's model orientation changes while BP remains live.
  // The incoming authoritative draft can then replace the stale local coordinates.
  const cameraTargetChanged = targetKey(value.cameraTarget) !== targetKey(cameraTarget) || value.cameraEditing !== cameraEditing;
  const cameraSessionChanged = value.epoch !== editEpoch || !value.editing;
  const lightSelectionChanged = value.selectedLightId !== selectedLightId;
  const lightAcknowledged = pendingLight !== null && value.clientSequence! >= pendingLight.sequence;
  if ((cameraTargetChanged || cameraSessionChanged) && cameraEditing && transformControls.dragging) cancelGizmoDrag();
  if (cameraTargetChanged || cameraSessionChanged) { pendingCamera = null; queuedCameraPose = null; }
  if (cameraSessionChanged || lightSelectionChanged) { pendingLight = null; queuedLight = null; }
  if (cameraSessionChanged) { editorSceneVisible = null; editorEnvironment = null; draftAnimations.clear(); draftEntranceSettings = null; draftEntranceReplay = null; reportedDraftReplay = null; }
  if (Array.isArray(value.characterAnimations)) draftAnimations = new Map(value.characterAnimations.map(item => [item.slot, item]));
  draftEntranceSettings = value.entranceSettings ?? null; draftEntranceReplay = value.entranceReplay ?? null;
  editorSceneVisible = typeof value.sceneVisible === 'boolean' ? value.sceneVisible : null;
  if (value.environment) editorEnvironment = value.environment;
  if (pendingCamera && Number.isSafeInteger(value.cameraEditSequence) && value.cameraEditSequence! >= pendingCamera.sequence) {
    if (!value.cameraEditAccepted) queuedCameraPose = null;
    pendingCamera = null;
  }
  if (lightAcknowledged) pendingLight = null;
  const dragSlot = transformControls.dragging && !cameraEditing ? selectedSlot : pointer?.start?.slot;
  const oldOffset = dragSlot === undefined ? undefined : draftTransforms.get(dragSlot)?.modelYawOffset;
  const newOffset = value.characters.find(item => item.slot === dragSlot)?.modelYawOffset;
  const modelChanged = dragSlot !== undefined && oldOffset !== undefined && newOffset !== oldOffset;
  // A drag belongs to the session in which it started. Never let a subsequent
  // pointer move write a discarded draft into the live scene.
  if (value.epoch !== editEpoch) { pendingTransforms.clear(); clientSequence = 0; }
  if (value.epoch !== editEpoch || modelChanged) pointer = null;
  if (modelChanged && dragSlot !== undefined) pendingTransforms.delete(dragSlot);
  if ((!value.editing || (!cameraEditing && value.selectedSlot !== selectedSlot) || lightSelectionChanged || value.epoch !== editEpoch || modelChanged) && transformControls.dragging) cancelGizmoDrag();
  editing = value.editing;
  cameraEditing = value.cameraEditing === true;
  cameraTarget = value.cameraTarget ?? null;
  if (!pendingCamera && !queuedCameraPose) cameraDraftPose = cameraTarget?.pose ?? null;
  draftReady = true;
  editingGrid.visible = editing && value.grid !== false;
  transformControls.enabled = editing && canEdit();
  if (!editing) for (const helper of slotHelpers.values()) helper.visible = false;
  editEpoch = value.epoch!;
  draftRevision = value.revision!;
  clientSequence = Math.max(clientSequence, value.clientSequence!);
  if (lightAcknowledged) flushLightDraft();
  for (const [slot, pending] of pendingTransforms) if (pending.sequence <= value.clientSequence!) pendingTransforms.delete(slot);
  const draggingSlot = transformControls.dragging ? selectedSlot : pointer?.start?.slot;
  const previousDraft = draggingSlot === undefined ? undefined : draftTransforms.get(draggingSlot);
  draftTransforms = new Map(value.characters.map(item => [item.slot, item]));
  if (draggingSlot !== undefined && previousDraft) draftTransforms.set(draggingSlot, previousDraft);
  for (const [slot, pending] of pendingTransforms) draftTransforms.set(slot, pending.value);
  selectedSlot = Number.isInteger(value.selectedSlot) ? value.selectedSlot! : -1;
  selectedLightId = value.selectedLightId ?? null;
  const mode = value.mode === 'rotate' || value.mode === 'scale' ? value.mode : 'translate';
  transformControls.setMode(mode);
  transformControls.setSpace(value.space === 'local' ? 'local' : 'world');
  transformControls.showX = cameraEditing || mode !== 'rotate';
  transformControls.showY = true;
  transformControls.showZ = cameraEditing || mode !== 'rotate';
  const distance = Number.isFinite(value.snapDistance) && value.snapDistance! > 0 ? value.snapDistance! : 0.5;
  setGridSpacing(distance);
  transformControls.setTranslationSnap(value.snap ? distance : null);
  transformControls.setRotationSnap(value.snap && value.snapAngle ? THREE.MathUtils.degToRad(value.snapAngle) : null);
  if (editing && cameraEditing && cameraDraftPose && editingCameraHelper) {
    editingCameraHelper.update(cameraDraftPose, camera.aspect, true);
    if (transformControls.object !== editingCameraHelper.object) transformControls.attach(editingCameraHelper.object);
  } else if (editing && !cameraEditing && selectedLightId) {
    const light = getEditableLight(selectedLightId);
    if (light && transformControls.object !== light) transformControls.attach(light);
    else if (!light) transformControls.detach();
  } else if (editing && !cameraEditing && selectedSlot >= 0 && selectedSlot <= 4) {
    const helper = slotHelper(selectedSlot);
    if (transformControls.object !== helper) transformControls.attach(helper);
  } else transformControls.detach();
  if (current) { environmentRenderer.apply(effectiveEnvironment(current)); for (const character of current.characters) void characterRenderer.update(effectiveCharacter(character)); }
  reportDraftEntranceReady();
  flushCameraDraft();
});
function command(value: object): void {
  if (preview && token && canEdit()) socket!.send(JSON.stringify({ ...value, editEpoch }));
}
function sendTransform(value: DraftTransform): void {
  if (editing && canEdit()) {
    const sequence = ++clientSequence;
    pendingTransforms.set(value.slot, { sequence, value });
    command({ type: 'transform', ...value, clientSequence: sequence });
  } else command({ type: 'transform', ...value });
}
function sendCamera(): void {
  if (editing) return;
  const direction = camera.getWorldDirection(new THREE.Vector3());
  command({ type: 'camera', position: camera.position.toArray(), lookDirection: direction.toArray(),
    upDirection: camera.up.toArray(), horizontalFov: current?.camera.horizontalFov ?? 45 });
}
if (preview && token) {
  renderer.domElement.tabIndex = 0;
  renderer.domElement.addEventListener('contextmenu', event => event.preventDefault());
  renderer.domElement.addEventListener('pointerdown', event => {
    notifyObserverInteraction();
    renderer.domElement.focus();
    if (!canEdit() || transformControls.dragging) return;
    renderer.domElement.setPointerCapture(event.pointerId);
    raycaster.setFromCamera(new THREE.Vector2(event.clientX / innerWidth * 2 - 1, 1 - event.clientY / innerHeight * 2), camera);
    let node: THREE.Object3D | null = raycaster.intersectObjects([...characters.values()].map(value => value.lease.root).concat(editing ? [...slotHelpers.values()] : []), true)[0]?.object ?? null;
    while (node && node.userData.slot === undefined) node = node.parent;
    const slot = node?.userData.slot as number | undefined;
    if (slot !== undefined) command({ type: 'select', slot });
    const dragged = !cameraEditing && event.shiftKey && slot !== undefined ? current?.characters.find(value => value.slot === slot) : undefined;
    const start = editing && dragged ? effectiveCharacter(dragged) : undefined;
    pointer = { x: event.clientX, y: event.clientY, button: event.button, slot: !cameraEditing && event.shiftKey ? slot : undefined,
      start: start ? { slot: start.slot, position: [...start.position], yaw: start.yaw, scale: start.scale,
        modelYawOffset: draftTransforms.get(start.slot)?.modelYawOffset ?? 0 } : undefined };
  });
  renderer.domElement.addEventListener('pointermove', event => {
    if (transformControls.dragging || !pointer || !current) return;
    const dx = event.clientX - pointer.x, dy = event.clientY - pointer.y;
    pointer.x = event.clientX; pointer.y = event.clientY;
    if (pointer.slot !== undefined) {
      const original = current.characters.find(value => value.slot === pointer!.slot);
      const character = original && effectiveCharacter(original);
      if (!character) return;
      raycaster.setFromCamera(new THREE.Vector2(event.clientX / innerWidth * 2 - 1, 1 - event.clientY / innerHeight * 2), camera);
      const hit = raycaster.ray.intersectPlane(new THREE.Plane(new THREE.Vector3(0, 1, 0), -character.position[1]), new THREE.Vector3());
      if (hit) {
        const transform: DraftTransform = { slot: character.slot, position: hit.toArray(), yaw: character.yaw, scale: character.scale,
          modelYawOffset: draftTransforms.get(character.slot)?.modelYawOffset ?? 0 };
        if (editing) {
          draftTransforms.set(character.slot, transform);
          const instance = characters.get(character.slot);
          if (instance) instance.state = { ...instance.state, ...transform };
        }
        sendTransform(transform);
      }
    } else {
      if (pointer.button === 0) {
        const angles = new THREE.Euler().setFromQuaternion(camera.quaternion, 'YXZ');
        angles.y -= dx * 0.004; angles.x = THREE.MathUtils.clamp(angles.x - dy * 0.004, -1.55, 1.55);
        camera.quaternion.setFromEuler(angles);
      } else {
        camera.position.addScaledVector(new THREE.Vector3(1, 0, 0).applyQuaternion(camera.quaternion), -dx * 0.01);
        camera.position.addScaledVector(new THREE.Vector3(0, 1, 0).applyQuaternion(camera.quaternion), dy * 0.01);
      }
      sendCamera();
    }
  });
  const releasePointer = () => { pointer = null; };
  const cancelPointer = () => {
    const start = pointer?.start;
    if (editing && start) {
      draftTransforms.set(start.slot, start);
      const instance = characters.get(start.slot);
      if (instance) instance.state = { ...instance.state, ...start };
      sendTransform(start);
    }
    pointer = null;
  };
  renderer.domElement.addEventListener('pointerup', releasePointer);
  renderer.domElement.addEventListener('pointercancel', () => { cancelGizmoDrag(); cancelPointer(); });
  renderer.domElement.addEventListener('lostpointercapture', () => { cancelGizmoDrag(); cancelPointer(); });
  renderer.domElement.addEventListener('wheel', event => {
    notifyObserverInteraction();
    event.preventDefault(); if (!canEdit()) return; camera.position.addScaledVector(camera.getWorldDirection(new THREE.Vector3()), -event.deltaY * 0.005); sendCamera();
  }, { passive: false });
  renderer.domElement.addEventListener('keydown', event => {
    if (['KeyW', 'KeyA', 'KeyS', 'KeyD', 'KeyQ', 'KeyE'].includes(event.code)) notifyObserverInteraction();
    if (event.code === 'Escape' && (transformControls.dragging || pointer?.start)) {
      cancelGizmoDrag(); cancelPointer(); event.preventDefault(); return;
    }
    if (canEdit() && ['KeyW', 'KeyA', 'KeyS', 'KeyD', 'KeyQ', 'KeyE', 'ShiftLeft', 'ShiftRight'].includes(event.code)) { keys.add(event.code); event.preventDefault(); }
  });
  renderer.domElement.addEventListener('keyup', event => keys.delete(event.code));
  renderer.domElement.addEventListener('blur', () => { cancelGizmoDrag(); cancelPointer(); keys.clear(); });
}

// This reports resource readiness only. Output clients cannot issue business or editing commands.
const readyEntrances = new Set<string>();
function reportEntranceReady(value: Character): void {
  const authority = current?.characters.find(character => character.slot === value.slot);
  if (!authority) return; value = authority;
  const id = value.entrance?.eventId;
  if (!id || value.entrance!.startedAt !== 0 || socket?.readyState !== WebSocket.OPEN) return;
  const key = `${value.slot}:${id}`;
  if (readyEntrances.has(key)) return;
  // Events are replaced in the authority state; retain only the five currently acknowledged slots.
  for (const previous of readyEntrances) if (previous.startsWith(`${value.slot}:`)) readyEntrances.delete(previous);
  readyEntrances.add(key);
  socket.send(JSON.stringify({ type: 'modelReady', slot: value.slot, eventId: id }));
}

function reportDraftEntranceReady(): void {
  const replay = draftEntranceReplay;
  if (!editing || !replay || replay.startedAt !== 0 || reportedDraftReplay === replay.eventId || !webview || !canEdit()) return;
  const pending = replay.targets.filter(target => current?.characters.some(character => character.slot === target.slot && character.generation === target.generation && character.model));
  if (pending.some(target => {
    const authority = current!.characters.find(character => character.slot === target.slot)!;
    return modelKeys.get(target.slot) !== JSON.stringify(authority.model) || !characters.has(target.slot) && !failedCharacters.has(target.slot);
  })) return;
  reportedDraftReplay = replay.eventId;
  webview.postMessage({ type: 'draftEntranceReady', epoch: editEpoch, eventId: replay.eventId });
}
const reportedModels = new Map<number, string>();
function reportModelStatus(value: Character, successful: boolean): void {
  reportDraftEntranceReady();
  const authority = current?.characters.find(character => character.slot === value.slot);
  if (!authority) return; value = authority;
  if (socket?.readyState !== WebSocket.OPEN) return;
  const key = JSON.stringify([value.generation, value.model, successful]);
  if (reportedModels.get(value.slot) === key) return;
  reportedModels.set(value.slot, key);
  socket.send(JSON.stringify({ type: 'modelStatus', slot: value.slot, generation: value.generation, successful }));
}

async function updateScene(value: State['scene']): Promise<void> {
  const key = JSON.stringify(value);
  if (key === sceneKey) return;
  sceneKey = key;
  const generation = ++sceneGeneration;
  sceneFailed = false;
  customScene?.release(); customScene = null;
  ground.visible = value === null;
  if (!value) { if (current) environmentRenderer.apply(effectiveEnvironment(current)); return; }
  try {
    const lease = await pool.acquire(value);
    if (stopped || generation !== sceneGeneration) { lease.release(); return; }
    const root = new THREE.Group();
    root.add(lease.root);
    ground.receiveShadow = current?.rendering.shadowsEnabled === true;
    root.traverse(node => {
      if (node instanceof THREE.Light) {
        node.userData.sceneNativeLight = true;
        node.userData.sceneOriginalVisible = node.visible;
        node.userData.sceneOriginalCastShadow = node.castShadow;
        const id = stableNativeLightId(root, node);
        node.userData.sceneNativeLightId = id;
        node.userData.sceneOriginalNativeLight = nativeLightSpec(node, id);
      }
      if (node instanceof THREE.Mesh) {
        node.castShadow = current?.rendering.shadowsEnabled === true && !(node.material instanceof THREE.Material && node.material.transparent);
        node.receiveShadow = current?.rendering.shadowsEnabled === true;
      }
    });
    const anchorNames = new Set(['_SURVIVOR_1', '_SURVIVOR_2', '_SURVIVOR_3', '_SURVIVOR_4', '_HUNTER', '_CAMERA_TARGET', '_CAMERA_INITIAL']);
    const anchors: Record<string, { position: number[]; quaternion: number[]; scale: number[] }> = {};
    root.updateMatrixWorld(true);
    root.traverse(node => {
      if (!anchorNames.has(node.name)) return;
      const position = new THREE.Vector3(); const quaternion = new THREE.Quaternion(); const scale = new THREE.Vector3();
      node.getWorldPosition(position); node.getWorldQuaternion(quaternion); node.getWorldScale(scale);
      anchors[node.name] = { position: position.toArray(), quaternion: quaternion.toArray(), scale: scale.toArray() };
      node.visible = false;
    });
    root.userData.sceneAnchors = anchors;
    if (preview && socket?.readyState === WebSocket.OPEN && Object.keys(anchors).length > 0)
      socket.send(JSON.stringify({ type: 'sceneAnchors', revision: value.revision, anchors }));
    customScene = { root, release: () => { root.removeFromParent(); lease.release(); } };
    scene.add(root);
    if (current) {
      environmentRenderer.apply(effectiveEnvironment(current));
      applyNativeLightSettings(current.rendering);
      if (preview && socket?.readyState === WebSocket.OPEN)
        socket.send(JSON.stringify({ type: 'nativeLights', sceneRevision: value.revision, lights: collectNativeLights(root) }));
    }
  } catch (error) { if (generation === sceneGeneration) sceneFailed = true; console.error('Scene load failed', error); }
}

function stableNativeLightId(root: THREE.Object3D, light: THREE.Light): string {
  const parts: string[] = [];
  for (let node: THREE.Object3D | null = light; node && node !== root; node = node.parent)
    parts.push(`${node.parent?.children.indexOf(node) ?? 0}:${node.type}:${node.name}`);
  const path = parts.reverse().join('/');
  let first = 0x811c9dc5, second = 0x9e3779b9;
  for (let index = 0; index < path.length; index++) {
    const code = path.charCodeAt(index);
    first = Math.imul(first ^ code, 0x01000193);
    second = Math.imul(second ^ (code + index), 0x85ebca6b);
  }
  return `native-${first.toString(16).padStart(8, '0')}${second.toString(16).padStart(8, '0')}`;
}

function nativeLightSpec(light: THREE.Light, id: string): State['rendering']['nativeLights'][number] {
  const type = light instanceof THREE.HemisphereLight ? 'Hemisphere' : light instanceof THREE.DirectionalLight ? 'Directional' :
    light instanceof THREE.SpotLight ? 'Spot' : light instanceof THREE.PointLight ? 'Point' : 'Ambient';
  return {
    id, name: light.name || type, type, enabled: light.visible, color: `#${light.color.getHexString()}`,
    groundColor: light instanceof THREE.HemisphereLight ? `#${light.groundColor.getHexString()}` : '#444444', intensity: light.intensity,
    position: light.position.toArray() as Vec3,
    target: light instanceof THREE.DirectionalLight || light instanceof THREE.SpotLight ? light.target.position.toArray() as Vec3 : [0, 0, 0],
    distance: light instanceof THREE.PointLight || light instanceof THREE.SpotLight ? light.distance : 0,
    decay: light instanceof THREE.PointLight || light instanceof THREE.SpotLight ? light.decay : 2,
    angle: light instanceof THREE.SpotLight ? THREE.MathUtils.radToDeg(light.angle) : 0,
    penumbra: light instanceof THREE.SpotLight ? light.penumbra : 0, castShadow: light.castShadow
  };
}

function collectNativeLights(root: THREE.Object3D): State['rendering']['nativeLights'] {
  const lights: State['rendering']['nativeLights'] = [];
  root.traverse(node => {
    if (!(node instanceof THREE.Light) || node.userData.sceneNativeLight !== true) return;
    lights.push(node.userData.sceneOriginalNativeLight as State['rendering']['nativeLights'][number]);
  });
  return lights;
}

function applyNativeLightSettings(rendering: State['rendering']): void {
  if (!customScene) return;
  const overrides = new Map(rendering.nativeLightOverrides.map(light => [light.id, light]));
  customScene.root.traverse(node => {
    if (!(node instanceof THREE.Light) || node.userData.sceneNativeLight !== true) return;
    const original = node.userData.sceneOriginalNativeLight as State['rendering']['nativeLights'][number];
    const selected = overrides.get(original.id) ?? original;
    node.visible = rendering.lightingMode !== 'Custom' && selected.enabled;
    node.color.set(selected.color); node.intensity = selected.intensity;
    if (node instanceof THREE.HemisphereLight) node.groundColor.set(selected.groundColor);
    node.position.fromArray(selected.position);
    if (node instanceof THREE.PointLight || node instanceof THREE.SpotLight) { node.distance = selected.distance; node.decay = selected.decay; }
    if (node instanceof THREE.SpotLight) { node.angle = THREE.MathUtils.degToRad(selected.angle); node.penumbra = selected.penumbra; node.target.position.fromArray(selected.target); }
    if (node instanceof THREE.DirectionalLight) node.target.position.fromArray(selected.target);
  });
}

function applyCamera(value: Camera): void {
  camera.position.fromArray(value.position);
  camera.up.fromArray(value.upDirection);
  camera.lookAt(new THREE.Vector3().fromArray(value.position).add(new THREE.Vector3().fromArray(value.lookDirection)));
  // WPF PerspectiveCamera.FieldOfView is horizontal; Three.js expects vertical FOV.
  camera.fov = THREE.MathUtils.radToDeg(2 * Math.atan(Math.tan(THREE.MathUtils.degToRad(value.horizontalFov) / 2) / camera.aspect));
  camera.updateProjectionMatrix();
}

function sampleCamera(now: number): Camera | null {
  if (!current) return null;
  // 同一 UTC 基准延迟两个状态帧插值，预览和 OBS 按各自帧率平滑采样。
  const at = now - 66;
  while (cameraSamples.length > 2 && cameraSamples[1].sampledAt <= at) cameraSamples.shift();
  const first = cameraSamples[0], second = cameraSamples[1];
  if (!first || !second || preview && (pointer !== null || keys.size > 0)) return current.camera;
  const t = THREE.MathUtils.clamp((at - first.sampledAt) / Math.max(1, second.sampledAt - first.sampledAt), 0, 1);
  const mix = (a: number[], b: number[]): [number, number, number] => [
    THREE.MathUtils.lerp(a[0], b[0], t), THREE.MathUtils.lerp(a[1], b[1], t), THREE.MathUtils.lerp(a[2], b[2], t)
  ];
  const q1 = new THREE.Quaternion().setFromRotationMatrix(new THREE.Matrix4().lookAt(new THREE.Vector3(), new THREE.Vector3().fromArray(first.lookDirection), new THREE.Vector3().fromArray(first.upDirection)));
  const q2 = new THREE.Quaternion().setFromRotationMatrix(new THREE.Matrix4().lookAt(new THREE.Vector3(), new THREE.Vector3().fromArray(second.lookDirection), new THREE.Vector3().fromArray(second.upDirection)));
  q1.slerp(q2, t);
  return { sampledAt: at, position: mix(first.position, second.position),
    lookDirection: new THREE.Vector3(0, 0, -1).applyQuaternion(q1).toArray(),
    upDirection: new THREE.Vector3(0, 1, 0).applyQuaternion(q1).toArray(),
    horizontalFov: THREE.MathUtils.lerp(first.horizontalFov, second.horizontalFov, t),
    shotDofMode: current.camera.shotDofMode, shotTarget: current.camera.shotTarget, shotFocusPoint: current.camera.shotFocusPoint };
}

function applyState(value: State): void {
  if (value.cameraCut !== current?.cameraCut) cameraSamples.length = 0;
  current = value;
  if (cameraSamples.at(-1)?.sampledAt !== value.camera.sampledAt) {
    cameraSamples.push(value.camera);
    if (cameraSamples.length > 8) cameraSamples.shift();
  }
  if (!editing && (!preview || (!pointer && keys.size === 0))) applyCamera(value.camera);
  const environment = effectiveEnvironment(value);
  environmentRenderer.apply(environment);
  const profile = renderQuality(preview ? value.quality.previewPreset : value.quality.outputPreset, preview, preview ? value.quality.previewCustom : value.quality.outputCustom);
  const shotDofOverride = value.camera.shotDofMode === 'Off' ? false
    : value.camera.shotDofMode === 'Auto' || value.camera.shotDofMode === 'Manual' ? true : undefined;
  postProcessing?.configure(environment.rendering, value.background.transparent, profile, editing && preview ? false : shotDofOverride);
  reportRendererStatus(value, environment, profile);
  applyNativeLightSettings(environment.rendering);
  const shadowCenter = resolveShadowCenter(environment.rendering);
  for (const spec of environment.rendering.lights) {
    if (!spec.enabled || !spec.castShadow || spec.type !== 'Directional') continue;
    const light = environmentRenderer.getLight(spec.id);
    if (light instanceof THREE.DirectionalLight && light.castShadow) centerDirectionalShadow(light, shadowCenter);
  }
  if (customScene) {
    const nativeLights: THREE.Light[] = [];
    customScene.root.traverse(node => { if (node instanceof THREE.Light && node.userData.sceneNativeLight === true && node.visible) nativeLights.push(node); });
    const shadowCandidates = nativeLights.filter(light => light instanceof THREE.DirectionalLight || light instanceof THREE.SpotLight ||
      light instanceof THREE.PointLight && environment.rendering.pointShadowAllowed);
    const nativeOverrides = new Map(environment.rendering.nativeLightOverrides.map(light => [light.id, light]));
    const customShadowCount = environment.rendering.lights.filter(light => light.enabled && light.castShadow).length;
    const nativeShadowLimit = Math.max(0, environment.rendering.shadowLightLimit - customShadowCount);
    const authored = shadowCandidates.find(light => nativeOverrides.get(light.userData.sceneNativeLightId)?.castShadow === true ||
      light.userData.sceneOriginalCastShadow === true);
    const primary = nativeShadowLimit > 0 ? authored ?? shadowCandidates[0] : undefined;
    for (const light of nativeLights) {
      const shadowed = light === primary && environment.rendering.shadowsEnabled;
      light.castShadow = shadowed;
      if (shadowed && (light instanceof THREE.DirectionalLight || light instanceof THREE.SpotLight || light instanceof THREE.PointLight)) {
        if (light instanceof THREE.DirectionalLight) centerDirectionalShadow(light, shadowCenter);
        const size = Math.min(environment.rendering.shadowMapSize, renderer.capabilities.maxTextureSize);
        light.shadow.mapSize.set(size, size); light.shadow.bias = environment.rendering.shadowBias;
        light.shadow.normalBias = environment.rendering.shadowNormalBias; light.shadow.radius = environment.rendering.shadowRadius;
        light.shadow.intensity = environment.rendering.shadowIntensity;
        light.shadow.camera.near = environment.rendering.shadowNear; light.shadow.camera.far = environment.rendering.shadowFar;
        if (light instanceof THREE.DirectionalLight) {
          light.shadow.camera.left = -environment.rendering.shadowCoverage / 2; light.shadow.camera.right = environment.rendering.shadowCoverage / 2;
          light.shadow.camera.top = environment.rendering.shadowCoverage / 2; light.shadow.camera.bottom = -environment.rendering.shadowCoverage / 2;
          light.shadow.camera.updateProjectionMatrix();
        }
      }
    }
  }
  void updateScene(value.scene);
  characterRenderer.retainSlots(new Set(value.characters.map(item => item.slot)));
  for (const character of value.characters) void characterRenderer.update(effectiveCharacter(character));
}

function connect(): void {
  if (stopped) return;
  const url = new URL('/ws', location.origin); url.protocol = 'ws:';
  if (preview && token) url.searchParams.set('token', token);
  const connection = new WebSocket(url);
  socket = connection; readyEntrances.clear(); reportedModels.clear(); reportedDraftReplay = null;
  snapshotReady = false; draftReady = !preview || !webview;
  let revision = 0;
  let receivedSnapshot = false;
  connection.onopen = () => {
    if (socket !== connection) return;
    retry = 500; cameraSamples.length = 0; environmentRenderer.resetFailures();
    if (preview) webview?.postMessage({ type: 'requestSceneDraft' });
    characterRenderer.retryFailed();
    if (sceneFailed) { sceneKey = ''; sceneFailed = false; }
  };
  connection.onmessage = event => {
    if (socket !== connection) return;
    try {
      const message = JSON.parse(event.data) as Omit<Snapshot, 'type'> & { type: 'snapshot' | 'update' };
      if (!['snapshot', 'update'].includes(message.type) || message.protocolVersion !== 1 || !message.state ||
          !Number.isSafeInteger(message.revision) || message.revision <= revision || !Number.isFinite(message.serverTime) ||
          (message.type === 'update' && !receivedSnapshot)) return;
      revision = message.revision;
      offset = message.serverTime - Date.now();
      if (message.type === 'snapshot') { receivedSnapshot = true; snapshotReady = true; applyState(message.state); transformControls.enabled = editing && canEdit(); }
      else if (current) applyState({ ...current, ...message.state });
    } catch (error) { console.error('Invalid Scene3D state', error); }
  };
  connection.onclose = () => {
    if (!stopped && socket === connection) {
      cancelGizmoDrag(); pointer = null; keys.clear(); pendingTransforms.clear(); pendingCamera = null; queuedCameraPose = null; pendingLight = null; queuedLight = null; snapshotReady = false; draftReady = false; transformControls.enabled = false;
      setTimeout(connect, retry); retry = Math.min(retry * 2, 10000);
    }
  };
}

let lastFrame = 0;
let contextLost = false;
const shadowConfiguredCharacters = new WeakMap<THREE.Object3D, boolean>();
function frame(time: number): void {
  if (stopped) return;
  requestAnimationFrame(frame);
  const quality = current?.quality;
  const fps = Math.max(1, Math.min(120, (preview ? quality?.previewFps : quality?.outputFps) ?? (preview ? 30 : 60)));
  if (contextLost || (preview && document.hidden) || time - lastFrame < 1000 / fps) return;
  const delta = Math.min(0.1, (time - lastFrame) / 1000);
  lastFrame = time;
  const profile = renderQuality(preview ? quality?.previewPreset ?? 'Custom' : quality?.outputPreset ?? 'Custom', preview,
    preview ? quality?.previewCustom : quality?.outputCustom);
  const ratio = Math.min(devicePixelRatio, (preview ? quality?.previewPixelRatio : quality?.outputPixelRatio) ?? (preview ? 1 : 2), profile.pixelRatio);
  const pixelRatio = Math.max(0.25, Math.min(ratio, 2));
  if (renderer.getPixelRatio() !== pixelRatio) renderer.setPixelRatio(pixelRatio);
  if (renderer.domElement.clientWidth !== innerWidth || renderer.domElement.clientHeight !== innerHeight) renderer.setSize(innerWidth, innerHeight);
  postProcessing?.resize(innerWidth, innerHeight, pixelRatio, profile.postProcessingScale);
  camera.aspect = innerWidth / Math.max(1, innerHeight);
  const sampledCamera = sampleCamera(Date.now() + offset);
  if (sampledCamera && !editing && (!preview || (!pointer && keys.size === 0))) applyCamera(sampledCamera);
  if (keys.size && preview) {
    const forward = camera.getWorldDirection(new THREE.Vector3()); forward.y = 0; forward.normalize();
    const right = new THREE.Vector3().crossVectors(forward, camera.up).normalize();
    const move = new THREE.Vector3();
    if (keys.has('KeyW')) move.add(forward); if (keys.has('KeyS')) move.sub(forward);
    if (keys.has('KeyD')) move.add(right); if (keys.has('KeyA')) move.sub(right);
    if (keys.has('KeyE')) move.y++; if (keys.has('KeyQ')) move.y--;
    if (move.lengthSq()) { camera.position.addScaledVector(move.normalize(), delta * (current?.interaction.movementSpeed ?? 3) * (keys.has('ShiftLeft') || keys.has('ShiftRight') ? 3 : 1)); sendCamera(); }
  }
  const now = Date.now() + offset;
  let frameEnvironment: EditorEnvironment | null = null;
  if (current) {
    const environment = effectiveEnvironment(current);
    frameEnvironment = environment;
    reportRendererStatus(current, environment, profile);
    const weatherQuality = Math.min(1, pixelRatio / (preview ? 1 : 2)) * Math.min(1, fps / (preview ? 30 : 60));
    environmentRenderer.update(environment, weatherRenderer.update(environment.weather, now, weatherQuality));
  }
  const nativeOverrides = new Map((current?.rendering.nativeLightOverrides ?? []).map(light => [light.id, light]));
  const lightSpecs = [...(current?.rendering.lights ?? []), ...(current?.rendering.nativeLights ?? []).map(light => nativeOverrides.get(light.id) ?? light)];
  const configuredLightIds = new Set(lightSpecs.map(light => light.id));
  for (const [id, helper] of lightHelpers) if (!configuredLightIds.has(id)) {
    scene.remove(helper);
    helper.traverse(node => { if (node instanceof THREE.Mesh || node instanceof THREE.Line) { node.geometry.dispose(); (node.material as THREE.Material).dispose(); } });
    lightHelpers.delete(id);
  }
  if (preview) for (const spec of lightSpecs) {
    const light = getEditableLight(spec.id);
    const helper = lightHelper(spec.id);
    helper.visible = editing && spec.enabled && light !== null;
    if (!light || !helper.visible) continue;
    const position = light.getWorldPosition(new THREE.Vector3());
    const target = light instanceof THREE.DirectionalLight || light instanceof THREE.SpotLight
      ? light.target.getWorldPosition(new THREE.Vector3()) : position.clone();
    helper.position.copy(position);
    const marker = helper.children[0] as THREE.Mesh<THREE.SphereGeometry, THREE.MeshBasicMaterial>;
    marker.material.color.set(spec.color);
    const line = helper.children[1] as THREE.Line<THREE.BufferGeometry, THREE.LineBasicMaterial>;
    const points = line.geometry.attributes.position as THREE.BufferAttribute;
    points.setXYZ(0, 0, 0, 0); points.setXYZ(1, target.x - position.x, target.y - position.y, target.z - position.z); points.needsUpdate = true;
    line.geometry.computeBoundingSphere();
  }
  const sceneVisible = editing && editorSceneVisible !== null ? editorSceneVisible : current?.sceneVisible === true;
  ground.visible = current?.scene === null && !current.sceneUnavailable && sceneVisible;
  if (customScene) {
    customScene.root.visible = sceneVisible;
    customScene.root.position.fromArray(current?.sceneTransform.position ?? [0, 0, 0]);
    const rotation = current?.sceneTransform.rotation ?? [0, 0, 0];
    customScene.root.rotation.set(THREE.MathUtils.degToRad(rotation[0]), THREE.MathUtils.degToRad(rotation[1]), THREE.MathUtils.degToRad(rotation[2]));
    customScene.root.scale.setScalar(current?.sceneTransform.scale ?? 1);
  }
  if (preview && current) for (const original of current.characters) {
    const value = effectiveCharacter(original);
    const helper = slotHelper(value.slot);
    helper.visible = editing;
    if (!(transformControls.dragging && selectedSlot === value.slot)) {
      helper.position.fromArray(value.position);
      helper.rotation.set(0, THREE.MathUtils.degToRad(value.yaw), 0);
      helper.scale.setScalar(value.scale);
    }
    (helper.children[0] as THREE.Mesh<THREE.BufferGeometry, THREE.MeshBasicMaterial>).material.color.setHex(value.slot === selectedSlot ? 0xffd36e : 0x70d9c2);
    helper.children[1].visible = !characters.has(value.slot);
  }
  characterRenderer.render(now);
  if (frameEnvironment?.rendering.shadowsEnabled) {
    const center = resolveShadowCenter(frameEnvironment.rendering);
    for (const spec of frameEnvironment.rendering.lights) {
      if (spec.type !== 'Directional' || !spec.enabled || !spec.castShadow) continue;
      const light = environmentRenderer.getLight(spec.id);
      if (light instanceof THREE.DirectionalLight && light.castShadow) centerDirectionalShadow(light, center);
    }
    customScene?.root.traverse(node => {
      if (node instanceof THREE.DirectionalLight && node.userData.sceneNativeLight === true && node.castShadow)
        centerDirectionalShadow(node, center);
    });
  }
  const rendering = frameEnvironment?.rendering ?? current?.rendering;
  const shotDof = current?.camera.shotDofMode;
  const shotOverrides = shotDof != null && shotDof !== 'Inherit';
  const dofEnabled = (shotOverrides && (shotDof === 'Auto' || shotDof === 'Manual') || !!rendering?.dofEnabled && shotDof !== 'Off')
    && !current?.background.transparent && !(editing && preview);
  let focusMode = rendering?.dofFocusMode ?? 'Manual';
  if (rendering?.dofAutoFocus && focusMode === 'Manual') focusMode = 'Slot';
  if (shotOverrides && shotDof === 'Manual') focusMode = 'Manual';
  if (shotOverrides && shotDof === 'Auto') focusMode = current?.camera.shotTarget ? 'ShotTarget' : (focusMode === 'Manual' ? 'Slot' : focusMode);
  if (dofEnabled && focusMode !== 'Manual') {
    let target: THREE.Vector3 | null = null;
    const slotTarget = (slot: number): THREE.Vector3 | null => {
      const focused = characters.get(slot);
      if (!focused) return null;
      focused.lease.root.updateWorldMatrix(true, false);
      return focused.lease.root.getWorldPosition(new THREE.Vector3()).add(new THREE.Vector3(0, 1, 0));
    };
    const cameraTarget = current?.camera.shotTarget;
    if (focusMode === 'ShotTarget' && cameraTarget) {
      if (cameraTarget === 'Point') target = new THREE.Vector3().fromArray(current?.camera.shotFocusPoint ?? [0, 0, 0]);
      else if (cameraTarget === 'Survivors' || cameraTarget === 'Lineup') {
        const slots = cameraTarget === 'Survivors' ? [0, 1, 2, 3] : [0, 1, 2, 3, 4];
        const points = slots.map(slotTarget).filter((point): point is THREE.Vector3 => point !== null);
        if (points.length) target = points.reduce((sum, point) => sum.add(point), new THREE.Vector3()).multiplyScalar(1 / points.length);
      } else target = slotTarget(({ Survivor1: 0, Survivor2: 1, Survivor3: 2, Survivor4: 3, Hunter: 4 } as const)[cameraTarget]);
    } else if (focusMode === 'ShotTarget' && current?.camera.shotFocusPoint) {
      target = new THREE.Vector3().fromArray(current.camera.shotFocusPoint);
    } else if (focusMode === 'Survivors' || focusMode === 'Lineup') {
      const points = (focusMode === 'Survivors' ? [0, 1, 2, 3] : [0, 1, 2, 3, 4]).map(slotTarget).filter((point): point is THREE.Vector3 => point !== null);
      if (points.length) target = points.reduce((sum, point) => sum.add(point), new THREE.Vector3()).multiplyScalar(1 / points.length);
    } else if (focusMode === 'Slot') target = slotTarget(rendering?.dofFocusSlot ?? 0);
    else if (focusMode === 'CustomPoint') target = new THREE.Vector3().fromArray(rendering?.dofFocusPoint ?? [0, 1, 0]);
    if (target) {
      camera.updateMatrixWorld(true);
      target.applyMatrix4(camera.matrixWorldInverse);
      const nextFocus = Math.max(0.1, -target.z);
      smoothedDofFocus ??= rendering?.dofFocusDistance ?? nextFocus;
      smoothedDofFocus = THREE.MathUtils.damp(smoothedDofFocus, nextFocus, 5, Math.max(0, delta));
      postProcessing?.setFocusDistance(smoothedDofFocus);
    }
  } else if (rendering) {
    smoothedDofFocus = rendering.dofFocusDistance;
    postProcessing?.setFocusDistance(rendering.dofFocusDistance);
  }
  const characterShadows = current?.rendering.shadowsEnabled === true;
  for (const instance of characters.values()) {
    if (shadowConfiguredCharacters.get(instance.lease.root) === characterShadows) continue;
    instance.lease.root.traverse(node => {
      if (!(node instanceof THREE.Mesh)) return;
      node.castShadow = current?.rendering.shadowsEnabled === true && !(node.material instanceof THREE.Material && node.material.transparent);
      node.receiveShadow = current?.rendering.shadowsEnabled === true;
    });
    shadowConfiguredCharacters.set(instance.lease.root, characterShadows);
  }

  const fade = current?.cameraFade;
  const fadePhase = fade ? Math.max(0, (Date.now() + offset - fade.startedAt) / fade.duration) : 2;
  const fadeAmount = fadePhase < 1 ? (fadePhase < 0.5 ? fadePhase * 2 : (1 - fadePhase) * 2) : 0;
  const fadeSample = fadeAmount * Math.max(0, (fade?.samples.length ?? 1) - 1);
  const fadeIndex = Math.floor(fadeSample);
  const fadeOpacity = fade ? THREE.MathUtils.lerp(fade.samples[fadeIndex] ?? 0,
    fade.samples[Math.min(fadeIndex + 1, fade.samples.length - 1)] ?? 0, fadeSample - fadeIndex) : 0;
  cameraFade.style.opacity = String(editing ? 0 : THREE.MathUtils.clamp(fadeOpacity, 0, 1));
  broadcastCameraHelper?.update(sampledCamera, camera.aspect, editing);
  editingCameraHelper?.update(cameraDraftPose, camera.aspect, editing && cameraEditing);
  camera.layers.set(0);
  if (postProcessing?.isEnabled) postProcessing.render(delta);
  else renderer.render(scene, camera);
  if (preview && editing) {
    const autoClear = renderer.autoClear;
    renderer.autoClear = false;
    if (postProcessing?.isEnabled) renderer.clearDepth();
    camera.layers.set(1);
    renderer.render(scene, camera);
    renderer.autoClear = autoClear;
  }
  camera.layers.set(0);
  camera.layers.enable(1);
}
renderer.domElement.addEventListener('webglcontextlost', event => { event.preventDefault(); contextLost = true; });
renderer.domElement.addEventListener('webglcontextrestored', () => { contextLost = false; });
window.addEventListener('pagehide', () => {
  stopped = true;
  environmentRenderer.dispose(); socket?.close();
  postProcessing?.dispose();
  characterRenderer.dispose();
  customScene?.release();
  for (const helper of slotHelpers.values()) helper.traverse(node => {
    if (node instanceof THREE.Mesh) { node.geometry.dispose(); (node.material as THREE.Material).dispose(); }
  });
  for (const helper of lightHelpers.values()) helper.traverse(node => {
    if (node instanceof THREE.Mesh || node instanceof THREE.Line) { node.geometry.dispose(); (node.material as THREE.Material).dispose(); }
  });
  broadcastCameraHelper?.dispose();
  editingCameraHelper?.dispose();
  transformControls.dispose();
  editingGrid.geometry.dispose();
  if (Array.isArray(editingGrid.material)) for (const material of editingGrid.material) material.dispose();
  else editingGrid.material.dispose();
  weatherRenderer.dispose(); ground.geometry.dispose(); (ground.material as THREE.Material).dispose(); pool.dispose(); renderer.dispose();
});
connect(); requestAnimationFrame(frame);
