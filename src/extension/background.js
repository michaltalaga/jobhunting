// Toolbar button: send the current tab, exactly as rendered (SPAs included), to the local job hunting server.
// The request goes from this service worker, not from the page, so the site's Content-Security-Policy
// cannot block it the way it would block a bookmarklet.
const SERVER = 'http://localhost:5317';

chrome.runtime.onInstalled.addListener(() => {
  chrome.contextMenus.create({ id: 'open-dashboard', title: 'Open job hunting dashboard', contexts: ['action'] });
});

chrome.contextMenus.onClicked.addListener((info) => {
  if (info.menuItemId === 'open-dashboard') chrome.tabs.create({ url: SERVER });
});

// Each step is logged to this service worker's console: chrome://extensions → Job Hunting Capture → "service worker".
// The badge shows the step too: … snapshotting the page, ↑ sending it, then ✓ / dup / ✗.
chrome.action.onClicked.addListener(async (tab) => {
  const clickedAt = Date.now();
  const elapsed = () => `${((Date.now() - clickedAt) / 1000).toFixed(1)} s`;
  console.log(`Capture: ${tab.url}`);
  await badge(tab.id, '…', '#6b7280');
  try {
    const frames = await snapshotFrames(tab.id);
    const snapshotMs = Date.now() - clickedAt;
    console.log(`Snapshot of ${frames.length} frame(s) took ${elapsed()}`);
    console.table(frames.map((f) => ({ url: f.url, top: f.isTop, htmlKB: kb(f.html), textKB: kb(f.text), ms: Math.round(f.ms) })));

    const body = JSON.stringify({ url: tab.url, title: tab.title, frames, timing: { clickedAt, snapshotMs } });
    console.log(`Sending ${kb(body).toLocaleString()} KB to ${SERVER}`);
    await badge(tab.id, '↑', '#2563eb');
    const sentAt = Date.now();
    const response = await fetch(`${SERVER}/api/jobs/capture`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body });
    console.log(`Server answered ${response.status} after ${((Date.now() - sentAt) / 1000).toFixed(1)} s`);
    if (!response.ok) throw new Error(`${response.status} ${await response.text()}`);

    const { id, created, recaptured } = await response.json();
    console.log(`${created ? 'Added as job' : recaptured ? 'Replaced the earlier capture of job' : 'Already in the list as job'} ${id}; ${elapsed()} in total`);
    const ok = created || recaptured;
    await badge(tab.id, ok ? '✓' : 'dup', ok ? '#16a34a' : '#d97706');
  } catch (error) {
    console.error(`Capture failed after ${elapsed()}`, error);
    await badge(tab.id, '✗', '#dc2626');
  }
});

const kb = (s) => Math.round((s?.length ?? 0) / 1024);

/** Every frame's HTML and visible text; job boards often embed the advert in an iframe. */
async function snapshotFrames(tabId) {
  let results;
  try {
    results = await chrome.scripting.executeScript({ target: { tabId, allFrames: true }, func: snapshot });
  } catch (error) {
    console.warn('Snapshot of all frames failed, trying the top frame only', error);
    results = await chrome.scripting.executeScript({ target: { tabId }, func: snapshot });
  }
  return results.filter((r) => r.result).map((r) => ({ ...r.result, isTop: r.frameId === 0 }));
}

// Runs inside the page, once per frame. Reading innerText makes the browser lay the page out, which can be slow.
function snapshot() {
  const started = performance.now();
  const html = document.documentElement.outerHTML;
  const text = document.body ? document.body.innerText : '';
  return { url: location.href, title: document.title, html, text, ms: performance.now() - started };
}

async function badge(tabId, text, color) {
  await chrome.action.setBadgeBackgroundColor({ tabId, color });
  await chrome.action.setBadgeText({ tabId, text });
  if (text !== '…') setTimeout(() => chrome.action.setBadgeText({ tabId, text: '' }), 5000);
}
