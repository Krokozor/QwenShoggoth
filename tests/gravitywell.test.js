/* Юнит-тесты физики/логики Gravity Well в консоли (node).
   Запуск: node tests/gravitywell.test.js
   Эмулирует минимальный DOM, грузит game.js, гоняет проверки. */
'use strict';
const fs = require('fs');
const path = require('path');
const vm = require('vm');

// ---- минимальная эмуляция браузера ----
const listeners = {};
const canvasStub = {
  getContext: () => new Proxy({}, { get: (t, k) => (k === 'canvas' ? canvasStub : () => ({ addColorStop() {} })) }),
  addEventListener: (ev, fn) => { (listeners[ev] = listeners[ev] || []).push(fn); },
  width: 1280, height: 720
};
const sandbox = {
  console,
  performance: { now: () => Date.now() },
  requestAnimationFrame: () => {}, // не крутить цикл в тестах
  localStorage: { getItem: () => null, setItem: () => {} },
  document: { getElementById: () => canvasStub },
  Math, Infinity, parseInt, String, Array, Object, Proxy
};
sandbox.window = sandbox;
sandbox.window.addEventListener = (ev, fn) => { (listeners[ev] = listeners[ev] || []).push(fn); };
vm.createContext(sandbox);
vm.runInContext(fs.readFileSync(path.join(__dirname, '..', 'game.js'), 'utf8'), sandbox, { filename: 'game.js' });

const GW = sandbox.window.__gravitywell;
if (!GW) { console.error('FAIL: __gravitywell не экспортирован'); process.exit(1); }

let passed = 0, failed = 0;
function check(name, cond) {
  if (cond) { passed++; console.log('  ok  ' + name); }
  else { failed++; console.error('  FAIL ' + name); }
}

// ---- 1. Гравитация: направление и величина (GDD 2.2) ----
GW.reset();
GW.setState('play');
const ship = GW.getShip();
const planets = GW.getPlanets();
check('планеты сгенерированы при старте', planets.length > 0);

// у поверхности: a = mu / r² = 90000/1600 = 56.25 (кламп minD2 = r²)
ship.x = 0; ship.y = 0;
const acc = GW.gravityAccel({ x: 40, y: 0, r: 40, mu: 90000 * ship.r, pullRadius: 240 });
check('у поверхности a ≈ 56 px/s² (mu/r²)', acc && Math.abs(acc.ax - 56.25) < 0.01 && Math.abs(acc.ay) < 0.01);
// на границе зоны притяжения сила ~ 0 (d >= pullRadius -> null)
check('вне зоны притяжения — нет ускорения', GW.gravityAccel({ x: 240, y: 0, r: 40, mu: 90000 * ship.r, pullRadius: 240 }) === null);
// направление к планете (планета справа -> ax > 0)
const acc2 = GW.gravityAccel({ x: 100, y: 0, r: 40, mu: 90000 * ship.r, pullRadius: 240 });
check('ускорение направлено к планете', acc2 && acc2.ax > 0);
// кламп maxAccel: mu = 1400 * r² * ship.r даёт a = 1400 при d = r (кламп minD2)
const acc3 = GW.gravityAccel({ x: 24, y: 0, r: 24, mu: 1400 * 24 * 24 * ship.r, pullRadius: 144 });
check('ускорение клампится 1400 px/s²', acc3 && Math.abs(Math.hypot(acc3.ax, acc3.ay) - 1400) < 0.01);

// ---- 2. Инерция: без кнопки vx = speed, vy сохраняется ----
GW.reset();
GW.setState('play');
const s2 = GW.getShip();
s2.vy = -100;
GW.setHolding(false);
const x0 = s2.x, y0 = s2.y;
GW.update(0.016);
check('инерция: корабль движется вправо', s2.x > x0);
check('инерция: vy сохраняется без кнопки', Math.abs(s2.vy - (-100)) < 1);

// ---- 3. Притяжение при зажатой кнопке ----
GW.reset();
GW.setState('play');
const s3 = GW.getShip();
const pl = GW.getPlanets()[0];
s3.x = pl.x - 200; s3.y = pl.y; s3.vx = 0; s3.vy = 0;
GW.setHolding(true);
GW.update(0.016);
check('притяжение по горизонтали: vy ≈ 0', Math.abs(s3.vy) < 1);
// вертикальный случай: планета выше (в пределах зоны притяжения pullRadius = 6r)
GW.reset();
const s4 = GW.getShip();
const pl2 = GW.getPlanets()[0];
s4.x = pl2.x; s4.y = pl2.y + pl2.r * 3; s4.vx = 0; s4.vy = 0;
GW.setHolding(true);
GW.update(0.016);
check('притяжение: vy < 0 когда планета выше', s4.vy < 0);

// ---- 4. Скорость мира растёт и клампится ----
GW.reset();
GW.setState('play');
const s5 = GW.getShip();
GW.setHolding(false);
for (let i = 0; i < 100; i++) GW.update(0.033); // ~3.3 сек
check('скорость растёт со временем', s5.vx > 260);
check('скорость не выше 600', s5.vx <= 600.001);

// ---- 5. Очки и множитель ----
GW.reset();
GW.setState('play');
const s6 = GW.getShip();
check('начальный счёт 0', GW.hudScore() === 0);
check('начальный множитель 1', GW.multiplier() === 1);
s6.x += 10000; // 1000 м дистанции
check('множитель = 1 + floor(dist/1000)', GW.multiplier() === 2);
check('distance = (x - startX)/10', Math.abs(GW.distance() - 1000) < 0.001);

// ---- 6. Смерть за границами ----
GW.reset();
GW.setState('play');
const s7 = GW.getShip();
s7.y = -50;
GW.setHolding(false);
GW.update(0.016);
check('смерть при y < -40', GW.getState() === 'dead');

// ---- 7. Рестарт ----
GW.reset();
GW.setState('play');
check('рестарт: состояние и скорость сброшены', GW.getShip().vx === 260 && GW.hudScore() === 0);

console.log('\nИтого: ' + passed + ' ok, ' + failed + ' fail');
process.exit(failed ? 1 : 0);