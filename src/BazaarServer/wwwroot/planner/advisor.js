/* 大盗扎 · 📊 外屏军师模块（advisor.js — 可选双屏/外部浏览器同步视图；局内已由 PC/安卓原生 HUD 直接承载）
 * 接口严格对齐 #6 全栈冻结契约：
 *   GET  /api/advisor/state
 *   GET  /api/advisor/events         (fetch ReadableStream + X-Planner-Session，自动重连 + 轮询降级)
 *   POST /api/advisor/monster-more   ({ encounterInstanceId, targetSamples })
 *   POST /api/advisor/preview        ({ candidateInstanceId, candidateType, targetInstanceId, targetSocket, horizonSec })
 * 严格遵循 CSP（零内联脚本 / 零 onclick 属性 / 纯 DOM 构造）。
 */
(() => {
  'use strict';

  const BP = window.BazaarPlanner;
  const VIZ = window.BazaarViz;
  if (!BP || !VIZ) return;

  const {
    API_BASE, h, clear, toast, showError, heroName, tierZh, ENCH_ZH,
    apiRoot, getToken, getAuthHeaders, handleUnauthorized, switchAppModule,
  } = BP;
  const {
    fmtNum, fmtMs, fmtWinRate, resolveCardName,
    renderCombatChart, renderSynergyGraph, renderCardStats,
  } = VIZ;

  const RUN_STATE_ZH = {
    Choice: '事件三选一',
    Encounter: '商店 / 奇遇',
    Shop: '商店',
    SkillShop: '技能商店',
    LevelUp: '升级奖励',
    Enchant: '附魔祭坛',
    MonsterChoice: '野怪三选一',
    Combat: '战斗中',
    PVPCombat: 'PvP 战斗中',
    PVECombat: '野怪战斗中',
    Loot: '战利品选择',
    PostCombat: '战后结算',
  };

  const CAND_TYPE_ZH = {
    ShopItem: '商店物品',
    Item: '物品',
    Skill: '技能',
    SkillOption: '技能',
    Upgrade: '升级',
    Enchant: '附魔',
    Enchantment: '附魔',
    Event: '事件选项',
    Loot: '战利品',
    LevelUp: '升级奖励',
  };

  const STASH_CAT_ZH = {
    AssemblyLine: '装配线拆解',
    Crypto: '加密货币估值',
    Quest: '任务进度',
    Parcel: '包裹商人',
    Economy: '经济收益',
    Upgrade: '可合成升级',
    Passive: '背包被动',
  };

  const advState = {
    active: false,
    connStatus: 'idle', // idle | connecting | live | poll | reconnecting
    data: null,
    chartMode: 'overview', // overview | dmgStack | defStack
    logScale: false,
    horizonSec: 60,
    targetInstanceId: '',
    selectedCandId: null,
    selectedCandType: null,
    preview: null,
    previewLoading: false,
    monsterBusy: new Set(),
    showTopo: false,
    lastUpdatedAt: 0,
  };

  let sseAbort = null;
  let reconnectTimer = null;
  let pollTimer = null;
  let reconnectBackoffMs = 1500;
  let previewAbort = null;
  let previewDebounceTimer = null;

  function getContainer() { return document.getElementById('mod-advisor'); }

  function updateNavDot() {
    const dot = document.getElementById('navAdvisorDot');
    if (!dot) return;
    const hasRun = !!(advState.data && advState.data.hasActiveRun);
    const live = advState.connStatus === 'live' || advState.connStatus === 'poll';
    dot.classList.toggle('hidden', !live && !hasRun);
    dot.classList.toggle('pulse', advState.connStatus === 'live');
  }

  function stopConnections() {
    if (sseAbort) {
      try { sseAbort.abort(); } catch { /* ignore */ }
      sseAbort = null;
    }
    if (reconnectTimer) {
      clearTimeout(reconnectTimer);
      reconnectTimer = null;
    }
    if (pollTimer) {
      clearInterval(pollTimer);
      pollTimer = null;
    }
    if (previewDebounceTimer) {
      clearTimeout(previewDebounceTimer);
      previewDebounceTimer = null;
    }
    if (previewAbort) {
      try { previewAbort.abort(); } catch { /* ignore */ }
      previewAbort = null;
    }
    advState.connStatus = 'idle';
    updateNavDot();
  }

  function resetAdvisorState() {
    advState.active = false;
    stopConnections();
    advState.data = null;
    advState.selectedCandId = null;
    advState.selectedCandType = null;
    advState.preview = null;
    advState.previewLoading = false;
    advState.monsterBusy.clear();
    advState.targetInstanceId = '';
    advState.lastUpdatedAt = 0;
    renderAdvisor();
  }

  function startFallbackPolling() {
    if (pollTimer || !advState.active) return;
    pollTimer = setInterval(() => {
      if (!advState.active || !getToken()) return;
      fetchStateOnce(true);
    }, 3500);
  }

  function stopFallbackPolling() {
    if (pollTimer) {
      clearInterval(pollTimer);
      pollTimer = null;
    }
  }

  function applyAdvisorSnapshot(nextData) {
    if (!nextData || typeof nextData !== 'object') return;
    const prevFp = advState.data && advState.data.fingerprint;
    advState.data = nextData;
    advState.lastUpdatedAt = Date.now();

    // 校验已选目标卡是否仍在棋盘上
    const boardCards = (nextData.board && Array.isArray(nextData.board.cards)) ? nextData.board.cards : [];
    if (advState.targetInstanceId && !boardCards.some((c) => c.instanceId === advState.targetInstanceId)) {
      advState.targetInstanceId = '';
    }

    // 指纹变化时同步或清除过期候选预览
    if (advState.selectedCandId) {
      const cands = Array.isArray(nextData.candidates) ? nextData.candidates : [];
      const stillThere = cands.find((c) => c.instanceId === advState.selectedCandId);
      if (!stillThere || !nextData.hasActiveRun) {
        clearPreviewState();
      } else if (prevFp && nextData.fingerprint && prevFp !== nextData.fingerprint) {
        schedulePreview(stillThere);
      }
    }

    updateNavDot();
    renderAdvisor();
  }

  async function fetchStateOnce(silent = false) {
    if (!getToken()) return;
    try {
      const st = await apiRoot('/api/advisor/state');
      applyAdvisorSnapshot(st);
    } catch (e) {
      if (e && e.name === 'AbortError') return;
      if (!silent) showError(e, '拉取实时伴生状态失败');
    }
  }

  /** 使用 fetch() ReadableStream 携带 X-Planner-Session 订阅 GET /api/advisor/events */
  async function connectSseStream() {
    if (!advState.active || !getToken()) return;
    if (sseAbort) {
      try { sseAbort.abort(); } catch { /* ignore */ }
    }
    const controller = new AbortController();
    sseAbort = controller;
    advState.connStatus = advState.data ? 'reconnecting' : 'connecting';
    updateNavDot();
    renderAdvisor();

    try {
      const url = `${API_BASE}/api/advisor/events`;
      const resp = await fetch(url, {
        method: 'GET',
        headers: getAuthHeaders({ Accept: 'text/event-stream' }),
        cache: 'no-store',
        signal: controller.signal,
      });

      if (resp.status === 401) {
        stopConnections();
        handleUnauthorized();
        return;
      }
      if (!resp.ok || !resp.body) {
        throw new Error(`SSE 响应异常 (${resp.status})`);
      }

      reconnectBackoffMs = 1500;
      stopFallbackPolling();
      advState.connStatus = 'live';
      updateNavDot();
      renderAdvisor();

      const reader = resp.body.getReader();
      const decoder = new TextDecoder('utf-8');
      let buffer = '';

      while (advState.active && !controller.signal.aborted) {
        const { value, done } = await reader.read();
        if (done) break;
        buffer += decoder.decode(value, { stream: true });
        buffer = buffer.replace(/\r\n/g, '\n');

        let sepIdx = buffer.indexOf('\n\n');
        while (sepIdx >= 0) {
          const rawEvent = buffer.slice(0, sepIdx);
          buffer = buffer.slice(sepIdx + 2);
          handleSseFrame(rawEvent);
          sepIdx = buffer.indexOf('\n\n');
        }
      }

      if (advState.active && !controller.signal.aborted) {
        scheduleSseReconnect();
      }
    } catch (err) {
      if (controller.signal.aborted || !advState.active) return;
      scheduleSseReconnect();
    }
  }

  function handleSseFrame(rawFrame) {
    if (!rawFrame) return;
    const lines = rawFrame.split('\n');
    let eventName = 'message';
    const dataLines = [];
    for (const line of lines) {
      if (!line || line.startsWith(':')) continue; // 心跳注释行
      if (line.startsWith('event:')) {
        eventName = line.slice(6).trim();
      } else if (line.startsWith('data:')) {
        dataLines.push(line.slice(5).trimStart());
      }
    }
    if (!dataLines.length) return;
    const payloadStr = dataLines.join('\n');
    if (eventName === 'state' || eventName === 'message') {
      try {
        const parsed = JSON.parse(payloadStr);
        applyAdvisorSnapshot(parsed);
      } catch { /* 忽略非 JSON 心跳载荷 */ }
    }
  }

  function scheduleSseReconnect() {
    if (!advState.active || !getToken()) return;
    advState.connStatus = 'poll';
    updateNavDot();
    startFallbackPolling();
    renderAdvisor();

    if (reconnectTimer) clearTimeout(reconnectTimer);
    const delay = reconnectBackoffMs;
    reconnectBackoffMs = Math.min(12000, Math.round(reconnectBackoffMs * 1.7));
    reconnectTimer = setTimeout(() => {
      reconnectTimer = null;
      if (advState.active && getToken()) connectSseStream();
    }, delay);
  }

  /** 野怪追加模拟样本：50 -> 100 -> 200 -> 500（上限 500），POST /api/advisor/monster-more */
  function nextMonsterSamples(cur) {
    const n = Number(cur) || 0;
    if (n < 100) return 100;
    if (n < 200) return 200;
    return 500;
  }

  async function requestMonsterMore(monster) {
    if (!monster || !monster.encounterInstanceId) return;
    const id = monster.encounterInstanceId;
    const cur = Number(monster.samples) || 0;
    if (cur >= 500 || advState.monsterBusy.has(id)) return;
    const targetSamples = nextMonsterSamples(cur);

    advState.monsterBusy.add(id);
    renderAdvisor();
    try {
      const res = await apiRoot('/api/advisor/monster-more', {
        method: 'POST',
        json: { encounterInstanceId: id, targetSamples },
      });
      if (res && res.monster && advState.data && Array.isArray(advState.data.monsters)) {
        const idx = advState.data.monsters.findIndex((m) => m.encounterInstanceId === id);
        if (idx >= 0) advState.data.monsters[idx] = res.monster;
      } else {
        await fetchStateOnce(true);
      }
      toast(`${monster.name || '野怪'} 已追加模拟至 ${targetSamples} 场`);
    } catch (e) {
      showError(e, '追加野怪模拟失败');
    } finally {
      advState.monsterBusy.delete(id);
      renderAdvisor();
    }
  }

  function clearPreviewState() {
    if (previewDebounceTimer) {
      clearTimeout(previewDebounceTimer);
      previewDebounceTimer = null;
    }
    if (previewAbort) {
      try { previewAbort.abort(); } catch { /* ignore */ }
      previewAbort = null;
    }
    advState.selectedCandId = null;
    advState.selectedCandType = null;
    advState.preview = null;
    advState.previewLoading = false;
  }

  /** 候选点选预览：取消前次在途请求 + 防抖，调 POST /api/advisor/preview */
  function toggleCandidatePreview(cand) {
    if (!cand || !cand.instanceId) return;
    if (advState.selectedCandId === cand.instanceId) {
      clearPreviewState();
      renderAdvisor();
      return;
    }
    schedulePreview(cand);
  }

  function schedulePreview(cand) {
    if (!cand || !cand.instanceId) return;
    if (previewDebounceTimer) clearTimeout(previewDebounceTimer);
    if (previewAbort) {
      try { previewAbort.abort(); } catch { /* ignore */ }
      previewAbort = null;
    }

    advState.selectedCandId = cand.instanceId;
    advState.selectedCandType = cand.candidateType || '';
    advState.previewLoading = true;
    renderAdvisor();

    previewDebounceTimer = setTimeout(() => {
      previewDebounceTimer = null;
      executePreviewRequest(cand);
    }, 110);
  }

  async function executePreviewRequest(cand) {
    const controller = new AbortController();
    previewAbort = controller;
    try {
      const payload = {
        candidateInstanceId: cand.instanceId,
        candidateType: cand.candidateType || '',
        targetInstanceId: advState.targetInstanceId || null,
        targetSocket: null,
        horizonSec: advState.horizonSec || 60,
      };
      const res = await apiRoot('/api/advisor/preview', {
        method: 'POST',
        json: payload,
        signal: controller.signal,
      });
      if (controller.signal.aborted || advState.selectedCandId !== cand.instanceId) return;
      advState.preview = res;
      advState.previewLoading = false;
      renderAdvisor();
    } catch (e) {
      if (e && e.name === 'AbortError') return;
      if (advState.selectedCandId === cand.instanceId) {
        advState.previewLoading = false;
        showError(e, '候选收益预览失败');
        renderAdvisor();
      }
    } finally {
      if (previewAbort === controller) previewAbort = null;
    }
  }

  function formatSigned(val, suffix = '') {
    const n = Number(val);
    if (!Number.isFinite(n) || Math.abs(n) < 0.001) return `±0${suffix}`;
    const sign = n > 0 ? '+' : '-';
    return `${sign}${fmtNum(Math.abs(n))}${suffix}`;
  }

  function formatKillDelta(deltaMs, baseMs, prevMs) {
    const d = Number(deltaMs);
    if (Number.isFinite(d) && Math.abs(d) >= 50) {
      const sec = (Math.abs(d) / 1000).toFixed(1);
      return {
        text: `${d < 0 ? '-' : '+'}${sec}s`,
        cls: d < 0 ? 'delta-pos' : 'delta-neg', // 斩杀时间变短是正向提升！
      };
    }
    const b = Number(baseMs) || 0;
    const p = Number(prevMs) || 0;
    if (b <= 0 && p > 0) return { text: `→ ${fmtMs(p)}`, cls: 'delta-pos' };
    if (b > 0 && p <= 0) return { text: '→ 未斩杀', cls: 'delta-neg' };
    return { text: '±0s', cls: 'delta-zero' };
  }

  function renderConnectionPill() {
    const map = {
      live: { cls: 'live', text: '实时推送中 (SSE)' },
      poll: { cls: 'poll', text: '轮询伴生中 (重连中)' },
      connecting: { cls: 'poll', text: '连接伴生流…' },
      reconnecting: { cls: 'reconnecting', text: '断线重连中…' },
      idle: { cls: '', text: '未连接' },
    };
    const info = map[advState.connStatus] || map.idle;
    return h('span', { class: `adv-conn-pill ${info.cls}` },
      h('span', { class: 'dot' }),
      info.text);
  }

  function renderAdvisor() {
    const root = getContainer();
    if (!root) return;
    clear(root);

    const main = h('div', { class: 'fusion-main' });
    const d = advState.data;

    // 顶栏状态条
    const statusLeft = h('div', { class: 'adv-run-pills' }, renderConnectionPill());
    if (d && d.hasActiveRun) {
      statusLeft.appendChild(h('b', { text: heroName(d.hero) }));
      statusLeft.appendChild(h('span', { class: 'badge badge-blue', text: `Day ${d.day ?? '?'} · Hour ${d.hour ?? '?'}` }));
      statusLeft.appendChild(h('span', { class: 'badge badge-gray', text: RUN_STATE_ZH[d.runState] || d.runState || '进行中' }));
      statusLeft.appendChild(h('span', { class: 'muted', text: `❤ ${fmtNum(d.playerHealth)}` }));
      if (d.targetDummyHealth > 0) {
        statusLeft.appendChild(h('span', { class: 'muted', text: `🎯 木桩 ${fmtNum(d.targetDummyHealth)}` }));
      }
    }

    main.appendChild(h('div', { class: 'adv-status-bar' },
      statusLeft,
      h('div', { class: 'fusion-head-actions' },
        h('button', {
          type: 'button', class: 'btn btn-subtle btn-xs',
          onclick: () => fetchStateOnce(false),
        }, '↻ 立即刷新'),
        advState.connStatus !== 'live' ? h('button', {
          type: 'button', class: 'btn btn-outline btn-xs',
          onclick: () => connectSseStream(),
        }, '⚡ 重连推送') : null)));

    // 首次加载或无活跃对局
    if (!d) {
      main.appendChild(h('div', { class: 'card-panel' },
        h('div', { class: 'empty-state' },
          h('div', { class: 'es-icon', text: '📡' }),
          h('h3', { text: '正在连接外屏军师…' }),
          h('p', { class: 'muted', text: '局内野怪胜率、背包摘要与曲线已由游戏原生 HUD 直接绘制；此页仅供外部浏览器双屏参考。' }))));
      root.appendChild(main);
      return;
    }

    if (!d.hasActiveRun) {
      main.appendChild(h('div', { class: 'card-panel' },
        h('div', { class: 'empty-state' },
          h('div', { class: 'es-icon', text: '⚓' }),
          h('h3', { text: '当前没有进行中的对局' }),
          h('p', { class: 'muted', text: '局内推荐直接使用游戏原生军师 HUD（PC/安卓均已支持自由拖拽）；此处仅作外部浏览器可选双屏视图。' }),
          h('div', { class: 'btn-row' },
            h('button', { type: 'button', class: 'btn btn-gold btn-sm', onclick: () => fetchStateOnce(false) }, '↻ 重新检测对局'),
            h('button', { type: 'button', class: 'btn btn-outline btn-sm', onclick: () => switchAppModule('arena') }, '⚔ 去竞技场测阵容'),
            h('button', { type: 'button', class: 'btn btn-subtle btn-sm', onclick: () => switchAppModule('reports') }, '📖 看历史复盘书')))));
      root.appendChild(main);
      return;
    }

    // ── ① 野怪三选一胜率卡片（出现野怪候选时置顶） ──
    const monsters = Array.isArray(d.monsters) ? d.monsters : [];
    if (monsters.length) {
      const mSec = h('section', { class: 'card-panel' },
        h('div', { class: 'panel-header compact' },
          h('h2', { text: '👹 野怪三选一胜率预判' }),
          h('span', { class: 'muted', text: '基于当前实时棋盘仿真；点击 + 可追加模拟至 500 场' })));

      const mGrid = h('div', { class: 'adv-monsters-grid' });
      for (const m of monsters) {
        const wrNum = Number(m.winRate);
        const pct = Number.isFinite(wrNum) ? (wrNum <= 1 ? wrNum * 100 : wrNum) : 0;
        const wrCls = pct >= 70 ? 'wr-high' : pct >= 45 ? 'wr-mid' : 'wr-low';
        const samples = Number(m.samples) || 0;
        const busy = advState.monsterBusy.has(m.encounterInstanceId);
        const recStr = `${m.wins ?? 0}:${m.losses ?? 0}${m.draws ? `:${m.draws}` : ''}`;
        const nextN = nextMonsterSamples(samples);

        const questPreviews = Array.isArray(m.questPreviews) ? m.questPreviews : [];
        const questBox = questPreviews.length
          ? h('div', { style: { marginTop: '6px', display: 'flex', flexDirection: 'column', gap: '3px' } },
            ...questPreviews.map(q => {
              const rate = Math.round(Number(q.completionRatePct) || 0);
              const mark = q.likelyCompletes ? '⭐ ' : '• ';
              const txt = `${mark}${q.cardName || '任务卡'}：${rate}% 完成（预计 ${q.projectedValue ?? 0}/${q.targetValue ?? 0}）`;
              return h('div', {
                style: {
                  fontSize: '11px',
                  color: q.likelyCompletes ? '#fde68a' : '#cbd5e1',
                  fontWeight: q.likelyCompletes ? '700' : '400',
                },
                text: txt,
              });
            }))
          : null;

        mGrid.appendChild(h('div', { class: `adv-monster-card ${wrCls}` },
          h('div', { class: 'adv-monster-head' },
            h('span', { class: 'adv-monster-name', text: m.name || '未知野怪' }),
            m.frozen ? h('span', { class: 'badge badge-blue', text: '❄ 已冻结' }) : null),
          h('div', { class: 'adv-monster-wr', text: fmtWinRate(m.winRate) }),
          h('div', { class: 'adv-monster-record', text: `${fmtWinRate(m.winRate)} (${recStr})` }),
          h('div', { class: 'muted', style: { fontSize: '11.5px' }, text: `均时 ${fmtMs(m.avgDurationMs)} · 残血 ${fmtNum(m.avgPlayerHpRemaining)}` }),
          questBox,
          h('div', { class: 'adv-monster-foot' },
            h('span', { text: `${samples} 场样本` }),
            samples >= 500
              ? h('span', { class: 'badge badge-gray', text: '已满 500' })
              : h('button', {
                type: 'button',
                class: 'btn btn-outline btn-xs',
                disabled: busy,
                title: `追加模拟至 ${nextN} 场以降低波动`,
                onclick: () => requestMonsterMore(m),
              }, busy ? '计算中…' : `+ 至 ${nextN} 场`))));
      }
      mSec.appendChild(mGrid);
      main.appendChild(mSec);
    }

    // ── 主双栏：左列（曲线 + 候选预览） / 右列（背包摘要 + 单卡统计） ──
    const bodyGrid = h('div', { class: 'adv-body-grid' });
    const leftCol = h('div', { class: 'adv-col' });
    const rightCol = h('div', { class: 'adv-col' });

    const board = d.board || {};
    const ctrl = board.control || {};
    const pv = advState.preview;

    // 指标摘要与控制条
    const metricStrip = h('div', { class: 'adv-metric-strip' },
      h('span', { class: 'adv-metric-item' }, '总伤害', h('b', { style: { color: '#ff8e53' }, text: fmtNum(board.totalDamage) })),
      h('span', { class: 'adv-metric-item' }, '总防御', h('b', { style: { color: '#5bb8ff' }, text: fmtNum(board.totalDefense) })),
      h('span', { class: 'adv-metric-item' }, '预计斩杀', h('b', { text: board.killTimeMs > 0 ? fmtMs(board.killTimeMs) : '60s 未斩杀' })),
      h('span', { class: 'adv-metric-item' }, '样本', h('b', { text: String(board.samples || 1) })),
      (ctrl.slowCount > 0 || ctrl.slowMs > 0) ? h('span', { class: 'badge badge-yellow', text: `减速 ${ctrl.slowCount || 0}次 (${fmtMs(ctrl.slowMs)})` }) : null,
      (ctrl.freezeCount > 0 || ctrl.freezeMs > 0) ? h('span', { class: 'badge badge-blue', text: `冻结 ${ctrl.freezeCount || 0}次 (${fmtMs(ctrl.freezeMs)})` }) : null,
      ctrl.flyingChangeCount > 0 ? h('span', { class: 'badge badge-gray', text: `飞行 ${ctrl.flyingChangeCount}次` }) : null,
      ctrl.destroyCount > 0 ? h('span', { class: 'badge badge-red', text: `摧毁 ${ctrl.destroyCount}次` }) : null);
    leftCol.appendChild(metricStrip);

    // 紫红候选预览差值横幅
    if (advState.previewLoading && advState.selectedCandId) {
      leftCol.appendChild(h('div', { class: 'fz-delta-banner' },
        h('span', { text: '🔮 正在仿真该候选带来的 0–60s 收益差值…' }),
        h('button', { type: 'button', class: 'btn btn-subtle btn-xs', onclick: () => { clearPreviewState(); renderAdvisor(); } }, '取消')));
    } else if (pv && advState.selectedCandId) {
      const dmgNum = Number(pv.deltaDamage) || 0;
      const defNum = Number(pv.deltaDefense) || 0;
      const killInfo = formatKillDelta(pv.deltaKillTimeMs, pv.baselineKillTimeMs, pv.previewKillTimeMs);
      leftCol.appendChild(h('div', { class: 'fz-delta-banner' },
        h('div', null,
          h('div', null, h('b', { text: `🔮 预览：${pv.candidateName || '候选'}` }), pv.summary ? ` · ${pv.summary}` : ''),
          h('div', { class: 'fz-delta-nums', style: { marginTop: '3px' } },
            h('span', { class: dmgNum > 0 ? 'delta-pos' : dmgNum < 0 ? 'delta-neg' : 'delta-zero', text: `伤害 ${formatSigned(dmgNum)}` }),
            h('span', { style: { opacity: '0.45' }, text: '|' }),
            h('span', { class: defNum > 0 ? 'delta-pos' : defNum < 0 ? 'delta-neg' : 'delta-zero', text: `防御 ${formatSigned(defNum)}` }),
            h('span', { style: { opacity: '0.45' }, text: '|' }),
            h('span', { class: killInfo.cls, text: `斩杀 ${killInfo.text}` }))),
        h('button', { type: 'button', class: 'btn btn-subtle btn-xs', onclick: () => { clearPreviewState(); renderAdvisor(); } }, '✕ 清除预览')));
    }

    // ── ③ 0–60s 实时伤害/防御曲线（支持总览 / 伤害堆叠构成 / 防御堆叠构成 + 紫红预览曲线） ──
    let chartSeries = [];
    let isStacked = false;
    if (advState.chartMode === 'dmgStack') {
      isStacked = true;
      chartSeries = [
        { key: 'direct', label: '直接伤害', shortLabel: '直伤', color: '#ff8e53', fill: 'rgba(255, 142, 83, 0.36)', data: board.directDamageCurve || [] },
        { key: 'burn', label: '灼烧伤害', shortLabel: '灼烧', color: '#ff5252', fill: 'rgba(255, 82, 82, 0.36)', data: board.burnDamageCurve || [] },
        { key: 'poison', label: '剧毒伤害', shortLabel: '剧毒', color: '#a29bfe', fill: 'rgba(162, 155, 254, 0.36)', data: board.poisonDamageCurve || [] },
      ];
      if (pv && Array.isArray(pv.previewTotalDamageCurve) && pv.previewTotalDamageCurve.length) {
        chartSeries.push({
          key: 'pvDmg', label: '预览总伤害', shortLabel: '预览伤', color: '#e056fd',
          data: pv.previewTotalDamageCurve, overlay: true, glow: true, width: 2.8,
        });
      }
    } else if (advState.chartMode === 'defStack') {
      isStacked = true;
      chartSeries = [
        { key: 'shield', label: '护盾', shortLabel: '护盾', color: '#5bb8ff', fill: 'rgba(91, 184, 255, 0.36)', data: board.shieldCurve || [] },
        { key: 'hpMax', label: '生命上限', shortLabel: '上限', color: '#6fd6ea', fill: 'rgba(111, 214, 234, 0.32)', data: board.healthMaxGainCurve || [] },
        { key: 'heal', label: '有效治疗', shortLabel: '治疗', color: '#38d399', fill: 'rgba(56, 211, 153, 0.32)', data: board.effectiveHealCurve || [] },
        { key: 'regen', label: '有效再生', shortLabel: '再生', color: '#7bed9f', fill: 'rgba(123, 237, 159, 0.28)', data: board.effectiveRegenCurve || [] },
        { key: 'ls', label: '有效吸血', shortLabel: '吸血', color: '#ff7eb3', fill: 'rgba(255, 126, 179, 0.28)', data: board.effectiveLifestealCurve || [] },
      ];
      if (pv && Array.isArray(pv.previewTotalDefenseCurve) && pv.previewTotalDefenseCurve.length) {
        chartSeries.push({
          key: 'pvDef', label: '预览总防御', shortLabel: '预览防', color: '#e056fd',
          data: pv.previewTotalDefenseCurve, overlay: true, glow: true, width: 2.8,
        });
      }
    } else {
      chartSeries = [
        { key: 'totDmg', label: '当前伤害', shortLabel: '伤害', color: '#ff8e53', data: board.totalDamageCurve || [], fillAlpha: 'rgba(255, 142, 83, 0.13)' },
        { key: 'totDef', label: '当前防御', shortLabel: '防御', color: '#5bb8ff', data: board.totalDefenseCurve || [] },
      ];
      if (pv && Array.isArray(pv.previewTotalDamageCurve) && pv.previewTotalDamageCurve.length) {
        chartSeries.push({
          key: 'pvDmg', label: '预览伤害', shortLabel: '预览伤', color: '#e056fd',
          data: pv.previewTotalDamageCurve, glow: true, width: 2.7,
        });
      }
      if (pv && Array.isArray(pv.previewTotalDefenseCurve) && pv.previewTotalDefenseCurve.length) {
        chartSeries.push({
          key: 'pvDef', label: '预览防御', shortLabel: '预览防', color: '#f3a6ff',
          data: pv.previewTotalDefenseCurve, dashed: true, width: 2.1,
        });
      }
    }

    const markers = [];
    if (board.killTimeMs > 0) markers.push({ ms: board.killTimeMs, label: '当前斩杀', color: '#f4d38a', offsetY: 2 });
    if (pv && pv.previewKillTimeMs > 0) markers.push({ ms: pv.previewKillTimeMs, label: '预览斩杀', color: '#e056fd', offsetY: 16 });

    leftCol.appendChild(renderCombatChart({
      title: '0–60s 实时伤害 / 防御推演曲线',
      stepMs: board.stepMs || 500,
      series: chartSeries,
      stacked: isStacked,
      markers,
      tall: true,
      initialLog: advState.logScale,
      onLogChange: (v) => { advState.logScale = !!v; },
      modes: [
        { id: 'overview', label: '总览' },
        { id: 'dmgStack', label: '伤害构成' },
        { id: 'defStack', label: '防御构成' },
      ],
      activeMode: advState.chartMode,
      onModeChange: (m) => { advState.chartMode = m; renderAdvisor(); },
    }));

    // ── ④ 商店 / 技能 / 升级 / 附魔 / 事件候选点选预览 ──
    const candidates = Array.isArray(d.candidates) ? d.candidates : [];
    const candSec = h('section', { class: 'card-panel' },
      h('div', { class: 'panel-header compact' },
        h('h2', null, '✨ 候选点选收益预览 ', h('span', { class: 'count-tag', text: String(candidates.length) })),
        h('span', { class: 'muted', text: '点选任意商店/技能/升级/附魔/事件候选，在上方叠加紫红预览曲线' })));

    const boardItems = (Array.isArray(board.cards) ? board.cards : []).filter((c) => c && !c.isSkill && c.instanceId);
    if (candidates.length && boardItems.length) {
      const targetSel = h('select', { 'aria-label': '预览作用目标卡牌' },
        h('option', { value: '', selected: !advState.targetInstanceId }, '自动选最优目标 / 空位'),
        boardItems.map((c) => h('option', { value: c.instanceId, selected: advState.targetInstanceId === c.instanceId }, resolveCardName(c))));
      targetSel.addEventListener('change', () => {
        advState.targetInstanceId = targetSel.value;
        const activeCand = candidates.find((c) => c.instanceId === advState.selectedCandId);
        if (activeCand) schedulePreview(activeCand);
      });
      candSec.appendChild(h('div', { class: 'adv-target-bar' },
        h('span', { text: '附魔 / 替换目标：' }),
        targetSel));
    }

    if (!candidates.length) {
      candSec.appendChild(h('div', { class: 'loading-line', text: '当前场景暂无可点选的商店 / 技能 / 附魔 / 升级候选。' }));
    } else {
      const candGrid = h('div', { class: 'adv-cand-grid' });
      for (const c of candidates) {
        const selected = advState.selectedCandId === c.instanceId;
        const typeLabel = CAND_TYPE_ZH[c.candidateType] || c.candidateType || '候选';
        const enchLabel = c.enchantment ? (ENCH_ZH[c.enchantment] || c.enchantment) : '';
        candGrid.appendChild(h('button', {
          type: 'button',
          class: `adv-cand-card tier-${c.tier || 'Bronze'} ${selected ? 'selected' : ''} ${selected && advState.previewLoading ? 'loading' : ''}`,
          onclick: () => toggleCandidatePreview(c),
        },
          h('div', { class: 'adv-cand-top' },
            h('span', { class: 'badge badge-gray', text: typeLabel }),
            c.price !== undefined && c.price !== null && Number(c.price) > 0
              ? h('span', { class: 'adv-cand-price', text: `🪙${c.price}` })
              : null),
          h('div', { class: 'adv-cand-name', text: c.name || resolveCardName(c) }),
          h('div', { class: 'adv-cand-meta' },
            c.tier ? h('span', { class: 'tier-text', text: tierZh(c.tier) }) : null,
            enchLabel ? h('span', { style: { color: 'var(--blue)' }, text: `✦${enchLabel}` }) : null,
            selected ? h('span', { style: { color: '#e056fd', fontWeight: '700' }, text: advState.previewLoading ? '计算中…' : '预览中' }) : null)));
      }
      candSec.appendChild(candGrid);
    }
    leftCol.appendChild(candSec);

    // ── ② 背包关闭实时摘要（右栏置顶） ──
    const stash = d.stashDigest || {};
    const stashItems = Array.isArray(stash.items) ? stash.items.slice() : [];
    stashItems.sort((a, b) => Number(!!b.highlight) - Number(!!a.highlight));

    const stashSec = h('section', { class: 'card-panel' },
      h('div', { class: 'panel-header compact' },
        h('h2', null, '🎒 背包关闭实时摘要 ', h('span', { class: 'count-tag', text: `${stash.stashCount ?? stashItems.length} 件` })),
        h('span', { class: 'muted', text: '装配线拆解 / 加密货币估值 / 任务进度 / 包裹商人' })));

    if (!stashItems.length) {
      stashSec.appendChild(h('div', { class: 'loading-line', text: '当前背包无特殊经济 / 任务 / 拆解提醒。' }));
    } else {
      const sList = h('div', { class: 'adv-stash-list' });
      for (const it of stashItems) {
        const catZh = STASH_CAT_ZH[it.category] || it.category || '';
        sList.appendChild(h('div', { class: `adv-stash-item ${it.highlight ? 'highlight' : ''}` },
          h('div', { class: 'adv-stash-main' },
            h('div', { class: 'adv-stash-title' },
              it.highlight ? h('span', { class: 'badge badge-yellow', text: '★ 重点' }) : null,
              catZh ? h('span', { class: 'badge badge-blue', text: catZh }) : null,
              h('span', { text: it.name || '背包物品' })),
            it.detail ? h('div', { class: 'adv-stash-detail', text: it.detail }) : null),
          it.badge ? h('span', { class: `badge ${it.highlight ? 'badge-green' : 'badge-gray'}`, text: it.badge }) : null));
      }
      stashSec.appendChild(sList);
    }
    rightCol.appendChild(stashSec);

    // ── ⑤ 当前棋盘单卡贡献 & 折叠式因果拓扑 ──
    rightCol.appendChild(renderCardStats(board.cards, { title: '当前棋盘单卡贡献' }));

    const edges = Array.isArray(board.synergyEdges) ? board.synergyEdges : [];
    if (edges.length) {
      if (advState.showTopo) {
        const topoCard = renderSynergyGraph(edges, { title: '当前棋盘因果联动拓扑' });
        topoCard.appendChild(h('div', { class: 'btn-row', style: { marginTop: '0', justifyContent: 'flex-end' } },
          h('button', { type: 'button', class: 'btn btn-subtle btn-xs', onclick: () => { advState.showTopo = false; renderAdvisor(); } }, '收起拓扑图')));
        rightCol.appendChild(topoCard);
      } else {
        rightCol.appendChild(h('div', { class: 'card-panel', style: { display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: '10px' } },
          h('span', { class: 'muted', text: `当前检测到 ${edges.length} 条卡牌因果联动` }),
          h('button', { type: 'button', class: 'btn btn-outline btn-xs', onclick: () => { advState.showTopo = true; renderAdvisor(); } }, '展开因果拓扑图')));
      }
    }

    bodyGrid.appendChild(leftCol);
    bodyGrid.appendChild(rightCol);
    main.appendChild(bodyGrid);
    root.appendChild(main);
  }

  // 手机切去游戏再切回浏览器前台时立即刷新并恢复断线 SSE
  document.addEventListener('visibilitychange', () => {
    if (document.visibilityState === 'visible' && advState.active && getToken()) {
      fetchStateOnce(true);
      if (advState.connStatus !== 'live') connectSseStream();
    }
  });

  BP.registerModule('advisor', {
    onEnter: () => {
      advState.active = true;
      renderAdvisor();
      fetchStateOnce(true);
      connectSseStream();
    },
    onLeave: () => {
      advState.active = false;
      stopConnections();
    },
    onAuthReady: () => {
      // 若用户通过 #tab=advisor 直达，onEnter 会立刻建连
    },
    onReset: resetAdvisorState,
  });
})();
