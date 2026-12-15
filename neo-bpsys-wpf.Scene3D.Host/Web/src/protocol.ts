/** Protocol 1 uses the existing right-handed Y-up scene coordinates. WPF FOV is horizontal. */
export type Vec3 = [number, number, number];
export interface Asset {
  url: string;
  revision: string;
  /** Explicit loader contract; never inferred from the opaque authorized URL. */
  format: 'gltf' | 'pmx' | 'image';
  calibration?: { modelScaleMultiplier: number; modelYOffset: number; modelYawOffset: number };
  /** Maps every glTF relative resource URI to an authorized host URL. */
  resources: Record<string, string>;
}
export interface Camera {
  sampledAt: number;
  position: Vec3;
  lookDirection: Vec3;
  upDirection: Vec3;
  horizontalFov: number;
  shotDofMode?: 'Inherit' | 'Off' | 'Auto' | 'Manual' | null;
  shotTarget?: 'Survivor1' | 'Survivor2' | 'Survivor3' | 'Survivor4' | 'Hunter' | 'Survivors' | 'Lineup' | 'Point' | null;
  shotFocusPoint?: Vec3 | null;
}
export interface Character {
  slot: number;
  generation: number;
  model: Asset | null;
  position: Vec3;
  yaw: number;
  scale: number;
  animation: { clipIndex: number; startedAt: number; speed: number; playing: boolean };
  entrance: { eventId: string | null; startedAt: number; duration: number; effect: 'BurnDissolve' | 'Rise' | 'Fade' | 'Scale' | 'Direct'; easing: 'Linear' | 'SineInOut' | 'CubicInOut'; clipIndex: number; playAnimation: boolean } | null;
}
export interface WeatherLayer {
  rain: number; snow: number; fallSpeed: number; windX: number; windZ: number; ambientMultiplier: number; fogDensity: number;
}
export interface Weather { from: WeatherLayer; to: WeatherLayer; startedAt: number; duration: number; seed: number; phaseX: number; phaseY: number; phaseZ: number }
export interface State {
  interaction: { movementSpeed: number };
  sceneVisible: boolean;
  sceneUnavailable: boolean;
  scene: Asset | null;
  sceneTransform: { position: Vec3; rotation: Vec3; scale: number };
  characters: Character[];
  camera: Camera;
  cameraCut: number;
  cameraFade: { startedAt: number; duration: number; easing: string; samples: number[] } | null;
  lighting: { ambient: number; key: number; fill: number; rim: number; spot: number; warmth: number };
  rendering: { lightingMode: 'Auto' | 'Custom' | 'Native' | 'Mixed'; lights: { id: string; name: string; type: 'Ambient' | 'Hemisphere' | 'Directional' | 'Point' | 'Spot'; enabled: boolean; color: string; groundColor: string; intensity: number; position: Vec3; target: Vec3; distance: number; decay: number; angle: number; penumbra: number; castShadow: boolean }[]; nativeLightOverrides: { id: string; name: string; type: 'Ambient' | 'Hemisphere' | 'Directional' | 'Point' | 'Spot'; enabled: boolean; color: string; groundColor: string; intensity: number; position: Vec3; target: Vec3; distance: number; decay: number; angle: number; penumbra: number; castShadow: boolean }[]; nativeLights: { id: string; name: string; type: 'Ambient' | 'Hemisphere' | 'Directional' | 'Point' | 'Spot'; enabled: boolean; color: string; groundColor: string; intensity: number; position: Vec3; target: Vec3; distance: number; decay: number; angle: number; penumbra: number; castShadow: boolean }[]; shadowsEnabled: boolean; shadowMapSize: number; shadowBias: number; shadowNormalBias: number; shadowRadius: number; shadowIntensity: number; shadowCoverage: number; shadowCenterMode: 'Auto' | 'Manual'; shadowCenter: Vec3; shadowNear: number; shadowFar: number; fogMode: 'None' | 'Linear' | 'Exponential'; fogColor: string; fogNear: number; fogFar: number; fogDensity: number; toneMapping: 'None' | 'Linear' | 'Reinhard' | 'Cineon' | 'ACESFilmic' | 'AgX' | 'Neutral'; exposure: number; contrast: number; saturation: number; colorTemperature: number; hueShift: number; vignetteEnabled: boolean; vignetteStrength: number; vignetteRadius: number; vignetteSoftness: number; bloomEnabled: boolean; bloomStrength: number; bloomThreshold: number; bloomRadius: number; aoEnabled: boolean; aoIntensity: number; aoRadius: number; dofEnabled: boolean; dofFocusDistance: number; dofAperture: number; dofMaxBlur: number; dofAutoFocus: boolean; dofFocusMode: 'Manual' | 'ShotTarget' | 'Survivors' | 'Lineup' | 'Slot' | 'CustomPoint'; dofFocusSlot: number | null; dofFocusPoint: Vec3 };
  weather: Weather;
  background: { kind?: 'Solid' | 'Transparent' | 'Image' | 'Panorama' | 'Cube' | 'Hdr' | null; color: string; transparent: boolean; image: Asset | null; panorama: boolean; useEnvironment: boolean; rotation: number; brightness: number; environmentIntensity: number; hdr: Asset | null; useHdrEnvironment: boolean; showHdrBackground: boolean; cube: Asset[] | null; useCubeEnvironment: boolean; showCubeBackground: boolean };
  quality: { previewFps: number; outputFps: number; previewPixelRatio: number; outputPixelRatio: number; previewPreset: RenderQualityPreset; outputPreset: RenderQualityPreset; previewCustom: CustomRenderQuality; outputCustom: CustomRenderQuality };
}
export type RenderQualityPreset = 'Performance' | 'Balanced' | 'Quality' | 'Extreme' | 'Custom';
export interface CustomRenderQuality { shadowMapSize: number; shadowLightLimit: number; aoSamples: number; aoDenoiseSamples: number; postProcessingScale: number; bloomAllowed: boolean; dofAllowed: boolean; pointShadowAllowed: boolean }
export interface Snapshot {
  type: 'snapshot'; protocolVersion: 1; revision: number; serverTime: number; state: State;
}
