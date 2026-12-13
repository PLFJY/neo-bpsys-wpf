/** Protocol 1 uses the existing right-handed Y-up scene coordinates. WPF FOV is horizontal. */
export type Vec3 = [number, number, number];
export interface Asset {
  url: string;
  revision: string;
  /** Maps every glTF relative resource URI to an authorized host URL. */
  resources: Record<string, string>;
}
export interface Camera {
  sampledAt: number;
  position: Vec3;
  lookDirection: Vec3;
  upDirection: Vec3;
  horizontalFov: number;
}
export interface Character {
  slot: number;
  model: Asset | null;
  position: Vec3;
  yaw: number;
  scale: number;
  animation: { clipIndex: number; startedAt: number; speed: number; playing: boolean };
  entrance: { startedAt: number; duration: number } | null;
}
export interface State {
  interaction: { movementSpeed: number };
  sceneVisible: boolean;
  scene: Asset | null;
  characters: Character[];
  camera: Camera;
  lighting: { ambient: number; key: number; fill: number; rim: number; spot: number; warmth: number };
  background: { color: string; transparent: boolean; image: Asset | null };
  quality: { previewFps: number; outputFps: number; previewPixelRatio: number; outputPixelRatio: number };
}
export interface Snapshot {
  type: 'snapshot'; protocolVersion: 1; revision: number; serverTime: number; state: State;
}
