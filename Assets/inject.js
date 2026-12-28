// Xbox host bridge: expose the console controller as a standard Gamepad,
// and forward keys the WebView sometimes misses. The game already has its
// own controller support, so this only fills gaps.
(function () {
  if (window.__ygoXbox) return;
  window.__ygoXbox = true;

  var hostPad = null;
  var nativeGet = navigator.getGamepads ? navigator.getGamepads.bind(navigator) : function () { return []; };

  function button(pressed, value) {
    return { pressed: !!pressed, touched: !!pressed || value > 0, value: value || (pressed ? 1 : 0) };
  }

  function makePad(state) {
    if (!state) return null;
    var buttons = [];
    var i;
    for (i = 0; i < 16; i++) {
      var on = !!(state.b & (1 << i));
      var value = on ? 1 : 0;
      if (i === 6) value = state.lt || 0;
      if (i === 7) value = state.rt || 0;
      buttons.push(button(i === 6 ? value > 0.5 : i === 7 ? value > 0.5 : on, value));
    }
    return {
      id: "Xbox Controller (STANDARD GAMEPAD)",
      index: 0,
      connected: true,
      mapping: "standard",
      timestamp: performance.now(),
      axes: [state.lx || 0, state.ly || 0, state.rx || 0, state.ry || 0],
      buttons: buttons
    };
  }

  window.__xboxPad = function (state) {
    hostPad = makePad(state);
  };

  try {
    navigator.getGamepads = function () {
      var real = nativeGet() || [];
      for (var i = 0; i < real.length; i++) {
        if (real[i] && real[i].connected) return real;
      }
      return hostPad ? [hostPad] : real;
    };
  } catch (err) {}

  window.__ygoKey = function (type, key, keyCode) {
    try {
      var ev = new KeyboardEvent(type, { key: key, keyCode: keyCode, which: keyCode, bubbles: true, cancelable: true });
      (document.activeElement || document.body || document).dispatchEvent(ev);
    } catch (err) {}
  };
})();
