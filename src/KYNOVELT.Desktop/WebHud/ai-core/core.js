import * as THREE from './three.module.js';

const QUALITY_PROFILES = {
  lite: { name: 'lite', maxDpr: 1.0, targetFps: 30, particles: 120, coronaBars: 32 },
  balanced: { name: 'balanced', maxDpr: 1.5, targetFps: 45, particles: 260, coronaBars: 48 },
  ultra: { name: 'ultra', maxDpr: 2.0, targetFps: 60, particles: 480, coronaBars: 64 }
};

const STATE_PRESETS = {
  idle: {
    primary: 0x00E5FF,
    secondary: 0x38BDF8,
    core: 0xB5FFEA,
    obsidian: 0x04121C,
    glowCss: 'rgba(0, 229, 255, 0.18)',
    ringCss: 'rgba(56, 189, 248, 0.26)',
    spinSpeed: 0.24,
    ringSpeed: 0.34,
    pulseSpeed: 1.45,
    pulseAmp: 0.032,
    scaleTarget: 1.0,
    opacityBoost: 0.02,
    turbulence: 0.035
  },
  listening: {
    primary: 0x38BDF8,
    secondary: 0x2DD4BF,
    core: 0xCCFBF1,
    obsidian: 0x051824,
    glowCss: 'rgba(45, 212, 191, 0.25)',
    ringCss: 'rgba(56, 189, 248, 0.40)',
    spinSpeed: 0.44,
    ringSpeed: 0.72,
    pulseSpeed: 2.6,
    pulseAmp: 0.048,
    scaleTarget: 1.05,
    opacityBoost: 0.14,
    turbulence: 0.06
  },
  thinking: {
    primary: 0x22D3EE,
    secondary: 0x818CF8,
    core: 0xE0F2FE,
    obsidian: 0x071428,
    glowCss: 'rgba(34, 211, 238, 0.26)',
    ringCss: 'rgba(129, 140, 248, 0.38)',
    spinSpeed: 0.78,
    ringSpeed: 1.24,
    pulseSpeed: 3.6,
    pulseAmp: 0.055,
    scaleTarget: 0.97,
    opacityBoost: 0.16,
    turbulence: 0.085
  },
  executing: {
    primary: 0x00E5FF,
    secondary: 0x10B981,
    core: 0xA7F3D0,
    obsidian: 0x041A1C,
    glowCss: 'rgba(16, 185, 129, 0.26)',
    ringCss: 'rgba(0, 229, 255, 0.42)',
    spinSpeed: 1.12,
    ringSpeed: 1.68,
    pulseSpeed: 4.8,
    pulseAmp: 0.062,
    scaleTarget: 1.04,
    opacityBoost: 0.18,
    turbulence: 0.095
  },
  speaking: {
    primary: 0x00E5FF,
    secondary: 0x67E8F9,
    core: 0xFFFFFF,
    obsidian: 0x051A26,
    glowCss: 'rgba(0, 229, 255, 0.32)',
    ringCss: 'rgba(165, 243, 252, 0.48)',
    spinSpeed: 0.58,
    ringSpeed: 0.96,
    pulseSpeed: 5.4,
    pulseAmp: 0.075,
    scaleTarget: 1.07,
    opacityBoost: 0.22,
    turbulence: 0.075
  },
  alert: {
    primary: 0xEF4444,
    secondary: 0xFB7185,
    core: 0xFECACA,
    obsidian: 0x22080E,
    glowCss: 'rgba(239, 68, 68, 0.30)',
    ringCss: 'rgba(251, 113, 133, 0.48)',
    spinSpeed: 1.0,
    ringSpeed: 1.72,
    pulseSpeed: 7.2,
    pulseAmp: 0.085,
    scaleTarget: 1.06,
    opacityBoost: 0.24,
    turbulence: 0.12
  }
};

function normalizeState(value) {
  const key = typeof value === 'string' ? value.trim().toLowerCase() : 'idle';
  return Object.prototype.hasOwnProperty.call(STATE_PRESETS, key) ? key : 'idle';
}

function normalizeQuality(value) {
  const key = typeof value === 'string' ? value.trim().toLowerCase() : 'balanced';
  return Object.prototype.hasOwnProperty.call(QUALITY_PROFILES, key) ? key : 'balanced';
}

function clamp01(value) {
  const n = Number(value);
  if (!Number.isFinite(n)) return 0;
  return Math.max(0, Math.min(1, n));
}

function postWebViewMessage(payload) {
  try {
    if (window.chrome && window.chrome.webview && typeof window.chrome.webview.postMessage === 'function') {
      window.chrome.webview.postMessage(payload);
    }
  } catch {
    // Ignore when running standalone outside WebView2
  }
}

