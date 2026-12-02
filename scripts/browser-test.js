const { chromium } = require('playwright');
// Usage: ENV_HOST=<host name> node scripts/browser-test.js <output folder>
const out = process.argv[2];
const host = process.env.ENV_HOST || 'envorch.example.com';
const envs = [
  { build: '3.14.0', url: `https://${host}:9000` },
  { build: '3.14.1', url: `https://${host}:9001` },
];
// Expected for the order below: subtotal 242.50, discount 24.25, taxable 258.25 (218.25 + 40.00 shipping), tax 21.31.
const expected = { taxable: '258.25', tax: '21.31', total: '279.56' };

async function pick(page, sel, text) {
  const value = await page.$eval(sel, (el, t) => [...el.options].find(o => o.textContent.includes(t)).value, text);
  await page.selectOption(sel, value);
}

async function banner(page, ok, title, lines, marks) {
  await page.evaluate(({ ok, title, lines, marks }) => {
    const c = ok ? '#1a7f37' : '#cf222e';
    const b = document.createElement('div');
    b.style.cssText = `background:${c};color:#fff;font:600 16px system-ui;padding:10px 14px;margin:-2rem -2rem 1rem;`;
    b.innerHTML = `<div style="font-size:19px">${ok ? 'PASS' : 'FAIL'}: ${title}</div>` +
      lines.map(l => `<div style="font-weight:400;margin-top:2px">${l}</div>`).join('');
    document.body.prepend(b);
    for (const m of marks) {
      const el = document.querySelector(m.sel);
      if (!el) continue;
      el.style.outline = `3px solid ${m.ok ? '#1a7f37' : '#cf222e'}`; el.style.outlineOffset = '2px';
      if (m.note) {
        const t = document.createElement('span');
        t.textContent = (m.ok ? ' ✓ ' : ' ✗ ') + m.note;
        t.style.cssText = `color:${m.ok ? '#1a7f37' : '#cf222e'};font:600 13px system-ui;margin-left:10px`;
        el.appendChild(t);
      }
    }
  }, { ok, title, lines, marks });
}

(async () => {
  const browser = await chromium.launch();
  const page = await browser.newPage({ viewport: { width: 900, height: 640 }, deviceScaleFactor: 2 });
  const results = [];
  for (const [i, e] of envs.entries()) {
    // 1. Parts page: the 3.14.1 build shows a "fixed" label.
    await page.goto(`${e.url}/parts`);
    const hasFixed = await page.locator('#fixed-label').count() > 0;
    const wantFixed = e.build === '3.14.1';
    await banner(page, hasFixed === wantFixed, `Acme on ${e.build}: Parts page`,
      [`Expected "fixed" label: ${wantFixed ? 'yes' : 'no'} · Shown: ${hasFixed ? 'yes' : 'no'}`],
      hasFixed ? [{ sel: '#fixed-label', ok: true }] : []);
    await page.screenshot({ path: `${out}/aws-${i + 1}-parts-${e.build}.png`, fullPage: true });

    // 2. Enter the same order through the New order form, like a tester would.
    await page.goto(`${e.url}/orders/new`);
    await pick(page, '#custid', 'C100');
    await pick(page, '#part1', 'ACM-001');
    await page.fill('#qty1', '10');
    await pick(page, '#part2', 'ACM-002');
    await page.fill('#qty2', '4');
    await page.fill('#discount_pct', '10');
    await page.fill('#shipping', '40');
    await Promise.all([page.waitForURL(/\/orders\/\d+/), page.click('#save-order')]);
    const got = {};
    for (const k of ['taxable', 'tax', 'total']) got[k] = (await page.textContent(`#${k}`)).replace(/[^0-9.]/g, '');
    const ok = got.tax === expected.tax && got.taxable === expected.taxable;
    await banner(page, ok, `Acme on ${e.build}: 10% discount, Texas, 40.00 shipping`,
      [`Expected taxable ${expected.taxable}, tax ${expected.tax}, total ${expected.total}`,
       `Actual taxable ${got.taxable}, tax ${got.tax}, total ${got.total}`],
      [{ sel: '#taxable', ok: got.taxable === expected.taxable, note: `expected ${expected.taxable}` },
       { sel: '#tax', ok: got.tax === expected.tax, note: `expected ${expected.tax}` },
       { sel: '#total', ok: got.total === expected.total, note: `expected ${expected.total}` }]);
    await page.screenshot({ path: `${out}/aws-${i + 3}-order-${e.build}.png`, fullPage: true });
    results.push({ build: e.build, fixedLabel: hasFixed, ...got, pass: ok });
  }
  console.log(JSON.stringify(results));
  await browser.close();
})().catch(e => { console.error(e); process.exit(1); });
