/* Shared UI helpers (CSP-safe: no inline scripts): theme toggle, ?agentPort capture, copy buttons. */
(() => {
  'use strict';

  // Capture ?agentPort=... on any page (e.g. Join link for a 2nd user demo) so Board inherits it after redirect.
  const params = new URLSearchParams(location.search);
  const qPort = Number(params.get('agentPort'));
  if (qPort > 0 && qPort < 65536) {
    sessionStorage.setItem('syncboard.agentPort', String(qPort));
  }

  // Persisted light / dark studio theme.
  const THEME_KEY = 'syncboard.theme';
  const applyTheme = (theme) => {
    document.documentElement.dataset.theme = theme;
    document.querySelectorAll('[data-theme-toggle]').forEach((btn) => {
      btn.setAttribute('aria-pressed', String(theme === 'dark'));
      btn.title = theme === 'dark' ? 'Switch to light theme' : 'Switch to dark theme';
    });
  };
  const saved = localStorage.getItem(THEME_KEY);
  applyTheme(saved === 'dark' ? 'dark' : 'light');

  document.addEventListener('click', async (e) => {
    const themeBtn = e.target.closest('[data-theme-toggle]');
    if (themeBtn) {
      const next = document.documentElement.dataset.theme === 'dark' ? 'light' : 'dark';
      localStorage.setItem(THEME_KEY, next);
      applyTheme(next);
      return;
    }

    const copyBtn = e.target.closest('[data-copy-text]');
    if (copyBtn) {
      const text = copyBtn.dataset.copyText || '';
      try { await navigator.clipboard.writeText(text); } catch { /* fallback ignored */ }
      const labelEl = copyBtn.querySelector('[data-copy-label]') || copyBtn;
      const prev = labelEl.textContent;
      labelEl.textContent = 'Copied ✓';
      setTimeout(() => { labelEl.textContent = prev; }, 1400);
    }
  });
})();
