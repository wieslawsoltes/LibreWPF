import { dotnet } from './_framework/dotnet.js';

const { getAssemblyExports, getConfig, runMain, INTERNAL } = await dotnet
  .withRuntimeOptions([
    '--jiterpreter-traces-enabled=false',
    '--jiterpreter-interp-entry-enabled=false',
    '--jiterpreter-jit-call-enabled=false',
  ])
  .create();
try { INTERNAL?.jiterpreter_apply_options?.({ enableTraces: false, enableInterpEntry: false, enableJitCall: false }); } catch {}

const config = getConfig();
await runMain(config.mainAssemblyName, []);
const exports = await getAssemblyExports(config.mainAssemblyName);
const host = exports.PerfWpf.BrowserEntry;

const params = new URLSearchParams(window.location.search);
const scenario = params.get('scenario') || 'patchwork';
const tier = parseInt(params.get('tier') || '5', 10);
host.Start(scenario, tier);

const canvas = document.getElementById('ferro-wpf-canvas');
const ctx = canvas.getContext('2d', { alpha: false });
let img = null;

canvas.addEventListener('pointermove', (e) => {
  const rect = canvas.getBoundingClientRect();
  host.OnPointerMove((e.clientX - rect.left) * canvas.width / Math.max(1, rect.width), (e.clientY - rect.top) * canvas.height / Math.max(1, rect.height), 0);
});
canvas.addEventListener('pointerdown', (e) => {
  const rect = canvas.getBoundingClientRect();
  host.OnPointerButton((e.clientX - rect.left) * canvas.width / Math.max(1, rect.width), (e.clientY - rect.top) * canvas.height / Math.max(1, rect.height), e.button, true, 0);
});
canvas.addEventListener('pointerup', (e) => {
  const rect = canvas.getBoundingClientRect();
  host.OnPointerButton((e.clientX - rect.left) * canvas.width / Math.max(1, rect.width), (e.clientY - rect.top) * canvas.height / Math.max(1, rect.height), e.button, false, 0);
});
canvas.addEventListener('wheel', (e) => { e.preventDefault(); host.OnWheel(e.clientX, e.clientY, e.deltaX, -e.deltaY, 0); }, { passive: false });

function frame(ts) {
  const bytes = host.StepAndReadFrame(ts);
  const w = host.GetFrameWidth();
  const h = host.GetFrameHeight();
  if (bytes && w > 0 && h > 0 && bytes.length >= w * h * 4) {
    if (canvas.width !== w || canvas.height !== h) {
      canvas.width = w;
      canvas.height = h;
      img = ctx.createImageData(w, h);
    }
    if (!img) img = ctx.createImageData(w, h);
    img.data.set(bytes.subarray(0, w * h * 4));
    ctx.putImageData(img, 0, 0);
  }
  requestAnimationFrame(frame);
}
requestAnimationFrame(frame);
