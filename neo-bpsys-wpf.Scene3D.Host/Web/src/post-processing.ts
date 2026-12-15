import * as THREE from 'three';
import { EffectComposer } from 'three/examples/jsm/postprocessing/EffectComposer.js';
import { RenderPass } from 'three/examples/jsm/postprocessing/RenderPass.js';
import { UnrealBloomPass } from 'three/examples/jsm/postprocessing/UnrealBloomPass.js';
import { OutputPass } from 'three/examples/jsm/postprocessing/OutputPass.js';
import { ShaderPass } from 'three/examples/jsm/postprocessing/ShaderPass.js';
import { GTAOPass } from 'three/examples/jsm/postprocessing/GTAOPass.js';
import { BokehPass } from 'three/examples/jsm/postprocessing/BokehPass.js';
import { OneFactor, ZeroFactor } from 'three';
import type { State } from './protocol';
import type { RenderQualityLimits } from './render-quality';

type RenderSettings = State['rendering'];
type DofUniforms = { focus: { value: number }; aperture: { value: number }; maxblur: { value: number } };

/** Owns the optional linear HDR post-processing path and its GPU targets. */
export class ScenePostProcessing {
  private readonly composer: EffectComposer;
  private readonly bloom: UnrealBloomPass;
  private readonly ao: GTAOPass;
  private readonly dof: BokehPass;
  private readonly grading: ShaderPass;
  private readonly output: ToneMappedOutputPass;
  private width = 1;
  private height = 1;
  private pixelRatio = 1;
  private effectScale = 1;
  private enabled = false;
  private toneMapping: THREE.ToneMapping = THREE.ACESFilmicToneMapping;

  constructor(private readonly renderer: THREE.WebGLRenderer, scene: THREE.Scene, camera: THREE.Camera) {
    if (!renderer.extensions.has('EXT_color_buffer_float')) throw new Error('HDR post-processing render targets are not supported by this WebGL device.');
    const target = new THREE.WebGLRenderTarget(1, 1, { type: THREE.HalfFloatType, format: THREE.RGBAFormat, depthBuffer: true });
    target.texture.colorSpace = THREE.NoColorSpace;
    this.composer = new EffectComposer(renderer, target);
    this.bloom = new UnrealBloomPass(new THREE.Vector2(1, 1), 0.25, 0.4, 1);
    // UnrealBloomPass's additive full-screen blend should add RGB while retaining the scene alpha.
    this.bloom.blendMaterial.blendSrcAlpha = ZeroFactor;
    this.bloom.blendMaterial.blendDstAlpha = OneFactor;
    this.bloom.blendMaterial.needsUpdate = true;
    this.ao = new GTAOPass(scene, camera, 1, 1);
    this.ao.output = GTAOPass.OUTPUT.Default;
    this.dof = new BokehPass(scene, camera, { focus: 8, aperture: 0.0001, maxblur: 0.01 });
    this.grading = new ShaderPass({
      uniforms: { tDiffuse: { value: null }, contrast: { value: 1 }, saturation: { value: 1 }, temperature: { value: 0 }, hueShift: { value: 0 }, vignette: { value: 0 }, vignetteRadius: { value: 0.45 }, vignetteSoftness: { value: 0.42 } },
      vertexShader: 'varying vec2 vUv; void main(){ vUv=uv; gl_Position=projectionMatrix*modelViewMatrix*vec4(position,1.0); }',
      fragmentShader: `uniform sampler2D tDiffuse; uniform float contrast; uniform float saturation; uniform float temperature; uniform float hueShift; uniform float vignette; uniform float vignetteRadius; uniform float vignetteSoftness; varying vec2 vUv;
        void main(){ vec4 c=texture2D(tDiffuse,vUv); float l=dot(c.rgb,vec3(0.2126,0.7152,0.0722)); vec3 rgb=mix(vec3(l),c.rgb,saturation);
        rgb=(rgb-vec3(0.18))*contrast+vec3(0.18); rgb*=vec3(1.0+0.12*temperature,1.0,1.0-0.12*temperature);
        float h=hueShift*6.28318530718; vec3 axis=normalize(vec3(1.0)); rgb=rgb*cos(h)+cross(axis,rgb)*sin(h)+axis*dot(axis,rgb)*(1.0-cos(h));
        float d=distance(vUv,vec2(0.5)); float edge=smoothstep(vignetteRadius,min(1.42,vignetteRadius+vignetteSoftness),d); rgb*=1.0-vignette*edge; gl_FragColor=vec4(rgb,c.a); }`
    });
    this.output = new ToneMappedOutputPass();
    this.composer.addPass(new RenderPass(scene, camera));
    this.composer.addPass(this.ao);
    this.composer.addPass(this.dof);
    this.composer.addPass(this.bloom);
    this.composer.addPass(this.grading);
    this.composer.addPass(this.output);
    this.resize(1, 1, 1, 1);
  }

