import * as THREE from 'three';
import type { Weather, WeatherLayer } from './protocol';

/** Deterministic world-space precipitation, using fixed buffers and a shared clock. */
export class WeatherRenderer {
  private readonly count: number;
  private readonly seeds: Float32Array;
  private readonly rainPositions: Float32Array;
  private readonly snowPositions: Float32Array;
  private readonly rainGeometry = new THREE.BufferGeometry();
  private readonly snowGeometry = new THREE.BufferGeometry();
  private readonly rainMaterial = new THREE.LineBasicMaterial({ color: 0xb6cee1, transparent: true, opacity: 0.48, depthWrite: false });
  private readonly snowMaterial = new THREE.PointsMaterial({ color: 0xf0f6ff, size: 0.12, sizeAttenuation: true, transparent: true, opacity: 0.8, depthWrite: false });
  private readonly rain: THREE.LineSegments;
  private readonly snow: THREE.Points;
  private readonly fog = new THREE.FogExp2(0xa9b7c3, 0);
  private seed = -1;

  constructor(private readonly scene: THREE.Scene, preview: boolean) {
    this.count = preview ? 700 : 1600;
    this.seeds = new Float32Array(this.count * 4);
    this.rainPositions = new Float32Array(this.count * 6);
    this.snowPositions = new Float32Array(this.count * 3);
    this.rainGeometry.setAttribute('position', new THREE.BufferAttribute(this.rainPositions, 3).setUsage(THREE.DynamicDrawUsage));
    this.snowGeometry.setAttribute('position', new THREE.BufferAttribute(this.snowPositions, 3).setUsage(THREE.DynamicDrawUsage));
    this.rain = new THREE.LineSegments(this.rainGeometry, this.rainMaterial);
    this.snow = new THREE.Points(this.snowGeometry, this.snowMaterial);
    this.rain.frustumCulled = false; this.snow.frustumCulled = false;
    scene.add(this.rain, this.snow);
  }

  private setSeed(seed: number): void {
    if (seed === this.seed) return;
    this.seed = seed;
    let random = seed >>> 0;
    for (let i = 0; i < this.seeds.length; i++) {
      random = (Math.imul(random, 1664525) + 1013904223) >>> 0;
      this.seeds[i] = random / 4294967296;
    }
  }

  /** Applies the weather influence and updates particles; returns the ambient light multiplier. */
  update(weather: Weather, now: number, particleQuality: number): number {
    this.setSeed(weather.seed);
    const raw = THREE.MathUtils.clamp((now - weather.startedAt) / Math.max(1, weather.duration), 0, 1);
    const t = raw * raw * (3 - 2 * raw);
    const mix = (key: keyof WeatherLayer) => THREE.MathUtils.lerp(weather.from[key], weather.to[key], t);
    const rainIntensity = THREE.MathUtils.clamp(mix('rain'), 0, 1);
    const snowIntensity = THREE.MathUtils.clamp(mix('snow'), 0, 1);
    const windX = mix('windX'), windZ = mix('windZ');
    const elapsed = Math.max(0, (now - weather.startedAt) / 1000);
    const duration = Math.max(0.001, weather.duration / 1000), during = Math.min(elapsed, duration);
    const fraction = during / duration;
    const integral = duration * (fraction ** 3 - 0.5 * fraction ** 4);
    const phase = (key: 'fallSpeed' | 'windX' | 'windZ', initial: number) => initial + weather.from[key] * during +
      (weather.to[key] - weather.from[key]) * integral + weather.to[key] * (elapsed - during);
    const phaseX = phase('windX', weather.phaseX), phaseY = phase('fallSpeed', weather.phaseY), phaseZ = phase('windZ', weather.phaseZ);
    const capacity = Math.floor(this.count * THREE.MathUtils.clamp(particleQuality, 0.05, 1));
    const rainCount = Math.floor(capacity * rainIntensity);
    const snowCount = Math.floor(capacity * snowIntensity);
    const wrap = (v: number, extent: number) => ((v % extent) + extent) % extent;
    for (let i = 0; i < Math.max(rainCount, snowCount); i++) {
      const s = i * 4, x = wrap(this.seeds[s] * 100 + phaseX, 100) - 50;
      const z = wrap(this.seeds[s + 1] * 100 + phaseZ, 100) - 50;
      const y = wrap(this.seeds[s + 2] * 28 - phaseY * (0.75 + this.seeds[s + 3] * 0.5), 28) - 1;
      if (i < rainCount) {
        const r = i * 6; this.rainPositions[r] = x; this.rainPositions[r + 1] = y; this.rainPositions[r + 2] = z;
        this.rainPositions[r + 3] = x - windX * 0.035; this.rainPositions[r + 4] = y + 0.45; this.rainPositions[r + 5] = z - windZ * 0.035;
      }
      if (i < snowCount) {
        const n = i * 3; this.snowPositions[n] = x + Math.sin(now / 1250 + this.seeds[s + 3] * 12) * 0.4;
        this.snowPositions[n + 1] = y; this.snowPositions[n + 2] = z;
      }
    }
    this.rainGeometry.setDrawRange(0, rainCount * 2); this.snowGeometry.setDrawRange(0, snowCount);
    this.rain.visible = rainCount > 0; this.snow.visible = snowCount > 0;
    if (rainCount) this.rainGeometry.attributes.position.needsUpdate = true;
    if (snowCount) this.snowGeometry.attributes.position.needsUpdate = true;
    const density = mix('fogDensity');
    this.fog.density = density;
    this.scene.fog = density > 0.000001 ? this.fog : null;
    return mix('ambientMultiplier');
  }

  /** Releases GPU resources. */
  dispose(): void {
    this.scene.remove(this.rain, this.snow);
    if (this.scene.fog === this.fog) this.scene.fog = null;
    this.rainGeometry.dispose(); this.snowGeometry.dispose();
    this.rainMaterial.dispose(); this.snowMaterial.dispose();
  }
}
