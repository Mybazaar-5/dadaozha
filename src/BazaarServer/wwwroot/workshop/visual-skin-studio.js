(function () {
  'use strict';

  const $ = (id) => document.getElementById(id);
  const state = {
    packs: [],
    heroes: [
      { id: 'Vanessa', name: '瓦妮莎 (海盗)' },
      { id: 'Pygmalien', name: '皮格马利翁 (商人)' },
      { id: 'Dooley', name: '杜利 (机器人)' },
      { id: 'Mak', name: '马克 (炼金)' },
      { id: 'Stelle', name: '斯特拉 (飞行员)' },
      { id: 'Jules', name: '朱尔斯 (厨师)' },
      { id: 'Karnok', name: '卡诺克' },
      { id: 'Hero8', name: '第八英雄' }
    ],
    selectedPackId: null,
    selectedHero: 'Vanessa',
    selectedCard: null,
    pendingHeroFile: null,
    pendingCardBlob: null,
    loadedOnce: false
  };

  // 动态反代前缀兼容：与 app.js 保持一致（同时支持 /workshop 与 /bz/workshop/）
  const FALLBACK_API_BASE = window.location.pathname
    .replace(/\/workshop(\/.*)?$/i, '')
    .replace(/\/$/, '');

  function apiUrl(path) {
    if (window.WorkshopBridge && typeof window.WorkshopBridge.apiUrl === 'function') {
      return window.WorkshopBridge.apiUrl(path);
    }
    return `${FALLBACK_API_BASE}${path}`;
  }

  function resolveAssetUrl(rawUrl) {
    if (!rawUrl) return '';
    if (/^(https?:|blob:|data:)/i.test(rawUrl)) return rawUrl;
    return rawUrl.startsWith('/') ? apiUrl(rawUrl) : rawUrl;
  }

  function headersWithToken(extra) {
    const h = Object.assign({}, extra || {});
    let tok = (window.WorkshopBridge && window.WorkshopBridge.state && window.WorkshopBridge.state.token) || '';
    if (!tok) {
      try { tok = sessionStorage.getItem('bazaar_workshop_token') || ''; } catch { }
    }
    if (!tok) {
      try { tok = localStorage.getItem('bazaar_workshop_token') || ''; } catch { }
    }
    if (!tok && $('workshopTokenInput') && $('workshopTokenInput').value) {
      tok = $('workshopTokenInput').value.trim();
    }
    if (tok) h['X-Workshop-Token'] = tok;
    return h;
  }

  function toast(msg, kind) {
    if (window.WorkshopBridge && typeof window.WorkshopBridge.toast === 'function') {
      window.WorkshopBridge.toast(msg, kind || 'info');
    } else {
      console.log('[VisualSkin]', msg);
    }
  }

  function escapeHtml(s) {
    return String(s == null ? '' : s)
      .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
  }

  async function loadVisualSkins() {
    try {
      const res = await fetch(apiUrl('/api/workshop/visual-skins'), { headers: headersWithToken() });
      const data = await res.json();
      if (!data.ok) throw new Error(data.error || '加载视觉皮肤包失败');
      state.packs = data.packs || [];
      if (Array.isArray(data.heroes) && data.heroes.length > 0) state.heroes = data.heroes;
      if (!state.selectedPackId && state.packs.length > 0) {
        state.selectedPackId = state.packs[0].id;
      } else if (state.selectedPackId && !state.packs.some((p) => p.id === state.selectedPackId)) {
        state.selectedPackId = state.packs.length > 0 ? state.packs[0].id : null;
      }
      renderPackList();
      renderSelectedPack();
    } catch (err) {
      toast('加载视觉皮肤包失败：' + err.message, 'error');
    }
  }

  function getSelectedPack() {
    return state.packs.find((p) => p.id === state.selectedPackId) || null;
  }

  function renderPackList() {
    const box = $('vsPackList');
    if (!box) return;
    if (!state.packs.length) {
      box.innerHTML = '<div class="empty-hint">还没有纯视觉皮肤包，点击右上角「+ 新建皮肤包」开始制作。</div>';
      return;
    }
    box.innerHTML = state.packs.map((p) => `
      <div class="mod-item ${p.id === state.selectedPackId ? 'selected active' : ''}" data-vs-pack="${escapeHtml(p.id)}">
        <div class="mod-item-head">
          <span class="mod-item-title">${escapeHtml(p.name || p.id)}</span>
          <span class="badge ${p.enabled ? 'badge-green' : 'badge-muted'}">${p.enabled ? '已启用' : '未启用'}</span>
        </div>
        <div class="muted" style="font-size:12px;">
          <code>${escapeHtml(p.id)}</code> · 英雄立绘 ${p.heroPortraitCount || 0} · 卡图 ${p.cardPatchCount || 0} · 纯视觉免隔离
        </div>
      </div>
    `).join('');

    box.querySelectorAll('[data-vs-pack]').forEach((el) => {
      el.addEventListener('click', () => {
        state.selectedPackId = el.dataset.vsPack;
        renderPackList();
        renderSelectedPack();
      });
    });
  }

  function renderSelectedPack() {
    const pack = getSelectedPack();
    const titleEl = $('vsSelectedPackTitle');
    const btnToggle = $('btnVsTogglePack');
    const btnExport = $('btnVsExportZip');
    const btnSaveHero = $('btnVsSaveHeroPortrait');

    if (!pack) {
      if (titleEl) titleEl.textContent = '请选择或新建左侧视觉皮肤包';
      if (btnToggle) btnToggle.disabled = true;
      if (btnExport) btnExport.disabled = true;
      if (btnSaveHero) btnSaveHero.disabled = true;
      renderHeroGrid(null);
      renderCardPatchList(null);
      return;
    }

    if (titleEl) titleEl.textContent = `🎨 ${pack.name || pack.id}（${pack.enabled ? '已启用' : '未启用'}）`;
    if (btnToggle) {
      btnToggle.disabled = false;
      btnToggle.textContent = pack.enabled ? '⏸ 关闭皮肤包' : '▶ 启用皮肤包';
    }
    if (btnExport) btnExport.disabled = false;
    if (btnSaveHero) btnSaveHero.disabled = false;

    renderHeroGrid(pack);
    hydrateHeroEditor(pack, state.selectedHero);
    renderCardPatchList(pack);
  }

  function renderHeroGrid(pack) {
    const grid = $('vsHeroGrid');
    if (!grid) return;
    const byHero = {};
    if (pack && Array.isArray(pack.heroPortraits)) {
      pack.heroPortraits.forEach((hp) => { byHero[(hp.hero || '').toLowerCase()] = hp; });
    }
    grid.innerHTML = state.heroes.map((h) => {
      const hp = byHero[h.id.toLowerCase()];
      const active = h.id.toLowerCase() === (state.selectedHero || '').toLowerCase();
      return `
        <button type="button" class="vs-hero-card ${active ? 'active' : ''} ${hp ? 'has-skin' : ''}" data-vs-hero="${escapeHtml(h.id)}">
          <div class="vs-hero-thumb">
            ${hp && hp.previewUrl ? `<img src="${escapeHtml(resolveAssetUrl(hp.previewUrl))}?t=${Date.now()}" alt="${escapeHtml(h.id)}" />` : `<span>${escapeHtml(h.id.slice(0, 2))}</span>`}
          </div>
          <div class="vs-hero-name">${escapeHtml(h.name || h.id)}</div>
        </button>
      `;
    }).join('');

    grid.querySelectorAll('[data-vs-hero]').forEach((btn) => {
      btn.addEventListener('click', () => {
        state.selectedHero = btn.dataset.vsHero;
        state.pendingHeroFile = null;
        if ($('vsHeroFileInput')) $('vsHeroFileInput').value = '';
        renderHeroGrid(getSelectedPack());
        hydrateHeroEditor(getSelectedPack(), state.selectedHero);
      });
    });
  }

  function hydrateHeroEditor(pack, heroId) {
    if ($('vsActiveHeroLabel')) $('vsActiveHeroLabel').textContent = heroId;
    const hp = pack && Array.isArray(pack.heroPortraits)
      ? pack.heroPortraits.find((x) => (x.hero || '').toLowerCase() === heroId.toLowerCase())
      : null;

    const sc = hp && hp.scale ? hp.scale : 1.0;
    const ox = hp && hp.offsetX ? hp.offsetX : 0;
    const oy = hp && hp.offsetY ? hp.offsetY : 0;
    const hideSpine = hp ? (hp.hideAnimatedSpine !== false) : true;

    if ($('vsHeroScale')) $('vsHeroScale').value = String(sc);
    if ($('vsHeroOffX')) $('vsHeroOffX').value = String(ox);
    if ($('vsHeroOffY')) $('vsHeroOffY').value = String(oy);
    if ($('vsHeroHideSpine')) $('vsHeroHideSpine').checked = hideSpine;

    const img = $('vsHeroPreviewImg');
    const empty = $('vsHeroPreviewEmpty');
    if (hp && hp.previewUrl) {
      img.src = resolveAssetUrl(hp.previewUrl) + '?t=' + Date.now();
      img.classList.remove('hidden');
      empty.classList.add('hidden');
    } else if (!state.pendingHeroFile) {
      img.classList.add('hidden');
      empty.classList.remove('hidden');
    }
    updateHeroPreviewTransform();
  }

  function updateHeroPreviewTransform() {
    const sc = parseFloat(($('vsHeroScale') && $('vsHeroScale').value) || '1');
    const ox = parseFloat(($('vsHeroOffX') && $('vsHeroOffX').value) || '0');
    const oy = parseFloat(($('vsHeroOffY') && $('vsHeroOffY').value) || '0');
    if ($('vsHeroScaleVal')) $('vsHeroScaleVal').textContent = sc.toFixed(2) + 'x';
    if ($('vsHeroOffXVal')) $('vsHeroOffXVal').textContent = String(Math.round(ox));
    if ($('vsHeroOffYVal')) $('vsHeroOffYVal').textContent = String(Math.round(oy));
    const img = $('vsHeroPreviewImg');
    if (img) {
      img.style.transform = `translate(${ox * 0.35}px, ${-oy * 0.35}px) scale(${sc})`;
    }
  }

  function renderCardPatchList(pack) {
    const box = $('vsCardPatchList');
    if (!box) return;
    if (!pack || !pack.cardPatches || !pack.cardPatches.length) {
      box.innerHTML = '<div class="empty-hint">该皮肤包尚未替换任何卡牌立绘。</div>';
      return;
    }
    box.innerHTML = pack.cardPatches.map((cp) => `
      <div class="vs-patch-chip">
        <img src="${escapeHtml(resolveAssetUrl(cp.previewUrl))}?t=${Date.now()}" alt="${escapeHtml(cp.titleZh)}" />
        <div>
          <strong>${escapeHtml(cp.titleZh || cp.targetTemplateId)}</strong>
          <div class="muted" style="font-size:11px;">${escapeHtml(cp.size || 'Medium')} · <code>${escapeHtml(cp.customArtFile)}</code></div>
        </div>
      </div>
    `).join('');
  }

  function getTargetDimensionsForSize(size) {
    const s = (size || 'Medium').toLowerCase();
    if (s === 'small') return { w: 512, h: 1024, label: 'Small · 512×1024 (竖图)' };
    if (s === 'large') return { w: 768, h: 512, label: 'Large · 768×512 (横图)' };
    return { w: 512, h: 512, label: 'Medium · 512×512 (方图)' };
  }

  function drawCroppedCardImage(img, size) {
    const dims = getTargetDimensionsForSize(size);
    const previewCanvas = $('vsCardCropCanvas');
    const offscreen = document.createElement('canvas');
    offscreen.width = dims.w;
    offscreen.height = dims.h;
    const ctx = offscreen.getContext('2d');
    const srcRatio = img.width / img.height;
    const dstRatio = dims.w / dims.h;
    let sx = 0, sy = 0, sw = img.width, sh = img.height;
    if (srcRatio > dstRatio) {
      sw = img.height * dstRatio;
      sx = (img.width - sw) / 2;
    } else {
      sh = img.width / dstRatio;
      sy = (img.height - sh) / 2;
    }
    ctx.drawImage(img, sx, sy, sw, sh, 0, 0, dims.w, dims.h);

    if (previewCanvas) {
      previewCanvas.width = Math.round(dims.w / 2);
      previewCanvas.height = Math.round(dims.h / 2);
      const pctx = previewCanvas.getContext('2d');
      pctx.clearRect(0, 0, previewCanvas.width, previewCanvas.height);
      pctx.drawImage(offscreen, 0, 0, previewCanvas.width, previewCanvas.height);
    }

    offscreen.toBlob((blob) => {
      state.pendingCardBlob = blob;
      if ($('btnVsSaveCardArt')) $('btnVsSaveCardArt').disabled = !(blob && state.selectedCard && state.selectedPackId);
    }, 'image/png');
  }

  async function searchVanillaCards() {
    const q = ($('vsCardSearchInput') && $('vsCardSearchInput').value || '').trim();
    const res = await fetch(apiUrl('/api/workshop/base-cards?whitelistOnly=false&limit=30&q=' + encodeURIComponent(q)), {
      headers: headersWithToken()
    });
    const data = await res.json();
    const items = data.items || data.cards || [];
    const box = $('vsCardSearchResults');
    if (!box) return;
    if (!items.length) {
      box.innerHTML = '<div class="empty-hint">未找到匹配的原版卡牌，请换一个关键词。</div>';
      return;
    }
    box.innerHTML = items.map((c) => `
      <div class="list-row vs-card-result" data-tpl="${escapeHtml(c.templateId)}" data-title="${escapeHtml(c.titleZh || c.titleEn || c.templateId)}" data-size="${escapeHtml(c.size || 'Medium')}">
        <div>
          <strong>${escapeHtml(c.titleZh || c.titleEn)}</strong>
          <span class="muted" style="margin-left:6px;font-size:12px;">${escapeHtml(c.titleEn || '')}</span>
        </div>
        <span class="badge badge-muted">${escapeHtml(c.size || 'Medium')} · ${escapeHtml(c.type || 'Item')}</span>
      </div>
    `).join('');

    box.querySelectorAll('.vs-card-result').forEach((row) => {
      row.addEventListener('click', () => {
        state.selectedCard = {
          templateId: row.dataset.tpl,
          title: row.dataset.title,
          size: row.dataset.size || 'Medium'
        };
        const dims = getTargetDimensionsForSize(state.selectedCard.size);
        if ($('vsSelectedCardLabel')) $('vsSelectedCardLabel').textContent = `${state.selectedCard.title} (${state.selectedCard.templateId.slice(0, 8)}...)`;
        if ($('vsSelectedCardSizePill')) $('vsSelectedCardSizePill').textContent = dims.label;
        if ($('btnVsSaveCardArt')) $('btnVsSaveCardArt').disabled = !(state.pendingCardBlob && state.selectedPackId);
      });
    });
  }

  function bindEvents() {
    document.querySelectorAll('.tab-btn[data-tab="visual-skins"]').forEach((btn) => {
      btn.addEventListener('click', () => {
        state.loadedOnce = true;
        loadVisualSkins();
      });
    });

    if ($('btnRefreshVisualSkins')) $('btnRefreshVisualSkins').addEventListener('click', loadVisualSkins);
    if ($('btnNewVisualSkinPack')) {
      $('btnNewVisualSkinPack').addEventListener('click', () => $('vsNewPackForm').classList.toggle('hidden'));
    }
    if ($('btnCancelNewVisualSkinPack')) {
      $('btnCancelNewVisualSkinPack').addEventListener('click', () => $('vsNewPackForm').classList.add('hidden'));
    }
    if ($('btnConfirmNewVisualSkinPack')) {
      $('btnConfirmNewVisualSkinPack').addEventListener('click', async () => {
        const body = {
          id: ($('vsNewId').value || '').trim(),
          name: ($('vsNewName').value || '').trim(),
          author: ($('vsNewAuthor').value || '').trim(),
          description: ($('vsNewDesc').value || '').trim()
        };
        const res = await fetch(apiUrl('/api/workshop/visual-skins'), {
          method: 'POST',
          headers: headersWithToken({ 'Content-Type': 'application/json' }),
          body: JSON.stringify(body)
        });
        const data = await res.json();
        if (!data.ok) { toast(data.error || '创建失败', 'error'); return; }
        toast(data.messageZh || '皮肤包已创建', 'success');
        $('vsNewPackForm').classList.add('hidden');
        state.selectedPackId = data.packId;
        await loadVisualSkins();
        window.WorkshopBridge?.loadModsList?.();
      });
    }

    if ($('btnVsTogglePack')) {
      $('btnVsTogglePack').addEventListener('click', async () => {
        const pack = getSelectedPack();
        if (!pack) return;
        const res = await fetch(apiUrl(`/api/mods/${encodeURIComponent(pack.id)}/toggle`), {
          method: 'POST',
          headers: headersWithToken({ 'Content-Type': 'application/json' }),
          body: JSON.stringify({ enabled: !pack.enabled })
        });
        const data = await res.json();
        if (!data.ok) { toast(data.error || '切换失败', 'error'); return; }
        toast(data.messageZh || '状态已更新', 'success');
        await loadVisualSkins();
        window.WorkshopBridge?.loadModsList?.();
      });
    }

    if ($('btnVsExportZip')) {
      $('btnVsExportZip').addEventListener('click', () => {
        const pack = getSelectedPack();
        if (!pack) return;
        window.location.href = apiUrl(`/api/workshop/visual-skins/${encodeURIComponent(pack.id)}/export.zip`);
      });
    }

    if ($('btnVsSelectZip') && $('vsZipFileInput')) {
      $('btnVsSelectZip').addEventListener('click', () => $('vsZipFileInput').click());
      $('vsZipFileInput').addEventListener('change', async (e) => {
        const file = e.target.files && e.target.files[0];
        if (!file) return;
        const fd = new FormData();
        fd.append('file', file);
        const res = await fetch(apiUrl('/api/workshop/visual-skins/import'), {
          method: 'POST',
          headers: headersWithToken(),
          body: fd
        });
        const data = await res.json();
        if (!data.ok) { toast(data.error || '导入失败', 'error'); return; }
        toast(data.messageZh || '导入成功', 'success');
        state.selectedPackId = data.packId;
        await loadVisualSkins();
        window.WorkshopBridge?.loadModsList?.();
      });
    }

    document.querySelectorAll('.vs-subtab').forEach((btn) => {
      btn.addEventListener('click', () => {
        document.querySelectorAll('.vs-subtab').forEach((b) => {
          b.classList.remove('active', 'btn-gold');
          b.classList.add('btn-subtle');
        });
        btn.classList.add('active', 'btn-gold');
        btn.classList.remove('btn-subtle');
        const sub = btn.dataset.vsSubtab;
        $('vsSubHero').classList.toggle('hidden', sub !== 'hero');
        $('vsSubCard').classList.toggle('hidden', sub !== 'card');
      });
    });

    ['vsHeroScale', 'vsHeroOffX', 'vsHeroOffY'].forEach((id) => {
      if ($(id)) $(id).addEventListener('input', updateHeroPreviewTransform);
    });
    if ($('btnVsResetHeroSlider')) {
      $('btnVsResetHeroSlider').addEventListener('click', () => {
        $('vsHeroScale').value = '1.0';
        $('vsHeroOffX').value = '0';
        $('vsHeroOffY').value = '0';
        updateHeroPreviewTransform();
      });
    }

    if ($('vsHeroFileInput')) {
      $('vsHeroFileInput').addEventListener('change', (e) => {
        const file = e.target.files && e.target.files[0];
        if (!file) return;
        const reader = new FileReader();
        reader.onload = () => {
          const img = new Image();
          img.onload = () => {
            // 自动转为标准 PNG（兼容上传 WebP 自动转码）
            const c = document.createElement('canvas');
            const maxDim = 1024;
            let w = img.width, h = img.height;
            if (w > maxDim || h > maxDim) {
              const r = Math.min(maxDim / w, maxDim / h);
              w = Math.round(w * r);
              h = Math.round(h * r);
            }
            c.width = w;
            c.height = h;
            c.getContext('2d').drawImage(img, 0, 0, w, h);
            c.toBlob((blob) => {
              state.pendingHeroFile = blob;
              const prev = $('vsHeroPreviewImg');
              prev.src = URL.createObjectURL(blob);
              prev.classList.remove('hidden');
              $('vsHeroPreviewEmpty').classList.add('hidden');
              updateHeroPreviewTransform();
            }, 'image/png');
          };
          img.src = reader.result;
        };
        reader.readAsDataURL(file);
      });
    }

    if ($('btnVsSaveHeroPortrait')) {
      $('btnVsSaveHeroPortrait').addEventListener('click', async () => {
        const pack = getSelectedPack();
        if (!pack) return;
        const fd = new FormData();
        fd.append('hero', state.selectedHero);
        fd.append('scale', $('vsHeroScale').value || '1.0');
        fd.append('offsetX', $('vsHeroOffX').value || '0');
        fd.append('offsetY', $('vsHeroOffY').value || '0');
        fd.append('hideAnimatedSpine', $('vsHeroHideSpine').checked ? 'true' : 'false');
        if (state.pendingHeroFile) {
          fd.append('file', state.pendingHeroFile, `hero_${state.selectedHero.toLowerCase()}.png`);
        }
        const res = await fetch(apiUrl(`/api/workshop/visual-skins/${encodeURIComponent(pack.id)}/hero-portrait`), {
          method: 'POST',
          headers: headersWithToken(),
          body: fd
        });
        const data = await res.json();
        if (!data.ok) { toast(data.error || '保存立绘失败', 'error'); return; }
        state.pendingHeroFile = null;
        toast(data.messageZh || '英雄立绘已保存', 'success');
        await loadVisualSkins();
        window.WorkshopBridge?.loadModsList?.();
      });
    }

    if ($('btnVsSearchCards')) $('btnVsSearchCards').addEventListener('click', searchVanillaCards);
    if ($('vsCardSearchInput')) {
      $('vsCardSearchInput').addEventListener('keydown', (e) => {
        if (e.key === 'Enter') searchVanillaCards();
      });
    }

    if ($('vsCardFileInput')) {
      $('vsCardFileInput').addEventListener('change', (e) => {
        const file = e.target.files && e.target.files[0];
        if (!file) return;
        const reader = new FileReader();
        reader.onload = () => {
          const img = new Image();
          img.onload = () => drawCroppedCardImage(img, state.selectedCard ? state.selectedCard.size : 'Medium');
          img.src = reader.result;
        };
        reader.readAsDataURL(file);
      });
    }

    if ($('btnVsSaveCardArt')) {
      $('btnVsSaveCardArt').addEventListener('click', async () => {
        const pack = getSelectedPack();
        if (!pack || !state.selectedCard || !state.pendingCardBlob) return;
        const fd = new FormData();
        fd.append('templateId', state.selectedCard.templateId);
        fd.append('file', state.pendingCardBlob, 'card_art.png');
        const res = await fetch(apiUrl(`/api/workshop/visual-skins/${encodeURIComponent(pack.id)}/card-art`), {
          method: 'POST',
          headers: headersWithToken(),
          body: fd
        });
        const data = await res.json();
        if (!data.ok) { toast(data.error || '保存卡图失败', 'error'); return; }
        state.pendingCardBlob = null;
        $('btnVsSaveCardArt').disabled = true;
        toast(data.messageZh || '卡牌立绘已更新', 'success');
        await loadVisualSkins();
        window.WorkshopBridge?.loadModsList?.();
      });
    }
  }

  window.VisualSkinStudio = {
    loadVisualSkins,
    openPack(packId) {
      if (packId) state.selectedPackId = packId;
      state.loadedOnce = true;
      if (window.WorkshopBridge && typeof window.WorkshopBridge.switchTab === 'function') {
        window.WorkshopBridge.switchTab('visual-skins');
      } else {
        loadVisualSkins();
      }
    }
  };

  document.addEventListener('DOMContentLoaded', bindEvents);

  // ── V4 奇境探险可视化导演台（ReplacementSets 多流程管理 + DayPool 防撞 + H1~H5 时间轴 + JSON 双向同步） ──
  const OFFICIAL_RESERVED_DAYS = new Set([6, 9, 10]);
  const MIRROR_WORLD_DAY = 12;
  const DEFAULT_STAGE_EFFECTS = [
    { id: 'UpperYellowFog', nameZh: '🌫️ 金黄迷雾遮上半区', descZh: '开战时遮蔽上半区营造盲打氛围，不拦点击' },
    { id: 'BlindBoxCards', nameZh: '🎁 盲盒背面商店', descZh: '货架盖上神秘卡背，仅可见尺寸、品阶与售价，买下揭晓' },
    { id: 'BoardLockedChains', nameZh: '⛓️ 手牌锁链焊死', descZh: '手牌区显示锁链提示，完成今日对决后解锁' },
    { id: 'OpeningLagOverlay', nameZh: '⏳ 1秒卡顿气泡', descZh: '开战前短暂弹出同步卡顿提示气泡，倒计时结束自动消失' },
    { id: 'RetroSepiaFilter', nameZh: '🎞️ 旧胶片滤镜', descZh: '四周轻柔暖棕复古暗角框，不遮挡卡面清晰度' },
  ];
  const HOUR_ROLES = {
    1: '开场 / 入口',
    2: '探索 · 集市',
    3: '试炼 · 改造',
    4: '备战 · 前哨',
    5: '终局决战',
  };
  const SCHEDULE_MODE_ZH = {
    FixedDay: '固定日',
    RotatingExpeditionPool: '轮换池',
    RandomFromDayPool: '候选随机',
  };
  const directorState = { selectedIdx: -1 };

  function getWs() {
    if (window.WorkshopBridge && typeof window.WorkshopBridge.getWorkspace === 'function') {
      return window.WorkshopBridge.getWorkspace();
    }
    return window.WorkshopBridge && window.WorkshopBridge.state ? window.WorkshopBridge.state.workspace : null;
  }

  function getStageEffectsCatalog() {
    return (window.WorkshopBridge && window.WorkshopBridge.STAGE_EFFECT_OPTIONS) || DEFAULT_STAGE_EFFECTS;
  }

  function ensureReplacementSetsArray(ws) {
    if (!ws) return [];
    if (!Array.isArray(ws.replacementSets)) ws.replacementSets = [];
    return ws.replacementSets;
  }

  function sanitizeHoursMap(rawHours) {
    const clean = {};
    if (!rawHours || typeof rawHours !== 'object') return clean;
    for (const [k, list] of Object.entries(rawHours)) {
      const h = parseInt(k, 10);
      if (!Number.isInteger(h) || h < 1 || h > 6 || !Array.isArray(list)) continue;
      const entries = list
        .filter((it) => it && typeof it === 'object' && String(it.templateId || '').trim())
        .map((it) => ({
          templateId: String(it.templateId).trim(),
          expectedType: String(it.expectedType || 'EventEncounter').trim() || 'EventEncounter',
        }));
      if (entries.length) clean[String(h)] = entries;
    }
    return clean;
  }

  function normalizeSetInPlace(rs) {
    if (!rs || typeof rs !== 'object') return;
    if (!rs.scheduleMode) {
      rs.scheduleMode = (Array.isArray(rs.dayPool) && rs.dayPool.length > 0 && !(rs.forcedDay > 0))
        ? 'RotatingExpeditionPool'
        : 'FixedDay';
    }
    if (typeof rs.weight !== 'number' || !Number.isFinite(rs.weight)) rs.weight = 1.0;
    if (rs.oncePerRun === undefined) rs.oncePerRun = true;
    if (rs.freeEntrance === undefined) rs.freeEntrance = true;
    if (!Number.isInteger(rs.forcedHour) || rs.forcedHour < 1) rs.forcedHour = 1;
    if (!Number.isInteger(rs.slot) || rs.slot < 1) rs.slot = 4;
    if (Array.isArray(rs.dayPool)) {
      rs.dayPool = Array.from(new Set(
        rs.dayPool.map((d) => parseInt(d, 10)).filter((d) => Number.isInteger(d) && d >= 1 && d <= 99 && !OFFICIAL_RESERVED_DAYS.has(d))
      )).sort((a, b) => a - b);
    }
    rs.hours = sanitizeHoursMap(rs.hours);
  }

  function syncDirectorJsonTextarea() {
    const ta = $('wsReplacementSetsJson');
    if (!ta) return;
    const ws = getWs();
    const sets = ensureReplacementSetsArray(ws);
    ta.value = JSON.stringify(sets, null, 2);
  }

  function notifyWorkspaceSetsChanged(refreshEventForm) {
    syncDirectorJsonTextarea();
    window.WorkshopBridge?.markDirty?.(true);
    window.WorkshopBridge?.populateEventNewSetSelect?.();
    if (refreshEventForm) {
      window.WorkshopBridge?.updateCounts?.();
      window.WorkshopBridge?.renderEventList?.();
      window.WorkshopBridge?.renderEventEditor?.();
      window.WorkshopBridge?.renderEventDag?.();
    }
  }

  function makeFallbackCombatMonster(id, internalName, hp, level) {
    return {
      id,
      internalName,
      player: {
        attributes: { HealthMax: hp, Health: hp, Level: level },
        hand: {
          unlockedSlots: 1023,
          items: [
            { templateId: '6f70e0cf-8349-4f14-a121-6c9065dc514c', tier: 'Gold', socketId: 'Socket_0' },
            { templateId: '54f957f2-9522-486b-a7c6-bb234f74846c', tier: 'Gold', socketId: 'Socket_2' },
          ],
        },
        skills: [],
      },
    };
  }

  function makeStepForTemplate(customId, titleZh, descZh, newSetId) {
    const step = {
      customId,
      type: 'EncounterStep',
      size: 'Medium',
      startingTier: 'Bronze',
      spawningEligibility: 'GuidOnly',
      heroes: ['Common'],
      titleZh,
      descZh,
      attributes: { BuyPrice: 0 },
      abilities: {
        '0': {
          id: '0',
          trigger: { $type: 'TTriggerOnCardSelected' },
          action: {
            $type: 'TActionPlayerModifyAttribute',
            attributeType: 'Gold',
            operation: 'Add',
            value: { $type: 'TFixedValue', value: 4.0 },
            target: { $type: 'TTargetPlayerAbsolute', targetMode: 'Player' },
          },
        },
      },
    };
    if (newSetId) step.newSetIdOnExit = newSetId;
    return step;
  }

  function buildWonderlandWizardPreset(kind, modId) {
    const safeMod = String(modId || 'my-wonderland').toLowerCase().replace(/[^a-z0-9-]/g, '-');
    if (kind === 'yellow_fog') {
      const setId = `${safeMod}:set_yellow_fog`;
      const events = [
        {
          eventId: `${safeMod}:enc_fog_entrance`,
          eventType: 'EventEncounter',
          startingTier: 'Legendary',
          titleZh: '黄雾裂隙入口',
          descZh: '金色浓雾漫过集市上半区，踏入即可开启 5 小时盲打奇境探险。',
          heroes: ['Common'],
          chainOnly: true,
          weight: 0,
          stageEffects: ['UpperYellowFog'],
          newSetIdOnExit: setId,
          steps: [
            makeStepForTemplate(`${safeMod}:step_fog_enter`, '踏入黄雾奇境', '进入 5 步黄雾盲打探险流程，挑战终局盲打镜像。', setId),
          ],
        },
        {
          eventId: `${safeMod}:enc_fog_h1_choice`,
          eventType: 'EventEncounter',
          titleZh: '迷雾标签盲选',
          descZh: '在金黄浓雾中盲抽一条流派标签，决定后续盲盒货架偏向。',
          heroes: ['Common'],
          chainOnly: true,
          weight: 0,
          stageEffects: ['UpperYellowFog'],
          specialAction: 'TagBlindChoice',
          shopRules: { filterTagChoicePool: ['Weapon', 'Tool', 'Friend', 'Tech'] },
          steps: [
            makeStepForTemplate(`${safeMod}:step_fog_choice_ok`, '接受雾中指引', '开启标签盲选并领取 4 金币旅费。'),
          ],
        },
        {
          eventId: `${safeMod}:enc_fog_h2_shop`,
          eventType: 'EventEncounter',
          titleZh: '暗格盲盒集市',
          descZh: '货架所有卡牌背面朝上，仅显示尺寸、品阶与售价，买下后立刻揭晓。',
          heroes: ['Common'],
          chainOnly: true,
          weight: 0,
          stageEffects: ['UpperYellowFog', 'BlindBoxCards'],
          shopRules: { blindBoxCards: true, freeRerolls: 1, discountPct: 20 },
          steps: [
            makeStepForTemplate(`${safeMod}:step_fog_shop_ok`, '逛完盲盒集市', '领取 4 金币找零继续前行。'),
          ],
        },
        {
          eventId: `${safeMod}:enc_fog_h3_lock`,
          eventType: 'EventEncounter',
          titleZh: '铁链焊死试炼',
          descZh: '手牌将暂时焊死直至今日对决结束，换取高额故障模块增益。',
          heroes: ['Common'],
          chainOnly: true,
          weight: 0,
          stageEffects: ['UpperYellowFog', 'BoardLockedChains'],
          specialAction: 'LockHandUntilPvp',
          steps: [
            makeStepForTemplate(`${safeMod}:step_fog_lock_ok`, '接受锁链试炼', '手牌焊死至今日对决结束，获得 4 金币补给。'),
          ],
        },
        {
          eventId: `${safeMod}:enc_fog_h4_vanguard`,
          eventType: 'CombatEncounter',
          titleZh: '延迟齐爆前哨',
          descZh: '开战前 1 秒全盘蓄压齐爆，我方伤害与护盾享受 +45% 增幅！',
          heroes: ['Common'],
          chainOnly: true,
          weight: 0,
          rewardCombatGold: 10,
          rewardCombatXp: 2,
          stageEffects: ['UpperYellowFog', 'OpeningLagOverlay'],
          bossType: 'DayScaledEncounterBoss',
          bossHpMultiplier: 1.0,
          combatRules: { openingLagBurstMs: 1000, openingLagPlayerBoostPct: 45 },
          combatMonster: makeFallbackCombatMonster(`${safeMod}:mon_fog_vanguard`, '延迟齐爆前哨', 1400, 8),
          steps: [],
        },
        {
          eventId: `${safeMod}:enc_fog_h5_boss`,
          eventType: 'CombatEncounter',
          startingTier: 'Legendary',
          titleZh: '黄雾终局镜像',
          descZh: '在金黄浓雾遮蔽上半区的状态下迎战同天池镜像 Boss，每 2 秒换位突袭！',
          heroes: ['Common'],
          chainOnly: true,
          weight: 0,
          rewardCombatGold: 16,
          rewardCombatXp: 3,
          stageEffects: ['UpperYellowFog', 'OpeningLagOverlay'],
          bossType: 'PoolGhostBoss',
          bossHpMultiplier: 1.15,
          combatRules: {
            openingLagBurstMs: 1000,
            openingLagPlayerBoostPct: 45,
            bossSwapPlayerIntervalMs: 2000,
            bossSwapChargeMs: 1000,
          },
          combatMonster: makeFallbackCombatMonster(`${safeMod}:mon_fog_boss`, '黄雾终局镜像', 2000, 10),
          steps: [],
        },
      ];
      const replacementSet = {
        setId,
        entranceEncounterId: `${safeMod}:enc_fog_entrance`,
        scheduleMode: 'RotatingExpeditionPool',
        forcedDay: 0,
        dayPool: [5, 7, 8, 11],
        weight: 1.0,
        oncePerRun: true,
        forcedHour: 1,
        slot: 4,
        endlessRepeatIntervalDays: 14,
        freeEntrance: true,
        stageEffects: ['UpperYellowFog', 'BlindBoxCards', 'OpeningLagOverlay'],
        hours: {
          '1': [{ templateId: `${safeMod}:enc_fog_h1_choice`, expectedType: 'EventEncounter' }],
          '2': [{ templateId: `${safeMod}:enc_fog_h2_shop`, expectedType: 'EventEncounter' }],
          '3': [{ templateId: `${safeMod}:enc_fog_h3_lock`, expectedType: 'EventEncounter' }],
          '4': [{ templateId: `${safeMod}:enc_fog_h4_vanguard`, expectedType: 'CombatEncounter' }],
          '5': [{ templateId: `${safeMod}:enc_fog_h5_boss`, expectedType: 'CombatEncounter' }],
        },
      };
      return { label: '5步黄雾盲打奇境', replacementSet, events };
    }

    if (kind === 'retro_archive') {
      const setId = `${safeMod}:set_retro_archive`;
      const events = [
        {
          eventId: `${safeMod}:enc_retro_entrance`,
          eventType: 'EventEncounter',
          startingTier: 'Legendary',
          titleZh: '旧时光档案馆入口',
          descZh: '泛黄胶片映出昔日神卡的荣光，进入 5 步时光回溯探险。',
          heroes: ['Common'],
          chainOnly: true,
          weight: 0,
          stageEffects: ['RetroSepiaFilter'],
          newSetIdOnExit: setId,
          steps: [
            makeStepForTemplate(`${safeMod}:step_retro_enter`, '翻开旧版本档案', '切入时光回溯档案馆 5 小时流程。', setId),
          ],
        },
        {
          eventId: `${safeMod}:enc_retro_h1_reroll`,
          eventType: 'EventEncounter',
          titleZh: '版本重铸台',
          descZh: '将最右侧物品随机切换回它的一个经典历史老版本。',
          heroes: ['Common'],
          chainOnly: true,
          weight: 0,
          stageEffects: ['RetroSepiaFilter'],
          specialAction: 'VersionRerollRightmost',
          steps: [
            makeStepForTemplate(`${safeMod}:step_retro_reroll_ok`, '重摇最右物品版本', '触发历史版本重摇并领取 4 金币。'),
          ],
        },
        {
          eventId: `${safeMod}:enc_retro_h2_shop`,
          eventType: 'EventEncounter',
          titleZh: '怀旧珍藏集市',
          descZh: '货架提前刷出历史老版本卡牌，享免费刷新与八五折优惠。',
          heroes: ['Common'],
          chainOnly: true,
          weight: 0,
          stageEffects: ['RetroSepiaFilter'],
          shopRules: { preRollHistoricalRevisions: true, freeRerolls: 2, discountPct: 15 },
          steps: [
            makeStepForTemplate(`${safeMod}:step_retro_shop_ok`, '结束怀旧采购', '收起怀旧藏品并领取 4 金币。'),
          ],
        },
        {
          eventId: `${safeMod}:enc_retro_h3_pin`,
          eventType: 'EventEncounter',
          titleZh: '版本定格锚点',
          descZh: '永久定格你最右侧物品的当前历史版本，此后免疫一切版本乱战切换。',
          heroes: ['Common'],
          chainOnly: true,
          weight: 0,
          stageEffects: ['RetroSepiaFilter'],
          specialAction: 'PinRightmostHistoricalForever',
          steps: [
            makeStepForTemplate(`${safeMod}:step_retro_pin_ok`, '定格最右核心卡', '锁定最右物品当前版本并领取 4 金币。'),
          ],
        },
        {
          eventId: `${safeMod}:enc_retro_h4_stash`,
          eventType: 'EventEncounter',
          titleZh: '跨界档案陈列柜',
          descZh: '购入跨英雄怀旧卡直入背包，并批量强化背包内藏品。',
          heroes: ['Common'],
          chainOnly: true,
          weight: 0,
          stageEffects: ['RetroSepiaFilter'],
          specialAction: 'UpgradeStashItems',
          shopRules: { purchaseDirectToStash: true, crossHeroRatio: 0.5, preRollHistoricalRevisions: true },
          steps: [
            makeStepForTemplate(`${safeMod}:step_retro_stash_ok`, '升级背包典藏', '强化背包物品并领取 4 金币。'),
          ],
        },
        {
          eventId: `${safeMod}:enc_retro_h5_boss`,
          eventType: 'CombatEncounter',
          startingTier: 'Legendary',
          titleZh: '古董典藏镜像',
          descZh: '迎战全盘随机套用历史老版本的同天池古董镜像 Boss！',
          heroes: ['Common'],
          chainOnly: true,
          weight: 0,
          rewardCombatGold: 16,
          rewardCombatXp: 3,
          stageEffects: ['RetroSepiaFilter'],
          bossType: 'PoolGhostBoss',
          bossHpMultiplier: 1.1,
          combatRules: { poolGhostRandomizeHistorical: true },
          combatMonster: makeFallbackCombatMonster(`${safeMod}:mon_retro_boss`, '古董典藏镜像', 1900, 10),
          steps: [],
        },
      ];
      const replacementSet = {
        setId,
        entranceEncounterId: `${safeMod}:enc_retro_entrance`,
        scheduleMode: 'RotatingExpeditionPool',
        forcedDay: 0,
        dayPool: [4, 7, 8, 11],
        weight: 1.0,
        oncePerRun: true,
        forcedHour: 1,
        slot: 4,
        endlessRepeatIntervalDays: 14,
        freeEntrance: true,
        stageEffects: ['RetroSepiaFilter'],
        hours: {
          '1': [{ templateId: `${safeMod}:enc_retro_h1_reroll`, expectedType: 'EventEncounter' }],
          '2': [{ templateId: `${safeMod}:enc_retro_h2_shop`, expectedType: 'EventEncounter' }],
          '3': [{ templateId: `${safeMod}:enc_retro_h3_pin`, expectedType: 'EventEncounter' }],
          '4': [{ templateId: `${safeMod}:enc_retro_h4_stash`, expectedType: 'EventEncounter' }],
          '5': [{ templateId: `${safeMod}:enc_retro_h5_boss`, expectedType: 'CombatEncounter' }],
        },
      };
      return { label: '5步时光回溯档案馆', replacementSet, events };
    }

    // graft_workshop: 5步禁忌缝合工坊
    const setId = `${safeMod}:set_graft_workshop`;
    const events = [
      {
        eventId: `${safeMod}:enc_graft_entrance`,
        eventType: 'EventEncounter',
        startingTier: 'Legendary',
        titleZh: '禁忌缝合工坊入口',
        descZh: '将两件物品的灵魂与词条融为一体，踏入 5 步禁忌缝合工坊。',
        heroes: ['Common'],
        chainOnly: true,
        weight: 0,
        newSetIdOnExit: setId,
        steps: [
          makeStepForTemplate(`${safeMod}:step_graft_enter`, '推开工坊铁门', '进入 5 步禁忌灵魂缝合探险。', setId),
        ],
      },
      {
        eventId: `${safeMod}:enc_graft_h1_recipe`,
        eventType: 'EventEncounter',
        titleZh: '缝合配方抉择台',
        descZh: '在微缩载体、双核全叠加、变异连发三种缝合配方中选择其一。',
        heroes: ['Common'],
        chainOnly: true,
        weight: 0,
        specialAction: 'ChooseGraftRecipe',
        steps: [
          makeStepForTemplate(`${safeMod}:step_graft_recipe_ok`, '确定缝合配方', '选定配方并领取 4 金币。'),
        ],
      },
      {
        eventId: `${safeMod}:enc_graft_h2_swap`,
        eventType: 'EventEncounter',
        titleZh: '三件预展置换台',
        descZh: '预先检视三件高配素材卡并挑选心仪素材筹备缝合。',
        heroes: ['Common'],
        chainOnly: true,
        weight: 0,
        specialAction: 'PreviewAndSwapThreeItems',
        steps: [
          makeStepForTemplate(`${safeMod}:step_graft_swap_ok`, '完成素材置换', '带走挑选好的素材与 4 金币。'),
        ],
      },
      {
        eventId: `${safeMod}:enc_graft_h3_graft`,
        eventType: 'EventEncounter',
        titleZh: '灵魂缝合祭坛',
        descZh: '正式执行灵魂缝合，将供体卡牌的标签、附魔与效果融进宿主卡！',
        heroes: ['Common'],
        chainOnly: true,
        weight: 0,
        specialAction: 'ExecuteSoulGraft',
        steps: [
          makeStepForTemplate(`${safeMod}:step_graft_exec_ok`, '启动灵魂缝合', '完成双卡缝合并领取 4 金币。'),
        ],
      },
      {
        eventId: `${safeMod}:enc_graft_h4_shrink`,
        eventType: 'EventEncounter',
        titleZh: '微缩压缩工位',
        descZh: '将最左侧的大件物品永久压成 1 格小卡，腾出更多上阵空间。',
        heroes: ['Common'],
        chainOnly: true,
        weight: 0,
        specialAction: 'ShrinkLeftmostBigItem',
        steps: [
          makeStepForTemplate(`${safeMod}:step_graft_shrink_ok`, '压缩最左侧大卡', '永久缩格并领取 4 金币。'),
        ],
      },
      {
        eventId: `${safeMod}:enc_graft_h5_boss`,
        eventType: 'CombatEncounter',
        startingTier: 'Legendary',
        titleZh: '禁忌缝合巨像',
        descZh: '同天池镜像 Boss 会现场把最左侧两件物品自动缝合为终极兵器！',
        heroes: ['Common'],
        chainOnly: true,
        weight: 0,
        rewardCombatGold: 18,
        rewardCombatXp: 3,
        bossType: 'PoolGhostBoss',
        bossHpMultiplier: 1.2,
        combatRules: { poolGhostAutoGraftTopTwo: true, circularBoardTrial: true },
        combatMonster: makeFallbackCombatMonster(`${safeMod}:mon_graft_boss`, '禁忌缝合巨像', 2100, 10),
        steps: [],
      },
    ];
    const replacementSet = {
      setId,
      entranceEncounterId: `${safeMod}:enc_graft_entrance`,
      scheduleMode: 'RandomFromDayPool',
      forcedDay: 0,
      dayPool: [7, 8, 11, 13],
      weight: 1.0,
      oncePerRun: true,
      forcedHour: 1,
      slot: 4,
      endlessRepeatIntervalDays: 14,
      freeEntrance: true,
      stageEffects: ['BoardLockedChains'],
      hours: {
        '1': [{ templateId: `${safeMod}:enc_graft_h1_recipe`, expectedType: 'EventEncounter' }],
        '2': [{ templateId: `${safeMod}:enc_graft_h2_swap`, expectedType: 'EventEncounter' }],
        '3': [{ templateId: `${safeMod}:enc_graft_h3_graft`, expectedType: 'EventEncounter' }],
        '4': [{ templateId: `${safeMod}:enc_graft_h4_shrink`, expectedType: 'EventEncounter' }],
        '5': [{ templateId: `${safeMod}:enc_graft_h5_boss`, expectedType: 'CombatEncounter' }],
      },
    };
    return { label: '5步禁忌缝合工坊', replacementSet, events };
  }

  function applyWizardTemplate(kind) {
    const ws = getWs();
    if (!ws) {
      toast('请先在「1 我的扩展包」新建或选择一个扩展包！', 'err');
      return;
    }
    const modId = ws.manifest?.id || 'my-wonderland';
    const preset = buildWonderlandWizardPreset(kind, modId);
    const sets = ensureReplacementSetsArray(ws);
    ws.events = ws.events || [];

    // 避免重复 setId：若已存在同 setId 则追加序号后缀并同步更新入口与步骤引用
    let targetSetId = preset.replacementSet.setId;
    let suffix = 2;
    while (sets.some((s) => s.setId === targetSetId)) {
      targetSetId = `${preset.replacementSet.setId}_${suffix++}`;
    }
    if (targetSetId !== preset.replacementSet.setId) {
      const oldId = preset.replacementSet.setId;
      preset.replacementSet.setId = targetSetId;
      preset.events.forEach((ev) => {
        if (ev.newSetIdOnExit === oldId) ev.newSetIdOnExit = targetSetId;
        (ev.steps || []).forEach((st) => {
          if (st.newSetIdOnExit === oldId) st.newSetIdOnExit = targetSetId;
        });
      });
    }

    let addedEvents = 0;
    preset.events.forEach((ev) => {
      if (!ws.events.some((exist) => exist.eventId === ev.eventId)) {
        ws.events.push(ev);
        addedEvents++;
      }
    });

    sets.push(preset.replacementSet);
    directorState.selectedIdx = sets.length - 1;
    notifyWorkspaceSetsChanged(true);
    renderWonderlandDirector();
    toast(`已套用「${preset.label}」模板（自动补齐 ${addedEvents} 个配套奇境事件并排入 H1~H5 时间轴）！`, 'ok');
  }

  function renderDirectorSetList(sets) {
    const box = $('rsListContainer');
    if (!box) return;
    if (!sets.length) {
      box.innerHTML = '<div class="empty-hint">暂无探险流程，点上方「+ 新建探险流程」或一键套用 3 套奇境模板。</div>';
      return;
    }
    box.innerHTML = sets.map((rs, idx) => {
      const modeZh = SCHEDULE_MODE_ZH[rs.scheduleMode] || '固定日';
      const dayText = rs.forcedDay > 0
        ? `Day ${rs.forcedDay}`
        : (Array.isArray(rs.dayPool) && rs.dayPool.length ? `候选 Day ${rs.dayPool.join('/')}` : '未选天数');
      const hourCnt = Object.values(rs.hours || {}).filter((arr) => Array.isArray(arr) && arr.length > 0).length;
      const fxCnt = Array.isArray(rs.stageEffects) ? rs.stageEffects.length : 0;
      return `
        <div class="mine-row ${idx === directorState.selectedIdx ? 'active' : ''}" data-rs-idx="${idx}">
          <strong>${escapeHtml(rs.setId || `探险 #${idx + 1}`)}</strong>
          <div class="bcr-sub">${escapeHtml(modeZh)} · ${escapeHtml(dayText)} · ${hourCnt} 小时 · ${fxCnt} 特效</div>
        </div>
      `;
    }).join('');
    box.querySelectorAll('[data-rs-idx]').forEach((el) => {
      el.addEventListener('click', () => {
        directorState.selectedIdx = parseInt(el.dataset.rsIdx, 10);
        renderWonderlandDirector();
      });
    });
  }

  function renderDirectorDayPool(rs) {
    const box = $('rsDayPoolPills');
    if (!box) return;
    const picked = new Set(Array.isArray(rs.dayPool) ? rs.dayPool.map(Number) : []);
    const buttons = [];
    for (let d = 1; d <= 15; d++) {
      if (OFFICIAL_RESERVED_DAYS.has(d)) {
        buttons.push(`
          <button type="button" class="day-pill day-reserved" disabled title="Day ${d} 为官方远征日，自动避让禁选，防止撞槽">
            Day ${d} <span class="day-pill-tag">官方远征日避让</span>
          </button>
        `);
      } else if (d === MIRROR_WORLD_DAY) {
        buttons.push(`
          <button type="button" class="day-pill day-mirror ${picked.has(d) ? 'active' : ''}" data-rs-day="${d}" title="Day 12 为镜中世界日，可酌情避让或同池轮换">
            Day ${d} <span class="day-pill-tag">镜中世界日</span>
          </button>
        `);
      } else {
        buttons.push(`
          <button type="button" class="day-pill ${picked.has(d) ? 'active' : ''}" data-rs-day="${d}">
            Day ${d}
          </button>
        `);
      }
    }
    box.innerHTML = buttons.join('');
    box.querySelectorAll('[data-rs-day]').forEach((btn) => {
      btn.addEventListener('click', () => {
        const day = parseInt(btn.dataset.rsDay, 10);
        if (!Number.isInteger(day) || OFFICIAL_RESERVED_DAYS.has(day)) return;
        const cur = new Set(Array.isArray(rs.dayPool) ? rs.dayPool.map(Number) : []);
        if (cur.has(day)) cur.delete(day);
        else cur.add(day);
        const sorted = Array.from(cur).filter((x) => !OFFICIAL_RESERVED_DAYS.has(x)).sort((a, b) => a - b);
        if (sorted.length) rs.dayPool = sorted;
        else delete rs.dayPool;
        notifyWorkspaceSetsChanged(false);
        renderDirectorSetList(ensureReplacementSetsArray(getWs()));
        renderDirectorDayPool(rs);
      });
    });
  }

  function renderDirectorStageEffects(rs) {
    const box = $('rsStageEffectsPills');
    if (!box) return;
    const active = new Set(Array.isArray(rs.stageEffects) ? rs.stageEffects : []);
    const catalog = getStageEffectsCatalog();
    box.innerHTML = catalog.map((opt) => `
      <button type="button" class="pill-btn ${active.has(opt.id) ? 'active' : ''}" data-rs-se="${escapeHtml(opt.id)}" title="${escapeHtml(opt.descZh)}">${escapeHtml(opt.nameZh)}</button>
    `).join('');
    box.querySelectorAll('[data-rs-se]').forEach((btn) => {
      btn.addEventListener('click', () => {
        const val = btn.dataset.rsSe;
        const next = new Set(Array.isArray(rs.stageEffects) ? rs.stageEffects : []);
        if (next.has(val)) next.delete(val);
        else next.add(val);
        const arr = Array.from(next);
        if (arr.length) rs.stageEffects = arr;
        else delete rs.stageEffects;
        notifyWorkspaceSetsChanged(false);
        renderDirectorSetList(ensureReplacementSetsArray(getWs()));
        renderDirectorStageEffects(rs);
      });
    });
  }

  function renderDirectorTimeline(rs, events) {
    const grid = $('rsTimelineGrid');
    if (!grid) return;
    rs.hours = sanitizeHoursMap(rs.hours);
    const eventById = new Map((events || []).map((ev) => [ev.eventId, ev]));
    const eventOptsHtml = (events && events.length)
      ? '<option value="">选择要加入本小时的事件...</option>'
        + events.map((ev) => {
            const typeTag = ev.eventType === 'CombatEncounter' ? '[战斗]' : (ev.eventType === 'PedestalEncounter' ? '[基座]' : '[奇遇]');
            return `<option value="${escapeHtml(ev.eventId)}">${typeTag} ${escapeHtml(ev.titleZh || ev.eventId)}</option>`;
          }).join('')
      : '<option value="">（本扩展包尚无事件，先在上方新建或套用模板）</option>';

    const cards = [];
    for (let h = 1; h <= 5; h++) {
      const list = Array.isArray(rs.hours[String(h)]) ? rs.hours[String(h)] : [];
      const entriesHtml = list.length
        ? list.map((entry, ei) => {
            const evObj = eventById.get(entry.templateId);
            const title = evObj ? (evObj.titleZh || entry.templateId) : entry.templateId;
            const kindLabel = entry.expectedType === 'CombatEncounter'
              ? (evObj?.bossType ? `战斗 · ${evObj.bossType}` : '战斗')
              : (entry.expectedType === 'PedestalEncounter' ? '基座' : '奇遇');
            return `
              <div class="rs-entry-chip">
                <div class="rs-entry-main">
                  <span class="rs-entry-title" title="${escapeHtml(entry.templateId)}">${escapeHtml(title)}</span>
                  <span class="rs-entry-sub">${escapeHtml(kindLabel)}</span>
                </div>
                <button type="button" class="btn btn-danger btn-xs" data-rs-rm-h="${h}" data-rs-rm-i="${ei}" title="移出本小时">✕</button>
              </div>
            `;
          }).join('')
        : `<div class="muted" style="font-size:11.5px;padding:6px 2px;">${h === 1 ? '留空时由入口事件自动开场，也可手动排入事件' : '尚未排入事件'}</div>`;

      cards.push(`
        <div class="rs-hour-card ${h === 5 ? 'is-boss-hour' : ''}">
          <div class="rs-hour-head">
            <span class="rs-hour-badge">H${h} · 第 ${h} 小时</span>
            <span class="rs-hour-role">${escapeHtml(HOUR_ROLES[h] || '')}</span>
          </div>
          <div class="rs-hour-entries">${entriesHtml}</div>
          <div class="rs-hour-add-row">
            <select data-rs-add-sel="${h}">${eventOptsHtml}</select>
            <button type="button" class="btn btn-outline btn-xs" data-rs-add-btn="${h}" ${(events && events.length) ? '' : 'disabled'}>+ 加入 H${h}</button>
          </div>
        </div>
      `);
    }
    grid.innerHTML = cards.join('');

    grid.querySelectorAll('[data-rs-add-btn]').forEach((btn) => {
      btn.addEventListener('click', () => {
        const h = btn.dataset.rsAddBtn;
        const sel = grid.querySelector(`[data-rs-add-sel="${h}"]`);
        const tid = sel && sel.value ? sel.value.trim() : '';
        if (!tid) {
          toast('请先在下拉框选择一个要加入的事件。', 'err');
          return;
        }
        const evObj = eventById.get(tid);
        const expectedType = (evObj && evObj.eventType) ? evObj.eventType : 'EventEncounter';
        rs.hours[String(h)] = Array.isArray(rs.hours[String(h)]) ? rs.hours[String(h)] : [];
        if (rs.hours[String(h)].some((x) => x.templateId === tid)) {
          toast(`H${h} 里已经包含这个事件了。`, 'err');
          return;
        }
        // 严格只写入 templateId 与 expectedType（绝不把 bossType 误塞在 hours 里！）
        rs.hours[String(h)].push({ templateId: tid, expectedType });
        notifyWorkspaceSetsChanged(false);
        renderDirectorSetList(ensureReplacementSetsArray(getWs()));
        renderDirectorTimeline(rs, events);
      });
    });

    grid.querySelectorAll('[data-rs-rm-h]').forEach((btn) => {
      btn.addEventListener('click', () => {
        const h = btn.dataset.rsRmH;
        const idx = parseInt(btn.dataset.rsRmI, 10);
        if (!Array.isArray(rs.hours[String(h)])) return;
        rs.hours[String(h)].splice(idx, 1);
        if (rs.hours[String(h)].length === 0) delete rs.hours[String(h)];
        notifyWorkspaceSetsChanged(false);
        renderDirectorSetList(ensureReplacementSetsArray(getWs()));
        renderDirectorTimeline(rs, events);
      });
    });
  }

  function updateForcedDayWarning(dayVal) {
    const warnEl = $('rsForcedDayWarn');
    if (!warnEl) return;
    if (OFFICIAL_RESERVED_DAYS.has(dayVal)) {
      warnEl.textContent = `⚠️ Day ${dayVal} 是官方远征日，严禁占用！请改为 0（改用候选日）或避开 6/9/10。`;
      warnEl.classList.remove('hidden');
    } else if (dayVal === MIRROR_WORLD_DAY) {
      warnEl.textContent = '💡 提示：Day 12 是镜中世界日，建议改用轮换防撞池避免撞车。';
      warnEl.classList.remove('hidden');
    } else {
      warnEl.textContent = '';
      warnEl.classList.add('hidden');
    }
  }

  function renderWonderlandDirector() {
    const ws = getWs();
    const sets = ensureReplacementSetsArray(ws);
    sets.forEach(normalizeSetInPlace);

    if (sets.length === 0) {
      directorState.selectedIdx = -1;
    } else if (directorState.selectedIdx < 0 || directorState.selectedIdx >= sets.length) {
      directorState.selectedIdx = 0;
    }

    renderDirectorSetList(sets);
    syncDirectorJsonTextarea();

    const rs = directorState.selectedIdx >= 0 ? sets[directorState.selectedIdx] : null;
    if ($('rsEditorEmpty')) $('rsEditorEmpty').classList.toggle('hidden', !!rs);
    if ($('rsEditorForm')) $('rsEditorForm').classList.toggle('hidden', !rs);
    if (!rs) return;

    const events = (ws && Array.isArray(ws.events)) ? ws.events : [];
    if ($('rsEditorHeading')) $('rsEditorHeading').textContent = `正在编排：${rs.setId || '未命名探险'}`;
    if ($('rsSetId')) $('rsSetId').value = rs.setId || '';

    const entSel = $('rsEntranceEncounterId');
    if (entSel) {
      const curEnt = rs.entranceEncounterId || '';
      const opts = ['<option value="">（请选择本扩展包里的入口事件）</option>']
        .concat(events.map((ev) => `<option value="${escapeHtml(ev.eventId)}" ${ev.eventId === curEnt ? 'selected' : ''}>${escapeHtml(ev.titleZh || ev.eventId)} (${escapeHtml(ev.eventId)})</option>`));
      if (curEnt && !events.some((ev) => ev.eventId === curEnt)) {
        opts.push(`<option value="${escapeHtml(curEnt)}" selected>${escapeHtml(curEnt)}（未在本包找到）</option>`);
      }
      entSel.innerHTML = opts.join('');
      entSel.value = curEnt;
    }

    if ($('rsScheduleMode')) $('rsScheduleMode').value = rs.scheduleMode || 'RotatingExpeditionPool';
    if ($('rsForcedDay')) $('rsForcedDay').value = String(rs.forcedDay ?? 0);
    updateForcedDayWarning(parseInt(rs.forcedDay ?? 0, 10));
    if ($('rsWeight')) $('rsWeight').value = String(rs.weight ?? 1);
    if ($('rsEndlessRepeatIntervalDays')) $('rsEndlessRepeatIntervalDays').value = String(rs.endlessRepeatIntervalDays ?? 0);
    if ($('rsForcedHour')) $('rsForcedHour').value = String(rs.forcedHour ?? 1);
    if ($('rsSlot')) $('rsSlot').value = String(rs.slot ?? 4);
    if ($('rsOncePerRun')) $('rsOncePerRun').checked = rs.oncePerRun !== false;
    if ($('rsFreeEntrance')) $('rsFreeEntrance').checked = rs.freeEntrance !== false;

    renderDirectorDayPool(rs);
    renderDirectorStageEffects(rs);
    renderDirectorTimeline(rs, events);
  }

  function bindWonderlandDirectorEvents() {
    if (!$('wonderlandDirectorPanel')) return;

    const getActiveSet = () => {
      const ws = getWs();
      const sets = ensureReplacementSetsArray(ws);
      return directorState.selectedIdx >= 0 ? sets[directorState.selectedIdx] : null;
    };

    $('btnNewReplacementSet')?.addEventListener('click', () => {
      const ws = getWs();
      if (!ws) { toast('请先新建或选择一个扩展包！', 'err'); return; }
      const modId = ws.manifest?.id || 'my-mod';
      const sets = ensureReplacementSetsArray(ws);
      const seq = sets.length + 1;
      sets.push({
        setId: `${modId}:set_wonderland_${seq}`,
        entranceEncounterId: (ws.events && ws.events[0] && ws.events[0].eventId) || '',
        scheduleMode: 'RotatingExpeditionPool',
        forcedDay: 0,
        dayPool: [5, 7, 8, 11],
        weight: 1.0,
        oncePerRun: true,
        forcedHour: 1,
        slot: 4,
        endlessRepeatIntervalDays: 0,
        freeEntrance: true,
        stageEffects: [],
        hours: {},
      });
      directorState.selectedIdx = sets.length - 1;
      notifyWorkspaceSetsChanged(false);
      renderWonderlandDirector();
      toast('已新建空白探险流程，请选择入口事件并在下方 H1~H5 时间轴添入遭遇。', 'ok');
    });

    $('btnTplYellowFog')?.addEventListener('click', () => applyWizardTemplate('yellow_fog'));
    $('btnTplRetroArchive')?.addEventListener('click', () => applyWizardTemplate('retro_archive'));
    $('btnTplGraftWorkshop')?.addEventListener('click', () => applyWizardTemplate('graft_workshop'));

    $('btnDeleteReplacementSet')?.addEventListener('click', () => {
      const ws = getWs();
      const sets = ensureReplacementSetsArray(ws);
      if (directorState.selectedIdx < 0 || directorState.selectedIdx >= sets.length) return;
      sets.splice(directorState.selectedIdx, 1);
      directorState.selectedIdx = sets.length ? Math.min(directorState.selectedIdx, sets.length - 1) : -1;
      notifyWorkspaceSetsChanged(false);
      renderWonderlandDirector();
      toast('已删除该探险流程。', 'ok');
    });

    $('rsSetId')?.addEventListener('input', () => {
      const rs = getActiveSet();
      if (!rs) return;
      rs.setId = $('rsSetId').value.trim();
      if ($('rsEditorHeading')) $('rsEditorHeading').textContent = `正在编排：${rs.setId || '未命名探险'}`;
      notifyWorkspaceSetsChanged(false);
      renderDirectorSetList(ensureReplacementSetsArray(getWs()));
    });

    $('rsEntranceEncounterId')?.addEventListener('change', () => {
      const rs = getActiveSet();
      if (!rs) return;
      rs.entranceEncounterId = $('rsEntranceEncounterId').value.trim();
      notifyWorkspaceSetsChanged(false);
    });

    $('rsScheduleMode')?.addEventListener('change', () => {
      const rs = getActiveSet();
      if (!rs) return;
      rs.scheduleMode = $('rsScheduleMode').value || 'FixedDay';
      notifyWorkspaceSetsChanged(false);
      renderDirectorSetList(ensureReplacementSetsArray(getWs()));
    });

    $('rsForcedDay')?.addEventListener('change', () => {
      const rs = getActiveSet();
      if (!rs) return;
      const val = Math.max(0, Math.min(99, parseInt($('rsForcedDay').value || '0', 10) || 0));
      rs.forcedDay = val;
      $('rsForcedDay').value = String(val);
      updateForcedDayWarning(val);
      notifyWorkspaceSetsChanged(false);
      renderDirectorSetList(ensureReplacementSetsArray(getWs()));
    });

    $('rsWeight')?.addEventListener('change', () => {
      const rs = getActiveSet();
      if (!rs) return;
      const n = parseFloat($('rsWeight').value || '1');
      rs.weight = Number.isFinite(n) && n >= 0 ? n : 1.0;
      notifyWorkspaceSetsChanged(false);
    });

    $('rsEndlessRepeatIntervalDays')?.addEventListener('change', () => {
      const rs = getActiveSet();
      if (!rs) return;
      rs.endlessRepeatIntervalDays = Math.max(0, parseInt($('rsEndlessRepeatIntervalDays').value || '0', 10) || 0);
      notifyWorkspaceSetsChanged(false);
    });

    $('rsForcedHour')?.addEventListener('change', () => {
      const rs = getActiveSet();
      if (!rs) return;
      rs.forcedHour = Math.max(1, Math.min(5, parseInt($('rsForcedHour').value || '1', 10) || 1));
      notifyWorkspaceSetsChanged(false);
    });

    $('rsSlot')?.addEventListener('change', () => {
      const rs = getActiveSet();
      if (!rs) return;
      rs.slot = Math.max(1, Math.min(4, parseInt($('rsSlot').value || '4', 10) || 4));
      notifyWorkspaceSetsChanged(false);
    });

    $('rsOncePerRun')?.addEventListener('change', () => {
      const rs = getActiveSet();
      if (!rs) return;
      rs.oncePerRun = !!$('rsOncePerRun').checked;
      notifyWorkspaceSetsChanged(false);
    });

    $('rsFreeEntrance')?.addEventListener('change', () => {
      const rs = getActiveSet();
      if (!rs) return;
      rs.freeEntrance = !!$('rsFreeEntrance').checked;
      notifyWorkspaceSetsChanged(false);
    });

    $('btnApplyReplacementSetsJson')?.addEventListener('click', () => {
      const ta = $('wsReplacementSetsJson');
      if (!ta) return;
      try {
        const parsed = JSON.parse(ta.value || '[]');
        if (!Array.isArray(parsed)) throw new Error('replacementSets 必须是 JSON 数组');
        const ws = getWs();
        if (!ws) { toast('请先新建或选择一个扩展包！', 'err'); return; }
        parsed.forEach(normalizeSetInPlace);
        ws.replacementSets = parsed;
        directorState.selectedIdx = parsed.length ? 0 : -1;
        notifyWorkspaceSetsChanged(false);
        renderWonderlandDirector();
        toast(`已应用 ${parsed.length} 套奇境探险流程到导演台！`, 'ok');
      } catch (err) {
        toast('探险流程 JSON 格式错误：' + err.message, 'err');
      }
    });
  }

  window.WonderlandDirector = {
    render: renderWonderlandDirector,
    onWorkspaceLoaded() {
      directorState.selectedIdx = 0;
      renderWonderlandDirector();
    },
    onEventsChanged() {
      renderWonderlandDirector();
    },
  };

  document.addEventListener('DOMContentLoaded', () => {
    bindWonderlandDirectorEvents();
    setTimeout(renderWonderlandDirector, 120);
  });

})();
