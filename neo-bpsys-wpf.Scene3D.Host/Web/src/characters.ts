import * as THREE from 'three';
import { ModelPool, type ModelLease } from './assets';
import type { Character } from './protocol';
import { renderCharacter } from './character-animation';

export interface CharacterInstance {
  lease: ModelLease; mixer: THREE.AnimationMixer; state: Character; animationKey: string; transformRoot: THREE.Group; shadowMaterials: Set<THREE.Material>;
  materials: Map<THREE.Material, { opacity: number; transparent: boolean; depthWrite: boolean; burn?: { progress: { value: number }; baseY: { value: number }; height: { value: number } } }>;
}
const shadowSize = 64;
const shadowPixels = new Uint8Array(shadowSize * shadowSize * 4);
for (let y = 0; y < shadowSize; y++) for (let x = 0; x < shadowSize; x++) {
  const radius = Math.hypot((x + 0.5) / shadowSize * 2 - 1, (y + 0.5) / shadowSize * 2 - 1);
  const edge = THREE.MathUtils.clamp((1 - radius) / 0.78, 0, 1);
  const alpha = Math.round(156 * edge * edge * (3 - 2 * edge));
  const index = (y * shadowSize + x) * 4;
  shadowPixels[index] = 255; shadowPixels[index + 1] = 255; shadowPixels[index + 2] = 255; shadowPixels[index + 3] = alpha;
}
const shadowTexture = new THREE.DataTexture(shadowPixels, shadowSize, shadowSize, THREE.RGBAFormat);
shadowTexture.minFilter = THREE.LinearMipmapLinearFilter;
shadowTexture.magFilter = THREE.LinearFilter;
shadowTexture.generateMipmaps = true;
shadowTexture.needsUpdate = true;
const shadowGeometry = new THREE.PlaneGeometry(1.45, 1.05);
const shadowMaterial = new THREE.MeshBasicMaterial({ color: 0x080b12, map: shadowTexture, transparent: true,
  opacity: 0.58, depthWrite: false, side: THREE.DoubleSide, toneMapped: false });
