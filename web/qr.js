// QR codes for the join address: byte mode, level M, versions 1 to 6 (106 bytes at most). A port of QrCode.cs.
const DATA = [0, 16, 28, 44, 64, 86, 108], EC = [0, 10, 16, 26, 18, 24, 16], BLOCKS = [0, 1, 1, 1, 2, 2, 4], QUIET = 4;

/** Rows of booleans, true is dark, with the quiet zone round it. Null if the text doesn't fit. */
export function qr(text) {
  const bytes = new TextEncoder().encode(text);
  const version = [1, 2, 3, 4, 5, 6].find(v => bytes.length + 2 <= DATA[v]);
  if (!version) return null;
  const words = interleave(addData(bytes, DATA[version]), version), size = 17 + 4 * version;
  const grid = () => Array.from({ length: size }, () => new Array(size).fill(false));
  const m = grid(), fixed = grid(); // [y][x]
  drawPatterns(m, fixed, version);
  placeWords(m, fixed, words);
  let best = 0, bestScore = Infinity;
  for (let mask = 0; mask < 8; mask++) {
    applyMask(m, fixed, mask); drawFormat(m, mask);
    const score = penalty(m);
    if (score < bestScore) { bestScore = score; best = mask; }
    applyMask(m, fixed, mask); // XOR: undoes itself
  }
  applyMask(m, fixed, best); drawFormat(m, best);
  const wide = size + QUIET * 2;
  return Array.from({ length: wide }, (_, y) => Array.from({ length: wide }, (_, x) => !!(m[y - QUIET] && m[y - QUIET][x - QUIET])));
}

export function qrSvg(text) {
  const rows = qr(text);
  if (!rows) return null;
  let path = "";
  rows.forEach((row, y) => row.forEach((dark, x) => { if (dark) path += `M${x} ${y}h1v1h-1z`; }));
  return `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${rows.length} ${rows.length}" shape-rendering="crispEdges"><path fill="#fff" d="M0 0h${rows.length}v${rows.length}H0z"/><path d="${path}"/></svg>`;
}

function addData(text, capacity) {
  const data = new Uint8Array(capacity);
  let bit = 0;
  const put = (value, count) => { for (let i = count - 1; i >= 0; i--, bit++) if (value >> i & 1) data[bit >> 3] |= 0x80 >> (bit & 7); };
  put(4, 4); put(text.length, 8);
  for (const b of text) put(b, 8);
  bit = Math.min(bit + 4, capacity * 8);
  for (let next = (bit + 7) >> 3, odd = false; next < capacity; next++, odd = !odd) data[next] = odd ? 0x11 : 0xEC;
  return data;
}

function interleave(data, version) {
  const blocks = BLOCKS[version], ec = EC[version], length = data.length / blocks, result = new Uint8Array(data.length + blocks * ec);
  for (let b = 0; b < blocks; b++) {
    const block = data.subarray(b * length, (b + 1) * length), extra = reedSolomon(block, ec);
    block.forEach((v, i) => { result[i * blocks + b] = v; });
    extra.forEach((v, i) => { result[data.length + i * blocks + b] = v; });
  }
  return result;
}

function multiply(a, b) {
  let p = 0;
  for (let i = 7; i >= 0; i--) { p = p << 1 ^ (p >> 7) * 0x11D; p ^= (b >> i & 1) * a; }
  return p & 255;
}

function reedSolomon(data, length) {
  const g = new Uint8Array(length), r = new Uint8Array(length);
  g[length - 1] = 1;
  for (let i = 0, root = 1; i < length; i++, root = multiply(root, 2))
    for (let j = 0; j < length; j++) { g[j] = multiply(g[j], root); if (j + 1 < length) g[j] ^= g[j + 1]; }
  for (const b of data) {
    const factor = b ^ r[0];
    r.copyWithin(0, 1); r[length - 1] = 0;
    for (let i = 0; i < length; i++) r[i] ^= multiply(g[i], factor);
  }
  return r;
}

