import * as THREE from 'three';
import type { Camera } from './protocol';

/** Private viewport representation of a camera pose, independent of the observer. */
export class CameraPoseHelper {
  private readonly camera = new THREE.PerspectiveCamera(45, 1, 0.1, 5);
  private readonly frustum = new THREE.CameraHelper(this.camera);
  private readonly body = new THREE.Mesh(
    new THREE.BoxGeometry(0.35, 0.22, 0.45),
    new THREE.MeshBasicMaterial({ color: 0xffd36e, wireframe: true })
  );
  private readonly direction = new THREE.Vector3();
  private readonly target = new THREE.Vector3();

  /** Stable proxy to which the private editor may attach TransformControls. */
  get object(): THREE.Object3D { return this.body; }

  constructor(private readonly scene: THREE.Scene, color = 0xffd36e) {
    this.frustum.userData.editorHelper = true;
    this.body.userData.editorHelper = true;
    this.frustum.layers.set(1);
    this.body.layers.set(1);
    this.body.material.color.setHex(color);
    this.frustum.visible = this.body.visible = false;
    for (const material of Array.isArray(this.frustum.material) ? this.frustum.material : [this.frustum.material]) {
      material.depthTest = false;
      material.depthWrite = false;
    }
    this.frustum.renderOrder = 100;
    scene.add(this.frustum, this.body);
  }

  update(value: Omit<Camera, 'sampledAt'> | null, aspect: number, visible: boolean): void {
    this.frustum.visible = this.body.visible = visible && value !== null;
    if (!visible || !value) return;
    this.camera.position.fromArray(value.position);
    this.camera.up.fromArray(value.upDirection);
    this.direction.fromArray(value.lookDirection);
    this.target.copy(this.camera.position).add(this.direction);
    this.camera.lookAt(this.target);
    this.camera.aspect = Math.max(0.01, aspect);
    this.camera.fov = THREE.MathUtils.radToDeg(2 * Math.atan(
      Math.tan(THREE.MathUtils.degToRad(value.horizontalFov) / 2) / this.camera.aspect
    ));
    this.camera.updateProjectionMatrix();
    this.camera.updateMatrixWorld(true);
    this.frustum.update();
    this.body.position.copy(this.camera.position);
    this.body.quaternion.copy(this.camera.quaternion);
  }

  dispose(): void {
    this.scene.remove(this.frustum, this.body);
    this.frustum.dispose();
    this.body.geometry.dispose();
    this.body.material.dispose();
  }
}
