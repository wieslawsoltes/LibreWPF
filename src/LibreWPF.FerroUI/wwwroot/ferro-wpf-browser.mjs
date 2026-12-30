// Zero-dependency Browser WebAssembly host bridge for LibreWPF on FerroUI.

export function attachFerroWpfCanvas(canvasId, callbacks) {
  const canvas = document.getElementById(canvasId) || document.querySelector("canvas");
  if (!canvas) {
    throw new Error(`FerroUI WPF canvas '${canvasId}' not found.`);
  }
  const ctx = canvas.getContext("2d", { alpha: false, desynchronized: true });
  let running = true;
  let imageData = null;

  function syncSize() {
    const dpr = Math.min(Math.max(window.devicePixelRatio || 1, 1), 2);
    const rect = canvas.getBoundingClientRect();
    const w = Math.max(1, Math.round(rect.width * dpr));
    const h = Math.max(1, Math.round(rect.height * dpr));
    if (canvas.width !== w || canvas.height !== h) {
      canvas.width = w;
      canvas.height = h;
      imageData = ctx ? ctx.createImageData(w, h) : null;
      callbacks.onResize?.(w, h, dpr);
    }
  }

  function mods(e) {
    return (e.altKey ? 1 : 0) | (e.ctrlKey ? 2 : 0) | (e.shiftKey ? 4 : 0) | (e.metaKey ? 8 : 0);
  }

  function relPos(e) {
    const r = canvas.getBoundingClientRect();
    return [e.clientX - r.left, e.clientY - r.top];
  }

  canvas.addEventListener("pointermove", (e) => {
    const [x, y] = relPos(e);
    callbacks.onPointerMove?.(x, y, mods(e));
  });
  canvas.addEventListener("pointerdown", (e) => {
    canvas.setPointerCapture?.(e.pointerId);
    const [x, y] = relPos(e);
    callbacks.onPointerButton?.(x, y, e.button, true, mods(e));
  });
  canvas.addEventListener("pointerup", (e) => {
    const [x, y] = relPos(e);
    callbacks.onPointerButton?.(x, y, e.button, false, mods(e));
  });
  canvas.addEventListener("wheel", (e) => {
    e.preventDefault();
    const [x, y] = relPos(e);
    callbacks.onWheel?.(x, y, e.deltaX, -e.deltaY, mods(e));
  }, { passive: false });
  window.addEventListener("keydown", (e) => {
    callbacks.onKey?.(e.keyCode || 0, true, mods(e));
    if (e.key && e.key.length === 1 && !e.ctrlKey && !e.metaKey) {
      callbacks.onText?.(e.key);
    }
  });
  window.addEventListener("keyup", (e) => {
    callbacks.onKey?.(e.keyCode || 0, false, mods(e));
  });
  window.addEventListener("resize", syncSize);
  syncSize();

  function tick(ts) {
    if (!running) return;
    syncSize();
    const frame = callbacks.onFrame?.(ts);
    if (ctx && frame && frame.length >= canvas.width * canvas.height * 4) {
      if (!imageData || imageData.width !== canvas.width || imageData.height !== canvas.height) {
        imageData = ctx.createImageData(canvas.width, canvas.height);
      }
      imageData.data.set(frame.subarray(0, imageData.data.length));
      ctx.putImageData(imageData, 0, 0);
    }
    requestAnimationFrame(tick);
  }
  requestAnimationFrame(tick);

  return {
    stop() { running = false; },
    launchUri(uri) { window.open(uri, "_blank", "noopener"); },
    writeClipboard(text) { navigator.clipboard?.writeText?.(text); },
  };
}
