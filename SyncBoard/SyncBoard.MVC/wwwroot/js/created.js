(() => {
  const copy = async (text, btn) => {
    try { await navigator.clipboard.writeText(text); } catch {
      const el = document.getElementById(btn.dataset.target);
      if (el) { el.select(); document.execCommand('copy'); }
    }
    const old = btn.textContent; btn.textContent = 'Copied ✓'; setTimeout(() => (btn.textContent = old), 1500);
  };
  const copyBtn = document.getElementById('copy-invite');
  copyBtn?.addEventListener('click', () => copy(document.getElementById('invite-url').value, copyBtn));

  const shareBtn = document.getElementById('share-invite');
  shareBtn?.addEventListener('click', async () => {
    if (navigator.share) {
      try { await navigator.share({ title: shareBtn.dataset.title, url: shareBtn.dataset.url }); } catch { /* cancelled */ }
    } else { copy(shareBtn.dataset.url, shareBtn); }
  });

  document.getElementById('room-code')?.addEventListener('click', (e) => copy(e.currentTarget.dataset.copy, copyBtn ?? e.currentTarget));
})();
