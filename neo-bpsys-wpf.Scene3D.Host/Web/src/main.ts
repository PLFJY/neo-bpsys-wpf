import * as THREE from 'three';
import { ModelPool, type ModelLease } from './assets';
import type { Camera, Character, Snapshot, State } from './protocol';

const preview = location.pathname.endsWith('/preview');
const token = new URLSearchParams(location.hash.slice(1)).get('token');
const renderer = new THREE.WebGLRenderer({ alpha: true, antialias: true, powerPreference: preview ? 'low-power' : 'high-performance' });
renderer.outputColorSpace = THREE.SRGBColorSpace;
renderer.toneMapping = THREE.ACESFilmicToneMapping;
document.body.append(renderer.domElement);
const scene = new THREE.Scene();
const camera = new THREE.PerspectiveCamera(45, 1, 0.05, 5000);
camera.position.set(0, 3, 10);
camera.lookAt(0, 1, 0);
const ambient = new THREE.AmbientLight(0xffffff, 1);
const keyLight = new THREE.DirectionalLight(0xffffff, 2);
keyLight.position.set(5, 8, 5);
scene.add(ambient, keyLight);
const fillLight = new THREE.DirectionalLight(0x8babd6, 0.4);
fillLight.position.set(6.5, 1.8, -5.5);
const rimLight = new THREE.DirectionalLight(0x718fb8, 0.6);
rimLight.position.set(1.5, -3.2, 9.2);
const stageLight = new THREE.PointLight(0xffbd81, 20, 30);
stageLight.position.set(0, 9, -6);
scene.add(fillLight, rimLight, stageLight);
const ground = new THREE.Mesh(new THREE.PlaneGeometry(200, 200), new THREE.MeshStandardMaterial({ color: 0x363940, roughness: 0.95 }));
ground.rotation.x = -Math.PI / 2;
scene.add(ground);
const pool = new ModelPool(renderer);
interface Instance { lease: ModelLease; mixer: THREE.AnimationMixer; state: Character; animationKey: string }
const characters = new Map<number, Instance>();
const modelKeys = new Map<number, string>();
const generations = new Map<number, number>();
const failedCharacters = new Set<number>();
let sceneFailed = false;
const cameraSamples: Camera[] = [];
let sceneGeneration = 0;
let sceneKey = '';
let customScene: ModelLease | null = null;
let current: State | null = null;
let offset = 0;
let socket: WebSocket | null = null;
let retry = 500;
let stopped = false;
let backgroundGeneration = 0;
let backgroundKey = '';
let backgroundTexture: THREE.Texture | null = null;
const keys = new Set<string>();
let pointer: { x: number; y: number; button: number; slot?: number } | null = null;
const raycaster = new THREE.Raycaster();
function command(value: object): void {
  if (preview && token && socket?.readyState === WebSocket.OPEN) socket.send(JSON.stringify(value));
}
function sendCamera(): void {
  const direction = camera.getWorldDirection(new THREE.Vector3());
  command({ type: 'camera', position: camera.position.toArray(), lookDirection: direction.toArray(),
    upDirection: camera.up.toArray(), horizontalFov: current?.camera.horizontalFov ?? 45 });
}
if (preview && token) {
  renderer.domElement.tabIndex = 0;
  renderer.domElement.addEventListener('contextmenu', event => event.preventDefault());
  renderer.domElement.addEventListener('pointerdown', event => {
    renderer.domElement.focus(); renderer.domElement.setPointerCapture(event.pointerId);
    raycaster.setFromCamera(new THREE.Vector2(event.clientX / innerWidth * 2 - 1, 1 - event.clientY / innerHeight * 2), camera);
    let node: THREE.Object3D | null = raycaster.intersectObjects([...characters.values()].map(value => value.lease.root), true)[0]?.object ?? null;
    while (node && node.userData.slot === undefined) node = node.parent;
    const slot = node?.userData.slot as number | undefined;
    if (slot !== undefined) command({ type: 'select', slot });
    pointer = { x: event.clientX, y: event.clientY, button: event.button, slot: event.shiftKey ? slot : undefined };
  });
  renderer.domElement.addEventListener('pointermove', event => {
    if (!pointer || !current) return;
    const dx = event.clientX - pointer.x, dy = event.clientY - pointer.y;
    pointer.x = event.clientX; pointer.y = event.clientY;
    if (pointer.slot !== undefined) {
      const character = current.characters.find(value => value.slot === pointer!.slot);
      if (!character) return;
      raycaster.setFromCamera(new THREE.Vector2(event.clientX / innerWidth * 2 - 1, 1 - event.clientY / innerHeight * 2), camera);
      const hit = raycaster.ray.intersectPlane(new THREE.Plane(new THREE.Vector3(0, 1, 0), -character.position[1]), new THREE.Vector3());
      if (hit) command({ type: 'transform', slot: character.slot, position: hit.toArray(), yaw: character.yaw, scale: character.scale });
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
  renderer.domElement.addEventListener('pointerup', releasePointer);
  renderer.domElement.addEventListener('pointercancel', releasePointer);
  renderer.domElement.addEventListener('lostpointercapture', releasePointer);
  renderer.domElement.addEventListener('wheel', event => {
    event.preventDefault(); camera.position.addScaledVector(camera.getWorldDirection(new THREE.Vector3()), -event.deltaY * 0.005); sendCamera();
  }, { passive: false });
  renderer.domElement.addEventListener('keydown', event => {
    if (['KeyW', 'KeyA', 'KeyS', 'KeyD', 'KeyQ', 'KeyE', 'ShiftLeft', 'ShiftRight'].includes(event.code)) { keys.add(event.code); event.preventDefault(); }
  });
  renderer.domElement.addEventListener('keyup', event => keys.delete(event.code));
  renderer.domElement.addEventListener('blur', () => { keys.clear(); pointer = null; });
}

function removeCharacter(slot: number): void {
  const instance = characters.get(slot);
  if (!instance) return;
  instance.mixer.stopAllAction();
  instance.mixer.uncacheRoot(instance.lease.root);
  instance.lease.release();
  characters.delete(slot);
}

async function updateCharacter(value: Character): Promise<void> {
  const key = JSON.stringify(value.model);
  if (modelKeys.get(value.slot) === key) {
    const instance = characters.get(value.slot);
    if (instance) instance.state = value;
    return;
  }
  modelKeys.set(value.slot, key);
  const generation = (generations.get(value.slot) ?? 0) + 1;
  generations.set(value.slot, generation);
  removeCharacter(value.slot);
  if (!value.model) return;
  try {
    const lease = await pool.acquire(value.model);
    if (stopped || generations.get(value.slot) !== generation) { lease.release(); return; }
    const latest = current?.characters.find(item => item.slot === value.slot);
    if (!latest) { lease.release(); return; }
    // Keep the existing normalized character height (1.7 scene units).
    const bounds = new THREE.Box3().setFromObject(lease.root);
    const size = bounds.getSize(new THREE.Vector3());
    const normalizer = new THREE.Group();
    const factor = size.y > 1e-8 ? 1.7 / size.y : 1;
    lease.root.scale.multiplyScalar(factor);
    lease.root.position.add(new THREE.Vector3(-(bounds.min.x + bounds.max.x) / 2, -bounds.min.y, -(bounds.min.z + bounds.max.z) / 2).multiplyScalar(factor));
    normalizer.add(lease.root);
    scene.add(normalizer);
    const originalRelease = lease.release;
    lease.release = () => { normalizer.removeFromParent(); originalRelease(); };
    normalizer.userData.slot = value.slot;
    characters.set(value.slot, { lease, mixer: new THREE.AnimationMixer(lease.root), state: latest, animationKey: '' });
  } catch (error) { if (generations.get(value.slot) === generation) failedCharacters.add(value.slot); console.error('Character load failed', error); }
}

async function updateScene(value: State['scene']): Promise<void> {
  const key = JSON.stringify(value);
  if (key === sceneKey) return;
  sceneKey = key;
  const generation = ++sceneGeneration;
  customScene?.release(); customScene = null;
  ground.visible = value === null;
  if (!value) return;
  try {
    const lease = await pool.acquire(value);
    if (stopped || generation !== sceneGeneration) { lease.release(); return; }
    customScene = lease; scene.add(lease.root);
  } catch (error) { if (generation === sceneGeneration) sceneFailed = true; console.error('Scene load failed', error); }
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
    horizontalFov: THREE.MathUtils.lerp(first.horizontalFov, second.horizontalFov, t) };
}

function applyState(value: State): void {
  current = value;
  if (cameraSamples.at(-1)?.sampledAt !== value.camera.sampledAt) {
    cameraSamples.push(value.camera);
    if (cameraSamples.length > 8) cameraSamples.shift();
  }
  applyCamera(value.camera);
  ambient.color.set(0xffffff); ambient.intensity = value.lighting.ambient * 0.35;
  const warmth = THREE.MathUtils.clamp(value.lighting.warmth, -1, 1);
  const warmColor = new THREE.Color().setRGB(1 + Math.min(0, warmth * 0.25), 0.94 - Math.abs(warmth) * 0.08, 0.87 - Math.max(0, warmth * 0.3));
  keyLight.color.copy(warmColor); keyLight.intensity = value.lighting.key * 2;
  keyLight.position.set(-5.5, 7.2, -6.2);
  fillLight.intensity = value.lighting.fill * 0.4;
  fillLight.color.setRGB(0.55 - Math.min(0, warmth) * 0.15, 0.67, 0.84 + Math.min(0, warmth) * 0.15);
  rimLight.intensity = value.lighting.rim * 0.6;
  stageLight.color.copy(warmColor); stageLight.intensity = value.lighting.spot * 20;
  renderer.setClearAlpha(value.background.transparent ? 0 : 1);
  scene.background = value.background.transparent ? null : new THREE.Color(value.background.color);
  const imageKey = JSON.stringify(value.background.image);
  if (imageKey !== backgroundKey) {
    backgroundKey = imageKey;
    const generation = ++backgroundGeneration;
    backgroundTexture?.dispose(); backgroundTexture = null;
    if (value.background.image) {
      const url = new URL(value.background.image.url, location.origin);
      if (url.origin === location.origin && /^\/scene-assets\/[A-Za-z0-9-]{16,128}$/.test(url.pathname)) {
        void (async () => { try {
          const texture = await new THREE.TextureLoader().loadAsync(url.href);
          if (stopped || generation !== backgroundGeneration) texture.dispose();
          else { texture.colorSpace = THREE.SRGBColorSpace; texture.mapping = THREE.EquirectangularReflectionMapping; backgroundTexture = texture; }
        } catch (error) { if (generation === backgroundGeneration) backgroundKey = ''; console.error('Background load failed', error); } })();
      }
    }
  }
  void updateScene(value.scene);
  const activeSlots = new Set(value.characters.map(item => item.slot));
  for (const slot of modelKeys.keys()) if (!activeSlots.has(slot)) {
    generations.set(slot, (generations.get(slot) ?? 0) + 1); modelKeys.delete(slot); removeCharacter(slot);
  }
  for (const character of value.characters) void updateCharacter(character);
}

function connect(): void {
  if (stopped) return;
  const url = new URL('/ws', location.origin); url.protocol = 'ws:';
  if (preview && token) url.searchParams.set('token', token);
  const connection = new WebSocket(url);
  socket = connection;
  connection.onopen = () => {
    retry = 500; cameraSamples.length = 0;
    for (const slot of failedCharacters) modelKeys.delete(slot);
    failedCharacters.clear();
    if (sceneFailed) { sceneKey = ''; sceneFailed = false; }
  };
  connection.onmessage = event => {
    try {
      const message = JSON.parse(event.data) as Omit<Snapshot, 'type'> & { type: 'snapshot' | 'update' };
      if (!['snapshot', 'update'].includes(message.type) || message.protocolVersion !== 1 || !message.state) return;
      offset = message.serverTime - Date.now();
      if (message.type === 'snapshot') applyState(message.state);
      else if (current) applyState({ ...current, ...message.state });
    } catch (error) { console.error('Invalid Scene3D state', error); }
  };
  connection.onclose = () => { if (!stopped) { setTimeout(connect, retry); retry = Math.min(retry * 2, 10000); } };
}

let lastFrame = 0;
let contextLost = false;
function frame(time: number): void {
  if (stopped) return;
  requestAnimationFrame(frame);
  const quality = current?.quality;
  const fps = Math.max(1, Math.min(120, (preview ? quality?.previewFps : quality?.outputFps) ?? (preview ? 30 : 60)));
  if (contextLost || (preview && document.hidden) || time - lastFrame < 1000 / fps) return;
  const delta = Math.min(0.1, (time - lastFrame) / 1000);
  lastFrame = time;
  const ratio = Math.min(devicePixelRatio, (preview ? quality?.previewPixelRatio : quality?.outputPixelRatio) ?? (preview ? 1 : 2));
  const pixelRatio = Math.max(0.25, Math.min(ratio, 2));
  if (renderer.getPixelRatio() !== pixelRatio) renderer.setPixelRatio(pixelRatio);
  if (renderer.domElement.clientWidth !== innerWidth || renderer.domElement.clientHeight !== innerHeight) renderer.setSize(innerWidth, innerHeight);
  camera.aspect = innerWidth / Math.max(1, innerHeight);
  const sampledCamera = sampleCamera(Date.now() + offset);
  if (sampledCamera) applyCamera(sampledCamera);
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
  ground.visible = current?.scene === null && current.sceneVisible;
  if (customScene) customScene.root.visible = current?.sceneVisible === true;
  for (const instance of characters.values()) {
    const value = instance.state;
    const root = instance.lease.root.parent!;
    root.position.fromArray(value.position);
    root.rotation.y = THREE.MathUtils.degToRad(value.yaw);
    root.scale.setScalar(value.scale);
    if (value.entrance) {
      const progress = THREE.MathUtils.clamp((now - value.entrance.startedAt) / Math.max(1, value.entrance.duration), 0, 1);
      root.position.y -= (1 - progress) * 2;
    }
    const animationKey = JSON.stringify(value.animation);
    if (animationKey !== instance.animationKey) {
      instance.animationKey = animationKey; instance.mixer.stopAllAction();
      const clip = instance.lease.clips[value.animation.clipIndex];
      if (clip) instance.mixer.clipAction(clip).play();
    }
    if (value.animation.playing) instance.mixer.setTime(Math.max(0, (now - value.animation.startedAt) / 1000) * value.animation.speed);
  }
  if (current && !current.background.transparent && backgroundTexture) scene.background = backgroundTexture;
  renderer.render(scene, camera);
}
renderer.domElement.addEventListener('webglcontextlost', event => { event.preventDefault(); contextLost = true; });
renderer.domElement.addEventListener('webglcontextrestored', () => { contextLost = false; });
window.addEventListener('pagehide', () => {
  stopped = true; socket?.close();
  for (const slot of characters.keys()) removeCharacter(slot);
  customScene?.release(); backgroundTexture?.dispose();
  ground.geometry.dispose(); (ground.material as THREE.Material).dispose(); pool.dispose(); renderer.dispose();
});
connect(); requestAnimationFrame(frame);