  configure(settings: RenderSettings, transparent: boolean, quality: RenderQualityLimits, dofOverride?: boolean): void {
    this.ao.enabled = settings.aoEnabled && quality.aoAllowed;
    this.ao.blendIntensity = settings.aoIntensity;
    this.ao.updateGtaoMaterial({ radius: settings.aoRadius });
    this.ao.updateGtaoMaterial({ samples: quality.aoSamples });
    this.ao.updatePdMaterial({ samples: quality.aoDenoiseSamples });
    const dofEnabled = (dofOverride ?? settings.dofEnabled) && quality.dofAllowed && !transparent;
    this.dof.enabled = dofEnabled;
    const dofUniforms = this.dof.uniforms as DofUniforms;
    dofUniforms.focus.value = settings.dofFocusDistance;
    dofUniforms.aperture.value = settings.dofAperture;
    dofUniforms.maxblur.value = settings.dofMaxBlur;
    this.enabled = this.ao.enabled || dofEnabled || (settings.bloomEnabled && quality.bloomAllowed) || settings.contrast !== 1 || settings.saturation !== 1 || settings.colorTemperature !== 0 || settings.hueShift !== 0 || settings.vignetteEnabled;
    this.bloom.enabled = settings.bloomEnabled && quality.bloomAllowed;
    this.bloom.strength = settings.bloomStrength;
    this.bloom.threshold = settings.bloomThreshold;
    this.bloom.radius = settings.bloomRadius;
    this.grading.enabled = settings.contrast !== 1 || settings.saturation !== 1 || settings.colorTemperature !== 0 || settings.hueShift !== 0 || settings.vignetteEnabled;
    this.grading.uniforms.contrast.value = settings.contrast;
    this.grading.uniforms.saturation.value = settings.saturation;
    this.grading.uniforms.temperature.value = settings.colorTemperature;
    this.grading.uniforms.hueShift.value = settings.hueShift;
    this.grading.uniforms.vignette.value = settings.vignetteEnabled ? settings.vignetteStrength : 0;
    this.grading.uniforms.vignetteRadius.value = settings.vignetteRadius;
    this.grading.uniforms.vignetteSoftness.value = settings.vignetteSoftness;
    this.toneMapping = toneMappingValue(settings.toneMapping);
    this.output.toneMapping = this.toneMapping;
    this.renderer.toneMappingExposure = settings.exposure;
    // Scene materials stay in linear HDR while the composer is active. The output pass applies tone mapping once.
    this.renderer.toneMapping = this.enabled ? THREE.NoToneMapping : this.toneMapping;
  }

  resize(width: number, height: number, pixelRatio: number, effectScale: number): void {
    width = Math.max(1, Math.floor(width)); height = Math.max(1, Math.floor(height));
    pixelRatio = THREE.MathUtils.clamp(pixelRatio, 0.25, 2);
    if (width === this.width && height === this.height && pixelRatio === this.pixelRatio && effectScale === this.effectScale) return;
    this.width = width; this.height = height; this.pixelRatio = pixelRatio; this.effectScale = effectScale;
    effectScale = THREE.MathUtils.clamp(effectScale, 0.5, 1);
    this.composer.setPixelRatio(pixelRatio);
    this.composer.setSize(width, height);
    const effectWidth = Math.max(1, Math.floor(width * pixelRatio * effectScale));
    const effectHeight = Math.max(1, Math.floor(height * pixelRatio * effectScale));
    this.ao.setSize(effectWidth, effectHeight);
    this.dof.setSize(effectWidth, effectHeight);
    this.bloom.setSize(effectWidth, effectHeight);
  }

  render(delta: number): void {
    if (this.enabled) this.composer.render(delta);
  }

  get isEnabled(): boolean { return this.enabled; }
  get isDofEnabled(): boolean { return this.dof.enabled; }

  setFocusDistance(distance: number): void {
    (this.dof.uniforms as DofUniforms).focus.value = THREE.MathUtils.clamp(distance, 0.1, 5000);
  }

  dispose(): void { this.composer.dispose(); this.ao.dispose(); this.dof.dispose(); }
}

class ToneMappedOutputPass extends OutputPass {
  toneMapping: THREE.ToneMapping = THREE.ACESFilmicToneMapping;
  override render(renderer: THREE.WebGLRenderer, writeBuffer: THREE.WebGLRenderTarget, readBuffer: THREE.WebGLRenderTarget, deltaTime: number, maskActive: boolean): void {
    const original = renderer.toneMapping;
    renderer.toneMapping = this.toneMapping;
    super.render(renderer, writeBuffer, readBuffer, deltaTime, maskActive);
    renderer.toneMapping = original;
  }
}

function toneMappingValue(value: RenderSettings['toneMapping']): THREE.ToneMapping {
  return ({ None: THREE.NoToneMapping, Linear: THREE.LinearToneMapping, Reinhard: THREE.ReinhardToneMapping,
    Cineon: THREE.CineonToneMapping, ACESFilmic: THREE.ACESFilmicToneMapping, AgX: THREE.AgXToneMapping,
    Neutral: THREE.NeutralToneMapping } as const)[value];
}
