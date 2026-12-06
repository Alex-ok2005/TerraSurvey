// TerraSurvey 3D viewer (Three.js). Local project coordinates, Z up.
import * as THREE from 'three';
import { OrbitControls } from 'three/addons/controls/OrbitControls.js';

export const CLASS_COLORS = {
  0: [0.62, 0.62, 0.62], 1: [0.75, 0.75, 0.75], 2: [0.66, 0.47, 0.27], 3: [0.55, 0.85, 0.35], 4: [0.25, 0.7, 0.25],
  5: [0.05, 0.45, 0.12], 6: [0.95, 0.35, 0.25], 7: [1.0, 0.0, 0.85], 8: [1.0, 1.0, 0.2], 9: [0.2, 0.45, 1.0],
  10: [0.6, 0.4, 0.6], 11: [0.35, 0.35, 0.38], 13: [0.9, 0.8, 0.3], 14: [1.0, 0.85, 0.0], 15: [0.6, 0.6, 0.2],
  17: [0.6, 0.3, 0.1], 18: [1.0, 0.2, 1.0]
};

const COLOR_MODES = { rgb: 0, elevation: 1, intensity: 2, classification: 3, uniform: 4, deviation: 5, returns: 6 };

const POINT_VS = /* glsl */`
  attribute vec3 color;
  attribute float intensity;
  attribute float cls;
  attribute float ret;
  attribute float sel;
  attribute float dev;
  uniform int uMode;
  uniform float uZMin, uZMax, uIMin, uIMax, uDevRange;
  uniform vec3 uUniform;
  uniform float uClassVis[32];
  uniform vec3 uClassCol[32];
  uniform float uFZMin, uFZMax, uFIMin, uFIMax;
  uniform bool uFirstOnly;
  uniform bool uClipOn;
  uniform int uBoxMode; // 0 off, 1 keep inside, 2 keep outside
  uniform vec3 uBoxMin, uBoxMax;
  uniform bool uPlaneOn; uniform vec4 uPlane;
  uniform bool uSectionOn; uniform vec4 uSection; uniform float uSectionHalf;
  uniform float uSize, uScale;
  uniform bool uOrtho;
  uniform bool uHasColor;
  varying vec3 vColor;

  vec3 ramp(float t) {
    t = clamp(t, 0.0, 1.0);
    vec3 c0 = vec3(0.12, 0.25, 0.85), c1 = vec3(0.1, 0.8, 0.9), c2 = vec3(0.2, 0.8, 0.25), c3 = vec3(0.98, 0.88, 0.15), c4 = vec3(0.9, 0.2, 0.1);
    if (t < 0.25) return mix(c0, c1, t / 0.25);
    if (t < 0.5) return mix(c1, c2, (t - 0.25) / 0.25);
    if (t < 0.75) return mix(c2, c3, (t - 0.5) / 0.25);
    return mix(c3, c4, (t - 0.75) / 0.25);
  }
  vec3 diverging(float d) {
    float t = clamp(d / max(uDevRange, 1e-6), -1.0, 1.0);
    vec3 w = vec3(0.95);
    return t < 0.0 ? mix(w, vec3(0.15, 0.3, 0.95), -t) : mix(w, vec3(0.95, 0.15, 0.1), t);
  }
  void hide() { gl_Position = vec4(2.0, 2.0, 2.0, 1.0); gl_PointSize = 0.0; vColor = vec3(0.0); }

  void main() {
    int c = int(cls + 0.5);
    float classVis = c < 32 ? uClassVis[c] : 1.0;
    if (classVis < 0.5 || position.z < uFZMin || position.z > uFZMax) { hide(); return; }
    float inten = intensity * 65535.0;
    if (inten < uFIMin || inten > uFIMax) { hide(); return; }
    if (uFirstOnly && ret > 1.5) { hide(); return; }
    if (uClipOn) {
      if (uBoxMode != 0) {
        bool inside = all(greaterThanEqual(position, uBoxMin)) && all(lessThanEqual(position, uBoxMax));
        if ((uBoxMode == 1 && !inside) || (uBoxMode == 2 && inside)) { hide(); return; }
      }
      if (uPlaneOn && dot(uPlane.xyz, position) > uPlane.w) { hide(); return; }
      if (uSectionOn && abs(dot(uSection.xyz, position) - uSection.w) > uSectionHalf) { hide(); return; }
    }
    vec3 col;
    if (uMode == 0) col = uHasColor ? color : ramp((position.z - uZMin) / max(uZMax - uZMin, 1e-6));
    else if (uMode == 1) col = ramp((position.z - uZMin) / max(uZMax - uZMin, 1e-6));
    else if (uMode == 2) { float t = clamp((inten - uIMin) / max(uIMax - uIMin, 1.0), 0.0, 1.0); col = vec3(pow(t, 0.8)); }
    else if (uMode == 3) col = c < 32 ? uClassCol[c] : vec3(0.7);
    else if (uMode == 4) col = uUniform;
    else if (uMode == 5) col = isnan(dev) ? vec3(0.35) : diverging(dev);
    else col = ret < 1.5 ? vec3(0.95, 0.8, 0.2) : (ret < 2.5 ? vec3(0.2, 0.75, 0.95) : vec3(0.85, 0.3, 0.85));
    if (sel > 0.5) col = vec3(1.0, 0.15, 0.15);
    vColor = col;
    vec4 mv = modelViewMatrix * vec4(position, 1.0);
    gl_Position = projectionMatrix * mv;
    gl_PointSize = uOrtho ? uSize : clamp(uSize * uScale / -mv.z, 1.0, uSize * 4.0);
    if (sel > 0.5) gl_PointSize = max(gl_PointSize, 3.0);
  }`;

