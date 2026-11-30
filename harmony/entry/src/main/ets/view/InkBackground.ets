/*
 * MoDi Connect for HarmonyOS — GPL-3.0
 * 宣纸背景：程序化生成纸纹（不依赖图片资源，任何分辨率都清晰）
 * 纸色与光晕随环境光变化：夜里暗一点、白天透一点，光晕跟着房间的亮度呼吸。
 */

import { Palette } from './Theme';

@Component
export struct InkBackground {
  /** 纸色，由 pages/Index 按环境光算好传进来 */
  @Prop @Watch('onToneChange') paper: string = Palette.PAPER;
  /** 0..1 的亮度档位，决定右上角光晕与四角压角的强度 */
  @Prop @Watch('onToneChange') light: number = 0.5;

  private settings: RenderingContextSettings = new RenderingContextSettings(true);
  private ctx: CanvasRenderingContext2D = new CanvasRenderingContext2D(this.settings);
  private seed: number = 20261129;
  private ready: boolean = false;

  build() {
    Canvas(this.ctx)
      .width('100%')
      .height('100%')
      .onReady(() => {
        this.ready = true;
        this.paint();
      })
      .hitTestBehavior(HitTestMode.None)
  }

  private onToneChange(): void {
    if (this.ready) {
      this.paint();
    }
  }

  private random(): number {
    // 线性同余，保证每次绘制纹理一致
    this.seed = (this.seed * 1103515245 + 12345) & 0x7fffffff;
    return this.seed / 0x7fffffff;
  }

  private paint(): void {
    const w: number = this.ctx.width;
    const h: number = this.ctx.height;
    if (w <= 0 || h <= 0) {
      return;
    }
    const level: number = Math.max(0, Math.min(1, this.light));

    this.ctx.fillStyle = this.paper;
    this.ctx.fillRect(0, 0, w, h);

    // 大面积淡墨晕染
    const washes: number[][] = [
      [w * 0.18, h * 0.12, w * 0.55, 0.10],
      [w * 0.86, h * 0.34, w * 0.50, 0.07],
      [w * 0.30, h * 0.92, w * 0.62, 0.09]
    ];
    for (let i = 0; i < washes.length; i++) {
      const item: number[] = washes[i];
      const gradient: CanvasGradient = this.ctx.createRadialGradient(item[0], item[1], 0, item[0], item[1], item[2]);
      gradient.addColorStop(0, 'rgba(120, 106, 86, ' + item[3] + ')');
      gradient.addColorStop(1, 'rgba(120, 106, 86, 0)');
      this.ctx.fillStyle = gradient;
      this.ctx.fillRect(0, 0, w, h);
    }

    // 纸纤维噪点
    const dots: number = Math.floor((w * h) / 1600);
    for (let i = 0; i < dots; i++) {
      const x: number = this.random() * w;
      const y: number = this.random() * h;
      const r: number = this.random() * 0.9 + 0.25;
      const alpha: number = 0.03 + this.random() * 0.05;
      this.ctx.fillStyle = 'rgba(126, 108, 86, ' + alpha.toFixed(3) + ')';
      this.ctx.beginPath();
      this.ctx.arc(x, y, r, 0, Math.PI * 2);
      this.ctx.fill();
    }

    // 光晕：屋里越亮，左上角那团"天光"越明显；全黑时消失
    const bloom: number = 0.05 + level * 0.13;
    const lightGradient: CanvasGradient =
      this.ctx.createRadialGradient(w * 0.12, h * 0.06, 0, w * 0.12, h * 0.06, w * 0.85);
    lightGradient.addColorStop(0, 'rgba(255, 250, 236, ' + bloom.toFixed(3) + ')');
    lightGradient.addColorStop(0.55, 'rgba(255, 250, 236, ' + (bloom * 0.35).toFixed(3) + ')');
    lightGradient.addColorStop(1, 'rgba(255, 250, 236, 0)');
    this.ctx.fillStyle = lightGradient;
    this.ctx.fillRect(0, 0, w, h);

    // 上下压角，让画面收拢；暗环境下压得更重，屏幕不刺眼
    const edge: number = 0.10 + (1 - level) * 0.06;
    const topFade: CanvasGradient = this.ctx.createLinearGradient(0, 0, 0, h * 0.18);
    topFade.addColorStop(0, 'rgba(120, 104, 82, ' + edge.toFixed(3) + ')');
    topFade.addColorStop(1, 'rgba(120, 104, 82, 0)');
    this.ctx.fillStyle = topFade;
    this.ctx.fillRect(0, 0, w, h * 0.18);

    const bottomFade: CanvasGradient = this.ctx.createLinearGradient(0, h * 0.8, 0, h);
    bottomFade.addColorStop(0, 'rgba(120, 104, 82, 0)');
    bottomFade.addColorStop(1, 'rgba(120, 104, 82, ' + (edge + 0.02).toFixed(3) + ')');
    this.ctx.fillStyle = bottomFade;
    this.ctx.fillRect(0, h * 0.8, w, h * 0.2);
  }
}