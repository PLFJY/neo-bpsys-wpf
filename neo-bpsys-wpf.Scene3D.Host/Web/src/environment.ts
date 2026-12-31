import * as THREE from 'three';
import { HDRLoader } from 'three/examples/jsm/loaders/HDRLoader.js';
import type { State } from './protocol';

export type EffectiveRendering = State['rendering'] & { shadowLightLimit: number; pointShadowAllowed: boolean };
export type EnvironmentState = Omit<Pick<State, 'lighting' | 'rendering' | 'background' | 'weather'>, 'rendering'> & { rendering: EffectiveRendering };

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
const customLights = new Map<string, THREE.Light>();
let shadowsEnabled = false;
let fogKey = '';
function isEditorHelper(object: THREE.Object3D): boolean {
  for (let current: THREE.Object3D | null = object; current; current = current.parent)
    if (current.userData.editorHelper === true) return true;
  return false;
}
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
  const settings = value.rendering;
  const nativeVisible = settings.lightingMode !== 'Custom';
  const legacyVisible = settings.lightingMode !== 'Native' && settings.lights.length === 0;
  ambient.visible = legacyVisible; keyLight.visible = legacyVisible; fillLight.visible = legacyVisible; rimLight.visible = legacyVisible; stageLight.visible = legacyVisible;
  renderer.shadowMap.enabled = settings.shadowsEnabled;
  renderer.shadowMap.type = THREE.PCFSoftShadowMap;
  if (shadowsEnabled !== settings.shadowsEnabled) {
    shadowsEnabled = settings.shadowsEnabled;
    scene.traverse(object => {
      if (!(object instanceof THREE.Mesh)) return;
      const excluded = isEditorHelper(object);
      const materials = Array.isArray(object.material) ? object.material : [object.material];
      object.castShadow = settings.shadowsEnabled && !excluded && materials.some(material => !material.transparent && material.opacity >= 0.999);
      object.receiveShadow = settings.shadowsEnabled && !excluded;
    });
  }
  const shadowSize = Math.min(settings.shadowMapSize, renderer.capabilities.maxTextureSize);
  keyLight.castShadow = settings.shadowsEnabled;
  keyLight.shadow.mapSize.set(shadowSize, shadowSize);
  keyLight.shadow.bias = settings.shadowBias;
  keyLight.shadow.normalBias = settings.shadowNormalBias;
  keyLight.shadow.radius = settings.shadowRadius;
  keyLight.shadow.intensity = settings.shadowIntensity;
  keyLight.shadow.camera.left = -settings.shadowCoverage / 2;
  keyLight.shadow.camera.right = settings.shadowCoverage / 2;
  keyLight.shadow.camera.top = settings.shadowCoverage / 2;
  keyLight.shadow.camera.bottom = -settings.shadowCoverage / 2;
  keyLight.shadow.camera.updateProjectionMatrix();
  keyLight.shadow.camera.near = 0.1;
  keyLight.shadow.camera.far = 500;
  const desired = new Set<string>();
  let shadowCount = 0;
  for (const spec of settings.lights) {
    if (!spec.enabled || settings.lightingMode === 'Native') continue;
    desired.add(spec.id);
    let light = customLights.get(spec.id);
    if (!light) {
      switch (spec.type) {
        case 'Ambient': light = new THREE.AmbientLight(); break;
        case 'Hemisphere': light = new THREE.HemisphereLight(); break;
        case 'Point': light = new THREE.PointLight(); break;
        case 'Spot': light = new THREE.SpotLight(); break;
        default: light = new THREE.DirectionalLight(); break;
      }
      light.name = spec.name; scene.add(light); customLights.set(spec.id, light);
      if (light instanceof THREE.DirectionalLight || light instanceof THREE.SpotLight) scene.add(light.target);
    }
    light.visible = true; light.name = spec.name; light.color.set(spec.color); light.intensity = spec.intensity;
    if (light instanceof THREE.HemisphereLight) light.groundColor.set(spec.groundColor);
    if ('position' in light) light.position.fromArray(spec.position);
    if (light instanceof THREE.PointLight || light instanceof THREE.SpotLight) { light.distance = spec.distance; light.decay = spec.decay; }
    if (light instanceof THREE.SpotLight) { light.angle = THREE.MathUtils.degToRad(spec.angle); light.penumbra = spec.penumbra; light.target.position.fromArray(spec.target); }
    if (light instanceof THREE.DirectionalLight) light.target.position.fromArray(spec.target);
    if (light instanceof THREE.DirectionalLight || light instanceof THREE.SpotLight || light instanceof THREE.PointLight) {
      const pointLight = light instanceof THREE.PointLight;
      light.castShadow = settings.shadowsEnabled && spec.castShadow && shadowCount < settings.shadowLightLimit && (!pointLight || settings.pointShadowAllowed);
      if (light.castShadow) shadowCount++;
      light.shadow.mapSize.set(shadowSize, shadowSize); light.shadow.bias = settings.shadowBias;
      light.shadow.normalBias = settings.shadowNormalBias; light.shadow.radius = settings.shadowRadius; light.shadow.intensity = settings.shadowIntensity;
      light.shadow.camera.near = settings.shadowNear; light.shadow.camera.far = settings.shadowFar;
      if (light instanceof THREE.DirectionalLight) {
        light.shadow.camera.left = -settings.shadowCoverage / 2; light.shadow.camera.right = settings.shadowCoverage / 2;
        light.shadow.camera.top = settings.shadowCoverage / 2; light.shadow.camera.bottom = -settings.shadowCoverage / 2;
        light.shadow.camera.updateProjectionMatrix();
      }
    }
  }
  for (const [id, light] of customLights) {
    if (desired.has(id)) continue;
    scene.remove(light);
    if (light instanceof THREE.DirectionalLight || light instanceof THREE.SpotLight) scene.remove(light.target);
    light.dispose?.(); customLights.delete(id);
  }
  renderer.toneMapping = ({ None: THREE.NoToneMapping, Linear: THREE.LinearToneMapping, Reinhard: THREE.ReinhardToneMapping,
    Cineon: THREE.CineonToneMapping, ACESFilmic: THREE.ACESFilmicToneMapping, AgX: THREE.AgXToneMapping, Neutral: THREE.NeutralToneMapping } as const)[settings.toneMapping];
  renderer.toneMappingExposure = settings.exposure;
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


function update(value: EnvironmentState, weather: { ambient: number; fogDensity: number }): void {
    const background = value.background;
    ambient.intensity = value.lighting.ambient * 0.35 * weather.ambient;
    const settings = value.rendering;
    const fogDensity = Math.max(0, weather.fogDensity);
    const fogKeyNext = JSON.stringify([settings.fogMode, settings.fogColor, settings.fogNear, settings.fogFar, settings.fogDensity, fogDensity]);
    if (fogKeyNext !== fogKey) {
      fogKey = fogKeyNext;
      if (settings.fogMode === 'Linear') scene.fog = new THREE.Fog(settings.fogColor,
        settings.fogNear, Math.max(settings.fogNear + 0.01, settings.fogFar / (1 + fogDensity * 100)));
      else if (settings.fogMode === 'Exponential') scene.fog = new THREE.FogExp2(settings.fogColor, settings.fogDensity + fogDensity);
      else scene.fog = fogDensity > 0.000001 ? new THREE.FogExp2(settings.fogColor, fogDensity) : null;
    }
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
return { apply: applyEnvironment, update, resetFailures, getLight: (id: string) => customLights.get(id) ?? null, dispose };
}