const POINT_FS = /* glsl */`
  varying vec3 vColor;
  uniform bool uRound;
  void main() {
    if (uRound) { vec2 d = gl_PointCoord - 0.5; if (dot(d, d) > 0.25) discard; }
    gl_FragColor = vec4(vColor, 1.0);
  }`;

function terrainColor(t) {
  const stops = [[0, [0.18, 0.42, 0.25]], [0.3, [0.45, 0.62, 0.3]], [0.55, [0.85, 0.8, 0.45]], [0.8, [0.7, 0.5, 0.3]], [1, [0.95, 0.95, 0.95]]];
  t = Math.min(1, Math.max(0, t));
  for (let i = 1; i < stops.length; i++) {
    if (t <= stops[i][0]) {
      const [t0, c0] = stops[i - 1], [t1, c1] = stops[i];
      const k = (t - t0) / (t1 - t0);
      return [c0[0] + (c1[0] - c0[0]) * k, c0[1] + (c1[1] - c0[1]) * k, c0[2] + (c1[2] - c0[2]) * k];
    }
  }
  return stops[stops.length - 1][1];
}

export const CUTFILL_STEPS = 8;
export function cutFillColor(dz, tol, maxAbs) {
  // red = cut (dz<0), blue = fill (dz>0), neutral within tolerance
  if (Number.isNaN(dz)) return null;
  if (Math.abs(dz) < tol) return [0.92, 0.92, 0.9];
  const t = Math.min(1, Math.abs(dz) / Math.max(maxAbs, 1e-6));
  const q = Math.ceil(t * CUTFILL_STEPS) / CUTFILL_STEPS;
  return dz < 0 ? [1, 0.85 - 0.75 * q, 0.8 - 0.75 * q] : [0.85 - 0.75 * q, 0.9 - 0.6 * q, 1];
}

export class Viewer {
  constructor(container) {
    this.container = container;
    this.renderer = new THREE.WebGLRenderer({ antialias: true, preserveDrawingBuffer: true });
    this.renderer.setPixelRatio(Math.min(window.devicePixelRatio, 2));
    this.renderer.localClippingEnabled = true;
    container.appendChild(this.renderer.domElement);
    this.scene = new THREE.Scene();
    this.scene.background = new THREE.Color(0x1d2229);
    THREE.Object3D.DEFAULT_UP.set(0, 0, 1);

    this.persp = new THREE.PerspectiveCamera(50, 1, 0.1, 100000);
    this.ortho = new THREE.OrthographicCamera(-100, 100, 100, -100, -100000, 100000);
    for (const c of [this.persp, this.ortho]) c.up.set(0, 0, 1);
    this.camera = this.persp;
    this.controls = new OrbitControls(this.camera, this.renderer.domElement);
    this.controls.enableDamping = true;
    this.controls.dampingFactor = 0.15;
    this.controls.screenSpacePanning = true;
    this.controls.zoomToCursor = true;

    this.scene.add(new THREE.HemisphereLight(0xffffff, 0x445566, 1.6));
    const sun = new THREE.DirectionalLight(0xffffff, 1.6);
    sun.position.set(-0.5, -0.8, 1.6);
    this.scene.add(sun);

    this.clouds = new Map();   // id -> { points, geometry, material, count }
    this.surfaces = new Map(); // id -> { mesh, wire, zmin, zmax }
    this.contours = new Map(); // surfaceId -> group
    this.polylines = new Map();
    this.maps = new Map();
    this.helpers = new THREE.Group();
    this.scene.add(this.helpers);
    this.draft = null;
    this.bounds = null;
    this.surfaceStyle = 'elevation';
    this.showWire = false;
    this.zExag = 1;

    this.uniformsShared = {
      uMode: { value: 0 }, uZMin: { value: 0 }, uZMax: { value: 10 }, uIMin: { value: 0 }, uIMax: { value: 4000 }, uDevRange: { value: 0.5 },
      uUniform: { value: new THREE.Color(0.9, 0.9, 0.9) },
      uClassVis: { value: new Array(32).fill(1) },
      uClassCol: { value: Array.from({ length: 32 }, (_, i) => new THREE.Vector3(...(CLASS_COLORS[i] || [0.7, 0.7, 0.7]))) },
      uFZMin: { value: -1e9 }, uFZMax: { value: 1e9 }, uFIMin: { value: -1 }, uFIMax: { value: 1e9 }, uFirstOnly: { value: false },
      uClipOn: { value: false }, uBoxMode: { value: 0 }, uBoxMin: { value: new THREE.Vector3() }, uBoxMax: { value: new THREE.Vector3() },
      uPlaneOn: { value: false }, uPlane: { value: new THREE.Vector4(0, 0, 1, 0) },
      uSectionOn: { value: false }, uSection: { value: new THREE.Vector4(1, 0, 0, 0) }, uSectionHalf: { value: 0.5 },
      uSize: { value: 2 }, uScale: { value: 400 }, uOrtho: { value: false }, uRound: { value: true }
    };
    this.clipPlanes = [];

    this.resizeObserver = new ResizeObserver(() => this.resize());
    this.resizeObserver.observe(container);
    this.resize();
    this.listeners = {};
    const loop = () => {
      this.controls.update();
      this.renderer.render(this.scene, this.camera);
      this.listeners.frame?.();
      requestAnimationFrame(loop);
    };
    loop();
  }