function createRadialGlowTexture(size = 128) {
  const canvas = document.createElement('canvas');
  canvas.width = size;
  canvas.height = size;
  const ctx = canvas.getContext('2d');
  if (ctx) {
    const half = size * 0.5;
    const grad = ctx.createRadialGradient(half, half, 0, half, half, half);
    grad.addColorStop(0.0, 'rgba(255, 255, 255, 1.0)');
    grad.addColorStop(0.20, 'rgba(180, 252, 255, 0.78)');
    grad.addColorStop(0.48, 'rgba(0, 229, 255, 0.26)');
    grad.addColorStop(0.76, 'rgba(14, 165, 233, 0.06)');
    grad.addColorStop(1.0, 'rgba(0, 229, 255, 0.0)');
    ctx.fillStyle = grad;
    ctx.fillRect(0, 0, size, size);
  }
  const texture = new THREE.CanvasTexture(canvas);
  texture.needsUpdate = true;
  return texture;
}

function createKynoveltEmblemCore(coreMaterial, accentMaterial) {
  const group = new THREE.Group();

  // Map 64x64 Kynovelt.svg coordinates to centered [-0.46, 0.46] Y-up 3D space
  const mapPoint = (x, y) => new THREE.Vector2((x - 32) / 56, (32 - y) / 56);
  const toShape = (pts) => {
    const shape = new THREE.Shape();
    const mapped = pts.map(([x, y]) => mapPoint(x, y));
    shape.moveTo(mapped[0].x, mapped[0].y);
    for (let i = 1; i < mapped.length; i += 1) {
      shape.lineTo(mapped[i].x, mapped[i].y);
    }
    shape.closePath();
    return shape;
  };

  const extrudeSettings = {
    depth: 0.13,
    bevelEnabled: true,
    bevelThickness: 0.02,
    bevelSize: 0.014,
    bevelSegments: 1
  };

  const shardLeft = toShape([[13, 16], [24, 12], [24, 38], [13, 49]]);
  const shardDiag = toShape([[17, 41], [39, 14], [52, 14], [24, 49], [14, 49]]);
  const shardWing = toShape([[33, 30], [52, 49], [37, 49], [26, 38]]);

  const pieces = [
    { shape: shardLeft, mat: accentMaterial, zOffset: -0.065 },
    { shape: shardDiag, mat: coreMaterial, zOffset: -0.055 },
    { shape: shardWing, mat: accentMaterial, zOffset: -0.065 }
  ];

  for (const piece of pieces) {
    const geo = new THREE.ExtrudeGeometry(piece.shape, extrudeSettings);
    geo.translate(0, 0, piece.zOffset);
    const mesh = new THREE.Mesh(geo, piece.mat);
    group.add(mesh);
  }

  // Enclosing holographic triangular prism crystal frame
  const prismGeo = new THREE.CylinderGeometry(0.62, 0.62, 0.96, 3, 1, false);
  const prismEdges = new THREE.EdgesGeometry(prismGeo);
  prismGeo.dispose();
  const prismLine = new THREE.LineSegments(
    prismEdges,
    new THREE.LineBasicMaterial({
      color: 0xB5FFEA,
      transparent: true,
      opacity: 0.78,
      blending: THREE.AdditiveBlending
    })
  );
  group.add(prismLine);

  return { group, prismLine };
}

function createSegmentedRingGeometry(radius, segments, arcRatio = 0.68, withTicks = true) {
  const positions = [];
  const step = (Math.PI * 2) / segments;
  for (let i = 0; i < segments; i += 1) {
    const a0 = i * step;
    const a1 = a0 + step * arcRatio;
    positions.push(
      Math.cos(a0) * radius, 0, Math.sin(a0) * radius,
      Math.cos(a1) * radius, 0, Math.sin(a1) * radius
    );
    if (withTicks && i % 3 === 0) {
      const rIn = radius - 0.085;
      const rOut = radius + 0.065;
      positions.push(
        Math.cos(a0) * rIn, 0, Math.sin(a0) * rIn,
        Math.cos(a0) * rOut, 0, Math.sin(a0) * rOut
      );
    }
  }
  const geo = new THREE.BufferGeometry();
  geo.setAttribute('position', new THREE.Float32BufferAttribute(positions, 3));
  return geo;
}

function createUniqueVertexGeometry(sourceGeo) {
  const posAttr = sourceGeo.getAttribute('position');
  const seen = new Set();
  const unique = [];
  for (let i = 0; i < posAttr.count; i += 1) {
    const x = posAttr.getX(i);
    const y = posAttr.getY(i);
    const z = posAttr.getZ(i);
    const key = `${x.toFixed(3)}:${y.toFixed(3)}:${z.toFixed(3)}`;
    if (!seen.has(key)) {
      seen.add(key);
      unique.push(x, y, z);
    }
  }
  const geo = new THREE.BufferGeometry();
  geo.setAttribute('position', new THREE.Float32BufferAttribute(unique, 3));
  return geo;
}

