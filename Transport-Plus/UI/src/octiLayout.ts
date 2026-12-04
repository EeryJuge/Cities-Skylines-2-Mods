// @ts-nocheck
/*
 * Şematik yerleşimin ikinci adımı: gerçek metro haritaları gibi düzenli çizim.
 *
 * 1. Ağ "zincirlere" bölünür: iki anahtar durak (hat ucu, ayrım/kesişim noktası) arasında, aradaki duraklar
 *    yalnızca iki komşuya bağlıdır ve aynı hatlar geçer. Haritada bir zincir tek bir düzgün çizgidir.
 * 2. Anahtar duraklar bir ızgaraya oturtulur ve yerel aramayla, zincirleri 0°/45°/90° doğrultusuna denk getirecek,
 *    çizgileri kesiştirmeyecek ve kuvvet yerleşimindeki (coğrafyaya yakın) yerinden çok uzaklaşmayacak şekilde kaydırılır.
 * 3. Her zincir en az kırılımlı 45° yoluyla çizilir (adaylar: düz, tek kırılım iki türlü, iki kırılım iki türlü);
 *    daha önce çizilen zincirleri kesen ya da onların üstüne binen aday cezalandırılır.
 * 4. Aradaki duraklar zincir boyunca eşit aralıkla dizilir (İstanbul ve Londra haritalarındaki gibi).
 *
 * Girdi: kuvvet yerleşiminin konumları (px, py), benzersiz kenarlar E, durak sayısı n, hat uçları.
 * Çıktı: yeni konumlar ve her kenar için kırılım noktalarını içeren güzergâh.
 */

const hyp = Math.hypot;
const SQ2 = Math.SQRT2;

function cross(ax, ay, bx, by, cx, cy, dx, dy) {
  const d1 = (dx - cx) * (ay - cy) - (dy - cy) * (ax - cx), d2 = (dx - cx) * (by - cy) - (dy - cy) * (bx - cx);
  if (!((d1 > 1e-9 && d2 < -1e-9) || (d1 < -1e-9 && d2 > 1e-9))) return false;
  const d3 = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax), d4 = (bx - ax) * (dy - ay) - (by - ay) * (dx - ax);
  return (d3 > 1e-9 && d4 < -1e-9) || (d3 < -1e-9 && d4 > 1e-9);
}
/** İki doğru parçası aynı doğru üstünde üst üste biniyor mu; biniyorsa ortak uzunluk. */
function overlapLen(a, b, c, d) {
  const ux = b[0] - a[0], uy = b[1] - a[1], L = hyp(ux, uy);
  if (L < 1e-6) return 0;
  const nx = -uy / L, ny = ux / L;
  if (Math.abs((c[0] - a[0]) * nx + (c[1] - a[1]) * ny) > 0.8 || Math.abs((d[0] - a[0]) * nx + (d[1] - a[1]) * ny) > 0.8) return 0;
  const t0 = ((c[0] - a[0]) * ux + (c[1] - a[1]) * uy) / L, t1 = ((d[0] - a[0]) * ux + (d[1] - a[1]) * uy) / L;
  const lo = Math.max(0, Math.min(t0, t1)), hi = Math.min(L, Math.max(t0, t1));
  return Math.max(0, hi - lo);
}
function segPointDist(a, b, p) {
  const dx = b[0] - a[0], dy = b[1] - a[1], L2 = dx * dx + dy * dy || 1;
  let t = ((p[0] - a[0]) * dx + (p[1] - a[1]) * dy) / L2; t = Math.max(0, Math.min(1, t));
  return hyp(a[0] + dx * t - p[0], a[1] + dy * t - p[1]);
}
const isOcti = (dx, dy, eps) => Math.abs(dx) < eps || Math.abs(dy) < eps || Math.abs(Math.abs(dx) - Math.abs(dy)) < eps;
const octiLen = (dx, dy) => { const ax = Math.abs(dx), ay = Math.abs(dy); return Math.max(ax, ay) + (SQ2 - 1) * Math.min(ax, ay); };