  on(evt, fn) { this.listeners[evt] = fn; }

  resize() {
    const w = this.container.clientWidth, h = this.container.clientHeight;
    if (!w || !h) return;
    this.renderer.setSize(w, h);
    this.persp.aspect = w / h;
    this.persp.updateProjectionMatrix();
    this.updateOrthoFrustum();
    this.uniformsShared.uScale.value = h / (2 * Math.tan((this.persp.fov * Math.PI) / 360));
  }

  updateOrthoFrustum() {
    const w = this.container.clientWidth, h = this.container.clientHeight;
    const dist = this.persp.position.distanceTo(this.controls.target) || 100;
    const halfH = dist * Math.tan((this.persp.fov * Math.PI) / 360);
    this.ortho.left = -halfH * w / h; this.ortho.right = halfH * w / h; this.ortho.top = halfH; this.ortho.bottom = -halfH;
    this.ortho.updateProjectionMatrix();
  }

  setOrtho(on) {
    const target = this.controls.target.clone();
    if (on && this.camera !== this.ortho) {
      this.updateOrthoFrustum();
      this.ortho.position.copy(this.persp.position);
      this.ortho.quaternion.copy(this.persp.quaternion);
      this.ortho.zoom = 1;
      this.ortho.updateProjectionMatrix();
      this.camera = this.ortho;
    } else if (!on && this.camera !== this.persp) {
      const dir = new THREE.Vector3().subVectors(this.ortho.position, target).normalize();
      const halfH = (this.ortho.top - this.ortho.bottom) / 2 / this.ortho.zoom;
      const dist = halfH / Math.tan((this.persp.fov * Math.PI) / 360);
      this.persp.position.copy(target).addScaledVector(dir, dist);
      this.camera = this.persp;
    }
    this.controls.object = this.camera;
    this.controls.target.copy(target);
    this.controls.update();
    this.uniformsShared.uOrtho.value = this.camera === this.ortho;
  }

  get isOrtho() { return this.camera === this.ortho; }

  // ---------------------------------------------------------------- clouds
  setCloud(id, buf, info) {
    this.removeCloud(id);
    const dv = new DataView(buf);
    const n = dv.getUint32(4, true);
    const align4 = v => (v + 3) & ~3;
    const pPos = 16, pCol = pPos + 12 * n, pInt = align4(pCol + 3 * n), pCls = align4(pInt + 2 * n), pRet = align4(pCls + n);
    const g = new THREE.BufferGeometry();
    g.setAttribute('position', new THREE.BufferAttribute(new Float32Array(buf, pPos, 3 * n), 3));
    g.setAttribute('color', new THREE.BufferAttribute(new Uint8Array(buf, pCol, 3 * n), 3, true));
    g.setAttribute('intensity', new THREE.BufferAttribute(new Uint16Array(buf, pInt, n), 1, true));
    g.setAttribute('cls', new THREE.BufferAttribute(new Uint8Array(buf, pCls, n), 1, false));
    g.setAttribute('ret', new THREE.BufferAttribute(new Uint8Array(buf, pRet, n), 1, false));
    g.setAttribute('sel', new THREE.BufferAttribute(new Uint8Array(n), 1, false));
    g.setAttribute('dev', new THREE.BufferAttribute(new Float32Array(n).fill(NaN), 1));
    g.computeBoundingSphere();
    g.computeBoundingBox();
    const uniforms = { ...this.uniformsShared, uHasColor: { value: !!info?.hasColor } };
    const mat = new THREE.ShaderMaterial({ vertexShader: POINT_VS, fragmentShader: POINT_FS, uniforms });
    const pts = new THREE.Points(g, mat);
    pts.frustumCulled = false;
    pts.userData = { id, kind: 'cloud' };
    pts.visible = info?.visible ?? true;
    this.scene.add(pts);
    this.clouds.set(id, { points: pts, geometry: g, material: mat, count: n, color: new THREE.Color().setHSL((this.clouds.size * 0.17) % 1, 0.6, 0.6) });
  }

