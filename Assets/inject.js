// Xbox helpers. The game files stay unchanged.
// Written in ES5 for WebView2.
(function () {
  if (window.__ygoXbox) return;
  window.__ygoXbox = true;
  window.__ygoXboxBoot = { error: '', readyState: document.readyState || '' };
  function noteBootError(message) {
    if (!window.__ygoXboxBoot) return;
    if (!window.__ygoXboxBoot.error)
      window.__ygoXboxBoot.error = String(message || 'Unknown script error');
    window.__ygoXboxBoot.readyState = document.readyState || '';
  }
  addEventListener('error', function (e) {
    noteBootError((e && (e.message || (e.error && e.error.message))) || 'Script error');
  });
  addEventListener('unhandledrejection', function (e) {
    var reason = e && e.reason;
    noteBootError((reason && (reason.message || reason)) || 'Unhandled rejection');
  });

  // Prefer the lighter startup path on Xbox: load art as needed instead of
  // preloading the whole library into memory.
  try {
    if (!localStorage.getItem('ygo-preload-visuals'))
      localStorage.setItem('ygo-preload-visuals', 'sounds');
  } catch (e) {}
  try { document.documentElement.classList.add('performance-mode'); } catch (e) {}

  var style = document.createElement('style');
  style.textContent =
    '.menu-card[data-distance="0"],.menu-card:focus,.selected,[data-pad-focus]{' +
    'outline:4px solid #ffe58a !important;outline-offset:4px;}' +
    '.startup-choice button:focus{outline:4px solid #ffe58a !important;}' +
    'html.ygo-mouse,html.ygo-mouse *{cursor:default !important;}' +
    'html.ygo-pad,html.ygo-pad *{cursor:none !important;}' +
    '#ygo-xbox-cursor{position:fixed;left:0;top:0;width:18px;height:18px;margin:-2px 0 0 -2px;' +
    'border:2px solid #fff;border-radius:50%;box-shadow:0 0 0 2px #111;pointer-events:none;' +
    'z-index:2147483647;display:none;}';
  (document.documentElement || document).appendChild(style);

  var cursorEl = null;
  var lastPadNav = 0;
  var lastPadConfirm = 0;
  var lastPadBack = 0;
  var mouseX = 0;
  var mouseY = 0;

  function rootEl() {
    return document.documentElement;
  }

  function typing(el) {
    if (!el || !el.closest) return false;
    return !!el.closest('input:not([type="checkbox"]):not([type="radio"]):not([type="range"]):not([type="button"]),textarea,select,[contenteditable]:not([contenteditable="false"])');
  }

  function pads() {
    return navigator.getGamepads ? navigator.getGamepads() : [];
  }

  function eachPad(fn) {
    var list = pads();
    for (var i = 0; i < list.length; i++)
      if (list[i] && list[i].connected) fn(list[i]);
  }

  function padNavDown() {
    var down = false;
    eachPad(function (p) {
      var b = p.buttons || [];
      var ax = p.axes || [];
      if ((b[12] && b[12].pressed) || (b[13] && b[13].pressed) ||
          (b[14] && b[14].pressed) || (b[15] && b[15].pressed)) down = true;
      if (Math.abs(ax[0] || 0) > 0.5 || Math.abs(ax[1] || 0) > 0.5) down = true;
    });
    return down;
  }

  function padConfirmDown() {
    var down = false;
    eachPad(function (p) {
      var b = p.buttons || [];
      if ((b[0] && b[0].pressed) || (b[9] && b[9].pressed)) down = true;
    });
    return down;
  }

  function padBackDown() {
    var down = false;
    eachPad(function (p) {
      var b = p.buttons || [];
      if (b[1] && b[1].pressed) down = true;
    });
    return down;
  }

  function padBusy() {
    return padNavDown() || padConfirmDown() || padBackDown();
  }

  function markPad() {
    var now = Date.now();
    if (padNavDown()) lastPadNav = now;
    if (padConfirmDown()) lastPadConfirm = now;
    if (padBackDown()) lastPadBack = now;
    if (padBusy()) usePad();
  }

  function usePad() {
    var root = rootEl();
    if (!root) return;
    root.classList.add('ygo-pad');
    root.classList.remove('ygo-mouse');
    if (cursorEl) cursorEl.style.display = 'none';
  }

  function useMouse() {
    var root = rootEl();
    if (!root) return;
    root.classList.add('ygo-mouse');
    root.classList.remove('ygo-pad');
  }

  function ensureCursor() {
    if (cursorEl || !rootEl()) return cursorEl;
    cursorEl = document.createElement('div');
    cursorEl.id = 'ygo-xbox-cursor';
    rootEl().appendChild(cursorEl);
    return cursorEl;
  }

  function placeCursor(x, y) {
    var el = ensureCursor();
    if (!el) return;
    mouseX = x;
    mouseY = y;
    el.style.display = 'block';
    el.style.transform = 'translate(' + x + 'px,' + y + 'px)';
  }

  function noteNativeMouse(e) {
    if (!e || !e.isTrusted) return;
    if (e.pointerType && e.pointerType !== 'mouse') return;
    window.__ygoXboxNativeMouse = true;
    useMouse();
    try {
      if (window.chrome && window.chrome.webview)
        window.chrome.webview.postMessage('native-mouse');
    } catch (err) {}
  }

  document.addEventListener('pointermove', noteNativeMouse, true);
  document.addEventListener('mousemove', noteNativeMouse, true);
  document.addEventListener('pointerdown', noteNativeMouse, true);
  document.addEventListener('mousedown', noteNativeMouse, true);
  document.addEventListener('wheel', noteNativeMouse, true);

  // Host fallback when Xbox delivers mouse deltas to the UWP shell but not
  // to WebView2. Untrusted events keep the game's controller mode awake.
  window.__ygoXboxPointer = function (type, x, y, button, buttons, delta) {
    if (window.__ygoXboxNativeMouse) return;
    useMouse();
    placeCursor(x, y);
    var target = document.elementFromPoint(x, y) || document.body;
    var init = {
      bubbles: true, cancelable: true, view: window,
      clientX: x, clientY: y, screenX: x, screenY: y,
      button: button || 0, buttons: buttons || 0
    };
    try {
      if (type === 'wheel') {
        target.dispatchEvent(new WheelEvent('wheel', {
          bubbles: true, cancelable: true, view: window,
          clientX: x, clientY: y, deltaY: delta || 0, deltaMode: 0
        }));
        return;
      }
      if (window.PointerEvent) {
        var pointerType = type === 'down' ? 'pointerdown' : type === 'up' ? 'pointerup' : 'pointermove';
        target.dispatchEvent(new PointerEvent(pointerType, {
          bubbles: true, cancelable: true, view: window,
          clientX: x, clientY: y, button: button || 0, buttons: buttons || 0,
          pointerId: 1, pointerType: 'mouse', isPrimary: true
        }));
      }
      var mouseType = type === 'down' ? 'mousedown' : type === 'up' ? 'mouseup' : 'mousemove';
      target.dispatchEvent(new MouseEvent(mouseType, init));
      if (type === 'up' && (button || 0) !== 2)
        target.dispatchEvent(new MouseEvent('click', init));
      if (type === 'up' && (button || 0) === 2)
        target.dispatchEvent(new MouseEvent('contextmenu', init));
    } catch (err) {}
  };

  function sendKey(key, code, keyCode) {
    var ev;
    try {
      ev = new KeyboardEvent('keydown', {
        key: key, code: code, keyCode: keyCode, which: keyCode,
        bubbles: true, cancelable: true
      });
    } catch (err) {
      ev = document.createEvent('Event');
      ev.initEvent('keydown', true, true);
    }
    (document.activeElement || document).dispatchEvent(ev);
  }

  function clickConfirm() {
    var choice = document.querySelector('.startup-choice');
    if (choice) {
      var focused = choice.querySelector('button:focus') || choice.querySelector('button');
      if (focused) { focused.click(); return true; }
    }
    if (document.querySelector('dialog[open]')) return false;
    var card = document.querySelector('.title .menu-card[data-distance="0"]');
    if (card) { card.click(); return true; }
    var pad = document.querySelector('[data-pad-focus]');
    if (pad && !document.querySelector('.duel')) { pad.click(); return true; }
    return false;
  }

  function moveChoice(dir) {
    var choice = document.querySelector('.startup-choice');
    if (!choice) return false;
    var buttons = choice.querySelectorAll('button');
    if (!buttons.length) return false;
    var i = 0;
    for (; i < buttons.length; i++) if (buttons[i] === document.activeElement) break;
    if (i >= buttons.length) i = 0;
    else i = (i + dir + buttons.length) % buttons.length;
    buttons[i].focus();
    return true;
  }

  // Xbox also turns the D-pad and A/B into keyboard events. The game already
  // reads the controller, so those extra keys move the card wheel twice.
  // A real USB keyboard is left alone: only keys that arrive while the matching
  // controller control is down are treated as the synthetic copy.
  document.addEventListener('keydown', function (e) {
    if (!e.isTrusted) return;
    if (typing(e.target)) return;
    markPad();
    var k = e.keyCode;
    var now = Date.now();
    var synthetic = false;
    if (k === 37 || k === 38 || k === 39 || k === 40)
      synthetic = padNavDown() || (now - lastPadNav < 90);
    else if (k === 13)
      synthetic = padConfirmDown() || (now - lastPadConfirm < 90);
    else if (k === 27)
      synthetic = padBackDown() || (now - lastPadBack < 90);
    else if (k === 32)
      synthetic = padConfirmDown() || (now - lastPadConfirm < 90);
    if (synthetic) {
      e.stopImmediatePropagation();
      e.preventDefault();
      return;
    }

    if (e.ctrlKey || e.altKey || e.metaKey) return;
    var key = e.key;
    if (key === 'w' || key === 'W') { e.preventDefault(); sendKey('ArrowUp', 'ArrowUp', 38); return; }
    if (key === 'a' || key === 'A') { e.preventDefault(); sendKey('ArrowLeft', 'ArrowLeft', 37); return; }
    if (key === 's' || key === 'S') { e.preventDefault(); sendKey('ArrowDown', 'ArrowDown', 40); return; }
    if (key === 'd' || key === 'D') { e.preventDefault(); sendKey('ArrowRight', 'ArrowRight', 39); return; }

    if ((k === 37 || k === 39) && moveChoice(k === 39 ? 1 : -1)) {
      e.preventDefault();
      return;
    }

    if (k === 13 || k === 32) {
      var t = e.target;
      if (t && t.closest && t.closest('button,a,input,select,textarea,[role="button"]')) return;
      if (clickConfirm()) e.preventDefault();
    }
  }, true);

  document.addEventListener('keyup', function (e) {
    if (!e.isTrusted || typing(e.target)) return;
    var k = e.keyCode;
    var now = Date.now();
    var synthetic = false;
    if (k === 37 || k === 38 || k === 39 || k === 40)
      synthetic = padNavDown() || (now - lastPadNav < 90);
    else if (k === 13 || k === 32)
      synthetic = padConfirmDown() || (now - lastPadConfirm < 90);
    else if (k === 27)
      synthetic = padBackDown() || (now - lastPadBack < 90);
    if (!synthetic) return;
    e.stopImmediatePropagation();
    e.preventDefault();
  }, true);

})();
