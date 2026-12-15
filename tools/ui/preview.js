// Draws the messages that "uikit.preview" recorded, the way the client's AddUI builds them. Colours are mixed like in the
// game (measured on screenshots): blending in linear light, and the default image material squares the alpha.
// Run: node preview.js <data/UiKit_Preview> <background picture or ""> <out folder> [page ...]
const fs = require('fs'), path = require('path'), puppeteer = require('puppeteer-core');
const [src, background, out, ...only] = process.argv.slice(2);
const chrome = process.env.CHROME || 'C:/Program Files/Google/Chrome/Application/chrome.exe';
const items = process.env.RUST_ITEMS || 'C:/Program Files (x86)/Steam/steamapps/common/Rust/Bundles/items';
const url = (f, type) => fs.existsSync(f) && fs.statSync(f).size ? `data:${type};base64,` + fs.readFileSync(f).toString('base64') : '';
const font = (family, pkg, file) => `@font-face{font-family:'${family}';src:url(${url(path.join(__dirname, 'node_modules/@fontsource', pkg, 'files', file), 'font/woff2')})}`;

const icon = {};
if (fs.existsSync(items)) for (const f of fs.readdirSync(items)) if (f.endsWith('.json')) { const j = JSON.parse(fs.readFileSync(path.join(items, f), 'utf8')); icon[j.itemid] = f.replace('.json', '.png'); }

const problems = [], pictures = {};
const num = (s, d) => (s || d).split(' ').map(Number);

// replays creating, updating and destroying
function scene(messages, page) {
  const nodes = new Map(), layers = { Under: [], Hud: [], 'Hud.Menu': [], Overlay: [] };
  const home = x => x.parent ? x.parent.children : layers[x.layer];
  const drop = n => { const x = nodes.get(n); if (!x) return; x.children.map(c => c.name).forEach(drop); home(x).splice(home(x).indexOf(x), 1); nodes.delete(n); };
  for (const message of messages) for (const e of message) {
    if (e.destroyUi) drop(e.destroyUi);
    if (e.update) {
      const x = nodes.get(e.name);
      if (!x) { problems.push(page + ': update of unknown ' + e.name); continue; }
      for (const c of e.components) { const old = x.components.find(o => o.type === c.type); old ? Object.assign(old, c) : x.components.push({ ...c }); }
      continue;
    }
    const parent = nodes.get(e.parent);
    if (!parent && !layers[e.parent]) { problems.push(page + ': unknown parent ' + e.parent + ' of ' + e.name); continue; }
    const x = { name: e.name, parent, layer: e.parent, children: [], components: e.components.map(c => ({ ...c })) };
    home(x).push(x); nodes.set(e.name, x);
  }
  return Object.values(layers).flat();
}