  setCloudUniformColor(id, color) { const c = this.clouds.get(id); if (c) c.material.uniforms.uUniform = { value: new THREE.Color(color) }; }

  removeCloud(id) {
    const c = this.clouds.get(id);
    if (!c) return;
    this.scene.remove(c.points);
    c.geometry.dispose(); c.material.dispose();
    this.clouds.delete(id);
  }

  setSelection(id, mask) {
    const c = this.clouds.get(id);
    if (!c) return;
    const a = c.geometry.getAttribute('sel');
    if (mask && mask.length === c.count) a.array.set(mask); else a.array.fill(0);
    a.needsUpdate = true;
  }

  setDeviation(id, arr) {
    const c = this.clouds.get(id);
    if (!c) return;
    const a = c.geometry.getAttribute('dev');
    if (arr && arr.length === c.count) a.array.set(arr); else a.array.fill(NaN);
    a.needsUpdate = true;
  }

  setPointColorMode(mode, params = {}) {
    const u = this.uniformsShared;
    u.uMode.value = COLOR_MODES[mode] ?? 0;
    if (params.zMin !== undefined) { u.uZMin.value = params.zMin; u.uZMax.value = params.zMax; }
    if (params.iMin !== undefined) { u.uIMin.value = params.iMin; u.uIMax.value = params.iMax; }
    if (params.devRange !== undefined) u.uDevRange.value = params.devRange;
    for (const c of this.clouds.values()) c.material.uniforms.uMode = u.uMode;
  }

  setUniformColors(colors) {
    for (const [id, col] of Object.entries(colors)) {
      const c = this.clouds.get(id);
      if (c) c.material.uniforms.uUniform = { value: new THREE.Color(col) };
    }
  }

  setPointSize(s) { this.uniformsShared.uSize.value = s; }
  setRoundPoints(on) { this.uniformsShared.uRound.value = on; }

  setFilter(f) {
    const u = this.uniformsShared;
    const vis = new Array(32).fill(f.visibleClasses ? 0 : 1);
    if (f.visibleClasses) for (const c of f.visibleClasses) if (c < 32) vis[c] = 1;
    u.uClassVis.value = vis;
    u.uFZMin.value = f.zMin ?? -1e9; u.uFZMax.value = f.zMax ?? 1e9;
    u.uFIMin.value = f.intensityMin ?? -1; u.uFIMax.value = f.intensityMax ?? 1e9;
    u.uFirstOnly.value = !!f.firstReturnOnly;
  }

  // ---------------------------------------------------------------- clipping
  setClip(clip) {
    const u = this.uniformsShared;
    u.uClipOn.value = !!clip.enabled;
    u.uBoxMode.value = clip.boxEnabled ? (clip.boxInvert ? 2 : 1) : 0;
    u.uBoxMin.value.set(...clip.boxMin); u.uBoxMax.value.set(...clip.boxMax);
    u.uPlaneOn.value = !!clip.planeEnabled;
    u.uPlane.value.set(...clip.planeNormal, clip.planeD);
    u.uSectionOn.value = !!clip.sectionEnabled;
    const n = clip.sectionNormal, o = clip.sectionOrigin;
    u.uSection.value.set(n[0], n[1], n[2], n[0] * o[0] + n[1] * o[1] + n[2] * o[2]);
    u.uSectionHalf.value = clip.sectionThickness / 2;

    // three.js clipping planes for meshes (point on negative side of a plane is clipped)
    const planes = [];
    if (clip.enabled) {
      if (clip.boxEnabled && !clip.boxInvert) {
        const [x0, y0, z0] = clip.boxMin, [x1, y1, z1] = clip.boxMax;
        planes.push(new THREE.Plane(new THREE.Vector3(1, 0, 0), -x0), new THREE.Plane(new THREE.Vector3(-1, 0, 0), x1),
          new THREE.Plane(new THREE.Vector3(0, 1, 0), -y0), new THREE.Plane(new THREE.Vector3(0, -1, 0), y1),
          new THREE.Plane(new THREE.Vector3(0, 0, 1), -z0), new THREE.Plane(new THREE.Vector3(0, 0, -1), z1));
      }
      if (clip.planeEnabled) planes.push(new THREE.Plane(new THREE.Vector3(...clip.planeNormal).negate(), clip.planeD));
      if (clip.sectionEnabled) {
        const nn = new THREE.Vector3(...n), d = u.uSection.value.w, h = clip.sectionThickness / 2;
        planes.push(new THREE.Plane(nn.clone(), -(d - h)), new THREE.Plane(nn.clone().negate(), d + h));
      }
    }
    this.clipPlanes = planes;
    for (const s of this.surfaces.values()) { s.mesh.material.clippingPlanes = planes; if (s.wire) s.wire.material.clippingPlanes = planes; }
    for (const m of this.maps.values()) m.mesh.material.clippingPlanes = planes;
    for (const g of this.contours.values()) g.traverse(o => { if (o.material) o.material.clippingPlanes = planes; });
    this.updateClipHelpers(clip);
  }

