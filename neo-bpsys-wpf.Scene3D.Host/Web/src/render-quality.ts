import type { CustomRenderQuality, RenderQualityPreset } from './protocol';

export interface RenderQualityLimits {
  pixelRatio: number;
  shadowMapSize: number;
  postProcessingScale: number;
  shadowLightLimit: number;
  aoAllowed: boolean;
  aoSamples: number;
  aoDenoiseSamples: number;
  bloomAllowed: boolean;
  dofAllowed: boolean;
  pointShadowAllowed: boolean;
}

const presets: Record<RenderQualityPreset, { preview: RenderQualityLimits; output: RenderQualityLimits }> = {
  Performance: { preview: profile(0.75, 512, 0.5, 0, false, 4, 4, false, false, false), output: profile(1, 512, 0.5, 0, false, 4, 4, false, false, false) },
  Balanced: { preview: profile(1, 1024, 0.75, 1, false, 4, 8, true, false, false), output: profile(1, 1024, 0.75, 1, false, 4, 8, true, false, false) },
  Quality: { preview: profile(1.5, 2048, 0.85, 2, true, 8, 12, true, true, false), output: profile(1.5, 2048, 0.85, 2, true, 8, 12, true, true, false) },
  Extreme: { preview: profile(2, 4096, 1, 4, true, 16, 24, true, true, true), output: profile(2, 4096, 1, 4, true, 16, 24, true, true, true) },
  Custom: { preview: profile(2, 4096, 1, 4, true, 16, 24, true, true, true), output: profile(2, 4096, 1, 4, true, 16, 24, true, true, true) }
};

function profile(pixelRatio: number, shadowMapSize: number, postProcessingScale: number, shadowLightLimit: number,
  aoAllowed: boolean, aoSamples: number, aoDenoiseSamples: number, bloomAllowed: boolean, dofAllowed: boolean, pointShadowAllowed: boolean): RenderQualityLimits {
  return { pixelRatio, shadowMapSize, postProcessingScale, shadowLightLimit, aoAllowed, aoSamples, aoDenoiseSamples, bloomAllowed, dofAllowed, pointShadowAllowed };
}

/** Resolves an independently saved preview/output profile into bounded GPU settings. */
export function renderQuality(preset: RenderQualityPreset, preview: boolean, custom?: CustomRenderQuality): RenderQualityLimits {
  const selected = presets[preset] ?? presets.Custom;
  const limits = preview ? selected.preview : selected.output;
  if (preset !== 'Custom' || !custom) return limits;
  return { ...limits,
    shadowMapSize: [256, 512, 1024, 2048, 4096].includes(custom.shadowMapSize) ? custom.shadowMapSize : 1024,
    postProcessingScale: Number.isFinite(custom.postProcessingScale) ? Math.max(0.5, Math.min(custom.postProcessingScale, 1)) : 0.75,
    shadowLightLimit: Number.isFinite(custom.shadowLightLimit) ? Math.max(0, Math.min(Math.trunc(custom.shadowLightLimit), 8)) : 1,
    aoAllowed: true,
    aoSamples: Number.isFinite(custom.aoSamples) ? Math.max(4, Math.min(Math.trunc(custom.aoSamples), 32)) : 8,
    aoDenoiseSamples: Number.isFinite(custom.aoDenoiseSamples) ? Math.max(4, Math.min(Math.trunc(custom.aoDenoiseSamples), 32)) : 8,
    bloomAllowed: custom.bloomAllowed, dofAllowed: custom.dofAllowed, pointShadowAllowed: custom.pointShadowAllowed };
}