function drawPatterns(m, fixed, version) {
  const size = m.length, set = (x, y, dark) => { m[y][x] = dark; fixed[y][x] = true; };
  for (let i = 0; i < size; i++) { set(6, i, i % 2 === 0); set(i, 6, i % 2 === 0); }
  for (const [cx, cy] of [[3, 3], [size - 4, 3], [3, size - 4]])
    for (let dy = -4; dy <= 4; dy++) for (let dx = -4; dx <= 4; dx++) {
      const x = cx + dx, y = cy + dy, d = Math.max(Math.abs(dx), Math.abs(dy));
      if (x >= 0 && y >= 0 && x < size && y < size) set(x, y, d !== 2 && d !== 4);
    }
  if (version >= 2) {
    const c = 4 * version + 10;
    for (let dy = -2; dy <= 2; dy++) for (let dx = -2; dx <= 2; dx++) set(c + dx, c + dy, Math.max(Math.abs(dx), Math.abs(dy)) !== 1);
  }
  for (let i = 0; i < 9; i++) if (i !== 6) { set(8, i, false); set(i, 8, false); }
  for (let i = 0; i < 8; i++) set(size - 1 - i, 8, false);
  for (let i = 0; i < 7; i++) set(8, size - 1 - i, false);
  set(8, size - 8, true);
}

function placeWords(m, fixed, words) {
  const size = m.length;
  let bit = 0;
  for (let right = size - 1; right >= 1; right -= 2) {
    if (right === 6) right = 5;
    for (let step = 0; step < size; step++) for (let j = 0; j < 2; j++) {
      const x = right - j, y = (right + 1 & 2) === 0 ? size - 1 - step : step;
      if (fixed[y][x]) continue;
      if (bit < words.length * 8) m[y][x] = (words[bit >> 3] >> (7 - (bit & 7)) & 1) !== 0;
      bit++;
    }
  }
}

const MASKS = [
  (x, y) => (x + y) % 2, (x, y) => y % 2, x => x % 3, (x, y) => (x + y) % 3, (x, y) => ((x / 3 | 0) + (y / 2 | 0)) % 2,
  (x, y) => x * y % 2 + x * y % 3, (x, y) => (x * y % 2 + x * y % 3) % 2, (x, y) => ((x + y) % 2 + x * y % 3) % 2,
];
function applyMask(m, fixed, mask) {
  m.forEach((row, y) => row.forEach((dark, x) => { if (!fixed[y][x] && MASKS[mask](x, y) === 0) row[x] = !dark; }));
}

function drawFormat(m, mask) {
  const size = m.length;
  let rest = mask;
  for (let i = 0; i < 10; i++) rest = rest << 1 ^ (rest >> 9) * 0x537;
  const bits = (mask << 10 | rest) ^ 0x5412, bit = i => (bits >> i & 1) !== 0;
  for (let i = 0; i < 6; i++) m[i][8] = bit(i);
  m[7][8] = bit(6); m[8][8] = bit(7); m[8][7] = bit(8);
  for (let i = 9; i < 15; i++) m[8][14 - i] = bit(i);
  for (let i = 0; i < 8; i++) m[8][size - 1 - i] = bit(i);
  for (let i = 8; i < 15; i++) m[size - 15 + i][8] = bit(i);
}

function penalty(m) {
  const size = m.length;
  let score = 0, dark = 0;
  const line = at => {
    let run = 0, last = null, pattern = 0;
    for (let i = 0; i < size; i++) {
      const d = at(i);
      if (d === last) { run++; if (run === 5) score += 3; else if (run > 5) score++; } else run = 1;
      last = d;
      pattern = (pattern << 1 | (d ? 1 : 0)) & 0x7FF;
      if (i >= 10 && (pattern === 0b10111010000 || pattern === 0b00001011101)) score += 40;
    }
  };
  for (let a = 0; a < size; a++) {
    line(i => m[a][i]); line(i => m[i][a]);
    for (let b = 0; b < size; b++) {
      if (m[a][b]) dark++;
      if (a + 1 < size && b + 1 < size && m[a][b] === m[a + 1][b] && m[a][b] === m[a][b + 1] && m[a][b] === m[a + 1][b + 1]) score += 3;
    }
  }
  return score + Math.floor(Math.abs(Math.floor(dark * 100 / (size * size)) - 50) / 5) * 10;
}