  updateClipHelpers(clip) {
    this.helpers.clear();
    if (!clip.enabled || !this.bounds) return;
    const b = this.bounds;
    const size = Math.max(b[3] - b[0], b[4] - b[1], b[5] - b[2]) * 1.2;
    if (clip.boxEnabled) {
      const box = new THREE.Box3(new THREE.Vector3(...clip.boxMin), new THREE.Vector3(...clip.boxMax));
      this.helpers.add(new THREE.Box3Helper(box, 0xffd23f));
    }
    const planeVis = (normal, d, color, fill = true) => {
      const geom = new THREE.PlaneGeometry(size, size);
      const mat = new THREE.MeshBasicMaterial({ color, transparent: true, opacity: fill ? 0.06 : 0, side: THREE.DoubleSide, depthWrite: false });
      const m = new THREE.Mesh(geom, mat);
      const nn = new THREE.Vector3(...normal).normalize();
      m.quaternion.setFromUnitVectors(new THREE.Vector3(0, 0, 1), nn);
      const c = new THREE.Vector3((b[0] + b[3]) / 2, (b[1] + b[4]) / 2, (b[2] + b[5]) / 2);
      const dist = nn.dot(c) - d;
      m.position.copy(c).addScaledVector(nn, -dist);
      const edges = new THREE.LineSegments(new THREE.EdgesGeometry(geom), new THREE.LineBasicMaterial({ color }));
      edges.quaternion.copy(m.quaternion); edges.position.copy(m.position);
      this.helpers.add(m, edges);
    };
    if (clip.planeEnabled) planeVis(clip.planeNormal, clip.planeD, 0x4fc3f7);
    if (clip.sectionEnabled) {
      const n = clip.sectionNormal, o = clip.sectionOrigin, d = n[0] * o[0] + n[1] * o[1] + n[2] * o[2], h = clip.sectionThickness / 2;
      planeVis(n, d - h, 0xff8a65, false); planeVis(n, d + h, 0xff8a65, false);
    }
  }

  // ---------------------------------------------------------------- surfaces
  setSurface(id, buf, info) {
    this.removeSurface(id);
    const dv = new DataView(buf);
    const nv = dv.getUint32(4, true), nt = dv.getUint32(8, true);
    const pos = new Float32Array(buf, 16, 3 * nv);
    const idx = new Uint32Array(buf, 16 + 12 * nv, 3 * nt);
    const g = new THREE.BufferGeometry();
    g.setAttribute('position', new THREE.BufferAttribute(pos, 3));
    g.setIndex(new THREE.BufferAttribute(idx, 1));
    g.computeVertexNormals();
    g.computeBoundingBox(); g.computeBoundingSphere();
    let zmin = Infinity, zmax = -Infinity;
    for (let i = 2; i < pos.length; i += 3) { if (pos[i] < zmin) zmin = pos[i]; if (pos[i] > zmax) zmax = pos[i]; }
    const colors = new Float32Array(3 * nv);
    g.setAttribute('color', new THREE.BufferAttribute(colors, 3));
    const mat = new THREE.MeshLambertMaterial({ vertexColors: true, side: THREE.DoubleSide, polygonOffset: true, polygonOffsetFactor: 1, polygonOffsetUnits: 1, clippingPlanes: this.clipPlanes });
    const mesh = new THREE.Mesh(g, mat);
    mesh.userData = { id, kind: 'surface' };
    mesh.visible = info?.visible ?? true;
    this.scene.add(mesh);
    const entry = { mesh, wire: null, zmin, zmax, color: info?.color || '#c9b38a' };
    this.surfaces.set(id, entry);
    this.applySurfaceStyle(entry);
    if (this.showWire) this.addWire(entry);
  }

  applySurfaceStyle(entry) {
    const g = entry.mesh.geometry, pos = g.getAttribute('position').array, col = g.getAttribute('color').array;
    const base = new THREE.Color(entry.color);
    for (let i = 0, j = 0; i < pos.length; i += 3, j += 3) {
      let c;
      if (this.surfaceStyle === 'elevation') c = terrainColor((pos[i + 2] - entry.zmin) / Math.max(entry.zmax - entry.zmin, 1e-6));
      else c = [base.r, base.g, base.b];
      col[j] = c[0]; col[j + 1] = c[1]; col[j + 2] = c[2];
    }
    g.getAttribute('color').needsUpdate = true;
    entry.mesh.material.opacity = this.surfaceStyle === 'transparent' ? 0.55 : 1;
    entry.mesh.material.transparent = this.surfaceStyle === 'transparent';
    entry.mesh.material.depthWrite = this.surfaceStyle !== 'transparent';
  }

  setSurfaceStyle(style) { this.surfaceStyle = style; for (const e of this.surfaces.values()) this.applySurfaceStyle(e); }

