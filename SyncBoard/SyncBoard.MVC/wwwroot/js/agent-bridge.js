/*
 * AgentBridge - the browser side of the local bridge.
 *
 * Browsers cannot open raw TCP/UDP sockets, so the page talks to the SyncBoard.Agent running on THIS computer over a
 * WebSocket to 127.0.0.1. The agent forwards everything to the central server using TCP and UDP.
 * This WebSocket is only a bridge; it never replaces the socket protocol between the agent and the server.
 */
(function () {
  'use strict';

  class AgentBridge {
    /**
     * @param {{ticket:string, onAgent:Function, onTcp:Function, onUdp:Function, onState:Function, onSend?:Function}} handlers
     */
    constructor(handlers) {
      this.h = handlers;
      this.ws = null;
      this.port = null;
      this.code = null;
      this.state = 'idle';          // idle | connecting | online | offline | bad-pairing
      this.stopped = true;
      this.attempt = 0;
      this.retryTimer = null;
    }

    start(port, pairingCode) {
      this.stop();
      this.port = port;
      this.code = pairingCode;
      this.stopped = false;
      this.attempt = 0;
      this.#open();
    }

    stop() {
      this.stopped = true;
      clearTimeout(this.retryTimer);
      if (this.ws) {
        const old = this.ws;
        this.ws = null;
        try { old.close(); } catch { /* ignore */ }
      }
      this.state = 'idle';
    }

    /** Returns false if the message could not be handed to the agent (the caller keeps it pending). */
    send(obj) {
      if (!this.ws || this.ws.readyState !== WebSocket.OPEN || this.state !== 'online') return false;
      try {
        this.ws.send(JSON.stringify(obj));
        if (this.h.onSend) this.h.onSend(obj);
        return true;
      } catch {
        return false;
      }
    }

    #setState(s) { if (this.state !== s) { this.state = s; this.h.onState(s); } }

    #open() {
      this.#setState('connecting');
      let ws;
      try { ws = new WebSocket(`ws://127.0.0.1:${this.port}/ws`); }
      catch { this.#scheduleRetry(); return; }
      this.ws = ws;

      ws.onopen = () => {
        // The first message authenticates this browser session to the agent (pairing code) and hands over the room ticket.
        ws.send(JSON.stringify({ type: 'hello', pairingCode: this.code, ticket: this.h.ticket }));
      };

      ws.onmessage = (ev) => {
        let msg;
        try { msg = JSON.parse(ev.data); } catch { return; }
        switch (msg.channel) {
          case 'agent':
            if (msg.type === 'ready') { this.attempt = 0; this.#setState('online'); }
            else if (msg.type === 'helloFailed' && msg.reason === 'bad-pairing-code') { this.stopped = true; this.#setState('bad-pairing'); }
            this.h.onAgent(msg);
            break;
          case 'tcp': this.h.onTcp(msg.envelope); break;
          case 'udp': this.h.onUdp(msg.message); break;
        }
      };

      ws.onclose = () => {
        if (this.ws !== ws) return;
        this.ws = null;
        if (this.stopped) return;
        this.#setState('offline');
        this.#scheduleRetry();
      };
      ws.onerror = () => { /* onclose follows */ };
    }

    #scheduleRetry() {
      if (this.stopped) return;
      this.attempt++;
      const delay = Math.min(5000, 500 * 2 ** (this.attempt - 1));
      this.retryTimer = setTimeout(() => this.#open(), delay);
    }
  }

  window.AgentBridge = AgentBridge;
})();
