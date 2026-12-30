import { dotnet } from './_framework/dotnet.js';

const { getAssemblyExports, getConfig } = await dotnet.create();
const config = getConfig();
const exports = await getAssemblyExports(config.mainAssemblyName);
const host = exports.PerfWpf.BrowserEntry;

const canvas = document.getElementById('ferro-wpf-canvas');
const ctx = canvas.getContext('2d', { alpha: false });
let img = null;

function syncSize() {
  const dpr = Math.min(Math.max(window.devicePixelRatio || 1, 1), 2);
  const w = Math.max(1, Math.round(window.innerWidth * dpr));
  const h = Math.max(1, Math.round(window.innerHeight * dpr));
  if (canvas.width !== w || canvas.height !== h) {
    canvas.width = w;
    canvas.height = h;
    img = ctx.createImageData(w, h);
    host.Resize(w, h, dpr);
  }
}

window.addEventListener('resize', syncSize);
canvas.addEventListener('pointermove', (e) => host.OnPointerMove(e.clientX, e.clientY, 0));
canvas.addEventListener('pointerdown', (e) => host.OnPointerButton(e.clientX, e.clientY, e.button, true, 0));
canvas.addEventListener('pointerup', (e) => host.OnPointerButton(e.clientX, e.clientY, e.button, false, 0));
canvas.addEventListener('wheel', (e) => { e.preventDefault(); host.OnWheel(e.clientX, e.clientY, e.deltaX, -e.deltaY, 0); }, { passive: false });

syncSize();
function frame(ts) {
  syncSize();
  const bytes = host.StepAndReadFrame(ts);
  if (bytes && bytes.length >= canvas.width * canvas.height * 4) {
    if (!img || img.width !== canvas.width || img.height !== canvas.height) {
      img = ctx.createImageData(canvas.width, canvas.height);
    }
    img.data.set(bytes.subarray(0, img.data.length));
    ctx.putImageData(img, 0, 0);
  }
  requestAnimationFrame(frame);
}
requestAnimationFrame(frame);