class KynoveltCoreController {
  constructor() {
    this.canvas = document.getElementById('core-canvas');
    this.reticle = document.getElementById('reticle');
    this.hudStateEl = document.getElementById('hud-state');
    this.hudQualityEl = document.getElementById('hud-quality');
    this.hudRendererEl = document.getElementById('hud-renderer');
    this.hudLevelEl = document.getElementById('hud-level');

    const params = new URLSearchParams(window.location.search);
    this.state = normalizeState(params.get('state'));
    this.quality = normalizeQuality(params.get('quality'));
    this.targetLevel = clamp01(params.get('level') || 0);
    this.currentLevel = this.targetLevel;
    this.spectrumBands = null;
    this.transparent = params.get('transparent') === '1' || params.get('transparent') === 'true';
    this.showHud = params.get('hud') === '1' || params.get('hud') === 'true';

    this.disposed = false;
    this.rafId = 0;
    this.lastFrameTime = 0;
    this.simTime = 0;
    this.mode = 'webgl';

    const initial = STATE_PRESETS[this.state];
    this.currentPrimary = new THREE.Color(initial.primary);
    this.currentSecondary = new THREE.Color(initial.secondary);
    this.currentCore = new THREE.Color(initial.core);
    this.currentObsidian = new THREE.Color(initial.obsidian);
    this.currentSpin = initial.spinSpeed;
    this.currentRingSpeed = initial.ringSpeed;
    this.currentScale = initial.scaleTarget;

    this.targetPrimaryColor = new THREE.Color(initial.primary);
    this.targetSecondaryColor = new THREE.Color(initial.secondary);
    this.targetCoreColor = new THREE.Color(initial.core);
    this.targetObsidianColor = new THREE.Color(initial.obsidian);

    this.applyDomTheme();
    this.initRenderer();
    this.bindEvents();
    this.startLoop();
  }

  applyDomTheme() {
    document.body.classList.toggle('is-transparent', this.transparent);
    document.body.classList.toggle('show-hud', this.showHud);
    const preset = STATE_PRESETS[this.state];
    document.documentElement.style.setProperty('--core-glow', preset.glowCss);
    document.documentElement.style.setProperty('--core-ring', preset.ringCss);
    if (this.hudStateEl) this.hudStateEl.textContent = `CORE // ${this.state.toUpperCase()}`;
    if (this.hudQualityEl) this.hudQualityEl.textContent = this.quality.toUpperCase();
    if (this.hudRendererEl) this.hudRendererEl.textContent = this.mode.toUpperCase();
    if (this.hudLevelEl) this.hudLevelEl.textContent = `LVL ${this.targetLevel.toFixed(2)}`;
  }

  initRenderer() {
    try {
      this.renderer = new THREE.WebGLRenderer({
        canvas: this.canvas,
        antialias: true,
        alpha: true,
        powerPreference: 'default'
      });
      this.renderer.setClearColor(0x040A10, this.transparent ? 0 : 1);
      this.scene = new THREE.Scene();
      this.camera = new THREE.PerspectiveCamera(40, 1, 0.1, 100);
      this.camera.position.set(0, 0, 7.35);

      this.buildThreeScene();
      this.mode = 'webgl';
    } catch {
      this.mode = 'canvas2d';
      this.ctx2d = this.canvas.getContext('2d');
    }

    this.resize();
    this.applyDomTheme();
    postWebViewMessage({
      type: 'ready',
      module: 'ai-core',
      renderer: this.mode,
      state: this.state,
      quality: this.quality
    });
  }

