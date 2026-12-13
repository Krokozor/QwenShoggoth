/* Проверка игры в headless Chromium: консоль, старт, геймплей, смерть, рестарт. */
'use strict';
const pw = require('V:/QwenShoggoth/run/launcher/.playwright/package');

(async () => {
  const browser = await pw.chromium.launch({ headless: true });
  const page = await browser.newPage();
  const errors = [];
  page.on('console', m => { if (m.type() === 'error') errors.push(m.text()); });
  page.on('pageerror', e => errors.push('PAGEERROR: ' + e.message));

  await page.goto('http://localhost:8765/index.html');
  await page.waitForTimeout(500);

  const st0 = await page.evaluate(() => window.__gravitywell.getState());
  console.log('state after load:', st0);

  // старт по пробелу
  await page.keyboard.press('Space');
  await page.waitForTimeout(300);
  console.log('state after space:', await page.evaluate(() => window.__gravitywell.getState()));

  // 60 секунд геймплея: бот держит кнопку по циклу, чтобы выживать
  const t0 = Date.now();
  let holding = false;
  while (Date.now() - t0 < 60000) {
    const st = await page.evaluate(() => {
      const GW = window.__gravitywell;
      const s = GW.getShip();
      const ps = GW.getPlanets();
      // ищем ближайшую планету впереди и в зоне притяжения
      let near = null, bd = 1e9;
      for (const p of ps) { const d = Math.hypot(p.x - s.x, p.y - s.y); if (d < bd) { bd = d; near = p; } }
      const inZone = near && bd < near.pullRadius * 0.9;
      return { state: GW.getState(), score: GW.hudScore(), dist: GW.distance(), inZone: !!inZone, y: s.y, vy: s.vy };
    });
    if (st.state !== 'play') { console.log('died at', st); break; }
    // простая стратегия: держим кнопку когда планета близко по вертикали
    const wantHold = st.inZone;
    if (wantHold !== holding) {
      holding = wantHold;
      if (holding) await page.keyboard.down('Space'); else await page.keyboard.up('Space');
    }
    await page.waitForTimeout(250);
  }
  if (holding) await page.keyboard.up('Space');

  const fin = await page.evaluate(() => {
    const GW = window.__gravitywell;
    return { state: GW.getState(), score: GW.hudScore(), dist: Math.floor(GW.distance()) };
  });
  console.log('after 60s:', JSON.stringify(fin));

  await page.screenshot({ path: 'reports/gravitywell_check.png' });

  // принудительная смерть и рестарт
  await page.evaluate(() => { window.__gravitywell.getShip().y = -100; });
  await page.waitForTimeout(600);
  console.log('state after forced death:', await page.evaluate(() => window.__gravitywell.getState()));
  await page.waitForTimeout(500);
  await page.keyboard.press('Space');
  await page.waitForTimeout(300);
  const rs = await page.evaluate(() => {
    const GW = window.__gravitywell;
    return { state: GW.getState(), vx: GW.getShip().vx, score: GW.hudScore() };
  });
  console.log('after restart:', JSON.stringify(rs));

  console.log('console errors:', errors.length ? errors : 'none');
  await browser.close();
  process.exit(errors.length ? 1 : 0);
})().catch(e => { console.error(e); process.exit(1); });