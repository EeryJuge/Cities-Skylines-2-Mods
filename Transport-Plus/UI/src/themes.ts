/*
 * Harita temaları. Gerçek şehirlerin haritalarındaki çizim dilinden esinlenir (renkler, durak ve aktarma simgeleri,
 * çizgi kalınlıkları, köşe yuvarlaklığı, yazı); logo, resmi ad ya da yazı tipi kullanılmaz.
 */
import type { LineType } from "./transitMap";

export interface Palette { land: string; water: string; waterInk: string; ink: string; muted: string; grid: string; frame: string; }

export interface Theme {
  id: string;
  /** Seçeneklerde saklanan sıra numarası */
  n: number;
  pal: Palette;
  /** Hat kalınlıkları (harita birimi) */
  w: Record<LineType, number>;
  /** Yan yana hatlar arası boşluk */
  gap: number;
  /** Ara durak: çentik, beyaz nokta, siyah nokta */
  stop: "tick" | "dot" | "blackdot";
  /** Aktarma simgesi: dolgu, kenar rengi, kenar kalınlığı, yarıçap */
  hubFill: string; hubInk: string; hubW: number; hubR: number;
  /** Hat rozeti: daire ya da yuvarlatılmış dikdörtgen */
  badge: "circle" | "pill";
  /** Köşe yuvarlaklığı (şematik) */
  radius: number;
  /** İstasyon adları */
  fs: number; wt: number; hubWt: number; upper: boolean;
  /** Kenarda A-B / 1-2 ızgarası */
  grid: boolean;
  /** Tren hatlarının içinde beyaz kesik çizgi (banliyö görünümü) */
  railDash: boolean;
  /** Önerilen görünüm: bazı haritalar (New York) coğrafi çizilir */
  prefer: "schem" | "geo";
}

const W = (subway: number, train: number, tram: number, ship: number, bus: number): Record<LineType, number> => ({ subway, train, tram, cablecar: Math.max(2.4, tram * 0.75), ship, bus });

export const THEMES: Theme[] = [
  {
    id: "istanbul", n: 0,
    pal: { land: "#ffffff", water: "#d3e7f7", waterInk: "#4a86bd", ink: "#1c2027", muted: "#677080", grid: "#e8edf3", frame: "#b9c3cf" },
    w: W(6.5, 7.5, 4, 2, 2.6), gap: 1.4, stop: "tick", hubFill: "#ffffff", hubInk: "#1c2027", hubW: 2.2, hubR: 7,
    badge: "circle", radius: 12, fs: 12, wt: 400, hubWt: 600, upper: false, grid: true, railDash: false, prefer: "schem"
  },
  {
    id: "london", n: 1,
    pal: { land: "#ffffff", water: "#cfe4f4", waterInk: "#5b88b8", ink: "#13286b", muted: "#6b789a", grid: "#eef1f7", frame: "#c4cbe0" },
    w: W(5.5, 5.5, 3.6, 2, 2.4), gap: 1.6, stop: "tick", hubFill: "#ffffff", hubInk: "#13286b", hubW: 2.4, hubR: 6.2,
    badge: "pill", radius: 8, fs: 11.5, wt: 400, hubWt: 400, upper: false, grid: true, railDash: true, prefer: "schem"
  },
  {
    id: "paris", n: 2,
    pal: { land: "#f6f1e4", water: "#bfd8e6", waterInk: "#5b87a3", ink: "#2b2b2b", muted: "#7b7566", grid: "#ece5d3", frame: "#d4ccb8" },
    w: W(4.6, 5.6, 3, 1.8, 2.2), gap: 1.2, stop: "dot", hubFill: "#ffffff", hubInk: "#2b2b2b", hubW: 1.8, hubR: 5.8,
    badge: "circle", radius: 6, fs: 11, wt: 500, hubWt: 700, upper: false, grid: false, railDash: false, prefer: "schem"
  },
  {
    id: "newyork", n: 3,
    pal: { land: "#ecebe5", water: "#b5d5e8", waterInk: "#5c8db0", ink: "#1b1b1b", muted: "#66645d", grid: "#e2e0d8", frame: "#cfccc2" },
    w: W(5.6, 6.2, 4, 2, 2.4), gap: 1.2, stop: "blackdot", hubFill: "#ffffff", hubInk: "#1b1b1b", hubW: 2, hubR: 6,
    badge: "circle", radius: 18, fs: 11, wt: 600, hubWt: 700, upper: false, grid: false, railDash: false, prefer: "geo"
  },
  {
    id: "game", n: 4,
    pal: { land: "#16191f", water: "#13283c", waterInk: "#7fb0de", ink: "#e9ecf1", muted: "#9aa3b0", grid: "#1e232b", frame: "#3a424e" },
    w: W(6.5, 7.5, 4, 2, 2.6), gap: 1.4, stop: "tick", hubFill: "#16191f", hubInk: "#e9ecf1", hubW: 2.2, hubR: 7,
    badge: "circle", radius: 12, fs: 12, wt: 400, hubWt: 600, upper: false, grid: true, railDash: false, prefer: "schem"
  }
];
export const themeById = (id: string) => THEMES.find(t => t.id === id) || THEMES[0];
export const themeByN = (n: number) => THEMES.find(t => t.n === n) || THEMES[0];
