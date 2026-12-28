// Xbox helpers. The game files stay unchanged.
// Written in ES5 for WebView2.
(function () {
  if (window.__ygoXbox) return;
  window.__ygoXbox = true;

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
    '.startup-choice button:focus{outline:4px solid #ffe58a !important;}';
  document.documentElement.appendChild(style);

  function padConnected() {
    var list = navigator.getGamepads ? navigator.getGamepads() : [];
    for (var i = 0; i < list.length; i++)
      if (list[i] && list[i].connected) return true;
    return false;
  }

  // Xbox also turns the D-pad and A/B into keyboard events. The game already
  // reads the controller, so those extra keys move the card wheel twice and
  // make it hard to land on one option.
  document.addEventListener('keydown', function (e) {
    if (!e.isTrusted) return;
    if (!padConnected()) return;
    var k = e.keyCode;
    if (k === 37 || k === 38 || k === 39 || k === 40 || k === 13 || k === 27) {
      e.stopImmediatePropagation();
      e.preventDefault();
    }
  }, true);
})();
