(() => {
  'use strict';

  // 动态前缀兼容：http://127.0.0.1:8080/workshop 与 https://example.com/bz/workshop/
  const API_BASE = window.location.pathname
    .replace(/\/workshop(\/.*)?$/i, '')
    .replace(/\/$/, '');
  const apiUrl = (path) => `${API_BASE}${path}`;

  const TIERS = ['Bronze', 'Silver', 'Gold', 'Diamond', 'Legendary'];
  const DURATION_ATTRS = new Set(['CooldownMax', 'HasteAmount', 'SlowAmount', 'FreezeAmount', 'ChargeAmount']);
  const MATRIX_ATTRS = [
    { key: 'CooldownMax', label: '冷却时间（填秒）', isSec: true },
    { key: 'BuyPrice', label: '购买价格（金币）', isSec: false, isPrice: true },
    { key: 'SellPrice', label: '出售价格（金币）', isSec: false, isPrice: true },
    { key: 'DamageAmount', label: '伤害', isSec: false },
    { key: 'ShieldApplyAmount', label: '护盾', isSec: false },
    { key: 'BurnApplyAmount', label: '灼烧（层）', isSec: false },
    { key: 'PoisonApplyAmount', label: '剧毒（层）', isSec: false },
    { key: 'HealAmount', label: '治疗', isSec: false },
    { key: 'CritChance', label: '暴击率（%）', isSec: false },
    { key: 'HasteAmount', label: '加速（填秒）', isSec: true },
    { key: 'ChargeAmount', label: '充能（填秒）', isSec: true },
    { key: 'PercentCooldownReduction', label: '冷却缩减（%）', isSec: false },
    { key: 'Custom_0', label: '自定义数值 Custom_0', isSec: false },
    { key: 'Custom_1', label: '自定义数值 Custom_1', isSec: false },
    { key: 'Custom_2', label: '自定义数值 Custom_2', isSec: false },
    { key: 'Custom_3', label: '计数槽 Custom_3（默认徽章）', isSec: false },
    { key: 'Custom_4', label: '自定义数值 Custom_4', isSec: false },
    { key: 'Custom_5', label: '自定义数值 Custom_5', isSec: false },
    { key: 'Custom_6', label: '自定义数值 Custom_6', isSec: false },
    { key: 'Custom_7', label: '自定义数值 Custom_7', isSec: false },
    { key: 'Custom_8', label: '自定义数值 Custom_8', isSec: false },
  ];

  // 官方五阶权威标准买卖价表（优先由 /api/workshop/rule-catalog 下发同步，静态兜底严格对齐 GameModeModels.cs）
  const STANDARD_PRICES = {
    Small:  { Bronze: [2, 1], Silver: [4, 2],  Gold: [8, 4],  Diamond: [16, 8],  Legendary: [24, 12] },
    Medium: { Bronze: [4, 2], Silver: [8, 4],  Gold: [16, 8], Diamond: [32, 16], Legendary: [48, 24] },
    Large:  { Bronze: [6, 3], Silver: [12, 6], Gold: [24, 12], Diamond: [48, 24], Legendary: [64, 32] },
    Skill:  { Bronze: [5, 2], Silver: [10, 5], Gold: [20, 10], Diamond: [40, 20], Legendary: [50, 25] },
  };
  const SIZE_ZH_MAP = { Small: '小型(1格)', Medium: '中型(2格)', Large: '大型(3格)' };
  const TYPE_ZH_MAP = {
    Item: '物品', Skill: '技能', EventEncounter: '奇遇',
    EncounterStep: '奇遇选项', CombatEncounter: '野怪', PedestalEncounter: '基座',
  };
  const STAGE_EFFECT_OPTIONS = [
    { id: 'UpperYellowFog', nameZh: '🌫️ 金黄迷雾遮上半区', descZh: '开战时遮蔽上半区营造盲打氛围，不拦点击' },
    { id: 'BlindBoxCards', nameZh: '🎁 盲盒背面商店', descZh: '货架盖上神秘卡背，仅可见尺寸、品阶与售价，买下揭晓' },
    { id: 'BoardLockedChains', nameZh: '⛓️ 手牌锁链焊死', descZh: '手牌区显示锁链提示，完成今日对决后解锁' },
    { id: 'OpeningLagOverlay', nameZh: '⏳ 1秒卡顿气泡', descZh: '开战前短暂弹出同步卡顿提示气泡，倒计时结束自动消失' },
    { id: 'RetroSepiaFilter', nameZh: '🎞️ 旧胶片滤镜', descZh: '四周轻柔暖棕复古暗角框，不遮挡卡面清晰度' },
  ];
  const FALLBACK_SHOP_TAGS = [
    { id: 'Weapon', nameZh: '武器' },
    { id: 'Tool', nameZh: '工具' },
    { id: 'Friend', nameZh: '伙伴' },
    { id: 'Aquatic', nameZh: '水系' },
    { id: 'Tech', nameZh: '科技' },
    { id: 'Relic', nameZh: '遗物' },
    { id: 'Food', nameZh: '食物' },
    { id: 'Potion', nameZh: '药水' },
    { id: 'Property', nameZh: '地产' },
    { id: 'Vehicle', nameZh: '载具' },
    { id: 'Apparel', nameZh: '服饰' },
    { id: 'Loot', nameZh: '战利品' },
  ];

  function syncStandardPricesFromCatalog(serverPrices) {
    if (!serverPrices || typeof serverPrices !== 'object') return;
    ['Small', 'Medium', 'Large', 'Skill'].forEach((k) => {
      if (!serverPrices[k]) return;
      TIERS.forEach((t) => {
        const pair = serverPrices[k][t];
        if (pair && Number.isFinite(Number(pair.buy)) && Number.isFinite(Number(pair.sell))) {
          STANDARD_PRICES[k][t] = [Number(pair.buy), Number(pair.sell)];
        }
      });
    });
  }

  function getStandardPriceKey(card) {
    if (!card) return 'Medium';
    if (card.type === 'Skill') return 'Skill';
    return STANDARD_PRICES[card.size] ? card.size : 'Medium';
  }

  function isPriceOnlyTierData(td) {
    const attrs = td?.attributes;
    if (!attrs || typeof attrs !== 'object') return true;
    return Object.keys(attrs).every((k) => k === 'BuyPrice' || k === 'SellPrice');
  }

  function applyStandardPricesToCard(card) {
    if (!card) return;
    const key = getStandardPriceKey(card);
    const table = STANDARD_PRICES[key];
    card.tiers = card.tiers || {};
    const abIds = Object.keys(card.abilities || {});
    const auIds = Object.keys(card.auras || {});
    const startIdx = Math.max(0, TIERS.indexOf(card.startingTier || 'Bronze'));
    TIERS.forEach((t, ti) => {
      // 严禁向低于 startingTier 的品阶注入仅含买卖价的空阶（否则克隆白银/黄金/钻石起步卡如「被绑架的牛」时会在青铜阶缺失战斗属性并被 Gate 7 拦截）
      if (ti < startIdx) {
        if (card.tiers[t] && isPriceOnlyTierData(card.tiers[t])) {
          delete card.tiers[t];
        }
        return;
      }
      // 保留起始品阶起至 Diamond 必生成；Legendary 仅当原本存在或起始即为 Legendary 时自动写入，避免无谓膨胀
      if (t === 'Legendary' && !card.tiers.Legendary && card.startingTier !== 'Legendary') return;
      if (!card.tiers[t]) card.tiers[t] = { attributes: {}, abilityIds: [...abIds], auraIds: [...auIds] };
      card.tiers[t].attributes = card.tiers[t].attributes || {};
      card.tiers[t].attributes.BuyPrice = table[t][0];
      card.tiers[t].attributes.SellPrice = table[t][1];
    });
  }

  function isCardUsingStandardPrices(card) {
    if (!card?.tiers) return true;
    const table = STANDARD_PRICES[getStandardPriceKey(card)];
    for (const t of TIERS) {
      const attrs = card.tiers[t]?.attributes;
      if (!attrs) continue;
      const bp = attrs.BuyPrice;
      const sp = attrs.SellPrice;
      if (bp !== undefined && bp !== null && Number(bp) !== table[t][0]) return false;
      if (sp !== undefined && sp !== null && Number(sp) !== table[t][1]) return false;
    }
    return true;
  }

  function formatStandardPriceSummary(card) {
    const key = getStandardPriceKey(card);
    const table = STANDARD_PRICES[key];
    const kindLabel = key === 'Skill' ? '技能' : (SIZE_ZH_MAP[key] || key);
    return `当前自动定价（${kindLabel}）：青铜 买${table.Bronze[0]}/卖${table.Bronze[1]}金 · 白银 买${table.Silver[0]}/卖${table.Silver[1]}金 · 黄金 买${table.Gold[0]}/卖${table.Gold[1]}金 · 钻石 买${table.Diamond[0]}/卖${table.Diamond[1]}金 · 传说 买${table.Legendary[0]}/卖${table.Legendary[1]}金`;
  }

  function safeNumAttr(v) {
    if (v === null || v === undefined || v === '') return '';
    const n = Number(v);
    return Number.isFinite(n) ? String(n) : '';
  }

  function loadUploaderSecrets() {
    try {
      const raw = sessionStorage.getItem('bazaar_community_uploader_secrets');
      const parsed = raw ? JSON.parse(raw) : {};
      return parsed && typeof parsed === 'object' ? parsed : {};
    } catch {
      return {};
    }
  }

  function saveUploaderSecret(modId, secret) {
    if (!modId || !secret) return;
    state.uploaderSecrets[modId.toLowerCase()] = secret;
    try {
      sessionStorage.setItem('bazaar_community_uploader_secrets', JSON.stringify(state.uploaderSecrets));
    } catch { }
  }

  function getUploaderSecretForMod(modId) {
    const manual = ($('communityUploaderSecret')?.value || '').trim();
    if (manual) return manual;
    if (modId && state.uploaderSecrets[modId.toLowerCase()]) {
      return state.uploaderSecrets[modId.toLowerCase()];
    }
    const vals = Object.values(state.uploaderSecrets);
    return vals.length ? vals[vals.length - 1] : '';
  }

  function randomBase36(len = 6) {
    let s = '';
    while (s.length < len) s += Math.random().toString(36).slice(2);
    return s.slice(0, len);
  }

  // 自动预生成防撞车唯一编号：<扩展包ID>:<简短代号>_<6位随机防撞码>
  function generateUniqueCardId(modId, slugHint = 'card') {
    const safeMod = String(modId || 'my-mod').toLowerCase().replace(/[^a-z0-9-]/g, '-');
    let slug = String(slugHint || 'card').toLowerCase().replace(/[^a-z0-9_]+/g, '_').replace(/^_+|_+$/g, '');
    if (!slug) slug = 'card';
    if (slug.length > 24) slug = slug.slice(0, 24).replace(/_+$/, '');
    let candidate = `${safeMod}:${slug}_${randomBase36(6)}`;
    while ((state.workspace?.cards || []).some((c) => c.customId === candidate)) {
      candidate = `${safeMod}:${slug}_${randomBase36(6)}`;
    }
    return candidate;
  }

  function lookupZhName(list, id) {
    const found = (list || []).find((x) => x.id === id);
    return found ? found.nameZh : id;
  }

  function getArtSpecForCard(card) {
    if (card && card.type === 'Item') {
      if (card.size === 'Small') return { w: 512, h: 1024, desc: '小型 1 格竖图 512×1024' };
      if (card.size === 'Large') return { w: 768, h: 512, desc: '大型 3 格横图 768×512' };
    }
    return { w: 512, h: 512, desc: '中型 / 技能方图 512×512' };
  }

  // 附魔比例数值实时预览计算（严格对齐 ResolvedPreviewAttrOp：支持 attributes + TAuraActionCardModifyAttribute + modifier.multiplier/addOffset）
  function applyEnchantmentPreviewToAttrs(baseAttrs, enchData) {
    const eff = Object.assign({}, baseAttrs || {});
    const diffs = [];
    if (!enchData || typeof enchData !== 'object') return { attrs: eff, diffs };

    const recordDiff = (attrKey, before, after) => {
      if (!Number.isFinite(after)) return;
      if (before === undefined || Math.abs(after - before) > 1e-6) {
        diffs.push({ key: attrKey, before, after });
      }
    };

    if (enchData.attributes && typeof enchData.attributes === 'object') {
      Object.entries(enchData.attributes).forEach(([k, v]) => {
        const n = Number(v);
        if (!Number.isFinite(n)) return;
        const prev = eff[k];
        if (k === 'CritChance' || k === 'Multicast' || k === 'Lifesteal') {
          eff[k] = (Number(prev) || 0) + n;
        } else if (prev === undefined) {
          eff[k] = n;
        } else {
          eff[k] = n;
        }
        recordDiff(k, prev, eff[k]);
      });
    }

    const auras = enchData.auras && typeof enchData.auras === 'object' ? Object.values(enchData.auras) : [];
    auras.forEach((au) => {
      const act = au?.action;
      if (!act || act.$type !== 'TAuraActionCardModifyAttribute') return;
      const targetType = act.target?.$type;
      if (targetType && targetType !== 'TTargetCardSelf') return;
      const attrKey = act.attributeType;
      if (!attrKey) return;

      let rhs = null;
      const valNode = act.value;
      if (typeof valNode === 'number' && Number.isFinite(valNode)) {
        rhs = valNode;
      } else if (valNode?.$type === 'TFixedValue' && Number.isFinite(Number(valNode.value))) {
        rhs = Number(valNode.value);
      } else if (valNode?.$type === 'TReferenceValueCardAttribute') {
        const srcKey = valNode.attributeType || attrKey;
        const srcVal = Number(baseAttrs?.[srcKey] ?? eff[srcKey] ?? 0);
        if (Number.isFinite(srcVal)) {
          let mult = 1;
          let addOff = 0;
          const mod = valNode.modifier;
          if (mod) {
            if (Number.isFinite(Number(mod.multiplier))) mult = Number(mod.multiplier);
            if (Number.isFinite(Number(mod.addOffset))) addOff = Number(mod.addOffset);
            if (mod.modifyMode === 'Multiply' && mod.value !== undefined) {
              const mv = typeof mod.value === 'number' ? mod.value : Number(mod.value?.value);
              if (Number.isFinite(mv)) mult = mv;
            } else if (mod.modifyMode === 'Add' && mod.value !== undefined) {
              const av = typeof mod.value === 'number' ? mod.value : Number(mod.value?.value);
              if (Number.isFinite(av)) addOff = av;
            }
          }
          rhs = srcVal * mult + addOff;
        }
      }
      if (rhs === null || !Number.isFinite(rhs)) return;

      const prev = eff[attrKey];
      const cur = Number.isFinite(Number(prev)) ? Number(prev) : (attrKey === 'Multicast' ? 1 : 0);
      const op = act.operation || 'Add';
      let next = cur;
      if (op === 'Add') next = cur + rhs;
      else if (op === 'Subtract') next = cur - rhs;
      else if (op === 'Multiply') next = cur * rhs;
      else if (op === 'Set') next = rhs;
      eff[attrKey] = Math.round(next * 100) / 100;
      recordDiff(attrKey, prev, eff[attrKey]);
    });

    return { attrs: eff, diffs };
  }

  function renderCounterBadgesOnPreview(displays, attrs) {
    const box = $('pvCounterBadges');
    if (!box) return;
    const list = Array.isArray(displays) ? displays.filter(Boolean).slice(0, 4) : [];
    if (!list.length) {
      box.classList.add('hidden');
      box.innerHTML = '';
      return;
    }
    box.classList.remove('hidden');
    box.innerHTML = list.map((cd) => {
      const label = cd.labelZh || cd.syncAttribute || 'Custom_3';
      const val = attrs?.[cd.syncAttribute] ?? 0;
      const maxVal = cd.maxAttr ? (attrs?.[cd.maxAttr] ?? cd.maxAttr) : (cd.maxConst ?? cd.maxParam ?? '');
      const color = /^#[0-9a-fA-F]{3,8}$/.test(String(cd.colorHex || '')) ? cd.colorHex : '#d8a444';
      const suffix = maxVal !== '' ? ` ${val}/${maxVal}` : ` ${val}${cd.unit || ''}`;
      return `<span class="bc-counter-pill" style="border-color:${escapeHtml(color)}">${escapeHtml(label)}${escapeHtml(suffix)}</span>`;
    }).join('');
  }

  // 零借壳独立原生卡 UUIDv5 命名空间（与后端 StandaloneCardIdentity.ModCardNamespace 严格一致）
  const MOD_CARD_UUID_NAMESPACE = '7b4f9c2e-5a18-4d63-9e41-2c8a6f0d3b17';
  const GUID_REGEX = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
  const legacyShellMap = new WeakMap();

  function sha1Bytes(inputBytes) {
    const len = inputBytes.length;
    const bitLenHi = Math.floor((len * 8) / 0x100000000);
    const bitLenLo = (len * 8) >>> 0;
    const paddedLen = (((len + 9) + 63) >> 6) << 6;
    const buf = new Uint8Array(paddedLen);
    buf.set(inputBytes);
    buf[len] = 0x80;
    const view = new DataView(buf.buffer);
    view.setUint32(paddedLen - 8, bitLenHi, false);
    view.setUint32(paddedLen - 4, bitLenLo, false);

    let h0 = 0x67452301;
    let h1 = 0xefcdab89;
    let h2 = 0x98badcfe;
    let h3 = 0x10325476;
    let h4 = 0xc3d2e1f0;
    const w = new Uint32Array(80);

    for (let offset = 0; offset < paddedLen; offset += 64) {
      for (let i = 0; i < 16; i++) w[i] = view.getUint32(offset + i * 4, false);
      for (let i = 16; i < 80; i++) {
        const x = w[i - 3] ^ w[i - 8] ^ w[i - 14] ^ w[i - 16];
        w[i] = ((x << 1) | (x >>> 31)) >>> 0;
      }
      let a = h0, b = h1, c = h2, d = h3, e = h4;
      for (let i = 0; i < 80; i++) {
        let f, k;
        if (i < 20) { f = (b & c) | ((~b) & d); k = 0x5a827999; }
        else if (i < 40) { f = b ^ c ^ d; k = 0x6ed9eba1; }
        else if (i < 60) { f = (b & c) | (b & d) | (c & d); k = 0x8f1bbcdc; }
        else { f = b ^ c ^ d; k = 0xca62c1d6; }
        const tmp = ((((a << 5) | (a >>> 27)) >>> 0) + f + e + k + w[i]) >>> 0;
        e = d; d = c; c = ((b << 30) | (b >>> 2)) >>> 0; b = a; a = tmp;
      }
      h0 = (h0 + a) >>> 0;
      h1 = (h1 + b) >>> 0;
      h2 = (h2 + c) >>> 0;
      h3 = (h3 + d) >>> 0;
      h4 = (h4 + e) >>> 0;
    }

    const out = new Uint8Array(20);
    const outView = new DataView(out.buffer);
    outView.setUint32(0, h0, false);
    outView.setUint32(4, h1, false);
    outView.setUint32(8, h2, false);
    outView.setUint32(12, h3, false);
    outView.setUint32(16, h4, false);
    return out;
  }

  function computeStandaloneWireUuid(logicalId) {
    const trimmed = String(logicalId || '').trim();
    if (!trimmed) return '';
    if (GUID_REGEX.test(trimmed)) return trimmed.toLowerCase();
    const nsHex = MOD_CARD_UUID_NAMESPACE.replace(/-/g, '');
    const nsBytes = new Uint8Array(16);
    for (let i = 0; i < 16; i++) nsBytes[i] = parseInt(nsHex.slice(i * 2, i * 2 + 2), 16);
    const nameBytes = new TextEncoder().encode(trimmed.toLowerCase());
    const combined = new Uint8Array(nsBytes.length + nameBytes.length);
    combined.set(nsBytes, 0);
    combined.set(nameBytes, nsBytes.length);
    const hash = sha1Bytes(combined);
    const bytes = hash.slice(0, 16);
    bytes[6] = (bytes[6] & 0x0f) | 0x50; // RFC 4122 Version 5
    bytes[8] = (bytes[8] & 0x3f) | 0x80; // RFC 4122 Variant
    const hex = Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join('');
    return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20, 32)}`;
  }

  function recordAndStripLegacyShellOnLoad(ws) {
    if (!ws) return;
    const capture = (obj) => {
      if (!obj || typeof obj !== 'object') return;
      if (typeof obj.baseVisualTemplateId === 'string' && obj.baseVisualTemplateId.trim()) {
        legacyShellMap.set(obj, obj.baseVisualTemplateId.trim());
      }
    };
    (ws.cards || []).forEach(capture);
    (ws.events || []).forEach((ev) => {
      capture(ev);
      (ev?.steps || []).forEach(capture);
    });
  }

  function buildCleanWorkspacePayload(ws) {
    const cloned = JSON.parse(JSON.stringify(ws));
    (cloned.cards || []).forEach((c) => { if (c) delete c.baseVisualTemplateId; });
    (cloned.events || []).forEach((ev) => {
      if (!ev) return;
      delete ev.baseVisualTemplateId;
      (ev.steps || []).forEach((st) => { if (st) delete st.baseVisualTemplateId; });
    });
    return cloned;
  }

  function updateStandaloneUuidReadout(inputId, noticeId, logicalId, obj) {
    const inputEl = $(inputId);
    if (inputEl) {
      const uuid = computeStandaloneWireUuid(logicalId);
      inputEl.value = uuid ? `${uuid}（独立原生 · 零借壳）` : '';
    }
    const noticeEl = $(noticeId);
    if (noticeEl) {
      const legacy = (obj && (legacyShellMap.get(obj) || obj.baseVisualTemplateId)) || '';
      if (legacy) {
        noticeEl.textContent = `只读兼容提示：老项目曾含已废弃的借壳底板（${legacy}），引擎已忽略，保存时将自动清理导出。`;
        noticeEl.classList.remove('hidden');
      } else {
        noticeEl.textContent = '';
        noticeEl.classList.add('hidden');
      }
    }
  }

  const state = {
    meta: null,
    tokenBoxManualExpanded: false,
    catalog: null,
    mods: [],
    communityMods: [],
    currentModId: null,
    workspace: null,
    assets: [],
    dirty: false,
    selectedCardIdx: -1,
    selectedPatchIdx: -1,
    selectedEventIdx: -1,
    previewTier: 'Bronze',
    previewEnchant: '',
    lastValidation: null,
    vanillaBlueprintCache: Object.create(null),
    uploaderSecrets: loadUploaderSecrets(),
    lastIssuedSecret: '',
    // 安全铁律：管理员 Token 仅存 sessionStorage，绝不落 localStorage 明文持久
    token: sessionStorage.getItem('bazaar_workshop_token') || '',
    searchTimer: null,
  };

  async function ensureVanillaBlueprint(templateId) {
    if (!templateId) return null;
    if (state.vanillaBlueprintCache[templateId]) return state.vanillaBlueprintCache[templateId];
    const res = await apiFetch(`/api/workshop/base-cards/${encodeURIComponent(templateId)}`);
    if (res.ok && res.data?.card) {
      state.vanillaBlueprintCache[templateId] = res.data;
      return res.data;
    }
    return null;
  }

  const $ = (id) => document.getElementById(id);

  function toast(msg, type = 'ok') {
    const box = $('toastContainer');
    const el = document.createElement('div');
    el.className = `toast ${type}`;
    el.textContent = msg;
    box.appendChild(el);
    setTimeout(() => el.remove(), 4200);
  }

  function escapeHtml(s) {
    return String(s ?? '')
      .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;').replace(/'/g, '&#39;');
  }

  async function apiFetch(path, options = {}) {
    const headers = Object.assign({}, options.headers || {});
    if (state.token) headers['X-Workshop-Token'] = state.token;
    if (options.json !== undefined) {
      headers['Content-Type'] = 'application/json; charset=utf-8';
      options.body = JSON.stringify(options.json);
      delete options.json;
    }
    const resp = await fetch(apiUrl(path), { ...options, headers });
    const ct = resp.headers.get('content-type') || '';
    const data = ct.includes('application/json') ? await resp.json() : await resp.text();
    return { ok: resp.ok, status: resp.status, data, headers: resp.headers };
  }

  function markDirty(isDirty = true) {
    state.dirty = isDirty;
    $('dirtyDot').classList.toggle('dirty', isDirty);
    if (isDirty) {
      $('btnPublishReload').disabled = true;
    }
  }

  function switchTab(tabName) {
    document.querySelectorAll('.tab-btn').forEach((b) => b.classList.toggle('active', b.dataset.tab === tabName));
    document.querySelectorAll('.tab-panel').forEach((p) => p.classList.toggle('active', p.id === `tab-${tabName}`));
    if (tabName === 'events') {
      renderEventDag();
      window.WonderlandDirector?.render?.();
    }
    if (tabName === 'visual-skins') window.VisualSkinStudio?.loadVisualSkins?.();
    window.WorkshopV14?.onTabSwitched?.(tabName);
  }

  // ── 初始化加载 ────────────────────────────────────────────────────────────
  async function init() {
    // 清理历史遗留 localStorage 管理员 Token 明文，防止长期驻留
    try { localStorage.removeItem('bazaar_workshop_token'); } catch { }
    $('workshopTokenInput').value = state.token;
    const savedPlayer = localStorage.getItem('bazaar_community_player_name') || '';
    if ($('communityPlayerName')) $('communityPlayerName').value = savedPlayer;
    bindGlobalEvents();

    await Promise.all([loadMeta(), loadRuleCatalog(), loadModsList(), loadCommunityMods()]);
    await searchBaseCards();

    if (state.mods.length > 0 && !state.currentModId) {
      await openMod(state.mods[0].id);
    }
    window.WorkshopV14?.onReady?.();
  }

  function syncTokenBoxVisibility(meta) {
    const box = $('tokenBox');
    const toggleBtn = $('btnToggleTokenBox');
    if (!box) return;
    const isLocalRw = !!(meta && meta.canWrite && meta.mode !== 'token-rw' && (meta.mode === 'local-rw' || !meta.mode));
    if (isLocalRw) {
      const expanded = !!state.tokenBoxManualExpanded;
      box.classList.toggle('hidden', !expanded);
      box.classList.toggle('token-box-collapsed', !expanded);
      if (toggleBtn) {
        toggleBtn.classList.remove('hidden');
        toggleBtn.textContent = expanded ? '收起口令' : '🔑 口令';
        toggleBtn.title = expanded ? '收起公网管理口令输入框' : '当前为本机全功能模式，无需口令；点击可按需展开';
      }
    } else {
      box.classList.remove('hidden');
      box.classList.remove('token-box-collapsed');
      if (toggleBtn) toggleBtn.classList.add('hidden');
    }
  }

  /** 将服务端真实版本号规范化并刷新页面标题与顶栏版本徽章。 */
  function applyWorkshopVersion(rawVer) {
    const clean = String(rawVer || '').trim().replace(/^v/i, '');
    if (!clean) return false;
    const label = `v${clean}`;
    const tag = $('workshopVersionTag') || document.querySelector('.ver-tag');
    if (tag) {
      tag.textContent = label;
      tag.title = `当前服务端版本：${label}`;
    }
    document.title = `大盗扎全自由创意工坊 · Dadaozha Workshop Studio ${label}`;
    return true;
  }

  /** 若 /api/workshop/meta 缺失或不可用，兜底拉取 /api/client-update/manifest 或 /api/mods/manifest 同步真实版本。 */
  async function syncWorkshopVersionFallback() {
    for (const ep of ['/api/client-update/manifest', '/api/mods/manifest']) {
      try {
        const res = await apiFetch(ep);
        if (res.ok && res.data && typeof res.data === 'object') {
          const ver = res.data.serverVersion || res.data.launcherVersion || res.data.version;
          if (applyWorkshopVersion(ver)) return;
        }
      } catch {
        // 网络不可用时保留优雅静态占位 Dadaozha
      }
    }
  }

  async function loadMeta() {
    const res = await apiFetch('/api/workshop/meta');
    if (!res.ok) {
      syncWorkshopVersionFallback();
      return;
    }
    state.meta = res.data;
    if (!applyWorkshopVersion(res.data?.serverVersion)) {
      syncWorkshopVersionFallback();
    }
    const badge = $('accessBadge');
    if (res.data.canWrite) {
      badge.classList.remove('readonly');
      badge.textContent = res.data.mode === 'token-rw' ? '🔓 口令已解锁读写（本会话有效）' : '🟢 本机全功能读写';
    } else {
      badge.classList.add('readonly');
      badge.textContent = '🔒 公网只读沙盒';
    }
    syncTokenBoxVisibility(res.data);
    const vfxCnt = res.data.vfxKeyCount ?? 133;
    // 使用不换行空格连接「个 Mod」，配合独立副标题行避免窄横屏出现孤词折行
    const statsEl = $('metaStatsText');
    if (statsEl) {
      const statsText = `原版库 ${res.data.baseCardCount} 张（白名单 ${res.data.whitelistedCardCount} 张 · ${vfxCnt} 特效） · 已启用 ${res.data.enabledMods}\u00A0个\u00A0Mod`;
      statsEl.textContent = statsText;
      statsEl.title = statsText;
    }
    if (state.mods.length > 0) renderModList();
  }

  async function loadRuleCatalog() {
    const res = await apiFetch('/api/workshop/rule-catalog');
    if (!res.ok) return;
    state.catalog = res.data;
    syncStandardPricesFromCatalog(res.data.standardPrices);

    // 填充英雄下拉框
    const heroSel = $('baseFilterHero');
    heroSel.innerHTML = '<option value="">全部英雄</option>';
    (res.data.heroes || []).forEach((h) => {
      const opt = document.createElement('option');
      opt.value = h.id;
      opt.textContent = h.nameZh;
      heroSel.appendChild(opt);
    });

    // 填充效果积木预设
    const pSel = $('presetSelect');
    pSel.innerHTML = '';
    (res.data.presets || []).filter((p) => p.scope !== 'encounterStep').forEach((p) => {
      const opt = document.createElement('option');
      opt.value = p.id;
      opt.textContent = `${p.scope === 'aura' ? '[光环] ' : '[能力] '}${p.nameZh}`;
      pSel.appendChild(opt);
    });

    // 填充右侧附魔预览下拉框
    const peSel = $('previewEnchantSelect');
    if (peSel) {
      peSel.innerHTML = '<option value="">（无附魔）</option>'
        + (res.data.enchantments || []).map((e) => `<option value="${escapeHtml(e.id)}">${escapeHtml(e.nameZh)}</option>`).join('');
    }
  }

  async function loadModsList() {
    const res = await apiFetch('/api/workshop/mods');
    if (!res.ok) return;
    state.mods = res.data.mods || [];
    renderModList();
    window.WorkshopV14?.onModsListUpdated?.();
  }

  function renderModList() {
    const box = $('modListContainer');
    if (!state.mods.length) {
      box.innerHTML = '<div class="empty-hint">mods/ 目录暂无扩展包，点击右上角「+ 新建空白扩展包」立即开始！</div>';
      return;
    }
    const canWrite = state.meta ? !!state.meta.canWrite : true;
    box.innerHTML = state.mods.map((m) => {
      const selected = m.id === state.currentModId ? 'selected' : '';
      const disabledCls = m.enabled ? '' : 'is-disabled';
      const statusBadge = m.loaded
        ? '<span class="badge badge-green">已启用</span>'
        : (m.enabled ? '<span class="badge badge-red">已启用·校验未通过</span>' : '<span class="badge badge-muted">已禁用</span>');
      const toggleLabel = m.enabled ? '禁用' : '启用';
      const toggleBtnCls = m.enabled ? 'btn btn-danger btn-xs btn-mod-toggle' : 'btn btn-gold btn-xs btn-mod-toggle';
      const toggleTitle = canWrite
        ? (m.enabled ? '禁用此 Mod（立即热重载并持久化至 mods_state.json）' : '启用此 Mod（立即热重载并持久化至 mods_state.json）')
        : '公网只读模式：请在右上角输入口令解锁后启停 Mod';
      const mechCount = m.mechanicCount ?? m.customMechanicCount ?? 0;
      const isVisualSkin = !!(m.isVisualOnly || String(m.scope || '').toLowerCase() === 'cosmetic-only');
      const visualBadge = isVisualSkin
        ? '<span class="badge badge-skin" title="纯视觉换肤包：仅改立绘与卡图，零数值玩法改动，不污染排行榜与幽灵池">🎨 纯视觉皮肤</span>'
        : '';
      const visualJumpBtn = isVisualSkin
        ? `<button type="button" class="btn btn-outline btn-xs btn-open-visual-skin" data-open-visual-pack="${escapeHtml(m.id)}" title="在「视觉换肤」工坊中查看并编辑此皮肤包">🎨 编辑皮肤</button>`
        : '';
      const metaHtml = isVisualSkin
        ? `
            <span>v${escapeHtml(m.version)}</span>
            <span>英雄立绘 ${m.heroPortraitCount || 0}</span>
            <span>卡图替换 ${m.cardPatchCount ?? m.patchCount ?? 0}</span>
            <span>贴图 ${m.assetCount}</span>
            <span>免幽灵池隔离</span>
          `
        : `
            <span>v${escapeHtml(m.version)}</span>
            <span>新卡 ${m.cardCount}</span>
            <span>补丁 ${m.patchCount || 0}</span>
            <span>机制 ${mechCount}</span>
            <span>奇遇 ${m.eventCount}</span>
            <span>贴图 ${m.assetCount}</span>
          `;
      return `
        <div class="mod-item ${selected} ${disabledCls}" data-mod-id="${escapeHtml(m.id)}">
          <div class="mod-item-head">
            <span class="mod-item-title">${escapeHtml(m.name || m.id)} <small class="muted">(${escapeHtml(m.id)})</small> ${visualBadge}</span>
            <div class="mod-item-head-actions">
              ${statusBadge}
              ${visualJumpBtn}
              <button type="button" class="${toggleBtnCls}" data-toggle-mod-id="${escapeHtml(m.id)}" data-next-enabled="${m.enabled ? 'false' : 'true'}" title="${escapeHtml(toggleTitle)}" ${canWrite ? '' : 'disabled'}>${toggleLabel}</button>
            </div>
          </div>
          <div class="mod-item-meta">${metaHtml}</div>
        </div>
      `;
    }).join('');

    box.querySelectorAll('.mod-item').forEach((el) => {
      el.addEventListener('click', () => openMod(el.dataset.modId));
    });
    box.querySelectorAll('.btn-open-visual-skin').forEach((btn) => {
      btn.addEventListener('click', (e) => {
        e.stopPropagation();
        const packId = btn.dataset.openVisualPack;
        if (window.VisualSkinStudio && typeof window.VisualSkinStudio.openPack === 'function') {
          window.VisualSkinStudio.openPack(packId);
        } else {
          switchTab('visual-skins');
        }
      });
    });
    box.querySelectorAll('.btn-mod-toggle').forEach((btn) => {
      btn.addEventListener('click', (e) => {
        e.stopPropagation();
        toggleModEnabled(btn.dataset.toggleModId, btn.dataset.nextEnabled === 'true', btn);
      });
    });
  }

  async function toggleModEnabled(modId, nextEnabled, triggerBtn) {
    if (!modId) return;
    if (state.meta && !state.meta.canWrite) {
      toast('当前为公网只读模式，请先输入管理员口令解锁后再启停 Mod。', 'err');
      return;
    }
    const prevLabel = triggerBtn ? triggerBtn.textContent : '';
    if (triggerBtn) {
      triggerBtn.disabled = true;
      triggerBtn.textContent = '切换中...';
    }
    try {
      const res = await apiFetch(`/api/mods/${encodeURIComponent(modId)}/toggle`, {
        method: 'POST',
        json: { enabled: nextEnabled }
      });
      if (!res.ok) {
        toast(res.data?.messageZh || res.data?.error || `切换 Mod 状态失败（HTTP ${res.status}）`, 'err');
        if (triggerBtn) {
          triggerBtn.disabled = false;
          triggerBtn.textContent = prevLabel;
        }
        return;
      }
      const isNowEnabled = res.data?.enabled ?? nextEnabled;
      toast(res.data?.messageZh || (isNowEnabled ? `已启用 Mod「${modId}」并热生效` : `已禁用 Mod「${modId}」并热生效`), 'ok');
      await Promise.all([loadMeta(), loadModsList(), loadCommunityMods()]);
    } catch (err) {
      toast(`切换 Mod 状态异常：${err?.message || err}`, 'err');
      if (triggerBtn) {
        triggerBtn.disabled = false;
        triggerBtn.textContent = prevLabel;
      }
    }
  }

  async function openMod(modId) {
    const res = await apiFetch(`/api/workshop/mods/${encodeURIComponent(modId)}`);
    if (!res.ok) {
      toast(`加载 Mod 失败：${res.data?.error || res.status}`, 'err');
      return;
    }
    state.currentModId = res.data.modId;
    state.workspace = res.data.workspace;
    state.workspace.cards = state.workspace.cards || [];
    state.workspace.patches = state.workspace.patches || [];
    state.workspace.events = state.workspace.events || [];
    state.workspace.monsters = state.workspace.monsters || [];
    state.workspace.modes = state.workspace.modes || [];
    state.workspace.mechanics = state.workspace.mechanics || [];
    state.workspace.mutators = state.workspace.mutators || [];
    state.workspace.replacementSets = state.workspace.replacementSets || [];
    recordAndStripLegacyShellOnLoad(state.workspace);
    state.assets = res.data.assets || [];
    state.selectedCardIdx = state.workspace.cards.length > 0 ? 0 : -1;
    state.selectedPatchIdx = -1;
    state.selectedEventIdx = state.workspace.events.length > 0 ? 0 : -1;
    state.lastValidation = null;

    markDirty(false);
    renderModList();
    syncManifestForm();
    renderMineLists();
    renderCardOrPatchEditor();
    renderEventList();
    renderEventEditor();
    renderEventDag();
    window.WorkshopV14?.onWorkspaceLoaded?.();
    window.WonderlandDirector?.onWorkspaceLoaded?.();
  }

  function syncManifestForm() {
    const mf = state.workspace?.manifest;
    if (!mf) return;
    $('currentModTitle').textContent = `${mf.name || mf.id} (${mf.id})`;
    $('mfId').value = mf.id || '';
    $('mfName').value = mf.name || '';
    $('mfVersion').value = mf.version || '1.0.0';
    $('mfAuthor').value = mf.author || '';
    $('mfScope').value = mf.scope || 'multiplayer-safe';
    $('mfLoadOrder').value = mf.loadOrder ?? 100;
    $('mfDesc').value = mf.description || '';
    if ($('mfDependencies')) $('mfDependencies').value = (mf.dependencies || []).join(', ');
    updateCounts();
  }

  function updateCounts() {
    const ws = state.workspace;
    if (!ws) return;
    $('cntCards').textContent = ws.cards.length;
    $('cntPatches').textContent = ws.patches.length;
    if ($('cntMechanics')) $('cntMechanics').textContent = (ws.mechanics || []).length;
    $('cntEvents').textContent = ws.events.length;
    const mCnt = (ws.monsters || []).length;
    const mdCnt = (ws.modes || []).length;
    const mutCnt = (ws.mutators || []).length;
    if ($('cntExtras')) $('cntExtras').textContent = mCnt + mdCnt + mutCnt;
    if ($('cntMonsters')) $('cntMonsters').textContent = mCnt;
    if ($('cntModes')) $('cntModes').textContent = mdCnt;
    if ($('cntMutators')) $('cntMutators').textContent = mutCnt;
    $('cntAssets').textContent = state.assets.length;
    $('mineCardNum').textContent = ws.cards.length;
    $('minePatchNum').textContent = ws.patches.length;
  }

  function readManifestForm() {
    if (!state.workspace) return false;
    const mf = state.workspace.manifest;
    const nextId = $('mfId').value.trim().toLowerCase().replace(/[^a-z0-9-]/g, '-');
    const nextName = $('mfName').value.trim();
    const nextVersion = $('mfVersion').value.trim() || '1.0.0';
    const nextAuthor = $('mfAuthor').value.trim();
    const nextScope = $('mfScope').value;
    const nextLoadOrder = parseInt($('mfLoadOrder').value, 10) || 100;
    const nextDesc = $('mfDesc').value.trim();
    const nextDeps = $('mfDependencies')
      ? $('mfDependencies').value.split(',').map((s) => s.trim()).filter(Boolean)
      : (mf.dependencies || []);

    const changed = (mf.id || '') !== nextId
      || (mf.name || '') !== nextName
      || (mf.version || '1.0.0') !== nextVersion
      || (mf.author || '') !== nextAuthor
      || (mf.scope || 'multiplayer-safe') !== nextScope
      || (mf.loadOrder ?? 100) !== nextLoadOrder
      || (mf.description || '') !== nextDesc
      || JSON.stringify(mf.dependencies || []) !== JSON.stringify(nextDeps);

    if (!changed) return false;

    mf.id = nextId;
    mf.name = nextName;
    mf.version = nextVersion;
    mf.author = nextAuthor;
    mf.scope = nextScope;
    mf.loadOrder = nextLoadOrder;
    mf.description = nextDesc;
    mf.dependencies = nextDeps;
    mf.affectsGhostPool = false;
    $('currentModTitle').textContent = `${mf.name || mf.id} (${mf.id})`;
    markDirty(true);
    return true;
  }

  async function saveDraft() {
    if (!state.workspace) {
      toast('请先新建或选择一个 Mod。', 'err');
      return false;
    }
    readManifestForm();
    const cleanPayload = buildCleanWorkspacePayload(state.workspace);
    const res = await apiFetch('/api/workshop/mods', { method: 'POST', json: cleanPayload });
    if (!res.ok) {
      toast(`保存失败：${res.data?.error || res.status}`, 'err');
      return false;
    }
    // 保存成功后同步清理内存草稿中残留的老项目废弃字段，保持前后端零借壳一致
    (state.workspace.cards || []).forEach((c) => { if (c) { delete c.baseVisualTemplateId; legacyShellMap.delete(c); } });
    (state.workspace.events || []).forEach((ev) => {
      if (!ev) return;
      delete ev.baseVisualTemplateId;
      legacyShellMap.delete(ev);
      (ev.steps || []).forEach((st) => { if (st) { delete st.baseVisualTemplateId; legacyShellMap.delete(st); } });
    });
    if (state.selectedCardIdx >= 0 && state.workspace.cards[state.selectedCardIdx]) {
      const curCard = state.workspace.cards[state.selectedCardIdx];
      updateStandaloneUuidReadout('ceStandaloneUuid', 'ceLegacyVisualNotice', curCard.customId, curCard);
    }
    if (state.selectedEventIdx >= 0 && state.workspace.events[state.selectedEventIdx]) {
      const curEv = state.workspace.events[state.selectedEventIdx];
      updateStandaloneUuidReadout('evStandaloneUuid', 'evLegacyVisualNotice', curEv.eventId, curEv);
    }
    state.currentModId = res.data.modId;
    markDirty(false);
    toast(res.data.messageZh || '草稿已保存！', 'ok');
    await loadModsList();
    return true;
  }

  // ── Tab 2: 原版 3,368 白名单卡搜索与克隆/原位改卡 ─────────────────────────
  async function searchBaseCards() {
    const q = $('baseSearchInput').value.trim();
    const type = $('baseFilterType').value;
    const size = $('baseFilterSize').value;
    const hero = $('baseFilterHero').value;
    const params = new URLSearchParams({ q, type, size, hero, whitelistOnly: 'true', limit: '40' });
    const res = await apiFetch(`/api/workshop/base-cards?${params}`);
    if (!res.ok) return;

    $('baseSearchMeta').textContent = `命中 ${res.data.total} 张合法白名单原版卡（展示前 ${res.data.items.length} 张）`;
    const list = $('baseCardList');
    if (!res.data.items.length) {
      list.innerHTML = '<div class="empty-hint">未找到匹配原版卡，请更换关键词或放宽筛选。</div>';
      return;
    }
    list.innerHTML = res.data.items.map((c) => {
      const heroNames = (c.heroes || []).map((h) => lookupZhName(state.catalog?.heroes, h)).join(' / ');
      const tagNames = (c.tags || []).slice(0, 4).map((t) => lookupZhName(state.catalog?.tags, t)).join(' · ');
      return `
      <div class="base-card-row">
        <div class="bcr-head">
          <span class="bcr-title">${escapeHtml(c.titleZh)}</span>
          <span class="badge badge-blue">${escapeHtml(TYPE_ZH_MAP[c.type] || c.type)} · ${escapeHtml(SIZE_ZH_MAP[c.size] || c.size)}</span>
        </div>
        <div class="bcr-sub">${escapeHtml(heroNames || '全英雄通用')}${tagNames ? ` · ${escapeHtml(tagNames)}` : ''}</div>
        <div class="bcr-actions">
          <button type="button" class="btn btn-gold btn-xs" data-act="clone" data-id="${escapeHtml(c.templateId)}">📋 复制为新卡</button>
          <button type="button" class="btn btn-outline btn-xs" data-act="patch" data-id="${escapeHtml(c.templateId)}">🔧 直接改原版</button>
          <button type="button" class="btn btn-subtle btn-xs" data-act="extract" data-id="${escapeHtml(c.templateId)}" title="查看并把这张原版卡的某条效果直接复制到正在编辑的卡牌里">🧲 提取效果</button>
        </div>
      </div>
    `;
    }).join('');

    list.querySelectorAll('button[data-act]').forEach((btn) => {
      btn.addEventListener('click', () => {
        if (btn.dataset.act === 'extract') {
          window.WorkshopV14?.openVanillaAffixExtractor?.(btn.dataset.id);
        } else {
          handlePickBaseCard(btn.dataset.id, btn.dataset.act);
        }
      });
    });
  }

  async function handlePickBaseCard(templateId, action) {
    if (!state.workspace) {
      toast('请先在 Tab 1 新建或选择一个 Mod！', 'err');
      switchTab('overview');
      return;
    }
    const res = await apiFetch(`/api/workshop/base-cards/${encodeURIComponent(templateId)}`);
    if (!res.ok) {
      toast(`读取原版蓝图失败：${res.data?.error || res.status}`, 'err');
      return;
    }
    const modId = state.workspace.manifest.id;
    if (action === 'clone') {
      const draft = res.data.cloneDraftTemplate;
      delete draft.baseVisualTemplateId;
      const slugBase = (draft.customId.split(':')[1] || 'custom_card').replace(/[^a-z0-9_]/gi, '_');
      draft.customId = generateUniqueCardId(modId, slugBase);
      draft.spawningEligibility = draft.spawningEligibility || 'Always';
      state.workspace.cards.push(draft);
      state.selectedCardIdx = state.workspace.cards.length - 1;
      state.selectedPatchIdx = -1;
      toast(`已复制「${res.data.titleZh}」为零借壳独立新卡，并自动分配唯一 UUIDv5！`);
    } else {
      const patch = res.data.patchDraftTemplate;
      const existing = state.workspace.patches.findIndex((p) => p.targetTemplateId === templateId);
      if (existing >= 0) {
        state.selectedPatchIdx = existing;
      } else {
        state.workspace.patches.push(patch);
        state.selectedPatchIdx = state.workspace.patches.length - 1;
      }
      state.selectedCardIdx = -1;
      toast(`已创建原位补丁：${res.data.titleZh}（仅改差量，卸载无损复原）`);
    }

    markDirty(true);
    updateCounts();
    renderMineLists();
    switchSubTab('mine');
    renderCardOrPatchEditor();
  }

  function switchSubTab(sub) {
    document.querySelectorAll('.subtab').forEach((b) => b.classList.toggle('active', b.dataset.sub === sub));
    document.querySelectorAll('.subpanel').forEach((p) => p.classList.toggle('active', p.id === `sub-${sub}`));
  }

  function renderMineLists() {
    const ws = state.workspace;
    if (!ws) return;
    const cardBox = $('mineCardList');
    cardBox.innerHTML = ws.cards.length
      ? ws.cards.map((c, idx) => {
          const exclBadge = c.spawningEligibility === 'GuidOnly'
            ? ' <span class="badge badge-blue">联动限定</span>'
            : (c.spawningEligibility === 'Never' ? ' <span class="badge badge-yellow">暂不投放</span>' : '');
          return `
          <div class="mine-row ${idx === state.selectedCardIdx ? 'active' : ''}" data-cidx="${idx}">
            <strong>${escapeHtml(c.titleZh || c.customId)}${exclBadge}</strong>
            <div class="bcr-sub">${escapeHtml(TYPE_ZH_MAP[c.type] || c.type)} · ${escapeHtml(SIZE_ZH_MAP[c.size] || c.size)}</div>
          </div>
        `;
        }).join('')
      : '<div class="empty-hint">暂无自定义新卡</div>';

    cardBox.querySelectorAll('.mine-row').forEach((el) => {
      el.addEventListener('click', () => {
        state.selectedCardIdx = parseInt(el.dataset.cidx, 10);
        state.selectedPatchIdx = -1;
        renderMineLists();
        renderCardOrPatchEditor();
      });
    });

    const patchBox = $('minePatchList');
    patchBox.innerHTML = ws.patches.length
      ? ws.patches.map((p, idx) => `
          <div class="mine-row ${idx === state.selectedPatchIdx ? 'active' : ''}" data-pidx="${idx}">
            <strong>${escapeHtml(p.titleZh || p.note || p.targetTemplateId)}</strong>
            <div class="bcr-sub">Patch → ${escapeHtml(p.targetTemplateId)}</div>
          </div>
        `).join('')
      : '<div class="empty-hint">暂无原位魔改补丁</div>';

    patchBox.querySelectorAll('.mine-row').forEach((el) => {
      el.addEventListener('click', () => {
        state.selectedPatchIdx = parseInt(el.dataset.pidx, 10);
        state.selectedCardIdx = -1;
        renderMineLists();
        renderCardOrPatchEditor();
      });
    });
  }

  function renderCardOrPatchEditor() {
    const hasCard = state.workspace && state.selectedCardIdx >= 0 && state.workspace.cards[state.selectedCardIdx];
    const hasPatch = state.workspace && state.selectedPatchIdx >= 0 && state.workspace.patches[state.selectedPatchIdx];

    $('cardEditorEmpty').classList.toggle('hidden', !!(hasCard || hasPatch));
    $('customCardEditor').classList.toggle('hidden', !hasCard);
    $('patchCardEditor').classList.toggle('hidden', !hasPatch);

    if (hasCard) {
      populateCustomCardForm(state.workspace.cards[state.selectedCardIdx]);
    } else if (hasPatch) {
      populatePatchCardForm(state.workspace.patches[state.selectedPatchIdx]);
    } else {
      updateLivePreview(null);
    }
    window.WorkshopV14?.onCardOrPatchRendered?.();
  }

  function populateCustomCardForm(card) {
    $('ceHeading').textContent = card.titleZh || card.customId;
    $('ceCustomId').value = card.customId || '';
    updateStandaloneUuidReadout('ceStandaloneUuid', 'ceLegacyVisualNotice', card.customId, card);
    $('ceTitleZh').value = card.titleZh || '';
    $('ceTitleEn').value = card.titleEn || '';
    $('ceType').value = card.type || 'Item';
    $('ceSize').value = card.size || 'Medium';
    $('ceStartingTier').value = card.startingTier || 'Bronze';
    const spawnMode = card.spawningEligibility || 'Always';
    if ($('ceSpawnEligibility')) $('ceSpawnEligibility').value = spawnMode;
    if ($('ceGuidOnlyBanner')) $('ceGuidOnlyBanner').classList.toggle('hidden', spawnMode !== 'GuidOnly');
    if ($('ceCustomSellEffect')) {
      const isItem = (card.type || 'Item') === 'Item';
      $('ceCustomSellEffect').disabled = !isItem;
      $('ceCustomSellEffect').value = isItem ? (card.customSellEffect || '') : '';
      if ($('ceCustomSellEffectField')) {
        $('ceCustomSellEffectField').title = isItem
          ? '选择物品卖出时的特殊全场效果'
          : '仅物品卡支持特殊卖出效果（技能卡不可用）';
      }
    }
    $('ceHeroes').value = (card.heroes || ['Common']).join(', ');
    $('ceTags').value = (card.tags || []).join(', ');
    $('ceHiddenTags').value = (card.hiddenTags || []).join(', ');
    $('ceDescZh').value = card.descZh || '';
    if ($('ceDescEn')) $('ceDescEn').value = card.descEn || '';
    if ($('ceAccentColor')) $('ceAccentColor').value = card.accentColor || '';
    if ($('ceCustomBgArtFile')) $('ceCustomBgArtFile').value = card.customBgArtFile || '';
    if ($('ceBoardOverride')) $('ceBoardOverride').value = card.boardOverride || '';
    if ($('cePresentation')) $('cePresentation').value = card.presentation || '';
    $('ceActiveTips').value = (card.activeTooltipsZh || []).join('\n');
    $('cePassiveTips').value = (card.passiveTooltipsZh || []).join('\n');
    if ($('ceActiveTipsEn')) $('ceActiveTipsEn').value = (card.activeTooltipsEn || []).join('\n');
    if ($('cePassiveTipsEn')) $('cePassiveTipsEn').value = (card.passiveTooltipsEn || []).join('\n');

    const useAutoPrice = isCardUsingStandardPrices(card);
    if ($('ceAutoPriceChk')) $('ceAutoPriceChk').checked = useAutoPrice;
    if (useAutoPrice) applyStandardPricesToCard(card);
    if ($('ceAutoPriceSummary')) {
      $('ceAutoPriceSummary').textContent = useAutoPrice
        ? formatStandardPriceSummary(card)
        : '已切换为手动自定义买卖价，请直接在下表中修改每阶金币价格。';
    }
    if ($('artHintText')) {
      const spec = getArtSpecForCard(card);
      $('artHintText').textContent = `当前卡牌自动裁切目标：${spec.desc}（直接拖入 PNG/JPG 即可自动对齐尺寸）。`;
    }

    renderTierMatrix($('ceTierTableBody'), card.tiers || {}, (tier, attrKey, numVal) => {
      card.tiers = card.tiers || {};
      if (!card.tiers[tier]) card.tiers[tier] = { attributes: {}, abilityIds: Object.keys(card.abilities || {}), auraIds: Object.keys(card.auras || {}) };
      if (numVal === null) {
        delete card.tiers[tier].attributes[attrKey];
      } else {
        card.tiers[tier].attributes[attrKey] = numVal;
      }
      markDirty(true);
      updateLivePreview(card);
    }, useAutoPrice);

    renderAbilitiesSummary(card);
    $('ceAdvancedRulesJson').value = JSON.stringify({ abilities: card.abilities || {}, auras: card.auras || {} }, null, 2);
    updateLivePreview(card);
  }

  function populatePatchCardForm(patch) {
    const bp = state.vanillaBlueprintCache[patch.targetTemplateId];
    $('peHeading').textContent = patch.titleZh || bp?.titleZh || patch.targetTemplateId;
    $('peTargetId').value = patch.targetTemplateId || '';
    $('peNote').value = patch.note || '';
    $('peStartingTier').value = patch.startingTier || '';
    if ($('peSpawningEligibility')) $('peSpawningEligibility').value = patch.spawningEligibility || '';
    $('peTitleZh').value = patch.titleZh || '';
    if ($('peTitleEn')) $('peTitleEn').value = patch.titleEn || '';
    if ($('peHeroes')) $('peHeroes').value = (patch.heroes || []).join(', ');
    $('peAddTags').value = (patch.addTags || []).join(', ');
    $('peRemoveTags').value = (patch.removeTags || []).join(', ');
    if ($('peAddHiddenTags')) $('peAddHiddenTags').value = (patch.addHiddenTags || []).join(', ');
    if ($('peRemoveHiddenTags')) $('peRemoveHiddenTags').value = (patch.removeHiddenTags || []).join(', ');
    $('peDescZh').value = patch.descZh || '';
    if ($('peDescEn')) $('peDescEn').value = patch.descEn || '';
    if ($('peActiveTips')) $('peActiveTips').value = (patch.activeTooltipsZh || []).join('\n');
    if ($('pePassiveTips')) $('pePassiveTips').value = (patch.passiveTooltipsZh || []).join('\n');
    if ($('peAccentColor')) $('peAccentColor').value = patch.accentColor || '';
    if ($('peBoardOverride')) $('peBoardOverride').value = patch.boardOverride || '';
    if ($('pePresentation')) $('pePresentation').value = patch.presentation || '';

    if ($('artHintText')) {
      const spec = getArtSpecForCard(bp?.card || null);
      $('artHintText').textContent = bp?.card
        ? `当前原位补丁自动裁切目标（按原版 ${bp.card.type}/${bp.card.size}）：${spec.desc}。`
        : '正在加载原版卡尺寸信息以自动匹配裁切目标...';
    }

    const fakeTiers = {};
    TIERS.forEach((t) => {
      fakeTiers[t] = { attributes: (patch.tierAttributeOverrides && patch.tierAttributeOverrides[t]) || {} };
    });
    renderTierMatrix($('peTierTableBody'), fakeTiers, (tier, attrKey, numVal) => {
      patch.tierAttributeOverrides = patch.tierAttributeOverrides || {};
      patch.tierAttributeOverrides[tier] = patch.tierAttributeOverrides[tier] || {};
      if (numVal === null) delete patch.tierAttributeOverrides[tier][attrKey];
      else patch.tierAttributeOverrides[tier][attrKey] = numVal;
      markDirty(true);
      updateLivePreviewFromPatch(patch);
    });
    updateLivePreviewFromPatch(patch);

    if (!bp && patch.targetTemplateId) {
      ensureVanillaBlueprint(patch.targetTemplateId).then((loaded) => {
        if (!loaded) return;
        const activePatch = state.workspace?.patches?.[state.selectedPatchIdx];
        if (activePatch !== patch) return;
        $('peHeading').textContent = patch.titleZh || loaded.titleZh || patch.targetTemplateId;
        if ($('artHintText')) {
          const spec = getArtSpecForCard(loaded.card);
          $('artHintText').textContent = `当前原位补丁自动裁切目标（按原版 ${loaded.card.type}/${loaded.card.size}）：${spec.desc}。`;
        }
        updateLivePreviewFromPatch(patch);
      });
    }
  }

  function renderTierMatrix(tbody, tiersMap, onChange, hidePriceRows = false) {
    const visibleAttrs = hidePriceRows ? MATRIX_ATTRS.filter((m) => !m.isPrice) : MATRIX_ATTRS;
    tbody.innerHTML = visibleAttrs.map((m) => {
      const cells = TIERS.map((t) => {
        const raw = tiersMap?.[t]?.attributes?.[m.key];
        const disp = raw === undefined || raw === null ? '' : (m.isSec ? (raw / 1000) : raw);
        return `<td><input type="number" step="${m.isSec ? '0.1' : '1'}" data-tier="${escapeHtml(t)}" data-attr="${escapeHtml(m.key)}" data-sec="${m.isSec ? '1' : '0'}" value="${escapeHtml(safeNumAttr(disp))}" placeholder="-" /></td>`;
      }).join('');
      return `<tr><td>${escapeHtml(m.label)}</td>${cells}</tr>`;
    }).join('');

    tbody.querySelectorAll('input').forEach((inp) => {
      inp.addEventListener('change', () => {
        const vStr = inp.value.trim();
        if (vStr === '') {
          onChange(inp.dataset.tier, inp.dataset.attr, null);
        } else {
          const parsed = parseFloat(vStr);
          if (!Number.isFinite(parsed)) return;
          const stored = inp.dataset.sec === '1' ? Math.round(parsed * 1000) : parsed;
          onChange(inp.dataset.tier, inp.dataset.attr, stored);
        }
      });
    });
  }

  function renderAbilitiesSummary(card) {
    const box = $('abilitiesSummaryList');
    const items = [];
    Object.entries(card.abilities || {}).forEach(([k, ab]) => {
      items.push({ kind: 'ability', key: k, trig: ab.trigger?.$type || '?', act: ab.action?.$type || '?' });
    });
    Object.entries(card.auras || {}).forEach(([k, au]) => {
      items.push({ kind: 'aura', key: k, trig: '静态光环', act: au.action?.$type || '?' });
    });
    if (!items.length) {
      box.innerHTML = '<div class="muted">暂无战斗能力或光环，请从上方下拉框一键添加中文效果积木。</div>';
      return;
    }
    box.innerHTML = items.map((it) => {
      const zhSummary = window.WorkshopV14?.summarizeAffixZh
        ? window.WorkshopV14.summarizeAffixZh(it.kind, it.kind === 'aura' ? card.auras[it.key] : card.abilities[it.key])
        : `${it.trig} → ${it.act}`;
      return `
      <div class="ability-item">
        <div class="ab-summary-main">
          <span class="badge ${it.kind === 'aura' ? 'badge-blue' : 'badge-green'}">${it.kind === 'aura' ? '常驻光环' : '战斗效果'} #${escapeHtml(it.key)}</span>
          <span class="ab-zh-text">${escapeHtml(zhSummary)}</span>
        </div>
        <div class="btn-row">
          <button class="btn btn-outline btn-xs" data-edit-kind="${it.kind}" data-edit-key="${escapeHtml(it.key)}">✏️ 修改</button>
          <button class="btn btn-danger btn-xs" data-del-kind="${it.kind}" data-del-key="${escapeHtml(it.key)}">移除</button>
        </div>
      </div>
    `;
    }).join('');

    box.querySelectorAll('button[data-edit-kind]').forEach((btn) => {
      btn.addEventListener('click', () => {
        window.WorkshopV14?.openAffixEditorForActiveTarget?.(btn.dataset.editKind, btn.dataset.editKey);
      });
    });

    box.querySelectorAll('button[data-del-kind]').forEach((btn) => {
      btn.addEventListener('click', () => {
        const kind = btn.dataset.delKind;
        const key = btn.dataset.delKey;
        if (kind === 'ability') delete card.abilities[key];
        else delete card.auras[key];
        syncCardTierAbilityRefs(card);
        markDirty(true);
        populateCustomCardForm(card);
      });
    });
  }

  function syncCardTierAbilityRefs(card) {
    if (!card.tiers) return;
    const abIds = Object.keys(card.abilities || {});
    const auIds = Object.keys(card.auras || {});
    Object.values(card.tiers).forEach((td) => {
      td.abilityIds = [...abIds];
      td.auraIds = [...auIds];
    });
  }

  function renderEnchantDiffChips(diffs) {
    const el = $('pvEnchantDiff');
    if (!el) return;
    if (!diffs || !diffs.length) {
      el.classList.add('hidden');
      el.innerHTML = '';
      return;
    }
    el.classList.remove('hidden');
    el.innerHTML = diffs.slice(0, 6).map((d) => {
      const meta = MATRIX_ATTRS.find((m) => m.key === d.key);
      const name = meta ? meta.label.replace(/（.*）/, '') : d.key;
      const text = d.before !== undefined
        ? `${name} ${formatAttrDisp(d.key, d.before)} → ${formatAttrDisp(d.key, d.after)}`
        : `${name} +${formatAttrDisp(d.key, d.after)}`;
      return `<span>${escapeHtml(text)}</span>`;
    }).join('');
  }

  function updateLivePreview(card) {
    const frame = $('liveCardFrame');
    frame.className = `bazaar-card tier-${state.previewTier}`;
    if (!card) {
      $('pvTitle').textContent = '未选择卡牌';
      $('pvSize').textContent = '-';
      $('pvCooldown').textContent = '-';
      $('pvTags').innerHTML = '';
      $('pvTooltips').textContent = '从左侧检索原版卡开始创作';
      $('pvArtImg').classList.add('hidden');
      $('pvArtPlaceholder').classList.remove('hidden');
      $('pvEnchantBanner')?.classList.add('hidden');
      renderEnchantDiffChips([]);
      renderCounterBadgesOnPreview([], {});
      $('upgradePreviewBox')?.classList.add('hidden');
      return;
    }

    const baseAttrs = mergeAttrsForTier(card, state.previewTier);
    const pvEnch = state.previewEnchant || '';
    const enchData = pvEnch ? card.enchantments?.[pvEnch] : null;
    const { attrs, diffs } = applyEnchantmentPreviewToAttrs(baseAttrs, enchData);

    const exclNote = card.spawningEligibility === 'GuidOnly' ? ' · 联动限定' : (card.spawningEligibility === 'Never' ? ' · 暂不投放' : '');
    $('pvTitle').textContent = card.titleZh || card.customId;
    $('pvSize').textContent = `${TYPE_ZH_MAP[card.type] || card.type} · ${SIZE_ZH_MAP[card.size] || card.size}${exclNote}`;
    $('pvCooldown').textContent = attrs.CooldownMax ? `${(attrs.CooldownMax / 1000).toFixed(1)} 秒` : '被动';
    $('pvBuyPrice').textContent = `买 ${attrs.BuyPrice ?? '-'}金 / 卖 ${attrs.SellPrice ?? '-'}金`;
    const heroesArr = card.heroes && card.heroes.length ? card.heroes : ['Vanessa', 'Dooley', 'Pygmalien', 'Mak', 'Karnok', 'Jules', 'Stelle', 'Hero8'];
    const allPlayableCount = ['Vanessa', 'Dooley', 'Pygmalien', 'Mak', 'Karnok', 'Jules', 'Stelle', 'Hero8'].filter((h) => heroesArr.includes(h)).length;
    $('pvHero').textContent = (allPlayableCount >= 8 && !heroesArr.includes('Common'))
      ? '全 8 英雄常规商店'
      : heroesArr.map((h) => lookupZhName(state.catalog?.heroes, h)).join(' / ');
    $('pvTags').innerHTML = (card.tags || []).map((t) => `<span>${escapeHtml(lookupZhName(state.catalog?.tags, t))}</span>`).join('');

    const lines = [
      ...(card.activeTooltipsZh || []).map((l) => `<div>[主动] ${escapeHtml(renderTooltipPreview(l, attrs))}</div>`),
      ...(card.passiveTooltipsZh || []).map((l) => `<div>[被动] ${escapeHtml(renderTooltipPreview(l, attrs))}</div>`),
    ];

    // 实时附魔横幅、比例属性变化芯片与附魔词条预览
    const enchBanner = $('pvEnchantBanner');
    if (pvEnch) {
      const enchZh = lookupZhName(state.catalog?.enchantments, pvEnch);
      if (enchBanner) {
        enchBanner.textContent = `✨ 附魔预览：${enchZh}`;
        enchBanner.classList.remove('hidden');
      }
      renderEnchantDiffChips(diffs);
      const enchTips = card.enchantTooltipsZh?.[pvEnch] || [];
      if (enchTips.length) {
        enchTips.forEach((l) => {
          lines.push(`<div class="bc-ench-tip">✨ [${escapeHtml(enchZh)}] ${escapeHtml(renderTooltipPreview(l, attrs))}</div>`);
        });
      } else {
        lines.push(`<div class="bc-ench-tip muted">✨ [${escapeHtml(enchZh)}] 尚未配置此附魔（可在中间「13 种官方附魔配置」一键生成）</div>`);
      }
    } else {
      if (enchBanner) enchBanner.classList.add('hidden');
      renderEnchantDiffChips([]);
    }

    $('pvTooltips').innerHTML = lines.length
      ? lines.join('')
      : escapeHtml(card.descZh || '（填写主动/被动文案即可实时预览数值渲染）');

    renderCounterBadgesOnPreview(card.counterDisplays || [], attrs);
    renderUpgradePreviewBox(card);

    if (card.customArtFile && state.currentModId) {
      const img = $('pvArtImg');
      img.src = apiUrl(`/api/workshop/mods/${encodeURIComponent(state.currentModId)}/assets/${card.customArtFile}?t=${Date.now()}`);
      img.classList.remove('hidden');
      $('pvArtPlaceholder').classList.add('hidden');
    } else {
      $('pvArtImg').classList.add('hidden');
      $('pvArtPlaceholder').classList.remove('hidden');
    }
  }

  function mergePatchEffectiveCard(patch) {
    const bp = state.vanillaBlueprintCache[patch.targetTemplateId];
    const baseCard = bp?.card || null;
    const mergedTiers = {};
    TIERS.forEach((t) => {
      const bAttrs = baseCard?.tiers?.[t]?.attributes || {};
      const oAttrs = patch.tierAttributeOverrides?.[t] || {};
      if (Object.keys(bAttrs).length || Object.keys(oAttrs).length) {
        mergedTiers[t] = { attributes: Object.assign({}, baseCard?.attributes || {}, patch.attributeOverrides || {}, bAttrs, oAttrs) };
      }
    });
    const baseTags = new Set(baseCard?.tags || []);
    (patch.removeTags || []).forEach((t) => baseTags.delete(t));
    (patch.addTags || []).forEach((t) => baseTags.add(t));
    return {
      titleZh: patch.titleZh || bp?.titleZh || `原位补丁 (${patch.targetTemplateId.slice(0, 8)}…)`,
      type: baseCard?.type || 'Item',
      size: baseCard?.size || 'Medium',
      heroes: patch.heroes?.length ? patch.heroes : (baseCard?.heroes || []),
      tags: Array.from(baseTags),
      attributes: Object.assign({}, baseCard?.attributes || {}, patch.attributeOverrides || {}),
      tiers: mergedTiers,
      activeTooltipsZh: patch.activeTooltipsZh?.length ? patch.activeTooltipsZh : [],
      passiveTooltipsZh: patch.passiveTooltipsZh?.length ? patch.passiveTooltipsZh : [],
      enchantments: Object.assign({}, baseCard?.enchantments || {}, patch.enchantmentOverrides || {}),
      enchantTooltipsZh: patch.enchantTooltipsZh || {},
      counterDisplays: patch.counterDisplaysOverride || [],
      customArtFile: patch.customArtFile || null,
    };
  }

  function updateLivePreviewFromPatch(patch) {
    const effCard = mergePatchEffectiveCard(patch);
    const baseAttrs = mergeAttrsForTier(effCard, state.previewTier);
    const pvEnch = state.previewEnchant || '';
    const enchData = pvEnch ? effCard.enchantments?.[pvEnch] : null;
    const { attrs, diffs } = applyEnchantmentPreviewToAttrs(baseAttrs, enchData);

    const frame = $('liveCardFrame');
    frame.className = `bazaar-card tier-${state.previewTier}`;
    $('pvTitle').textContent = effCard.titleZh;
    $('pvSize').textContent = `原位 Patch · ${TYPE_ZH_MAP[effCard.type] || effCard.type} · ${SIZE_ZH_MAP[effCard.size] || effCard.size}`;
    $('pvCooldown').textContent = attrs.CooldownMax ? `${(attrs.CooldownMax / 1000).toFixed(1)} 秒` : '沿用原版';
    $('pvTags').innerHTML = effCard.tags.map((t) => `<span>${escapeHtml(lookupZhName(state.catalog?.tags, t))}</span>`).join('');
    $('pvBuyPrice').textContent = `买 ${attrs.BuyPrice ?? '原版'}金 / 卖 ${attrs.SellPrice ?? '原版'}金`;
    $('pvHero').textContent = effCard.heroes.length
      ? effCard.heroes.map((h) => lookupZhName(state.catalog?.heroes, h)).join(' / ')
      : '沿用原版英雄';

    const lines = [
      ...(effCard.activeTooltipsZh || []).map((l) => `<div>[主动] ${escapeHtml(renderTooltipPreview(l, attrs))}</div>`),
      ...(effCard.passiveTooltipsZh || []).map((l) => `<div>[被动] ${escapeHtml(renderTooltipPreview(l, attrs))}</div>`),
    ];
    const enchBanner = $('pvEnchantBanner');
    if (pvEnch) {
      const enchZh = lookupZhName(state.catalog?.enchantments, pvEnch);
      if (enchBanner) {
        enchBanner.textContent = `✨ 附魔预览：${enchZh}`;
        enchBanner.classList.remove('hidden');
      }
      renderEnchantDiffChips(diffs);
      const enchTips = effCard.enchantTooltipsZh?.[pvEnch] || [];
      enchTips.forEach((l) => lines.push(`<div class="bc-ench-tip">✨ [${escapeHtml(enchZh)}] ${escapeHtml(renderTooltipPreview(l, attrs))}</div>`));
    } else {
      if (enchBanner) enchBanner.classList.add('hidden');
      renderEnchantDiffChips([]);
    }
    $('pvTooltips').innerHTML = lines.length
      ? lines.join('')
      : escapeHtml(patch.note || patch.descZh || '仅覆写你填写的差量数值，其他属性完全继承原版卡。');

    renderCounterBadgesOnPreview(effCard.counterDisplays, attrs);
    renderUpgradePreviewBox(Object.keys(effCard.tiers).length ? effCard : null);

    if (patch.customArtFile && state.currentModId) {
      const img = $('pvArtImg');
      img.src = apiUrl(`/api/workshop/mods/${encodeURIComponent(state.currentModId)}/assets/${patch.customArtFile}?t=${Date.now()}`);
      img.classList.remove('hidden');
      $('pvArtPlaceholder').classList.add('hidden');
    } else {
      $('pvArtImg').classList.add('hidden');
      $('pvArtPlaceholder').classList.remove('hidden');
    }
  }

  function mergeAttrsForTier(card, targetTier) {
    const out = Object.assign({}, card.attributes || {});
    for (const t of TIERS) {
      if (card.tiers?.[t]?.attributes) Object.assign(out, card.tiers[t].attributes);
      if (t === targetTier) break;
    }
    return out;
  }

  const TIER_ZH_MAP = { Bronze: '青铜', Silver: '白银', Gold: '黄金', Diamond: '钻石', Legendary: '传说' };
  const NEXT_TIER_MAP = { Bronze: 'Silver', Silver: 'Gold', Gold: 'Diamond', Diamond: 'Legendary', Legendary: null };

  function formatAttrDisp(key, val) {
    if (val === undefined || val === null) return '-';
    if (DURATION_ATTRS.has(key) && Math.abs(val) >= 100) return `${Number((val / 1000).toFixed(2))}秒`;
    return String(Math.round(val * 10) / 10);
  }

  function renderTooltipUpgradeHtml(tpl, curAttrs, nextAttrs) {
    return escapeHtml(tpl).replace(/\{([^}]+)\}/g, (_, tok) => {
      const parts = tok.split('.');
      const key = parts.length >= 2 ? parts[1] : tok;
      const cv = curAttrs[key];
      const nv = nextAttrs[key];
      if (cv === undefined) return '?';
      const fmtRaw = (v) => (DURATION_ATTRS.has(key) && Math.abs(v) >= 100 ? String(Number((v / 1000).toFixed(2))) : String(Math.round(v * 10) / 10));
      const cStr = fmtRaw(cv);
      if (nv !== undefined && Math.abs(nv - cv) > 1e-6) {
        return `${cStr} → <span class="up-arrow-val">${fmtRaw(nv)}</span>`;
      }
      return cStr;
    });
  }

  function renderUpgradePreviewBox(card) {
    const box = $('upgradePreviewBox');
    if (!box) return;
    if (!card || !card.tiers) {
      box.classList.add('hidden');
      return;
    }
    box.classList.remove('hidden');
    const curTier = state.previewTier;
    const nextTier = NEXT_TIER_MAP[curTier];
    const titleEl = $('upgradePreviewTitle');
    const priceEl = $('upgradePreviewPrice');
    const diffGrid = $('upgradeDiffGrid');
    const tipLines = $('upgradeTipLines');

    if (!nextTier) {
      titleEl.textContent = '🔥 已达最高品质（传说 Legendary）';
      priceEl.textContent = '满阶状态';
      diffGrid.innerHTML = '<span class="muted">点击上方「铜 / 银 / 金 / 钻」按钮即可预览各阶升级对比效果。</span>';
      tipLines.innerHTML = '';
      return;
    }

    const curAttrs = mergeAttrsForTier(card, curTier);
    const nextAttrs = mergeAttrsForTier(card, nextTier);
    titleEl.textContent = `⬆️ 升级对比预览：${TIER_ZH_MAP[curTier]} → ${TIER_ZH_MAP[nextTier]}`;
    priceEl.textContent = (curAttrs.BuyPrice != null && nextAttrs.BuyPrice != null)
      ? `买价 ${curAttrs.BuyPrice}→${nextAttrs.BuyPrice}金`
      : '';

    const chips = [];
    MATRIX_ATTRS.forEach((m) => {
      if (m.isPrice) return;
      const cv = curAttrs[m.key];
      const nv = nextAttrs[m.key];
      if (cv === undefined && nv === undefined) return;
      if (cv !== undefined && nv !== undefined && Math.abs(nv - cv) > 1e-6) {
        const shortLabel = m.label.replace(/（.*）/, '');
        chips.push(`<span class="upgrade-diff-chip">${escapeHtml(shortLabel)} ${escapeHtml(formatAttrDisp(m.key, cv))} → <b>${escapeHtml(formatAttrDisp(m.key, nv))}</b></span>`);
      }
    });
    diffGrid.innerHTML = chips.length
      ? chips.join('')
      : '<span class="muted">当前品质与下一阶数值相同，修改四阶表格即可实时看到升级成长。</span>';

    const upTips = [
      ...(card.activeTooltipsZh || []).map((l) => `<div>[主动] ${renderTooltipUpgradeHtml(l, curAttrs, nextAttrs)}</div>`),
      ...(card.passiveTooltipsZh || []).map((l) => `<div>[被动] ${renderTooltipUpgradeHtml(l, curAttrs, nextAttrs)}</div>`),
    ];
    tipLines.innerHTML = upTips.join('');
  }

  function renderTooltipPreview(tpl, attrs) {
    return tpl.replace(/\{([^}]+)\}/g, (_, tok) => {
      const parts = tok.split('.');
      const key = parts.length >= 2 ? parts[1] : tok;
      if (attrs[key] === undefined) return '?';
      const v = attrs[key];
      if (DURATION_ATTRS.has(key) && Math.abs(v) >= 100) return String(Number((v / 1000).toFixed(2)));
      return String(Math.round(v * 10) / 10);
    });
  }

  // ── PNG 拖拽裁切与标准化上传 ──────────────────────────────────────────────
  async function handleArtFileUpload(file) {
    if (!state.workspace || !state.currentModId) {
      toast('请先保存当前 Mod 草稿后再上传贴图资产。', 'err');
      return;
    }
    const card = state.selectedCardIdx >= 0 ? state.workspace.cards[state.selectedCardIdx] : null;
    const patch = state.selectedPatchIdx >= 0 ? state.workspace.patches[state.selectedPatchIdx] : null;
    if (!card && !patch) {
      toast('请先选择一张卡牌或原位补丁。', 'err');
      return;
    }

    // 使用浏览器 Canvas 自动裁切并转为合规 PNG（原位 Patch 按原版卡 Type/Size 精准裁切，绝不错裁 512×512）
    let targetCardMeta = card;
    if (!targetCardMeta && patch) {
      const bp = await ensureVanillaBlueprint(patch.targetTemplateId);
      targetCardMeta = bp?.card || null;
    }
    const artSpec = getArtSpecForCard(targetCardMeta);
    const targetW = artSpec.w;
    const targetH = artSpec.h;

    try {
      const bitmap = await createImageBitmap(file);
      const canvas = $('artCropCanvas');
      canvas.width = targetW;
      canvas.height = targetH;
      const ctx = canvas.getContext('2d');
      const scale = Math.max(targetW / bitmap.width, targetH / bitmap.height);
      const dw = bitmap.width * scale;
      const dh = bitmap.height * scale;
      ctx.clearRect(0, 0, targetW, targetH);
      ctx.drawImage(bitmap, (targetW - dw) / 2, (targetH - dh) / 2, dw, dh);

      const pngBlob = await new Promise((resolve) => canvas.toBlob(resolve, 'image/png'));
      const slug = (card ? card.customId.split(':').pop() : patch.targetTemplateId.slice(0, 12)) || 'card_art';
      const fd = new FormData();
      fd.append('file', pngBlob, `${slug}.png`);
      fd.append('logicalName', `${slug}.png`);

      const res = await apiFetch(`/api/workshop/mods/${encodeURIComponent(state.currentModId)}/assets`, {
        method: 'POST',
        body: fd,
      });
      if (!res.ok) {
        toast(`上传贴图失败：${res.data?.error || res.status}`, 'err');
        return;
      }

      if (card) {
        card.customArtFile = res.data.logicalPath;
        card.artRect = { width: res.data.width, height: res.data.height, cropMode: 'cover' };
      } else if (patch) {
        patch.customArtFile = res.data.logicalPath;
        patch.artRect = { width: res.data.width, height: res.data.height, cropMode: 'cover' };
      }
      state.assets = state.assets.filter((a) => a.logicalPath !== res.data.logicalPath);
      state.assets.push(res.data);

      $('artUploadStatus').textContent = `已转标准 PNG (${res.data.width}×${res.data.height}, ${(res.data.bytes / 1024).toFixed(1)}KB) · SHA256=${res.data.sha256.slice(0, 12)}…`;
      markDirty(true);
      updateCounts();
      if (card) updateLivePreview(card);
      else if (patch) updateLivePreviewFromPatch(patch);
      toast('PNG 卡图已自动裁切并绑定成功！');
    } catch (ex) {
      toast(`处理图片失败：${ex.message}`, 'err');
    }
  }

  // ── Tab 3: 奇遇事件链编辑器 & 实时 DAG 防环 ───────────────────────────────
  function renderEventList() {
    const box = $('eventListContainer');
    const events = state.workspace?.events || [];
    if (!events.length) {
      box.innerHTML = '<div class="empty-hint">暂无奇遇事件，点击上方「+ 新建奇遇事件」。</div>';
      return;
    }
    box.innerHTML = events.map((ev, i) => `
      <div class="mine-row ${i === state.selectedEventIdx ? 'active' : ''}" data-eidx="${i}">
        <strong>${escapeHtml(ev.titleZh || ev.eventId)}</strong>
        <div class="bcr-sub">${escapeHtml(ev.eventId)} · ${(ev.steps || []).length} 个选项 · Day ${ev.minDay ?? 1}~${ev.maxDay ?? 99}</div>
      </div>
    `).join('');
    box.querySelectorAll('.mine-row').forEach((el) => {
      el.addEventListener('click', () => {
        state.selectedEventIdx = parseInt(el.dataset.eidx, 10);
        renderEventList();
        renderEventEditor();
      });
    });
  }

  function renderEventEditor() {
    const ev = state.workspace && state.selectedEventIdx >= 0 ? state.workspace.events[state.selectedEventIdx] : null;
    $('eventEditorEmpty').classList.toggle('hidden', !!ev);
    $('eventEditorForm').classList.toggle('hidden', !ev);
    if (!ev) return;

    $('evId').value = ev.eventId || '';
    updateStandaloneUuidReadout('evStandaloneUuid', 'evLegacyVisualNotice', ev.eventId, ev);
    if ($('evType')) $('evType').value = ev.eventType || 'EventEncounter';
    $('evTitleZh').value = ev.titleZh || '';
    if ($('evTitleEn')) $('evTitleEn').value = ev.titleEn || '';
    $('evHeroes').value = (ev.heroes || ['Common']).join(', ');
    $('evMinDay').value = ev.minDay ?? 2;
    $('evMaxDay').value = ev.maxDay ?? 10;
    $('evWeight').value = ev.weight ?? 5;
    const rawHours = ev.hours ?? ev.allowedHours ?? ev.schedule?.hours;
    if ($('evHours')) $('evHours').value = Array.isArray(rawHours) ? rawHours.join(', ') : '';
    if ($('evDifficultySlot')) $('evDifficultySlot').value = ev.difficultySlot || '';
    if ($('evOncePerRun')) $('evOncePerRun').checked = !!ev.oncePerRun;
    if ($('evChainOnly')) $('evChainOnly').checked = !!ev.chainOnly;
    $('evDescZh').value = ev.descZh || '';
    if ($('evDescEn')) $('evDescEn').value = ev.descEn || '';
    if ($('evStartingTier')) $('evStartingTier').value = ev.startingTier || '';
    if ($('evCustomArtFile')) $('evCustomArtFile').value = ev.customArtFile || '';
    if ($('evCustomBgArtFile')) $('evCustomBgArtFile').value = ev.customBgArtFile || '';
    if ($('evBoardOverride')) $('evBoardOverride').value = ev.boardOverride || '';
    if ($('evPresentation')) $('evPresentation').value = ev.presentation || '';
    if ($('evRewardCombatGold')) $('evRewardCombatGold').value = ev.rewardCombatGold ?? '';
    if ($('evRewardCombatXp')) $('evRewardCombatXp').value = ev.rewardCombatXp ?? '';
    if ($('evCombatMonsterJson')) {
      $('evCombatMonsterJson').value = ev.combatMonster ? JSON.stringify(ev.combatMonster, null, 2) : '';
    }
    if ($('evCombatMonsterWrap')) {
      $('evCombatMonsterWrap').classList.toggle('hidden', (ev.eventType || 'EventEncounter') !== 'CombatEncounter');
    }

    // V4 奇境事件扩展字段：切入探险流程 / 特殊动作 / 舞台特效 / 动态 Boss / 战斗规则 / 商店规则
    populateEventNewSetSelect(ev);
    if ($('evSpecialAction')) $('evSpecialAction').value = ev.specialAction || '';
    renderEventStageEffects(ev);
    if ($('evBossType')) $('evBossType').value = ev.bossType || '';
    if ($('evBossHpMultiplier')) $('evBossHpMultiplier').value = safeNumAttr(ev.bossHpMultiplier);
    populateEventCombatRulesForm(ev);
    populateEventShopRulesForm(ev);

    const stepsBox = $('eventStepsContainer');
    const allEventIds = (state.workspace.events || []).map((e) => e.eventId);
    const allReplacementSets = state.workspace.replacementSets || [];
    const modCards = state.workspace.cards || [];

    const summarizeStepAction = (st) => {
      const act = st.abilities?.['0']?.action;
      if (!act) return '尚未设置奖励效果（请点上方按钮或下方选择奖励卡牌）';
      if (act.$type === 'TActionGameSpawnCards') {
        const ids = act.spawnContext?.groups?.[0]?.filters?.[0]?.ids || act.ids || (act.id ? [act.id] : []);
        const cid = ids[0] || '';
        const found = modCards.find((c) => c.customId === cid);
        return `🎁 玩家选择此项后，直接获得指定卡牌「${found ? found.titleZh : cid}」`;
      }
      if (act.$type === 'TActionPlayerModifyAttribute' && act.attributeType === 'Gold') {
        return `🪙 玩家选择此项后，获得 ${act.value?.value ?? 0} 金币`;
      }
      if (act.$type === 'TActionCardUpgrade') {
        return '⬆️ 玩家选择此项后，升级最左侧的一张卡牌';
      }
      return `✨ 执行效果：${window.WorkshopV14?.summarizeAffixZh ? window.WorkshopV14.summarizeAffixZh('ability', st.abilities['0']) : act.$type}`;
    };

    const cardPickerOptions = modCards.length
      ? modCards.map((c) => {
          const tag = c.spawningEligibility === 'GuidOnly' ? '[联动限定] ' : '';
          return `<option value="${escapeHtml(c.customId)}">${tag}${escapeHtml(c.titleZh || c.customId)}</option>`;
        }).join('')
      : '<option value="">（当前扩展包还没有自定义新卡，先去第 2 步做一张卡吧）</option>';

    stepsBox.innerHTML = (ev.steps || []).map((st, idx) => {
      const nextTarget = st.nextEncounterOnSelection?.[0]?.id || '';
      const stepNewSet = st.newSetIdOnExit || '';
      const buyPrice = st.attributes?.BuyPrice ?? 0;
      const optionsHtml = ['<option value="">（选完直接结束本次奇遇）</option>']
        .concat(allEventIds.map((eid) => {
          const targetEv = (state.workspace.events || []).find((x) => x.eventId === eid);
          return `<option value="${escapeHtml(eid)}" ${eid === nextTarget ? 'selected' : ''}>选完进入下一个奇遇 → ${escapeHtml(targetEv?.titleZh || eid)}</option>`;
        }))
        .join('');
      const setOptionsList = ['<option value="">（不切入探险流程）</option>']
        .concat(allReplacementSets.map((rs) => `<option value="${escapeHtml(rs.setId)}" ${rs.setId === stepNewSet ? 'selected' : ''}>切入探险 → ${escapeHtml(rs.setId)}</option>`));
      if (stepNewSet && !allReplacementSets.some((rs) => rs.setId === stepNewSet)) {
        setOptionsList.push(`<option value="${escapeHtml(stepNewSet)}" selected>切入探险 → ${escapeHtml(stepNewSet)}</option>`);
      }
      return `
        <div class="step-card" data-sidx="${idx}">
          <div class="panel-header compact">
            <strong>奇遇选项 #${idx + 1}</strong>
            <div class="btn-row">
              <button class="btn btn-outline btn-xs" data-sact="gold" data-sidx="${idx}">🪙 设为给 6 金币</button>
              <button class="btn btn-outline btn-xs" data-sact="upgrade" data-sidx="${idx}">⬆️ 设为升级最左卡</button>
              <button class="btn btn-danger btn-xs" data-sact="del" data-sidx="${idx}">删除</button>
            </div>
          </div>
          <div class="form-grid">
            <label class="field"><span>选项标题 *</span><input type="text" class="st-title" value="${escapeHtml(st.titleZh || '')}" /></label>
            <label class="field"><span>需要花费金币（0 表示免费）</span><input type="number" class="st-price" min="0" value="${escapeHtml(safeNumAttr(buyPrice))}" /></label>
            <label class="field span-2"><span>选项说明 *</span><input type="text" class="st-desc" value="${escapeHtml(st.descZh || '')}" /></label>
            <label class="field"><span>选完后的流程</span><select class="st-next">${optionsHtml}</select></label>
            <label class="field"><span>选完切入探险流程（可选）</span><select class="st-new-set">${setOptionsList.join('')}</select></label>
          </div>
          <div class="step-reward-bar">
            <span class="muted">联动发卡：</span>
            <select class="st-reward-card-sel" data-sidx="${idx}">${cardPickerOptions}</select>
            <button type="button" class="btn btn-gold btn-xs" data-sact="spawnCard" data-sidx="${idx}" ${modCards.length ? '' : 'disabled'}>🎁 设为奖励这张卡</button>
          </div>
          <div class="step-action-badge">${escapeHtml(summarizeStepAction(st))}</div>
        </div>
      `;
    }).join('');

    stepsBox.querySelectorAll('.step-card').forEach((cardEl) => {
      const idx = parseInt(cardEl.dataset.sidx, 10);
      const st = ev.steps[idx];
      cardEl.querySelector('.st-title').addEventListener('input', (e) => { st.titleZh = e.target.value; markDirty(true); });
      cardEl.querySelector('.st-desc').addEventListener('input', (e) => { st.descZh = e.target.value; markDirty(true); });
      cardEl.querySelector('.st-price').addEventListener('change', (e) => {
        st.attributes = st.attributes || {};
        st.attributes.BuyPrice = Math.max(0, parseInt(e.target.value, 10) || 0);
        markDirty(true);
      });
      cardEl.querySelector('.st-next').addEventListener('change', (e) => {
        const val = e.target.value;
        st.nextEncounterOnSelection = val ? [{ id: val, weight: 1.0 }] : [];
        markDirty(true);
        renderEventDag();
      });
      cardEl.querySelector('.st-new-set')?.addEventListener('change', (e) => {
        const val = e.target.value.trim();
        if (val) st.newSetIdOnExit = val;
        else delete st.newSetIdOnExit;
        markDirty(true);
      });
    });

    stepsBox.querySelectorAll('button[data-sact]').forEach((btn) => {
      btn.addEventListener('click', () => {
        const idx = parseInt(btn.dataset.sidx, 10);
        const st = ev.steps[idx];
        const act = btn.dataset.sact;
        if (act === 'del') {
          ev.steps.splice(idx, 1);
        } else if (act === 'gold') {
          st.abilities = {
            '0': {
              id: '0',
              trigger: { $type: 'TTriggerOnCardSelected' },
              action: {
                $type: 'TActionPlayerModifyAttribute',
                attributeType: 'Gold',
                operation: 'Add',
                value: { $type: 'TFixedValue', value: 6.0 },
                target: { $type: 'TTargetPlayerAbsolute', targetMode: 'Player' },
              },
            },
          };
          toast('已设为「选择后获得 6 金币」！');
        } else if (act === 'upgrade') {
          st.abilities = {
            '0': {
              id: '0',
              trigger: { $type: 'TTriggerOnCardSelected' },
              action: {
                $type: 'TActionCardUpgrade',
                target: { $type: 'TTargetCardXMost', targetSection: 'SelfHand', targetMode: 'LeftMostCard' },
              },
            },
          };
          toast('已设为「选择后升级最左侧卡牌」！');
        } else if (act === 'spawnCard') {
          const cardEl = btn.closest('.step-card');
          const pickedId = cardEl?.querySelector('.st-reward-card-sel')?.value;
          const pickedCard = modCards.find((c) => c.customId === pickedId);
          if (!pickedId || !pickedCard) {
            toast('请先选择一张要奖励的卡牌。', 'err');
            return;
          }
          st.abilities = {
            '0': {
              id: '0',
              trigger: { $type: 'TTriggerOnCardSelected' },
              action: {
                $type: 'TActionGameSpawnCards',
                targetPlayer: { $type: 'TTargetPlayerAbsolute', targetMode: 'Player' },
                spawnCount: 1,
                spawnContext: {
                  $type: 'TSpawnContextQuery',
                  groups: [
                    {
                      $type: 'TSpawnGroup',
                      filters: [{ $type: 'TSpawnFilterIdList', ids: [pickedId] }],
                    },
                  ],
                },
              },
            },
          };
          if (!st.titleZh || st.titleZh.startsWith('奇遇选项') || st.titleZh === '领取 6 金币补给') {
            st.titleZh = `获得「${pickedCard.titleZh || pickedId}」`;
          }
          if (!st.descZh || st.descZh.includes('金币')) {
            st.descZh = `直接获得专属卡牌「${pickedCard.titleZh || pickedId}」。`;
          }
          toast(`已将选项 #${idx + 1} 设为奖励「${pickedCard.titleZh || pickedId}」！`);
        }
        markDirty(true);
        renderEventEditor();
        renderEventDag();
      });
    });

    window.WorkshopV14?.onEventEditorRendered?.();
  }

  // ── V4 事件扩展字段辅助函数（探险切入 / 舞台特效 / 战斗规则 / 商店规则） ────
  function populateEventNewSetSelect(ev) {
    const sel = $('evNewSetIdOnExit');
    if (!sel) return;
    const sets = state.workspace?.replacementSets || [];
    const curVal = ev?.newSetIdOnExit || '';
    const opts = ['<option value="">（不切换探险流程）</option>']
      .concat(sets.map((s) => `<option value="${escapeHtml(s.setId)}" ${s.setId === curVal ? 'selected' : ''}>切入探险 → ${escapeHtml(s.setId)}</option>`));
    if (curVal && !sets.some((s) => s.setId === curVal)) {
      opts.push(`<option value="${escapeHtml(curVal)}" selected>切入探险 → ${escapeHtml(curVal)}</option>`);
    }
    sel.innerHTML = opts.join('');
    sel.value = curVal;
  }

  function renderEventStageEffects(ev) {
    const box = $('evStageEffectsPills');
    if (!box) return;
    const active = new Set(Array.isArray(ev?.stageEffects) ? ev.stageEffects : []);
    box.innerHTML = STAGE_EFFECT_OPTIONS.map((opt) => `
      <button type="button" class="pill-btn ${active.has(opt.id) ? 'active' : ''}" data-ev-se="${escapeHtml(opt.id)}" title="${escapeHtml(opt.descZh)}">${escapeHtml(opt.nameZh)}</button>
    `).join('');
    box.querySelectorAll('[data-ev-se]').forEach((btn) => {
      btn.addEventListener('click', () => {
        const curEv = state.workspace?.events?.[state.selectedEventIdx];
        if (!curEv) return;
        const val = btn.dataset.evSe;
        const next = new Set(Array.isArray(curEv.stageEffects) ? curEv.stageEffects : []);
        if (next.has(val)) next.delete(val);
        else next.add(val);
        const arr = Array.from(next);
        if (arr.length) curEv.stageEffects = arr;
        else delete curEv.stageEffects;
        markDirty(true);
        renderEventStageEffects(curEv);
      });
    });
  }

  function populateEventCombatRulesForm(ev) {
    const cr = ev?.combatRules || {};
    const setNum = (id, val) => { if ($(id)) $(id).value = (val !== undefined && val !== null && val !== 0) ? safeNumAttr(val) : ''; };
    const setChk = (id, val) => { if ($(id)) $(id).checked = !!val; };
    setNum('evCrOpeningLagBurstMs', cr.openingLagBurstMs);
    setNum('evCrOpeningLagPlayerBoostPct', cr.openingLagPlayerBoostPct);
    setNum('evCrBossSwapPlayerIntervalMs', cr.bossSwapPlayerIntervalMs);
    setNum('evCrBossSwapChargeMs', cr.bossSwapChargeMs);
    if ($('evCrPoolGhostDayOffset')) {
      $('evCrPoolGhostDayOffset').value = (cr.poolGhostDayOffset !== undefined && cr.poolGhostDayOffset !== null && cr.poolGhostDayOffset !== 0)
        ? safeNumAttr(cr.poolGhostDayOffset) : '';
    }
    setNum('evCrHalfChargedIntervalMs', cr.halfChargedMulticastIntervalMs);
    setChk('evCrPoolGhostHistorical', cr.poolGhostRandomizeHistorical);
    setChk('evCrPoolGhostShrinkAll', cr.poolGhostShrinkAllToSmall);
    setChk('evCrPoolGhostAutoGraft', cr.poolGhostAutoGraftTopTwo);
    setChk('evCrCircularBoardTrial', cr.circularBoardTrial);
    $('evCombatRulesSection')?.classList.toggle('has-active-rules', Object.keys(cr).length > 0);
  }

  function syncEventCombatRulesFromForm(ev) {
    if (!ev) return;
    const out = {};
    const readInt = (id, min, max) => {
      const raw = $(id)?.value?.trim();
      if (!raw) return null;
      const n = parseInt(raw, 10);
      return Number.isFinite(n) ? Math.max(min, Math.min(max, n)) : null;
    };
    const readFloat = (id, min, max) => {
      const raw = $(id)?.value?.trim();
      if (!raw) return null;
      const n = parseFloat(raw);
      return Number.isFinite(n) ? Math.max(min, Math.min(max, n)) : null;
    };
    const lagMs = readInt('evCrOpeningLagBurstMs', 0, 3000);
    if (lagMs) out.openingLagBurstMs = lagMs;
    const lagBoost = readFloat('evCrOpeningLagPlayerBoostPct', 0, 200);
    if (lagBoost) out.openingLagPlayerBoostPct = lagBoost;
    const swapMs = readInt('evCrBossSwapPlayerIntervalMs', 0, 15000);
    if (swapMs) out.bossSwapPlayerIntervalMs = swapMs;
    const swapCharge = readInt('evCrBossSwapChargeMs', 0, 5000);
    if (swapCharge) out.bossSwapChargeMs = swapCharge;
    const dayOff = readInt('evCrPoolGhostDayOffset', -2, 3);
    if (dayOff !== null && dayOff !== 0) out.poolGhostDayOffset = dayOff;
    const halfMs = readInt('evCrHalfChargedIntervalMs', 0, 15000);
    if (halfMs) out.halfChargedMulticastIntervalMs = halfMs;
    if ($('evCrPoolGhostHistorical')?.checked) out.poolGhostRandomizeHistorical = true;
    if ($('evCrPoolGhostShrinkAll')?.checked) out.poolGhostShrinkAllToSmall = true;
    if ($('evCrPoolGhostAutoGraft')?.checked) out.poolGhostAutoGraftTopTwo = true;
    if ($('evCrCircularBoardTrial')?.checked) out.circularBoardTrial = true;

    if (Object.keys(out).length > 0) ev.combatRules = out;
    else delete ev.combatRules;
    $('evCombatRulesSection')?.classList.toggle('has-active-rules', Object.keys(out).length > 0);
  }

  function renderEventShopTagPills(ev) {
    const box = $('evSrFilterTagPills');
    if (!box) return;
    const tagList = (state.catalog?.tags && state.catalog.tags.length) ? state.catalog.tags.slice(0, 20) : FALLBACK_SHOP_TAGS;
    const selected = new Set(Array.isArray(ev?.shopRules?.filterTagChoicePool) ? ev.shopRules.filterTagChoicePool : []);
    box.innerHTML = tagList.map((t) => `
      <button type="button" class="pill-btn ${selected.has(t.id) ? 'active' : ''}" data-ev-srtag="${escapeHtml(t.id)}">${escapeHtml(t.nameZh || t.id)}</button>
    `).join('');
    box.querySelectorAll('[data-ev-srtag]').forEach((btn) => {
      btn.addEventListener('click', () => {
        const curEv = state.workspace?.events?.[state.selectedEventIdx];
        if (!curEv) return;
        const id = btn.dataset.evSrtag;
        const curList = ($('evSrFilterTagPool')?.value || '').split(/[,，\s]+/).map((s) => s.trim()).filter(Boolean);
        const set = new Set(curList);
        if (set.has(id)) set.delete(id);
        else set.add(id);
        if ($('evSrFilterTagPool')) $('evSrFilterTagPool').value = Array.from(set).join(', ');
        syncEventShopRulesFromForm(curEv);
        markDirty(true);
        renderEventShopTagPills(curEv);
      });
    });
  }

  function populateEventShopRulesForm(ev) {
    const sr = ev?.shopRules || {};
    if ($('evSrFilterTagPool')) {
      $('evSrFilterTagPool').value = Array.isArray(sr.filterTagChoicePool) ? sr.filterTagChoicePool.join(', ') : '';
    }
    if ($('evSrFreeRerolls')) $('evSrFreeRerolls').value = sr.freeRerolls ? safeNumAttr(sr.freeRerolls) : '';
    if ($('evSrDiscountPct')) $('evSrDiscountPct').value = sr.discountPct ? safeNumAttr(sr.discountPct) : '';
    if ($('evSrCrossHeroRatio')) $('evSrCrossHeroRatio').value = sr.crossHeroRatio ? safeNumAttr(sr.crossHeroRatio) : '';
    if ($('evSrBlindBoxCards')) $('evSrBlindBoxCards').checked = !!sr.blindBoxCards;
    if ($('evSrPurchaseDirectToStash')) $('evSrPurchaseDirectToStash').checked = !!sr.purchaseDirectToStash;
    if ($('evSrPreRollHistorical')) $('evSrPreRollHistorical').checked = !!sr.preRollHistoricalRevisions;
    renderEventShopTagPills(ev);
    $('evShopRulesSection')?.classList.toggle('has-active-rules', Object.keys(sr).length > 0);
  }

  function syncEventShopRulesFromForm(ev) {
    if (!ev) return;
    const out = {};
    const tags = ($('evSrFilterTagPool')?.value || '').split(/[,，\s]+/).map((s) => s.trim()).filter(Boolean);
    if (tags.length) out.filterTagChoicePool = Array.from(new Set(tags));
    const rerolls = parseInt($('evSrFreeRerolls')?.value || '', 10);
    if (Number.isFinite(rerolls) && rerolls > 0) out.freeRerolls = Math.min(20, rerolls);
    const disc = parseInt($('evSrDiscountPct')?.value || '', 10);
    if (Number.isFinite(disc) && disc > 0) out.discountPct = Math.min(80, disc);
    const ratio = parseFloat($('evSrCrossHeroRatio')?.value || '');
    if (Number.isFinite(ratio) && ratio > 0) out.crossHeroRatio = Math.max(0, Math.min(1, ratio));
    if ($('evSrBlindBoxCards')?.checked) out.blindBoxCards = true;
    if ($('evSrPurchaseDirectToStash')?.checked) out.purchaseDirectToStash = true;
    if ($('evSrPreRollHistorical')?.checked) out.preRollHistoricalRevisions = true;

    if (Object.keys(out).length > 0) ev.shopRules = out;
    else delete ev.shopRules;
    $('evShopRulesSection')?.classList.toggle('has-active-rules', Object.keys(out).length > 0);
  }

  // ── V4 从历史图鉴一键克隆旧版卡弹窗 ────────────────────────────────────────
  const historicalCache = { items: [], detailById: Object.create(null) };

  function formatHistoricalDiffSummary(rev) {
    if (typeof rev.diffSummaryZh === 'string' && rev.diffSummaryZh.trim()) return rev.diffSummaryZh.trim();
    if (typeof rev.summaryZh === 'string' && rev.summaryZh.trim()) return rev.summaryZh.trim();
    if (Array.isArray(rev.diffSummary) && rev.diffSummary.length > 0) {
      return rev.diffSummary.slice(0, 4).map((d) => {
        if (typeof d === 'string') return d;
        const lbl = d.label || '';
        if (d.before && d.after) return `${lbl}：${d.before} → ${d.after}`;
        return `${lbl}${d.after || d.before || ''}`;
      }).filter(Boolean).join(' · ');
    }
    if (Array.isArray(rev.diffHistoryLines) && rev.diffHistoryLines.length > 0) {
      return rev.diffHistoryLines.slice(0, 2).map((l) => (typeof l === 'string' ? l : l.text || '')).filter(Boolean).join('；');
    }
    return rev.isCurrent ? '当前版本基线' : '包含历史数值或效果差异，可直接克隆后自由加强改造';
  }

  function renderHistoricalRevisionsHtml(card, revisions) {
    const tid = card.templateId || card.id || '';
    const titleZh = card.titleZh || card.titleEn || tid;
    if (!Array.isArray(revisions) || revisions.length === 0) {
      return '<div class="muted">暂无可克隆的历史版本记录。</div>';
    }
    return revisions.map((rev) => {
      const sk = rev.stateKey || rev.versionTag || '';
      const verLabel = rev.versionRange || rev.versionTag || sk || '历史版本';
      const metaParts = [
        rev.startingTier ? `${TIER_ZH_MAP[rev.startingTier] || rev.startingTier}起步` : '',
        rev.size ? (SIZE_ZH_MAP[rev.size] || rev.size) : '',
        rev.cooldownText || '',
      ].filter(Boolean).join(' · ');
      const diffText = formatHistoricalDiffSummary(rev);
      const badgeHtml = rev.isCurrent
        ? '<span class="badge badge-muted">当前版</span>'
        : (rev.isRework ? '<span class="badge badge-yellow">重做版</span>' : '<span class="badge badge-blue">怀旧版</span>');
      return `
        <div class="hc-rev-row">
          <div class="hc-rev-info">
            <div class="hc-rev-head">
              ${badgeHtml}
              <strong>${escapeHtml(verLabel)}</strong>
              ${metaParts ? `<span class="muted">${escapeHtml(metaParts)}</span>` : ''}
            </div>
            <div class="hc-rev-diff">${escapeHtml(diffText)}</div>
          </div>
          <button type="button" class="btn btn-gold btn-xs"
            data-hc-clone="1"
            data-hc-tid="${escapeHtml(tid)}"
            data-hc-sk="${escapeHtml(sk)}"
            data-hc-title="${escapeHtml(titleZh)}"
            data-hc-ver="${escapeHtml(verLabel)}">🕰️ 一键克隆为独立怀旧卡</button>
        </div>
      `;
    }).join('');
  }

  function renderHistoricalSearchResults() {
    const box = $('hcResultsList');
    if (!box) return;
    if (!historicalCache.items.length) {
      box.innerHTML = '<div class="empty-hint">未找到匹配的历史版本卡牌，换个关键词试试（如：大气采样仪 / 狞猫 / 冰厨）。</div>';
      return;
    }
    box.innerHTML = historicalCache.items.map((card) => {
      const tid = card.templateId || card.id || '';
      const detail = historicalCache.detailById[tid];
      const revisions = Array.isArray(card.revisions) && card.revisions.length
        ? card.revisions
        : (Array.isArray(detail?.revisions) ? detail.revisions : null);
      const heroLabel = card.primaryHero
        ? lookupZhName(state.catalog?.heroes, card.primaryHero)
        : ((card.heroes || []).map((h) => lookupZhName(state.catalog?.heroes, h)).join(' / ') || '通用');
      const revCount = card.versionCount || (revisions ? revisions.length : 0);
      return `
        <div class="hc-card-box" data-hc-card="${escapeHtml(tid)}">
          <div class="hc-card-head">
            <div>
              <span class="hc-card-title">${escapeHtml(card.titleZh || card.titleEn || tid)}</span>
              ${card.titleEn ? `<span class="muted" style="margin-left:6px;">${escapeHtml(card.titleEn)}</span>` : ''}
            </div>
            <div class="btn-row">
              <span class="badge badge-blue">${escapeHtml(heroLabel)}</span>
              ${revCount ? `<span class="badge badge-muted">共 ${revCount} 个版本</span>` : ''}
              ${!revisions ? `<button type="button" class="btn btn-outline btn-xs" data-hc-expand="${escapeHtml(tid)}">📂 查看全部历史版本</button>` : ''}
            </div>
          </div>
          <div class="hc-revisions-list">
            ${revisions
              ? renderHistoricalRevisionsHtml(card, revisions)
              : '<div class="muted">点击右上角「查看全部历史版本」展开版本差异并一键克隆。</div>'}
          </div>
        </div>
      `;
    }).join('');

    box.querySelectorAll('[data-hc-expand]').forEach((btn) => {
      btn.addEventListener('click', () => loadHistoricalCardDetail(btn.dataset.hcExpand, btn));
    });
    box.querySelectorAll('[data-hc-clone]').forEach((btn) => {
      btn.addEventListener('click', () => cloneHistoricalCardRevision(
        btn.dataset.hcTid,
        btn.dataset.hcSk,
        btn.dataset.hcTitle,
        btn.dataset.hcVer,
        btn
      ));
    });
  }

  async function searchHistoricalCards() {
    const statusEl = $('hcStatusText');
    const box = $('hcResultsList');
    const q = ($('hcSearchInput')?.value || '').trim();
    if (statusEl) statusEl.textContent = '正在检索历史版本图鉴...';
    if (box) box.innerHTML = '<div class="empty-hint">检索中...</div>';
    try {
      const params = new URLSearchParams({ q, limit: '30' });
      const res = await apiFetch(`/api/workshop/historical-cards?${params}`);
      if (!res.ok) {
        const msg = res.data?.messageZh || res.data?.error || `查询历史图鉴失败（HTTP ${res.status}）`;
        if (statusEl) statusEl.textContent = msg;
        if (box) box.innerHTML = `<div class="empty-hint">${escapeHtml(msg)}</div>`;
        return;
      }
      const list = res.data?.items || res.data?.cards || res.data?.results || (Array.isArray(res.data) ? res.data : []);
      historicalCache.items = Array.isArray(list) ? list : [];
      const total = res.data?.total ?? historicalCache.items.length;
      if (statusEl) {
        statusEl.textContent = `命中 ${total} 张历史版本卡牌（当前展示 ${historicalCache.items.length} 张），选择任意旧版点击克隆即可进入编辑。`;
      }
      renderHistoricalSearchResults();
    } catch (err) {
      const msg = `查询历史图鉴异常：${err?.message || err}`;
      if (statusEl) statusEl.textContent = msg;
      if (box) box.innerHTML = `<div class="empty-hint">${escapeHtml(msg)}</div>`;
    }
  }

  async function loadHistoricalCardDetail(templateId, btn) {
    if (!templateId) return;
    if (btn) { btn.disabled = true; btn.textContent = '加载中...'; }
    try {
      const res = await apiFetch(`/api/workshop/historical-cards/${encodeURIComponent(templateId)}`);
      if (!res.ok) {
        toast(res.data?.messageZh || res.data?.error || '读取历史版本详情失败', 'err');
        if (btn) { btn.disabled = false; btn.textContent = '📂 查看全部历史版本'; }
        return;
      }
      historicalCache.detailById[templateId] = res.data?.card || res.data;
      renderHistoricalSearchResults();
    } catch (err) {
      toast(`读取历史版本异常：${err?.message || err}`, 'err');
      if (btn) { btn.disabled = false; btn.textContent = '📂 查看全部历史版本'; }
    }
  }

  async function cloneHistoricalCardRevision(templateId, stateKey, titleZh, verLabel, btn) {
    if (!state.workspace) {
      toast('请先在「1 我的扩展包」新建或选择一个扩展包！', 'err');
      $('historicalCloneModal')?.classList.add('hidden');
      switchTab('overview');
      return;
    }
    const modId = state.workspace.manifest.id;
    const prevText = btn ? btn.textContent : '';
    if (btn) { btn.disabled = true; btn.textContent = '克隆中...'; }
    try {
      const slugHint = `retro_${String(stateKey || 'old').replace(/[^a-z0-9_]/gi, '_').slice(0, 14)}`;
      const suggestedId = generateUniqueCardId(modId, slugHint);
      const res = await apiFetch('/api/workshop/historical-cards/clone', {
        method: 'POST',
        json: {
          templateId,
          stateKey,
          modId,
          customId: suggestedId,
        },
      });
      if (!res.ok) {
        toast(res.data?.messageZh || res.data?.error || `克隆历史卡失败（HTTP ${res.status}）`, 'err');
        if (btn) { btn.disabled = false; btn.textContent = prevText; }
        return;
      }
      const cloned = res.data?.card || res.data?.cloneDraftTemplate || res.data?.draft || (res.data?.customId ? res.data : null);
      if (!cloned || typeof cloned !== 'object') {
        toast('服务端未返回可用的怀旧卡草稿数据。', 'err');
        if (btn) { btn.disabled = false; btn.textContent = prevText; }
        return;
      }
      delete cloned.baseVisualTemplateId;
      if (!cloned.customId || !String(cloned.customId).startsWith(`${modId}:`)
        || state.workspace.cards.some((c) => c.customId === cloned.customId)) {
        const baseSlug = (String(cloned.customId || slugHint).split(':').pop() || slugHint).replace(/[^a-z0-9_]/gi, '_');
        cloned.customId = generateUniqueCardId(modId, baseSlug);
      }
      cloned.spawningEligibility = cloned.spawningEligibility || 'Always';
      state.workspace.cards.push(cloned);
      state.selectedCardIdx = state.workspace.cards.length - 1;
      state.selectedPatchIdx = -1;

      markDirty(true);
      updateCounts();
      renderMineLists();
      switchSubTab('mine');
      renderCardOrPatchEditor();
      $('historicalCloneModal')?.classList.add('hidden');
      toast(res.data?.messageZh || `已将「${titleZh}（${verLabel}）」克隆为独立怀旧新卡，可直接改数值或加效果！`, 'ok');
    } catch (err) {
      toast(`克隆历史卡异常：${err?.message || err}`, 'err');
      if (btn) { btn.disabled = false; btn.textContent = prevText; }
    }
  }

  function renderEventDag() {
    const svg = $('eventDagSvg');
    const events = state.workspace?.events || [];
    if (!events.length) {
      svg.innerHTML = '<text x="500" y="95" text-anchor="middle" fill="#6c8299" font-size="14">当前 Mod 暂无奇遇事件节点</text>';
      $('dagStatusText').textContent = '实时三色 DFS 检测：暂无奇遇事件';
      return;
    }

    // 建图与三色 DFS 检环
    const graph = new Map();
    const idSet = new Set(events.map((e) => e.eventId));
    const edges = [];
    events.forEach((ev) => {
      graph.set(ev.eventId, []);
      (ev.steps || []).forEach((st) => {
        (st.nextEncounterOnSelection || []).forEach((n) => {
          if (!n.id) return;
          graph.get(ev.eventId).push(n.id);
          edges.push({ from: ev.eventId, to: n.id, label: st.titleZh || st.customId, dangling: !idSet.has(n.id) });
        });
      });
    });

    const color = new Map();
    let hasCycle = false;
    function dfs(u) {
      color.set(u, 1);
      for (const v of (graph.get(u) || [])) {
        if (!idSet.has(v)) continue;
        if (color.get(v) === 1) hasCycle = true;
        else if (!color.get(v)) dfs(v);
      }
      color.set(u, 2);
    }
    events.forEach((ev) => { if (!color.get(ev.eventId)) dfs(ev.eventId); });

    $('dagStatusText').textContent = hasCycle
      ? '⚠️ 危险：检测到奇遇循环跳转环路！请立即断开红线边，否则 Gate #6 将阻断发布！'
      : `✅ 实时三色 DFS 检测通过：共 ${events.length} 个奇遇节点，${edges.length} 条跳转边，严格无环。`;
    $('dagStatusText').style.color = hasCycle ? 'var(--status-red)' : 'var(--status-green)';

    // 简易水平布局渲染 SVG
    const pos = new Map();
    const gap = Math.max(200, Math.floor(900 / Math.max(1, events.length)));
    events.forEach((ev, idx) => {
      pos.set(ev.eventId, { x: 110 + idx * gap, y: 90 });
    });

    let html = `<defs><marker id="arrowGold" viewBox="0 0 10 10" refX="8" refY="5" markerWidth="6" markerHeight="6" orient="auto"><path d="M 0 0 L 10 5 L 0 10 z" fill="${hasCycle ? '#f25f6d' : '#d8a444'}"/></marker></defs>`;
    edges.forEach((ed) => {
      const p1 = pos.get(ed.from);
      const p2 = pos.get(ed.to);
      if (!p1 || !p2) return;
      const stroke = hasCycle || ed.dangling ? '#f25f6d' : '#d8a444';
      if (ed.from === ed.to) {
        html += `<path d="M ${p1.x} ${p1.y - 24} C ${p1.x - 50} ${p1.y - 80}, ${p1.x + 50} ${p1.y - 80}, ${p1.x + 12} ${p1.y - 24}" fill="none" stroke="${stroke}" stroke-width="2.5" marker-end="url(#arrowGold)"/>`;
      } else {
        html += `<line x1="${p1.x + 76}" y1="${p1.y}" x2="${p2.x - 82}" y2="${p2.y}" stroke="${stroke}" stroke-width="2.5" marker-end="url(#arrowGold)"/>`;
      }
    });
    events.forEach((ev) => {
      const p = pos.get(ev.eventId);
      html += `
        <g>
          <rect x="${p.x - 76}" y="${p.y - 24}" width="152" height="48" rx="8" fill="#13253c" stroke="${hasCycle ? '#f25f6d' : '#f4d38a'}" stroke-width="1.5"/>
          <text x="${p.x}" y="${p.y - 2}" text-anchor="middle" fill="#f4d38a" font-size="12.5" font-weight="700">${escapeHtml((ev.titleZh || ev.eventId).slice(0, 12))}</text>
          <text x="${p.x}" y="${p.y + 15}" text-anchor="middle" fill="#9fb3c8" font-size="10.5">${(ev.steps || []).length} 选项</text>
        </g>`;
    });
    svg.innerHTML = html;
  }

  // ── Tab 4: 10 道防 Bug 铁闸 & 50 场真实战斗体检 + 发布热重载 ───────────────
  async function runTenGateValidation(useInMemoryDraft = true) {
    if (!state.workspace) {
      toast('请先在 Tab 1 选择或新建一个 Mod。', 'err');
      return;
    }
    readManifestForm();
    const modId = state.workspace.manifest.id || state.currentModId || 'draft-mod';
    switchTab('validate');
    const summaryEl = $('valSummaryBanner');
    if (summaryEl) {
      summaryEl.textContent = '⏳ 正在隔离沙盒中执行 10 道防 Bug 铁闸 + 50 场真实 CombatSimulator 压测，请稍候...';
      summaryEl.style.color = '';
      summaryEl.classList.remove('is-pass', 'is-fail');
    }
    $('gatesGrid').innerHTML = '<div class="empty-hint">压测引擎运行中...</div>';

    const payload = useInMemoryDraft ? { draft: buildCleanWorkspacePayload(state.workspace), matches: 50, seed: 2026131 } : { matches: 50, seed: 2026131 };
    const res = await apiFetch(`/api/workshop/mods/${encodeURIComponent(modId)}/validate`, {
      method: 'POST',
      json: payload,
    });
    if (!res.ok) {
      toast(`体检请求失败：${res.data?.error || res.status}`, 'err');
      return;
    }

    state.lastValidation = res.data;
    renderValidationReport(res.data);
  }

  function renderValidationReport(rep) {
    // 体检摘要独立于 .panel-header 下方全宽展示，避免长文案挤压顶部 3 按钮折行
    const summaryEl = $('valSummaryBanner');
    if (summaryEl) {
      summaryEl.textContent = `${rep.passed ? '✅' : '❌'} ${rep.summaryZh}（总耗时 ${rep.totalDurationMs}ms）`;
      summaryEl.style.color = rep.passed ? 'var(--status-green)' : 'var(--status-red)';
      summaryEl.classList.toggle('is-pass', !!rep.passed);
      summaryEl.classList.toggle('is-fail', !rep.passed);
    }
    $('btnPublishReload').disabled = !(rep.passed && state.meta?.canWrite);

    const sr = rep.combatStressReport;
    const dash = $('stressDashboard');
    if (sr) {
      dash.classList.remove('hidden');
      $('kpiMatches').textContent = `${sr.matchesRun} 场`;
      $('kpiExceptions').textContent = String(sr.exceptions);
      $('kpiExceptions').className = sr.exceptions === 0 ? 'ok' : 'bad';
      $('kpiTiming').textContent = `${sr.avgMatchMs} / ${sr.maxMatchMs}ms`;
      $('kpiTimeouts').textContent = String(sr.maxDurationHits);
      $('kpiWinRate').textContent = `${sr.modSideWinRatePct}%`;
      $('kpiBalanceHint').textContent = sr.balanceHintZh;
      $('winrateMarker').style.left = `${Math.max(2, Math.min(98, sr.modSideWinRatePct))}%`;
    } else {
      dash.classList.add('hidden');
    }

    const grid = $('gatesGrid');
    grid.innerHTML = (rep.gates || []).map((g) => {
      const icon = g.status === 'PASS' ? '🟢' : (g.status === 'WARN' ? '🟡' : (g.status === 'FAIL' ? '🔴' : '⚪'));
      const issuesHtml = (g.issues || []).length
        ? `<div class="gate-issues">${g.issues.map((it) => `
            <div class="issue-row">
              <div><strong>[${escapeHtml(it.code)}]</strong> ${escapeHtml(it.message)}</div>
              ${it.fixHintZh ? `<div class="issue-hint">💡 修复建议：${escapeHtml(it.fixHintZh)}</div>` : ''}
            </div>
          `).join('')}</div>`
        : '<div class="muted" style="margin-top:6px;">全部检测点通过，零问题。</div>';

      return `
        <div class="gate-card ${escapeHtml(g.status)}">
          <div class="gate-head">
            <span>${icon} ${escapeHtml(g.nameZh)}</span>
            <span class="muted">${g.durationMs}ms</span>
          </div>
          ${issuesHtml}
        </div>
      `;
    }).join('');
  }

  async function publishAndReload() {
    if (!state.workspace) return;
    if (state.dirty) {
      const saved = await saveDraft();
      if (!saved) return;
    }
    const modId = state.workspace.manifest.id;
    const res = await apiFetch(`/api/workshop/mods/${encodeURIComponent(modId)}/publish-reload`, { method: 'POST' });
    if (!res.ok) {
      toast(res.data?.messageZh || res.data?.error || `发布被拦截（HTTP ${res.status}）`, 'err');
      if (res.data?.validation) renderValidationReport(res.data.validation);
      return;
    }
    toast(res.data.messageZh || '发布并热重载成功！', 'ok');
    await Promise.all([loadMeta(), loadModsList(), loadCommunityMods()]);
  }

  // ── 社区 Mod 列表、上传、下载与服主全服开关 ─────────────────────────────────
  function getCommunityPlayerName() {
    const val = ($('communityPlayerName')?.value || '').trim();
    if (val) localStorage.setItem('bazaar_community_player_name', val);
    return val;
  }

  async function loadCommunityMods() {
    const grid = $('communityModGrid');
    if (!grid) return;
    const playerName = getCommunityPlayerName();
    const headers = {};
    if (playerName) headers['X-Player-Name'] = encodeURIComponent(playerName);
    const sec = getUploaderSecretForMod('');
    if (sec) headers['X-Uploader-Secret'] = sec;
    const res = await apiFetch('/api/community/mods', { headers });
    if (!res.ok) {
      grid.innerHTML = `<div class="empty-hint">加载社区 Mod 列表失败（HTTP ${res.status}）</div>`;
      return;
    }
    state.communityMods = res.data.mods || [];
    const stats = $('communityStatsText');
    if (stats) {
      stats.textContent = `当前共 ${state.communityMods.length} 个可用 Mod（含全服启用与社区上传）；上传自动经过 10 项安全检测与 25 场模拟对战`;
    }
    renderCommunityMods();
  }

  function renderCommunityMods() {
    const grid = $('communityModGrid');
    if (!grid) return;
    if (!state.communityMods.length) {
      grid.innerHTML = '<div class="empty-hint">目前还没有社区 Mod，点击右上角「上传本地 Mod」就可以分享你的 .bazaarmod.zip。</div>';
      return;
    }
    const isAdmin = !!state.meta?.canWrite;
    grid.innerHTML = state.communityMods.map((m) => {
      const badge = m.isServerDefault
        ? '<span class="badge badge-green">全服启用</span>'
        : '<span class="badge badge-blue">社区</span>';
      const authorText = m.uploaderName || m.author || '玩家';
      const dlHref = apiUrl(`/api/community/mods/${encodeURIComponent(m.modId)}/download`);
      const hasLocalSecret = Boolean(getUploaderSecretForMod(m.modId));
      const canDelete = Boolean(m.canDelete || hasLocalSecret);
      let adminToggleBtn = '';
      if (isAdmin || m.canToggleServerDefault) {
        if (m.isServerDefault) {
          adminToggleBtn = `<button class="btn btn-subtle btn-xs" data-comm-act="server-off" data-id="${escapeHtml(m.modId)}">取消全服启用</button>`;
        } else if (m.isInCommunityStore || m.canToggleServerDefault) {
          adminToggleBtn = `<button class="btn btn-gold btn-xs" data-comm-act="server-on" data-id="${escapeHtml(m.modId)}">设为全服启用</button>`;
        }
      }
      const delBtn = canDelete
        ? `<button class="btn btn-danger btn-xs" data-comm-act="delete" data-id="${escapeHtml(m.modId)}">删除</button>`
        : '';
      const mechCount = m.mechanicCount ?? m.customMechanicCount ?? 0;
      return `
        <div class="community-card">
          <div class="mod-item-head">
            <span class="mod-item-title">${escapeHtml(m.name || m.modId)} <small class="muted">(${escapeHtml(m.modId)})</small></span>
            ${badge}
          </div>
          <div class="mod-item-meta">
            <span>v${escapeHtml(m.version || '1.0.0')}</span>
            <span>作者：${escapeHtml(authorText)}</span>
            <span>新卡 ${m.customCardCount || 0}</span>
            <span>机制 ${mechCount}</span>
            <span>奇遇 ${m.customEventCount || 0}</span>
            <span>卡图 ${m.assetCount || 0}</span>
            <span>下载 ${m.downloadCount || 0}</span>
          </div>
          <div class="community-desc">${escapeHtml(m.description || '暂无简介')}</div>
          <div class="community-actions">
            <a class="btn btn-outline btn-xs" href="${dlHref}" download>⬇ 下载到本地</a>
            ${adminToggleBtn}
            ${delBtn}
          </div>
        </div>
      `;
    }).join('');

    grid.querySelectorAll('button[data-comm-act]').forEach((btn) => {
      btn.addEventListener('click', () => handleCommunityModAction(btn.dataset.commAct, btn.dataset.id));
    });
  }

  function showUploaderSecretBanner(modId, secret) {
    const banner = $('communitySecretBanner');
    const txt = $('communitySecretText');
    if (!banner || !txt || !secret) return;
    state.lastIssuedSecret = secret;
    txt.textContent = `🔑 已为「${modId}」签发作者管理凭证（仅保存在当前会话中，如需后续更新或删除请妥善复制备份）：${secret}`;
    banner.classList.remove('hidden');
  }

  async function uploadCommunityZipFile(file) {
    let playerName = getCommunityPlayerName();
    if (!playerName) {
      const entered = prompt('请输入你的上传昵称（用来标记作者，之后只有你和服主能删除这个包）：', '玩家');
      if (entered === null) return;
      playerName = entered.trim() || '玩家';
      if ($('communityPlayerName')) $('communityPlayerName').value = playerName;
      localStorage.setItem('bazaar_community_player_name', playerName);
    }
    const fd = new FormData();
    fd.append('file', file, file.name);
    const headers = { 'X-Player-Name': encodeURIComponent(playerName) };
    const guessedModId = file.name.replace(/(-[0-9].*)?\.bazaarmod\.zip$/i, '').replace(/\.zip$/i, '');
    const existingSecret = getUploaderSecretForMod(guessedModId);
    if (existingSecret) headers['X-Uploader-Secret'] = existingSecret;

    toast('正在上传并执行安全检测与 25 场模拟对战，请稍候...');
    const res = await apiFetch('/api/community/mods/upload', {
      method: 'POST',
      headers,
      body: fd
    });
    if (!res.ok) {
      toast(res.data?.messageZh || res.data?.error || `上传未通过（HTTP ${res.status}）`, 'err');
      const valReport = res.data?.validation || res.data?.report;
      if (valReport) {
        switchTab('validate');
        renderValidationReport(valReport);
      }
      return;
    }
    const issuedSecret = res.data?.uploaderSecret || res.headers?.get('X-Uploader-Secret') || '';
    const uploadedModId = res.data?.mod?.modId || guessedModId;
    if (issuedSecret && uploadedModId) {
      saveUploaderSecret(uploadedModId, issuedSecret);
      showUploaderSecretBanner(uploadedModId, issuedSecret);
    }
    toast(res.data?.messageZh || '上传成功！现在大家都可以下载或开房选用了。', 'ok');
    await loadCommunityMods();
  }

  async function handleCommunityModAction(action, modId) {
    if (!modId) return;
    const playerName = getCommunityPlayerName();
    const headers = {};
    if (playerName) headers['X-Player-Name'] = encodeURIComponent(playerName);
    const secret = getUploaderSecretForMod(modId);
    if (secret) headers['X-Uploader-Secret'] = secret;

    if (action === 'delete') {
      if (!confirm(`确定删除社区 Mod「${modId}」吗？`)) return;
      const res = await apiFetch(`/api/community/mods/${encodeURIComponent(modId)}`, { method: 'DELETE', headers });
      if (!res.ok) {
        toast(res.data?.messageZh || res.data?.error || `删除失败（HTTP ${res.status}）`, 'err');
        return;
      }
      toast(res.data?.messageZh || '已删除。', 'ok');
      await loadCommunityMods();
      return;
    }

    if (action === 'server-on' || action === 'server-off') {
      const enabled = action === 'server-on';
      const res = await apiFetch(`/api/community/mods/${encodeURIComponent(modId)}/server-default`, {
        method: 'POST',
        json: { enabled }
      });
      if (!res.ok) {
        toast(res.data?.messageZh || res.data?.error || `操作失败（HTTP ${res.status}）`, 'err');
        return;
      }
      toast(res.data?.messageZh || (enabled ? '已设为全服启用' : '已取消全服启用'), 'ok');
      await Promise.all([loadMeta(), loadModsList(), loadCommunityMods()]);
    }
  }

  // ── 事件绑定 ──────────────────────────────────────────────────────────────
  function bindGlobalEvents() {
    document.querySelectorAll('.tab-btn').forEach((b) => {
      b.addEventListener('click', () => switchTab(b.dataset.tab));
    });
    document.querySelectorAll('.subtab').forEach((b) => {
      b.addEventListener('click', () => switchSubTab(b.dataset.sub));
    });

    $('btnToggleTokenBox')?.addEventListener('click', () => {
      state.tokenBoxManualExpanded = !state.tokenBoxManualExpanded;
      syncTokenBoxVisibility(state.meta);
      if (state.tokenBoxManualExpanded) $('workshopTokenInput')?.focus();
    });

    $('btnApplyToken').addEventListener('click', async () => {
      state.token = $('workshopTokenInput').value.trim();
      try { localStorage.removeItem('bazaar_workshop_token'); } catch { }
      if (state.token) sessionStorage.setItem('bazaar_workshop_token', state.token);
      else sessionStorage.removeItem('bazaar_workshop_token');
      await Promise.all([loadMeta(), loadModsList(), loadCommunityMods()]);
      toast(state.meta?.canWrite ? '已解锁公网写权限（仅当前浏览器会话有效）！' : '口令未匹配或服务端未开启 Token 写权限。', state.meta?.canWrite ? 'ok' : 'err');
    });

    $('btnQuickSave').addEventListener('click', saveDraft);
    $('btnOverviewSave').addEventListener('click', saveDraft);
    $('btnQuickValidate').addEventListener('click', () => runTenGateValidation(true));
    $('btnRunValidateDraft').addEventListener('click', () => runTenGateValidation(true));
    $('btnPublishReload').addEventListener('click', publishAndReload);
    $('btnGoToCards').addEventListener('click', () => switchTab('cards'));
    $('btnRefreshMods').addEventListener('click', loadModsList);

    // 社区 Mod 列表与上传
    $('btnCommunityRefresh')?.addEventListener('click', loadCommunityMods);
    $('btnCommunityUpload')?.addEventListener('click', () => $('communityZipInput')?.click());
    $('communityZipInput')?.addEventListener('change', (e) => {
      const f = e.target.files?.[0];
      e.target.value = '';
      if (f) uploadCommunityZipFile(f);
    });
    $('communityPlayerName')?.addEventListener('change', () => {
      getCommunityPlayerName();
      loadCommunityMods();
    });
    $('communityUploaderSecret')?.addEventListener('change', loadCommunityMods);
    $('btnCopyUploaderSecret')?.addEventListener('click', async () => {
      if (!state.lastIssuedSecret) return;
      try {
        await navigator.clipboard.writeText(state.lastIssuedSecret);
        toast('已复制 X-Uploader-Secret 管理凭证到剪贴板！');
      } catch {
        toast('请手动选中横幅中的凭证文本复制。', 'err');
      }
    });
    $('btnDismissSecretBanner')?.addEventListener('click', () => {
      $('communitySecretBanner')?.classList.add('hidden');
    });

    // 新建空白 Mod
    $('btnNewMod').addEventListener('click', () => $('newModModal').classList.remove('hidden'));
    $('btnCancelNewMod').addEventListener('click', () => $('newModModal').classList.add('hidden'));
    $('btnConfirmNewMod').addEventListener('click', async () => {
      const id = $('newModIdInput').value.trim().toLowerCase().replace(/[^a-z0-9-]/g, '-');
      const name = $('newModNameInput').value.trim();
      const author = $('newModAuthorInput').value.trim() || '社区创作者';
      if (!/^[a-z0-9][a-z0-9-]{1,62}[a-z0-9]$|^[a-z0-9]{2}$/.test(id)) {
        toast('Mod ID 必须为 2~64 位小写字母、数字或连字符！', 'err');
        return;
      }
      state.currentModId = id;
      state.workspace = {
        manifest: {
          schemaVersion: 1, id, name: name || id, version: '1.0.0', author,
          description: '通过大盗扎零代码 Web 创意工坊创建。',
          scope: 'multiplayer-safe', affectsGhostPool: false, enabledByDefault: false, loadOrder: 100,
          dependencies: [], contentRoots: {}
        },
        cards: [], patches: [], events: [], monsters: [], modes: [], mechanics: [], mutators: [], replacementSets: [], localization: null
      };
      state.assets = [];
      state.selectedCardIdx = -1;
      state.selectedPatchIdx = -1;
      state.selectedEventIdx = -1;
      $('newModModal').classList.add('hidden');
      syncManifestForm();
      renderMineLists();
      renderCardOrPatchEditor();
      renderEventList();
      renderEventEditor();
      window.WonderlandDirector?.onWorkspaceLoaded?.();
      await saveDraft();
    });

    // 导出与删除 Mod（改用 fetch，优雅捕获 HTTP 422 病包阻断并支持可选草稿备份导出）
    async function downloadWorkshopZip(allowDraft = false) {
      if (!state.currentModId) return;
      const qs = allowDraft ? '?allowDraft=true' : '';
      const headers = state.token ? { 'X-Workshop-Token': state.token } : {};
      const resp = await fetch(apiUrl(`/api/workshop/mods/${encodeURIComponent(state.currentModId)}/export${qs}`), { headers });
      if (!resp.ok) {
        const ct = resp.headers.get('content-type') || '';
        const errData = ct.includes('application/json') ? await resp.json() : { error: await resp.text() };
        toast(errData.messageZh || errData.error || `导出失败（HTTP ${resp.status}）`, 'err');
        const valReport = errData.validation || errData.report;
        if (valReport) {
          switchTab('validate');
          renderValidationReport(valReport);
        }
        if (resp.status === 422 && !allowDraft && confirm('当前 Mod 存在未修复的体检错误，禁止作为成品发布导出。\n是否仍要导出仅用于个人备份的未完成草稿包（带 isDraftExport 标记）？')) {
          await downloadWorkshopZip(true);
        }
        return;
      }
      const blob = await resp.blob();
      const disp = resp.headers.get('content-disposition') || '';
      const m = /filename\*?=(?:UTF-8''|"?)([^";\r\n"]+)/i.exec(disp);
      const fname = m ? decodeURIComponent(m[1]) : `${state.currentModId}.bazaarmod.zip`;
      const url = URL.createObjectURL(blob);
      const a = document.createElement('a');
      a.href = url;
      a.download = fname;
      document.body.appendChild(a);
      a.click();
      a.remove();
      setTimeout(() => URL.revokeObjectURL(url), 1000);
      toast(allowDraft ? '已导出未完成草稿备份包。' : '已安全打包导出 .bazaarmod.zip！');
    }
    $('btnExportCurrentZip').addEventListener('click', () => downloadWorkshopZip(false));
    $('btnDeleteCurrentMod').addEventListener('click', async () => {
      if (!state.currentModId) return;
      if (!confirm(`确认永久删除草稿 Mod「${state.currentModId}」吗？此操作不可撤销。`)) return;
      const res = await apiFetch(`/api/workshop/mods/${encodeURIComponent(state.currentModId)}`, { method: 'DELETE' });
      if (!res.ok) {
        toast(res.data?.error || '删除失败', 'err');
        return;
      }
      toast(res.data.messageZh || '已删除！');
      state.currentModId = null;
      state.workspace = null;
      await loadModsList();
      if (state.mods.length) await openMod(state.mods[0].id);
    });

    // 导入 .bazaarmod.zip
    const zipDz = $('zipDropzone');
    $('btnSelectZip').addEventListener('click', () => $('zipFileInput').click());
    $('zipFileInput').addEventListener('change', (e) => {
      if (e.target.files?.[0]) importZipFile(e.target.files[0]);
    });
    zipDz.addEventListener('dragover', (e) => { e.preventDefault(); zipDz.classList.add('dragover'); });
    zipDz.addEventListener('dragleave', () => zipDz.classList.remove('dragover'));
    zipDz.addEventListener('drop', (e) => {
      e.preventDefault(); zipDz.classList.remove('dragover');
      if (e.dataTransfer.files?.[0]) importZipFile(e.dataTransfer.files[0]);
    });

    // 清单字段变更
    ['mfId', 'mfName', 'mfVersion', 'mfAuthor', 'mfScope', 'mfLoadOrder', 'mfDesc'].forEach((id) => {
      $(id).addEventListener('input', readManifestForm);
    });

    // 原版搜索防抖
    const triggerSearch = () => {
      clearTimeout(state.searchTimer);
      state.searchTimer = setTimeout(searchBaseCards, 180);
    };
    $('baseSearchInput').addEventListener('input', triggerSearch);
    $('baseFilterType').addEventListener('change', searchBaseCards);
    $('baseFilterSize').addEventListener('change', searchBaseCards);
    $('baseFilterHero').addEventListener('change', searchBaseCards);

    // 空白新卡
    $('btnBlankCustomCard').addEventListener('click', () => {
      if (!state.workspace) return;
      const modId = state.workspace.manifest.id;
      const idx = state.workspace.cards.length + 1;
      const newCard = {
        customId: generateUniqueCardId(modId, `custom_item_${idx}`),
        type: 'Item', size: 'Small', startingTier: 'Bronze', spawningEligibility: 'Always',
        heroes: ['Vanessa', 'Dooley', 'Pygmalien', 'Mak', 'Karnok', 'Jules', 'Stelle', 'Hero8'], tags: ['Weapon'], hiddenTags: ['Damage'],
        titleZh: `原创星港短刃 #${idx}`, titleEn: `Custom Blade ${idx}`,
        descZh: '使用全中文创意工坊打造的原创武器。',
        activeTooltipsZh: ['造成 {attr.DamageAmount} 点伤害'],
        passiveTooltipsZh: [],
        tiers: {
          Bronze: { attributes: { CooldownMax: 4000, DamageAmount: 15 }, abilityIds: ['0'], auraIds: [] },
          Silver: { attributes: { CooldownMax: 4000, DamageAmount: 30 }, abilityIds: ['0'], auraIds: [] },
          Gold: { attributes: { CooldownMax: 3500, DamageAmount: 60 }, abilityIds: ['0'], auraIds: [] },
          Diamond: { attributes: { CooldownMax: 3500, DamageAmount: 120 }, abilityIds: ['0'], auraIds: [] },
        },
        abilities: {
          '0': {
            id: '0',
            trigger: { $type: 'TTriggerOnCardFired' },
            activeIn: 'HandOnly',
            action: { $type: 'TActionPlayerDamage', target: { $type: 'TTargetPlayerRelative', targetMode: 'Opponent' } }
          }
        },
        auras: {}
      };
      applyStandardPricesToCard(newCard);
      state.workspace.cards.push(newCard);
      state.selectedCardIdx = state.workspace.cards.length - 1;
      state.selectedPatchIdx = -1;
      markDirty(true);
      updateCounts();
      renderMineLists();
      renderCardOrPatchEditor();
    });

    // 自定义新卡表单双向同步
    const bindCe = (id, fn) => $(id)?.addEventListener('input', () => {
      const card = state.workspace?.cards[state.selectedCardIdx];
      if (!card) return;
      fn(card, $(id).value);
      markDirty(true);
      renderMineLists();
      updateLivePreview(card);
    });
    bindCe('ceCustomId', (c, v) => {
      c.customId = v.trim();
      updateStandaloneUuidReadout('ceStandaloneUuid', 'ceLegacyVisualNotice', c.customId, c);
    });
    bindCe('ceTitleZh', (c, v) => { c.titleZh = v; $('ceHeading').textContent = v || c.customId; });
    bindCe('ceTitleEn', (c, v) => { c.titleEn = v; });
    bindCe('ceType', (c, v) => {
      c.type = v;
      if (v !== 'Item') delete c.customSellEffect;
      if ($('ceAutoPriceChk')?.checked) applyStandardPricesToCard(c);
      populateCustomCardForm(c);
    });
    $('ceCustomSellEffect')?.addEventListener('change', () => {
      const card = state.workspace?.cards[state.selectedCardIdx];
      if (!card) return;
      const val = $('ceCustomSellEffect').value.trim();
      if (val && (card.type || 'Item') === 'Item') card.customSellEffect = val;
      else delete card.customSellEffect;
      markDirty(true);
      updateLivePreview(card);
    });
    // 从历史图鉴一键克隆旧版卡弹窗绑定
    $('btnOpenHistoricalCloneModal')?.addEventListener('click', () => {
      $('historicalCloneModal')?.classList.remove('hidden');
      $('hcSearchInput')?.focus();
      searchHistoricalCards();
    });
    $('btnCloseHistoricalClone')?.addEventListener('click', () => {
      $('historicalCloneModal')?.classList.add('hidden');
    });
    $('historicalCloneModal')?.addEventListener('click', (e) => {
      if (e.target === $('historicalCloneModal')) $('historicalCloneModal').classList.add('hidden');
    });
    $('btnHcSearch')?.addEventListener('click', searchHistoricalCards);
    $('hcSearchInput')?.addEventListener('keydown', (e) => {
      if (e.key === 'Enter') searchHistoricalCards();
    });
    bindCe('ceSize', (c, v) => {
      c.size = v;
      if ($('ceAutoPriceChk')?.checked) applyStandardPricesToCard(c);
      populateCustomCardForm(c);
    });
    bindCe('ceStartingTier', (c, v) => {
      c.startingTier = v;
      if ($('ceAutoPriceChk')?.checked) applyStandardPricesToCard(c);
      populateCustomCardForm(c);
    });
    $('ceSpawnEligibility')?.addEventListener('change', () => {
      const card = state.workspace?.cards[state.selectedCardIdx];
      if (!card) return;
      card.spawningEligibility = $('ceSpawnEligibility').value || 'Always';
      $('ceGuidOnlyBanner')?.classList.toggle('hidden', card.spawningEligibility !== 'GuidOnly');
      markDirty(true);
      renderMineLists();
      updateLivePreview(card);
    });
    $('btnGoLinkInEvent')?.addEventListener('click', () => {
      switchTab('events');
      if (state.workspace && (!state.workspace.events || state.workspace.events.length === 0)) {
        $('btnNewEvent')?.click();
        toast('已为你新建一个联动奇遇草稿，在下方选项点「🎁 设为奖励这张卡」即可完成联动！');
      } else {
        renderEventEditor();
        toast('在右侧任意奇遇选项里选择你的限定卡并点「🎁 设为奖励这张卡」即可完成联动！');
      }
    });
    $('ceAutoPriceChk')?.addEventListener('change', () => {
      const card = state.workspace?.cards[state.selectedCardIdx];
      if (!card) return;
      const checked = $('ceAutoPriceChk').checked;
      if (checked) applyStandardPricesToCard(card);
      markDirty(true);
      populateCustomCardForm(card);
      toast(checked ? '已恢复按官方标准买卖价自动计算。' : '已开启手动改价，可在下表自由填写每阶购买与出售金币。');
    });
    $('btnRegenCardId')?.addEventListener('click', () => {
      const card = state.workspace?.cards[state.selectedCardIdx];
      if (!card || !state.workspace) return;
      const hint = (card.customId.split(':')[1] || 'card').replace(/_[a-z0-9]{6}$/i, '');
      card.customId = generateUniqueCardId(state.workspace.manifest.id, hint);
      $('ceCustomId').value = card.customId;
      updateStandaloneUuidReadout('ceStandaloneUuid', 'ceLegacyVisualNotice', card.customId, card);
      markDirty(true);
      renderMineLists();
      toast(`已重新生成防撞编号：${card.customId}`);
    });
    bindCe('ceHeroes', (c, v) => { c.heroes = v.split(',').map((s) => s.trim()).filter(Boolean); });
    bindCe('ceTags', (c, v) => { c.tags = v.split(',').map((s) => s.trim()).filter(Boolean); });
    bindCe('ceHiddenTags', (c, v) => { c.hiddenTags = v.split(',').map((s) => s.trim()).filter(Boolean); });
    bindCe('ceDescZh', (c, v) => { c.descZh = v; });
    bindCe('ceDescEn', (c, v) => { c.descEn = v.trim() || null; });
    bindCe('ceAccentColor', (c, v) => { c.accentColor = v.trim() || null; });
    bindCe('ceCustomBgArtFile', (c, v) => { c.customBgArtFile = v.trim() || null; });
    bindCe('ceBoardOverride', (c, v) => { c.boardOverride = v.trim() || null; });
    bindCe('cePresentation', (c, v) => { c.presentation = v.trim() || null; });
    bindCe('ceActiveTips', (c, v) => { c.activeTooltipsZh = v.split('\n').map((s) => s.trim()).filter(Boolean); });
    bindCe('cePassiveTips', (c, v) => { c.passiveTooltipsZh = v.split('\n').map((s) => s.trim()).filter(Boolean); });
    bindCe('ceActiveTipsEn', (c, v) => { const arr = v.split('\n').map((s) => s.trim()).filter(Boolean); c.activeTooltipsEn = arr.length ? arr : null; });
    bindCe('cePassiveTipsEn', (c, v) => { const arr = v.split('\n').map((s) => s.trim()).filter(Boolean); c.passiveTooltipsEn = arr.length ? arr : null; });

    // 占位符快捷芯片
    $('placeholderChips').querySelectorAll('.chip').forEach((ch) => {
      ch.addEventListener('click', () => {
        const ta = $('ceActiveTips');
        ta.value = (ta.value ? ta.value + ' ' : '') + ch.dataset.ins;
        ta.dispatchEvent(new Event('input'));
      });
    });

    // 按起步品阶自动推算后续高阶数值（兼容青铜/白银/黄金/钻石起步卡，含 Legendary）
    $('btnAutoScaleTiers').addEventListener('click', () => {
      const card = state.workspace?.cards[state.selectedCardIdx];
      const baseTier = (card?.startingTier && card?.tiers?.[card.startingTier]?.attributes && !isPriceOnlyTierData(card.tiers[card.startingTier]))
        ? card.startingTier
        : TIERS.find((t) => card?.tiers?.[t]?.attributes && !isPriceOnlyTierData(card.tiers[t]));
      if (!card || !baseTier || !card.tiers?.[baseTier]?.attributes) {
        toast('请先在起步品阶填写至少一项战斗数值。', 'err');
        return;
      }
      const b = card.tiers[baseTier].attributes;
      const baseIdx = TIERS.indexOf(baseTier);
      const scaleFactors = [1, 2, 4, 8, 12];
      const baseFactor = scaleFactors[Math.max(0, baseIdx)] || 1;
      const keepAutoPrice = $('ceAutoPriceChk')?.checked;
      TIERS.forEach((t, ti) => {
        if (ti <= baseIdx) return;
        const mult = scaleFactors[ti] / baseFactor;
        card.tiers[t] = card.tiers[t] || { attributes: {}, abilityIds: Object.keys(card.abilities || {}), auraIds: Object.keys(card.auras || {}) };
        Object.entries(b).forEach(([k, v]) => {
          if (keepAutoPrice && (k === 'BuyPrice' || k === 'SellPrice')) return;
          if (k === 'CooldownMax') card.tiers[t].attributes[k] = Math.max(1000, v - (ti >= 4 ? 1000 : ti - baseIdx >= 2 ? 500 : 0));
          else if (k === 'HasteAmount' || k === 'ChargeAmount') card.tiers[t].attributes[k] = v + (ti - baseIdx) * 500;
          else card.tiers[t].attributes[k] = Math.round(v * mult);
        });
      });
      if (keepAutoPrice) applyStandardPricesToCard(card);
      markDirty(true);
      populateCustomCardForm(card);
      toast(`已基于 ${baseTier} 阶自动推算高阶数值！`);
    });

    // 添加中文效果积木预设
    $('btnAddPreset').addEventListener('click', () => {
      const card = state.workspace?.cards[state.selectedCardIdx];
      if (!card || !state.catalog) return;
      const preset = (state.catalog.presets || []).find((p) => p.id === $('presetSelect').value);
      if (!preset) return;
      const cloned = JSON.parse(JSON.stringify(preset.template));
      if (preset.scope === 'aura') {
        card.auras = card.auras || {};
        const nextId = String(Object.keys(card.auras).length);
        cloned.id = nextId;
        card.auras[nextId] = cloned;
      } else {
        card.abilities = card.abilities || {};
        const nextId = String(Object.keys(card.abilities).length);
        cloned.id = nextId;
        card.abilities[nextId] = cloned;
      }
      syncCardTierAbilityRefs(card);
      markDirty(true);
      populateCustomCardForm(card);
      toast(`已添加效果积木：${preset.nameZh}`);
    });

    $('btnApplyAdvancedJson').addEventListener('click', () => {
      const card = state.workspace?.cards[state.selectedCardIdx];
      if (!card) return;
      try {
        const obj = JSON.parse($('ceAdvancedRulesJson').value);
        if (obj.abilities) card.abilities = obj.abilities;
        if (obj.auras) card.auras = obj.auras;
        syncCardTierAbilityRefs(card);
        markDirty(true);
        populateCustomCardForm(card);
        toast('高级 JSON 规则已应用！');
      } catch (ex) {
        toast(`JSON 语法错误：${ex.message}`, 'err');
      }
    });

    $('btnDeleteCard').addEventListener('click', () => {
      if (!state.workspace || state.selectedCardIdx < 0) return;
      state.workspace.cards.splice(state.selectedCardIdx, 1);
      state.selectedCardIdx = state.workspace.cards.length ? 0 : -1;
      markDirty(true);
      updateCounts();
      renderMineLists();
      renderCardOrPatchEditor();
    });

    // Patch 表单同步
    const bindPe = (id, fn) => $(id)?.addEventListener('input', () => {
      const patch = state.workspace?.patches[state.selectedPatchIdx];
      if (!patch) return;
      fn(patch, $(id).value);
      markDirty(true);
      renderMineLists();
      updateLivePreviewFromPatch(patch);
    });
    bindPe('peNote', (p, v) => { p.note = v; });
    bindPe('peStartingTier', (p, v) => { p.startingTier = v || null; });
    bindPe('peSpawningEligibility', (p, v) => { p.spawningEligibility = v || null; });
    bindPe('peTitleZh', (p, v) => { p.titleZh = v || null; });
    bindPe('peTitleEn', (p, v) => { p.titleEn = v.trim() || null; });
    bindPe('peHeroes', (p, v) => { const arr = v.split(',').map((s) => s.trim()).filter(Boolean); p.heroes = arr.length ? arr : null; });
    bindPe('peAddTags', (p, v) => { p.addTags = v.split(',').map((s) => s.trim()).filter(Boolean); });
    bindPe('peRemoveTags', (p, v) => { p.removeTags = v.split(',').map((s) => s.trim()).filter(Boolean); });
    bindPe('peAddHiddenTags', (p, v) => { p.addHiddenTags = v.split(',').map((s) => s.trim()).filter(Boolean); });
    bindPe('peRemoveHiddenTags', (p, v) => { p.removeHiddenTags = v.split(',').map((s) => s.trim()).filter(Boolean); });
    bindPe('peDescZh', (p, v) => { p.descZh = v || null; });
    bindPe('peDescEn', (p, v) => { p.descEn = v.trim() || null; });
    bindPe('peActiveTips', (p, v) => { const arr = v.split('\n').map((s) => s.trim()).filter(Boolean); p.activeTooltipsZh = arr.length ? arr : null; });
    bindPe('pePassiveTips', (p, v) => { const arr = v.split('\n').map((s) => s.trim()).filter(Boolean); p.passiveTooltipsZh = arr.length ? arr : null; });
    bindPe('peAccentColor', (p, v) => { p.accentColor = v.trim() || null; });
    bindPe('peBoardOverride', (p, v) => { p.boardOverride = v.trim() || null; });
    bindPe('pePresentation', (p, v) => { p.presentation = v.trim() || null; });
    $('btnDeletePatch').addEventListener('click', () => {
      if (!state.workspace || state.selectedPatchIdx < 0) return;
      state.workspace.patches.splice(state.selectedPatchIdx, 1);
      state.selectedPatchIdx = state.workspace.patches.length ? 0 : -1;
      markDirty(true);
      updateCounts();
      renderMineLists();
      renderCardOrPatchEditor();
    });

    // 预览品阶切换 & 图片上传
    $('previewTierSwitcher').querySelectorAll('.tier-dot').forEach((d) => {
      d.addEventListener('click', () => {
        state.previewTier = d.dataset.tier;
        $('previewTierSwitcher').querySelectorAll('.tier-dot').forEach((x) => x.classList.toggle('active', x === d));
        const card = state.workspace?.cards[state.selectedCardIdx];
        if (card) updateLivePreview(card);
        else if (state.workspace?.patches[state.selectedPatchIdx]) updateLivePreviewFromPatch(state.workspace.patches[state.selectedPatchIdx]);
      });
    });

    $('previewEnchantSelect')?.addEventListener('change', () => {
      state.previewEnchant = $('previewEnchantSelect').value || '';
      const card = state.workspace?.cards[state.selectedCardIdx];
      if (card) updateLivePreview(card);
      else if (state.workspace?.patches[state.selectedPatchIdx]) updateLivePreviewFromPatch(state.workspace.patches[state.selectedPatchIdx]);
    });

    $('btnChooseArt').addEventListener('click', () => $('artFileInput').click());
    $('artFileInput').addEventListener('change', (e) => {
      if (e.target.files?.[0]) handleArtFileUpload(e.target.files[0]);
    });
    $('btnClearArt').addEventListener('click', () => {
      const card = state.workspace?.cards[state.selectedCardIdx];
      const patch = state.workspace?.patches[state.selectedPatchIdx];
      if (card) {
        card.customArtFile = null;
        card.artRect = null;
        markDirty(true);
        updateLivePreview(card);
      } else if (patch) {
        patch.customArtFile = null;
        patch.artRect = null;
        markDirty(true);
        updateLivePreviewFromPatch(patch);
      }
    });

    // 奇遇编辑事件
    $('btnNewEvent').addEventListener('click', () => {
      if (!state.workspace) return;
      const modId = state.workspace.manifest.id;
      const idx = state.workspace.events.length + 1;
      state.workspace.events.push({
        eventId: `${modId}:event_custom_${idx}`,
        eventType: 'EventEncounter',
        titleZh: `自定义奇遇 #${idx}`,
        descZh: '一段充满机遇的星港奇遇。',
        heroes: ['Common'], minDay: 2, maxDay: 10, weight: 5.0,
        steps: [
          {
            customId: `${modId}:step_custom_${idx}_a`,
            type: 'EncounterStep', size: 'Medium', startingTier: 'Bronze',
            titleZh: '领取 6 金币补给',
            descZh: '立刻获得 6 金币。',
            attributes: { BuyPrice: 0 },
            abilities: {
              '0': {
                id: '0',
                trigger: { $type: 'TTriggerOnCardSelected' },
                action: {
                  $type: 'TActionPlayerModifyAttribute', attributeType: 'Gold', operation: 'Add',
                  value: { $type: 'TFixedValue', value: 6.0 },
                  target: { $type: 'TTargetPlayerAbsolute', targetMode: 'Player' }
                }
              }
            }
          }
        ]
      });
      state.selectedEventIdx = state.workspace.events.length - 1;
      markDirty(true);
      updateCounts();
      renderEventList();
      renderEventEditor();
      renderEventDag();
      window.WonderlandDirector?.onEventsChanged?.();
    });

    const bindEv = (id, fn, evt = 'input') => $(id)?.addEventListener(evt, () => {
      const ev = state.workspace?.events[state.selectedEventIdx];
      if (!ev) return;
      fn(ev, $(id));
      markDirty(true);
      renderEventList();
      renderEventDag();
      window.WonderlandDirector?.onEventsChanged?.();
    });
    bindEv('evId', (e, el) => {
      e.eventId = el.value.trim();
      updateStandaloneUuidReadout('evStandaloneUuid', 'evLegacyVisualNotice', e.eventId, e);
    });
    bindEv('evType', (e, el) => {
      e.eventType = el.value || 'EventEncounter';
      $('evCombatMonsterWrap')?.classList.toggle('hidden', e.eventType !== 'CombatEncounter');
    }, 'change');
    bindEv('evTitleZh', (e, el) => { e.titleZh = el.value; });
    bindEv('evTitleEn', (e, el) => { e.titleEn = el.value.trim() || null; });
    bindEv('evHeroes', (e, el) => { e.heroes = el.value.split(',').map((s) => s.trim()).filter(Boolean); });
    bindEv('evMinDay', (e, el) => { e.minDay = parseInt(el.value, 10) || 1; });
    bindEv('evMaxDay', (e, el) => { e.maxDay = parseInt(el.value, 10) || 99; });
    bindEv('evWeight', (e, el) => { e.weight = parseFloat(el.value) || 0; });
    // 严格对齐 CustomEventDefinition [JsonPropertyName("hours")]
    bindEv('evHours', (e, el) => {
      const arr = el.value.split(/[,，\s]+/).map((s) => parseInt(s, 10)).filter((n) => Number.isInteger(n) && n >= 0 && n <= 6);
      e.hours = arr.length ? arr : null;
      delete e.allowedHours;
    }, 'change');
    bindEv('evDifficultySlot', (e, el) => { e.difficultySlot = el.value || null; }, 'change');
    bindEv('evOncePerRun', (e, el) => { e.oncePerRun = !!el.checked; }, 'change');
    bindEv('evChainOnly', (e, el) => { e.chainOnly = !!el.checked; }, 'change');
    bindEv('evDescZh', (e, el) => { e.descZh = el.value; });
    bindEv('evNewSetIdOnExit', (e, el) => {
      const v = el.value.trim();
      if (v) e.newSetIdOnExit = v;
      else delete e.newSetIdOnExit;
    }, 'change');
    bindEv('evSpecialAction', (e, el) => {
      const v = el.value.trim();
      if (v) e.specialAction = v;
      else delete e.specialAction;
    }, 'change');
    bindEv('evBossType', (e, el) => {
      const v = el.value.trim();
      if (v) e.bossType = v;
      else delete e.bossType;
    }, 'change');
    bindEv('evBossHpMultiplier', (e, el) => {
      const raw = el.value.trim();
      if (!raw) { delete e.bossHpMultiplier; return; }
      const n = parseFloat(raw);
      if (Number.isFinite(n) && n > 0) e.bossHpMultiplier = n;
    }, 'change');

    // 绑定奇境战斗特殊规则（combatRules）
    [
      'evCrOpeningLagBurstMs', 'evCrOpeningLagPlayerBoostPct', 'evCrBossSwapPlayerIntervalMs',
      'evCrBossSwapChargeMs', 'evCrPoolGhostDayOffset', 'evCrHalfChargedIntervalMs',
      'evCrPoolGhostHistorical', 'evCrPoolGhostShrinkAll', 'evCrPoolGhostAutoGraft', 'evCrCircularBoardTrial'
    ].forEach((cid) => {
      $(cid)?.addEventListener('change', () => {
        const ev = state.workspace?.events[state.selectedEventIdx];
        if (!ev) return;
        syncEventCombatRulesFromForm(ev);
        markDirty(true);
      });
    });

    // 绑定奇境商店特殊规则（shopRules）
    [
      'evSrFilterTagPool', 'evSrFreeRerolls', 'evSrDiscountPct', 'evSrCrossHeroRatio',
      'evSrBlindBoxCards', 'evSrPurchaseDirectToStash', 'evSrPreRollHistorical'
    ].forEach((sid) => {
      $(sid)?.addEventListener('change', () => {
        const ev = state.workspace?.events[state.selectedEventIdx];
        if (!ev) return;
        syncEventShopRulesFromForm(ev);
        markDirty(true);
        if (sid === 'evSrFilterTagPool') renderEventShopTagPills(ev);
      });
    });
    bindEv('evDescEn', (e, el) => { e.descEn = el.value.trim() || null; });
    bindEv('evStartingTier', (e, el) => { e.startingTier = el.value || null; }, 'change');
    bindEv('evCustomArtFile', (e, el) => { e.customArtFile = el.value.trim() || null; });
    bindEv('evCustomBgArtFile', (e, el) => { e.customBgArtFile = el.value.trim() || null; });
    bindEv('evBoardOverride', (e, el) => { e.boardOverride = el.value.trim() || null; });
    bindEv('evPresentation', (e, el) => { e.presentation = el.value.trim() || null; });
    bindEv('evRewardCombatGold', (e, el) => { e.rewardCombatGold = el.value === '' ? null : parseInt(el.value, 10); });
    bindEv('evRewardCombatXp', (e, el) => { e.rewardCombatXp = el.value === '' ? null : parseInt(el.value, 10); });
    $('evCombatMonsterJson')?.addEventListener('change', () => {
      const ev = state.workspace?.events[state.selectedEventIdx];
      if (!ev) return;
      const raw = $('evCombatMonsterJson').value.trim();
      if (!raw) { ev.combatMonster = null; markDirty(true); return; }
      try {
        ev.combatMonster = JSON.parse(raw);
        markDirty(true);
        toast('已更新战斗野怪模板 JSON。');
      } catch (ex) {
        toast(`野怪 JSON 语法错误：${ex.message}`, 'err');
      }
    });

    $('btnAddEventStep').addEventListener('click', () => {
      const ev = state.workspace?.events[state.selectedEventIdx];
      if (!ev) return;
      const modId = state.workspace.manifest.id;
      const idx = (ev.steps?.length || 0) + 1;
      ev.steps = ev.steps || [];
      ev.steps.push({
        customId: `${modId}:step_${Date.now().toString(36)}_${idx}`,
        type: 'EncounterStep', size: 'Medium', startingTier: 'Bronze',
        titleZh: `奇遇选项 #${idx}`, descZh: '获得 4 金币。',
        attributes: { BuyPrice: 0 },
        abilities: {
          '0': {
            id: '0',
            trigger: { $type: 'TTriggerOnCardSelected' },
            action: {
              $type: 'TActionPlayerModifyAttribute', attributeType: 'Gold', operation: 'Add',
              value: { $type: 'TFixedValue', value: 4.0 },
              target: { $type: 'TTargetPlayerAbsolute', targetMode: 'Player' }
            }
          }
        }
      });
      markDirty(true);
      renderEventEditor();
      renderEventDag();
    });

    $('btnDeleteEvent').addEventListener('click', () => {
      if (!state.workspace || state.selectedEventIdx < 0) return;
      state.workspace.events.splice(state.selectedEventIdx, 1);
      state.selectedEventIdx = state.workspace.events.length ? 0 : -1;
      markDirty(true);
      updateCounts();
      renderEventList();
      renderEventEditor();
      renderEventDag();
      window.WonderlandDirector?.onEventsChanged?.();
    });

    // 一键标准化修复（同时覆盖 cards、patches 与 events.steps：补齐 abilityIds/auraIds、冷却秒转 ms、补 TTriggerOnCardSelected）
    $('btnAutoFixCommon').addEventListener('click', () => {
      if (!state.workspace) return;
      let fixed = 0;
      const fixAttrMap = (attrs) => {
        if (!attrs) return;
        DURATION_ATTRS.forEach((k) => {
          if (attrs[k] > 0 && attrs[k] <= 60) {
            attrs[k] = Math.round(attrs[k] * 1000);
            fixed++;
          }
        });
      };
      const fixRuleTree = (node, inAura) => {
        if (!node || typeof node !== 'object') return;
        if (Array.isArray(node)) { node.forEach((x) => fixRuleTree(x, inAura)); return; }
        const t = node.$type;
        if (t === 'TActionCardEnchant' && !node.enchantment && node.enchantmentType) {
          node.enchantment = node.enchantmentType;
          delete node.enchantmentType;
          fixed++;
        }
        if ((t === 'TPlayerConditionalAttribute' || t === 'TCardConditionalAttribute') && !node.attribute && node.attributeType) {
          node.attribute = node.attributeType;
          delete node.attributeType;
          fixed++;
        }
        if ((t === 'TReferenceValuePlayerAttribute' || t === 'TReferenceValuePlayerAttributeUnscaled') && !node.target) {
          node.target = { $type: 'TTargetPlayerRelative', targetMode: 'Self' };
          fixed++;
        }
        if (!inAura && (t === 'TReferenceValueCardAttribute' || t === 'TReferenceValueCardAttributeUnscaled') && !node.target) {
          node.target = { $type: 'TTargetCardSelf' };
          fixed++;
        }
        Object.keys(node).forEach((k) => {
          if (k === 'prerequisites') fixRuleTree(node[k], false);
          else fixRuleTree(node[k], inAura);
        });
      };
      (state.workspace.cards || []).forEach((c) => {
        if ('baseVisualTemplateId' in c) { delete c.baseVisualTemplateId; legacyShellMap.delete(c); fixed++; }
        fixAttrMap(c.attributes);
        Object.values(c.abilities || {}).forEach((ab) => fixRuleTree(ab, false));
        Object.values(c.auras || {}).forEach((au) => {
          if (au?.prerequisites) fixRuleTree(au.prerequisites, false);
          if (au?.action) fixRuleTree(au.action, true);
        });
        if (c.tiers) {
          const startIdx = Math.max(0, TIERS.indexOf(c.startingTier || 'Bronze'));
          TIERS.forEach((t, ti) => {
            if (ti < startIdx && c.tiers[t] && isPriceOnlyTierData(c.tiers[t])) {
              delete c.tiers[t];
              fixed++;
            }
          });
          const abIds = Object.keys(c.abilities || {});
          const auIds = Object.keys(c.auras || {});
          Object.values(c.tiers).forEach((td) => {
            if (abIds.length && (!td.abilityIds || !td.abilityIds.length)) { td.abilityIds = [...abIds]; fixed++; }
            if (auIds.length && (!td.auraIds || !td.auraIds.length)) { td.auraIds = [...auIds]; fixed++; }
            fixAttrMap(td.attributes);
          });
        }
      });
      (state.workspace.patches || []).forEach((p) => {
        fixAttrMap(p.attributeOverrides);
        if (p.tierAttributeOverrides) {
          Object.values(p.tierAttributeOverrides).forEach(fixAttrMap);
        }
      });
      (state.workspace.events || []).forEach((ev) => {
        if ('baseVisualTemplateId' in ev) { delete ev.baseVisualTemplateId; legacyShellMap.delete(ev); fixed++; }
        (ev.steps || []).forEach((st) => {
          if ('baseVisualTemplateId' in st) { delete st.baseVisualTemplateId; legacyShellMap.delete(st); fixed++; }
          fixAttrMap(st.attributes);
          Object.values(st.abilities || {}).forEach((ab) => {
            if (!ab.trigger || !ab.trigger.$type) {
              ab.trigger = { $type: 'TTriggerOnCardSelected' };
              fixed++;
            }
          });
        });
      });
      if (fixed > 0) {
        markDirty(true);
        toast(`已自动标准化修复 ${fixed} 处常见问题（含卡牌、补丁与事件步骤），正在重新跑 10 道体检...`);
      } else {
        toast('未发现需要自动修复的常见格式问题。');
      }
      runTenGateValidation(true);
    });

    // 复制 AI 提示词
    document.querySelectorAll('.copy-prompt-btn').forEach((btn) => {
      btn.addEventListener('click', async () => {
        const text = $(btn.dataset.prompt)?.textContent || '';
        try {
          await navigator.clipboard.writeText(text);
          toast('已复制 AI 提示词到剪贴板！');
        } catch {
          toast('请手动全选文本框复制。', 'err');
        }
      });
    });
  }

  async function importZipFile(file) {
    const fd = new FormData();
    fd.append('file', file, file.name);
    toast('正在检疫导入 .bazaarmod.zip（含 10 闸门 + 50 场战斗校验）...');
    const res = await apiFetch('/api/workshop/mods/import', { method: 'POST', body: fd });
    if (!res.ok) {
      toast(res.data?.error || `导入被拦截（HTTP ${res.status}）`, 'err');
      const valReport = res.data?.validation || res.data?.report;
      if (valReport) {
        switchTab('validate');
        renderValidationReport(valReport);
      }
      return;
    }
    toast(res.data.messageZh || '导入成功！');
    await loadModsList();
    if (res.data.modId) await openMod(res.data.modId);
  }

  window.WorkshopBridge = {
    state,
    getWorkspace: () => state.workspace,
    $,
    apiFetch,
    apiUrl,
    toast,
    escapeHtml,
    safeNumAttr,
    markDirty,
    switchTab,
    switchSubTab,
    updateCounts,
    syncCardTierAbilityRefs,
    renderCardOrPatchEditor,
    renderMineLists,
    renderEventList,
    renderEventEditor,
    renderEventDag,
    populateEventNewSetSelect: () => {
      const ev = state.workspace && state.selectedEventIdx >= 0 ? state.workspace.events[state.selectedEventIdx] : null;
      if (ev) populateEventNewSetSelect(ev);
    },
    populateCustomCardForm,
    populatePatchCardForm,
    updateLivePreview,
    updateLivePreviewFromPatch,
    saveDraft,
    loadMeta,
    loadModsList,
    ensureVanillaBlueprint,
    applyEnchantmentPreviewToAttrs,
    renderCounterBadgesOnPreview,
    generateUniqueCardId,
    STAGE_EFFECT_OPTIONS,
    MATRIX_ATTRS,
    TIERS,
    DURATION_ATTRS,
    mergeAttrsForTier,
    renderTooltipPreview,
  };

  document.addEventListener('DOMContentLoaded', init);
})();