  buildThreeScene() {
    const preset = STATE_PRESETS[this.state];
    this.root = new THREE.Group();
    this.scene.add(this.root);

    this.glowTexture = createRadialGlowTexture(128);

    // Dual-layer volumetric center glow halo
    this.coreGlowMaterial = new THREE.SpriteMaterial({
      map: this.glowTexture,
      color: preset.primary,
      transparent: true,
      opacity: 0.44,
      blending: THREE.AdditiveBlending,
      depthWrite: false
    });
    this.coreGlowSprite = new THREE.Sprite(this.coreGlowMaterial);
    this.coreGlowSprite.scale.set(4.5, 4.5, 1);
    this.root.add(this.coreGlowSprite);

    this.innerPlasmaMaterial = new THREE.SpriteMaterial({
      map: this.glowTexture,
      color: preset.core,
      transparent: true,
      opacity: 0.56,
      blending: THREE.AdditiveBlending,
      depthWrite: false
    });
    this.innerPlasmaSprite = new THREE.Sprite(this.innerPlasmaMaterial);
    this.innerPlasmaSprite.scale.set(1.9, 1.9, 1);
    this.root.add(this.innerPlasmaSprite);

    // Translucent obsidian core shell for depth contrast
    const obsidianGeo = new THREE.IcosahedronGeometry(0.96, 1);
    this.obsidianMaterial = new THREE.MeshBasicMaterial({
      color: preset.obsidian,
      transparent: true,
      opacity: 0.58,
      depthWrite: false
    });
    this.obsidianShell = new THREE.Mesh(obsidianGeo, this.obsidianMaterial);
    this.root.add(this.obsidianShell);

    // Outer icosahedron holographic lattice
    const outerIcoGeo = new THREE.IcosahedronGeometry(1.54, 2);
    this.outerWireMaterial = new THREE.LineBasicMaterial({
      color: preset.primary,
      transparent: true,
      opacity: 0.58,
      blending: THREE.AdditiveBlending
    });
    const outerEdgesGeo = new THREE.EdgesGeometry(outerIcoGeo);
    this.outerLattice = new THREE.LineSegments(outerEdgesGeo, this.outerWireMaterial);
    this.root.add(this.outerLattice);

    // Lattice vertex node points
    const nodeGeo = createUniqueVertexGeometry(outerIcoGeo);
    outerIcoGeo.dispose();
    this.nodeMaterial = new THREE.PointsMaterial({
      color: preset.core,
      map: this.glowTexture,
      size: 0.16,
      transparent: true,
      opacity: 0.88,
      blending: THREE.AdditiveBlending,
      depthWrite: false
    });
    this.latticeNodes = new THREE.Points(nodeGeo, this.nodeMaterial);
    this.outerLattice.add(this.latticeNodes);

    // Secondary geodesic counter-cage
    const innerCageGeo = new THREE.IcosahedronGeometry(1.18, 1);
    const innerCageEdges = new THREE.EdgesGeometry(innerCageGeo);
    innerCageGeo.dispose();
    this.innerCageMaterial = new THREE.LineBasicMaterial({
      color: preset.secondary,
      transparent: true,
      opacity: 0.36,
      blending: THREE.AdditiveBlending
    });
    this.innerCage = new THREE.LineSegments(innerCageEdges, this.innerCageMaterial);
    this.root.add(this.innerCage);

    // Inner KYNOVELT triangle-prism core
    this.emblemPrimaryMaterial = new THREE.MeshBasicMaterial({
      color: preset.core,
      transparent: true,
      opacity: 0.94,
      blending: THREE.AdditiveBlending,
      side: THREE.DoubleSide
    });
    this.emblemAccentMaterial = new THREE.MeshBasicMaterial({
      color: preset.secondary,
      transparent: true,
      opacity: 0.80,
      blending: THREE.AdditiveBlending,
      side: THREE.DoubleSide
    });
    const emblem = createKynoveltEmblemCore(this.emblemPrimaryMaterial, this.emblemAccentMaterial);
    this.emblemCore = emblem.group;
    this.emblemPrismLine = emblem.prismLine;
    this.root.add(this.emblemCore);

    // Audio-reactive equatorial spectrum corona (dynamic radial energy filaments)
    const maxCorona = QUALITY_PROFILES.ultra.coronaBars;
    this.coronaPositions = new Float32Array(maxCorona * 6);
    this.coronaGeo = new THREE.BufferGeometry();
    this.coronaGeo.setAttribute('position', new THREE.BufferAttribute(this.coronaPositions, 3));
    this.coronaGeo.setDrawRange(0, QUALITY_PROFILES[this.quality].coronaBars * 2);
    this.coronaMaterial = new THREE.LineBasicMaterial({
      color: preset.core,
      transparent: true,
      opacity: 0.72,
      blending: THREE.AdditiveBlending
    });
    this.coronaRing = new THREE.LineSegments(this.coronaGeo, this.coronaMaterial);
    this.coronaRing.rotation.x = 0.28;
    this.root.add(this.coronaRing);

    // Orbiting telemetry rings
    this.ringGroupA = new THREE.Group();
    this.ringGroupA.rotation.set(0.46, 0.24, 0.14);
    this.ringMatA = new THREE.LineBasicMaterial({
      color: preset.primary,
      transparent: true,
      opacity: 0.68,
      blending: THREE.AdditiveBlending
    });
    this.ringMeshA = new THREE.LineSegments(createSegmentedRingGeometry(1.94, 48, 0.64, true), this.ringMatA);
    this.ringGroupA.add(this.ringMeshA);
    this.root.add(this.ringGroupA);

    this.ringGroupB = new THREE.Group();
    this.ringGroupB.rotation.set(-0.56, 0.38, -0.22);
    this.ringMatB = new THREE.MeshBasicMaterial({
      color: preset.secondary,
      transparent: true,
      opacity: 0.44,
      blending: THREE.AdditiveBlending
    });
    this.ringMeshB = new THREE.Mesh(new THREE.TorusGeometry(2.18, 0.012, 8, 96), this.ringMatB);
    this.ringMeshB.rotation.x = Math.PI * 0.5;
    this.ringGroupB.add(this.ringMeshB);

    this.pipMat = new THREE.MeshBasicMaterial({
      color: preset.core,
      transparent: true,
      opacity: 0.96,
      blending: THREE.AdditiveBlending
    });
    const pipGeo = new THREE.SphereGeometry(0.044, 10, 10);
    for (let i = 0; i < 3; i += 1) {
      const a = (i * Math.PI * 2) / 3;
      const pip = new THREE.Mesh(pipGeo, this.pipMat);
      pip.position.set(Math.cos(a) * 2.18, 0, Math.sin(a) * 2.18);
      this.ringGroupB.add(pip);
    }
    this.root.add(this.ringGroupB);

    this.ringGroupC = new THREE.Group();
    this.ringGroupC.rotation.set(0.20, -0.42, 0.64);
    this.ringMatC = new THREE.LineBasicMaterial({
      color: preset.core,
      transparent: true,
      opacity: 0.38,
      blending: THREE.AdditiveBlending
    });
    this.ringMeshC = new THREE.LineSegments(createSegmentedRingGeometry(2.44, 36, 0.44, true), this.ringMatC);
    this.ringGroupC.add(this.ringMeshC);
    this.root.add(this.ringGroupC);

    // Particle halo (allocated once at max ultra count, drawn via drawRange)
    const maxParticles = QUALITY_PROFILES.ultra.particles;
    this.particleBase = new Float32Array(maxParticles * 3);
    this.particlePhase = new Float32Array(maxParticles);
    const particlePositions = new Float32Array(maxParticles * 3);
    for (let i = 0; i < maxParticles; i += 1) {
      const u = Math.random();
      const v = Math.random();
      const theta = u * 2.0 * Math.PI;
      const phi = Math.acos(2.0 * v - 1.0);
      const radius = 1.72 + Math.random() * 1.18;
      const x = radius * Math.sin(phi) * Math.cos(theta);
      const y = radius * Math.sin(phi) * Math.sin(theta);
      const z = radius * Math.cos(phi);
      this.particleBase[i * 3] = x;
      this.particleBase[i * 3 + 1] = y;
      this.particleBase[i * 3 + 2] = z;
      particlePositions[i * 3] = x;
      particlePositions[i * 3 + 1] = y;
      particlePositions[i * 3 + 2] = z;
      this.particlePhase[i] = Math.random() * Math.PI * 2;
    }

    this.particleGeo = new THREE.BufferGeometry();
    this.particleGeo.setAttribute('position', new THREE.BufferAttribute(particlePositions, 3));
    this.particleGeo.setDrawRange(0, QUALITY_PROFILES[this.quality].particles);
    this.particleMaterial = new THREE.PointsMaterial({
      color: preset.secondary,
      map: this.glowTexture,
      size: 0.115,
      transparent: true,
      opacity: 0.74,
      blending: THREE.AdditiveBlending,
      depthWrite: false
    });
    this.particleHalo = new THREE.Points(this.particleGeo, this.particleMaterial);
    this.root.add(this.particleHalo);
  }