// the tree as a flat list of things to draw, in screen units from the top left
function flatten(x, box, clip, page, list) {
  const get = t => x.components.find(c => c.type === 'UnityEngine.UI.' + t || c.type === t);
  const r = get('RectTransform') || {};
  const [ax, ay] = num(r.anchormin, '0 0'), [bx, by] = num(r.anchormax, '1 1'), [ox, oy] = num(r.offsetmin, '0 0'), [px, py] = num(r.offsetmax, '1 1');
  const l = ax * box.w + ox, b = ay * box.h + oy, w = bx * box.w + px - l, h = by * box.h + py - b;
  const at = { x: box.x + l, y: box.y + box.h - b - h, w, h };
  const image = get('Image'), button = get('Button'), raw = get('RawImage'), text = get('Text') || get('InputField');
  const picture = (file, name) => { if (!pictures[file]) { pictures[file] = url(file, 'image/png'); if (!pictures[file]) problems.push(page + ': missing picture ' + name); } return file; };
  const op = { ...at, clip, rotation: r.rotation || 0 };
  if (image && !get('Mask')) {
    const color = num(image.color, '1 1 1 1');
    if (button) num(button.normalColor, '1 1 1 1').forEach((v, i) => color[i] *= v);
    if (image.itemid) list.push({ ...op, kind: 'picture', color, file: picture(path.join(items, icon[image.itemid] || '-'), 'item ' + image.itemid), fit: true });
    else if (/blur/.test(image.material || '')) list.push({ ...op, kind: 'blur', color });
    else if (color[3] > 0) list.push({ ...op, kind: image.png ? 'picture' : 'fill', squared: true, color, file: image.png && picture(path.join(src, image.png + '.png'), image.png), slice: image.slice ? num(image.slice)[0] : 0, ppu: image.ppuMultiplier || 1 });
  }
  if (raw && raw.png) list.push({ ...op, kind: 'picture', color: [1, 1, 1, 1], file: picture(path.join(src, raw.png + '.png'), raw.png) });
  if (text) list.push({ ...op, kind: 'text', text: text.text || '', size: text.fontSize, font: /noto/.test(text.font) ? 'Source Sans 3' : /condensed-bold/.test(text.font) ? 'RCB' : 'Roboto', align: text.align || 'UpperLeft', color: num(text.color, '1 1 1 1') });
  if (get('Mask')) clip = { ...at, r: image && image.slice ? num(image.slice)[0] / (image.ppuMultiplier || 1) : 0 };
  const scroll = get('ScrollView');
  let inside = at;
  if (scroll) {                  // shown scrolled to the top; content is anchored at the top edge
    const high = num(scroll.contentTransform.offsetmax, '0 0')[1] - num(scroll.contentTransform.offsetmin, '0 0')[1], bar = scroll.verticalScrollbar;
    if (bar) {
      const part = { x: at.x + at.w - bar.size, y: at.y, w: bar.size, clip, rotation: 0, kind: 'fill' };
      list.push({ ...part, h: at.h, color: num(bar.trackColor), squared: false }, { ...part, h: at.h * at.h / high, color: num(bar.handleColor), squared: false });
    }
    inside = { x: at.x, y: at.y, w: at.w, h: high };
    clip = { ...at, r: 0 };
  }
  for (const c of x.children) flatten(c, inside, clip, page, list);
}