  addWire(entry) {
    if (entry.wire) return;
    const tris = entry.mesh.geometry.index.count / 3;
    if (tris > 600000) return;
    const wire = new THREE.LineSegments(new THREE.WireframeGeometry(entry.mesh.geometry), new THREE.LineBasicMaterial({ color: 0x20262e, transparent: true, opacity: 0.35, clippingPlanes: this.clipPlanes }));
    wire.visible = entry.mesh.visible;
    entry.wire = wire;
    this.scene.add(wire);
  }

  setWireframe(on) {
    this.showWire = on;
    for (const e of this.surfaces.values()) {
      if (on) this.addWire(e);
      else if (e.wire) { this.scene.remove(e.wire); e.wire.geometry.dispose(); e.wire = null; }
    }
  }

  removeSurface(id) {
    const s = this.surfaces.get(id);
    if (!s) return;
    this.scene.remove(s.mesh); s.mesh.geometry.dispose(); s.mesh.material.dispose();
    if (s.wire) { this.scene.remove(s.wire); s.wire.geometry.dispose(); }
    this.surfaces.delete(id);
    this.clearContours(id);
  }

  setVisible(kind, id, v) {
    const map = { cloud: this.clouds, surface: this.surfaces, polyline: this.polylines, map: this.maps }[kind];
    const e = map?.get(id);
    if (!e) return;
    const obj = e.points || e.mesh || e.line || e.group;
    if (obj) obj.visible = v;
    if (e.wire) e.wire.visible = v;
    if (e.labels) e.labels.visible = v;
    if (kind === 'surface') { const c = this.contours.get(id); if (c) c.visible = v; }
  }

  // ---------------------------------------------------------------- contours
  setContours(surfaceId, lines, withLabels = true) {
    this.clearContours(surfaceId);
    const group = new THREE.Group();
    const minor = [], major = [];
    for (const l of lines) {
      const arr = l.major ? major : minor, p = l.pts;
      for (let i = 0; i + 5 < p.length; i += 3) arr.push(p[i], p[i + 1], p[i + 2] + 0.03, p[i + 3], p[i + 4], p[i + 5] + 0.03);
      if (l.closed && p.length >= 6) arr.push(p[p.length - 3], p[p.length - 2], p[p.length - 1] + 0.03, p[0], p[1], p[2] + 0.03);
    }
    const mk = (arr, color, opacity) => {
      const g = new THREE.BufferGeometry();
      g.setAttribute('position', new THREE.Float32BufferAttribute(arr, 3));
      const ls = new THREE.LineSegments(g, new THREE.LineBasicMaterial({ color, transparent: true, opacity, depthTest: false, clippingPlanes: this.clipPlanes }));
      ls.renderOrder = 5;
      return ls;
    };
    if (minor.length) group.add(mk(minor, 0xf3e3c3, 0.55));
    if (major.length) group.add(mk(major, 0xffb74d, 0.95));
    if (withLabels) {
      let count = 0;
      for (const l of lines) {
        if (!l.major || l.pts.length < 30 || count > 250) continue;
        const k = Math.floor(l.pts.length / 6) * 3;
        const s = makeLabel(l.level.toFixed(2), '#ffe8a3', 'rgba(40,20,10,0.75)');
        s.position.set(l.pts[k], l.pts[k + 1], l.pts[k + 2] + 0.6);
        s.scale.multiplyScalar(this.labelScale());
        group.add(s);
        count++;
      }
    }
    group.visible = this.surfaces.get(surfaceId)?.mesh.visible ?? true;
    this.scene.add(group);
    this.contours.set(surfaceId, group);
  }

  labelScale() {
    if (!this.bounds) return 1;
    const b = this.bounds;
    return Math.max(b[3] - b[0], b[4] - b[1]) / 55;
  }

  clearContours(surfaceId) {
    const g = this.contours.get(surfaceId);
    if (!g) return;
    this.scene.remove(g);
    g.traverse(o => { o.geometry?.dispose(); o.material?.map?.dispose(); o.material?.dispose(); });
    this.contours.delete(surfaceId);
  }

  // ---------------------------------------------------------------- polylines
  setPolyline(id, pts, closed, info = {}) {
    this.removePolyline(id);
    const arr = [];
    for (const p of pts) arr.push(p[0], p[1], p[2] + 0.15);
    if (closed && pts.length > 2) arr.push(pts[0][0], pts[0][1], pts[0][2] + 0.15);
    const g = new THREE.BufferGeometry();
    g.setAttribute('position', new THREE.Float32BufferAttribute(arr, 3));
    const line = new THREE.Line(g, new THREE.LineBasicMaterial({ color: info.selected ? 0xffffff : 0xffd23f, depthTest: false }));
    line.renderOrder = 10;
    line.visible = info.visible ?? true;
    this.scene.add(line);
    this.polylines.set(id, { line });
  }

  removePolyline(id) {
    const p = this.polylines.get(id);
    if (!p) return;
    this.scene.remove(p.line); p.line.geometry.dispose();
    this.polylines.delete(id);
  }