  resize() {
    const width = Math.max(1, this.canvas.clientWidth || window.innerWidth || 300);
    const height = Math.max(1, this.canvas.clientHeight || window.innerHeight || 300);
    const profile = QUALITY_PROFILES[this.quality];
    const dpr = Math.min(window.devicePixelRatio || 1, profile.maxDpr);

    if (this.mode === 'webgl' && this.renderer) {
      this.renderer.setPixelRatio(dpr);
      this.renderer.setSize(width, height, false);
      this.camera.aspect = width / height;
      this.camera.updateProjectionMatrix();
    } else if (this.ctx2d) {
      this.canvas.width = Math.floor(width * dpr);
      this.canvas.height = Math.floor(height * dpr);
      this.ctx2d.setTransform(dpr, 0, 0, dpr, 0, 0);
    }
  }

  setState(state, level, quality, transparent, hud) {
    const nextState = state !== undefined && state !== null ? normalizeState(state) : this.state;
    const stateChanged = nextState !== this.state;
    this.state = nextState;

    const preset = STATE_PRESETS[this.state];
    this.targetPrimaryColor.setHex(preset.primary);
    this.targetSecondaryColor.setHex(preset.secondary);
    this.targetCoreColor.setHex(preset.core);
    this.targetObsidianColor.setHex(preset.obsidian);

    if (level !== undefined && level !== null) {
      this.targetLevel = clamp01(level);
    }
    if (transparent !== undefined && transparent !== null) {
      this.transparent = Boolean(transparent);
      if (this.renderer) {
        this.renderer.setClearColor(0x040A10, this.transparent ? 0 : 1);
      }
    }
    if (hud !== undefined && hud !== null) {
      this.showHud = Boolean(hud);
    }
    if (quality !== undefined && quality !== null) {
      this.setQuality(quality);
    }

    this.applyDomTheme();
    if (stateChanged) {
      postWebViewMessage({ type: 'stateChanged', state: this.state, quality: this.quality });
    }
  }

  setLevel(level) {
    this.targetLevel = clamp01(level);
    if (this.hudLevelEl) this.hudLevelEl.textContent = `LVL ${this.targetLevel.toFixed(2)}`;
  }

