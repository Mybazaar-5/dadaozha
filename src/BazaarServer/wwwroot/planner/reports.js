/* 大巴扎 · 📖 复盘书模块（reports.js）
 * 接口严格对齐 #6 契约：
 *   GET /api/runs/reports/mine?limit=30
 *   GET /api/runs/{runId}/report
 *   GET /api/runs/{runId}/report.html (?download=1)
 * 严禁内联脚本 / onclick 属性 / data: <img>，全走 DOM/Blob 遵循 CSP。
 */
(() => {
  'use strict';

  const BP = window.BazaarPlanner;
  const VIZ = window.BazaarViz;
  if (!BP || !VIZ) return;

  const {
    API_BASE = '',
    h, clear, clamp, toast, showError, copyText, heroName, tierZh, fmtTime,
    apiRoot, ensureCards, sendBoardToArena, switchAppModule,
    MODE_ZH: BP_MODE_ZH, playModeZh: bpPlayModeZh,
  } = BP;
  const {
    fmtNum, fmtMs, effectTypeZh, normalizeBoardSpec, resolveCardName,
    resolveSocketEffectVisual, sizeToWidth, renderReadonlyBoard,
    renderCombatChart, renderSynergyGraph, renderCardStats,
  } = VIZ;

  const MODE_ZH = {
    Unranked: '匹配',
    Ranked: '排位',
    Normal: '常规',
    Tournament: '锦标赛',
    DailyChallenge: '每日挑战',
    Endless: '无尽爬塔',
    EndlessTower: '无尽爬塔',
    CrossHeroMayhem: '跨职业大乱斗',
    MutatorChallenge: '肉鸽词条挑战',
    BossRush: 'Boss 车轮战',
    Sandbox: '沙盒构筑实验室',
    SandboxLab: '沙盒构筑实验室',
    HextechAugments: '海克斯强化',
    ...(BP_MODE_ZH || {}),
  };

  const repState = {
    loadingList: false,
    loadingDetail: false,
    runs: [],
    selectedRunId: null,
    report: null,
    selectedDayIdx: 0,
    chartMode: 'all', // all | damage | defense
    mobileShowDetail: false,
    exportingPng: false,
    listLoaded: false,
  };

  function getContainer() { return document.getElementById('mod-reports'); }

  let activeOfflineOverlayCleanup = null;

  function closeOfflineOverlay() {
    if (typeof activeOfflineOverlayCleanup === 'function') {
      const fn = activeOfflineOverlayCleanup;
      activeOfflineOverlayCleanup = null;
      fn();
    }
  }

  function resetReportsState() {
    closeOfflineOverlay();
    repState.loadingList = false;
    repState.loadingDetail = false;
    repState.runs = [];
    repState.selectedRunId = null;
    repState.report = null;
    repState.selectedDayIdx = 0;
    repState.mobileShowDetail = false;
    repState.listLoaded = false;
    renderReports();
  }

  function playModeZh(m) {
    if (!m) return '常规';
    return (typeof bpPlayModeZh === 'function' ? bpPlayModeZh(m) : null) || MODE_ZH[m] || m;
  }

  function combatTypeZh(t) {
    const s = String(t || '').toLowerCase();
    if (s.includes('pvp') || s.includes('ghost')) return 'PvP';
    if (s.includes('pve') || s.includes('monster') || s.includes('combat')) return '野怪';
    return t || '战斗';
  }

  function resultInfo(res) {
    const s = String(res || '').toLowerCase();
    if (s === 'win' || s === 'victory' || s === 'playerwin' || s === 'won') return { cls: 'win', badge: 'badge-green', label: '胜' };
    if (s === 'loss' || s === 'defeat' || s === 'opponentwin' || s === 'lost') return { cls: 'loss', badge: 'badge-red', label: '负' };
    return { cls: 'draw', badge: 'badge-yellow', label: '平' };
  }

  function runStatusBadge(r) {
    if (!r.isEnded) return { cls: 'badge-blue', text: '进行中' };
    const reason = String(r.endedReason || '').toLowerCase();
    if (reason.includes('victory') || reason.includes('win') || (r.victories || 0) >= 10) {
      return { cls: 'badge-green', text: '胜利' };
    }
    if (reason.includes('abandon') || reason.includes('concede')) {
      return { cls: 'badge-gray', text: '已放弃' };
    }
    return { cls: 'badge-red', text: '战败' };
  }

  async function loadRunList(targetRunId = null) {
    repState.loadingList = true;
    renderReports();
    try {
      const data = await apiRoot('/api/runs/reports/mine', { query: { limit: 30 } });
      repState.runs = Array.isArray(data && data.runs) ? data.runs : [];
      repState.listLoaded = true;

      const wantId = targetRunId || repState.selectedRunId || (repState.runs[0] && repState.runs[0].runId) || null;
      if (wantId && (wantId !== repState.selectedRunId || !repState.report)) {
        await loadReportDetail(wantId, !!targetRunId);
      }
    } catch (e) {
      showError(e, '加载复盘对局列表失败');
    } finally {
      repState.loadingList = false;
      renderReports();
    }
  }

  let detailSeq = 0;
  async function loadReportDetail(runId, openMobileDetail = true) {
    if (!runId) return;
    const mySeq = ++detailSeq;
    repState.selectedRunId = runId;
    repState.loadingDetail = true;
    if (openMobileDetail) repState.mobileShowDetail = true;
    // 更新地址栏干净 Hash，方便分享或刷新直达
    if (BP.getActiveModule() === 'reports') {
      try {
        history.replaceState(null, '', `${window.location.pathname}${window.location.search}#tab=reports&runId=${encodeURIComponent(runId)}`);
      } catch { /* 忽略 history 限制 */ }
    }
    renderReports();
    try {
      const rep = await apiRoot(`/api/runs/${encodeURIComponent(runId)}/report`);
      if (mySeq !== detailSeq) return;
      repState.report = rep;
      const days = Array.isArray(rep && rep.days) ? rep.days : [];
      repState.selectedDayIdx = Math.max(0, days.length - 1);
      // 预拉取所有棋盘卡牌中文名
      const boards = [];
      for (const d of days) {
        if (d && d.playerBoard) boards.push(d.playerBoard);
        if (d && d.opponentBoard) boards.push(d.opponentBoard);
      }
      if (boards.length) ensureCards(boards).then(() => renderReports()).catch(() => {});
    } catch (e) {
      if (mySeq !== detailSeq) return;
      repState.report = null;
      showError(e, '加载本局复盘书失败');
    } finally {
      if (mySeq === detailSeq) {
        repState.loadingDetail = false;
        renderReports();
      }
    }
  }

  function hasNativeBridge() {
    return !!(window.BazaarNative && typeof window.BazaarNative === 'object');
  }

  function hasNativeSaveDownload() {
    return !!(window.BazaarNative && typeof window.BazaarNative.saveDownloadFile === 'function');
  }

  function encodeUtf8Base64(text) {
    if (typeof BP.utf8ToBase64 === 'function') return BP.utf8ToBase64(text);
    const str = String(text ?? '');
    if (typeof TextEncoder !== 'undefined') {
      const bytes = new TextEncoder().encode(str);
      const chunkSize = 0x4000;
      const parts = [];
      for (let i = 0; i < bytes.length; i += chunkSize) {
        parts.push(String.fromCharCode.apply(null, bytes.subarray(i, i + chunkSize)));
      }
      return btoa(parts.join(''));
    }
    return btoa(unescape(encodeURIComponent(str)));
  }

  function invokeNativeDownload(filename, mime, base64) {
    const raw = window.BazaarNative.saveDownloadFile(filename, mime, base64);
    let res = { ok: raw !== false };
    if (raw && typeof raw === 'object') {
      res = raw;
    } else if (typeof raw === 'string' && raw.trim()) {
      try { res = JSON.parse(raw); } catch { res = { ok: true, message: raw.trim() }; }
    }
    if (res && res.ok === false) {
      throw new Error(res.error || '原生文件保存失败');
    }
    return res || { ok: true };
  }

  async function canLoadDirectReportUrl(reportUrl) {
    try {
      const resp = await fetch(reportUrl, { method: 'HEAD', credentials: 'same-origin', cache: 'no-store' });
      return !!(resp && resp.ok);
    } catch {
      return false;
    }
  }

  /** 页内全屏预览离线交互式 HTML（Android WebView 与弹窗受限浏览器通用，严格遵守 CSP 零内联脚本/属性）。 */
  function openOfflineHtmlOverlay(runId, opts = {}) {
    closeOfflineOverlay();
    const { reportUrl = '', html = null } = opts;
    let cachedHtml = typeof html === 'string' ? html : null;
    let downloading = false;

    const rep = repState.report && repState.report.runId === runId ? repState.report : null;
    const titleLabel = rep
      ? `📖 离线复盘书预览 · ${heroName(rep.hero)} (${String(runId).slice(0, 8)})`
      : `📖 离线复盘书预览 · ${String(runId).slice(0, 12)}`;

    const btnDownload = h('button', {
      type: 'button',
      class: 'btn btn-gold btn-sm',
      onclick: async () => {
        if (downloading) return;
        downloading = true;
        btnDownload.disabled = true;
        btnDownload.textContent = '保存中…';
        try {
          await downloadOfflineHtml(runId, cachedHtml);
        } finally {
          downloading = false;
          btnDownload.disabled = false;
          btnDownload.textContent = hasNativeSaveDownload() ? '⬇ 保存离线 HTML' : '⬇ 下载离线 HTML';
        }
      },
    }, hasNativeSaveDownload() ? '⬇ 保存离线 HTML' : '⬇ 下载离线 HTML');

    const btnClose = h('button', {
      type: 'button',
      class: 'btn btn-subtle btn-sm',
      onclick: () => closeOfflineOverlay(),
    }, '✕ 关闭预览');

    const iframe = h('iframe', {
      class: 'rep-offline-iframe',
      title: '单文件离线交互式复盘书预览',
    });
    if (reportUrl) {
      iframe.src = reportUrl;
    } else if (cachedHtml !== null) {
      iframe.srcdoc = cachedHtml;
    }

    const overlay = h('div', {
      class: 'rep-offline-overlay',
      role: 'dialog',
      'aria-modal': 'true',
      'aria-label': '离线复盘书全屏预览',
    },
      h('div', { class: 'rep-offline-bar' },
        h('div', { class: 'rep-offline-title', text: titleLabel }),
        h('div', { class: 'rep-offline-actions' }, btnDownload, btnClose)),
      h('div', { class: 'rep-offline-frame-wrap' }, iframe));

    const prevOverflow = document.body.style.overflow;
    document.body.style.overflow = 'hidden';

    const onKeyDown = (ev) => {
      if (ev.key === 'Escape') {
        ev.preventDefault();
        closeOfflineOverlay();
      }
    };
    document.addEventListener('keydown', onKeyDown);

    activeOfflineOverlayCleanup = () => {
      document.removeEventListener('keydown', onKeyDown);
      document.body.style.overflow = prevOverflow;
      overlay.remove();
    };

    document.body.appendChild(overlay);
  }

  /** 带 X-Planner-Session 认证打开单文件离线交互式 HTML（WebView / 拦截弹窗走页内全屏覆盖层）。 */
  async function openOfflineHtmlTab(runId) {
    if (!runId) return;
    const reportPath = `/api/runs/${encodeURIComponent(runId)}/report.html`;
    const reportUrl = `${API_BASE}${reportPath}`;

    // Android WebView 绕开无效的 window.open，直接启用页内全屏覆盖层
    if (hasNativeBridge()) {
      try {
        if (await canLoadDirectReportUrl(reportUrl)) {
          openOfflineHtmlOverlay(runId, { reportUrl });
          return;
        }
        const html = await apiRoot(reportPath, { responseType: 'text' });
        openOfflineHtmlOverlay(runId, { html });
      } catch (e) {
        showError(e, '打开离线复盘页失败');
      }
      return;
    }

    // 桌面浏览器优先新标签打开，被弹窗拦截时无缝回退页内全屏预览
    const win = window.open('', '_blank');
    if (!win || win.closed) {
      try {
        if (await canLoadDirectReportUrl(reportUrl)) {
          openOfflineHtmlOverlay(runId, { reportUrl });
          return;
        }
        const html = await apiRoot(reportPath, { responseType: 'text' });
        openOfflineHtmlOverlay(runId, { html });
      } catch (e) {
        showError(e, '打开离线复盘页失败');
      }
      return;
    }

    try {
      const html = await apiRoot(reportPath, { responseType: 'text' });
      const blob = new Blob([html], { type: 'text/html;charset=utf-8' });
      const url = URL.createObjectURL(blob);
      if (win && !win.closed) {
        win.location.href = url;
      } else {
        openOfflineHtmlOverlay(runId, { html });
      }
      setTimeout(() => URL.revokeObjectURL(url), 60000);
    } catch (e) {
      if (win && !win.closed) win.close();
      showError(e, '打开离线复盘页失败');
    }
  }

  /** 带 X-Planner-Session 认证下载单文件离线 HTML（?download=1；Android WebView 走原生落盘）。 */
  async function downloadOfflineHtml(runId, preloadedHtml = null) {
    if (!runId) return;
    const filename = `bazaar-report-${String(runId).slice(0, 12)}.html`;
    try {
      if (hasNativeSaveDownload()) {
        const html = typeof preloadedHtml === 'string'
          ? preloadedHtml
          : await apiRoot(`/api/runs/${encodeURIComponent(runId)}/report.html`, {
            query: { download: 1 },
            responseType: 'text',
          });
        const base64 = encodeUtf8Base64(html);
        const res = invokeNativeDownload(filename, 'text/html', base64);
        toast(res && res.path ? `离线复盘书已保存：${res.path}` : `离线复盘书 ${filename} 已保存至下载目录`, 'ok', 5500);
        return;
      }

      const blob = typeof preloadedHtml === 'string'
        ? new Blob([preloadedHtml], { type: 'text/html;charset=utf-8' })
        : await apiRoot(`/api/runs/${encodeURIComponent(runId)}/report.html`, {
          query: { download: 1 },
          responseType: 'blob',
        });
      const url = URL.createObjectURL(blob);
      const a = h('a', { href: url, download: filename, style: { display: 'none' } });
      document.body.appendChild(a);
      a.click();
      a.remove();
      setTimeout(() => URL.revokeObjectURL(url), 15000);
      toast('离线复盘书 HTML 已开始下载');
    } catch (e) {
      showError(e, '下载离线复盘书失败');
    }
  }

  /** 将当前复盘日一键复现进竞技场（我方 + 敌方 1v1）。 */
  function replayDayInArena(rep, dayRec) {
    const pBoard = normalizeBoardSpec(dayRec.playerBoard, {
      name: `我方 · ${heroName(rep.hero)} 第${dayRec.day}天`,
      hero: rep.hero,
      day: dayRec.day,
      healthMax: dayRec.playerHpStart || undefined,
      shareCode: dayRec.shareCode || undefined,
    });
    const oBoard = normalizeBoardSpec(dayRec.opponentBoard, {
      name: dayRec.opponentName || `${heroName(dayRec.opponentHero)} · 第${dayRec.day}天`,
      hero: dayRec.opponentHero || 'Vanessa',
      day: dayRec.day,
      healthMax: dayRec.opponentHpStart || undefined,
      shareCode: dayRec.opponentShareCode || undefined,
    });
    if (pBoard) sendBoardToArena(pBoard, 'sideA');
    if (oBoard) sendBoardToArena(oBoard, 'opponent');
    switchAppModule('arena');
  }

  /** 纯前端 Canvas 导出巴扎深海鎏金复盘 PNG 长图（零外链 / 零 CSP 风险）。 */
  async function exportDayPng(rep, dayRec) {
    if (!rep || !dayRec || repState.exportingPng) return;
    repState.exportingPng = true;
    renderReports();
    try {
      const W = 1080;
      const pBoard = normalizeBoardSpec(dayRec.playerBoard, { hero: rep.hero, day: dayRec.day, name: `我方 · ${heroName(rep.hero)}` });
      const oBoard = normalizeBoardSpec(dayRec.opponentBoard, { hero: dayRec.opponentHero, day: dayRec.day, name: dayRec.opponentName || heroName(dayRec.opponentHero) });
      const stats = (Array.isArray(dayRec.cardStats) ? dayRec.cardStats : []).slice()
        .sort((a, b) => ((Number(b.damage) || 0) + (Number(b.defense) || 0)) - ((Number(a.damage) || 0) + (Number(a.defense) || 0)))
        .slice(0, 6);
      const edges = (Array.isArray(dayRec.synergyEdges) ? dayRec.synergyEdges : []).slice(0, 8);

      const hasOpp = !!(oBoard && ((oBoard.items && oBoard.items.length) || oBoard.shareCode));
      const H = 180 + 215 + (hasOpp ? 215 : 0) + 320 + (stats.length ? 80 + stats.length * 42 : 0) + (edges.length ? 115 : 0) + 64;

      const canvas = document.createElement('canvas');
      canvas.width = W;
      canvas.height = H;
      const ctx = canvas.getContext('2d');
      if (!ctx) throw new Error('浏览器不支持 Canvas 绘图');

      // 深海鎏金背景
      const bg = ctx.createLinearGradient(0, 0, W, H);
      bg.addColorStop(0, '#0c1c31');
      bg.addColorStop(0.5, '#07111e');
      bg.addColorStop(1, '#0b192b');
      ctx.fillStyle = bg;
      ctx.fillRect(0, 0, W, H);

      const roundRect = (x, y, w, hVal, r) => {
        ctx.beginPath();
        ctx.moveTo(x + r, y);
        ctx.arcTo(x + w, y, x + w, y + hVal, r);
        ctx.arcTo(x + w, y + hVal, x, y + hVal, r);
        ctx.arcTo(x, y + hVal, x, y, r);
        ctx.arcTo(x, y, x + w, y, r);
        ctx.closePath();
      };

      const tierColorMap = {
        Bronze: '#c58a5c',
        Silver: '#c3ccd6',
        Gold: '#e8bb4c',
        Diamond: '#6fd6ea',
        Legendary: '#c98bff',
      };

      // 头部卡片
      let y = 26;
      roundRect(28, y, W - 56, 132, 14);
      ctx.fillStyle = '#11243c';
      ctx.fill();
      ctx.strokeStyle = 'rgba(240, 198, 108, 0.52)';
      ctx.lineWidth = 2;
      ctx.stroke();

      const resMeta = resultInfo(dayRec.result);
      ctx.fillStyle = '#f4d38a';
      ctx.font = 'bold 28px "Microsoft YaHei UI", sans-serif';
      ctx.fillText(`大盗扎 · 复盘书 · ${heroName(rep.hero)}`, 52, y + 48);

      ctx.fillStyle = '#9fb3c8';
      ctx.font = '16px "Microsoft YaHei UI", sans-serif';
      ctx.fillText(
        `第 ${dayRec.day} 天（${combatTypeZh(dayRec.combatType)}） · 对阵 ${dayRec.opponentName || heroName(dayRec.opponentHero)} · 耗时 ${fmtMs(dayRec.durationMs)} · 全程 ${rep.victories || 0}胜 ${rep.defeats || 0}负`,
        52, y + 84,
      );
      ctx.fillText(
        `我方血量 ${fmtNum(dayRec.playerHpStart)} → ${fmtNum(dayRec.playerHpEnd)}    |    敌方血量 ${fmtNum(dayRec.opponentHpStart)} → ${fmtNum(dayRec.opponentHpEnd)}`,
        52, y + 112,
      );

      // 右上胜负印章
      roundRect(W - 148, y + 26, 94, 44, 22);
      ctx.fillStyle = resMeta.cls === 'win' ? 'rgba(56,211,153,0.22)' : resMeta.cls === 'loss' ? 'rgba(242,95,109,0.22)' : 'rgba(247,201,72,0.22)';
      ctx.fill();
      ctx.strokeStyle = resMeta.cls === 'win' ? '#38d399' : resMeta.cls === 'loss' ? '#f25f6d' : '#f7c948';
      ctx.lineWidth = 1.6;
      ctx.stroke();
      ctx.fillStyle = ctx.strokeStyle;
      ctx.font = 'bold 20px "Microsoft YaHei UI", sans-serif';
      ctx.textAlign = 'center';
      ctx.fillText(resMeta.label === '胜' ? '胜利' : resMeta.label === '负' ? '战败' : '平局', W - 101, y + 55);
      ctx.textAlign = 'left';

      y += 154;

      // 棋盘绘制函数
      const drawBoardBlock = (label, board) => {
        roundRect(28, y, W - 56, 196, 12);
        ctx.fillStyle = '#0e1d30';
        ctx.fill();
        ctx.strokeStyle = 'rgba(212,168,83,0.28)';
        ctx.lineWidth = 1.4;
        ctx.stroke();

        ctx.fillStyle = '#f4d38a';
        ctx.font = 'bold 17px "Microsoft YaHei UI", sans-serif';
        ctx.fillText(`${label}  ·  ${heroName(board.hero)}  ·  ❤ ${fmtNum(board.healthMax)}`, 48, y + 30);

        const bx = 48;
        const by = y + 46;
        const bw = W - 96;
        const gap = 6;
        const cellW = (bw - gap * 9) / 10;
        const cellH = 96;

        // 10 个底槽
        for (let s = 0; s < 10; s++) {
          const sx = bx + s * (cellW + gap);
          roundRect(sx, by, cellW, cellH, 7);
          ctx.fillStyle = 'rgba(255,255,255,0.025)';
          ctx.fill();
          ctx.strokeStyle = 'rgba(159,179,200,0.2)';
          ctx.lineWidth = 1;
          ctx.stroke();
        }
        // 物品卡片
        for (const it of board.items || []) {
          const w = clamp(sizeToWidth(it.size, it.width), 1, 3);
          const s = clamp(parseInt(it.socket ?? 0, 10) || 0, 0, 10 - w);
          const ix = bx + s * (cellW + gap);
          const iw = w * cellW + (w - 1) * gap;
          const tc = tierColorMap[it.tier] || '#c58a5c';
          roundRect(ix, by, iw, cellH, 8);
          ctx.fillStyle = '#18304d';
          ctx.fill();
          ctx.strokeStyle = tc;
          ctx.lineWidth = 2;
          ctx.stroke();

          ctx.fillStyle = '#eef4fb';
          ctx.font = 'bold 13px "Microsoft YaHei UI", sans-serif';
          const nm = resolveCardName(it);
          ctx.fillText(nm.length > w * 5 ? `${nm.slice(0, w * 5)}…` : nm, ix + 6, by + 24, iw - 12);
          ctx.fillStyle = tc;
          ctx.font = '11px "Microsoft YaHei UI", sans-serif';
          ctx.fillText(tierZh(it.tier), ix + 6, by + 44);
          if (it.enchantment) {
            ctx.fillStyle = '#5bb8ff';
            ctx.fillText(BP.ENCH_ZH[it.enchantment] || it.enchantment, ix + 6, by + 62, iw - 12);
          }
        }
        // 六边形槽位特效
        for (const se of board.socketEffects || []) {
          const s = clamp(parseInt(se.socket ?? 0, 10) || 0, 0, 9);
          const cx = bx + s * (cellW + gap) + cellW / 2;
          const cy = by + cellH - 4;
          const vis = resolveSocketEffectVisual(se);
          ctx.beginPath();
          for (let k = 0; k < 6; k++) {
            const ang = (Math.PI / 3) * k - Math.PI / 2;
            const px = cx + Math.cos(ang) * 12;
            const py = cy + Math.sin(ang) * 12;
            if (k === 0) ctx.moveTo(px, py);
            else ctx.lineTo(px, py);
          }
          ctx.closePath();
          ctx.fillStyle = vis.kind === 'stove' ? '#ff7b47' : vis.kind === 'cooler' ? '#5fd4ff' : vis.kind === 'note' ? '#c98bff' : '#e8bb4c';
          ctx.fill();
        }

        // 技能行
        ctx.fillStyle = '#9fb3c8';
        ctx.font = '13px "Microsoft YaHei UI", sans-serif';
        const skText = (board.skills || []).length
          ? `技能：${board.skills.map((sk) => `${resolveCardName(sk)}(${tierZh(sk.tier)})`).join(' · ')}`
          : '技能：无';
        ctx.fillText(skText, 48, y + 174, W - 96);

        y += 215;
      };

      if (pBoard) drawBoardBlock('我方阵容', pBoard);
      if (hasOpp) drawBoardBlock('敌方阵容', oBoard);

      // 伤害防御曲线卡片
      roundRect(28, y, W - 56, 300, 12);
      ctx.fillStyle = '#0e1d30';
      ctx.fill();
      ctx.strokeStyle = 'rgba(212,168,83,0.28)';
      ctx.lineWidth = 1.4;
      ctx.stroke();

      ctx.fillStyle = '#f4d38a';
      ctx.font = 'bold 17px "Microsoft YaHei UI", sans-serif';
      ctx.fillText('0–60s 伤害 / 防御对比曲线', 48, y + 30);

      const curves = dayRec.curves || {};
      const cSeries = [
        { label: '我方伤害', color: '#ff8e53', data: curves.playerDamage || [], dashed: false },
        { label: '我方防御', color: '#5bb8ff', data: curves.playerDefense || [], dashed: false },
        { label: '敌方伤害', color: '#f25f6d', data: curves.opponentDamage || [], dashed: true },
        { label: '敌方防御', color: '#c98bff', data: curves.opponentDefense || [], dashed: true },
      ].filter((s) => Array.isArray(s.data) && s.data.length > 0);

      // 图例
      let lx = 310;
      ctx.font = '13px "Microsoft YaHei UI", sans-serif';
      for (const s of cSeries) {
        ctx.fillStyle = s.color;
        ctx.fillRect(lx, y + 20, 14, 4);
        ctx.fillStyle = '#cbd8e6';
        ctx.fillText(s.label, lx + 20, y + 27);
        lx += 110;
      }

      const gx = 92;
      const gy = y + 48;
      const gw = W - 140;
      const gh = 212;
      ctx.fillStyle = '#081220';
      ctx.fillRect(gx, gy, gw, gh);

      const maxLen = Math.max(2, ...cSeries.map((s) => s.data.length));
      let maxV = 10;
      for (const s of cSeries) for (const v of s.data) if (Number(v) > maxV) maxV = Number(v);
      maxV *= 1.08;

      ctx.strokeStyle = 'rgba(159,179,200,0.14)';
      ctx.fillStyle = '#7f98b2';
      ctx.font = '12px "Cascadia Code", Consolas, monospace';
      ctx.textAlign = 'right';
      for (let t = 0; t <= 4; t++) {
        const py = gy + gh - (t / 4) * gh;
        ctx.beginPath();
        ctx.moveTo(gx, py);
        ctx.lineTo(gx + gw, py);
        ctx.stroke();
        ctx.fillText(fmtNum((t / 4) * maxV), gx - 10, py + 4);
      }
      ctx.textAlign = 'left';

      for (const s of cSeries) {
        ctx.save();
        ctx.beginPath();
        s.data.forEach((v, i) => {
          const px = gx + (i / (maxLen - 1)) * gw;
          const py = gy + gh - clamp((Number(v) || 0) / maxV, 0, 1) * gh;
          if (i === 0) ctx.moveTo(px, py);
          else ctx.lineTo(px, py);
        });
        ctx.strokeStyle = s.color;
        ctx.lineWidth = 2.4;
        if (s.dashed) ctx.setLineDash([7, 5]);
        ctx.stroke();
        ctx.restore();
      }
      y += 320;

      // 单卡贡献 Top 6
      if (stats.length) {
        const boxH = 60 + stats.length * 42;
        roundRect(28, y, W - 56, boxH, 12);
        ctx.fillStyle = '#0e1d30';
        ctx.fill();
        ctx.strokeStyle = 'rgba(212,168,83,0.28)';
        ctx.lineWidth = 1.4;
        ctx.stroke();

        ctx.fillStyle = '#f4d38a';
        ctx.font = 'bold 17px "Microsoft YaHei UI", sans-serif';
        ctx.fillText('单卡贡献排行（Top 6）', 48, y + 32);

        const topMax = Math.max(1, ...stats.map((c) => Math.max(Number(c.damage) || 0, Number(c.defense) || 0)));
        stats.forEach((c, idx) => {
          const ry = y + 58 + idx * 42;
          const dmg = Math.max(0, Number(c.damage) || 0);
          const def = Math.max(0, Number(c.defense) || 0);
          ctx.fillStyle = '#eef4fb';
          ctx.font = 'bold 14px "Microsoft YaHei UI", sans-serif';
          ctx.fillText(resolveCardName(c), 48, ry);
          ctx.fillStyle = '#ff8e72';
          ctx.font = '13px "Cascadia Code", Consolas, monospace';
          ctx.fillText(`伤害 ${fmtNum(dmg)}`, 290, ry);
          ctx.fillStyle = '#67d9ff';
          ctx.fillText(`防御 ${fmtNum(def)}`, 440, ry);
          ctx.fillStyle = '#9fb3c8';
          ctx.fillText(`触发 ${c.castCount ?? 0} 次`, 590, ry);

          // 迷你条
          ctx.fillStyle = 'rgba(255,255,255,0.06)';
          ctx.fillRect(720, ry - 11, 290, 8);
          ctx.fillStyle = '#ff8e53';
          ctx.fillRect(720, ry - 11, (dmg / topMax) * 142, 8);
          ctx.fillStyle = '#5bb8ff';
          ctx.fillRect(868, ry - 11, (def / topMax) * 142, 8);
        });
        y += boxH + 20;
      }

      // 因果联动摘要
      if (edges.length) {
        roundRect(28, y, W - 56, 98, 12);
        ctx.fillStyle = '#0e1d30';
        ctx.fill();
        ctx.strokeStyle = 'rgba(212,168,83,0.28)';
        ctx.lineWidth = 1.4;
        ctx.stroke();

        ctx.fillStyle = '#f4d38a';
        ctx.font = 'bold 16px "Microsoft YaHei UI", sans-serif';
        ctx.fillText('核心因果联动摘要', 48, y + 30);

        ctx.fillStyle = '#cbd8e6';
        ctx.font = '13px "Microsoft YaHei UI", sans-serif';
        const line1 = edges.slice(0, 4).map((e) => `${e.sourceName}→${e.targetName}(${effectTypeZh(e.effectType)}×${e.count || 1})`).join('   ·   ');
        const line2 = edges.slice(4, 8).map((e) => `${e.sourceName}→${e.targetName}(${effectTypeZh(e.effectType)}×${e.count || 1})`).join('   ·   ');
        ctx.fillText(line1, 48, y + 58, W - 96);
        if (line2) ctx.fillText(line2, 48, y + 82, W - 96);
        y += 115;
      }

      // 页脚水印
      ctx.fillStyle = '#6c8299';
      ctx.font = '13px "Microsoft YaHei UI", sans-serif';
      ctx.fillText(`大盗扎自建服 · 复盘书导出  |  Run ${rep.runId}  |  ${fmtTime(rep.savedAt) || ''}`, 36, H - 24);

      const filename = `bazaar-day${dayRec.day}-${String(rep.runId).slice(0, 8)}.png`;
      if (hasNativeSaveDownload()) {
        const dataUrl = canvas.toDataURL('image/png');
        const commaIdx = dataUrl.indexOf(',');
        const base64 = commaIdx >= 0 ? dataUrl.slice(commaIdx + 1) : '';
        if (!base64) throw new Error('PNG 编码失败');
        const res = invokeNativeDownload(filename, 'image/png', base64);
        toast(
          res && res.path
            ? `第 ${dayRec.day} 天复盘长图已保存：${res.path}`
            : `第 ${dayRec.day} 天复盘长图 PNG 已保存至下载目录`,
          'ok',
          5500,
        );
      } else {
        const blob = await new Promise((resolve, reject) => {
          canvas.toBlob((b) => (b ? resolve(b) : reject(new Error('PNG 编码失败'))), 'image/png');
        });
        const url = URL.createObjectURL(blob);
        const a = h('a', { href: url, download: filename, style: { display: 'none' } });
        document.body.appendChild(a);
        a.click();
        a.remove();
        setTimeout(() => URL.revokeObjectURL(url), 15000);
        toast(`第 ${dayRec.day} 天复盘长图 PNG 已导出`);
      }
    } catch (e) {
      showError(e, '导出 PNG 长图失败');
    } finally {
      repState.exportingPng = false;
      renderReports();
    }
  }

  function renderReports() {
    const root = getContainer();
    if (!root) return;
    clear(root);

    const main = h('div', { class: 'fusion-main' });

    main.appendChild(h('div', { class: 'fusion-head-bar' },
      h('div', { class: 'fusion-head-title' },
        h('h2', { text: '📖 战局复盘书' }),
        h('span', { class: 'muted', text: '逐日回看 10 格棋盘、伤害防御曲线与因果拓扑，一键离线保存或送入竞技场复现' })),
      h('div', { class: 'fusion-head-actions' },
        h('button', {
          type: 'button', class: 'btn btn-subtle btn-sm', disabled: repState.loadingList,
          onclick: () => loadRunList(repState.selectedRunId),
        }, repState.loadingList ? '刷新中…' : '↻ 刷新对局列表'))));

    const layout = h('div', { class: `rep-layout ${repState.mobileShowDetail && repState.selectedRunId ? 'mobile-has-detail' : ''}` });

    // 左栏：可复盘对局卡片列表
    const listPanel = h('aside', { class: 'card-panel rep-list-panel' },
      h('div', { class: 'panel-header compact' },
        h('h2', null, '近期可复盘对局 ', h('span', { class: 'count-tag', text: String(repState.runs.length) }))));

    const listBox = h('div', { class: 'rep-run-list' });
    if (repState.loadingList && !repState.runs.length) {
      listBox.appendChild(h('div', { class: 'loading-line', text: '正在读取近期复盘对局…' }));
    } else if (!repState.runs.length) {
      listBox.appendChild(h('div', { class: 'empty-state', style: { padding: '24px 10px' } },
        h('div', { class: 'es-icon', text: '📖' }),
        h('h3', { text: '还没有已归档的复盘对局' }),
        h('p', { class: 'muted', text: '完成任意一场常规/排位战斗后，系统会自动无感归档每一天的复盘书。' })));
    } else {
      for (const r of repState.runs) {
        const st = runStatusBadge(r);
        listBox.appendChild(h('div', {
          class: `rep-run-card ${repState.selectedRunId === r.runId ? 'active' : ''}`,
          onclick: () => loadReportDetail(r.runId, true),
        },
          h('div', { class: 'rep-run-head' },
            h('span', { class: 'rep-run-hero', text: heroName(r.hero) }),
            h('span', { class: `badge ${st.cls}`, text: st.text })),
          h('div', { class: 'rep-run-meta' },
            h('span', { text: playModeZh(r.playMode) }),
            h('span', { text: `${r.victories ?? 0}胜 ${r.defeats ?? 0}负` }),
            h('span', { text: `Day ${r.day || '?'}` }),
            h('span', { class: 'badge badge-gray', text: `${r.daysRecorded || 0} 天复盘` })),
          r.savedAt ? h('div', { class: 'muted', style: { fontSize: '11px' }, text: fmtTime(r.savedAt) }) : null));
      }
    }
    listPanel.appendChild(listBox);
    layout.appendChild(listPanel);

    // 右栏：内嵌交互式复盘书详情
    const detailPanel = h('section', { class: 'card-panel', style: { display: 'flex', flexDirection: 'column', gap: '12px' } });

    if (repState.loadingDetail) {
      detailPanel.appendChild(h('div', { class: 'loading-line', text: '正在展开复盘书详情…' }));
    } else if (!repState.report) {
      detailPanel.appendChild(h('div', { class: 'empty-state' },
        h('div', { class: 'es-icon', text: '🗂' }),
        h('h3', { text: '在左侧选择一局查看复盘书' }),
        h('p', { class: 'muted', text: '支持按天回放双方 10 格棋盘、伤害防御曲线、因果联动图，并可导出单文件离线 HTML 与 PNG 长图。' })));
    } else {
      const rep = repState.report;
      const days = Array.isArray(rep.days) ? rep.days : [];
      const dayIdx = clamp(repState.selectedDayIdx, 0, Math.max(0, days.length - 1));
      const dayRec = days[dayIdx] || null;
      const st = runStatusBadge(rep);

      // 详情头部 + 离线页 / 下载 / 导出 PNG
      detailPanel.appendChild(h('div', { class: 'panel-header compact' },
        h('div', { style: { display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' } },
          h('button', {
            type: 'button', class: 'btn btn-subtle btn-xs rep-mobile-back',
            onclick: () => { repState.mobileShowDetail = false; renderReports(); },
          }, '← 返回列表'),
          h('h2', { text: `${heroName(rep.hero)} · ${playModeZh(rep.playMode)}` }),
          h('span', { class: `badge ${st.cls}`, text: `${st.text} · ${rep.victories ?? 0}胜 ${rep.defeats ?? 0}负` }),
          rep.savedAt ? h('span', { class: 'muted', text: fmtTime(rep.savedAt) }) : null),
        h('div', { class: 'btn-row', style: { marginTop: '0' } },
          h('button', { type: 'button', class: 'btn btn-outline btn-sm', onclick: () => openOfflineHtmlTab(rep.runId) }, hasNativeBridge() ? '📄 页内预览离线页' : '📄 新标签打开离线页'),
          h('button', { type: 'button', class: 'btn btn-subtle btn-sm', onclick: () => downloadOfflineHtml(rep.runId) }, '⬇ 下载单文件离线 HTML'),
          dayRec ? h('button', {
            type: 'button', class: 'btn btn-gold btn-sm', disabled: repState.exportingPng,
            onclick: () => exportDayPng(rep, dayRec),
          }, repState.exportingPng ? '生成中…' : '🖼 导出 PNG 长图') : null)));

      if (!days.length) {
        detailPanel.appendChild(h('div', { class: 'empty-state', style: { padding: '24px 10px' } },
          h('h3', { text: '该局暂无已记录的每日战斗快照' }),
          h('p', { class: 'muted', text: '可能是旧版本对局或尚未发生首场战斗。' })));
      } else {
        // 按 Day 切换时间轴
        detailPanel.appendChild(h('div', { class: 'rep-day-strip' },
          days.map((d, idx) => {
            const rInfo = resultInfo(d.result);
            return h('button', {
              type: 'button',
              class: `rep-day-pill ${idx === dayIdx ? 'active' : ''}`,
              onclick: () => { repState.selectedDayIdx = idx; renderReports(); },
            },
              h('span', { class: 'rd-num', text: `Day ${d.day}` }),
              h('span', { class: 'rd-sub' },
                h('span', { class: `rep-res-dot ${rInfo.cls}` }),
                `${combatTypeZh(d.combatType)} · ${rInfo.label}`),
              h('span', { class: 'muted', style: { fontSize: '10px' }, text: fmtMs(d.durationMs) }));
          })));

        if (dayRec) {
          const rInfo = resultInfo(dayRec.result);
          // 战报对阵头
          detailPanel.appendChild(h('div', { class: 'rep-vs-banner' },
            h('div', { class: 'rep-side-box' },
              h('b', { text: `我方 · ${heroName(rep.hero)}` }),
              h('span', { class: 'muted', text: `血量：${fmtNum(dayRec.playerHpStart)} → ${fmtNum(dayRec.playerHpEnd)}` })),
            h('div', { class: 'rep-vs-center' },
              h('span', { class: `badge ${rInfo.badge}`, text: `Day ${dayRec.day} ${combatTypeZh(dayRec.combatType)} · ${rInfo.label}` }),
              h('span', { class: 'muted', text: `时长 ${fmtMs(dayRec.durationMs)}` })),
            h('div', { class: 'rep-side-box right' },
              h('b', { text: `${dayRec.opponentName || heroName(dayRec.opponentHero)}` }),
              h('span', { class: 'muted', text: `${heroName(dayRec.opponentHero)} · 血量：${fmtNum(dayRec.opponentHpStart)} → ${fmtNum(dayRec.opponentHpEnd)}` }))));

          // 一键分享码 & 送去竞技场操作栏
          const pSpec = dayRec.playerBoard ? normalizeBoardSpec(dayRec.playerBoard, {
            name: `我方 · ${heroName(rep.hero)} Day${dayRec.day}`,
            hero: rep.hero, day: dayRec.day, healthMax: dayRec.playerHpStart, shareCode: dayRec.shareCode,
          }) : null;
          const oSpec = dayRec.opponentBoard ? normalizeBoardSpec(dayRec.opponentBoard, {
            name: dayRec.opponentName || `${heroName(dayRec.opponentHero)} Day${dayRec.day}`,
            hero: dayRec.opponentHero, day: dayRec.day, healthMax: dayRec.opponentHpStart, shareCode: dayRec.opponentShareCode,
          }) : null;

          detailPanel.appendChild(h('div', { class: 'btn-row', style: { marginTop: '0' } },
            dayRec.shareCode ? h('button', { type: 'button', class: 'btn btn-subtle btn-sm', onclick: () => copyText(dayRec.shareCode, '我方 BZR1 分享码已复制') }, '📋 复制我方 BZR1') : null,
            dayRec.opponentShareCode ? h('button', { type: 'button', class: 'btn btn-subtle btn-sm', onclick: () => copyText(dayRec.opponentShareCode, '对手 BZR1 分享码已复制') }, '📋 复制对手 BZR1') : null,
            pSpec ? h('button', { type: 'button', class: 'btn btn-outline btn-sm', onclick: () => sendBoardToArena(pSpec, 'sideA') }, '⚔ 我方送去竞技场') : null,
            oSpec ? h('button', { type: 'button', class: 'btn btn-outline btn-sm', onclick: () => sendBoardToArena(oSpec, 'opponent') }, '⚔ 对手加入竞技场') : null,
            (pSpec && oSpec) ? h('button', { type: 'button', class: 'btn btn-gold btn-sm', onclick: () => replayDayInArena(rep, dayRec) }, '⚔ 复现此战 1v1') : null));

          // 双方 10 格暗金棋盘 + 六边形槽位特效
          const boardsGrid = h('div', { class: 'rep-boards-grid' });
          boardsGrid.appendChild(h('div', { class: 'fz-viz-card' },
            h('div', { class: 'fz-viz-head' }, h('h3', { text: '我方棋盘与技能' })),
            pSpec ? renderReadonlyBoard(pSpec) : h('div', { class: 'muted', text: '无我方棋盘数据' })));
          boardsGrid.appendChild(h('div', { class: 'fz-viz-card' },
            h('div', { class: 'fz-viz-head' }, h('h3', { text: '敌方棋盘与技能' })),
            oSpec ? renderReadonlyBoard(oSpec) : h('div', { class: 'muted', text: '无敌方棋盘数据' })));
          detailPanel.appendChild(boardsGrid);

          // 伤害/防御对比曲线
          const curves = dayRec.curves || {};
          const allSeries = [
            { key: 'pDmg', label: '我方伤害', shortLabel: '我伤', color: '#ff8e53', data: curves.playerDamage || [], fillAlpha: 'rgba(255, 142, 83, 0.12)' },
            { key: 'pDef', label: '我方防御', shortLabel: '我防', color: '#5bb8ff', data: curves.playerDefense || [] },
            { key: 'oDmg', label: '敌方伤害', shortLabel: '敌伤', color: '#f25f6d', data: curves.opponentDamage || [], dashed: true },
            { key: 'oDef', label: '敌方防御', shortLabel: '敌防', color: '#c98bff', data: curves.opponentDefense || [], dashed: true },
          ];
          const filteredSeries = repState.chartMode === 'damage'
            ? allSeries.filter((s) => s.key === 'pDmg' || s.key === 'oDmg')
            : repState.chartMode === 'defense'
              ? allSeries.filter((s) => s.key === 'pDef' || s.key === 'oDef')
              : allSeries;

          detailPanel.appendChild(renderCombatChart({
            title: `Day ${dayRec.day} 伤害 / 防御时间曲线`,
            stepMs: curves.stepMs || 500,
            series: filteredSeries,
            markers: dayRec.durationMs > 0 ? [{ ms: dayRec.durationMs, label: '结算', color: '#f4d38a' }] : [],
            modes: [
              { id: 'all', label: '全部 4 线' },
              { id: 'damage', label: '仅伤害' },
              { id: 'defense', label: '仅防御' },
            ],
            activeMode: repState.chartMode,
            onModeChange: (m) => { repState.chartMode = m; renderReports(); },
          }));

          // 单卡贡献 + 可缩放因果联动拓扑
          detailPanel.appendChild(h('div', { class: 'arena-viz-grid' },
            renderCardStats(dayRec.cardStats, { title: '本场单卡贡献统计' }),
            renderSynergyGraph(dayRec.synergyEdges, { title: '本场因果联动拓扑图' })));
        }
      }
    }

    layout.appendChild(detailPanel);
    main.appendChild(layout);
    root.appendChild(main);
  }

  BP.registerModule('reports', {
    onEnter: (opts = {}) => {
      renderReports();
      if (opts && opts.runId) {
        if (!repState.listLoaded) loadRunList(opts.runId);
        else loadReportDetail(opts.runId, true);
      } else if (!repState.listLoaded) {
        loadRunList(null);
      }
    },
    onLeave: () => {
      closeOfflineOverlay();
    },
    onAuthReady: () => {
      repState.listLoaded = false;
    },
    onReset: resetReportsState,
  });
})();
