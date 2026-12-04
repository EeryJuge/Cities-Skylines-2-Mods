// @ts-nocheck
/*
 * Coğrafi görünüm: hatlar oyundaki gerçek güzergâhlarıyla çizilir (kuş uçuşu değil).
 * Aynı rayı ya da yolu paylaşan hatlar, hangi duraklarda durduklarından bağımsız olarak yan yana kaydırılır:
 * her hattın güzergâhı kısa aralıklarla örneklenir, her örnekte yakındaki ve aynı doğrultudaki diğer hatlar bulunur,
 * hat sırasına göre bir şerit seçilir. Şerit değişimleri yumuşatılır; hatlar birleşip ayrılırken çizgi kıvrılarak geçer.
 */

const hyp = Math.hypot;

/**
 * @param lines [{ id, rank, order, w, pts: [[x,y],...], stopIdx: [i,...] }] (pts harita biriminde)
 * @param gap hatlar arası boşluk
 * @returns her hat için { pts: kaydırılmış nokta dizisi, stopIdx: duraklara karşılık gelen nokta indisleri }
 */
export function offsetCorridors(lines, gap, step) {
  const H = step, R = step * 0.9, cellS = R * 2;
  // 1) örnekle
  const S = lines.map(l => {
    const out = [], stops = [];
    const P = l.pts;
    let si = 0;
    for (let i = 0; i < P.length; i++) {
      if (i > 0) {
        const a = P[i - 1], b = P[i], d = hyp(b[0] - a[0], b[1] - a[1]);
        const k = Math.floor(d / H);
        for (let j = 1; j < k; j++) out.push([a[0] + (b[0] - a[0]) * j / k, a[1] + (b[1] - a[1]) * j / k]);
      }
      while (si < l.stopIdx.length && l.stopIdx[si] === i) { stops.push(out.length); si++; }
      out.push(P[i]);
    }
    return { l, P: out, stops };
  });
  // 2) yön
  for (const s of S) {
    const P = s.P, n = P.length; s.D = new Array(n);
    for (let i = 0; i < n; i++) {
      const a = P[Math.max(0, i - 2)], b = P[Math.min(n - 1, i + 2)];
      const dx = b[0] - a[0], dy = b[1] - a[1], d = hyp(dx, dy) || 1;
      s.D[i] = [dx / d, dy / d];
    }
  }
  // 3) ızgara
  const grid = new Map();
  const gk = (x, y) => Math.floor(x / cellS) * 73856093 ^ Math.floor(y / cellS) * 19349663;
  S.forEach((s, li) => s.P.forEach((p, i) => { const k = gk(p[0], p[1]); let c = grid.get(k); if (!c) grid.set(k, c = []); c.push(li, i); }));
  // 4) her örnekte koridordaki hatlar → kaydırma vektörü
  for (let li = 0; li < S.length; li++) {
    const s = S[li], n = s.P.length; s.O = new Array(n);
    for (let i = 0; i < n; i++) {
      const p = s.P[i], d = s.D[i];
      const present = new Map(); present.set(li, 1);
      const cx = Math.floor(p[0] / cellS), cy = Math.floor(p[1] / cellS);
      for (let ox = -1; ox <= 1; ox++) for (let oy = -1; oy <= 1; oy++) {
        const c = grid.get((cx + ox) * 73856093 ^ (cy + oy) * 19349663); if (!c) continue;
        for (let k = 0; k < c.length; k += 2) {
          const lj = c[k]; if (lj === li || present.has(lj)) continue;
          const q = S[lj].P[c[k + 1]];
          if (hyp(q[0] - p[0], q[1] - p[1]) > R) continue;
          const e = S[lj].D[c[k + 1]];
          if (Math.abs(e[0] * d[0] + e[1] * d[1]) < 0.85) continue; // kesişen hat koridor değildir
          present.set(lj, 1);
        }
      }
      if (present.size === 1) { s.O[i] = [0, 0]; continue; }
      const ids = Array.from(present.keys()).sort((a, b) => S[a].l.rank - S[b].l.rank || S[a].l.order - S[b].l.order);
      const tot = ids.reduce((t, j) => t + S[j].l.w, 0) + gap * (ids.length - 1);
      let c = -tot / 2, off = 0;
      for (const j of ids) { if (j === li) { off = c + S[j].l.w / 2; break; } c += S[j].l.w + gap; }
      // ortak normal: doğrultu yarım daireye indirgenir, böylece zıt yöndeki hatlar aynı tarafı seçer
      let nx = -d[1], ny = d[0];
      if (d[0] < -1e-6 || (Math.abs(d[0]) <= 1e-6 && d[1] < 0)) { nx = -nx; ny = -ny; }
      s.O[i] = [nx * off, ny * off];
    }
    // 5) yumuşat
    const W = 7, sm = new Array(n);
    for (let i = 0; i < n; i++) {
      let x = 0, y = 0, c = 0;
      for (let j = Math.max(0, i - W); j <= Math.min(n - 1, i + W); j++) { const w = W + 1 - Math.abs(j - i); x += s.O[j][0] * w; y += s.O[j][1] * w; c += w; }
      sm[i] = [x / c, y / c];
    }
    s.out = s.P.map((p, i) => [p[0] + sm[i][0], p[1] + sm[i][1]]);
  }
  // 6) sadeleştir (durak noktaları korunur)
  return S.map(s => {
    const keep = new Uint8Array(s.out.length); keep[0] = keep[s.out.length - 1] = 1;
    for (const i of s.stops) keep[i] = 1;
    simplify(s.out, keep, 0, s.out.length - 1, step * 0.08);
    const map = new Int32Array(s.out.length), pts = [];
    for (let i = 0; i < s.out.length; i++) if (keep[i]) { map[i] = pts.length; pts.push(s.out[i]); }
    return { pts, stopIdx: s.stops.map(i => map[i]) };
  });
}

function simplify(P, keep, a, b, tol) {
  if (b <= a + 1) return;
  let best = -1, bd = tol;
  const A = P[a], B = P[b];
  for (let i = a + 1; i < b; i++) {
    const d = segDist(A, B, P[i]);
    if (d > bd || keep[i]) { if (keep[i]) { best = i; break; } bd = d; best = i; }
  }
  if (best < 0) return;
  keep[best] = 1;
  simplify(P, keep, a, best, tol); simplify(P, keep, best, b, tol);
}
function segDist(a, b, p) {
  const dx = b[0] - a[0], dy = b[1] - a[1], L2 = dx * dx + dy * dy || 1;
  let t = ((p[0] - a[0]) * dx + (p[1] - a[1]) * dy) / L2; t = Math.max(0, Math.min(1, t));
  return hyp(a[0] + dx * t - p[0], a[1] + dy * t - p[1]);
}