  setSpectrum(bands) {
    if (Array.isArray(bands) && bands.length > 0) {
      this.spectrumBands = bands.map(clamp01);
    } else {
      this.spectrumBands = null;
    }
  }

  setQuality(quality) {
    const next = normalizeQuality(quality);
    if (next === this.quality) return;
    this.quality = next;
    const profile = QUALITY_PROFILES[this.quality];
    if (this.particleGeo) {
      this.particleGeo.setDrawRange(0, profile.particles);
    }
    if (this.coronaGeo) {
      this.coronaGeo.setDrawRange(0, profile.coronaBars * 2);
    }
    this.resize();
    this.applyDomTheme();
  }

  setTransparent(enabled) {
    this.transparent = Boolean(enabled);
    if (this.renderer) {
      this.renderer.setClearColor(0x040A10, this.transparent ? 0 : 1);
    }
    this.applyDomTheme();
  }

  getState() {
    return {
      state: this.state,
      level: this.targetLevel,
      quality: this.quality,
      transparent: this.transparent,
      renderer: this.mode
    };
  }

  bindEvents() {
    this.onResize = () => this.resize();
    window.addEventListener('resize', this.onResize);

    if (typeof ResizeObserver !== 'undefined') {
      this.resizeObserver = new ResizeObserver(() => this.resize());
      this.resizeObserver.observe(document.getElementById('stage'));
    }

    this.onVisibility = () => {
      if (!document.hidden) {
        this.lastFrameTime = performance.now();
      }
    };
    document.addEventListener('visibilitychange', this.onVisibility);

    this.onWebViewMessage = (event) => {
      let msg = event && event.data;
      if (typeof msg === 'string') {
        try {
          msg = JSON.parse(msg);
        } catch {
          return;
        }
      }
      if (!msg || typeof msg !== 'object') return;
      switch (msg.type) {
        case 'setState':
          this.setState(msg.state, msg.level, msg.quality, msg.transparent, msg.hud);
          if (Array.isArray(msg.spectrum)) {
            this.setSpectrum(msg.spectrum);
          }
          break;
        case 'setHud':
          this.showHud = Boolean(msg.hud);
          this.applyDomTheme();
          break;
        case 'setLevel':
          this.setLevel(msg.level);
          break;
        case 'setSpectrum':
          this.setSpectrum(msg.bands || msg.spectrum);
          break;
        case 'setQuality':
          this.setQuality(msg.quality);
          break;
        case 'setTransparent':
          this.setTransparent(msg.transparent);
          break;
        case 'ping':
          postWebViewMessage({ type: 'pong', ...this.getState() });
          break;
        default:
          break;
      }
    };

    if (window.chrome && window.chrome.webview) {
      window.chrome.webview.addEventListener('message', this.onWebViewMessage);
    }
  }

  startLoop() {
    const tick = (now) => {
      if (this.disposed) return;
      this.rafId = window.requestAnimationFrame(tick);

      if (document.hidden) return;
      const profile = QUALITY_PROFILES[this.quality];
      const frameInterval = 1000 / profile.targetFps;
      if (this.lastFrameTime && now - this.lastFrameTime < frameInterval * 0.92) {
        return;
      }

      const dt = this.lastFrameTime ? Math.min(0.1, (now - this.lastFrameTime) / 1000) : 1 / 60;
      this.lastFrameTime = now;
      this.update(dt);
      this.render();
    };
    this.rafId = window.requestAnimationFrame(tick);
  }

