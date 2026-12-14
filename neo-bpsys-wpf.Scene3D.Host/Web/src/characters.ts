import * as THREE from 'three';
import { ModelPool, type ModelLease } from './assets';
import type { Character } from './protocol';
import { renderCharacter } from './character-animation';

export interface CharacterInstance {
  lease: ModelLease; mixer: THREE.AnimationMixer; state: Character; animationKey: string;
  materials: Map<THREE.Material, { opacity: number; transparent: boolean; depthWrite: boolean }>;
}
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
  const materials = new Map<THREE.Material, { opacity: number; transparent: boolean; depthWrite: boolean }>();
  try {
    lease = await pool.acquire(value.model);
    if (stopped || generations.get(value.slot) !== generation) return;
    const latest = getCharacter(value.slot);
    if (!latest) return;
    // Keep the existing normalized character height (1.7 scene units).
    const bounds = new THREE.Box3().setFromObject(lease.root);
    const size = bounds.getSize(new THREE.Vector3());
    normalizer = new THREE.Group();
    const factor = size.y > 1e-8 ? 1.7 / size.y : 1;
    lease.root.scale.multiplyScalar(factor);
    lease.root.position.add(new THREE.Vector3(-(bounds.min.x + bounds.max.x) / 2, -bounds.min.y, -(bounds.min.z + bounds.max.z) / 2).multiplyScalar(factor));
    normalizer.add(lease.root);
    scene.add(normalizer);
    // The model pool shares template materials. Each slot needs its own materials for fading.
    const copies = new Map<THREE.Material, THREE.Material>();
    const copyMaterial = (source: THREE.Material): THREE.Material => {
      let material = copies.get(source);
      if (!material) {
        material = source.clone(); copies.set(source, material);
        materials.set(material, { opacity: material.opacity, transparent: material.transparent, depthWrite: material.depthWrite });
      }
      return material;
    };
    lease.root.traverse(node => {
      if (!(node instanceof THREE.Mesh)) return;
      node.material = Array.isArray(node.material) ? node.material.map(copyMaterial) : copyMaterial(node.material);
    });
    const originalRelease = lease.release;
    const attachedRoot = normalizer;
    lease.release = () => { attachedRoot.removeFromParent(); originalRelease(); };
    normalizer.userData.slot = value.slot;
    characters.set(value.slot, { lease, mixer: new THREE.AnimationMixer(lease.root), state: project(latest), animationKey: '', materials });
    onReady(latest, true);
    lease = null;
  } catch (error) {
    if (generations.get(value.slot) === generation) { failedCharacters.add(value.slot); const latest = getCharacter(value.slot); if (latest) { onReady(latest, false); } }
    console.error('Character load failed', error);
  } finally {
    if (lease) {
      normalizer?.removeFromParent();
      for (const material of materials.keys()) material.dispose();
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
function dispose(): void { stopped = true; for (const slot of characters.keys()) removeCharacter(slot); modelKeys.clear(); failedCharacters.clear(); }
return { instances: characters as ReadonlyMap<number, CharacterInstance>, modelKeys: modelKeys as ReadonlyMap<number, string>, failed: failedCharacters as ReadonlySet<number>, update: updateCharacter, retainSlots, retryFailed, render, dispose };
}
