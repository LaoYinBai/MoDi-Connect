/*
 * MoDi Connect for HarmonyOS — GPL-3.0
 * 设计令牌：沿用 Android 端水墨体系（宣纸底、浓墨字、朱红点睛）
 */

export class Palette {
  /** 宣纸 */
  static readonly PAPER: string = '#EFE5D3';
  static readonly PAPER_LIGHT: string = '#F7F0E3';
  static readonly PAPER_DEEP: string = '#E3D6BE';
  static readonly CARD: string = '#F6EFE2';
  static readonly CARD_ACTIVE: string = '#FBF6EA';

  /** 墨 */
  static readonly INK: string = '#1C1A17';
  static readonly INK_SECOND: string = '#57503F';
  static readonly INK_MUTED: string = '#93887A';
  static readonly HAIRLINE: string = '#D9CBB2';
  static readonly HAIRLINE_SOFT: string = '#E7DCC7';

  /** 朱红 */
  static readonly CINNABAR: string = '#9C2B1D';
  static readonly CINNABAR_SOFT: string = '#C0462F';
  static readonly CINNABAR_WASH: string = '#F0DDD3';

  /** 状态 */
  static readonly LIVE: string = '#3F7A52';
  static readonly WARN: string = '#B4761F';
  static readonly ERROR: string = '#9C2B1D';

  static readonly SHADOW: string = '#1A000000';
}

export class Metrics {
  static readonly PAGE_PADDING: number = 20;
  static readonly CARD_RADIUS: number = 18;
  static readonly INNER_RADIUS: number = 12;
  static readonly GAP: number = 12;
}

export class Typography {
  static readonly FAMILY: string = 'HarmonyOS Sans SC';
  static readonly FAMILY_DISPLAY: string = 'HarmonyOS Sans SC';

  static readonly DISPLAY_SIZE: number = 30;
  static readonly TITLE_SIZE: number = 18;
  static readonly BODY_SIZE: number = 14;
  static readonly LABEL_SIZE: number = 13;
  static readonly CAPTION_SIZE: number = 11;
}

export function formatClock(seconds: number): string {
  const total: number = Math.floor(seconds);
  const mm: number = Math.floor(total / 60);
  const ss: number = total % 60;
  const m: string = mm < 10 ? '0' + mm : '' + mm;
  const s: string = ss < 10 ? '0' + ss : '' + ss;
  return m + ':' + s;
}

export function formatBitrate(kbps: number): string {
  if (kbps <= 0) {
    return '—';
  }
  if (kbps >= 1000) {
    return (kbps / 1000).toFixed(1) + ' Mbps';
  }
  return kbps + ' kbps';
}

export function formatCount(value: number): string {
  if (value >= 10000) {
    return (value / 10000).toFixed(1) + ' 万';
  }
  return '' + value;
}
// ── 环境光自适应 ────────────────────────────────────────────
// 夜里的宣纸压暗一点（不刺眼），正午的宣纸透亮一点；
// 灯是暖黄还是冷白，纸色也跟着偏一点。只动纸，不动墨。

const PAPER_NIGHT: string = '#C6B395';
const PAPER_DAY: string = '#FDF8EE';

function clamp01(value: number): number {
  if (value < 0) {
    return 0;
  }
  if (value > 1) {
    return 1;
  }
  return value;
}

function channel(hex: string, start: number): number {
  return parseInt(hex.substring(start, start + 2), 16);
}

function toHex(value: number): string {
  const v: number = Math.max(0, Math.min(255, Math.round(value)));
  const s: string = v.toString(16);
  return s.length < 2 ? '0' + s : s;
}

/** 两个 #RRGGBB 之间线性插值 */
export function mixHex(from: string, to: string, t: number): string {
  const k: number = clamp01(t);
  const r: number = channel(from, 1) + (channel(to, 1) - channel(from, 1)) * k;
  const g: number = channel(from, 3) + (channel(to, 3) - channel(from, 3)) * k;
  const b: number = channel(from, 5) + (channel(to, 5) - channel(from, 5)) * k;
  return '#' + toHex(r) + toHex(g) + toHex(b);
}

/** 光照强度 → 0..1 的"亮度档位"（对数刻度，手机传感器常用 0–2000 lux） */
export function lightLevel(lux: number): number {
  const safe: number = lux > 0 ? lux : 0;
  return clamp01(Math.log(1 + safe) / Math.log(401));
}

/** 按环境光算出该用哪张纸 */
/**
 * 手动纸色档位：0 浅 / 1 中 / 2 深。
 * 在环境光算出来的纸色上再压一层，让用户能一眼看到差别。
 */
export function paperTone(base: string, tone: number): string {
  if (tone === 0) return mixHex(base, '#FFFFFF', 0.30);
  if (tone === 2) return mixHex(base, '#4A3C2B', 0.34);
  return base;
}

export function paperForLight(lux: number, kelvin: number): string {
  const t: number = lightLevel(lux);
  let base: string;
  if (t < 0.5) {
    base = mixHex(PAPER_NIGHT, Palette.PAPER, t * 2);
  } else {
    base = mixHex(Palette.PAPER, PAPER_DAY, (t - 0.5) * 2);
  }
  // 色温偏移：暖光加一点红、减一点蓝；冷光反之。幅度很小，避免变成滤镜。
  const warm: number = Math.max(-1, Math.min(1, (5000 - kelvin) / 1500));
  if (Math.abs(warm) < 0.08) {
    return base;
  }
  const r: number = channel(base, 1) + warm * 7;
  const g: number = channel(base, 3) + warm * 2;
  const b: number = channel(base, 5) - warm * 8;
  return '#' + toHex(r) + toHex(g) + toHex(b);
}