/** A'dan B'ye 45° adayları. Her aday nokta dizisidir. */
function candidates(A, B, eps) {
  const dx = B[0] - A[0], dy = B[1] - A[1];
  if (isOcti(dx, dy, eps)) return [[A, B]];
  const ax = Math.abs(dx), ay = Math.abs(dy), sx = Math.sign(dx), sy = Math.sign(dy), m = Math.min(ax, ay);
  const out = [];
  if (ax >= ay) {
    const s = ax - ay;
    out.push([A, [A[0] + sx * s, A[1]], B]);                       // düz sonra çapraz
    out.push([A, [A[0] + sx * m, A[1] + sy * m], B]);              // çapraz sonra düz
    out.push([A, [A[0] + sx * s / 2, A[1]], [A[0] + sx * (s / 2 + m), A[1] + sy * m], B]); // düz-çapraz-düz
    out.push([A, [A[0] + sx * m / 2, A[1] + sy * m / 2], [A[0] + sx * (m / 2 + s), A[1] + sy * m / 2], B]); // çapraz-düz-çapraz
  } else {
    const s = ay - ax;
    out.push([A, [A[0], A[1] + sy * s], B]);
    out.push([A, [A[0] + sx * m, A[1] + sy * m], B]);
    out.push([A, [A[0], A[1] + sy * s / 2], [A[0] + sx * m, A[1] + sy * (s / 2 + m)], B]);
    out.push([A, [A[0] + sx * m / 2, A[1] + sy * m / 2], [A[0] + sx * m / 2, A[1] + sy * (m / 2 + s)], B]);
  }
  // Dik açılı (L) yollar: yatay+dikey. Bazen 45°'den daha temiz (ızgara gibi şehirler)
  out.push([A, [B[0], A[1]], B]);
  out.push([A, [A[0], B[1]], B]);
  return out;
}
function polyLen(P) { let s = 0; for (let i = 1; i < P.length; i++) s += hyp(P[i][0] - P[i - 1][0], P[i][1] - P[i - 1][1]); return s; }
function pointAt(P, s) {
  for (let i = 1; i < P.length; i++) {
    const l = hyp(P[i][0] - P[i - 1][0], P[i][1] - P[i - 1][1]);
    if (s <= l || i === P.length - 1) { const t = l > 0 ? Math.min(1, s / l) : 0; return [P[i - 1][0] + (P[i][0] - P[i - 1][0]) * t, P[i - 1][1] + (P[i][1] - P[i - 1][1]) * t, i]; }
    s -= l;
  }
  return [P[P.length - 1][0], P[P.length - 1][1], P.length - 1];
}
/** P üstünde s0'dan s1'e kadar olan parça (aradaki kırılım noktaları dahil). */
function subPath(P, s0, s1) {
  const a = pointAt(P, s0), b = pointAt(P, s1);
  const out = [[a[0], a[1]]];
  // a[2]: a'nın içinde bulunduğu parçanın bitiş indisi
  let acc = 0; const cumL = [0];
  for (let i = 1; i < P.length; i++) { acc += hyp(P[i][0] - P[i - 1][0], P[i][1] - P[i - 1][1]); cumL.push(acc); }
  for (let i = 1; i < P.length - 1; i++) if (cumL[i] > s0 + 1e-6 && cumL[i] < s1 - 1e-6) out.push(P[i]);
  out.push([b[0], b[1]]);
  return out;
}

/**
 * @param n durak sayısı
 * @param px, py kuvvet yerleşimi (Float64Array), yerinde değiştirilir
 * @param E benzersiz kenarlar [[u,v],...]
 * @param active yerleşime giren düğümler (raylı/otobüs)
 * @param ends hat uçları (düğüm indisleri)
 * @param L ortanca kenar uzunluğu
 * @param edgeLines her kenarı kullanan hat sayısı (çok hatlı zincirler önce çizilir)
 * @returns routes: kenar indisi → nokta dizisi (E[e][0]'dan E[e][1]'e)
 */
