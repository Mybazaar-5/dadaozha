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

  // ── 镜中世界新原语（ReplacementSets）表单双向同步 ──
  function bindReplacementSetsHelpers() {
    const ta = $('wsReplacementSetsJson');
    const btnSample = $('btnAddSampleReplacementSet');
    const btnApply = $('btnApplyReplacementSetsJson');
    if (!ta) return;

    function syncFromWorkspace() {
      const ws = window.WorkshopBridge && window.WorkshopBridge.getWorkspace ? window.WorkshopBridge.getWorkspace() : null;
      if (ws && Array.isArray(ws.replacementSets)) {
        ta.value = JSON.stringify(ws.replacementSets, null, 2);
      } else if (!ta.value.trim()) {
        ta.value = '[]';
      }
    }

    document.querySelectorAll('.tab-btn[data-tab="events"]').forEach((b) => {
      b.addEventListener('click', () => setTimeout(syncFromWorkspace, 60));
    });

    if (btnSample) {
      btnSample.addEventListener('click', () => {
        const ws = window.WorkshopBridge && window.WorkshopBridge.getWorkspace ? window.WorkshopBridge.getWorkspace() : null;
        const modId = (ws && ws.manifest && ws.manifest.id) || 'my-temple-mod';
        const sample = [{
          setId: `${modId}:mirror_temple_6step`,
          forcedDay: 7,
          slotIndex: 3,
          hours: {
            "1": [{ templateId: `${modId}:step_1`, weight: 100 }],
            "2": [{ templateId: `${modId}:step_2`, weight: 100 }],
            "3": [{ templateId: `${modId}:step_3`, weight: 100 }],
            "4": [{ templateId: `${modId}:step_4`, weight: 100 }],
            "5": [{ templateId: `${modId}:step_5`, weight: 100 }],
            "6": [{ templateId: `${modId}:step_boss`, bossType: "DayStartPlayerMirror", weight: 100 }]
          }
        }];
        ta.value = JSON.stringify(sample, null, 2);
      });
    }

    if (btnApply) {
      btnApply.addEventListener('click', () => {
        try {
          const parsed = JSON.parse(ta.value || '[]');
          if (!Array.isArray(parsed)) throw new Error('replacementSets 必须是 JSON 数组');
          const ws = window.WorkshopBridge && window.WorkshopBridge.getWorkspace ? window.WorkshopBridge.getWorkspace() : null;
          if (ws) {
            ws.replacementSets = parsed;
            if (window.WorkshopBridge.markDirty) window.WorkshopBridge.markDirty(true);
            toast(`已同步 ${parsed.length} 个神庙替换集到工作区`, 'success');
          }
        } catch (err) {
          toast('ReplacementSets JSON 格式错误：' + err.message, 'error');
        }
      });
    }
  }
  document.addEventListener('DOMContentLoaded', bindReplacementSetsHelpers);

})();
