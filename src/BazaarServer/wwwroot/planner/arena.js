/* 大盗扎 · 共享可视化组件库（window.BazaarViz） + ⚔ 竞技场模块（arena.js）
 * 严格遵循 CSP（零内联脚本/零 onclick HTML 属性/纯 DOM 与 SVG NS 构造）与 #6 全栈冻结契约。
 */
(() => {
  'use strict';

  const BP = window.BazaarPlanner;
  if (!BP) return;
  const {
    h, clear, deepClone, clamp, toast, showError, openModal, confirmDialog, copyText,
    heroName, tierZh, fmtTime, ENCH_ZH, SIZE_W, apiRoot, apiPlanner, ensureCards,
    MODE_ZH, playModeZh: bpPlayModeZh,
    findSocketCatalog, socketEffectKind, socketEffectIcon, socketEffectDisplayName,
    extractShareCodeFromText, state: plannerState,
  } = BP;
  const arenaPlayModeZh = (m) => {
    if (!m) return '常规';
    if (typeof bpPlayModeZh === 'function') return bpPlayModeZh(m);
    return (MODE_ZH && MODE_ZH[m]) || m;
  };

  // ════════════════ 共享可视化与格式化工具（window.BazaarViz） ════════════════
  const SVG_NS = 'http://www.w3.org/2000/svg';
  const EFFECT_ZH = {
    Haste: '加速', Slow: '减速', Freeze: '冻结', Charge: '充能', Burn: '灼烧',
    Poison: '剧毒', Shield: '护盾', Heal: '治疗', Regen: '再生', Damage: '伤害',
    Buff: '增益', Debuff: '减益', Crit: '暴击', Fly: '飞行', Flying: '飞行',
    Destroy: '摧毁', Reload: '装填', Trigger: '联动', Cooldown: '冷却', Lifesteal: '吸血',
  };
  const EFFECT_COLOR = {
    Haste: '#38d399', Charge: '#f7c948', Buff: '#f4d38a', Heal: '#55efc4', Regen: '#2ed573',
    Shield: '#5bb8ff', Slow: '#ff9f43', Freeze: '#74b9ff', Burn: '#ff6b6b', Poison: '#a29bfe',
    Damage: '#ff7675', Destroy: '#f25f6d', Fly: '#c98bff', Flying: '#c98bff', Trigger: '#eccc68',
  };

  function svgEl(tag, attrs, ...children) {
    const el = document.createElementNS(SVG_NS, tag);
    if (attrs) {
      for (const [k, v] of Object.entries(attrs)) {
        if (v === undefined || v === null || v === false) continue;
        if (k === 'text') el.textContent = String(v);
        else el.setAttribute(k, String(v));
      }
    }
    for (const c of children) {
      if (c === null || c === undefined || c === false) continue;
      if (Array.isArray(c)) {
        for (const sub of c) if (sub instanceof Node) el.appendChild(sub);
      } else if (c instanceof Node) {
        el.appendChild(c);
      } else {
        el.appendChild(document.createTextNode(String(c)));
      }
    }
    return el;
  }

  function fmtNum(v) {
    const n = Number(v);
    if (!Number.isFinite(n)) return '0';
    const abs = Math.abs(n);
    if (abs >= 1000000) return `${(n / 1000000).toFixed(2)}M`;
    if (abs >= 10000) return `${(n / 1000).toFixed(1)}k`;
    return Math.round(n).toLocaleString('zh-CN');
  }

  function fmtMs(ms) {
    const n = Number(ms);
    if (!Number.isFinite(n) || n <= 0) return '—';
    return `${(n / 1000).toFixed(1)}s`;
  }

  function fmtWinRate(rate) {
    const n = Number(rate);
    if (!Number.isFinite(n)) return '0%';
    const pct = n <= 1 && n >= 0 ? n * 100 : n;
    return `${Math.round(pct * 10) / 10}%`;
  }

  function winRateClass(rate) {
    const n = Number(rate);
    const pct = Number.isFinite(n) ? (n <= 1 ? n * 100 : n) : 0;
    if (pct >= 60) return 'good';
    if (pct >= 40) return 'mid';
    return 'bad';
  }

  function effectTypeZh(t) {
    if (!t) return '联动';
    const k = String(t);
    return EFFECT_ZH[k] || EFFECT_ZH[k.charAt(0).toUpperCase() + k.slice(1)] || k;
  }

  function effectTypeColor(t) {
    if (!t) return '#d8a444';
    const k = String(t);
    return EFFECT_COLOR[k] || EFFECT_COLOR[k.charAt(0).toUpperCase() + k.slice(1)] || '#d8a444';
  }

  function widthToSize(w) {
    const n = parseInt(w, 10);
    if (n >= 3) return 'Large';
    if (n === 2) return 'Medium';
    return 'Small';
  }

  function sizeToWidth(size, fallbackWidth) {
    if (typeof size === 'string' && SIZE_W[size]) return SIZE_W[size];
    const n = parseInt(size || fallbackWidth, 10);
    if (Number.isFinite(n) && n >= 1 && n <= 3) return n;
    return 1;
  }

  function resolveCardName(cardLike) {
    if (!cardLike) return '未知卡牌';
    if (cardLike.name && String(cardLike.name).trim()) return String(cardLike.name).trim();
    if (cardLike.zhName && String(cardLike.zhName).trim()) return String(cardLike.zhName).trim();
    const cached = cardLike.templateId && plannerState.cardCache ? plannerState.cardCache.get(cardLike.templateId) : null;
    if (cached && (cached.nameZh || cached.nameEn)) return cached.nameZh || cached.nameEn;
    if (cardLike.internalName && String(cardLike.internalName).trim()) return String(cardLike.internalName).trim();
    if (cardLike.templateId) return String(cardLike.templateId).slice(0, 8);
    return '卡牌';
  }

  function resolveSocketEffectVisual(se) {
    if (!se) return { kind: 'mod', icon: '✦', label: '插槽特效' };
    const cat = se.templateId ? findSocketCatalog(se.templateId) : null;
    if (cat) {
      return {
        kind: socketEffectKind(cat),
        icon: socketEffectIcon(cat),
        label: socketEffectDisplayName(cat),
        desc: cat.descriptionZh || '',
      };
    }
    const raw = String(se.effectType || se.nameZh || se.internalName || se.templateId || '');
    const fakeMeta = { templateId: se.templateId || raw, nameZh: raw, internalName: raw };
    const kind = socketEffectKind(fakeMeta);
    const icon = socketEffectIcon(fakeMeta);
    const labelMap = { stove: '🔥炉灶', cooler: '❄️冷藏箱', note: '🎵音符' };
    return {
      kind,
      icon,
      label: raw ? (raw.startsWith(icon) ? raw : `${icon}${raw}`) : (labelMap[kind] || '✦插槽特效'),
      desc: se.descriptionZh || '',
    };
  }

  /** 将任意来源的阵容对象（编排台 board / 复盘书 / Arena source / BZR1）归一化为标准前端+契约 BoardSpec。 */
  function normalizeBoardSpec(raw, fallback = {}) {
    if (!raw && !fallback) return null;
    const src = raw && typeof raw === 'object' ? raw : {};
    const hero = src.hero || fallback.hero || 'Vanessa';
    const day = clamp(parseInt(src.day ?? fallback.day ?? 1, 10) || 1, 1, 99);
    const level = clamp(parseInt(src.level ?? fallback.level ?? (day + 1), 10) || 1, 1, 99);
    const healthMax = Math.max(1, Math.round(Number(src.healthMax ?? src.maxHealth ?? fallback.healthMax ?? (300 + (day - 1) * 110)) || 300));
    const shareCode = src.shareCode || fallback.shareCode || null;
    const name = String(src.name || src.displayName || fallback.name || `${heroName(hero)} · 第${day}天`).trim();

    const items = Array.isArray(src.items)
      ? src.items.map((it) => {
        const socket = clamp(parseInt(it.socket ?? it.slot ?? 0, 10) || 0, 0, 9);
        const cached = it.templateId && plannerState.cardCache ? plannerState.cardCache.get(it.templateId) : null;
        const sizeStr = (typeof it.size === 'string' && SIZE_W[it.size])
          ? it.size
          : (cached && cached.size ? cached.size : widthToSize(it.width || 1));
        const width = sizeToWidth(sizeStr, it.width);
        const mergedAttrs = Object.assign(
          {},
          it.permanentAttributes && typeof it.permanentAttributes === 'object' ? it.permanentAttributes : {},
          it.editedAttributes && typeof it.editedAttributes === 'object' ? it.editedAttributes : {},
          it.attributes && typeof it.attributes === 'object' ? it.attributes : {},
        );
        return {
          templateId: it.templateId || '',
          name: resolveCardName(it),
          socket,
          size: sizeStr,
          width,
          tier: it.tier || 'Bronze',
          enchantment: it.enchantment || null,
          attributes: mergedAttrs,
        };
      }).sort((a, b) => a.socket - b.socket)
      : [];

    const skills = Array.isArray(src.skills)
      ? src.skills.map((sk) => ({
        templateId: sk.templateId || '',
        name: resolveCardName(sk),
        tier: sk.tier || 'Bronze',
        attributes: sk.attributes && typeof sk.attributes === 'object' ? deepClone(sk.attributes) : {},
      }))
      : [];

    const socketEffects = Array.isArray(src.socketEffects)
      ? src.socketEffects.map((se) => {
        const socket = clamp(parseInt(se.socket ?? se.slot ?? 0, 10) || 0, 0, 9);
        const cat = se.templateId ? findSocketCatalog(se.templateId) : null;
        const effectType = se.effectType || (cat ? (cat.internalName || cat.nameZh || cat.templateId) : (se.templateId || 'Effect'));
        return {
          socket,
          effectType,
          templateId: se.templateId || undefined,
        };
      }).sort((a, b) => a.socket - b.socket)
      : [];

    return {
      name,
      hero,
      day,
      level,
      healthMax,
      shareCode,
      items,
      skills,
      socketEffects,
    };
  }

  /** 严格按 #6 契约构造发往 /api/arena/simulate 与 /api/arena/launch-3d 的 BoardSpec。 */
  function toApiBoardSpec(spec) {
    const b = normalizeBoardSpec(spec);
    if (!b) return null;
    const out = {
      name: b.name,
      hero: b.hero,
      day: b.day,
      level: b.level,
      healthMax: b.healthMax,
    };
    if (b.shareCode) out.shareCode = b.shareCode;
    if (b.items && b.items.length) {
      out.items = b.items.map((it) => {
        const itemObj = {
          templateId: it.templateId,
          socket: it.socket,
          size: it.size || widthToSize(it.width),
          tier: it.tier || 'Bronze',
        };
        if (it.enchantment) itemObj.enchantment = it.enchantment;
        if (it.attributes && Object.keys(it.attributes).length) itemObj.attributes = it.attributes;
        return itemObj;
      });
    }
    if (b.skills && b.skills.length) {
      out.skills = b.skills.map((sk) => {
        const skObj = { templateId: sk.templateId, tier: sk.tier || 'Bronze' };
        if (sk.attributes && Object.keys(sk.attributes).length) skObj.attributes = sk.attributes;
        return skObj;
      });
    }
    if (b.socketEffects && b.socketEffects.length) {
      out.socketEffects = b.socketEffects.map((se) => ({
        socket: se.socket,
        effectType: se.effectType,
      }));
    }
    return out;
  }

  /** 暗金 10 格只读棋盘 + 六边形槽位特效 + 技能胶囊。 */
  function renderReadonlyBoard(rawBoard, opts = {}) {
    const b = normalizeBoardSpec(rawBoard);
    if (!b) return h('div', { class: 'muted', text: '暂无阵容数据' });
    const compact = !!opts.compact;
    const box = h('div', { class: 'fz-board-box' });

    if (opts.showMeta !== false) {
      box.appendChild(h('div', { class: 'fz-board-meta' },
        h('span', null,
          h('b', { text: b.name }),
          ` · ${heroName(b.hero)} · 第 ${b.day} 天 · Lv.${b.level}`),
        h('span', null, `❤ ${fmtNum(b.healthMax)} · ${b.items.length} 件物品 · ${b.skills.length} 技能`)));
    }

    if (!b.items.length && b.shareCode) {
      box.appendChild(h('div', { class: 'hint-box', style: { marginTop: '0' } },
        h('b', { text: '已载入 BZR1 分享码阵容' }),
        `（服务端将在速算或 3D 开战时直接完整还原棋盘与数值）`,
        h('div', { class: 'mono', style: { marginTop: '4px', fontSize: '11px', wordBreak: 'break-all', opacity: '0.85' }, text: b.shareCode.slice(0, 96) + (b.shareCode.length > 96 ? '…' : '') })));
      return box;
    }

    const board = h('div', { class: `fz-board ${compact ? 'compact' : ''}` });
    const seBySlot = new Map();
    for (const se of b.socketEffects || []) {
      const s = clamp(parseInt(se.socket ?? se.slot ?? 0, 10) || 0, 0, 9);
      if (!seBySlot.has(s)) seBySlot.set(s, se);
    }

    for (let s = 0; s < 10; s++) {
      const se = seBySlot.get(s);
      const vis = se ? resolveSocketEffectVisual(se) : null;
      board.appendChild(h('div', {
        class: `fz-slot ${vis ? `has-se se-${vis.kind}` : ''}`,
        style: { gridColumn: `${s + 1} / span 1` },
        title: vis ? `第 ${s + 1} 格槽位特效：${vis.label}${vis.desc ? `（${vis.desc}）` : ''}` : `第 ${s + 1} 格`,
      }, compact ? '' : String(s + 1)));

      if (vis) {
        board.appendChild(h('div', {
          class: `fz-hex-layer se-${vis.kind}`,
          style: { gridColumn: `${s + 1} / span 1` },
          title: `第 ${s + 1} 格：${vis.label}`,
        }, h('div', { class: 'fz-hex-badge', text: vis.icon })));
      }
    }

    for (const it of b.items || []) {
      const w = clamp(sizeToWidth(it.size, it.width), 1, 3);
      const s = clamp(parseInt(it.socket ?? it.slot ?? 0, 10) || 0, 0, 10 - w);
      const nm = resolveCardName(it);
      const attrParts = [];
      if (it.attributes) {
        if (it.attributes.DamageAmount) attrParts.push(`伤${fmtNum(it.attributes.DamageAmount)}`);
        if (it.attributes.ShieldApplyAmount) attrParts.push(`盾${fmtNum(it.attributes.ShieldApplyAmount)}`);
        if (it.attributes.HealAmount) attrParts.push(`疗${fmtNum(it.attributes.HealAmount)}`);
        if (it.attributes.BurnApplyAmount) attrParts.push(`灼${fmtNum(it.attributes.BurnApplyAmount)}`);
        if (it.attributes.PoisonApplyAmount) attrParts.push(`毒${fmtNum(it.attributes.PoisonApplyAmount)}`);
      }
      const enchLabel = it.enchantment ? (ENCH_ZH[it.enchantment] || it.enchantment) : '';
      const tip = [
        `${nm}（${tierZh(it.tier)} · ${w} 格）`,
        enchLabel ? `附魔：${enchLabel}` : '',
        attrParts.length ? attrParts.join(' · ') : '',
      ].filter(Boolean).join('\n');

      board.appendChild(h('div', {
        class: `fz-card tier-${it.tier || 'Bronze'}`,
        style: { gridColumn: `${s + 1} / span ${w}` },
        title: tip,
      },
        h('div', { class: 'fz-card-name', text: nm }),
        !compact ? h('div', { class: 'fz-card-tier', text: tierZh(it.tier) }) : null,
        !compact && enchLabel ? h('div', { class: 'fz-card-ench', text: `✦ ${enchLabel}` }) : null,
        !compact && attrParts.length ? h('div', { class: 'fz-card-sub', text: attrParts.slice(0, 2).join(' ') }) : null));
    }

    box.appendChild(board);

    if (opts.showSkills !== false && (b.skills || []).length) {
      box.appendChild(h('div', { class: 'fz-skills' },
        h('span', { class: 'muted', text: '技能：' }),
        b.skills.map((sk) => h('span', { class: `fz-skill-pill tier-${sk.tier || 'Bronze'}` },
          h('span', { class: 'tier-dot' }),
          resolveCardName(sk)))));
    }

    if (!compact && (b.socketEffects || []).length) {
      box.appendChild(h('div', { class: 'socket-summary-list', style: { marginTop: '2px' } },
        b.socketEffects.map((se) => {
          const vis = resolveSocketEffectVisual(se);
          return h('span', { class: `socket-summary-chip se-${vis.kind}` },
            h('b', { text: `⬡ 第${(se.socket ?? 0) + 1}格 ` }),
            vis.label);
        })));
    }

    return box;
  }

  /**
   * 0–60s 高 DPI Canvas 交互曲线（支持折线、堆叠面积、紫红预览叠加、斩杀交点线、Log 轴、PC 鼠标/手机触控时点光标）。
   */
  function renderCombatChart(config) {
    const {
      title = '0–60s 伤害 / 防御曲线',
      stepMs = 500,
      series = [],
      stacked = false,
      markers = [],
      modes = null,       // 可选模式按钮 [{ id, label }]
      activeMode = null,
      onModeChange = null,
      initialLog = false,
      onLogChange = null,
      tall = false,
    } = config || {};

    let logScale = !!initialLog;
    let cursorIdx = -1;

    const card = h('div', { class: 'fz-viz-card' });
    const head = h('div', { class: 'fz-viz-head' }, h('h3', { text: title }));
    const controls = h('div', { style: { display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' } });

    if (Array.isArray(modes) && modes.length > 1) {
      const seg = h('div', { class: 'fz-seg-group' });
      for (const m of modes) {
        seg.appendChild(h('button', {
          type: 'button',
          class: `fz-seg-btn ${m.id === activeMode ? 'active' : ''}`,
          onclick: () => { if (onModeChange) onModeChange(m.id); },
        }, m.label));
      }
      controls.appendChild(seg);
    }

    const logCb = h('input', { type: 'checkbox', checked: logScale });
    logCb.addEventListener('change', () => {
      logScale = !!logCb.checked;
      if (onLogChange) onLogChange(logScale);
      draw();
    });
    controls.appendChild(h('label', { class: 'inline-check', style: { fontSize: '12px' } }, logCb, 'Log 轴'));
    head.appendChild(controls);
    card.appendChild(head);

    const activeSeries = (series || []).filter((s) => s && Array.isArray(s.data) && s.data.length > 0);
    if (!activeSeries.length) {
      card.appendChild(h('div', { class: 'loading-line', text: '暂无曲线采样数据' }));
      return card;
    }

    const maxLen = activeSeries.reduce((m, s) => Math.max(m, s.data.length), 0);
    const totalMs = Math.max(stepMs, (maxLen - 1) * stepMs);

    const legend = h('div', { class: 'fz-chart-legend' });
    for (const s of activeSeries) {
      legend.appendChild(h('span', { class: 'fz-leg-item' },
        h('span', { class: `fz-leg-swatch ${s.dashed ? 'dashed' : ''}`, style: { backgroundColor: s.dashed ? 'transparent' : s.color, color: s.color } }),
        s.label));
    }
    for (const mk of (markers || [])) {
      if (!(mk && Number(mk.ms) > 0)) continue;
      legend.appendChild(h('span', { class: 'fz-leg-item' },
        h('span', { class: 'fz-leg-swatch dashed', style: { color: mk.color || '#f4d38a' } }),
        `${mk.label} (${fmtMs(mk.ms)})`));
    }
    card.appendChild(legend);

    const canvas = h('canvas', { class: 'fz-chart-canvas' });
    const wrap = h('div', { class: `fz-chart-wrap ${tall ? 'tall' : ''}` }, canvas);
    card.appendChild(wrap);

    const readout = h('div', { class: 'fz-chart-readout' });
    card.appendChild(readout);

    const mapVal = (v) => {
      const n = Math.max(0, Number(v) || 0);
      return logScale ? Math.log10(n + 1) : n;
    };

    // 预计算堆叠层与最大值
    const stackedSeries = activeSeries.filter((s) => stacked && !s.overlay);
    const overlaySeries = activeSeries.filter((s) => !stacked || s.overlay);

    let maxY = 10;
    if (stacked && stackedSeries.length) {
      for (let i = 0; i < maxLen; i++) {
        let sum = 0;
        for (const s of stackedSeries) sum += Math.max(0, Number(s.data[i]) || 0);
        if (sum > maxY) maxY = sum;
      }
    }
    for (const s of (stacked ? overlaySeries : activeSeries)) {
      for (let i = 0; i < s.data.length; i++) {
        const v = Math.max(0, Number(s.data[i]) || 0);
        if (v > maxY) maxY = v;
      }
    }
    const maxMappedY = Math.max(1, mapVal(maxY * 1.08));

    function updateReadout() {
      clear(readout);
      const idx = cursorIdx >= 0 ? cursorIdx : (maxLen - 1);
      const sec = ((idx * stepMs) / 1000).toFixed(1);
      readout.appendChild(h('span', { class: 'fz-readout-time', text: cursorIdx >= 0 ? `⏱ ${sec}s` : `终值 (${sec}s)` }));
      for (const s of activeSeries) {
        const val = s.data[Math.min(idx, s.data.length - 1)] ?? 0;
        readout.appendChild(h('span', { class: 'fz-readout-val', style: { color: s.color } },
          `${s.shortLabel || s.label}: ${fmtNum(val)}`));
      }
    }

    function draw() {
      const rect = wrap.getBoundingClientRect();
      const width = Math.max(240, Math.floor(rect.width || 600));
      const height = Math.max(180, Math.floor(rect.height || 260));
      const dpr = Math.min(window.devicePixelRatio || 1, 2);
      canvas.width = Math.floor(width * dpr);
      canvas.height = Math.floor(height * dpr);
      const ctx = canvas.getContext('2d');
      if (!ctx) return;
      ctx.setTransform(dpr, 0, 0, dpr, 0, 0);

      const pad = { top: 18, right: 16, bottom: 28, left: 54 };
      const plotW = Math.max(60, width - pad.left - pad.right);
      const plotH = Math.max(60, height - pad.top - pad.bottom);

      ctx.clearRect(0, 0, width, height);

      // 背景微渐变
      const bg = ctx.createLinearGradient(0, pad.top, 0, pad.top + plotH);
      bg.addColorStop(0, '#0c1b2e');
      bg.addColorStop(1, '#07111e');
      ctx.fillStyle = bg;
      ctx.fillRect(0, 0, width, height);

      const xForIdx = (i) => pad.left + (maxLen > 1 ? (i / (maxLen - 1)) * plotW : 0);
      const xForMs = (ms) => pad.left + clamp(ms / totalMs, 0, 1) * plotW;
      const yForVal = (v) => pad.top + plotH - (clamp(mapVal(v) / maxMappedY, 0, 1) * plotH);

      // Y 轴网格与刻度
      ctx.strokeStyle = 'rgba(159, 179, 200, 0.13)';
      ctx.lineWidth = 1;
      ctx.fillStyle = '#7f98b2';
      ctx.font = '11px "Cascadia Code", Consolas, monospace';
      ctx.textAlign = 'right';
      ctx.textBaseline = 'middle';
      const yTicks = 4;
      for (let t = 0; t <= yTicks; t++) {
        const frac = t / yTicks;
        const y = pad.top + plotH - frac * plotH;
        ctx.beginPath();
        ctx.moveTo(pad.left, y);
        ctx.lineTo(pad.left + plotW, y);
        ctx.stroke();
        const rawVal = logScale ? (Math.pow(10, frac * maxMappedY) - 1) : (frac * maxY * 1.08);
        ctx.fillText(fmtNum(rawVal), pad.left - 7, y);
      }

      // X 轴时间刻度（每 10s 或自适应）
      const totalSec = totalMs / 1000;
      const stepSec = totalSec <= 20 ? 5 : totalSec <= 65 ? 10 : 15;
      ctx.textAlign = 'center';
      ctx.textBaseline = 'top';
      for (let s = 0; s <= Math.ceil(totalSec); s += stepSec) {
        const x = xForMs(s * 1000);
        if (x > pad.left + plotW + 2) break;
        ctx.strokeStyle = 'rgba(159, 179, 200, 0.09)';
        ctx.beginPath();
        ctx.moveTo(x, pad.top);
        ctx.lineTo(x, pad.top + plotH);
        ctx.stroke();
        ctx.fillStyle = '#7f98b2';
        ctx.fillText(`${s}s`, x, pad.top + plotH + 7);
      }

      // 堆叠面积绘制
      if (stacked && stackedSeries.length) {
        const prevAcc = new Array(maxLen).fill(0);
        for (const s of stackedSeries) {
          const nextAcc = new Array(maxLen);
          for (let i = 0; i < maxLen; i++) {
            nextAcc[i] = prevAcc[i] + Math.max(0, Number(s.data[i]) || 0);
          }
          ctx.beginPath();
          for (let i = 0; i < maxLen; i++) {
            const x = xForIdx(i);
            const y = yForVal(nextAcc[i]);
            if (i === 0) ctx.moveTo(x, y);
            else ctx.lineTo(x, y);
          }
          for (let i = maxLen - 1; i >= 0; i--) {
            ctx.lineTo(xForIdx(i), yForVal(prevAcc[i]));
          }
          ctx.closePath();
          ctx.fillStyle = s.fill || `${s.color}55`;
          ctx.fill();

          ctx.beginPath();
          for (let i = 0; i < maxLen; i++) {
            const x = xForIdx(i);
            const y = yForVal(nextAcc[i]);
            if (i === 0) ctx.moveTo(x, y);
            else ctx.lineTo(x, y);
          }
          ctx.strokeStyle = s.color;
          ctx.lineWidth = 1.6;
          ctx.stroke();

          for (let i = 0; i < maxLen; i++) prevAcc[i] = nextAcc[i];
        }
      }

      // 折线绘制（非堆叠或叠加层如紫红预览线）
      const lineList = stacked ? overlaySeries : activeSeries;
      for (const s of lineList) {
        if (!s.data.length) continue;
        if (s.fillAlpha) {
          ctx.beginPath();
          for (let i = 0; i < s.data.length; i++) {
            const x = xForIdx(i);
            const y = yForVal(s.data[i]);
            if (i === 0) ctx.moveTo(x, y);
            else ctx.lineTo(x, y);
          }
          ctx.lineTo(xForIdx(s.data.length - 1), pad.top + plotH);
          ctx.lineTo(xForIdx(0), pad.top + plotH);
          ctx.closePath();
          ctx.fillStyle = s.fillAlpha;
          ctx.fill();
        }

        ctx.save();
        ctx.beginPath();
        for (let i = 0; i < s.data.length; i++) {
          const x = xForIdx(i);
          const y = yForVal(s.data[i]);
          if (i === 0) ctx.moveTo(x, y);
          else ctx.lineTo(x, y);
        }
        ctx.strokeStyle = s.color;
        ctx.lineWidth = s.width || (s.overlay ? 2.6 : 2.1);
        if (s.dashed) ctx.setLineDash([6, 4]);
        if (s.glow) {
          ctx.shadowColor = s.color;
          ctx.shadowBlur = 8;
        }
        ctx.stroke();
        ctx.restore();
      }

      // 垂直斩杀交点标记线
      for (const mk of (markers || [])) {
        if (!(mk && Number(mk.ms) > 0 && Number(mk.ms) <= totalMs)) continue;
        const x = xForMs(Number(mk.ms));
        ctx.save();
        ctx.strokeStyle = mk.color || '#f4d38a';
        ctx.lineWidth = 1.5;
        ctx.setLineDash([4, 4]);
        ctx.beginPath();
        ctx.moveTo(x, pad.top);
        ctx.lineTo(x, pad.top + plotH);
        ctx.stroke();
        ctx.setLineDash([]);
        ctx.fillStyle = mk.color || '#f4d38a';
        ctx.font = 'bold 10.5px "Microsoft YaHei UI", sans-serif';
        ctx.textAlign = x > pad.left + plotW - 76 ? 'right' : 'left';
        ctx.textBaseline = 'top';
        ctx.fillText(`${mk.label} ${fmtMs(mk.ms)}`, x + (x > pad.left + plotW - 76 ? -4 : 4), pad.top + (mk.offsetY || 2));
        ctx.restore();
      }

      // 交互时点光标
      if (cursorIdx >= 0 && cursorIdx < maxLen) {
        const cx = xForIdx(cursorIdx);
        ctx.save();
        ctx.strokeStyle = 'rgba(244, 211, 138, 0.75)';
        ctx.lineWidth = 1.2;
        ctx.beginPath();
        ctx.moveTo(cx, pad.top);
        ctx.lineTo(cx, pad.top + plotH);
        ctx.stroke();

        // 在光标处绘制折线圆点
        for (const s of lineList) {
          const v = s.data[Math.min(cursorIdx, s.data.length - 1)] ?? 0;
          const cy = yForVal(v);
          ctx.fillStyle = s.color;
          ctx.beginPath();
          ctx.arc(cx, cy, 4, 0, Math.PI * 2);
          ctx.fill();
          ctx.strokeStyle = '#07111e';
          ctx.lineWidth = 1.5;
          ctx.stroke();
        }
        ctx.restore();
      }

      updateReadout();
    }

    function pickCursor(clientX) {
      const rect = canvas.getBoundingClientRect();
      const padLeft = 54;
      const padRight = 16;
      const plotW = Math.max(1, rect.width - padLeft - padRight);
      const frac = clamp((clientX - rect.left - padLeft) / plotW, 0, 1);
      cursorIdx = Math.round(frac * Math.max(0, maxLen - 1));
      draw();
    }

    canvas.addEventListener('mousemove', (ev) => pickCursor(ev.clientX));
    canvas.addEventListener('mouseleave', () => { cursorIdx = -1; draw(); });
    canvas.addEventListener('touchstart', (ev) => {
      if (ev.touches && ev.touches[0]) pickCursor(ev.touches[0].clientX);
    }, { passive: true });
    canvas.addEventListener('touchmove', (ev) => {
      if (ev.touches && ev.touches[0]) pickCursor(ev.touches[0].clientX);
    }, { passive: true });

    if (typeof ResizeObserver !== 'undefined') {
      const ro = new ResizeObserver(() => draw());
      ro.observe(wrap);
    }
    requestAnimationFrame(draw);
    return card;
  }

  /** 可缩放拖拽 SVG 因果联动拓扑图（支持鼠标/触控平移、滚轮与按钮缩放、点选节点高亮因果链路）。 */
  function renderSynergyGraph(rawEdges, opts = {}) {
    const title = opts.title || '因果联动拓扑图';
    const card = h('div', { class: 'fz-viz-card' });
    card.appendChild(h('div', { class: 'fz-viz-head' },
      h('h3', { text: title }),
      h('span', { class: 'muted', text: '滚轮/按钮缩放 · 拖拽平移 · 点选节点看因果明细' })));

    const edges = (Array.isArray(rawEdges) ? rawEdges : []).filter((e) => e && (e.sourceName || e.sourceId) && (e.targetName || e.targetId));
    if (!edges.length) {
      card.appendChild(h('div', { class: 'loading-line', text: '本场战斗暂无显著卡牌联动边（synergyEdges）' }));
      return card;
    }

    // 汇总节点与边
    const nodeMap = new Map();
    const edgeList = [];
    for (const e of edges) {
      const sId = String(e.sourceId || e.sourceName);
      const tId = String(e.targetId || e.targetName);
      const sName = String(e.sourceName || e.sourceId);
      const tName = String(e.targetName || e.targetId);
      if (!nodeMap.has(sId)) nodeMap.set(sId, { id: sId, name: sName, outCount: 0, inCount: 0 });
      if (!nodeMap.has(tId)) nodeMap.set(tId, { id: tId, name: tName, outCount: 0, inCount: 0 });
      const cnt = Math.max(1, Number(e.count) || 1);
      nodeMap.get(sId).outCount += cnt;
      nodeMap.get(tId).inCount += cnt;
      edgeList.push({
        sourceId: sId,
        sourceName: sName,
        targetId: tId,
        targetName: tName,
        effectType: e.effectType || 'Trigger',
        count: cnt,
        value: Number(e.value) || 0,
        durationMs: Number(e.durationMs) || 0,
      });
    }

    const nodes = [...nodeMap.values()];
    const W = 680;
    const H = 360;
    const cx = W / 2;
    const cy = H / 2;
    const radiusX = Math.min(245, 95 + nodes.length * 16);
    const radiusY = Math.min(130, 62 + nodes.length * 9);
    nodes.forEach((n, idx) => {
      const angle = (idx / Math.max(1, nodes.length)) * Math.PI * 2 - Math.PI / 2;
      n.x = cx + Math.cos(angle) * radiusX;
      n.y = cy + Math.sin(angle) * radiusY;
      n.r = clamp(22 + Math.log2(n.outCount + n.inCount + 1) * 4, 22, 34);
    });

    const nodeById = new Map(nodes.map((n) => [n.id, n]));
    let scale = 1;
    let tx = 0;
    let ty = 0;
    let selectedId = null;

    const svg = svgEl('svg', { class: 'fz-topo-svg', viewBox: `0 0 ${W} ${H}` });
    const defs = svgEl('defs');
    const uniqueTypes = [...new Set(edgeList.map((e) => e.effectType))];
    for (const et of uniqueTypes) {
      const markerId = `arr-${et.replace(/[^A-Za-z0-9_-]/g, '_')}`;
      defs.appendChild(svgEl('marker', {
        id: markerId, viewBox: '0 0 10 10', refX: 9, refY: 5,
        markerWidth: 6, markerHeight: 6, orient: 'auto-start-reverse',
      }, svgEl('path', { d: 'M 0 1 L 10 5 L 0 9 z', fill: effectTypeColor(et) })));
    }
    svg.appendChild(defs);

    const vp = svgEl('g');
    const edgeGroup = svgEl('g');
    const nodeGroup = svgEl('g');
    vp.appendChild(edgeGroup);
    vp.appendChild(nodeGroup);
    svg.appendChild(vp);

    const detailBox = h('div', { class: 'fz-topo-detail', text: `共 ${nodes.length} 个联动节点、${edgeList.length} 条因果边。点击任意节点查看详细触发统计。` });

    const applyTransform = () => {
      vp.setAttribute('transform', `translate(${tx.toFixed(1)}, ${ty.toFixed(1)}) scale(${scale.toFixed(3)})`);
    };

    const renderDetail = () => {
      clear(detailBox);
      if (!selectedId || !nodeById.has(selectedId)) {
        detailBox.textContent = `共 ${nodes.length} 个联动节点、${edgeList.length} 条因果边。点击任意节点查看详细触发统计。`;
        return;
      }
      const nd = nodeById.get(selectedId);
      const outs = edgeList.filter((e) => e.sourceId === selectedId);
      const ins = edgeList.filter((e) => e.targetId === selectedId);
      detailBox.appendChild(h('div', null,
        h('b', { text: nd.name }),
        `（触发他人 ${outs.length} 条 · 被触发 ${ins.length} 条）`));
      if (outs.length) {
        detailBox.appendChild(h('div', null,
          h('span', { class: 'muted', text: '输出联动：' }),
          outs.map((e) => h('span', { class: 'fz-topo-edge-chip', style: { borderColor: effectTypeColor(e.effectType) } },
            `→ ${e.targetName} · ${effectTypeZh(e.effectType)} ×${e.count}`,
            e.durationMs > 0 ? ` (${fmtMs(e.durationMs)})` : (e.value > 0 ? ` (+${fmtNum(e.value)})` : '')))));
      }
      if (ins.length) {
        detailBox.appendChild(h('div', null,
          h('span', { class: 'muted', text: '接收联动：' }),
          ins.map((e) => h('span', { class: 'fz-topo-edge-chip', style: { borderColor: effectTypeColor(e.effectType) } },
            `← ${e.sourceName} · ${effectTypeZh(e.effectType)} ×${e.count}`,
            e.durationMs > 0 ? ` (${fmtMs(e.durationMs)})` : (e.value > 0 ? ` (+${fmtNum(e.value)})` : '')))));
      }
    };

    const redrawScene = () => {
      clear(edgeGroup);
      clear(nodeGroup);

      // 统计同对节点的多条边偏移，避免重叠
      const pairCount = new Map();
      for (const e of edgeList) {
        const pk = `${e.sourceId}=>${e.targetId}`;
        pairCount.set(pk, (pairCount.get(pk) || 0) + 1);
      }
      const pairIdx = new Map();

      for (const e of edgeList) {
        const a = nodeById.get(e.sourceId);
        const b = nodeById.get(e.targetId);
        if (!a || !b) continue;
        const related = !selectedId || e.sourceId === selectedId || e.targetId === selectedId;
        const color = effectTypeColor(e.effectType);
        const markerId = `arr-${e.effectType.replace(/[^A-Za-z0-9_-]/g, '_')}`;
        const pk = `${e.sourceId}=>${e.targetId}`;
        const idx = pairIdx.get(pk) || 0;
        pairIdx.set(pk, idx + 1);

        let dPath = '';
        let lx = 0;
        let ly = 0;
        if (a.id === b.id) {
          const loopR = a.r + 18 + idx * 10;
          dPath = `M ${a.x + a.r * 0.6} ${a.y - a.r * 0.7} C ${a.x + loopR} ${a.y - loopR * 1.4}, ${a.x - loopR} ${a.y - loopR * 1.4}, ${a.x - a.r * 0.6} ${a.y - a.r * 0.7}`;
          lx = a.x;
          ly = a.y - loopR * 1.1;
        } else {
          const dx = b.x - a.x;
          const dy = b.y - a.y;
          const dist = Math.hypot(dx, dy) || 1;
          const ux = dx / dist;
          const uy = dy / dist;
          const sx = a.x + ux * (a.r + 2);
          const sy = a.y + uy * (a.r + 2);
          const ex = b.x - ux * (b.r + 6);
          const ey = b.y - uy * (b.r + 6);
          const curveBias = (idx - ((pairCount.get(pk) || 1) - 1) / 2) * 26 + 18;
          const mx = (sx + ex) / 2 - uy * curveBias;
          const my = (sy + ey) / 2 + ux * curveBias;
          dPath = `M ${sx.toFixed(1)} ${sy.toFixed(1)} Q ${mx.toFixed(1)} ${my.toFixed(1)} ${ex.toFixed(1)} ${ey.toFixed(1)}`;
          lx = (sx + 2 * mx + ex) / 4;
          ly = (sy + 2 * my + ey) / 4;
        }

        const sw = clamp(1.4 + Math.log2(e.count + 1) * 0.9, 1.4, 4.4);
        edgeGroup.appendChild(svgEl('path', {
          d: dPath,
          fill: 'none',
          stroke: color,
          'stroke-width': sw.toFixed(1),
          'stroke-opacity': related ? '0.88' : '0.18',
          'marker-end': `url(#${markerId})`,
        }));
        if (related) {
          edgeGroup.appendChild(svgEl('text', {
            x: lx.toFixed(1),
            y: (ly - 3).toFixed(1),
            fill: color,
            'font-size': '10',
            'font-weight': '700',
            'text-anchor': 'middle',
            text: `${effectTypeZh(e.effectType)}×${e.count}`,
          }));
        }
      }

      for (const n of nodes) {
        const isSel = selectedId === n.id;
        const isConnected = !selectedId || isSel || edgeList.some((e) => (e.sourceId === selectedId && e.targetId === n.id) || (e.targetId === selectedId && e.sourceId === n.id));
        const g = svgEl('g', { style: 'cursor:pointer;', opacity: isConnected ? '1' : '0.32' });
        const fill = n.outCount >= n.inCount ? '#183254' : '#1b2b47';
        const stroke = isSel ? '#f4d38a' : (n.outCount > n.inCount ? '#38d399' : '#5bb8ff');
        g.appendChild(svgEl('circle', {
          cx: n.x.toFixed(1), cy: n.y.toFixed(1), r: n.r.toFixed(1),
          fill, stroke, 'stroke-width': isSel ? '3' : '2',
        }));
        const shortName = n.name.length > 6 ? `${n.name.slice(0, 6)}…` : n.name;
        g.appendChild(svgEl('text', {
          x: n.x.toFixed(1), y: (n.y + 3).toFixed(1),
          fill: '#eef4fb', 'font-size': '10.5', 'font-weight': '700', 'text-anchor': 'middle',
          text: shortName,
        }));
        g.appendChild(svgEl('title', { text: `${n.name}\n触发输出：${n.outCount} 次\n被触发：${n.inCount} 次` }));
        g.addEventListener('click', (ev) => {
          ev.stopPropagation();
          selectedId = selectedId === n.id ? null : n.id;
          redrawScene();
          renderDetail();
        });
        nodeGroup.appendChild(g);
      }
      applyTransform();
    };

    // 平移与缩放交互（仅绑在 svg 自身，零全局监听器泄漏，同时支持鼠标与触控）
    let activePointerId = null;
    let dragging = false;
    let lastX = 0;
    let lastY = 0;
    let pinchDist = 0;
    const zoomBy = (factor) => {
      const next = clamp(scale * factor, 0.45, 2.8);
      const ratio = next / scale;
      tx = cx - (cx - tx) * ratio;
      ty = cy - (cy - ty) * ratio;
      scale = next;
      applyTransform();
    };
    const resetView = () => { scale = 1; tx = 0; ty = 0; selectedId = null; redrawScene(); renderDetail(); };

    svg.addEventListener('click', () => { if (selectedId) { selectedId = null; redrawScene(); renderDetail(); } });
    svg.addEventListener('wheel', (ev) => {
      ev.preventDefault();
      zoomBy(ev.deltaY < 0 ? 1.14 : 0.88);
    }, { passive: false });
    svg.addEventListener('pointerdown', (ev) => {
      if (ev.pointerType === 'touch') return; // 触控走下方双指/单指专用分支以支持 pinch 缩放
      activePointerId = ev.pointerId;
      dragging = true;
      lastX = ev.clientX;
      lastY = ev.clientY;
      svg.classList.add('panning');
      try { svg.setPointerCapture(ev.pointerId); } catch { /* ignore */ }
    });
    svg.addEventListener('pointermove', (ev) => {
      if (!dragging || ev.pointerId !== activePointerId) return;
      const rect = svg.getBoundingClientRect();
      const k = W / Math.max(1, rect.width);
      tx += (ev.clientX - lastX) * k;
      ty += (ev.clientY - lastY) * k;
      lastX = ev.clientX;
      lastY = ev.clientY;
      applyTransform();
    });
    const endPointer = (ev) => {
      if (ev.pointerId !== activePointerId) return;
      dragging = false;
      activePointerId = null;
      svg.classList.remove('panning');
    };
    svg.addEventListener('pointerup', endPointer);
    svg.addEventListener('pointercancel', endPointer);
    svg.addEventListener('touchstart', (ev) => {
      if (ev.touches.length === 1) {
        dragging = true;
        lastX = ev.touches[0].clientX;
        lastY = ev.touches[0].clientY;
      } else if (ev.touches.length === 2) {
        dragging = false;
        pinchDist = Math.hypot(ev.touches[0].clientX - ev.touches[1].clientX, ev.touches[0].clientY - ev.touches[1].clientY);
      }
    }, { passive: true });
    svg.addEventListener('touchmove', (ev) => {
      if (ev.touches.length === 1 && dragging) {
        ev.preventDefault();
        const rect = svg.getBoundingClientRect();
        const k = W / Math.max(1, rect.width);
        tx += (ev.touches[0].clientX - lastX) * k;
        ty += (ev.touches[0].clientY - lastY) * k;
        lastX = ev.touches[0].clientX;
        lastY = ev.touches[0].clientY;
        applyTransform();
      } else if (ev.touches.length === 2 && pinchDist > 0) {
        ev.preventDefault();
        const nextDist = Math.hypot(ev.touches[0].clientX - ev.touches[1].clientX, ev.touches[0].clientY - ev.touches[1].clientY);
        zoomBy(clamp(nextDist / pinchDist, 0.8, 1.25));
        pinchDist = nextDist;
      }
    }, { passive: false });
    svg.addEventListener('touchend', () => { dragging = false; pinchDist = 0; });

    const controls = h('div', { class: 'fz-topo-controls' },
      h('button', { type: 'button', class: 'btn btn-subtle btn-xs', onclick: () => zoomBy(1.2), title: '放大' }, '+'),
      h('button', { type: 'button', class: 'btn btn-subtle btn-xs', onclick: () => zoomBy(0.82), title: '缩小' }, '−'),
      h('button', { type: 'button', class: 'btn btn-subtle btn-xs', onclick: resetView, title: '重置视角' }, '重置'));

    const wrap = h('div', { class: 'fz-topo-wrap' },
      svg,
      controls,
      h('span', { class: 'fz-topo-hint', text: '绿圈偏输出联动 · 蓝圈偏接收联动' }));

    redrawScene();
    card.appendChild(wrap);
    card.appendChild(detailBox);
    return card;
  }

  /** 单卡贡献排行条形图 */
  function renderCardStats(rawCards, opts = {}) {
    const title = opts.title || '单卡贡献统计';
    const card = h('div', { class: 'fz-viz-card' });
    card.appendChild(h('div', { class: 'fz-viz-head' }, h('h3', { text: title })));

    const list = (Array.isArray(rawCards) ? rawCards : []).slice()
      .sort((a, b) => ((Number(b.damage) || 0) + (Number(b.defense) || 0)) - ((Number(a.damage) || 0) + (Number(a.defense) || 0)));

    if (!list.length) {
      card.appendChild(h('div', { class: 'loading-line', text: '暂无单卡贡献统计' }));
      return card;
    }

    const maxDmg = Math.max(1, ...list.map((c) => Number(c.damage) || 0));
    const maxDef = Math.max(1, ...list.map((c) => Number(c.defense) || 0));
    const rows = h('div', { class: 'fz-card-stats-list' });

    for (const c of list) {
      const dmg = Math.max(0, Number(c.damage) || 0);
      const def = Math.max(0, Number(c.defense) || 0);
      const dmgPct = clamp((dmg / maxDmg) * 100, 0, 100);
      const defPct = clamp((def / maxDef) * 100, 0, 100);
      rows.appendChild(h('div', { class: 'fz-stat-row' },
        h('div', { class: 'fz-stat-top' },
          h('span', { class: 'fz-stat-name' },
            c.isSkill ? h('span', { class: 'badge badge-blue', text: '技能' }) : null,
            resolveCardName(c)),
          h('span', { class: 'fz-stat-nums' },
            h('span', { class: 'fz-stat-dmg', text: `伤 ${fmtNum(dmg)}` }),
            h('span', { class: 'fz-stat-def', text: `防 ${fmtNum(def)}` }),
            c.castCount !== undefined ? h('span', { class: 'fz-stat-meta', text: `触发 ${c.castCount} 次` }) : null,
            c.firstCastMs > 0 ? h('span', { class: 'fz-stat-meta', text: `首触 ${fmtMs(c.firstCastMs)}` }) : null)),
        h('div', { class: 'fz-stat-bars' },
          h('div', { class: 'fz-bar-track', title: `伤害 ${fmtNum(dmg)}` }, h('div', { class: 'fz-bar-fill-dmg', style: { width: `${dmgPct.toFixed(1)}%` } })),
          h('div', { class: 'fz-bar-track', title: `防御 ${fmtNum(def)}` }, h('div', { class: 'fz-bar-fill-def', style: { width: `${defPct.toFixed(1)}%` } }))),
        c.tooltipSummary ? h('div', { class: 'muted', style: { fontSize: '11.5px' }, text: c.tooltipSummary }) : null));
    }

    card.appendChild(rows);
    return card;
  }

  window.BazaarViz = {
    fmtNum,
    fmtMs,
    fmtWinRate,
    winRateClass,
    effectTypeZh,
    effectTypeColor,
    sizeToWidth,
    widthToSize,
    resolveCardName,
    resolveSocketEffectVisual,
    normalizeBoardSpec,
    toApiBoardSpec,
    renderReadonlyBoard,
    renderCombatChart,
    renderSynergyGraph,
    renderCardStats,
  };

  // ════════════════ 模块 2：⚔ 竞技场（arena.js） ════════════════
  const MAX_OPPONENTS = 10;
  const arenaState = {
    initialized: false,
    loadingSources: false,
    sources: { activeRun: null, historyRuns: [], lineups: [] },
    activeQueue: null,
    sideA: null,
    opponents: [],
    expandedOppIdx: -1,
    simulations: 100,
    simLoading: false,
    launchLoading: false,
    simResult: null,
    selectedRoundIdx: 0,
    chartMode: 'all', // all | damage | defense
    dragOppIdx: -1,
  };

  function getContainer() { return document.getElementById('mod-arena'); }

  function resetArenaState() {
    arenaState.sources = { activeRun: null, historyRuns: [], lineups: [] };
    arenaState.activeQueue = null;
    arenaState.sideA = null;
    arenaState.opponents = [];
    arenaState.expandedOppIdx = -1;
    arenaState.simResult = null;
    arenaState.selectedRoundIdx = 0;
    arenaState.simLoading = false;
    arenaState.launchLoading = false;
    renderArena();
  }

  async function refreshSources(silent = false) {
    arenaState.loadingSources = true;
    if (!silent) renderArena();
    try {
      const [src, active] = await Promise.all([
        apiRoot('/api/arena/sources').catch(() => ({ activeRun: null, historyRuns: [], lineups: [] })),
        apiRoot('/api/arena/active').catch(() => null),
      ]);
      arenaState.sources = {
        activeRun: src && src.activeRun ? src.activeRun : null,
        historyRuns: Array.isArray(src && src.historyRuns) ? src.historyRuns : [],
        lineups: Array.isArray(src && src.lineups) ? src.lineups : [],
      };
      arenaState.activeQueue = normalizeActiveQueue(active);

      // 首次进入若我方为空且有当前活跃局，贴心自动预填我方阵容
      if (!arenaState.sideA && arenaState.sources.activeRun) {
        const autoBoard = extractSourceBoard(arenaState.sources.activeRun, '当前活跃局');
        if (autoBoard) arenaState.sideA = autoBoard;
      }
      // 预热卡牌中文资料
      const allBoards = [arenaState.sideA, ...arenaState.opponents].filter(Boolean);
      if (allBoards.length) ensureCards(allBoards).catch(() => {});
    } catch (e) {
      if (!silent) showError(e, '读取竞技场阵容来源失败');
    } finally {
      arenaState.loadingSources = false;
      renderArena();
    }
  }

  function normalizeActiveQueue(raw) {
    if (!raw || typeof raw !== 'object') return null;
    const isActive = raw.active === true || raw.hasActive === true || !!raw.arenaSid || (Number(raw.totalRounds) > 0 && raw.active !== false);
    if (!isActive) return null;
    return {
      arenaSid: raw.arenaSid || '',
      totalRounds: Number(raw.totalRounds) || 0,
      currentRound: Number(raw.currentRound ?? (Number(raw.roundIndex || 0) + 1)) || 1,
      hero: raw.hero || '',
      preservedActiveRunId: raw.preservedActiveRunId || null,
      message: raw.message || '',
      expiresAtUtc: raw.expiresAtUtc || null,
    };
  }

  function extractSourceBoard(entry, fallbackLabel) {
    if (!entry) return null;
    const base = entry.board || entry;
    return normalizeBoardSpec(base, {
      name: entry.name || entry.label || base.name || fallbackLabel,
      hero: entry.hero || base.hero,
      day: entry.day || base.day,
      level: entry.level || base.level,
      healthMax: entry.healthMax || base.healthMax,
      shareCode: entry.shareCode || base.shareCode,
    });
  }

  /** 将来自编排台 / 复盘书 / 外部的阵容装入左栏我方或右栏敌方队列。 */
  function receiveBoard(boardLike, role = 'opponent', meta = {}) {
    const spec = normalizeBoardSpec(boardLike, meta);
    if (!spec) return;
    if (role === 'sideA') {
      arenaState.sideA = spec;
      toast(`已将「${spec.name}」设为竞技场我方阵容`);
    } else {
      if (arenaState.opponents.length >= MAX_OPPONENTS) {
        toast(`对手连播队列最多 ${MAX_OPPONENTS} 场，请先删除不需要的对手`, 'warn');
      } else {
        arenaState.opponents.push(spec);
        toast(`已将「${spec.name}」加入竞技场对手队列（第 ${arenaState.opponents.length} 场）`);
      }
    }
    ensureCards([spec]).then(() => renderArena()).catch(() => {});
    renderArena();
  }

  /** 打开历史局 / 编排方案来源选择弹窗（极简一步点选，不嵌套复杂表单）。 */
  function openSourcePickerModal(kind, role) {
    const isSideA = role === 'sideA';
    const title = `${kind === 'history' ? '从历史对局某天选择' : '从编排台方案选择'} · ${isSideA ? '设为我方' : '加入对手队列'}`;
    const listEl = h('div', { class: 'pick-list' });

    if (kind === 'history') {
      const runs = arenaState.sources.historyRuns || [];
      if (!runs.length) {
        listEl.appendChild(h('div', { class: 'loading-line', text: '暂无可导入的历史对局快照，打完任意对局后会自动收录到这里。' }));
      }
      for (const r of runs) {
        const dayEntries = Array.isArray(r.days)
          ? r.days
          : (r.board || r.shareCode ? [r] : []);
        const runTitle = `${heroName(r.hero || (r.board && r.board.hero))} · ${arenaPlayModeZh(r.playMode)}${r.savedAt ? ` · ${fmtTime(r.savedAt)}` : ''}`;
        if (!dayEntries.length) continue;

        if (dayEntries.length === 1 && !Array.isArray(r.days)) {
          const board = extractSourceBoard(r, runTitle);
          listEl.appendChild(renderSourcePickRow(board, runTitle, isSideA, () => modal.close()));
        } else {
          const group = h('div', { class: 'quest-group' },
            h('div', { class: 'quest-group-head' },
              h('span', { class: 'quest-group-title', text: runTitle }),
              h('span', { class: 'muted', text: `${dayEntries.length} 天可选` })));
          const chipWrap = h('div', { class: 'btn-row', style: { marginTop: '4px' } });
          for (const d of dayEntries) {
            const label = d.label || `第 ${d.day || '?'} 天${d.opponentName ? ` (${d.opponentName})` : ''}`;
            const board = extractSourceBoard(d, `${heroName(d.hero || r.hero)} · 第${d.day || 1}天`);
            chipWrap.appendChild(h('button', {
              type: 'button',
              class: 'btn btn-outline btn-xs',
              onclick: () => {
                if (!board) return;
                receiveBoard(board, role);
                modal.close();
              },
            }, `${label} · ❤${fmtNum(board ? board.healthMax : 0)}`));
          }
          group.appendChild(chipWrap);
          listEl.appendChild(group);
        }
      }
    } else {
      const lineups = arenaState.sources.lineups || [];
      const fallbackLineups = plannerState.lineups || [];
      if (!lineups.length && !fallbackLineups.length) {
        listEl.appendChild(h('div', { class: 'loading-line', text: '还没有编排方案。去「编排台」新建或从对局生成一个方案吧。' }));
      }
      if (lineups.length) {
        for (const l of lineups) {
          const entries = Array.isArray(l.days)
            ? l.days
            : (l.days && typeof l.days === 'object'
              ? Object.entries(l.days).map(([dk, dv]) => Object.assign({ day: Number(dk) }, dv))
              : (l.board || l.shareCode ? [l] : []));
          const group = h('div', { class: 'quest-group' },
            h('div', { class: 'quest-group-head' },
              h('span', { class: 'quest-group-title', text: l.name || '未命名方案' }),
              h('span', { class: 'muted', text: `${entries.length} 天` })));
          const chipWrap = h('div', { class: 'btn-row', style: { marginTop: '4px' } });
          for (const d of entries) {
            const dayNum = d.day || (d.board && d.board.day) || 1;
            const board = extractSourceBoard(d, `${l.name || '方案'} · 第${dayNum}天`);
            chipWrap.appendChild(h('button', {
              type: 'button',
              class: 'btn btn-outline btn-xs',
              onclick: () => {
                if (!board) return;
                receiveBoard(board, role);
                modal.close();
              },
            }, `第${dayNum}天 · ${heroName(board.hero)} (${board.items.length}件)`));
          }
          group.appendChild(chipWrap);
          listEl.appendChild(group);
        }
      } else {
        // 兜底：若 /api/arena/sources 未展开，直接走现有 /api/planner/lineups/{id}
        for (const l of fallbackLineups) {
          listEl.appendChild(h('div', { class: 'pick-row' },
            h('div', { class: 'pr-main' },
              h('div', { class: 'pr-name', text: l.name || '未命名方案' }),
              h('div', { class: 'pr-sub', text: `${(l.dayNumbers || []).length} 天有对手` })),
            h('button', {
              type: 'button',
              class: 'btn btn-gold btn-sm',
              onclick: async () => {
                try {
                  const full = await apiPlanner(`lineups/${encodeURIComponent(l.lineupId)}`);
                  const daysObj = (full.lineup && full.lineup.days) || {};
                  const keys = Object.keys(daysObj).map(Number).sort((a, b) => a - b);
                  if (!keys.length) { toast('该方案里没有已安排的天数', 'warn'); return; }
                  const first = daysObj[keys[0]];
                  receiveBoard(first, role, { name: `${l.name} · 第${keys[0]}天` });
                  modal.close();
                } catch (e) { showError(e, '读取方案失败'); }
              },
            }, isSideA ? '选用首天' : '加入首天')));
        }
      }
    }

    const modal = openModal({
      title,
      size: 'wide',
      body: [listEl],
      footer: [{ label: '关闭', kind: 'btn-subtle' }],
    });
  }

  function renderSourcePickRow(board, subtitle, isSideA, onDone) {
    return h('div', { class: 'pick-row' },
      h('div', { class: 'pr-main' },
        h('div', { class: 'pr-name', text: board ? board.name : subtitle }),
        h('div', { class: 'pr-sub', text: board ? `${heroName(board.hero)} · 第${board.day}天 · ❤${fmtNum(board.healthMax)} · ${board.items.length}件物品` : subtitle })),
      h('button', {
        type: 'button',
        class: 'btn btn-gold btn-sm',
        onclick: () => {
          if (board) receiveBoard(board, isSideA ? 'sideA' : 'opponent');
          if (onDone) onDone();
        },
      }, isSideA ? '设为我方' : '+ 加入对手'));
  }

  /** 粘贴 BZR1 分享码弹窗：极简粘贴即可导入为我方或敌方阵容。 */
  function openShareCodeModal(role) {
    const isSideA = role === 'sideA';
    const ta = h('textarea', {
      rows: 4,
      spellcheck: 'false',
      placeholder: '粘贴复盘书或好友发来的 BZR1:... 分享码（也支持整段分享文本，自动提取）',
    });
    const nameIn = h('input', { type: 'text', placeholder: '可选：给这个阵容起个名牌（留空自动命名）', maxlength: 32 });
    const status = h('div', { class: 'muted', style: { marginTop: '6px' }, text: '支持直接贴入 BZR1 长码，提交时服务端自动解析全部物品、附魔与技能。' });

    const modal = openModal({
      title: isSideA ? '📋 粘贴 BZR1 分享码 · 设为我方' : '📋 粘贴 BZR1 分享码 · 加入对手队列',
      body: [
        h('label', { class: 'field' }, h('span', { text: '分享码（BZR1:...）' }), ta),
        h('label', { class: 'field', style: { marginTop: '10px' } }, h('span', { text: '自定义名称（可选）' }), nameIn),
        status,
      ],
      footer: [
        { label: '取消', kind: 'btn-subtle' },
        {
          label: isSideA ? '导入为我方' : '加入对手队列',
          kind: 'btn-gold',
          onClick: async () => {
            const raw = ta.value.trim();
            if (!raw) { toast('请先粘贴分享码', 'warn'); return false; }
            const extracted = extractShareCodeFromText(raw) || raw;
            if (!/^BZR1:/i.test(extracted) && !/^BZ-[A-Z0-9]{4}-[A-Z0-9]{4}$/i.test(extracted)) {
              toast('未识别到 BZR1: 分享码，请检查粘贴内容', 'warn');
              return false;
            }
            const spec = normalizeBoardSpec({
              name: nameIn.value.trim() || `分享码阵容 (${extracted.slice(0, 12)}…)`,
              hero: 'Vanessa',
              day: 10,
              level: 11,
              healthMax: 2000,
              shareCode: extracted,
              items: [],
              skills: [],
              socketEffects: [],
            });
            // 顺带尝试走现有 blueprints/preview 补齐标题与英雄（不阻塞 BZR1 单板码）
            try {
              const pv = await apiPlanner('blueprints/preview', { method: 'POST', json: { code: extracted } });
              if (pv && pv.hero) spec.hero = pv.hero;
              if (pv && pv.title && !nameIn.value.trim()) spec.name = pv.title;
            } catch { /* 纯单板 BZR1 码直接由 /api/arena/* 服务端解析 */ }
            receiveBoard(spec, role);
            modal.close();
            return true;
          },
        },
      ],
    });
    setTimeout(() => ta.focus(), 30);
  }

  /** 执行 100 场（或选定场次）服务端速算：POST /api/arena/simulate */
  async function runSimulation() {
    if (!arenaState.sideA) { toast('请先在第 1 步选定我方阵容', 'warn'); return; }
    if (!arenaState.opponents.length) { toast('请先在第 2 步添加至少 1 个敌方对手', 'warn'); return; }

    arenaState.simLoading = true;
    renderArena();
    try {
      const payload = {
        sideA: toApiBoardSpec(arenaState.sideA),
        opponents: arenaState.opponents.slice(0, MAX_OPPONENTS).map(toApiBoardSpec),
        simulations: arenaState.simulations,
      };
      const res = await apiRoot('/api/arena/simulate', { method: 'POST', json: payload });
      arenaState.simResult = res;
      arenaState.selectedRoundIdx = 0;
      toast(`⚡ 速算完成！总胜率 ${fmtWinRate(res.overallWinRate)}`);
    } catch (e) {
      showError(e, '竞技场速算失败');
    } finally {
      arenaState.simLoading = false;
      renderArena();
      const resBox = document.getElementById('arenaSimResult');
      if (resBox && arenaState.simResult) {
        resBox.scrollIntoView({ behavior: 'smooth', block: 'nearest' });
      }
    }
  }

  function hasNativeArena3D() {
    return !!(window.BazaarNative && typeof window.BazaarNative.launchArena3D === 'function');
  }

  function triggerNativeArena3D(hero) {
    if (!hasNativeArena3D()) return false;
    try {
      const raw = window.BazaarNative.launchArena3D(String(hero || ''));
      let ok = raw !== false;
      let errMsg = '';
      if (typeof raw === 'string' && raw.trim().startsWith('{')) {
        try {
          const parsed = JSON.parse(raw);
          if (parsed && parsed.ok === false) {
            ok = false;
            errMsg = parsed.error || '';
          }
        } catch { /* 非 JSON 返回值视为已受理 */ }
      }
      if (!ok) {
        toast(errMsg || '已装载 3D 队列，请收起浮窗在主大厅点开始/继续开打', 'warn', 5000);
        return false;
      }
      return true;
    } catch (e) {
      showError(e, '触发原生 3D 进场失败，请收起浮窗手动回游戏点击开始/继续');
      return false;
    }
  }

  /** 装载 3D 原生真打队列：POST /api/arena/launch-3d */
  async function launch3D() {
    if (!arenaState.sideA) { toast('请先在第 1 步选定我方阵容', 'warn'); return; }
    if (!arenaState.opponents.length) { toast('请先在第 2 步添加至少 1 个敌方对手', 'warn'); return; }

    arenaState.launchLoading = true;
    renderArena();
    try {
      const payload = {
        sideA: toApiBoardSpec(arenaState.sideA),
        opponents: arenaState.opponents.slice(0, MAX_OPPONENTS).map(toApiBoardSpec),
      };
      const res = await apiRoot('/api/arena/launch-3d', { method: 'POST', json: payload });
      const total = Number(res.totalRounds) || arenaState.opponents.length;
      arenaState.activeQueue = {
        arenaSid: res.arenaSid || '',
        totalRounds: total,
        currentRound: 1,
        hero: res.hero || arenaState.sideA.hero,
        preservedActiveRunId: res.preservedActiveRunId || null,
        message: res.message || `已装载 ${total} 场 3D 连播队列，切回游戏点击开始/继续即开打，原普通存档 100% 完好保留`,
      };
      toast(`⚔ 已装载 ${total} 场原生 3D 连播队列`, 'ok', 6000);
      const modalFooter = hasNativeArena3D()
        ? [
          { label: '留在当前页', kind: 'btn-subtle' },
          {
            label: '⚔ 收起浮窗并直进 3D 开打',
            kind: 'btn-gold',
            onClick: () => { triggerNativeArena3D(arenaState.activeQueue && arenaState.activeQueue.hero); },
          },
        ]
        : [
          { label: '知道了，去游戏开打', kind: 'btn-gold' },
        ];
      openModal({
        title: '⚔ 3D 竞技场队列已就绪',
        size: 'narrow',
        body: [
          h('div', { class: 'ok-box', text: `已装载 ${total} 场 3D 连播队列，切回游戏点击开始/继续即开打，原普通存档 100% 完好保留。` }),
          res.message ? h('p', { class: 'muted', text: res.message }) : null,
          h('p', { class: 'muted', text: 'PC 与安卓原生客户端均支持：打完本轮点继续即可无缝连播下一位对手，全部打完或中途放弃后自动回到原有普通/排位进度。' }),
          res.preservedActiveRunId
            ? h('div', { class: 'hint-box', text: `🔒 已安全冻结保护你当前的普通对局存档（Run ID: ${res.preservedActiveRunId}），绝不顶档。` })
            : null,
        ].filter(Boolean),
        footer: modalFooter,
      });
    } catch (e) {
      showError(e, '装载 3D 竞技场失败');
    } finally {
      arenaState.launchLoading = false;
      renderArena();
    }
  }

  /** 放弃活跃的 3D 竞技场队列：DELETE /api/arena/active */
  async function abandonActiveQueue() {
    const ok = await confirmDialog(
      '放弃竞技场 3D 队列',
      '确定清除当前已装载的 3D 连播队列吗？放心，你的普通/排位对局存档 100% 完好不受任何影响。',
      '放弃队列',
      'btn-danger',
    );
    if (!ok) return;
    try {
      await apiRoot('/api/arena/active', { method: 'DELETE' });
      arenaState.activeQueue = null;
      toast('已放弃竞技场 3D 队列，普通存档完好无损');
      renderArena();
    } catch (e) {
      showError(e, '放弃竞技场队列失败');
    }
  }

  function moveOpponent(idx, delta) {
    const target = idx + delta;
    if (target < 0 || target >= arenaState.opponents.length) return;
    const arr = arenaState.opponents;
    const tmp = arr[idx];
    arr[idx] = arr[target];
    arr[target] = tmp;
    if (arenaState.expandedOppIdx === idx) arenaState.expandedOppIdx = target;
    else if (arenaState.expandedOppIdx === target) arenaState.expandedOppIdx = idx;
    renderArena();
  }

  function renderArena() {
    const root = getContainer();
    if (!root) return;
    clear(root);

    const main = h('div', { class: 'fusion-main' });

    // 顶栏标题与刷新
    main.appendChild(h('div', { class: 'fusion-head-bar' },
      h('div', { class: 'fusion-head-title' },
        h('h2', { text: '⚔ 巴扎竞技场' }),
        h('span', { class: 'muted', text: '极简三步：选我方 → 加对手队列 → 秒算胜率曲线或进游戏 3D 真打' })),
      h('div', { class: 'fusion-head-actions' },
        h('button', {
          type: 'button', class: 'btn btn-subtle btn-sm', disabled: arenaState.loadingSources,
          onclick: () => refreshSources(false),
        }, arenaState.loadingSources ? '刷新中…' : '↻ 同步来源与队列'))));

    // 三步极简指示条
    main.appendChild(h('div', { class: 'arena-steps' },
      h('div', { class: 'arena-step-pill' }, h('span', { class: 'arena-step-num', text: '1' }), h('span', null, h('b', { text: '选我方阵容' }), '：活跃局 / 历史局 / 方案 / BZR1')),
      h('div', { class: 'arena-step-pill' }, h('span', { class: 'arena-step-num', text: '2' }), h('span', null, h('b', { text: '组对手队列' }), '：1v1 或 1~10 场车轮连播')),
      h('div', { class: 'arena-step-pill' }, h('span', { class: 'arena-step-num', text: '3' }), h('span', null, h('b', { text: '开打 / 速算' }), '：100 场秒算曲线，或进游戏 3D 真打'))));

    // 活跃 3D 队列醒目提示条
    if (arenaState.activeQueue) {
      const q = arenaState.activeQueue;
      main.appendChild(h('div', { class: 'arena-active-banner' },
        h('div', null,
          h('strong', { text: `⚔ 已装载 ${q.totalRounds || '?'} 场 3D 连播队列` }),
          h('div', { style: { fontSize: '12.5px', marginTop: '2px' }, text: `切回游戏点击开始/继续即开打，原普通存档 100% 完好保留${q.hero ? ` · 我方英雄：${heroName(q.hero)}` : ''}${q.preservedActiveRunId ? ' · 普通存档已保护' : ''}` })),
        h('div', { class: 'arena-active-actions' },
          hasNativeArena3D()
            ? h('button', { type: 'button', class: 'btn btn-gold btn-sm', onclick: () => triggerNativeArena3D(q.hero) }, '⚔ 收起浮窗进 3D')
            : null,
          h('button', { type: 'button', class: 'btn btn-danger btn-sm', onclick: abandonActiveQueue }, '放弃竞技场队列'))));
    }

    // 左右双栏
    const grid = h('div', { class: 'arena-grid' });

    // ── 左栏：我方阵容 ──
    const leftPanel = h('section', { class: 'card-panel' });
    leftPanel.appendChild(h('div', { class: 'panel-header compact' },
      h('h2', null, '① 我方阵容', arenaState.sideA ? h('span', { class: 'count-tag', style: { marginLeft: '6px' }, text: heroName(arenaState.sideA.hero) }) : null),
      arenaState.sideA ? h('button', {
        type: 'button', class: 'btn btn-subtle btn-xs',
        onclick: () => { arenaState.sideA = null; renderArena(); },
      }, '清空') : null));

    leftPanel.appendChild(h('div', { class: 'arena-source-bar' },
      h('button', {
        type: 'button',
        class: `btn btn-sm ${arenaState.sources.activeRun ? 'btn-gold' : 'btn-subtle'}`,
        disabled: !arenaState.sources.activeRun,
        title: arenaState.sources.activeRun ? '一键导入当前进行中对局的棋盘' : '当前没有进行中的对局',
        onclick: () => {
          const b = extractSourceBoard(arenaState.sources.activeRun, '当前活跃局');
          if (b) receiveBoard(b, 'sideA');
        },
      }, '🎮 当前活跃局'),
      h('button', { type: 'button', class: 'btn btn-outline btn-sm', onclick: () => openSourcePickerModal('history', 'sideA') }, '📚 历史对局'),
      h('button', { type: 'button', class: 'btn btn-outline btn-sm', onclick: () => openSourcePickerModal('lineup', 'sideA') }, '🗓 编排方案'),
      h('button', { type: 'button', class: 'btn btn-subtle btn-sm', onclick: () => openShareCodeModal('sideA') }, '📋 粘贴 BZR1')));

    if (!arenaState.sideA) {
      leftPanel.appendChild(h('div', { class: 'empty-state', style: { padding: '26px 12px' } },
        h('div', { class: 'es-icon', text: '🛡' }),
        h('h3', { text: '还没选定我方阵容' }),
        h('p', { class: 'muted', text: '点上方任一快捷来源载入，也可以在「编排台」或「复盘书」里一键送入我方。' })));
    } else {
      const a = arenaState.sideA;
      const nameIn = h('input', { type: 'text', value: a.name, maxlength: 36 });
      nameIn.addEventListener('input', () => { a.name = nameIn.value; });
      const hpIn = h('input', { type: 'number', min: 1, max: 1000000, value: a.healthMax });
      hpIn.addEventListener('change', () => { a.healthMax = clamp(parseInt(hpIn.value, 10) || a.healthMax, 1, 1000000); renderArena(); });
      const dayIn = h('input', { type: 'number', min: 1, max: 99, value: a.day });
      dayIn.addEventListener('change', () => { a.day = clamp(parseInt(dayIn.value, 10) || a.day, 1, 99); renderArena(); });
      const lvlIn = h('input', { type: 'number', min: 1, max: 99, value: a.level });
      lvlIn.addEventListener('change', () => { a.level = clamp(parseInt(lvlIn.value, 10) || a.level, 1, 99); renderArena(); });

      leftPanel.appendChild(h('div', { class: 'arena-board-edit-row' },
        h('label', { class: 'field' }, h('span', { text: '阵容名牌' }), nameIn),
        h('label', { class: 'field' }, h('span', { text: '英雄血量' }), hpIn),
        h('label', { class: 'field' }, h('span', { text: '天数' }), dayIn),
        h('label', { class: 'field' }, h('span', { text: '等级' }), lvlIn)));

      leftPanel.appendChild(renderReadonlyBoard(a, { showMeta: true }));

      if (a.shareCode) {
        leftPanel.appendChild(h('div', { class: 'btn-row' },
          h('button', { type: 'button', class: 'btn btn-subtle btn-xs', onclick: () => copyText(a.shareCode, '我方 BZR1 分享码已复制') }, '📋 复制我方 BZR1')));
      }
    }
    grid.appendChild(leftPanel);

    // ── 右栏：敌方连播队列（1~10 场） ──
    const rightPanel = h('section', { class: 'card-panel' });
    rightPanel.appendChild(h('div', { class: 'panel-header compact' },
      h('h2', null, '② 敌方对手队列 ', h('span', { class: 'count-tag', text: `${arenaState.opponents.length}/${MAX_OPPONENTS}` })),
      arenaState.opponents.length ? h('button', {
        type: 'button', class: 'btn btn-subtle btn-xs',
        onclick: () => { arenaState.opponents = []; arenaState.expandedOppIdx = -1; renderArena(); },
      }, '清空队列') : null));

    const canAddMore = arenaState.opponents.length < MAX_OPPONENTS;
    rightPanel.appendChild(h('div', { class: 'arena-source-bar' },
      h('button', { type: 'button', class: 'btn btn-outline btn-sm', disabled: !canAddMore, onclick: () => openSourcePickerModal('history', 'opponent') }, '+ 📚 历史局'),
      h('button', { type: 'button', class: 'btn btn-outline btn-sm', disabled: !canAddMore, onclick: () => openSourcePickerModal('lineup', 'opponent') }, '+ 🗓 编排方案'),
      h('button', { type: 'button', class: 'btn btn-subtle btn-sm', disabled: !canAddMore, onclick: () => openShareCodeModal('opponent') }, '+ 📋 BZR1'),
      h('button', {
        type: 'button', class: 'btn btn-subtle btn-sm',
        disabled: !canAddMore || !arenaState.sideA,
        title: '把左侧我方阵容复制一份加入对手队列，做镜像内战测试',
        onclick: () => { if (arenaState.sideA) receiveBoard(arenaState.sideA, 'opponent', { name: `${arenaState.sideA.name} (镜像)` }); },
      }, '+ 🪞 镜像我方')));

    if (!arenaState.opponents.length) {
      rightPanel.appendChild(h('div', { class: 'empty-state', style: { padding: '26px 12px' } },
        h('div', { class: 'es-icon', text: '🎯' }),
        h('h3', { text: '对手队列还是空的' }),
        h('p', { class: 'muted', text: '添加 1 个对手即 1v1 对决；添加最多 10 个对手即可车轮连播测强度、进游戏 3D 一口气连打！' })));
    } else {
      const qList = h('div', { class: 'arena-queue-list' });
      arenaState.opponents.forEach((opp, idx) => {
        const expanded = arenaState.expandedOppIdx === idx;
        const card = h('div', { class: 'arena-opp-card', draggable: 'true' },
          h('div', { class: 'arena-opp-head' },
            h('span', { class: 'arena-opp-idx', title: '可拖拽排序', text: `#${idx + 1}` }),
            h('span', { class: 'arena-opp-title', text: `${opp.name} · ${heroName(opp.hero)} · ❤${fmtNum(opp.healthMax)}` }),
            h('div', { class: 'arena-opp-actions' },
              h('button', { type: 'button', class: 'btn btn-subtle btn-xs', disabled: idx === 0, title: '上移', onclick: () => moveOpponent(idx, -1) }, '↑'),
              h('button', { type: 'button', class: 'btn btn-subtle btn-xs', disabled: idx === arenaState.opponents.length - 1, title: '下移', onclick: () => moveOpponent(idx, 1) }, '↓'),
              h('button', {
                type: 'button', class: 'btn btn-subtle btn-xs',
                onclick: () => { arenaState.expandedOppIdx = expanded ? -1 : idx; renderArena(); },
              }, expanded ? '收起' : '详情'),
              h('button', {
                type: 'button', class: 'btn btn-danger btn-xs', title: '移除此对手',
                onclick: () => {
                  arenaState.opponents.splice(idx, 1);
                  if (arenaState.expandedOppIdx === idx) arenaState.expandedOppIdx = -1;
                  else if (arenaState.expandedOppIdx > idx) arenaState.expandedOppIdx--;
                  renderArena();
                },
              }, '×'))),
          renderReadonlyBoard(opp, { compact: !expanded, showMeta: false, showSkills: expanded }));

        // 拖拽排序（PC）
        card.addEventListener('dragstart', (ev) => {
          arenaState.dragOppIdx = idx;
          card.classList.add('dragging');
          ev.dataTransfer.effectAllowed = 'move';
        });
        card.addEventListener('dragend', () => {
          arenaState.dragOppIdx = -1;
          card.classList.remove('dragging');
          qList.querySelectorAll('.drag-over').forEach((el) => el.classList.remove('drag-over'));
        });
        card.addEventListener('dragover', (ev) => {
          if (arenaState.dragOppIdx < 0 || arenaState.dragOppIdx === idx) return;
          ev.preventDefault();
          card.classList.add('drag-over');
        });
        card.addEventListener('dragleave', () => card.classList.remove('drag-over'));
        card.addEventListener('drop', (ev) => {
          ev.preventDefault();
          card.classList.remove('drag-over');
          const from = arenaState.dragOppIdx;
          if (from < 0 || from === idx) return;
          const [moved] = arenaState.opponents.splice(from, 1);
          arenaState.opponents.splice(idx, 0, moved);
          arenaState.dragOppIdx = -1;
          renderArena();
        });

        qList.appendChild(card);
      });
      rightPanel.appendChild(qList);
    }
    grid.appendChild(rightPanel);
    main.appendChild(grid);

    // ── 第 3 步：底部两大核心按钮操作条 ──
    const canFight = !!(arenaState.sideA && arenaState.opponents.length);
    const simSeg = h('div', { class: 'fz-seg-group' },
      [50, 100, 200].map((n) => h('button', {
        type: 'button',
        class: `fz-seg-btn ${arenaState.simulations === n ? 'active' : ''}`,
        onclick: () => { arenaState.simulations = n; renderArena(); },
      }, `${n} 场`)));

    main.appendChild(h('section', { class: 'arena-cta-bar' },
      h('div', { class: 'arena-cta-left' },
        h('span', { class: 'muted', text: '模拟样本：' }),
        simSeg,
        h('span', { class: 'muted', text: canFight ? `当前对阵：1 vs ${arenaState.opponents.length} 场` : '请先备好我方与至少 1 个敌方阵容' })),
      h('div', { class: 'arena-cta-buttons' },
        h('button', {
          type: 'button',
          class: 'btn btn-hero-sim',
          disabled: !canFight || arenaState.simLoading,
          onclick: runSimulation,
        }, arenaState.simLoading ? '⚡ 正在速算模拟…' : `⚡ 秒算 ${arenaState.simulations} 场胜率与曲线`),
        h('button', {
          type: 'button',
          class: 'btn btn-hero-3d',
          disabled: !canFight || arenaState.launchLoading,
          onclick: launch3D,
        }, arenaState.launchLoading ? '⚔ 正在装载 3D 队列…' : '⚔ 进游戏原生 3D 真打'))));

    // ── 速算结果展示区 ──
    if (arenaState.simResult) {
      main.appendChild(renderSimResultSection(arenaState.simResult));
    }

    root.appendChild(main);
  }

  function renderSimResultSection(res) {
    const results = Array.isArray(res.results) ? res.results : [];
    const selIdx = clamp(arenaState.selectedRoundIdx, 0, Math.max(0, results.length - 1));
    const cur = results[selIdx] || null;
    const avgAllMs = results.length
      ? results.reduce((s, r) => s + (Number(r.avgDurationMs) || 0), 0) / results.length
      : 0;

    const sec = h('section', { class: 'card-panel', id: 'arenaSimResult', style: { display: 'flex', flexDirection: 'column', gap: '12px' } });
    sec.appendChild(h('div', { class: 'panel-header compact' },
      h('h2', { text: '📊 速算分析报告' }),
      h('span', { class: 'muted', text: `单对手 ${res.simulations || arenaState.simulations} 场真实物理引擎仿真` })));

    sec.appendChild(h('div', { class: 'arena-kpi-grid' },
      h('div', { class: 'arena-kpi' },
        h('span', { class: 'kpi-lbl', text: '综合胜率' }),
        h('span', { class: `kpi-val ${winRateClass(res.overallWinRate)}`, text: fmtWinRate(res.overallWinRate) })),
      h('div', { class: 'arena-kpi' },
        h('span', { class: 'kpi-lbl', text: '单轮模拟样本' }),
        h('span', { class: 'kpi-val', text: `${res.simulations || arenaState.simulations}` })),
      h('div', { class: 'arena-kpi' },
        h('span', { class: 'kpi-lbl', text: '测试对手数' }),
        h('span', { class: 'kpi-val', text: `${results.length} 场` })),
      h('div', { class: 'arena-kpi' },
        h('span', { class: 'kpi-lbl', text: '平均战斗时长' }),
        h('span', { class: 'kpi-val', text: fmtMs(avgAllMs) }))));

    if (results.length > 1) {
      sec.appendChild(h('div', { class: 'arena-round-tabs' },
        results.map((r, idx) => h('button', {
          type: 'button',
          class: `arena-round-tab ${idx === selIdx ? 'active' : ''}`,
          onclick: () => { arenaState.selectedRoundIdx = idx; renderArena(); },
        },
          `#${idx + 1} ${r.opponentName || heroName(r.opponentHero)}`,
          h('span', { class: `badge ${winRateClass(r.winRate) === 'good' ? 'badge-green' : winRateClass(r.winRate) === 'mid' ? 'badge-yellow' : 'badge-red'}`, text: fmtWinRate(r.winRate) })))));
    }

    if (cur) {
      sec.appendChild(h('div', { class: 'adv-metric-strip' },
        h('span', { class: 'adv-metric-item' }, '对手：', h('b', { text: `${cur.opponentName || heroName(cur.opponentHero)}（${heroName(cur.opponentHero)}）` })),
        h('span', { class: 'adv-metric-item' }, '胜/负/平：', h('b', { text: `${cur.wins ?? 0} : ${cur.losses ?? 0}${cur.draws ? ` : ${cur.draws}` : ''}` })),
        h('span', { class: 'adv-metric-item' }, '本场胜率：', h('b', { class: winRateClass(cur.winRate) === 'good' ? 'delta-pos' : '', text: fmtWinRate(cur.winRate) })),
        h('span', { class: 'adv-metric-item' }, '均时：', h('b', { text: fmtMs(cur.avgDurationMs) })),
        cur.medianDurationMs ? h('span', { class: 'adv-metric-item' }, '中位时长：', h('b', { text: fmtMs(cur.medianDurationMs) })) : null));

      const allSeries = [
        { key: 'aDmg', label: '我方伤害', shortLabel: '我伤', color: '#ff8e53', data: cur.sideADamageCurve || [], fillAlpha: 'rgba(255, 142, 83, 0.12)' },
        { key: 'aDef', label: '我方防御', shortLabel: '我防', color: '#5bb8ff', data: cur.sideADefenseCurve || [] },
        { key: 'bDmg', label: '敌方伤害', shortLabel: '敌伤', color: '#f25f6d', data: cur.sideBDamageCurve || [], dashed: true },
        { key: 'bDef', label: '敌方防御', shortLabel: '敌防', color: '#c98bff', data: cur.sideBDefenseCurve || [], dashed: true },
      ];
      const filteredSeries = arenaState.chartMode === 'damage'
        ? allSeries.filter((s) => s.key === 'aDmg' || s.key === 'bDmg')
        : arenaState.chartMode === 'defense'
          ? allSeries.filter((s) => s.key === 'aDef' || s.key === 'bDef')
          : allSeries;

      sec.appendChild(renderCombatChart({
        title: `0–60s 双方伤害 / 防御对比曲线（vs ${cur.opponentName || heroName(cur.opponentHero)}）`,
        stepMs: cur.stepMs || 500,
        series: filteredSeries,
        markers: cur.avgDurationMs > 0 ? [{ ms: cur.avgDurationMs, label: '均时', color: '#f4d38a' }] : [],
        modes: [
          { id: 'all', label: '全部 4 线' },
          { id: 'damage', label: '仅伤害' },
          { id: 'defense', label: '仅防御' },
        ],
        activeMode: arenaState.chartMode,
        onModeChange: (m) => { arenaState.chartMode = m; renderArena(); },
      }));

      sec.appendChild(h('div', { class: 'arena-viz-grid' },
        renderCardStats(cur.sideACardStats, { title: '我方单卡贡献排行' }),
        renderSynergyGraph(cur.synergyEdges, { title: '本场因果联动拓扑图' })));
    }

    return sec;
  }

  BP.registerModule('arena', {
    onEnter: () => {
      renderArena();
      refreshSources(arenaState.initialized);
      arenaState.initialized = true;
    },
    onAuthReady: () => {
      arenaState.initialized = false;
    },
    onReset: resetArenaState,
    receiveBoard,
  });
})();
