// Zero-dependency Browser WebAssembly host bridge for LibreWPF on FerroUI + ProGPU.

const DOM_CODE_TO_FERRO_KEY = {
  Backspace: 2, Tab: 3, Enter: 6, NumpadEnter: 6, Pause: 7, CapsLock: 8,
  Escape: 13, Space: 18, PageUp: 19, PageDown: 20, End: 21, Home: 22,
  ArrowLeft: 23, ArrowUp: 24, ArrowRight: 25, ArrowDown: 26,
  PrintScreen: 30, Insert: 31, Delete: 32,
  Digit0: 34, Digit1: 35, Digit2: 36, Digit3: 37, Digit4: 38,
  Digit5: 39, Digit6: 40, Digit7: 41, Digit8: 42, Digit9: 43,
  KeyA: 44, KeyB: 45, KeyC: 46, KeyD: 47, KeyE: 48, KeyF: 49, KeyG: 50,
  KeyH: 51, KeyI: 52, KeyJ: 53, KeyK: 54, KeyL: 55, KeyM: 56, KeyN: 57,
  KeyO: 58, KeyP: 59, KeyQ: 60, KeyR: 61, KeyS: 62, KeyT: 63, KeyU: 64,
  KeyV: 65, KeyW: 66, KeyX: 67, KeyY: 68, KeyZ: 69,
  MetaLeft: 70, MetaRight: 71, ContextMenu: 72,
  Numpad0: 74, Numpad1: 75, Numpad2: 76, Numpad3: 77, Numpad4: 78,
  Numpad5: 79, Numpad6: 80, Numpad7: 81, Numpad8: 82, Numpad9: 83,
  NumpadMultiply: 84, NumpadAdd: 85, NumpadSubtract: 87, NumpadDecimal: 88, NumpadDivide: 89,
  F1: 90, F2: 91, F3: 92, F4: 93, F5: 94, F6: 95, F7: 96, F8: 97,
  F9: 98, F10: 99, F11: 100, F12: 101,
  NumLock: 114, ScrollLock: 115,
  ShiftLeft: 116, ShiftRight: 117, ControlLeft: 118, ControlRight: 119,
  AltLeft: 120, AltRight: 121,
  Semicolon: 140, Equal: 141, Comma: 142, Minus: 143, Period: 144,
  Slash: 145, Backquote: 146, BracketLeft: 149, Backslash: 150,
  BracketRight: 151, Quote: 152, IntlBackslash: 154,
};

function mapDomButton(domButton) {
  // DOM: 0=Left, 1=Middle, 2=Right; FerroUI: 0=Left, 1=Right, 2=Middle
  if (domButton === 1) return 2;
  if (domButton === 2) return 1;
  return domButton;
}

function mapDomKey(e) {
  if (e.code && DOM_CODE_TO_FERRO_KEY[e.code] !== undefined) {
    return DOM_CODE_TO_FERRO_KEY[e.code];
  }
  return 0;
}