// runs in the browser
async function draw(list, pictures, background, S) {
  const W = 1280 * S, H = 720 * S, lin = new Float32Array(256);
  for (let i = 0; i < 256; i++) { const c = i / 255; lin[i] = c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4; }
  const toLin = c => c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4, toS = c => c <= 0.0031308 ? c * 12.92 : 1.055 * c ** (1 / 2.4) - 0.055;
  const load = async u => { const i = new Image(); i.src = u; await i.decode(); return i; };
  const img = {};
  for (const [k, u] of Object.entries(pictures)) if (u) img[k] = window.cache?.[k] || await load(u);
  window.cache = { ...window.cache, ...img };
  const canvas = new OffscreenCanvas(W, H), g = canvas.getContext('2d', { willReadFrequently: true });
  g.fillStyle = '#6b7a86'; g.fillRect(0, 0, W, H);
  if (background) { const b = window.back ||= await load(background), k = Math.max(W / b.width, H / b.height); g.drawImage(b, (W - b.width * k) / 2, (H - b.height * k) / 2, b.width * k, b.height * k); }
  const acc = new Float32Array(W * H * 3);
  let px = g.getImageData(0, 0, W, H).data;
  for (let i = 0; i < W * H; i++) for (let c = 0; c < 3; c++) acc[i * 3 + c] = lin[px[i * 4 + c]];
  const show = () => { const d = new ImageData(W, H); for (let i = 0; i < W * H; i++) { for (let c = 0; c < 3; c++) d.data[i * 4 + c] = Math.round(255 * toS(Math.min(1, acc[i * 3 + c]))); d.data[i * 4 + 3] = 255; } return d; };
  const tooBig = [];

  const runs = o => {            // rich text -> words with their own look
    const look = [{ color: null, size: o.size, bold: false }], words = [[]];
    for (const part of o.text.split(/(<\/?(?:b|color|size)(?:=[^>]*)?>|\n)/)) {
      const m = /^<(\/?)(b|color|size)=?([^>]*)>$/.exec(part), top = look[look.length - 1];
      if (part === '\n') words.push([]);
      else if (m && m[1]) look.pop();
      else if (m) look.push({ ...top, ...(m[2] === 'b' ? { bold: true } : m[2] === 'size' ? { size: +m[3] } : { color: m[3] }) });
      else for (const t of part.split(/(?<= )/)) if (t) words[words.length - 1].push({ ...top, t });
    }
    return words;
  };
  const text = o => {
    const lines = [];
    const set = w => { g.font = `${w.bold ? 'bold ' : ''}${w.size * S}px '${o.font}'`; };
    for (const para of runs(o)) {
      let line = [], width = 0;
      for (const w of para) {
        set(w); w.w = g.measureText(w.t).width; const solid = g.measureText(w.t.trimEnd()).width;
        if (line.length && width + solid > o.w * S + 1) { lines.push({ line, width }); line = []; width = 0; }
        line.push(w); width += w.w;
      }
      lines.push({ line, width });
    }
    const high = o.size * 1.17 * S, all = lines.length * high, wide = Math.max(...lines.map(l => l.width));
    if (o.text && (all > o.h * S + 6 * S || wide > o.w * S + 2 * S)) tooBig.push(`text too big for its box by ${Math.round(Math.max(all - o.h * S, wide - o.w * S) / S)}: ${o.text.slice(0, 50).replace(/\n/g, ' ')}`);
    let y = (/Upper/.test(o.align) ? 0 : /Lower/.test(o.align) ? o.h * S - all : (o.h * S - all) / 2) + o.y * S;
    g.textBaseline = 'alphabetic';
    for (const { line, width } of lines) {
      let x = o.x * S + (/Left/.test(o.align) ? 0 : /Right/.test(o.align) ? o.w * S - width : (o.w * S - width) / 2);
      for (const w of line) { set(w); g.fillStyle = w.color || `rgb(${o.color.slice(0, 3).map(c => c * 255).join()})`; g.fillText(w.t, x, y + high * 0.8); x += w.w; }
      y += high;
    }
  };

  for (const o of list) {
    const grow = o.kind === 'text' || o.rotation ? 60 : 1;
    const X = Math.max(0, Math.floor((o.x - grow) * S)), Y = Math.max(0, Math.floor((o.y - grow) * S)), R = Math.min(W, Math.ceil((o.x + o.w + grow) * S)), B = Math.min(H, Math.ceil((o.y + o.h + grow) * S));
    if (R <= X || B <= Y) continue;
    if (o.kind === 'blur') { const c2 = new OffscreenCanvas(W, H); c2.getContext('2d').putImageData(show(), 0, 0); g.clearRect(0, 0, W, H); g.filter = `blur(${12 * S}px)`; g.drawImage(c2, 0, 0); g.filter = 'none'; px = g.getImageData(0, 0, W, H).data; }
    const blurred = o.kind === 'blur' ? px : null;
    g.clearRect(X, Y, R - X, B - Y);
    g.save();
    if (o.clip) { g.beginPath(); g.roundRect(o.clip.x * S, o.clip.y * S, o.clip.w * S, o.clip.h * S, o.clip.r * S); g.clip(); }
    if (o.rotation) { const cx = (o.x + o.w / 2) * S, cy = (o.y + o.h / 2) * S; g.translate(cx, cy); g.rotate(-o.rotation * Math.PI / 180); g.translate(-cx, -cy); }
    const x = o.x * S, y = o.y * S, w = o.w * S, h = o.h * S;
    if (o.kind === 'text') text(o);
    else if (o.kind === 'fill' || o.kind === 'blur' || !img[o.file]) { g.fillStyle = '#fff'; g.fillRect(x, y, w, h); }
    else if (o.slice) {
      const p = img[o.file], s = o.slice, n = p.width, e = Math.min(s / o.ppu * S, w / 2), f = Math.min(s / o.ppu * S, h / 2);
      const sx = [0, s, n - s, n], dx = [x, x + e, x + w - e, x + w], dy = [y, y + f, y + h - f, y + h];
      // sub-pixel seams between the nine parts do not exist in the game, so the inner edges snap to whole pixels
      for (const d of [dx, dy]) { d[1] = Math.round(d[1]); d[2] = Math.max(d[1], Math.round(d[2])); }
      for (let i = 0; i < 3; i++) for (let j = 0; j < 3; j++) if (dx[i + 1] > dx[i] && dy[j + 1] > dy[j]) g.drawImage(p, sx[i], sx[j], sx[i + 1] - sx[i], sx[j + 1] - sx[j], dx[i], dy[j], dx[i + 1] - dx[i], dy[j + 1] - dy[j]);
    } else { const p = img[o.file]; g.imageSmoothingQuality = 'high'; g.drawImage(p, x, y, w, h); }
    g.restore();
    const d = g.getImageData(X, Y, R - X, B - Y).data, tint = o.color.map((c, i) => i < 3 ? toLin(c) : c);
    for (let j = Y, k = 0; j < B; j++) for (let i = X; i < R; i++, k += 4) {
      let a = d[k + 3] / 255; if (!a) continue;
      const t = (j * W + i) * 3;
      if (blurred) { const q = (j * W + i) * 4; for (let c = 0; c < 3; c++) acc[t + c] = acc[t + c] * (1 - a) + a * (lin[blurred[q + c]] * (1 - tint[3]) + tint[c] * tint[3]); continue; }
      a *= tint[3]; if (o.squared) a *= a;
      for (let c = 0; c < 3; c++) acc[t + c] = acc[t + c] * (1 - a) + a * lin[d[k + c]] * (o.kind === 'text' ? 1 : tint[c]);
    }
  }
  const end = document.createElement('canvas'); end.width = W; end.height = H; end.getContext('2d').putImageData(show(), 0, 0);
  return { png: end.toDataURL('image/png').split(',')[1], tooBig };
}