/** Manages bounded slot instances while the model pool owns shared templates. */
export function createCharacterRenderer(scene: THREE.Scene, pool: ModelPool,
  getCharacter: (slot: number) => Character | undefined, project: (value: Character) => Character,
  onReady: (value: Character, successful: boolean) => void) {
let stopped = false;
const characters = new Map<number, CharacterInstance>();
const modelKeys = new Map<number, string>();
const generations = new Map<number, number>();
const failedCharacters = new Set<number>();
function removeCharacter(slot: number): void {
  const instance = characters.get(slot);
  if (!instance) return;
  instance.mixer.stopAllAction();
  instance.mixer.uncacheRoot(instance.lease.root);
  for (const material of instance.materials.keys()) material.dispose();
  for (const material of instance.shadowMaterials) material.dispose();
  instance.lease.release();
  characters.delete(slot);
}

async function updateCharacter(value: Character): Promise<void> {
  const key = JSON.stringify(value.model);
  if (modelKeys.get(value.slot) === key) {
    const instance = characters.get(value.slot);
    if (instance) { instance.state = value; onReady(value, true); }
    else if (failedCharacters.has(value.slot)) { onReady(value, false); }
    return;
  }
  modelKeys.set(value.slot, key);
  const generation = (generations.get(value.slot) ?? 0) + 1;
  generations.set(value.slot, generation);
  removeCharacter(value.slot);
  failedCharacters.delete(value.slot);
  if (!value.model) return;
  let lease: ModelLease | null = null;
  let normalizer: THREE.Group | null = null;
  const materials = new Map<THREE.Material, { opacity: number; transparent: boolean; depthWrite: boolean; burn?: { progress: { value: number }; baseY: { value: number }; height: { value: number } } }>();
  const shadowMaterials = new Set<THREE.Material>();
  try {
    lease = await pool.acquire(value.model);
    if (stopped || generations.get(value.slot) !== generation) return;
    const latest = getCharacter(value.slot);
    if (!latest?.model) return;
    // Cloned bones need valid world matrices before measuring the skinned vertices.
    lease.root.updateMatrixWorld(true);
    const bounds = new THREE.Box3().setFromObject(lease.root, true);
    const height = bounds.max.y - bounds.min.y;
    if (!Number.isFinite(height) || height <= 1e-8)
      throw new Error('Character model has no measurable height');
    const center = bounds.getCenter(new THREE.Vector3());
    const factor = 1.7 / height;
    // Apply the fit outside the animated hierarchy so clips keep their original transforms.
    const modelFit = new THREE.Group();
    modelFit.scale.setScalar(factor);
    modelFit.position.set(-center.x * factor, -bounds.min.y * factor, -center.z * factor);
    modelFit.add(lease.root);
    normalizer = new THREE.Group();
    const calibrationRoot = new THREE.Group();
    const calibration = latest.model.calibration ?? { modelScaleMultiplier: 1, modelYOffset: 0, modelYawOffset: 0 };
    calibrationRoot.scale.setScalar(calibration.modelScaleMultiplier);
    calibrationRoot.position.y = calibration.modelYOffset;
    calibrationRoot.rotation.y = THREE.MathUtils.degToRad(calibration.modelYawOffset);
    const shadow = new THREE.Mesh(shadowGeometry, shadowMaterial);
    shadow.rotation.x = -Math.PI / 2;
    shadow.position.y = 0.012;
    shadow.scale.setScalar(Math.max(0.45, Math.min(1.8, calibration.modelScaleMultiplier)));
    shadow.renderOrder = 1;
    normalizer.add(shadow);
    normalizer.add(calibrationRoot);
    calibrationRoot.add(modelFit);
    scene.add(normalizer);
    // The model pool shares template materials. Each slot needs its own materials for fading.
    const copies = new Map<THREE.Material, THREE.Material>();
    const copyMaterial = (source: THREE.Material): THREE.Material => {
      let material = copies.get(source);
      if (!material) {
        material = source.clone(); copies.set(source, material);
        const original = { opacity: material.opacity, transparent: material.transparent, depthWrite: material.depthWrite,
          burn: { progress: { value: 1 }, baseY: { value: 0 }, height: { value: 1.7 * calibration.modelScaleMultiplier } } };
        material.onBeforeCompile = shader => {
          shader.uniforms.uBurnProgress = original.burn!.progress;
          shader.uniforms.uBurnBaseY = original.burn!.baseY;
          shader.uniforms.uBurnHeight = original.burn!.height;
          shader.vertexShader = shader.vertexShader.replace('#include <common>', '#include <common>\nvarying vec3 vSceneBurnWorldPosition;');
          shader.vertexShader = shader.vertexShader.replace('#include <worldpos_vertex>', `#include <worldpos_vertex>
            vec4 sceneBurnPosition = vec4(transformed, 1.0);
            #ifdef USE_BATCHING
              sceneBurnPosition = batchingMatrix * sceneBurnPosition;
            #endif
            #ifdef USE_INSTANCING
              sceneBurnPosition = instanceMatrix * sceneBurnPosition;
            #endif
            vSceneBurnWorldPosition = (modelMatrix * sceneBurnPosition).xyz;`);
          shader.fragmentShader = shader.fragmentShader.replace('#include <common>', `#include <common>
            varying vec3 vSceneBurnWorldPosition;
            uniform float uBurnProgress;
            uniform float uBurnBaseY;
            uniform float uBurnHeight;
            float sceneBurnHash(vec3 p) { return fract(sin(dot(p, vec3(127.1, 311.7, 74.7))) * 43758.5453); }
            float sceneBurnNoise(vec3 p) {
              vec3 i = floor(p), f = fract(p); f = f * f * (3.0 - 2.0 * f);
              return mix(mix(mix(sceneBurnHash(i), sceneBurnHash(i + vec3(1,0,0)), f.x), mix(sceneBurnHash(i + vec3(0,1,0)), sceneBurnHash(i + vec3(1,1,0)), f.x), f.y),
                mix(mix(sceneBurnHash(i + vec3(0,0,1)), sceneBurnHash(i + vec3(1,0,1)), f.x), mix(sceneBurnHash(i + vec3(0,1,1)), sceneBurnHash(i + vec3(1,1,1)), f.x), f.y), f.z);
            }`);
          shader.fragmentShader = shader.fragmentShader.replace('#include <clipping_planes_fragment>', `#include <clipping_planes_fragment>
            float burnNoise = sceneBurnNoise(vSceneBurnWorldPosition * 3.2) * 0.70 + sceneBurnNoise(vSceneBurnWorldPosition * 12.0) * 0.30;
            float vSceneBurnWorldY = vSceneBurnWorldPosition.y;
            float burnEdge = uBurnBaseY - 0.10 + uBurnHeight * uBurnProgress + (burnNoise - 0.5) * 0.18;
            if (uBurnProgress < 0.999 && vSceneBurnWorldY > burnEdge) discard;
            float burnActive = 1.0 - step(0.999, uBurnProgress);
            float burnEmber = (1.0 - smoothstep(0.0, 0.025, abs(vSceneBurnWorldY - burnEdge))) * burnActive;
            float burnChar = (1.0 - smoothstep(0.025, 0.105, abs(vSceneBurnWorldY - burnEdge))) * (1.0 - burnEmber) * burnActive;`);
          shader.fragmentShader = shader.fragmentShader.replace('#include <emissivemap_fragment>', `#include <emissivemap_fragment>
            totalEmissiveRadiance += vec3(1.0, 0.23, 0.025) * burnEmber * (0.8 + 0.2 * sin(uBurnProgress * 45.0));`);
          shader.fragmentShader = shader.fragmentShader.replace('#include <color_fragment>', `#include <color_fragment>
            diffuseColor.rgb *= 1.0 - burnChar * 0.72;`);
        };
        material.customProgramCacheKey = () => 'scene3d-burn-dissolve-v2';
        material.needsUpdate = true;
        materials.set(material, original);
      }
      return material;
    };
    const createDissolveShadowMaterial = (source: THREE.Material, burn: NonNullable<ReturnType<typeof materials.get>>['burn'], distance: boolean): THREE.Material => {
      const sourceWithAlpha = source as THREE.Material & { map?: THREE.Texture | null; alphaMap?: THREE.Texture | null; alphaTest?: number };
      const depth = distance ? new THREE.MeshDistanceMaterial() : new THREE.MeshDepthMaterial({ depthPacking: THREE.RGBADepthPacking });
      const depthWithAlpha = depth as THREE.Material & { map?: THREE.Texture | null; alphaMap?: THREE.Texture | null; alphaTest?: number };
      depthWithAlpha.map = sourceWithAlpha.map ?? null;
      depthWithAlpha.alphaMap = sourceWithAlpha.alphaMap ?? null;
      depthWithAlpha.alphaTest = sourceWithAlpha.alphaTest ?? 0;
      depth.side = source.side;
      depth.onBeforeCompile = shader => {
        shader.uniforms.uBurnProgress = burn!.progress;
        shader.uniforms.uBurnBaseY = burn!.baseY;
        shader.uniforms.uBurnHeight = burn!.height;
        shader.vertexShader = shader.vertexShader.replace('#include <common>', '#include <common>\nvarying vec3 vSceneBurnWorldPosition;');
        shader.vertexShader = shader.vertexShader.replace('#include <worldpos_vertex>', `#include <worldpos_vertex>
          vec4 sceneBurnPosition = vec4(transformed, 1.0);
          #ifdef USE_BATCHING
            sceneBurnPosition = batchingMatrix * sceneBurnPosition;
          #endif
          #ifdef USE_INSTANCING
            sceneBurnPosition = instanceMatrix * sceneBurnPosition;
          #endif
          vSceneBurnWorldPosition = (modelMatrix * sceneBurnPosition).xyz;`);
        shader.fragmentShader = shader.fragmentShader.replace('#include <common>', `#include <common>
          varying vec3 vSceneBurnWorldPosition;
          uniform float uBurnProgress;
          uniform float uBurnBaseY;
          uniform float uBurnHeight;
          float sceneBurnHash(vec3 p) { return fract(sin(dot(p, vec3(127.1, 311.7, 74.7))) * 43758.5453); }
          float sceneBurnNoise(vec3 p) {
            vec3 i = floor(p), f = fract(p); f = f * f * (3.0 - 2.0 * f);
            return mix(mix(mix(sceneBurnHash(i), sceneBurnHash(i + vec3(1,0,0)), f.x), mix(sceneBurnHash(i + vec3(0,1,0)), sceneBurnHash(i + vec3(1,1,0)), f.x), f.y),
              mix(mix(sceneBurnHash(i + vec3(0,0,1)), sceneBurnHash(i + vec3(1,0,1)), f.x), mix(sceneBurnHash(i + vec3(0,1,1)), sceneBurnHash(i + vec3(1,1,1)), f.x), f.y), f.z);
          }`);
        shader.fragmentShader = shader.fragmentShader.replace('#include <clipping_planes_fragment>', `#include <clipping_planes_fragment>
          float burnNoise = sceneBurnNoise(vSceneBurnWorldPosition * 3.2) * 0.70 + sceneBurnNoise(vSceneBurnWorldPosition * 12.0) * 0.30;
          float burnEdge = uBurnBaseY - 0.10 + uBurnHeight * uBurnProgress + (burnNoise - 0.5) * 0.18;
          if (uBurnProgress < 0.999 && vSceneBurnWorldPosition.y > burnEdge) discard;`);
      };
      depth.customProgramCacheKey = () => `scene3d-burn-depth-v1-${distance ? 'point' : 'camera'}`;
      depth.needsUpdate = true;
      shadowMaterials.add(depth);
      return depth;
    };
    lease.root.traverse(node => {
      if (!(node instanceof THREE.Mesh)) return;
      const originals = Array.isArray(node.material) ? node.material : [node.material];
      const copied = originals.map(copyMaterial);
      node.material = Array.isArray(node.material) ? copied : copied[0];
      const burn = materials.get(copied[0])?.burn;
      if (burn) {
        if (!node.customDepthMaterial) node.customDepthMaterial = createDissolveShadowMaterial(originals[0], burn, false);
        if (!node.customDistanceMaterial) node.customDistanceMaterial = createDissolveShadowMaterial(originals[0], burn, true);
      }
    });
    const originalRelease = lease.release;
    const attachedRoot = normalizer;
    lease.release = () => { attachedRoot.removeFromParent(); originalRelease(); };
    normalizer.userData.slot = value.slot;
    characters.set(value.slot, { lease, mixer: new THREE.AnimationMixer(lease.root), state: project(latest), animationKey: '', materials, transformRoot: normalizer, shadowMaterials });
    onReady(latest, true);
    lease = null;
  } catch (error) {
    if (generations.get(value.slot) === generation) { failedCharacters.add(value.slot); const latest = getCharacter(value.slot); if (latest) { onReady(latest, false); } }
    console.error('Character load failed', error);
  } finally {
    if (lease) {
      normalizer?.removeFromParent();
      for (const material of materials.keys()) material.dispose();
      for (const material of shadowMaterials) material.dispose();
      lease.release();
    }
  }
}

function retainSlots(activeSlots: Set<number>): void {
  for (const slot of modelKeys.keys()) if (!activeSlots.has(slot)) {
    generations.set(slot, (generations.get(slot) ?? 0) + 1); modelKeys.delete(slot); removeCharacter(slot); failedCharacters.delete(slot);
  }
}
function retryFailed(): void {
  for (const slot of failedCharacters) modelKeys.delete(slot);
  failedCharacters.clear();
}
function render(now: number): void { for (const instance of characters.values()) renderCharacter(instance, now); }
function dispose(): void {
  stopped = true;
  for (const slot of characters.keys()) removeCharacter(slot);
  modelKeys.clear(); failedCharacters.clear();
  shadowGeometry.dispose(); shadowMaterial.dispose(); shadowTexture.dispose();
}
return { instances: characters as ReadonlyMap<number, CharacterInstance>, modelKeys: modelKeys as ReadonlyMap<number, string>, failed: failedCharacters as ReadonlySet<number>, update: updateCharacter, retainSlots, retryFailed, render, dispose };
}