  setDraft(pts, closed = true) {
    if (this.draft) { this.scene.remove(this.draft); this.draft.geometry.dispose(); this.draft = null; }
    if (!pts || pts.length === 0) return;
    const arr = [];
    for (const p of pts) arr.push(p[0], p[1], p[2] + 0.2);
    if (closed && pts.length > 2) arr.push(pts[0][0], pts[0][1], pts[0][2] + 0.2);
    const g = new THREE.BufferGeometry();
    g.setAttribute('position', new THREE.Float32BufferAttribute(arr, 3));
    this.draft = pts.length === 1 ? new THREE.Points(g, new THREE.PointsMaterial({ color: 0x00e5ff, size: 8, sizeAttenuation: false, depthTest: false }))
      : new THREE.Line(g, new THREE.LineDashedMaterial({ color: 0x00e5ff, dashSize: 1, gapSize: 0.5, depthTest: false }));
    if (this.draft.computeLineDistances) this.draft.computeLineDistances();
    this.draft.renderOrder = 11;
    this.scene.add(this.draft);
  }

  // ---------------------------------------------------------------- maps
  setMap(id, buf, opts) {
    this.removeMap(id);
    const dv = new DataView(buf);
    const nx = dv.getInt32(4, true), ny = dv.getInt32(8, true);
    const x0 = dv.getFloat64(16, true), y0 = dv.getFloat64(24, true), cell = dv.getFloat64(32, true);
    const n = nx * ny;
    const dz = new Float32Array(buf.slice(40, 40 + 4 * n)), z = new Float32Array(buf.slice(40 + 4 * n, 40 + 8 * n));
    const index = new Int32Array(n).fill(-1);
    const pos = [], col = [];
    let k = 0;
    for (let iy = 0; iy < ny; iy++)
      for (let ix = 0; ix < nx; ix++) {
        const i = iy * nx + ix;
        if (Number.isNaN(dz[i])) continue;
        const c = cutFillColor(dz[i], opts.tolerance, opts.maxAbs);
        pos.push(x0 + (ix + 0.5) * cell, y0 + (iy + 0.5) * cell, z[i] + 0.08);
        col.push(c[0], c[1], c[2]);
        index[i] = k++;
      }
    const tris = [];
    for (let iy = 0; iy < ny - 1; iy++)
      for (let ix = 0; ix < nx - 1; ix++) {
        const a = index[iy * nx + ix], b = index[iy * nx + ix + 1], c = index[(iy + 1) * nx + ix + 1], d = index[(iy + 1) * nx + ix];
        if (a >= 0 && b >= 0 && c >= 0 && d >= 0) tris.push(a, b, c, a, c, d);
        else if (a >= 0 && b >= 0 && c >= 0) tris.push(a, b, c);
        else if (a >= 0 && c >= 0 && d >= 0) tris.push(a, c, d);
      }
    const g = new THREE.BufferGeometry();
    g.setAttribute('position', new THREE.Float32BufferAttribute(pos, 3));
    g.setAttribute('color', new THREE.Float32BufferAttribute(col, 3));
    g.setIndex(tris);
    const mat = new THREE.MeshBasicMaterial({ vertexColors: true, side: THREE.DoubleSide, transparent: true, opacity: 0.92, polygonOffset: true, polygonOffsetFactor: -2, polygonOffsetUnits: -2, clippingPlanes: this.clipPlanes });
    const mesh = new THREE.Mesh(g, mat);
    mesh.renderOrder = 2;
    const group = new THREE.Group();
    group.add(mesh);
    let labels = null;
    if (opts.labels?.length) {
      labels = new THREE.Group();
      const sc = Math.max(cell, opts.labelSpacing || cell) / 3.6;
      for (const [x, y, zz, d] of opts.labels) {
        const s = makeLabel((d > 0 ? '+' : '') + d.toFixed(2), d < 0 ? '#ff8a80' : '#82b1ff', 'rgba(15,18,22,0.78)');
        s.position.set(x, y, zz + 0.8);
        s.scale.multiplyScalar(sc);
        labels.add(s);
      }
      group.add(labels);
    }
    group.visible = opts.visible ?? true;
    this.scene.add(group);
    this.maps.set(id, { group, mesh, labels, dz, nx, ny, x0, y0, cell });
    return { dz };
  }

  removeMap(id) {
    const m = this.maps.get(id);
    if (!m) return;
    this.scene.remove(m.group);
    m.group.traverse(o => { o.geometry?.dispose(); o.material?.map?.dispose(); o.material?.dispose(); });
    this.maps.delete(id);
  }

  // ---------------------------------------------------------------- camera
  fit(bounds) {
    if (!bounds) return;
    this.bounds = bounds;
    const [x0, y0, z0, x1, y1, z1] = bounds;
    const c = new THREE.Vector3((x0 + x1) / 2, (y0 + y1) / 2, (z0 + z1) / 2);
    const r = Math.max(x1 - x0, y1 - y0, (z1 - z0) * 1.5, 1) * 0.55;
    this.controls.target.copy(c);
    const dir = this.camera.position.clone().sub(this.controls.target);
    if (dir.lengthSq() < 1e-6 || !Number.isFinite(dir.x) || this.camera.position.lengthSq() === 0) dir.set(-0.55, -1, 1.0);
    dir.normalize();
    this.persp.position.copy(c).addScaledVector(dir, r / Math.tan((this.persp.fov * Math.PI) / 360) * 0.9);
    this.persp.near = Math.max(0.05, r / 2000); this.persp.far = r * 200;
    this.persp.updateProjectionMatrix();
    this.ortho.position.copy(this.persp.position);
    this.ortho.zoom = 1;
    this.updateOrthoFrustum();
    this.controls.update();
  }