  update(dt) {
    const preset = STATE_PRESETS[this.state];
    const blend = 1 - Math.exp(-dt * 6.5);

    this.currentLevel += (this.targetLevel - this.currentLevel) * (1 - Math.exp(-dt * 15));
    this.currentSpin += (preset.spinSpeed - this.currentSpin) * blend;
    this.currentRingSpeed += (preset.ringSpeed - this.currentRingSpeed) * blend;
    this.simTime += dt;

    this.currentPrimary.lerp(this.targetPrimaryColor, blend);
    this.currentSecondary.lerp(this.targetSecondaryColor, blend);
    this.currentCore.lerp(this.targetCoreColor, blend);
    this.currentObsidian.lerp(this.targetObsidianColor, blend);

    const audioPulse = this.currentLevel * 0.24;
    const harmonic = Math.sin(this.simTime * preset.pulseSpeed) * preset.pulseAmp;
    const targetScale = preset.scaleTarget + harmonic + audioPulse;
    this.currentScale += (targetScale - this.currentScale) * blend;

    if (this.mode !== 'webgl') return;

    this.outerWireMaterial.color.copy(this.currentPrimary);
    this.outerWireMaterial.opacity = Math.min(0.95, 0.50 + preset.opacityBoost + this.currentLevel * 0.30);
    this.nodeMaterial.color.copy(this.currentCore);
    this.innerCageMaterial.color.copy(this.currentSecondary);
    this.obsidianMaterial.color.copy(this.currentObsidian);
    this.coreGlowMaterial.color.copy(this.currentPrimary);
    this.coreGlowMaterial.opacity = Math.min(0.88, 0.36 + preset.opacityBoost + this.currentLevel * 0.36);
    this.innerPlasmaMaterial.color.copy(this.currentCore);
    this.innerPlasmaMaterial.opacity = Math.min(0.92, 0.44 + preset.opacityBoost + this.currentLevel * 0.34);
    this.emblemPrimaryMaterial.color.copy(this.currentCore);
    this.emblemAccentMaterial.color.copy(this.currentSecondary);
    this.emblemPrismLine.material.color.copy(this.currentCore);
    this.coronaMaterial.color.copy(this.currentCore);
    this.coronaMaterial.opacity = Math.min(0.95, 0.38 + preset.opacityBoost + this.currentLevel * 0.42);
    this.ringMatA.color.copy(this.currentPrimary);
    this.ringMatB.color.copy(this.currentSecondary);
    this.ringMatC.color.copy(this.currentCore);
    this.pipMat.color.copy(this.currentCore);
    this.particleMaterial.color.copy(this.currentSecondary);

    this.root.scale.setScalar(this.currentScale);
    const glowScale = 4.2 + this.currentLevel * 1.55 + harmonic * 3.0;
    this.coreGlowSprite.scale.set(glowScale, glowScale, 1);
    const plasmaScale = 1.75 + this.currentLevel * 0.85 + harmonic * 1.8;
    this.innerPlasmaSprite.scale.set(plasmaScale, plasmaScale, 1);

    this.obsidianShell.rotation.y -= dt * this.currentSpin * 0.65;
    this.outerLattice.rotation.y += dt * this.currentSpin;
    this.outerLattice.rotation.x += dt * this.currentSpin * 0.35;

    this.innerCage.rotation.y -= dt * this.currentSpin * 1.35;
    this.innerCage.rotation.z += dt * this.currentSpin * 0.5;

    this.emblemCore.rotation.y += dt * (this.currentSpin * 0.9 + 0.25);
    this.emblemCore.rotation.z = Math.sin(this.simTime * 1.2) * 0.08;
    const emblemPulse = 1 + this.currentLevel * 0.18 + Math.sin(this.simTime * preset.pulseSpeed * 1.2) * 0.04;
    this.emblemCore.scale.setScalar(emblemPulse);

    // Update equatorial audio-reactive spectrum corona
    const profile = QUALITY_PROFILES[this.quality];
    const barCount = profile.coronaBars;
    const coronaAttr = this.coronaGeo.getAttribute('position');
    const cArr = coronaAttr.array;
    const baseR = 1.62;
    for (let i = 0; i < barCount; i += 1) {
      const theta = (i / barCount) * Math.PI * 2;
      const cosT = Math.cos(theta);
      const sinT = Math.sin(theta);
      let bandEnergy = 0;
      if (this.spectrumBands && this.spectrumBands.length > 0) {
        const bandIdx = Math.floor((i / barCount) * this.spectrumBands.length) % this.spectrumBands.length;
        bandEnergy = this.spectrumBands[bandIdx];
      } else {
        const wave = 0.5 + 0.5 * Math.sin(this.simTime * (preset.pulseSpeed * 1.4) + i * 0.55);
        bandEnergy = this.currentLevel * (0.45 + 0.55 * wave) + wave * preset.turbulence;
      }
      const len = 0.06 + bandEnergy * 0.42;
      const pIdx = i * 6;
      cArr[pIdx] = cosT * baseR;
      cArr[pIdx + 1] = 0;
      cArr[pIdx + 2] = sinT * baseR;
      cArr[pIdx + 3] = cosT * (baseR + len);
      cArr[pIdx + 4] = Math.sin(this.simTime * 3.0 + i * 0.4) * bandEnergy * 0.06;
      cArr[pIdx + 5] = sinT * (baseR + len);
    }
    coronaAttr.needsUpdate = true;
    this.coronaRing.rotation.y += dt * this.currentRingSpeed * 0.55;

    this.ringMeshA.rotation.y += dt * this.currentRingSpeed;
    this.ringGroupB.rotation.z -= dt * this.currentRingSpeed * 0.85;
    this.ringGroupB.rotation.y += dt * this.currentRingSpeed * 0.45;
    this.ringMeshC.rotation.y += dt * this.currentRingSpeed * 1.15;

    const ringExpand = 1 + this.currentLevel * 0.14;
    this.ringGroupA.scale.setScalar(ringExpand);
    this.ringGroupB.scale.setScalar(1 + this.currentLevel * 0.09);

    const activeCount = profile.particles;
    const posAttr = this.particleGeo.getAttribute('position');
    const arr = posAttr.array;
    const ripple = 1 + this.currentLevel * 0.24;
    for (let i = 0; i < activeCount; i += 1) {
      const idx = i * 3;
      const wave = 1 + Math.sin(this.simTime * 2.2 + this.particlePhase[i]) * (0.04 + preset.turbulence * 0.35);
      const factor = wave * ripple;
      arr[idx] = this.particleBase[idx] * factor;
      arr[idx + 1] = this.particleBase[idx + 1] * factor;
      arr[idx + 2] = this.particleBase[idx + 2] * factor;
    }
    posAttr.needsUpdate = true;
    this.particleHalo.rotation.y += dt * (this.currentSpin * 0.42 + 0.08);
    this.particleHalo.rotation.x = Math.sin(this.simTime * 0.45) * 0.16;

    if (this.reticle) {
      this.reticle.style.transform = `rotate(${(this.simTime * 9) % 360}deg) scale(${(1 + this.currentLevel * 0.065).toFixed(3)})`;
    }
  }