export function octiLayout(n, px, py, E, active, ends, L, edgeLines) {
  const nb = Array.from({ length: n }, () => []);
  E.forEach(([u, v], e) => { nb[u].push([v, e]); nb[v].push([u, e]); });
  const key = new Array(n).fill(false);
  for (let i = 0; i < n; i++) if (active[i] && nb[i].length && (nb[i].length !== 2 || ends.has(i))) key[i] = true;

  // Zincirler: anahtar düğümden anahtar düğüme. Halka (aynı düğüme dönen) zincirlerde ortadaki düğüm de anahtar olur.
  let chains;
  for (let pass = 0; pass < 4; pass++) {
    chains = [];
    const used = new Uint8Array(E.length);
    const walk = (start, first, e0) => {
      const nodes = [start], edges = [];
      let prev = start, cur = first, e = e0;
      for (let guard = 0; guard < 100000; guard++) {
        used[e] = 1; edges.push(e); nodes.push(cur);
        if (key[cur]) break;
        const nx = nb[cur].find(([w, f]) => f !== e && !used[f]);
        if (!nx) { key[cur] = true; break; }
        prev = cur; cur = nx[0]; e = nx[1];
      }
      return { nodes, edges };
    };
    for (let i = 0; i < n; i++) if (key[i]) for (const [w, e] of nb[i]) if (!used[e]) chains.push(walk(i, w, e));
    // anahtar düğüm içermeyen saf halkalar
    for (let e = 0; e < E.length; e++) if (!used[e]) { key[E[e][0]] = true; chains = null; break; }
    if (!chains) continue;
    let again = false;
    for (const c of chains) if (c.nodes[0] === c.nodes[c.nodes.length - 1]) {
      if (c.nodes.length > 3) { key[c.nodes[Math.floor(c.nodes.length / 2)]] = true; again = true; }
      else if (c.nodes.length === 3) { key[c.nodes[1]] = true; again = true; }
    }
    if (!again) break;
  }
  if (!chains) return null;

  const g = Math.max(L * 0.5, 6);              // ızgara adımı
  const minEdge = L * 0.62;                     // zincirdeki duraklar arası en kısa aralık
  const snap = v => Math.round(v / g) * g;
  const keys = []; for (let i = 0; i < n; i++) if (key[i]) keys.push(i);
  const fx = Float64Array.from(px), fy = Float64Array.from(py); // kuvvet yerleşimi (çapa)
  const qx = new Float64Array(n), qy = new Float64Array(n);
  const occ = new Map();
  const cell = (x, y) => Math.round(x / g) + ":" + Math.round(y / g);
  // önem: derece ve uçlar önce
  keys.sort((a, b) => nb[b].length - nb[a].length);
  for (const i of keys) {
    let bx = snap(fx[i]), by = snap(fy[i]);
    if (occ.has(cell(bx, by))) {
      let best = null, bd = Infinity;
      for (let r = 1; r <= 6 && !best; r++) for (let dx = -r; dx <= r; dx++) for (let dy = -r; dy <= r; dy++) {
        if (Math.max(Math.abs(dx), Math.abs(dy)) !== r) continue;
        const x = bx + dx * g, y = by + dy * g;
        if (occ.has(cell(x, y))) continue;
        const d = hyp(x - fx[i], y - fy[i]); if (d < bd) { bd = d; best = [x, y]; }
      }
      if (best) { bx = best[0]; by = best[1]; }
    }
    qx[i] = bx; qy[i] = by; occ.set(cell(bx, by), i);
  }

  // Zincir uçları ve anahtar düğümlerin zincirleri
  const C = chains.map(c => ({ ...c, a: c.nodes[0], b: c.nodes[c.nodes.length - 1], m: c.edges.length, w: Math.max(...c.edges.map(e => edgeLines[e] || 1)) }));
  const byKey = new Map(); C.forEach((c, k) => { for (const v of [c.a, c.b]) { if (!byKey.has(v)) byKey.set(v, []); byKey.get(v).push(k); } });
  const eps = g * 0.05;
  const W_BEND = 3, W_DIST = 0.35, W_CROSS = 14, W_SHORT = 6, W_NEAR = 10;
  const chainCost = (c, ax, ay, bx, by) => {
    const dx = bx - ax, dy = by - ay;
    let s = isOcti(dx, dy, eps) ? 0 : W_BEND;
    const need = c.m * minEdge, len = octiLen(dx, dy);
    if (len < need) s += W_SHORT * (need - len) / L;
    if (len < 1e-6) s += 1000;
    return s;
  };
  // Zincirlerin (uçtan uca düz parça olarak) ızgarası: kesişme ve yakınlık sorguları yalnızca yakındaki zincirlere bakar.
  // Her turun başında yeniden kurulur; tur içinde kayan düğümler için küçük bir gecikme kabul edilir.
  const CS = Math.max(L * 2, 10), cg = new Map(), stampC = new Int32Array(C.length); let tickC = 0;
  const buildCG = () => {
    cg.clear();
    C.forEach((c, k) => {
      const x0 = Math.min(qx[c.a], qx[c.b]) - L * 0.5, x1 = Math.max(qx[c.a], qx[c.b]) + L * 0.5;
      const y0 = Math.min(qy[c.a], qy[c.b]) - L * 0.5, y1 = Math.max(qy[c.a], qy[c.b]) + L * 0.5;
      for (let i = Math.floor(x0 / CS); i <= Math.floor(x1 / CS); i++) for (let j = Math.floor(y0 / CS); j <= Math.floor(y1 / CS); j++) {
        const key = i * 92821 + j; let a = cg.get(key); if (!a) cg.set(key, a = []); a.push(k);
      }
    });
  };
  const nearChains = (x0, y0, x1, y1) => {
    tickC++; const out = [];
    for (let i = Math.floor(Math.min(x0, x1) / CS); i <= Math.floor(Math.max(x0, x1) / CS); i++)
      for (let j = Math.floor(Math.min(y0, y1) / CS); j <= Math.floor(Math.max(y0, y1) / CS); j++) {
        const a = cg.get(i * 92821 + j); if (!a) continue;
        for (const k of a) if (stampC[k] !== tickC) { stampC[k] = tickC; out.push(k); }
      }
    return out;
  };
  const crossCount = (k, ax, ay, bx, by, moved, mx, my) => {
    let s = 0;
    for (const j of nearChains(ax, ay, bx, by)) {
      if (j === k) continue;
      const c = C[j];
      if (c.a === C[k].a || c.a === C[k].b || c.b === C[k].a || c.b === C[k].b) continue;
      const cax = c.a === moved ? mx : qx[c.a], cay = c.a === moved ? my : qy[c.a];
      const cbx = c.b === moved ? mx : qx[c.b], cby = c.b === moved ? my : qy[c.b];
      if (cross(ax, ay, bx, by, cax, cay, cbx, cby)) s++;
    }
    return s;
  };
  const nodeCost = (i, x, y) => {
    let s = W_DIST * ((x - fx[i]) ** 2 + (y - fy[i]) ** 2) / (L * L);
    for (const k of byKey.get(i) || []) {
      const c = C[k], o = c.a === i ? c.b : c.a;
      s += chainCost(c, x, y, qx[o], qy[o]) * (1 + 0.15 * c.w);
      s += W_CROSS * crossCount(k, x, y, qx[o], qy[o], i, x, y);
    }
    // başka bir zincirin üstüne ya da çok yakınına oturma
    for (const j of nearChains(x - L * 0.5, y - L * 0.5, x + L * 0.5, y + L * 0.5)) {
      const c = C[j]; if (c.a === i || c.b === i) continue;
      const d = segPointDist([qx[c.a], qy[c.a]], [qx[c.b], qy[c.b]], [x, y]);
      if (d < L * 0.45) s += W_NEAR * (1 - d / (L * 0.45));
    }
    return s;
  };
  // Yerel arama
  const ROUNDS = keys.length > 600 ? 3 : keys.length > 250 ? 5 : 8;
  for (let round = 0; round < ROUNDS; round++) {
    buildCG();
    let improved = 0;
    for (const i of keys) {
      const cur = nodeCost(i, qx[i], qy[i]);
      let best = null, bestC = cur - 1e-6;
      const cand = [];
      for (const r of [1, 2]) for (let dx = -1; dx <= 1; dx++) for (let dy = -1; dy <= 1; dy++) if (dx || dy) cand.push([qx[i] + dx * g * r, qy[i] + dy * g * r]);
      cand.push([snap(fx[i]), snap(fy[i])]);
      // komşu anahtar düğümle hizalanan noktalar
      for (const k of byKey.get(i) || []) {
        const c = C[k], o = c.a === i ? c.b : c.a, ox = qx[o], oy = qy[o];
        cand.push([qx[i], oy], [ox, qy[i]]);
        const d1 = (qx[i] - ox + qy[i] - oy) / 2, d2 = (qx[i] - ox - (qy[i] - oy)) / 2;
        cand.push([ox + d1, oy + d1], [ox + d2, oy - d2]);
      }
      for (let [x, y] of cand) {
        x = snap(x); y = snap(y);
        const ck = cell(x, y), who = occ.get(ck);
        if (who !== undefined && who !== i) continue;
        const cst = nodeCost(i, x, y);
        if (cst < bestC) { bestC = cst; best = [x, y]; }
      }
      if (best) { occ.delete(cell(qx[i], qy[i])); qx[i] = best[0]; qy[i] = best[1]; occ.set(cell(qx[i], qy[i]), i); improved++; }
    }
    if (!improved) break;
  }

  // Zincirleri çiz: çok hatlı ve uzun zincirler önce
  const order = C.map((c, k) => k).sort((a, b) => C[b].w - C[a].w || C[b].m - C[a].m);
  const drawn = []; // [{a,b}] çizilmiş parçalar
  const paths = new Array(C.length);
  for (const k of order) {
    const c = C[k], A = [qx[c.a], qy[c.a]], B = [qx[c.b], qy[c.b]];
    let best = null, bestS = Infinity;
    for (const P of candidates(A, B, eps)) {
      let s = (P.length - 2) * 1.2;
      // dik açılı (90°) kırılım biraz pahalı
      for (let i = 1; i < P.length - 1; i++) {
        const ux = P[i][0] - P[i - 1][0], uy = P[i][1] - P[i - 1][1], vx = P[i + 1][0] - P[i][0], vy = P[i + 1][1] - P[i][1];
        const cosA = (ux * vx + uy * vy) / ((hyp(ux, uy) * hyp(vx, vy)) || 1);
        if (cosA < 0.3) s += 2.5;
        if (hyp(ux, uy) < L * 0.25 || hyp(vx, vy) < L * 0.25) s += 2;
      }
      for (let i = 1; i < P.length; i++) for (const d of drawn) {
        if (cross(P[i - 1][0], P[i - 1][1], P[i][0], P[i][1], d[0][0], d[0][1], d[1][0], d[1][1])) s += 6;
        const ov = overlapLen(P[i - 1], P[i], d[0], d[1]); if (ov > 0.5) s += 8 + 6 * ov / L;
      }
      // ara durakların kuvvet yerleşimindeki yerlerine yakınlık
      const tot = polyLen(P);
      for (let j = 1; j < c.nodes.length - 1; j++) {
        const q = pointAt(P, tot * j / c.m), v = c.nodes[j];
        s += 0.25 * hyp(q[0] - fx[v], q[1] - fy[v]) / L;
      }
      if (s < bestS) { bestS = s; best = P; }
    }
    paths[k] = best;
    for (let i = 1; i < best.length; i++) drawn.push([best[i - 1], best[i]]);
  }

  // Ara durakları eşit aralıkla diz (kuvvet yerleşimindeki aralıklarla biraz harmanlanır)
  const routes = new Map();
  C.forEach((c, k) => {
    const P = paths[k], tot = polyLen(P);
    const fl = [0];
    for (let j = 1; j < c.nodes.length; j++) fl.push(fl[j - 1] + Math.max(hyp(fx[c.nodes[j]] - fx[c.nodes[j - 1]], fy[c.nodes[j]] - fy[c.nodes[j - 1]]), L * 0.3));
    const pos = c.nodes.map((v, j) => tot * (0.75 * j / c.m + 0.25 * fl[j] / fl[c.m]));
    for (let j = 1; j < c.nodes.length - 1; j++) { const q = pointAt(P, pos[j]); qx[c.nodes[j]] = q[0]; qy[c.nodes[j]] = q[1]; }
    for (let j = 0; j < c.m; j++) {
      const e = c.edges[j], u = c.nodes[j];
      let sp = subPath(P, pos[j], pos[j + 1]);
      if (E[e][0] !== u) sp = sp.slice().reverse();
      routes.set(e, sp);
    }
  });
  for (let i = 0; i < n; i++) if (active[i] && (key[i] || nb[i].length)) { px[i] = qx[i]; py[i] = qy[i]; }
  return { routes, keyCount: keys.length, chainCount: C.length };
}