  viewPreset(name) {
    const t = this.controls.target.clone();
    const dist = Math.max(this.camera.position.distanceTo(t), 10);
    const dirs = { top: [0, -0.0001, 1], front: [0, -1, 0.0001], right: [1, 0, 0.0001], iso: [-0.6, -1, 0.8] };
    const d = new THREE.Vector3(...dirs[name]).normalize();
    for (const cam of [this.persp, this.ortho]) cam.position.copy(t).addScaledVector(d, dist);
    this.controls.update();
  }

  /** Align the view with a plane normal (for sections). */
  viewAlong(normal) {
    const t = this.controls.target.clone();
    const dist = Math.max(this.camera.position.distanceTo(t), 10);
    const d = new THREE.Vector3(...normal).normalize();
    if (Math.abs(d.z) > 0.999) d.y -= 0.0001;
    for (const cam of [this.persp, this.ortho]) cam.position.copy(t).addScaledVector(d, dist);
    this.controls.update();
  }

  mvp() {
    this.camera.updateMatrixWorld();
    const m = new THREE.Matrix4().multiplyMatrices(this.camera.projectionMatrix, this.camera.matrixWorldInverse);
    return Array.from(m.elements);
  }

  azimuth() {
    const d = new THREE.Vector3().subVectors(this.controls.target, this.camera.position);
    return Math.atan2(d.x, d.y);
  }

  toNdc(clientX, clientY) {
    const r = this.renderer.domElement.getBoundingClientRect();
    return [((clientX - r.left) / r.width) * 2 - 1, -((clientY - r.top) / r.height) * 2 + 1];
  }

  /** Pick a 3D point: surfaces first, then visible point clouds, then the horizontal plane through the target. */
  pick(clientX, clientY, { clipTest, includePoints = true } = {}) {
    const [nx, ny] = this.toNdc(clientX, clientY);
    const ray = new THREE.Raycaster();
    ray.setFromCamera(new THREE.Vector2(nx, ny), this.camera);
    const meshes = [...this.surfaces.values()].filter(s => s.mesh.visible).map(s => s.mesh);
    let hits = ray.intersectObjects(meshes, false);
    if (clipTest) hits = hits.filter(h => clipTest(h.point));
    if (hits.length) return { point: hits[0].point.toArray(), kind: 'surface', id: hits[0].object.userData.id };
    if (includePoints) {
      const dist = this.camera.position.distanceTo(this.controls.target);
      ray.params.Points.threshold = this.isOrtho ? (this.ortho.top - this.ortho.bottom) / this.ortho.zoom / 300 : dist / 400;
      const pts = [...this.clouds.values()].filter(c => c.points.visible).map(c => c.points);
      let ph = ray.intersectObjects(pts, false);
      if (clipTest) ph = ph.filter(h => clipTest(h.point));
      if (ph.length) {
        ph.sort((a, b) => a.distanceToRay - b.distanceToRay || a.distance - b.distance);
        const best = ph.slice(0, 20).sort((a, b) => a.distance - b.distance)[0];
        return { point: best.point.toArray(), kind: 'cloud', id: best.object.userData.id };
      }
    }
    const plane = new THREE.Plane(new THREE.Vector3(0, 0, 1), -this.controls.target.z);
    const p = new THREE.Vector3();
    if (ray.ray.intersectPlane(plane, p)) return { point: p.toArray(), kind: 'plane' };
    return null;
  }

  screenshot() { return this.renderer.domElement.toDataURL('image/png'); }
}

function makeLabel(text, color, bg) {
  const c = document.createElement('canvas');
  const ctx = c.getContext('2d');
  const fs = 28;
  ctx.font = `600 ${fs}px Segoe UI, Arial`;
  const w = Math.ceil(ctx.measureText(text).width) + 16;
  c.width = w; c.height = fs + 12;
  ctx.font = `600 ${fs}px Segoe UI, Arial`;
  ctx.fillStyle = bg;
  ctx.beginPath(); ctx.roundRect(0, 0, c.width, c.height, 8); ctx.fill();
  ctx.fillStyle = color; ctx.textBaseline = 'middle';
  ctx.fillText(text, 8, c.height / 2 + 1);
  const tex = new THREE.CanvasTexture(c);
  tex.colorSpace = THREE.SRGBColorSpace;
  const s = new THREE.Sprite(new THREE.SpriteMaterial({ map: tex, depthTest: false, transparent: true }));
  s.renderOrder = 20;
  s.scale.set(c.width / c.height, 1, 1);
  return s;
}
