import * as THREE from './three.module.js';

const surface = document.querySelector('#scene');
let renderer;
try {
  renderer = new THREE.WebGLRenderer({ alpha: true, antialias: true, powerPreference: 'low-power' });
} catch (error) {
  console.warn('Three.js artwork is unavailable', error);
}

if (renderer) {
  surface.append(renderer.domElement);
  renderer.setPixelRatio(Math.min(window.devicePixelRatio || 1, 1.5));
  renderer.toneMapping = THREE.ACESFilmicToneMapping;
  renderer.toneMappingExposure = 1.18;

  const scene = new THREE.Scene();
  const camera = new THREE.OrthographicCamera(-4, 4, 1.7, -1.7, 0.1, 40);
  camera.position.set(4.5, 4, 7);
  camera.lookAt(0, 0, 0);
  const stack = new THREE.Group();
  scene.add(stack);
  scene.add(new THREE.HemisphereLight(0xd8fffb, 0x4a6686, 2.8));
  const key = new THREE.DirectionalLight(0xd3fff4, 3.2);
  key.position.set(-3, 5, 1);
  scene.add(key);

  const shape = new THREE.BoxGeometry(1.8, .27, 1.42);
  const edges = new THREE.EdgesGeometry(shape);
  const colors = [0x25404e, 0x376678, 0x69f6ce];
  const outline = new THREE.LineBasicMaterial({ color: 0x93f2e4, transparent: true, opacity: .45 });
  colors.forEach((color, level) => {
    const material = new THREE.MeshStandardMaterial({ color, roughness: .34, metalness: .32 });
    const tile = new THREE.Mesh(shape, material);
    tile.position.y = (level - 1) * .43;
    tile.rotation.y = (level - 1) * .12;
    tile.add(new THREE.LineSegments(edges, outline));
    stack.add(tile);
  });
  const core = new THREE.Mesh(new THREE.OctahedronGeometry(.2),
    new THREE.MeshStandardMaterial({ color: 0xc6fff3, roughness: .24, emissive: 0x167d64 }));
  core.position.y = 1.02;
  stack.add(core);

  const halo = new THREE.Mesh(new THREE.TorusGeometry(1.72, .015, 5, 64),
    new THREE.MeshBasicMaterial({ color: 0x53bfae, transparent: true, opacity: .48 }));
  halo.rotation.x = Math.PI / 2;
  halo.position.y = -.69;
  stack.add(halo);

  const reducedMotion = matchMedia('(prefers-reduced-motion: reduce)');
  let angle = .5;
  let request = 0;
  function paint() {
    stack.rotation.y = angle;
    renderer.render(scene, camera);
  }
  function resize() {
    const { clientWidth: width, clientHeight: height } = surface;
    if (!width || !height) return;
    const aspect = width / height;
    camera.left = -1.7 * aspect;
    camera.right = 1.7 * aspect;
    camera.updateProjectionMatrix();
    renderer.setSize(width, height);
    paint();
  }
  const observer = new ResizeObserver(resize);
  observer.observe(surface);
  function spin(time) {
    if (reducedMotion.matches || document.hidden) { request = 0; return; }
    angle = .5 + Math.sin(time * .00165) * .37;
    paint();
    request = requestAnimationFrame(spin);
  }
  surface.addEventListener('pointerenter', () => {
    if (!request && !reducedMotion.matches) request = requestAnimationFrame(spin);
  });
  surface.addEventListener('pointerleave', () => {
    cancelAnimationFrame(request);
    request = 0;
  });
  resize();
  document.documentElement.dataset.rendered = 'three';
}
