// TradeForge shell behaviour for CryptoForge: mobile menu and the ambient
// sparkline from TradingForgeEnv/Frontend MarketBackdrop.tsx (decorative only).
(() => {
  const toggle = document.getElementById('tfMenuToggle');
  const menu = document.getElementById('tfMobileMenu');
  if (toggle && menu) {
    toggle.addEventListener('click', () => {
      const open = menu.hidden;
      menu.hidden = !open;
      toggle.setAttribute('aria-expanded', String(open));
    });
    menu.addEventListener('click', event => {
      if (event.target.closest('a')) {
        menu.hidden = true;
        toggle.setAttribute('aria-expanded', 'false');
      }
    });
  }

  const path = document.getElementById('tfAmbientPath');
  if (!path) return;
  const width = 300, height = 120;

  function generateSeries(length, start) {
    const points = [];
    let value = start ?? 100;
    for (let i = 0; i < length; i++) {
      value += (Math.random() - 0.5) * 8;
      value = Math.max(20, Math.min(180, value));
      points.push(value);
    }
    return points;
  }

  function buildPath(points) {
    const min = Math.min(...points), max = Math.max(...points);
    const range = max - min || 1, stepX = width / (points.length - 1);
    return points.map((p, i) => {
      const x = i * stepX, y = height - ((p - min) / range) * height;
      return `${i === 0 ? 'M' : 'L'} ${x.toFixed(2)} ${y.toFixed(2)}`;
    }).join(' ');
  }

  let points = generateSeries(40);
  path.setAttribute('d', buildPath(points));
  if (matchMedia('(prefers-reduced-motion: reduce)').matches) return;
  setInterval(() => {
    points = generateSeries(40, points[points.length - 1]);
    path.setAttribute('d', buildPath(points));
  }, 3000);
})();

// Background chart toggle (button.bgt in the navbar). forge-candles.js hides the
// canvases; this also hides the glow/grid layer and remembers the choice.
(() => {
  const btn = document.querySelector('.bgt');
  if (!btn) return;
  const KEY = 'cf-bg-off';
  if (localStorage.getItem(KEY) === '1') document.body.classList.add('cf-bg-off');
  btn.addEventListener('click', () => {
    const off = document.body.classList.toggle('cf-bg-off');
    localStorage.setItem(KEY, off ? '1' : '0');
  });
})();
