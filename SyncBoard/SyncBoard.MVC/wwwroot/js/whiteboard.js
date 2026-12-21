/*
 * SyncBoard whiteboard (HTML5 canvas).
 *
 * Two kinds of traffic, both through the local agent:
 *   TCP  (reliable, ordered)  committed drawing operations (strokes, shapes, text, clear, undo, redo)
 *   UDP  (fast, lossy)        live cursors + in-progress stroke previews
 * A preview that gets lost never loses drawing data: the finished stroke is always sent as a committed TCP operation.
 *
 * Rendering = committed operations ordered by the server's room sequence number, followed by our own not-yet-acknowledged
 * operations (optimistic drawing). Once the server acknowledges an operation it takes its place in sequence order, so
 * every client converges to the same picture.
 */
(() => {
  'use strict';

  const cfg = document.getElementById('board-config').dataset;
  const $ = (id) => document.getElementById(id);
  const W = 1600, H = 900;

  const base = $('board'), overlay = $('overlay');
  const bctx = base.getContext('2d'), octx = overlay.getContext('2d');
  const wrap = $('canvas-wrap'), cursorsLayer = $('cursors'), textInput = $('text-input');

  // ------------------------------------------------------------------ helpers
  const uuid = () => (crypto.randomUUID ? crypto.randomUUID()
    : 'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g, (c) => { const r = (Math.random() * 16) | 0; return (c === 'x' ? r : (r & 3) | 8).toString(16); }));
  const r1 = (n) => Math.round(n * 10) / 10;
  const colorFor = (id) => { let h = 0; for (const ch of id) h = (h * 31 + ch.charCodeAt(0)) % 360; return `hsl(${h} 65% 42%)`; };
  const DRAWABLE = new Set(['DrawStroke', 'DrawLine', 'DrawRectangle', 'DrawCircle', 'AddText']);
  let toastTimer;
  function toast(text) {
    document.querySelectorAll('.toast').forEach((t) => t.remove());
    const t = document.createElement('div'); t.className = 'toast'; t.textContent = text; document.body.appendChild(t);
    clearTimeout(toastTimer); toastTimer = setTimeout(() => t.remove(), 3000);
  }

  // ------------------------------------------------------------------ state
  let me = null;                         // AuthOk payload of the current TCP session
  let lastSeq = 0;
  const committed = new Map();           // sequence -> { seq, userId, type, payload, active, messageId }
  const pending = new Map();             // messageId -> { type, payload }   (own ops not acknowledged yet)
  const members = new Map();             // userId -> { userId, displayName, role, online }
  const remoteCursors = new Map();       // userId -> { el, x, y, seen, lastSeq }
  const remotePreviews = new Map();      // strokeId -> { userId, tool, color, lineWidth, points, updated }
  const udpSeen = new Map();             // `${userId}:${type}` -> last sequence (drop stale/out-of-order datagrams)
  const states = { agent: 'off', tcp: 'off', udp: 'off' };
  let dirtyBase = true, dirtyOverlay = true;

  const myId = cfg.userId;
  $('room-name').textContent = cfg.roomName;
  $('room-id').textContent = cfg.roomCode;
  members.set(myId, { userId: myId, displayName: cfg.displayName, role: cfg.role, online: true });

  // ------------------------------------------------------------------ drawing primitives
  function drawOp(ctx, type, p, alpha = 1) {
    ctx.save();
    ctx.globalAlpha = alpha;
    ctx.lineCap = 'round'; ctx.lineJoin = 'round';
    ctx.strokeStyle = p.color; ctx.fillStyle = p.color; ctx.lineWidth = p.lineWidth;
    switch (type) {
      case 'DrawStroke': {
        const pts = p.points;
        ctx.beginPath();
        if (pts.length === 2) { ctx.arc(pts[0], pts[1], Math.max(0.5, p.lineWidth / 2), 0, Math.PI * 2); ctx.fill(); break; }
        ctx.moveTo(pts[0], pts[1]);
        for (let i = 2; i < pts.length; i += 2) ctx.lineTo(pts[i], pts[i + 1]);
        ctx.stroke();
        break;
      }
      case 'DrawLine':
        ctx.beginPath(); ctx.moveTo(p.startX, p.startY); ctx.lineTo(p.endX, p.endY); ctx.stroke();
        break;
      case 'DrawRectangle':
        if (p.fillColor) { ctx.fillStyle = p.fillColor; ctx.fillRect(Math.min(p.startX, p.endX), Math.min(p.startY, p.endY), Math.abs(p.endX - p.startX), Math.abs(p.endY - p.startY)); }
        ctx.strokeRect(Math.min(p.startX, p.endX), Math.min(p.startY, p.endY), Math.abs(p.endX - p.startX), Math.abs(p.endY - p.startY));
        break;
      case 'DrawCircle': {                                    // centre = start point, radius = distance to end point
        const r = Math.hypot(p.endX - p.startX, p.endY - p.startY);
        ctx.beginPath(); ctx.arc(p.startX, p.startY, r, 0, Math.PI * 2);
        if (p.fillColor) { ctx.fillStyle = p.fillColor; ctx.fill(); }
        ctx.stroke();
        break;
      }
      case 'AddText':
        ctx.font = `${p.fontSize}px system-ui, sans-serif`; ctx.textBaseline = 'top';
        ctx.fillText(p.text, p.x, p.y);
        break;
    }
    ctx.restore();
  }

  function renderBase() {
    bctx.fillStyle = '#ffffff'; bctx.fillRect(0, 0, W, H);
    const ordered = [...committed.values()].sort((a, b) => a.seq - b.seq);
    for (const op of ordered) if (op.active) drawOp(bctx, op.type, op.payload);
    for (const op of pending.values()) drawOp(bctx, op.type, op.payload);          // optimistic local ops on top
  }

  const local = { active: false, tool: 'pen', points: [], x0: 0, y0: 0, x1: 0, y1: 0, strokeId: '', unsent: [], lastSent: 0 };

  function renderOverlay() {
    octx.clearRect(0, 0, W, H);
    const now = performance.now();
    for (const [id, pv] of remotePreviews) {                                       // other users' in-progress strokes (UDP)
      if (now - pv.updated > 3000) { remotePreviews.delete(id); continue; }
      drawPreview(octx, pv, 0.75);
    }
    if (local.active) drawPreview(octx, { tool: local.tool, points: shapePoints(), color: currentColor(), lineWidth: currentWidth() }, 1);
  }

  function shapePoints() {
    return ['pen', 'eraser'].includes(local.tool) ? local.points : [local.x0, local.y0, local.x1, local.y1];
  }

  function drawPreview(ctx, pv, alpha) {
    const p = pv.points; if (!p || p.length < 2) return;
    const color = pv.tool === 'eraser' ? '#ffffff' : pv.color;
    const lw = pv.tool === 'eraser' ? pv.lineWidth * 3 : pv.lineWidth;
    if (pv.tool === 'pen' || pv.tool === 'eraser') drawOp(ctx, 'DrawStroke', { points: p, color, lineWidth: lw }, alpha);
    else if (p.length >= 4) {
      const t = { line: 'DrawLine', rectangle: 'DrawRectangle', circle: 'DrawCircle' }[pv.tool];
      drawOp(ctx, t, { startX: p[0], startY: p[1], endX: p[2], endY: p[3], color, lineWidth: lw }, alpha);
    }
  }

  (function loop() {
    if (dirtyBase) { dirtyBase = false; renderBase(); }
    if (dirtyOverlay || local.active || remotePreviews.size) { dirtyOverlay = false; renderOverlay(); }
    requestAnimationFrame(loop);
  })();

  // ------------------------------------------------------------------ committed operations (TCP)
  function applyCommitted(env) {
    const t = env.messageType;
    if (DRAWABLE.has(t)) {
      committed.set(env.sequence, { seq: env.sequence, userId: env.senderId, type: t, payload: env.payload, active: true, messageId: env.messageId });
      pending.delete(env.messageId);
      dropPreviewsOf(env.senderId);
    } else if (t === 'Undo' || t === 'Redo') {
      const eff = env.payload;                                                      // { targetSequence, kind, affected }
      const active = t === 'Undo' ? eff.kind === 'Clear' : eff.kind === 'Draw';
      for (const s of eff.affected) { const o = committed.get(s); if (o) o.active = active; }
    } else if (t === 'ClearBoard') {
      for (const s of env.payload.affected) { const o = committed.get(s); if (o) o.active = false; }
    }
    lastSeq = Math.max(lastSeq, env.sequence || 0);
    dirtyBase = true; dirtyOverlay = true; updateStatusText();
  }

  function handleAck(env) {
    const info = env.payload || {};                                                 // { operationType, effect }
    const t = info.operationType;
    if (DRAWABLE.has(t)) {
      const p = pending.get(env.messageId);
      if (p) {
        committed.set(env.sequence, { seq: env.sequence, userId: myId, type: p.type, payload: p.payload, active: true, messageId: env.messageId });
        pending.delete(env.messageId);
      }
      lastSeq = Math.max(lastSeq, env.sequence || 0);
      dirtyBase = true; updateStatusText();
    } else if (info.effect) {
      applyCommitted({ messageType: t, sequence: env.sequence, payload: info.effect, senderId: myId, messageId: env.messageId });
    }
  }

  function handleState(payload) {
    if (payload.chunkIndex === 0) committed.clear();
    for (const o of payload.ops) {
      committed.set(o.sequence, { seq: o.sequence, userId: o.userId, type: o.type, payload: o.payload, active: o.active, messageId: o.messageId });
      if (o.messageId) pending.delete(o.messageId);                                 // already stored by the server
    }
    if (payload.isLast) { lastSeq = payload.lastSequence; dirtyBase = true; updateStatusText(); }
  }

  function sendOp(messageType, payload) {
    const messageId = uuid();
    if (DRAWABLE.has(messageType)) { pending.set(messageId, { type: messageType, payload }); dirtyBase = true; }
    bridge.send({ type: 'op', messageType, messageId, payload: payload || {} });   // if it cannot be sent now it stays pending and is resent after reconnect
    updateStatusText();
  }

  function resendPending() {
    for (const [messageId, op] of pending) bridge.send({ type: 'op', messageType: op.type, messageId, payload: op.payload });
  }

  // ------------------------------------------------------------------ members / presence
  function renderUsers() {
    const box = $('users'); box.replaceChildren();
    const list = [...members.values()].sort((a, b) => (b.online - a.online) || a.displayName.localeCompare(b.displayName));
    for (const m of list) {
      const chip = document.createElement('span'); chip.className = 'user-chip' + (m.online ? '' : ' offline');
      const av = document.createElement('span'); av.className = 'avatar'; av.style.background = colorFor(m.userId);
      av.textContent = (m.displayName[0] || '?').toUpperCase();
      const name = document.createElement('span'); name.textContent = m.displayName + (m.userId === myId ? ' (you)' : '') + (m.role === 'Owner' ? ' ★' : '');
      chip.append(av, name); box.appendChild(chip);
    }
    updateStatusText();
  }

  function setMembers(list) {
    members.clear();
    for (const m of list) members.set(m.userId, { userId: m.userId, displayName: m.displayName, role: m.role, online: m.online });
    renderUsers();
  }

  function removeCursor(userId) { const c = remoteCursors.get(userId); if (c) { c.el.remove(); remoteCursors.delete(userId); } }
  function dropPreviewsOf(userId) { for (const [id, pv] of remotePreviews) if (pv.userId === userId) remotePreviews.delete(id); }

  // ------------------------------------------------------------------ TCP / UDP / agent events
  function onTcp(env) {
    switch (env.messageType) {
      case 'AuthOk':
        me = env.payload;
        setMembers(me.members);
        setPill('tcp', 'ok');
        resendPending();
        break;
      case 'AuthFail': {
        setPill('tcp', 'bad');
        $('st-text').textContent = 'Session rejected - reloading…';
        const last = Number(sessionStorage.getItem('syncboard.reload') || 0);
        if (Date.now() - last > 15000) { sessionStorage.setItem('syncboard.reload', String(Date.now())); setTimeout(() => location.reload(), 1200); }
        break;
      }
      case 'BoardState': handleState(env.payload); break;
      case 'OperationAck': handleAck(env); break;
      case 'OperationRejected':
        if (env.payload.clientMessageId && pending.delete(env.payload.clientMessageId)) dirtyBase = true;
        toast(env.payload.reason);
        updateStatusText();
        break;
      case 'UserJoined': {
        const u = env.payload.user; members.set(u.userId, { userId: u.userId, displayName: u.displayName, role: u.role, online: true }); renderUsers(); break;
      }
      case 'UserLeft': {
        const m = members.get(env.payload.userId);
        if (m) { if (env.payload.removed) members.delete(m.userId); else m.online = false; }
        removeCursor(env.payload.userId); dropPreviewsOf(env.payload.userId); renderUsers(); break;
      }
      case 'Error': toast(env.payload.message); break;
      default:
        if (DRAWABLE.has(env.messageType) || ['ClearBoard', 'Undo', 'Redo'].includes(env.messageType)) applyCommitted(env);
    }
  }

  function onUdp(msg) {
    if (!msg.senderId || msg.senderId === myId) return;
    const key = `${msg.senderId}:${msg.type}`;                                       // ignore stale / reordered datagrams
    if (msg.sequence !== 9223372036854775807 && msg.sequence <= (udpSeen.get(key) || 0)) return;
    udpSeen.set(key, msg.sequence);

    switch (msg.type) {
      case 'CursorMove': moveCursor(msg.senderId, msg.senderName, msg.x, msg.y); break;
      case 'CursorLeave': removeCursor(msg.senderId); break;
      case 'DrawingPreview': {
        const id = msg.strokeId; let pv = remotePreviews.get(id);
        const shape = !['pen', 'eraser'].includes(msg.tool);
        if (!pv || msg.phase === 'start') { pv = { userId: msg.senderId, tool: msg.tool, color: msg.color, lineWidth: msg.lineWidth, points: [], updated: 0 }; remotePreviews.set(id, pv); }
        if (msg.points && msg.points.length) { if (shape) pv.points = msg.points; else pv.points.push(...msg.points); }
        pv.updated = performance.now(); pv.tool = msg.tool; pv.color = msg.color || pv.color; pv.lineWidth = msg.lineWidth || pv.lineWidth;
        if (msg.phase === 'end') pv.updated = performance.now() - 1500;             // keep briefly: the committed TCP stroke replaces it
        dirtyOverlay = true; break;
      }
      case 'UserPresence': {
        const c = remoteCursors.get(msg.senderId); if (c) c.el.style.opacity = msg.state === 'idle' ? '0.4' : '1'; break;
      }
    }
  }

  function moveCursor(userId, name, x, y) {
    let c = remoteCursors.get(userId);
    if (!c) {
      const el = document.createElement('div'); el.className = 'cursor';
      const color = colorFor(userId);
      el.innerHTML = '<svg width="18" height="18" viewBox="0 0 18 18"><path d="M1 1l6 16 2.5-6.5L16 8z" fill="currentColor" stroke="#fff" stroke-width="1.2"/></svg>';
      el.style.color = color;
      const label = document.createElement('span'); label.className = 'label'; label.style.background = color; label.textContent = name || members.get(userId)?.displayName || '?';
      el.appendChild(label); cursorsLayer.appendChild(el);
      c = { el, x, y, seen: 0 }; remoteCursors.set(userId, c);
    }
    c.x = x; c.y = y; c.seen = performance.now(); c.el.style.opacity = '1'; placeCursor(c);
  }
  function placeCursor(c) { c.el.style.transform = `translate(${(c.x / W) * wrap.clientWidth}px, ${(c.y / H) * wrap.clientHeight}px)`; }
  window.addEventListener('resize', () => remoteCursors.forEach(placeCursor));
  setInterval(() => { const now = performance.now(); for (const [id, c] of remoteCursors) if (now - c.seen > 8000) removeCursor(id); }, 2000);

  function onAgent(msg) {
    if (msg.type === 'status') {
      setPill('tcp', { connected: 'ok', connecting: 'warn', reconnecting: 'warn', authFailed: 'bad', disconnected: 'bad' }[msg.tcp] || 'off');
      setPill('udp', { ready: 'ok', registering: 'warn', degraded: 'warn', none: 'off' }[msg.udp] || 'off');
      if (msg.tcp === 'reconnecting') $('st-text').textContent = 'Connection to the server lost - reconnecting… (your drawings are kept and will be resent)';
      else updateStatusText();
    }
  }

  // ------------------------------------------------------------------ status UI
  function setPill(name, state) { states[name] = state; $('st-' + name).dataset.state = state; refreshButtons(); }
  function updateStatusText() {
    const online = [...members.values()].filter((m) => m.online).length;
    if (states.tcp === 'ok') $('st-text').textContent = `Connected · ${online} online`;
    else if (states.agent === 'ok') $('st-text').textContent = 'Agent connected - waiting for the server…';
    $('st-seq').textContent = `seq ${lastSeq}` + (pending.size ? ` · ${pending.size} unsent` : '');
  }
  function refreshButtons() {
    const on = states.tcp === 'ok';
    ['undo', 'redo', 'clear'].forEach((id) => ($(id).disabled = !on));
  }

  // ------------------------------------------------------------------ agent connection + pairing UI
  const bridge = new window.AgentBridge({
    ticket: cfg.ticket,
    onAgent, onTcp, onUdp,
    onState: (s) => {
      setPill('agent', { online: 'ok', connecting: 'warn', offline: 'bad', 'bad-pairing': 'bad' }[s] || 'off');
      if (s === 'online') { $('st-text').textContent = 'Agent connected - joining the room…'; hideModal(); }
      else if (s === 'offline') { $('st-text').textContent = 'Local agent not reachable.'; setPill('tcp', 'off'); setPill('udp', 'off'); scheduleModal(); }
      else if (s === 'bad-pairing') { localStorage.removeItem(codeKey(agentPort)); showModal('The agent rejected that pairing code. Check the code shown in the agent console.'); }
    }
  });

  const params = new URLSearchParams(location.search);
  if (params.get('agentPort')) sessionStorage.setItem('syncboard.agentPort', params.get('agentPort'));
  let agentPort = Number(sessionStorage.getItem('syncboard.agentPort') || cfg.agentPort || 17001);
  const codeKey = (p) => `syncboard.pairing.${p}`;

  let modalTimer;
  function scheduleModal() { clearTimeout(modalTimer); modalTimer = setTimeout(() => { if (bridge.state !== 'online') showModal(`Cannot reach the SyncBoard agent on port ${agentPort}. Is it running?`); }, 3500); }
  function showModal(text) {
    $('agent-modal-text').textContent = text || 'Start the agent on this computer, then enter its pairing code.';
    $('agent-port').value = agentPort; $('agent-code').value = localStorage.getItem(codeKey(agentPort)) || '';
    $('agent-error').textContent = ''; $('agent-modal').hidden = false;
  }
  function hideModal() { clearTimeout(modalTimer); $('agent-modal').hidden = true; }
  function connectAgent() {
    const port = Number($('agent-port').value); const code = $('agent-code').value.trim();
    if (!(port > 0 && port < 65536)) { $('agent-error').textContent = 'Enter a valid port.'; return; }
    if (code.replace(/[^A-Za-z0-9]/g, '').length < 8) { $('agent-error').textContent = 'The pairing code has 8 characters.'; return; }
    agentPort = port; sessionStorage.setItem('syncboard.agentPort', String(port)); localStorage.setItem(codeKey(port), code);
    hideModal(); bridge.start(port, code);
  }
  $('agent-connect').addEventListener('click', connectAgent);
  $('agent-code').addEventListener('keydown', (e) => { if (e.key === 'Enter') connectAgent(); });

  const savedCode = localStorage.getItem(codeKey(agentPort));
  if (savedCode) { bridge.start(agentPort, savedCode); scheduleModal(); } else showModal('First time here? Start the agent on this computer and enter its pairing code.');

  // ------------------------------------------------------------------ tools
  let tool = 'pen';
  const currentColor = () => $('color').value;
  const currentWidth = () => Number($('width').value);
  document.querySelectorAll('.tool[data-tool]').forEach((btn) => btn.addEventListener('click', () => selectTool(btn.dataset.tool)));
  function selectTool(t) {
    tool = t; closeTextInput(false);
    document.querySelectorAll('.tool[data-tool]').forEach((b) => b.classList.toggle('active', b.dataset.tool === t));
    overlay.style.cursor = t === 'text' ? 'text' : 'crosshair';
  }
  $('width').addEventListener('input', () => ($('width-label').textContent = `${$('width').value} px`));
  $('undo').addEventListener('click', () => sendOp('Undo'));
  $('redo').addEventListener('click', () => sendOp('Redo'));
  $('clear').addEventListener('click', () => { if (confirm('Clear the whole board for everyone? (You can undo it.)')) sendOp('ClearBoard'); });

  window.addEventListener('keydown', (e) => {
    if (e.target instanceof HTMLInputElement && e.target.type !== 'range' && e.target.type !== 'color') return;
    const mod = e.ctrlKey || e.metaKey;
    if (mod && e.key.toLowerCase() === 'z') { e.preventDefault(); sendOp(e.shiftKey ? 'Redo' : 'Undo'); }
    else if (mod && e.key.toLowerCase() === 'y') { e.preventDefault(); sendOp('Redo'); }
    else if (!mod) { const k = { p: 'pen', e: 'eraser', l: 'line', r: 'rectangle', c: 'circle', t: 'text' }[e.key.toLowerCase()]; if (k) selectTool(k); }
  });

  // ------------------------------------------------------------------ pointer input
  function pos(e) {
    const r = overlay.getBoundingClientRect();
    return { x: r1(Math.min(W, Math.max(0, ((e.clientX - r.left) * W) / r.width))), y: r1(Math.min(H, Math.max(0, ((e.clientY - r.top) * H) / r.height))) };
  }

  let lastCursorSent = 0;
  overlay.addEventListener('pointerdown', (e) => {
    if (e.pointerType === 'mouse' && e.button !== 0) return;
    const p = pos(e);
    if (tool === 'text') { openTextInput(p); return; }
    overlay.setPointerCapture(e.pointerId);
    local.active = true; local.tool = tool; local.strokeId = uuid().slice(0, 12);
    local.x0 = local.x1 = p.x; local.y0 = local.y1 = p.y;
    local.points = [p.x, p.y]; local.unsent = [p.x, p.y]; local.lastSent = 0;
    sendPreview('start');
  });

  overlay.addEventListener('pointermove', (e) => {
    const p = pos(e);
    const now = performance.now();
    if (now - lastCursorSent > 33) { lastCursorSent = now; bridge.send({ type: 'cursor', x: p.x, y: p.y }); }    // UDP, ~30 Hz
    if (!local.active) return;
    if (local.tool === 'pen' || local.tool === 'eraser') {
      const n = local.points.length;
      if (Math.hypot(p.x - local.points[n - 2], p.y - local.points[n - 1]) >= 1.5) { local.points.push(p.x, p.y); local.unsent.push(p.x, p.y); }
    } else { local.x1 = p.x; local.y1 = p.y; }
    if (now - local.lastSent > 50) sendPreview('move');
  });

  function finishStroke(e) {
    if (!local.active) return;
    local.active = false; dirtyOverlay = true;
    const color = local.tool === 'eraser' ? '#ffffff' : currentColor();
    const lineWidth = local.tool === 'eraser' ? Math.min(60, currentWidth() * 3) : currentWidth();
    sendPreview('end');
    switch (local.tool) {
      case 'pen': case 'eraser': {
        let pts = local.points;
        if (pts.length > 6000) { const step = Math.ceil(pts.length / 2 / 3000); const out = []; for (let i = 0; i < pts.length; i += 2 * step) out.push(pts[i], pts[i + 1]); out.push(pts[pts.length - 2], pts[pts.length - 1]); pts = out; }
        sendOp('DrawStroke', { tool: local.tool, color, lineWidth, points: pts });
        break;
      }
      case 'line': case 'rectangle': case 'circle': {
        if (Math.hypot(local.x1 - local.x0, local.y1 - local.y0) < 2) break;                 // a click is not a shape
        const type = { line: 'DrawLine', rectangle: 'DrawRectangle', circle: 'DrawCircle' }[local.tool];
        sendOp(type, { startX: local.x0, startY: local.y0, endX: local.x1, endY: local.y1, color, lineWidth });
        break;
      }
    }
  }
  overlay.addEventListener('pointerup', finishStroke);
  overlay.addEventListener('pointercancel', finishStroke);
  overlay.addEventListener('pointerleave', () => { if (!local.active) bridge.send({ type: 'cursorLeave' }); });

  /** UDP preview of the stroke being drawn. Lossy on purpose: the committed TCP operation is the source of truth. */
  function sendPreview(phase) {
    local.lastSent = performance.now();
    const isPen = local.tool === 'pen' || local.tool === 'eraser';
    const color = local.tool === 'eraser' ? '#ffffff' : currentColor();
    const lineWidth = local.tool === 'eraser' ? Math.min(60, currentWidth() * 3) : currentWidth();
    const mk = (points) => ({ type: 'preview', strokeId: local.strokeId, phase, tool: local.tool, color, lineWidth, points });
    if (!isPen) { bridge.send(mk([local.x0, local.y0, local.x1, local.y1])); return; }
    do {                                                                                     // keep each datagram well under the 1200-byte limit
      const chunk = local.unsent.splice(0, 40);
      bridge.send(mk(chunk));
    } while (local.unsent.length);
  }

  // ------------------------------------------------------------------ text tool
  let textPos = null;
  function openTextInput(p) {
    closeTextInput(true);
    textPos = p;
    textInput.hidden = false; textInput.value = '';
    textInput.style.left = `${(p.x / W) * wrap.clientWidth}px`; textInput.style.top = `${(p.y / H) * wrap.clientHeight}px`;
    textInput.style.fontSize = `${(textFontSize() / W) * wrap.clientWidth}px`; textInput.style.color = currentColor();
    setTimeout(() => textInput.focus(), 0);
  }
  const textFontSize = () => 14 + currentWidth() * 2;
  function closeTextInput(commit) {
    if (textInput.hidden) return;
    const text = textInput.value.trim();
    textInput.hidden = true;
    if (commit && text && textPos) sendOp('AddText', { x: textPos.x, y: textPos.y, text, color: currentColor(), fontSize: textFontSize() });
    textPos = null;
  }
  textInput.addEventListener('keydown', (e) => { if (e.key === 'Enter') { e.preventDefault(); closeTextInput(true); } else if (e.key === 'Escape') closeTextInput(false); });
  textInput.addEventListener('blur', () => closeTextInput(true));

  // ------------------------------------------------------------------ room actions
  $('copy-link').addEventListener('click', async () => {
    try { await navigator.clipboard.writeText(cfg.inviteUrl); toast('Invitation link copied'); }
    catch { prompt('Copy the invitation link:', cfg.inviteUrl); }
  });

  $('leave-form').addEventListener('submit', (e) => {
    e.preventDefault();
    bridge.send({ type: 'leave' });                                  // tell the agent to leave + close the socket cleanly
    setTimeout(() => e.target.submit(), 150);                         // then let the server forget the membership
  });

  document.addEventListener('visibilitychange', () => bridge.send({ type: 'presence', state: document.hidden ? 'idle' : 'active' }));
  setInterval(() => bridge.send({ type: 'ping' }), 20000);

  renderUsers(); refreshButtons();

  // exposed for automated tests / debugging
  window.__syncboard = { committed, pending, members, remoteCursors, remotePreviews, sendOp, get lastSeq() { return lastSeq; }, get states() { return states; } };
})();
