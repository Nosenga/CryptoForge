// Decorative candle canvases removed: CryptoForge now uses the TradeForge shell
// (see tradeforge-shell.js). Live prices and the optional command palette stay.
(() => {
  const elementsBySymbol = new Map();
  document.querySelectorAll('[data-symbol]').forEach(element => {
    const symbol = element.dataset.symbol;
    if (!elementsBySymbol.has(symbol)) elementsBySymbol.set(symbol, []);
    elementsBySymbol.get(symbol).push(element);
  });
  if (!elementsBySymbol.size) return;

  if (!window.signalR) {
    console.error('[SignalR] Client library is unavailable.');
    return;
  }

  const connection = new window.signalR.HubConnectionBuilder()
    .withUrl('/tradingHub')
    .withAutomaticReconnect()
    .build();

  connection.on('MarketUpdate', prices => {
    if (!prices || typeof prices !== 'object') return;

    for (const [symbol, price] of Object.entries(prices)) {
      const elements = elementsBySymbol.get(symbol);
      const numericPrice = Number(price);
      if (!elements || !Number.isFinite(numericPrice)) continue;

      const formattedPrice = '$' + numericPrice.toLocaleString(undefined, {
        minimumFractionDigits: 2,
        maximumFractionDigits: 2
      });
      elements.forEach(element => {
        element.textContent = formattedPrice;
      });
    }
  });

  connection.onreconnecting(error => {
    console.warn('[SignalR] Reconnecting to live market feed.', error);
  });
  connection.onreconnected(() => {
    console.info('[SignalR] Reconnected to live market feed.');
  });

  connection.start()
    .then(() => console.info('[SignalR] Connected to live market feed.'))
    .catch(error => console.error('[SignalR] Connection failed:', error));
})();

(() => {
  const palette = document.getElementById('pal');
  const input = document.getElementById('pin');
  const list = document.getElementById('pl');
  const button = document.getElementById('kbd');
  if (!palette || !input || !list || !button) return;

  const items = Array.from(list.querySelectorAll('li'));
  function filterItems() {
    const query = input.value.trim().toLowerCase();
    items.forEach(item => {
      item.hidden = !item.textContent.toLowerCase().includes(query);
    });
  }
  function openPalette() {
    palette.hidden = false;
    input.value = '';
    filterItems();
    input.focus();
  }
  button.addEventListener('click', openPalette);
  input.addEventListener('input', filterItems);
  palette.addEventListener('click', event => {
    if (event.target === palette) palette.hidden = true;
  });
  list.addEventListener('click', () => { palette.hidden = true; });
  document.addEventListener('keydown', event => {
    if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k') {
      event.preventDefault();
      palette.hidden ? openPalette() : (palette.hidden = true);
    } else if (event.key === 'Escape') {
      palette.hidden = true;
    }
  });
})();