  render() {
    if (this.mode === 'webgl' && this.renderer) {
      this.renderer.render(this.scene, this.camera);
      return;
    }
    if (!this.ctx2d) return;

    const ctx = this.ctx2d;
    const w = this.canvas.clientWidth || 300;
    const h = this.canvas.clientHeight || 300;
    const cx = w * 0.5;
    const cy = h * 0.5;
    const radius = Math.min(w, h) * 0.28;

    ctx.clearRect(0, 0, w, h);
    if (!this.transparent) {
      ctx.fillStyle = '#040A10';
      ctx.fillRect(0, 0, w, h);
    }

    const strokeColor = `#${this.currentPrimary.getHexString()}`;
    const secondaryColor = `#${this.currentSecondary.getHexString()}`;
    const accentColor = `#${this.currentCore.getHexString()}`;

    ctx.save();
    ctx.translate(cx, cy);

    const pulse = 1 + this.currentLevel * 0.20 + Math.sin(this.simTime * 3.2) * 0.04;

    const grad = ctx.createRadialGradient(0, 0, radius * 0.1, 0, 0, radius * 1.4 * pulse);
    grad.addColorStop(0, `${accentColor}44`);
    grad.addColorStop(0.5, `${strokeColor}22`);
    grad.addColorStop(1, 'transparent');
    ctx.fillStyle = grad;
    ctx.beginPath();
    ctx.arc(0, 0, radius * 1.4 * pulse, 0, Math.PI * 2);
    ctx.fill();

    ctx.strokeStyle = strokeColor;
    ctx.lineWidth = 1.75;
    ctx.beginPath();
    ctx.arc(0, 0, radius * pulse, 0, Math.PI * 2);
    ctx.stroke();

    ctx.save();
    ctx.rotate(this.simTime * this.currentRingSpeed);
    ctx.strokeStyle = accentColor;
    ctx.setLineDash([14, 8, 4, 8]);
    ctx.beginPath();
    ctx.arc(0, 0, radius * 1.24 * pulse, 0, Math.PI * 2);
    ctx.stroke();
    ctx.restore();

    ctx.save();
    ctx.rotate(-this.simTime * this.currentRingSpeed * 0.7);
    ctx.strokeStyle = secondaryColor;
    ctx.setLineDash([6, 10]);
    ctx.beginPath();
    ctx.arc(0, 0, radius * 0.72 * pulse, 0, Math.PI * 2);
    ctx.stroke();
    ctx.restore();

    ctx.restore();
  }

  dispose() {
    this.disposed = true;
    if (this.rafId) window.cancelAnimationFrame(this.rafId);
    window.removeEventListener('resize', this.onResize);
    document.removeEventListener('visibilitychange', this.onVisibility);
    if (this.resizeObserver) this.resizeObserver.disconnect();
    if (window.chrome && window.chrome.webview) {
      window.chrome.webview.removeEventListener('message', this.onWebViewMessage);
    }
    if (this.scene) {
      this.scene.traverse((obj) => {
        if (obj.geometry && typeof obj.geometry.dispose === 'function') {
          obj.geometry.dispose();
        }
        if (obj.material) {
          const mats = Array.isArray(obj.material) ? obj.material : [obj.material];
          for (const mat of mats) {
            if (mat && typeof mat.dispose === 'function') mat.dispose();
          }
        }
      });
    }
    if (this.glowTexture) this.glowTexture.dispose();
    if (this.renderer) {
      this.renderer.dispose();
    }
  }
}

const controller = new KynoveltCoreController();

window.kynoveltCore = {
  setState: (state, level, quality) => controller.setState(state, level, quality),
  setLevel: (level) => controller.setLevel(level),
  setSpectrum: (bands) => controller.setSpectrum(bands),
  setQuality: (quality) => controller.setQuality(quality),
  setTransparent: (transparent) => controller.setTransparent(transparent),
  getState: () => controller.getState(),
  dispose: () => controller.dispose()
};
