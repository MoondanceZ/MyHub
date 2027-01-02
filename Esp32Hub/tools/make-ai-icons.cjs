// Compile DeskHub's five application icons into native RGB565, in wire order.
// The board uses the generated header. Only regeneration needs the source assets.
const {chromium} = require('playwright');
const {readFileSync, writeFileSync} = require('node:fs');
const {resolve} = require('node:path');
const assets = process.argv[2] || resolve(__dirname, '../../DeskHub/Assets');
const size = 40;
const sources = [
  ['Codex', 'tool0.svg', 0],
  ['Antigravity', 'tool1.svg', 0],
  ['Orca', 'Orca.png', 100],
  ['WorkBuddy', 'WorkBuddy.png', 25],
  ['DeepSeek', 'DeepSeek.png', 32]
];

(async () => {
  const browser = await chromium.launch({executablePath: process.env.CHROME, headless: true});
  try {
    const page = await browser.newPage();
    const rows = [];
    for (const [name, file, inset] of sources) {
      const type = file.endsWith('.svg') ? 'svg+xml' : 'png';
      const url = 'data:image/' + type + ';base64,' + readFileSync(resolve(assets, file)).toString('base64');
      const words = await page.evaluate(async ({name, url, size, inset}) => {
        const img = new Image();
        img.src = url;
        await img.decode();
        // Resolve the original transparent margins at high resolution. Composite
        // against the OLED black once, so the display task only copies pixels.
        const w = size * 8;
        const ctx = new OffscreenCanvas(w, w).getContext('2d');
        ctx.fillStyle = '#000';
        ctx.fillRect(0, 0, w, w);
        ctx.imageSmoothingQuality = 'high';
        if (name === 'Antigravity') {
          ctx.fillStyle = '#192536';
          ctx.beginPath();
          ctx.roundRect(0, 0, w, w, w / 4);
          ctx.fill();
          ctx.drawImage(img, 32, 32, w - 64, w - 64);
        } else if (inset) {
          ctx.drawImage(img, inset, inset, img.width - 2 * inset, img.height - 2 * inset, 0, 0, w, w);
        } else ctx.drawImage(img, 0, 0, w, w);
        const tile = new OffscreenCanvas(size, size).getContext('2d');
        tile.imageSmoothingQuality = 'high';
        tile.drawImage(ctx.canvas, 0, 0, size, size);
        const p = tile.getImageData(0, 0, size, size).data;
        const result = [];
        for (let i = 0; i < p.length; i += 4)
          result.push(((p[i] >> 3) << 11) | ((p[i+1] >> 2) << 5) | (p[i+2] >> 3));
        return result;
      }, {name, url, size, inset});
      if (new Set(words).size < 16) throw new Error('Invalid artwork for ' + name);
      rows.push('  { // ' + name);
      for (let i = 0; i < words.length; i += 16)
        rows.push('    ' + words.slice(i, i+16).map(n => '0x' + n.toString(16).padStart(4, '0')).join(',') + ',');
      rows.push('  },');
    }
    writeFileSync(resolve(__dirname, '../S3Voice/AiIcons.h'), [
      '#pragma once', '#include <stdint.h>',
      '// Generated from DeskHub/Assets by tools/make-ai-icons.cjs.',
      'namespace desk {', 'static constexpr int iconSize = ' + size + ';',
      'static constexpr uint16_t icons[][iconSize*iconSize] = {', ...rows, '};', '}', ''
    ].join('\n'));
  } finally { await browser.close(); }
})();
