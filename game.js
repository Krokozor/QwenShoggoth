/* Gravity Well — one-button space arcade. Pure HTML5 Canvas + vanilla JS.
   Strictly per docs/GDD.md. Sections: 1 Constants, 2 State, 3 Input,
   4 Generation, 5 Physics, 6 Render, 7 Screens, 8 Main loop. */
(function () {
  'use strict';

  // ============================================================
  // 1. Constants (all numbers from GDD)
  // ============================================================
  const CFG = {
    W: 1280, H: 720,
    ship: { r: 8, speed0: 260, speedGrowth: 8, speedMax: 600, velClamp: 700 },
    grav: {
      muBase: 90000,          // mu = muBase * massScale
      massScaleMin: 0.7, massScaleMax: 1.6,
      pullRadiusFactor: 6,    // pullRadius = planet.r * 6
      maxAccel: 1400          // px/s^2
    },
    planet: { rMin: 24, rMax: 56, yMin: 100, yMax: 620, stepMin: 380, stepMax: 620 },
    cell: { r: 6, value: 10, magnet: 4, countMin: 1, countMax: 4, arcSpan: 0.6, ringMin: 30, ringMax: 60 },
    asteroid: { rMin: 10, rMax: 22, drift: 40, minDistPlanet: 120, minDistCell: 80, chanceBase: 0.3, chanceMax: 0.85 },
    spawn: { ahead: 600, cleanupBehind: 400 },
    death: { outMin: -40, outMax: 760 }, // y < -40 or y > H+40
    score: { cellValue: 10, distDiv: 10, multStep: 1000 },
    feel: {
      trailLen: 20, trailW0: 6, trailW1: 1, trailA0: 0.8,
      particles: { min: 8, max: 12, speedMin: 100, speedMax: 200, life: 0.4 },
      shake: { amp: 12, decay: 0.9, time: 0.5 },
      hitStop: { scale: 0.2, time: 0.3 },
      parallax: [0.2, 0.5]
    },
    dtMax: 0.033,
    bestKey: 'gravitywell.best'
  };

  const PALETTE = ['#0ff', '#f0f', '#7df9ff', '#ff6ec7', '#9f6bff', '#39ff14'];

  // ============================================================
  // 2. State
  // ============================================================
  const canvas = document.getElementById('game');
  const ctx = canvas.getContext('2d');

  let state; // 'start' | 'play' | 'paused' | 'dead'
  let ship, planets, cells, asteroids, trail, camera;
  let speed, t, startX, cellsScore, holding;
  let spawnX, shakeAmp, hitStopT, deathAt, best;
  let stars = [];
  let nearPlanet = null; // планета для индикации притяжения
  let muted = false; // звук (T-3), переключается клавишей M
  try { muted = localStorage.getItem('gravitywell.muted') === '1'; } catch (e) { /* ignore */ }

  try { best = parseInt(localStorage.getItem(CFG.bestKey) || '0', 10) || 0; }
  catch (e) { best = 0; }

  function rand(a, b) { return a + Math.random() * (b - a); }
  function randInt(a, b) { return Math.floor(rand(a, b + 1)); }
  function pick(arr) { return arr[Math.floor(Math.random() * arr.length)]; }

  function makeStars() {
    stars = [];
    for (let layer = 0; layer < 2; layer++) {
      const n = layer === 0 ? 90 : 60;
      for (let i = 0; i < n; i++) {
        stars.push({
          x: Math.random() * CFG.W * 2,
          y: Math.random() * CFG.H,
          r: layer === 0 ? rand(0.5, 1.2) : rand(1, 2.2),
          layer: layer
        });
      }
    }
  }

  function reset() {
    ship = { x: 200, y: CFG.H / 2, vx: CFG.ship.speed0, vy: 0, r: CFG.ship.r };
    planets = []; cells = []; asteroids = []; trail = [];
    particleCount = 0; // пул частиц обнуляется целиком (T-3)
    camera = { x: ship.x - CFG.W * 0.3, y: 0 };
    speed = CFG.ship.speed0;
    t = 0;
    startX = ship.x;
    cellsScore = 0;
    holding = false;
    nearPlanet = null;
    spawnX = ship.x + 500; // первая планета чуть впереди
    shakeAmp = 0;
    hitStopT = 0;
    deathAt = 0;
    makeStars();
    spawnAhead();
  }

  // ============================================================
  // 3. Input
  // ============================================================
  function press() {
    if (state === 'start') { state = 'play'; holding = true; return; }
    if (state === 'paused') { state = 'play'; holding = false; return; }
    if (state === 'dead') {
      // защита от мгновенного рестарта тем же нажатием
      if (performance.now() - deathAt > 400) { reset(); state = 'play'; holding = true; }
      return;
    }
    holding = true;
  }
  function release() { holding = false; }

  canvas.addEventListener('mousedown', function (e) { e.preventDefault(); press(); });
  window.addEventListener('mouseup', release);
  canvas.addEventListener('touchstart', function (e) { e.preventDefault(); press(); }, { passive: false });
  window.addEventListener('touchend', release);
  window.addEventListener('keydown', function (e) {
    if (e.code === 'Space') { e.preventDefault(); if (!e.repeat) press(); return; }
    if (e.code === 'Escape') {
      // пауза только во время игры (T-3); гул притяжения глушим — на паузе
      // притяжения нет, и гудеть должно только живое действие
      if (state === 'play') { state = 'paused'; holding = false; updateHum(false); }
      else if (state === 'paused') { state = 'play'; }
      return;
    }
    if (e.code === 'KeyM') {
      muted = !muted;
      try { localStorage.setItem('gravitywell.muted', muted ? '1' : '0'); } catch (err) { /* ignore */ }
      if (!muted) beep(660, 0.06, 'square'); // слышимость переключения
    }
  });
  window.addEventListener('keyup', function (e) {
    if (e.code === 'Space') release();
  });

  // ============================================================
  // 4. Generation
  // ============================================================
  function makePlanet(x, y, r) {
    const massScale = rand(CFG.grav.massScaleMin, CFG.grav.massScaleMax);
    return {
      x: x, y: y, r: r,
      mu: CFG.grav.muBase * massScale,
      pullRadius: r * CFG.grav.pullRadiusFactor,
      color: pick(PALETTE),
      color2: pick(PALETTE)
    };
  }

  function spawnCellsAround(planet, count) {
    const mode = Math.random() < 0.6 ? 'arc' : 'chain';
    if (mode === 'arc') {
      const th0 = rand(0, Math.PI * 2);
      const ringR = planet.r + rand(CFG.cell.ringMin, CFG.cell.ringMax);
      for (let i = 0; i < count; i++) {
        const th = th0 + (count === 1 ? 0 : (i / (count - 1) - 0.5) * 2 * CFG.cell.arcSpan);
        cells.push({ x: planet.x + Math.cos(th) * ringR, y: planet.y + Math.sin(th) * ringR, r: CFG.cell.r, taken: false });
      }
    } else {
      const x0 = planet.x + rand(120, 200);
      const y0 = rand(CFG.planet.yMin, CFG.planet.yMax);
      for (let i = 0; i < count; i++) {
        cells.push({ x: x0 + i * 45, y: y0 + Math.sin(i) * 20, r: CFG.cell.r, taken: false });
      }
    }
  }

  function spawnAsteroid(x, y) {
    // не ближе 120 px к планете и 80 px к ячейкам (GDD 2.5)
    for (let i = 0; i < planets.length; i++) {
      const p = planets[i];
      if (Math.hypot(x - p.x, y - p.y) < CFG.asteroid.minDistPlanet + p.r) return;
    }
    for (let i = 0; i < cells.length; i++) {
      const c = cells[i];
      if (Math.hypot(x - c.x, y - c.y) < CFG.asteroid.minDistCell + c.r) return;
    }
    asteroids.push({
      x: x, y: y, r: rand(CFG.asteroid.rMin, CFG.asteroid.rMax),
      vy: Math.random() < 0.5 ? 0 : rand(-CFG.asteroid.drift, CFG.asteroid.drift),
      rot: rand(0, Math.PI * 2), rotV: rand(-1, 1)
    });
  }

  function asteroidChance() {
    return Math.min(CFG.asteroid.chanceMax, CFG.asteroid.chanceBase + t / 120);
  }

  function spawnAhead() {
    while (spawnX < camera.x + CFG.W + CFG.spawn.ahead) {
      spawnX += rand(CFG.planet.stepMin, CFG.planet.stepMax);
      const planet = makePlanet(spawnX, rand(CFG.planet.yMin, CFG.planet.yMax), rand(CFG.planet.rMin, CFG.planet.rMax));
      planets.push(planet);
      spawnCellsAround(planet, randInt(CFG.cell.countMin, CFG.cell.countMax));
      if (Math.random() < asteroidChance()) {
        spawnAsteroid(spawnX + rand(-150, 150), rand(60, CFG.H - 60));
      }
    }
  }

  function cleanup() {
    const lim = camera.x - CFG.spawn.cleanupBehind;
    planets = planets.filter(function (p) { return p.x + p.r > lim; });
    cells = cells.filter(function (c) { return c.x > lim && !c.taken; });
    asteroids = asteroids.filter(function (a) { return a.x + a.r > lim; });
  }

  // ============================================================
  // 5. Physics
  // ============================================================
  function nearestPlanet() {
    let bestP = null, bestD = Infinity;
    for (let i = 0; i < planets.length; i++) {
      const p = planets[i];
      const d = Math.hypot(p.x - ship.x, p.y - ship.y);
      if (d < bestD) { bestD = d; bestP = p; }
    }
    return { planet: bestP, dist: bestD };
  }

  function gravityAccel(planet) {
    // упрощённый обратный квадрат, по GDD §2.2
    const dx = planet.x - ship.x, dy = planet.y - ship.y;
    const d = Math.hypot(dx, dy);
    if (d >= planet.pullRadius) return null;
    const minD2 = planet.r * planet.r;
    const F = planet.mu / Math.max(d * d, minD2);
    let a = F / ship.r; // ship.mass = r (условно), a = F/mass
    if (a > CFG.grav.maxAccel) a = CFG.grav.maxAccel;
    const inv = 1 / Math.max(d, 0.0001);
    return { ax: dx * inv * a, ay: dy * inv * a };
  }

  function distance() { return (ship.x - startX) / CFG.score.distDiv; }
  function multiplier() { return 1 + Math.floor(distance() / CFG.score.multStep); }
  function hudScore() { return cellsScore + Math.floor(distance() * multiplier()); }

  // пул частиц (T-3): фиксированный массив, переиспользование объектов —
  // без аллокаций и splice в горячем пути, стабильные 60 FPS
  const PARTICLE_POOL = 256;
  const particlePool = [];
  let particleCount = 0; // активные частицы: [0, particleCount)
  for (let i = 0; i < PARTICLE_POOL; i++) {
    particlePool.push({ x: 0, y: 0, vx: 0, vy: 0, life: 0, maxLife: 1 });
  }

  function spawnParticles(x, y) {
    const n = randInt(CFG.feel.particles.min, CFG.feel.particles.max);
    for (let i = 0; i < n; i++) {
      let p;
      if (particleCount < PARTICLE_POOL) {
        p = particlePool[particleCount++];
      } else {
        // пул полон: переиспользуем самую «старую» частицу
        p = particlePool[0];
        for (let j = 1; j < PARTICLE_POOL; j++) {
          if (particlePool[j].life < p.life) { p = particlePool[j]; break; }
        }
      }
      const ang = rand(0, Math.PI * 2);
      const sp = rand(CFG.feel.particles.speedMin, CFG.feel.particles.speedMax);
      p.x = x; p.y = y;
      p.vx = Math.cos(ang) * sp; p.vy = Math.sin(ang) * sp;
      p.life = CFG.feel.particles.life; p.maxLife = CFG.feel.particles.life;
    }
  }

  // звук (WebAudio, без файлов) — опционально; mute по клавише M
  let audioCtx = null;
  function ensureAudio() {
    if (!audioCtx) {
      try { audioCtx = new (window.AudioContext || window.webkitAudioContext)(); }
      catch (e) { return null; }
    }
    if (audioCtx.state === 'suspended') { try { audioCtx.resume(); } catch (e) { /* ignore */ } }
    return audioCtx;
  }
  function beep(freq, dur, type) {
    if (muted) return;
    try {
      const ac = ensureAudio();
      if (!ac) return;
      const o = ac.createOscillator();
      const g = ac.createGain();
      o.type = type || 'square';
      o.frequency.value = freq;
      g.gain.setValueAtTime(0.08, ac.currentTime);
      g.gain.exponentialRampToValueAtTime(0.001, ac.currentTime + dur);
      o.connect(g); g.connect(ac.destination);
      o.start(); o.stop(ac.currentTime + dur);
    } catch (e) { /* звук не критичен */ }
  }
  function deathSound() {
    if (muted) return;
    try {
      const ac = ensureAudio();
      if (!ac) return;
      const len = Math.floor(ac.sampleRate * 0.3);
      const buf = ac.createBuffer(1, len, ac.sampleRate);
      const data = buf.getChannelData(0);
      for (let i = 0; i < len; i++) data[i] = (Math.random() * 2 - 1) * (1 - i / len);
      const src = ac.createBufferSource();
      const g = ac.createGain();
      g.gain.value = 0.15;
      src.buffer = buf; src.connect(g); g.connect(ac.destination);
      src.start();
    } catch (e) { /* ignore */ }
  }

  // низкий гул при притяжении (T-3): один осциллятор, gain плавно меняется
  let humOsc = null, humGain = null;
  function updateHum(active) {
    try {
      if (active && !muted) {
        const ac = ensureAudio();
        if (!ac) return;
        if (!humOsc) {
          humOsc = ac.createOscillator();
          humGain = ac.createGain();
          humOsc.type = 'sawtooth';
          humOsc.frequency.value = 55;
          humGain.gain.value = 0;
          humOsc.connect(humGain); humGain.connect(ac.destination);
          humOsc.start();
        }
        humGain.gain.setTargetAtTime(0.05, ac.currentTime, 0.05);
      } else if (humOsc) {
        const ac = audioCtx;
        humGain.gain.setTargetAtTime(0, ac.currentTime, 0.05);
      }
    } catch (e) { /* ignore */ }
  }

  function die() {
    if (state !== 'play') return;
    state = 'dead';
    deathAt = performance.now();
    updateHum(false); // гул притяжения глушим при смерти
    shakeAmp = CFG.feel.shake.amp;
    hitStopT = CFG.feel.hitStop.time;
    const s = hudScore();
    if (s > best) {
      best = s;
      try { localStorage.setItem(CFG.bestKey, String(best)); } catch (e) { /* ignore */ }
    }
    deathSound();
  }

  function update(dt) {
    // hit-stop при смерти (GDD §4)
    if (state === 'dead' && hitStopT > 0) {
      hitStopT -= dt;
      dt *= CFG.feel.hitStop.scale;
    }

    if (state === 'play') {
      t += dt;
      // скорость мира растёт: +8 px/s каждую секунду, максимум 600
      speed = Math.min(CFG.ship.speedMax, CFG.ship.speed0 + CFG.ship.speedGrowth * t);

      // гравитация к ближайшей планете при зажатой кнопке
      nearPlanet = null;
      if (holding) {
        const np = nearestPlanet();
        if (np.planet) {
          const acc = gravityAccel(np.planet);
          if (acc) {
            ship.vx += acc.ax * dt;
            ship.vy += acc.ay * dt;
            nearPlanet = np.planet;
          }
        }
      }
      updateHum(!!nearPlanet); // низкий гул, пока действует притяжение (T-3)

      // горизонталь: всегда вправо с текущей скоростью (GDD 2.1);
      // гравитация влияет только на вертикальную составляющую
      ship.vx = speed;
      // кламп вертикальной скорости по модулю 700
      if (Math.abs(ship.vy) > CFG.ship.velClamp) {
        ship.vy *= CFG.ship.velClamp / Math.abs(ship.vy);
      }

      ship.x += ship.vx * dt;
      ship.y += ship.vy * dt;

      // трейл
      trail.push({ x: ship.x, y: ship.y });
      if (trail.length > CFG.feel.trailLen) trail.shift();

      // сбор ячеек
      for (let i = 0; i < cells.length; i++) {
        const c = cells[i];
        if (c.taken) continue;
        if (Math.hypot(c.x - ship.x, c.y - ship.y) < ship.r + c.r + CFG.cell.magnet) {
          c.taken = true;
          cellsScore += CFG.score.cellValue * multiplier();
          spawnParticles(c.x, c.y);
          beep(880, 0.05, 'square');
        }
      }

      // астероиды: дрейф + коллизия
      for (let i = 0; i < asteroids.length; i++) {
        const a = asteroids[i];
        a.y += a.vy * dt;
        a.rot += a.rotV * dt;
        if (Math.hypot(a.x - ship.x, a.y - ship.y) < ship.r + a.r) { die(); break; }
      }

      // касание планеты = смерть (GDD 2.2)
      if (state === 'play') {
        for (let i = 0; i < planets.length; i++) {
          const p = planets[i];
          if (Math.hypot(p.x - ship.x, p.y - ship.y) < ship.r + p.r) { die(); break; }
        }
      }

      // вылет за вертикальные границы = смерть
      if (state === 'play' && (ship.y < CFG.death.outMin || ship.y > CFG.death.outMax)) die();
    }

    // частицы живут всегда (в т.ч. во время hit-stop); пул — swap-remove,
    // без splice и аллокаций (T-3)
    for (let i = 0; i < particleCount; i++) {
      const p = particlePool[i];
      p.life -= dt;
      if (p.life <= 0) {
        // swap с последней активной, текущий индекс повторяем
        const lastP = particlePool[--particleCount];
        particlePool[particleCount] = p;
        particlePool[i] = lastP;
        i--;
        continue;
      }
      p.x += p.vx * dt;
      p.y += p.vy * dt;
    }

    // камера (GDD 2.7)
    camera.x = ship.x - CFG.W * 0.3;
    camera.y += (ship.y - CFG.H / 2 - camera.y) * Math.min(1, 3 * dt);

    // screen shake: экспоненциальное затухание
    if (shakeAmp > 0.1) shakeAmp *= CFG.feel.shake.decay;
    else shakeAmp = 0;

    if (state === 'play') {
      spawnAhead();
      cleanup();
    }
  }

  // ============================================================
  // 6. Render
  // ============================================================
  function drawBackground() {
    ctx.fillStyle = '#000';
    ctx.fillRect(0, 0, CFG.W, CFG.H);
    // 2 слоя звёзд с параллаксом 0.2x и 0.5x (GDD §4)
    for (let i = 0; i < stars.length; i++) {
      const s = stars[i];
      const f = CFG.feel.parallax[s.layer];
      let sx = (s.x - camera.x * f) % (CFG.W * 2);
      if (sx < 0) sx += CFG.W * 2;
      if (sx > CFG.W) continue;
      const sy = s.y - camera.y * f * 0.3;
      ctx.globalAlpha = s.layer === 0 ? 0.5 : 0.9;
      ctx.fillStyle = '#fff';
      ctx.beginPath();
      ctx.arc(sx, sy, s.r, 0, Math.PI * 2);
      ctx.fill();
    }
    ctx.globalAlpha = 1;
  }

  function drawPlanets() {
    for (let i = 0; i < planets.length; i++) {
      const p = planets[i];
      const sx = p.x - camera.x, sy = p.y - camera.y;
      if (sx < -p.r - 60 || sx > CFG.W + p.r + 60) continue;
      const glow = (p === nearPlanet);
      ctx.save();
      ctx.shadowBlur = glow ? 40 : 25;
      ctx.shadowColor = p.color;
      // свечение
      const grad = ctx.createRadialGradient(sx, sy, p.r * 0.3, sx, sy, p.r);
      grad.addColorStop(0, p.color2);
      grad.addColorStop(1, p.color);
      ctx.fillStyle = grad;
      ctx.beginPath();
      ctx.arc(sx, sy, p.r, 0, Math.PI * 2);
      ctx.fill();
      // ядро
      ctx.shadowBlur = 0;
      ctx.fillStyle = 'rgba(255,255,255,0.15)';
      ctx.beginPath();
      ctx.arc(sx - p.r * 0.25, sy - p.r * 0.25, p.r * 0.45, 0, Math.PI * 2);
      ctx.fill();
      ctx.restore();
    }
  }

  function drawCells() {
    ctx.save();
    ctx.shadowBlur = 12;
    ctx.shadowColor = '#ff0';
    ctx.fillStyle = '#ffe066';
    for (let i = 0; i < cells.length; i++) {
      const c = cells[i];
      if (c.taken) continue;
      const sx = c.x - camera.x, sy = c.y - camera.y;
      if (sx < -20 || sx > CFG.W + 20) continue;
      ctx.beginPath();
      ctx.arc(sx, sy, c.r, 0, Math.PI * 2);
      ctx.fill();
    }
    ctx.restore();
  }

  function drawAsteroids() {
    ctx.save();
    ctx.fillStyle = '#8899aa';
    ctx.strokeStyle = '#556';
    ctx.lineWidth = 2;
    for (let i = 0; i < asteroids.length; i++) {
      const a = asteroids[i];
      const sx = a.x - camera.x, sy = a.y - camera.y;
      if (sx < -a.r - 20 || sx > CFG.W + a.r + 20) continue;
      ctx.save();
      ctx.translate(sx, sy);
      ctx.rotate(a.rot);
      ctx.beginPath();
      // неровный многоугольник
      const n = 7;
      for (let k = 0; k < n; k++) {
        const ang = (k / n) * Math.PI * 2;
        const rr = a.r * (0.75 + 0.25 * Math.sin(k * 3.7 + a.r));
        if (k === 0) ctx.moveTo(Math.cos(ang) * rr, Math.sin(ang) * rr);
        else ctx.lineTo(Math.cos(ang) * rr, Math.sin(ang) * rr);
      }
      ctx.closePath();
      ctx.fill();
      ctx.stroke();
      ctx.restore();
    }
    ctx.restore();
  }

  function drawTrail() {
    if (trail.length < 2) return;
    ctx.save();
    ctx.lineCap = 'round';
    for (let i = 1; i < trail.length; i++) {
      const f = i / trail.length; // 0..1, хвост -> голова
      ctx.strokeStyle = '#0ff';
      ctx.globalAlpha = f * CFG.feel.trailA0;
      ctx.lineWidth = CFG.feel.trailW1 + f * (CFG.feel.trailW0 - CFG.feel.trailW1);
      ctx.beginPath();
      ctx.moveTo(trail[i - 1].x - camera.x, trail[i - 1].y - camera.y);
      ctx.lineTo(trail[i].x - camera.x, trail[i].y - camera.y);
      ctx.stroke();
    }
    ctx.restore();
  }

  function drawShip() {
    const sx = ship.x - camera.x, sy = ship.y - camera.y;
    ctx.save();
    ctx.shadowBlur = 15;
    ctx.shadowColor = '#0ff';
    ctx.fillStyle = '#0ff';
    ctx.translate(sx, sy);
    const ang = Math.atan2(ship.vy, ship.vx);
    ctx.rotate(ang);
    ctx.beginPath();
    ctx.moveTo(ship.r * 1.4, 0);
    ctx.lineTo(-ship.r, ship.r * 0.8);
    ctx.lineTo(-ship.r * 0.5, 0);
    ctx.lineTo(-ship.r, -ship.r * 0.8);
    ctx.closePath();
    ctx.fill();
    ctx.restore();
  }

  function drawParticles() {
    ctx.save();
    for (let i = 0; i < particleCount; i++) {
      const p = particlePool[i];
      const f = p.life / p.maxLife;
      ctx.globalAlpha = f;
      ctx.fillStyle = f > 0.5 ? '#fff' : '#ff0';
      ctx.beginPath();
      ctx.arc(p.x - camera.x, p.y - camera.y, 2.5 * f + 1, 0, Math.PI * 2);
      ctx.fill();
    }
    ctx.restore();
  }

  function drawPullLine() {
    if (!nearPlanet || state !== 'play') return;
    ctx.save();
    ctx.strokeStyle = 'rgba(0,255,255,0.25)';
    ctx.setLineDash([6, 8]);
    ctx.lineWidth = 1;
    ctx.beginPath();
    ctx.moveTo(ship.x - camera.x, ship.y - camera.y);
    ctx.lineTo(nearPlanet.x - camera.x, nearPlanet.y - camera.y);
    ctx.stroke();
    ctx.restore();
  }

  function drawHUD() {
    ctx.save();
    ctx.fillStyle = '#0ff';
    ctx.font = 'bold 20px monospace';
    ctx.textAlign = 'left';
    ctx.shadowBlur = 8;
    ctx.shadowColor = '#0ff';
    ctx.fillText('SCORE ' + hudScore(), 20, 34);
    ctx.fillText('DIST ' + Math.floor(distance()) + ' m', 20, 60);
    ctx.fillText('x' + multiplier(), 20, 86);
    ctx.textAlign = 'right';
    ctx.fillText('BEST ' + best, CFG.W - 20, 34);
    if (muted) {
      ctx.fillStyle = '#888';
      ctx.font = '16px monospace';
      ctx.fillText('MUTED (M)', CFG.W - 20, 58);
    }
    ctx.restore();
  }

  function render() {
    ctx.save();
    // screen shake
    if (shakeAmp > 0) {
      ctx.translate(rand(-shakeAmp, shakeAmp), rand(-shakeAmp, shakeAmp));
    }
    drawBackground();
    drawPlanets();
    drawCells();
    drawAsteroids();
    drawPullLine();
    drawTrail();
    if (state !== 'dead') drawShip();
    drawParticles();
    ctx.restore();
    drawHUD();
  }

  // ============================================================
  // 7. Screens (start / game over)
  // ============================================================
  function drawCentered(lines) {
    ctx.save();
    ctx.textAlign = 'center';
    ctx.shadowBlur = 20;
    for (let i = 0; i < lines.length; i++) {
      const l = lines[i];
      ctx.shadowColor = l.color || '#0ff';
      ctx.fillStyle = l.color || '#0ff';
      ctx.font = l.font || 'bold 24px monospace';
      ctx.fillText(l.text, CFG.W / 2, l.y);
    }
    ctx.restore();
  }

  function drawStartScreen() {
    drawCentered([
      { text: 'GRAVITY WELL', y: 260, font: 'bold 64px monospace', color: '#0ff' },
      { text: 'one-button space arcade', y: 310, font: '20px monospace', color: '#f0f' },
      { text: 'ДЕРЖИ МЫШЬ / ПРОБЕЛ — притяжение к планете', y: 400, font: '22px monospace' },
      { text: 'ОТПУСТИ — полёт по инерции', y: 435, font: '22px monospace' },
      { text: 'собирай ячейки, уклоняйся от астероидов и планет', y: 480, font: '18px monospace', color: '#ff0' },
      { text: 'ESC — пауза · M — звук вкл/выкл', y: 515, font: '16px monospace', color: '#888' },
      { text: 'НАЖМИ, ЧТОБЫ НАЧАТЬ', y: 560, font: 'bold 26px monospace', color: '#39ff14' }
    ]);
  }

  function drawDeathScreen() {
    ctx.save();
    ctx.fillStyle = 'rgba(0,0,0,0.55)';
    ctx.fillRect(0, 0, CFG.W, CFG.H);
    ctx.restore();
    drawCentered([
      { text: 'GAME OVER', y: 280, font: 'bold 64px monospace', color: '#f0f' },
      { text: 'SCORE ' + hudScore(), y: 360, font: 'bold 32px monospace' },
      { text: 'BEST ' + best, y: 405, font: '24px monospace', color: '#ff0' },
      { text: 'ПРОБЕЛ / КЛИК — рестарт', y: 490, font: '22px monospace', color: '#39ff14' }
    ]);
  }

  function drawPauseScreen() {
    ctx.save();
    ctx.fillStyle = 'rgba(0,0,0,0.55)';
    ctx.fillRect(0, 0, CFG.W, CFG.H);
    ctx.restore();
    drawCentered([
      { text: 'ПАУЗА', y: 330, font: 'bold 56px monospace', color: '#0ff' },
      { text: 'ESC — продолжить', y: 400, font: '22px monospace', color: '#39ff14' }
    ]);
  }

  // ============================================================
  // 8. Main loop
  // ============================================================
  let last = 0;
  function frame(now) {
    const dt = Math.min(CFG.dtMax, (now - last) / 1000 || 0);
    last = now;
    update(dt);
    render();
    if (state === 'start') drawStartScreen();
    if (state === 'paused') drawPauseScreen();
    if (state === 'dead') drawDeathScreen();
    requestAnimationFrame(frame);
  }

  // инициализация
  state = 'start';
  reset();
  state = 'start';
  requestAnimationFrame(function (now) { last = now; frame(now); });

  // экспорт для юнит-тестов физики (используется в тестах, в игре не нужен)
  if (typeof window !== 'undefined') {
    window.__gravitywell = {
      CFG: CFG,
      gravityAccel: gravityAccel,
      nearestPlanet: nearestPlanet,
      distance: distance,
      multiplier: multiplier,
      hudScore: hudScore,
      reset: reset,
      setState: function (s) { state = s; },
      getState: function () { return state; },
      getShip: function () { return ship; },
      getPlanets: function () { return planets; },
      setHolding: function (v) { holding = v; },
      isMuted: function () { return muted; },
      setMuted: function (v) { muted = !!v; },
      update: update
    };
  }
})();