export function attachFerroWpfCanvas(canvasId, callbacks) {
  const canvas = document.getElementById(canvasId) || document.querySelector("canvas");
  if (!canvas) {
    throw new Error(`FerroUI WPF canvas '${canvasId}' not found.`);
  }
  canvas.style.touchAction = "none";
  if (canvas.tabIndex < 0) {
    canvas.tabIndex = 0;
  }
  canvas.style.outline = "none";

  // In ProGPU direct GPU presentation mode (WebGPU / WebGL2), NEVER call getContext("2d")
  // on the canvas because a canvas can only bind one rendering context type.
  const directGpu = Boolean(callbacks.directGpu);
  const ctx = directGpu ? null : canvas.getContext("2d", { alpha: false, desynchronized: true });
  let running = true;
  let rafId = 0;
  let imageData = null;
  let cachedRect = canvas.getBoundingClientRect();

  function syncSize() {
    const dpr = Math.min(Math.max(window.devicePixelRatio || 1, 1), 2);
    cachedRect = canvas.getBoundingClientRect();
    const w = Math.max(1, Math.round(cachedRect.width * dpr));
    const h = Math.max(1, Math.round(cachedRect.height * dpr));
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
    cachedRect = r;
    return [e.clientX - r.left, e.clientY - r.top];
  }

  const onPointerMove = (e) => {
    const [x, y] = relPos(e);
    if (e.pointerType === "touch" && callbacks.onTouch) {
      callbacks.onTouch(x, y, 1, e.pointerId || 1, mods(e));
    } else {
      callbacks.onPointerMove?.(x, y, mods(e));
    }
  };
  const onPointerDown = (e) => {
    canvas.focus?.({ preventScroll: true });
    try { canvas.setPointerCapture?.(e.pointerId); } catch {}
    const [x, y] = relPos(e);
    if (e.pointerType === "touch" && callbacks.onTouch) {
      callbacks.onTouch(x, y, 0, e.pointerId || 1, mods(e));
    } else {
      callbacks.onPointerButton?.(x, y, mapDomButton(e.button), true, mods(e));
    }
  };
  const onPointerUp = (e) => {
    const [x, y] = relPos(e);
    if (e.pointerType === "touch" && callbacks.onTouch) {
      callbacks.onTouch(x, y, 2, e.pointerId || 1, mods(e));
    } else {
      callbacks.onPointerButton?.(x, y, mapDomButton(e.button), false, mods(e));
    }
  };
  const onPointerCancel = (e) => {
    const [x, y] = relPos(e);
    if (e.pointerType === "touch" && callbacks.onTouch) {
      callbacks.onTouch(x, y, 3, e.pointerId || 1, mods(e));
    } else {
      callbacks.onPointerButton?.(x, y, mapDomButton(e.button), false, mods(e));
    }
  };
  const onContextMenu = (e) => e.preventDefault();
  const onWheel = (e) => {
    e.preventDefault();
    const [x, y] = relPos(e);
    const scale = e.deltaMode === 1 ? 1.0 : e.deltaMode === 2 ? 12.0 : 1.0 / 40.0;
    callbacks.onWheel?.(x, y, e.deltaX * scale, -e.deltaY * scale, mods(e));
  };
  const onKeyDown = (e) => {
    const ferroKey = mapDomKey(e);
    if (ferroKey === 3 || ferroKey === 2 || ferroKey === 23 || ferroKey === 24 || ferroKey === 25 || ferroKey === 26 || ferroKey === 18) {
      e.preventDefault();
    }
    callbacks.onKey?.(ferroKey, true, mods(e));
    if (e.key && e.key.length === 1 && !e.ctrlKey && !e.metaKey && !e.altKey) {
      callbacks.onText?.(e.key);
    }
  };
  const onKeyUp = (e) => {
    callbacks.onKey?.(mapDomKey(e), false, mods(e));
  };

  canvas.addEventListener("pointermove", onPointerMove);
  canvas.addEventListener("pointerdown", onPointerDown);
  canvas.addEventListener("pointerup", onPointerUp);
  canvas.addEventListener("pointercancel", onPointerCancel);
  canvas.addEventListener("contextmenu", onContextMenu);
  canvas.addEventListener("wheel", onWheel, { passive: false });
  window.addEventListener("keydown", onKeyDown);
  window.addEventListener("keyup", onKeyUp);
  window.addEventListener("resize", syncSize);

  let resizeObserver = null;
  if (typeof ResizeObserver !== "undefined") {
    resizeObserver = new ResizeObserver(syncSize);
    resizeObserver.observe(canvas);
  }
  syncSize();

  function tick(ts) {
    if (!running) return;
    const frame = callbacks.onFrame?.(ts);
    if (!directGpu && ctx && frame && frame.length >= 4) {
      const fw = callbacks.getFrameWidth?.() || canvas.width;
      const fh = callbacks.getFrameHeight?.() || canvas.height;
      if (fw > 0 && fh > 0 && frame.length >= fw * fh * 4) {
        if (canvas.width !== fw || canvas.height !== fh) {
          canvas.width = fw;
          canvas.height = fh;
        }
        if (!imageData || imageData.width !== fw || imageData.height !== fh) {
          imageData = ctx.createImageData(fw, fh);
        }
        imageData.data.set(frame.subarray(0, imageData.data.length));
        ctx.putImageData(imageData, 0, 0);
      }
    }
    rafId = requestAnimationFrame(tick);
  }
  rafId = requestAnimationFrame(tick);

  return {
    stop() {
      running = false;
      if (rafId) cancelAnimationFrame(rafId);
      resizeObserver?.disconnect();
      canvas.removeEventListener("pointermove", onPointerMove);
      canvas.removeEventListener("pointerdown", onPointerDown);
      canvas.removeEventListener("pointerup", onPointerUp);
      canvas.removeEventListener("pointercancel", onPointerCancel);
      canvas.removeEventListener("contextmenu", onContextMenu);
      canvas.removeEventListener("wheel", onWheel);
      window.removeEventListener("keydown", onKeyDown);
      window.removeEventListener("keyup", onKeyUp);
      window.removeEventListener("resize", syncSize);
    },
    setCursor(cssCursor) { canvas.style.cursor = cssCursor || "default"; },
    launchUri(uri) { window.open(uri, "_blank", "noopener"); },
    writeClipboard(text) { navigator.clipboard?.writeText?.(text); },
    async readClipboard() { return (await navigator.clipboard?.readText?.()) || ""; },
  };
}
