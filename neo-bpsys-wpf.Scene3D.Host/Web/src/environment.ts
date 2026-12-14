import * as THREE from 'three';
import { HDRLoader } from 'three/examples/jsm/loaders/HDRLoader.js';
import type { State } from './protocol';

export type EnvironmentState = Pick<State, 'lighting' | 'background' | 'weather'>;

/** Owns sky assets and lighting independently of public or private state selection. */
export function createEnvironmentRenderer(scene: THREE.Scene, renderer: THREE.WebGLRenderer) {
let stopped = false;
let selected: EnvironmentState | null = null;
let panoramaEnvironment: THREE.WebGLRenderTarget | null = null;
const backgroundColor = new THREE.Color();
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
let backgroundGeneration = 0;
let backgroundKey = '';
let backgroundTexture: THREE.Texture | null = null;
let hdrKey = '';
let hdrGeneration = 0;
let hdrFailed = false;
let hdrTexture: THREE.DataTexture | null = null;
let hdrEnvironment: THREE.WebGLRenderTarget | null = null;
const pmrem = new THREE.PMREMGenerator(renderer);
let cubeKey = '';
let cubeGeneration = 0;
let cubeFailed = false;
let cubeTexture: THREE.CubeTexture | null = null;
let environmentDesiredAssets = '';
let environmentRetryCount = 0;
let environmentRetry: ReturnType<typeof setTimeout> | null = null;
function retryEnvironmentLoad(): void {
  if (stopped || environmentRetry || environmentRetryCount >= 3) return;
  environmentRetry = setTimeout(() => {
    environmentRetry = null;
    if (stopped || !selected) return;
    environmentRetryCount++;
    if (hdrFailed) { hdrKey = ''; hdrFailed = false; }
    if (cubeFailed) { cubeKey = ''; cubeFailed = false; }
    applyEnvironment(selected);
  }, 500);
}
function applyEnvironment(value: EnvironmentState): void {
  selected = value;
  const assets = JSON.stringify([value.background.image, value.background.hdr, value.background.cube]);
  if (assets !== environmentDesiredAssets) { environmentDesiredAssets = assets; environmentRetryCount = 0; }

  ambient.color.set(0xffffff); ambient.intensity = value.lighting.ambient * 0.35;
  const warmth = THREE.MathUtils.clamp(value.lighting.warmth, -1, 1);
  const warmColor = new THREE.Color().setRGB(1 + Math.min(0, warmth * 0.25), 0.94 - Math.abs(warmth) * 0.08, 0.87 - Math.max(0, warmth * 0.3));
  keyLight.color.copy(warmColor); keyLight.intensity = value.lighting.key * 2;
  keyLight.position.set(-5.5, 7.2, -6.2);
  fillLight.intensity = value.lighting.fill * 0.4;
  fillLight.color.setRGB(0.55 - Math.min(0, warmth) * 0.15, 0.67, 0.84 + Math.min(0, warmth) * 0.15);
  rimLight.intensity = value.lighting.rim * 0.6;
  stageLight.color.copy(warmColor); stageLight.intensity = value.lighting.spot * 20;
  renderer.setClearAlpha((value.background.transparent || value.background.kind === 'Transparent') ? 0 : 1);
  scene.background = value.background.transparent ? null : new THREE.Color(value.background.color);
  const imageKey = JSON.stringify(value.background.image);
  if (imageKey !== backgroundKey) {
    backgroundKey = imageKey;
    const generation = ++backgroundGeneration;
    scene.environment = null;
    backgroundTexture?.dispose(); backgroundTexture = null;
    panoramaEnvironment?.dispose(); panoramaEnvironment = null;
    if (value.background.image) {
      const url = new URL(value.background.image.url, location.origin);
      if (url.origin === location.origin && /^\/scene-assets\/[A-Za-z0-9-]{16,128}$/.test(url.pathname)) {
        void (async () => { try {
          const texture = await new THREE.TextureLoader().loadAsync(url.href);
          if (stopped || generation !== backgroundGeneration) texture.dispose();
          else { texture.colorSpace = THREE.SRGBColorSpace; backgroundTexture = texture; }
        } catch (error) { if (generation === backgroundGeneration) { backgroundKey = ''; retryEnvironmentLoad(); } console.error('Background load failed', error); } })();
      }
    }
  }
  const nextHdrKey = JSON.stringify(value.background.hdr);
  if (nextHdrKey !== hdrKey) {
    hdrKey = nextHdrKey;
    const generation = ++hdrGeneration;
    hdrFailed = false;
    scene.environment = null;
    hdrTexture?.dispose(); hdrTexture = null;
    hdrEnvironment?.dispose(); hdrEnvironment = null;
    if (value.background.hdr) {
      const url = new URL(value.background.hdr.url, location.origin);
      if (url.origin === location.origin && /^\/scene-assets\/[A-Za-z0-9-]{16,128}$/.test(url.pathname)) {
        void (async () => {
          let texture: THREE.DataTexture | null = null;
          let environment: THREE.WebGLRenderTarget | null = null;
          try {
            texture = await new HDRLoader().loadAsync(url.href);
            if (stopped || generation !== hdrGeneration) return;
            texture.mapping = THREE.EquirectangularReflectionMapping;
            environment = pmrem.fromEquirectangular(texture);
            if (stopped || generation !== hdrGeneration) return;
            hdrTexture = texture; hdrEnvironment = environment;
            texture = null; environment = null;
          } catch (error) {
            if (generation === hdrGeneration) { hdrFailed = true; retryEnvironmentLoad(); }
            console.error('HDR environment load failed', error);
          } finally { texture?.dispose(); environment?.dispose(); }
        })();
      }
    }
  }
  const nextCubeKey = JSON.stringify(value.background.cube);
  if (nextCubeKey !== cubeKey) {
    cubeKey = nextCubeKey;
    const generation = ++cubeGeneration;
    cubeFailed = false;
    scene.environment = null;
    cubeTexture?.dispose(); cubeTexture = null;
    if (value.background.cube?.length === 6) {
      const urls = value.background.cube.map(asset => new URL(asset.url, location.origin));
      if (urls.every(url => url.origin === location.origin && /^\/scene-assets\/[A-Za-z0-9-]{16,128}$/.test(url.pathname))) {
        const texture = new THREE.CubeTextureLoader().load(urls.map(url => url.href), () => {
          if (stopped || generation !== cubeGeneration) { texture.dispose(); return; }
          texture.colorSpace = THREE.SRGBColorSpace;
          cubeTexture = texture;
        }, undefined, error => {
          texture.dispose();
          if (generation === cubeGeneration) { cubeFailed = true; retryEnvironmentLoad(); }
          console.error('Cube skybox load failed', error);
        });
      }
    }
  }
 }


function update(value: EnvironmentState, weatherAmbient: number): void {
    const background = value.background;
    ambient.intensity = value.lighting.ambient * 0.35 * weatherAmbient;
    if (background.useEnvironment && !background.useHdrEnvironment && !background.useCubeEnvironment &&
        (background.kind != null || background.panorama) && backgroundTexture && !panoramaEnvironment)
      panoramaEnvironment = pmrem.fromEquirectangular(backgroundTexture);
    if (backgroundTexture) {
      const mapping = (background.kind === 'Panorama' || background.kind !== 'Image' && background.panorama) ? THREE.EquirectangularReflectionMapping : THREE.UVMapping;
      if (backgroundTexture.mapping !== mapping) { backgroundTexture.mapping = mapping; backgroundTexture.needsUpdate = true; }
    }
    scene.background = background.transparent || background.kind === 'Transparent' ? null :
      background.kind === 'Solid' ? backgroundColor.set(background.color) :
      background.kind === 'Hdr' ? hdrTexture : background.kind === 'Cube' ? cubeTexture :
      background.kind === 'Image' || background.kind === 'Panorama' ? backgroundTexture :
      background.showHdrBackground ? hdrTexture : background.showCubeBackground ? cubeTexture : backgroundTexture ?? backgroundColor.set(background.color);
    scene.backgroundRotation.y = THREE.MathUtils.degToRad(background.rotation);
    scene.backgroundIntensity = background.brightness;
    scene.environment = !background.useEnvironment ? null : background.useHdrEnvironment
      ? hdrEnvironment?.texture ?? null : background.useCubeEnvironment ? cubeTexture : background.kind != null || background.panorama ? panoramaEnvironment?.texture ?? null : null;
    scene.environmentRotation.y = THREE.MathUtils.degToRad(background.rotation);
    scene.environmentIntensity = background.environmentIntensity;
}
function resetFailures(): void {
  environmentRetryCount = 0; environmentDesiredAssets = '';
  if (hdrFailed) { hdrKey = ''; hdrFailed = false; }
  if (cubeFailed) { cubeKey = ''; cubeFailed = false; }
}
function dispose(): void {
  stopped = true;
  if (environmentRetry) clearTimeout(environmentRetry);
  backgroundTexture?.dispose(); panoramaEnvironment?.dispose(); hdrTexture?.dispose(); hdrEnvironment?.dispose(); cubeTexture?.dispose(); pmrem.dispose();
  scene.remove(ambient, keyLight, fillLight, rimLight, stageLight);
}
return { apply: applyEnvironment, update, resetFailures, dispose };
}
