// QCLR: GC trace panel (task 0027, phase 1). Shows the JSON file qclr-run writes for a Mono run with --gc-trace
// (QClrGcTrace=true, or the launch configuration's "gcTrace"): every stop-the-world pause, a timeline and a summary.
// The file is data from the run: the panel renders it with textContent and SVG attributes only, never as HTML.
'use strict';

const crypto = require('crypto');
const fs = require('fs');
const path = require('path');
const vscode = require('vscode');

// qclr-run's GcTrace.Prefix line: the path, then " (N pauses, ...)"
const LINE = /^\[qclr-run\] gc trace: (.+) \(\d+ pauses\b/;
const MAX_BYTES = 64 * 1024 * 1024;
const panels = new Map();

/** The JSON path in a qclr-run output line, or undefined. */
function pathFromOutput(text) {
    for (const line of String(text).split(/\r?\n/)) {
        const m = LINE.exec(line.trim());
        if (m) return m[1];
    }
    return undefined;
}

/** Reads and checks a qclr-gc-trace file; rejects with an Error whose message the user sees. */
async function readTrace(file) {
    const size = (await fs.promises.stat(file)).size;
    if (size > MAX_BYTES) throw new Error(`${file} is ${Math.round(size / 1048576)} MiB, too large for a GC trace`);
    const doc = JSON.parse(await fs.promises.readFile(file, 'utf8'));
    if (!doc || doc.format !== 'qclr-gc-trace' || doc.version !== 1 || !Array.isArray(doc.pauses) || typeof doc.summary !== 'object')
        throw new Error(`${file} isn't a QCLR GC trace (format qclr-gc-trace, version 1)`);
    return doc;
}

/** Opens (or refreshes) the panel for a GC trace file. */
async function open(file) {
    let doc;
    try { doc = await readTrace(file); }
    catch (e) {
        void vscode.window.showErrorMessage(`QCLR: can't open the GC trace: ${e.message}`);
        return;
    }
    const key = path.resolve(file);
    let panel = panels.get(key);
    if (panel) panel.reveal(vscode.ViewColumn.Beside, true);
    else {
        panel = vscode.window.createWebviewPanel('qclr.gcTrace', `GC pauses: ${path.basename(file)}`,
            { viewColumn: vscode.ViewColumn.Beside, preserveFocus: true }, { enableScripts: true, localResourceRoots: [] });
        panels.set(key, panel);
        panel.onDidDispose(() => panels.delete(key));
        panel.webview.onDidReceiveMessage(m => { if (m === 'ready') void panel.webview.postMessage({ file: key, doc: panels.get(key)?.doc }); });
    }
    panel.doc = doc;
    panel.webview.html = html(crypto.randomBytes(16).toString('base64'));
}

/** The command: pick a .json file and open it. */
async function pickAndOpen() {
    const picked = await vscode.window.showOpenDialog({ canSelectMany: false, filters: { 'QCLR GC trace': ['json'] }, title: 'Open a QCLR GC trace' });
    if (picked?.[0]) await open(picked[0].fsPath);
}

// Whether qclr-run's line may be acted on: the program's own output reaches the adapter the same way, so the path must be
// a local .json file under the session's project or workspace folder (never a network path, which Windows would open
// with the user's credentials)
function trusted(file, session) {
    if (!path.isAbsolute(file) || /^[\\/]{2}/.test(file) || path.extname(file).toLowerCase() !== '.json') return false;
    const roots = [session.workspaceFolder?.uri.fsPath,
                   typeof session.configuration.project === 'string' ? path.dirname(session.configuration.project) : undefined]
        .filter(r => typeof r === 'string' && r.length > 0);
    const resolved = path.resolve(file);
    return roots.some(r => {
        const rel = path.relative(path.resolve(r), resolved);
        return rel.length > 0 && !rel.startsWith('..') && !path.isAbsolute(rel);
    });
}

/**
 * Watches the output of qclr sessions launched with "gcTrace": true for qclr-run's GC trace line, and opens the panel for
 * the first one (setting qclr.gcTrace.openPanel).
 */
const trackerFactory = {
    createDebugAdapterTracker(session) {
        if (session.configuration?.gcTrace !== true) return undefined;
        // the program's own output comes first, so an untrusted match doesn't end the watch: qclr-run's line still opens it
        let done = false, warned = false;
        return {
            onDidSendMessage(m) {
                if (done || m?.type !== 'event' || m.event !== 'output' || typeof m.body?.output !== 'string') return;
                const file = pathFromOutput(m.body.output);
                if (!file) return;
                if (!trusted(file, session)) {
                    if (!warned) void vscode.window.showWarningMessage(`QCLR: a GC trace line named ${file}, outside the project; open it with QCLR: Open GC Trace if you trust it.`);
                    warned = true;
                    return;
                }
                done = true;
                if (vscode.workspace.getConfiguration('qclr').get('gcTrace.openPanel', true)) void open(file);
            }
        };
    }
};

function html(nonce) {
    return `<!DOCTYPE html>
<html lang="en"><head><meta charset="utf-8">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'nonce-${nonce}'; script-src 'nonce-${nonce}';">
<style nonce="${nonce}">
body { font-family: var(--vscode-font-family); color: var(--vscode-foreground); padding: 0 16px 16px; }
h2 { font-weight: 600; margin: 12px 0 4px; }
.meta { color: var(--vscode-descriptionForeground); margin-bottom: 12px; }
.warn { color: var(--vscode-editorWarning-foreground); }
.tiles { display: flex; flex-wrap: wrap; gap: 8px; margin-bottom: 12px; }
.tile { border: 1px solid var(--vscode-panel-border); border-radius: 4px; padding: 6px 10px; min-width: 84px; }
.tile .v { font-size: 1.3em; font-variant-numeric: tabular-nums; }
.tile .k { color: var(--vscode-descriptionForeground); font-size: 0.85em; }
svg text { fill: var(--vscode-descriptionForeground); font-size: 11px; }
.axis { stroke: var(--vscode-panel-border); }
.g0 { stroke: var(--vscode-charts-blue); fill: var(--vscode-charts-blue); }
.g1 { stroke: var(--vscode-charts-orange); fill: var(--vscode-charts-orange); }
.legend span { margin-right: 14px; }
.sw0, .sw1 { display: inline-block; width: 10px; height: 10px; margin-right: 4px; }
.sw0 { background: var(--vscode-charts-blue); } .sw1 { background: var(--vscode-charts-orange); }
table { border-collapse: collapse; margin-top: 8px; font-variant-numeric: tabular-nums; }
th, td { text-align: right; padding: 2px 10px; border-bottom: 1px solid var(--vscode-panel-border); }
th { position: sticky; top: 0; background: var(--vscode-editor-background); }
</style></head>
<body>
<h2 id="title">GC pauses</h2>
<div class="meta" id="meta"></div>
<div class="tiles" id="tiles"></div>
<div class="legend"><span><i class="sw1"></i>major (generation 1)</span><span><i class="sw0"></i>minor (nursery)</span></div>
<svg id="chart" width="100%" height="260"></svg>
<div class="meta" id="note"></div>
<table id="rows"><thead><tr><th>#</th><th>at (s)</th><th>pause (ms)</th><th>generation</th><th>collection</th></tr></thead><tbody></tbody></table>
<script nonce="${nonce}">
const vscode = acquireVsCodeApi();
const SVG = 'http://www.w3.org/2000/svg';
const MAX_ROWS = 5000;
let doc, shown;
const num = (x, d = 3) => (typeof x === 'number' && isFinite(x)) ? x.toFixed(d) : '?';
function el(name, attrs, text) {
  const e = document.createElementNS(SVG, name);
  for (const [k, v] of Object.entries(attrs)) e.setAttribute(k, String(v));
  if (text !== undefined) e.textContent = text;
  return e;
}
function tile(parent, value, label) {
  const t = document.createElement('div'); t.className = 'tile';
  const v = document.createElement('div'); v.className = 'v'; v.textContent = value;
  const k = document.createElement('div'); k.className = 'k'; k.textContent = label;
  t.append(v, k); parent.append(t);
}
function render() {
  if (!doc) return;
  const s = doc.summary || {};
  const pauses = doc.pauses.filter(p => p && typeof p.startMs === 'number' && typeof p.pauseMs === 'number');
  const duration = pauses.reduce((m, p) => Math.max(m, p.startMs + p.pauseMs), Math.max(Number(doc.durationMs) || 0, 1));
  document.getElementById('title').textContent = 'GC pauses: ' + String(doc.app || '') + (doc.target ? ' on ' + String(doc.target) : '');
  const meta = document.getElementById('meta');
  meta.textContent = String(doc.runtime || '') + ' · started ' + String(doc.startedUtc || '?') + ' UTC · ' + num(duration / 1000, 1) + ' s traced';
  const warnings = [];
  if (doc.truncated) warnings.push('the trace was cut short (the program was stopped)');
  if (doc.lostEvents > 0) warnings.push(doc.lostEvents + ' events lost');
  if (doc.unfinishedPauses > 0) warnings.push(doc.unfinishedPauses + ' pauses without an end');
  if (warnings.length) { const w = document.createElement('span'); w.className = 'warn'; w.textContent = ' · ' + warnings.join(', '); meta.append(w); }
  const tiles = document.getElementById('tiles'); tiles.replaceChildren();
  tile(tiles, String(s.count ?? pauses.length), 'pauses');
  tile(tiles, num(s.p50Ms) + ' ms', 'p50'); tile(tiles, num(s.p90Ms) + ' ms', 'p90');
  tile(tiles, num(s.p99Ms) + ' ms', 'p99'); tile(tiles, num(s.maxMs) + ' ms', 'max');
  tile(tiles, num(s.totalMs, 1) + ' ms', 'total paused');
  tile(tiles, num(100 * (Number(s.totalMs) || 0) / duration, 2) + ' %', 'of the run');
  shown = { pauses, duration };
  drawChart(pauses, duration);
  const body = document.querySelector('#rows tbody'); body.replaceChildren();
  pauses.slice(0, MAX_ROWS).forEach((p, i) => {
    const tr = document.createElement('tr');
    const what = p.collectionStart ? (p.collectionEnd ? 'start, end' : 'start') : (p.collectionEnd ? 'end' : '');
    for (const text of [String(i + 1), num(p.startMs / 1000, 3), num(p.pauseMs, 3), String(p.generation), what]) {
      const td = document.createElement('td'); td.textContent = text; tr.append(td);
    }
    body.append(tr);
  });
  document.getElementById('note').textContent = pauses.length > MAX_ROWS ? 'The table shows the first ' + MAX_ROWS + ' of ' + pauses.length + ' pauses; the chart shows all.' : '';
}
function drawChart(pauses, duration) {
  const svg = document.getElementById('chart'); svg.replaceChildren();
  const W = Math.max(svg.clientWidth || 600, 300), H = 260, L = 48, R = 12, T = 10, B = 28;
  const maxMs = pauses.reduce((m, p) => Math.max(m, p.pauseMs), 0.001) * 1.1;
  const x = t => L + (W - L - R) * t / duration, y = ms => H - B - (H - T - B) * ms / maxMs;
  svg.append(el('line', { x1: L, y1: H - B, x2: W - R, y2: H - B, class: 'axis' }), el('line', { x1: L, y1: T, x2: L, y2: H - B, class: 'axis' }));
  for (let i = 0; i <= 4; i++) {
    const ms = maxMs * i / 4;
    svg.append(el('line', { x1: L - 3, y1: y(ms), x2: L, y2: y(ms), class: 'axis' }), el('text', { x: L - 6, y: y(ms) + 4, 'text-anchor': 'end' }, ms.toFixed(ms < 1 ? 2 : 1)));
    const t = duration * i / 4;
    svg.append(el('text', { x: x(t), y: H - B + 16, 'text-anchor': i === 0 ? 'start' : i === 4 ? 'end' : 'middle' }, (t / 1000).toFixed(1) + ' s'));
  }
  svg.append(el('text', { x: 4, y: T + 8 }, 'ms'));
  for (const p of pauses) {
    const cls = p.generation >= 1 ? 'g1' : 'g0', px = x(p.startMs);
    const g = el('g', {});
    g.append(el('line', { x1: px, y1: H - B, x2: px, y2: y(p.pauseMs), class: cls, 'stroke-width': 1.5 }), el('circle', { cx: px, cy: y(p.pauseMs), r: 2.5, class: cls }));
    g.append(el('title', {}, 'at ' + num(p.startMs / 1000, 3) + ' s: ' + num(p.pauseMs, 3) + ' ms, generation ' + p.generation));
    svg.append(g);
  }
}
window.addEventListener('message', e => { if (e.data && e.data.doc) { doc = e.data.doc; render(); } });
window.addEventListener('resize', () => { if (shown) drawChart(shown.pauses, shown.duration); });
vscode.postMessage('ready');
</script></body></html>`;
}

module.exports = { open, pickAndOpen, pathFromOutput, readTrace, trackerFactory, trusted, html };
