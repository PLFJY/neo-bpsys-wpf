import * as THREE from 'three';
import type { CharacterInstance } from './characters';

/** Samples skeleton clips and an independent entrance transform using the authority clock. */
export function renderCharacter(instance: CharacterInstance, now: number): void {
    const value = instance.state;
    const root = instance.transformRoot;
    root.visible = !value.entrance?.eventId || value.entrance.startedAt > 0 && now >= value.entrance.startedAt;
    root.position.fromArray(value.position);
    root.rotation.y = THREE.MathUtils.degToRad(value.yaw);
    root.scale.setScalar(value.scale);
    let progress = 1;
    if (value.entrance) {
      const raw = THREE.MathUtils.clamp((now - value.entrance.startedAt) / Math.max(1, value.entrance.duration), 0, 1);
      progress = value.entrance.easing === 'SineInOut' ? (1 - Math.cos(Math.PI * raw)) / 2 :
        value.entrance.easing === 'CubicInOut' ? (raw < 0.5 ? 4 * raw * raw * raw : 1 - Math.pow(-2 * raw + 2, 3) / 2) : raw;
      if (value.entrance.effect === 'Rise') root.position.y -= (1 - progress) * 2;
      if (value.entrance.effect === 'Scale') root.scale.multiplyScalar(progress);
    }
    for (const [material, original] of instance.materials) material.opacity = original.opacity;
    const burnProgress = value.entrance?.effect === 'BurnDissolve' ? progress : 1;
    for (const original of instance.materials.values()) if (original.burn) {
      original.burn.progress.value = burnProgress;
      original.burn.baseY.value = value.position[1] + (value.model?.calibration?.modelYOffset ?? 0) * value.scale;
      original.burn.height.value = 1.7 * (value.model?.calibration?.modelScaleMultiplier ?? 1) * value.scale;
    }
    const entrance = value.entrance;
    const entranceClip = entrance?.playAnimation && entrance.startedAt > 0 && now >= entrance.startedAt &&
      now < entrance.startedAt + entrance.duration && entrance.clipIndex >= 0
      ? instance.lease.clips[entrance.clipIndex] : undefined;
    const clip = entranceClip ?? instance.lease.clips[value.animation.clipIndex] ?? instance.lease.clips[0];
    const startedAt = entranceClip ? entrance!.startedAt : value.animation.startedAt;
    const animationKey = JSON.stringify([clip?.uuid, startedAt, !!entranceClip, value.animation.playing]);
    if (animationKey !== instance.animationKey) {
      instance.animationKey = animationKey; instance.mixer.stopAllAction();
      if (clip && value.animation.playing) {
        const action = instance.mixer.clipAction(clip);
        action.reset();
        action.setLoop(entranceClip ? THREE.LoopOnce : THREE.LoopRepeat, entranceClip ? 1 : Infinity);
        action.clampWhenFinished = !!entranceClip;
        action.play();
      }
    }
    if (value.animation.playing) instance.mixer.setTime(Math.max(0, (now - startedAt) / 1000) * value.animation.speed);
    const alpha = value.entrance?.effect === 'Fade' ? progress : 1;
    for (const [material, original] of instance.materials) {
      material.opacity *= alpha;
      const transparent = original.transparent || alpha < 1;
      if (material.transparent !== transparent) { material.transparent = transparent; material.needsUpdate = true; }
      material.depthWrite = alpha < 1 ? false : original.depthWrite;
    }
}
