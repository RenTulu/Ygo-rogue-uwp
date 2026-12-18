// Input layer: custom cursor for mouse, hides for keyboard/controller,
// optional controller-driven virtual cursor (toggle with View/Back button).
// Written in ES5 for the older Edge WebView.
(function () {
  if (window.__ygoXbox) return;
  window.__ygoXbox = true;

  var SPEED = 900;      // virtual cursor speed, px/sec
  var DEAD = 0.2;       // stick deadzone
  var x = window.innerWidth / 2, y = window.innerHeight / 2;
  var shown = false, virtual = false, pressed = false;

  // hide the native cursor; we draw our own
  var st = document.createElement('style');
  st.textContent = '*{cursor:none !important}';
  document.documentElement.appendChild(st);

  // pixel-ish arrow cursor (swap the SVG for any look you want)
  var svg = "<svg xmlns='http://www.w3.org/2000/svg' width='28' height='30' viewBox='0 0 14 15'>" +
            "<polygon points='1,1 1,12 4,9 6.5,14 8.5,13 6,8 10.5,8' fill='white' stroke='black' " +
            "stroke-width='1' stroke-linejoin='round'/></svg>";
  var cur = document.createElement('div');
  cur.style.cssText = 'position:fixed;left:0;top:0;width:28px;height:30px;pointer-events:none;' +
    'z-index:2147483647;display:none;transform-origin:0 0;background:url(data:image/svg+xml,' +
    encodeURIComponent(svg) + ') no-repeat;';
  document.documentElement.appendChild(cur);

  var toastEl = document.createElement('div');
  toastEl.style.cssText = 'position:fixed;left:50%;bottom:6%;transform:translateX(-50%);padding:8px 16px;' +
    'background:rgba(0,0,0,.75);color:#fff;font:16px sans-serif;border-radius:6px;pointer-events:none;' +
    'z-index:2147483647;opacity:0;transition:opacity .25s;';
  document.documentElement.appendChild(toastEl);
  var toastT;
  function toast(msg) {
    toastEl.textContent = msg; toastEl.style.opacity = 1;
    clearTimeout(toastT); toastT = setTimeout(function () { toastEl.style.opacity = 0; }, 1800);
  }

  function place() {
    cur.style.transform = 'translate(' + (x - 2) + 'px,' + (y - 2) + 'px)' + (pressed ? ' scale(.88)' : '');
  }
  function show(v) { shown = v; cur.style.display = v ? 'block' : 'none'; if (v) place(); }

  // ---- real mouse -> show cursor ----
  document.addEventListener('mousemove', function (e) {
    if (!e.isTrusted) return;
    x = e.clientX; y = e.clientY;
    if (virtual) virtual = false;       // real mouse takes over
    show(true);
  }, true);
  document.addEventListener('mousedown', function (e) { if (e.isTrusted) { pressed = true; place(); } }, true);
  document.addEventListener('mouseup', function (e) { if (e.isTrusted) { pressed = false; place(); } }, true);
  document.documentElement.addEventListener('mouseleave', function () { if (!virtual) show(false); });

  // ---- keyboard navigation -> hide cursor (like Minecraft) ----
  var NAV = { 9: 1, 13: 1, 27: 1, 32: 1, 37: 1, 38: 1, 39: 1, 40: 1 };
  document.addEventListener('keydown', function (e) {
    if (e.isTrusted && NAV[e.keyCode] && !virtual) show(false);
  }, true);

  // ---- gamepad ----
  var real = navigator.getGamepads ? navigator.getGamepads.bind(navigator) : function () { return []; };
  // While the virtual cursor is on, the game sees no gamepad (prevents double input).
  try { navigator.getGamepads = function () { return virtual ? [] : real(); }; } catch (err) {}

  function fire(type, btn, buttons) {
    var t = document.elementFromPoint(x, y) || document.body;
    var init = { bubbles: true, cancelable: true, view: window, clientX: x, clientY: y,
                 screenX: x, screenY: y, button: btn, buttons: buttons,
                 pointerId: 1, pointerType: 'mouse', isPrimary: true };
    try {
      if (window.PointerEvent && type.indexOf('pointer') === 0) t.dispatchEvent(new PointerEvent(type, init));
      else t.dispatchEvent(new MouseEvent(type, init));
    } catch (err) {}
    return t;
  }
  function scrollAt(dy) {
    var n = document.elementFromPoint(x, y);
    while (n && n !== document.body) {
      var s = getComputedStyle(n);
      if ((s.overflowY === 'auto' || s.overflowY === 'scroll') && n.scrollHeight > n.clientHeight) { n.scrollTop += dy; return; }
      n = n.parentElement;
    }
    window.scrollBy(0, dy);
  }

  var prev = {}, last = performance.now();
  function edge(p, i) {
    var now = !!(p.buttons[i] && p.buttons[i].pressed), was = !!prev[i];
    prev[i] = now;
    return now !== was ? (now ? 'down' : 'up') : null;
  }
  function dz(v) { return Math.abs(v) < DEAD ? 0 : v; }

  function tick(t) {
    requestAnimationFrame(tick);
    var dt = Math.min(0.05, (t - last) / 1000); last = t;
    var list = real() || [], p = null, i;
    for (i = 0; i < list.length; i++) if (list[i] && list[i].connected) { p = list[i]; break; }
    if (!p) return;

    var active = false;
    for (i = 0; i < p.buttons.length; i++) if (p.buttons[i].pressed) active = true;
    for (i = 0; i < p.axes.length; i++) if (Math.abs(p.axes[i]) > 0.5) active = true;
    if (active && !virtual && shown) show(false);   // controller in use -> hide mouse cursor

    // View/Back (8) toggles controller-driven cursor
    if (edge(p, 8) === 'down') {
      virtual = !virtual;
      show(virtual);
      toast(virtual ? 'Pointer mode ON  (R-stick move, A click, X right-click, L-stick scroll)'
                    : 'Pointer mode OFF');
    }
    var a = edge(p, 0), xb = edge(p, 2);
    if (!virtual) return;

    var ax = dz(p.axes[2] || 0), ay = dz(p.axes[3] || 0);
    if (ax || ay) {
      x = Math.max(0, Math.min(window.innerWidth - 1, x + ax * SPEED * dt));
      y = Math.max(0, Math.min(window.innerHeight - 1, y + ay * SPEED * dt));
      place(); fire('pointermove', 0, 0); fire('mousemove', 0, 0);
    }
    var sy = dz(p.axes[1] || 0);
    if (sy) scrollAt(sy * 900 * dt);

    if (a === 'down') { pressed = true; place(); fire('pointerdown', 0, 1); var tg = fire('mousedown', 0, 1); if (tg.focus) tg.focus(); }
    if (a === 'up')   { pressed = false; place(); fire('pointerup', 0, 0); fire('mouseup', 0, 0); fire('click', 0, 0); }
    if (xb === 'down') { fire('pointerdown', 2, 2); fire('mousedown', 2, 2); }
    if (xb === 'up')   { fire('pointerup', 2, 0); fire('mouseup', 2, 0); fire('contextmenu', 2, 0); }
  }
  requestAnimationFrame(tick);
})();