(async () => {
  fs.mkdirSync(out, { recursive: true });
  const browser = await puppeteer.launch({ executablePath: chrome, headless: true });
  const tab = await browser.newPage();
  await tab.setContent(`<style>${font('Source Sans 3', 'source-sans-3', 'source-sans-3-latin-700-normal.woff2')}${font('RCB', 'roboto-condensed', 'roboto-condensed-latin-700-normal.woff2')}${font('Roboto', 'roboto', 'roboto-latin-400-normal.woff2')}</style>`);
  await tab.evaluate(() => Promise.all(["'Source Sans 3'", 'RCB', 'Roboto'].map(f => document.fonts.load('20px ' + f))));
  const back = background ? url(background, 'image/' + path.extname(background).slice(1)) : '';
  for (const f of fs.readdirSync(src).filter(f => f.endsWith('.json')).sort()) {
    const page = f.replace('.json', '');
    if (only.length && !only.some(o => page.includes(o))) continue;
    const list = [];
    for (const x of scene(JSON.parse(fs.readFileSync(path.join(src, f), 'utf8')), page)) flatten(x, { x: 0, y: 0, w: 1280, h: 720 }, null, page, list);
    const used = Object.fromEntries(list.filter(o => o.file).map(o => [o.file, pictures[o.file]]));
    const result = await tab.evaluate(draw, list, used, back, 1.5);
    problems.push(...result.tooBig.map(t => page + ': ' + t));
    fs.writeFileSync(path.join(out, page + '.png'), Buffer.from(result.png, 'base64'));
  }
  await browser.close();
  console.log(problems.length ? [...new Set(problems)].join('\n') : 'no layout problems');
})();
