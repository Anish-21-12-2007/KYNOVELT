(() => {
  'use strict';

  const bundle = window.XtermBundle;
  if (!bundle || !bundle.Terminal) {
    throw new Error('XtermBundle is not loaded.');
  }

  const { Terminal, FitAddon, WebLinksAddon, SearchAddon } = bundle;

  const KYNOVELT_THEME = {
    background: '#07111A',
    foreground: '#E6F4F8',
    cursor: '#00E5FF',
    cursorAccent: '#07111A',
    selectionBackground: 'rgba(0, 229, 255, 0.24)',
    selectionForeground: '#FFFFFF',
    selectionInactiveBackground: 'rgba(56, 189, 248, 0.16)',
    black: '#050C12',
    red: '#EF4444',
    green: '#10B981',
    yellow: '#F59E0B',
    blue: '#38BDF8',
    magenta: '#A78BFA',
    cyan: '#00E5FF',
    white: '#D5E7EE',
    brightBlack: '#4B6B7C',
    brightRed: '#F87171',
    brightGreen: '#34D399',
    brightYellow: '#FBBF24',
    brightBlue: '#7DD3FC',
    brightMagenta: '#C4B5FD',
    brightCyan: '#67E8F9',
    brightWhite: '#F8FAFC'
  };

  function postWebViewMessage(payload) {
    try {
      if (window.chrome && window.chrome.webview && typeof window.chrome.webview.postMessage === 'function') {
        window.chrome.webview.postMessage(payload);
      }
    } catch {
      // Ignore outside WebView2
    }
  }

  const container = document.getElementById('terminal-container');
  const searchBar = document.getElementById('search-bar');
  const searchInput = document.getElementById('search-input');
  const searchPrevBtn = document.getElementById('search-prev');
  const searchNextBtn = document.getElementById('search-next');
  const searchCloseBtn = document.getElementById('search-close');

  const terminal = new Terminal({
    theme: KYNOVELT_THEME,
    fontFamily: "'Cascadia Mono', 'Cascadia Code', 'Consolas', 'Courier New', monospace",
    fontSize: 13,
    lineHeight: 1.22,
    letterSpacing: 0,
    cursorBlink: true,
    cursorStyle: 'block',
    scrollback: 5000,
    allowProposedApi: false,
    convertEol: false,
    disableStdin: true,
    macOptionIsMeta: false
  });

  const fitAddon = new FitAddon();
  const searchAddon = new SearchAddon();
  const webLinksAddon = new WebLinksAddon((event, uri) => {
    if (event && typeof event.preventDefault === 'function') {
      event.preventDefault();
    }
    postWebViewMessage({ type: 'link', url: uri });
  });

  terminal.loadAddon(fitAddon);
  terminal.loadAddon(searchAddon);
  terminal.loadAddon(webLinksAddon);
  terminal.open(container);

  let lastCols = 0;
  let lastRows = 0;
  let resizeTimer = 0;

  function performFit(notifyHost = true) {
    try {
      fitAddon.fit();
      if (notifyHost && (terminal.cols !== lastCols || terminal.rows !== lastRows)) {
        lastCols = terminal.cols;
        lastRows = terminal.rows;
        postWebViewMessage({ type: 'resize', cols: terminal.cols, rows: terminal.rows });
      }
    } catch {
      // Ignore layout fit while container is zero-sized
    }
  }

  function scheduleFit() {
    if (resizeTimer) window.clearTimeout(resizeTimer);
    resizeTimer = window.setTimeout(() => {
      resizeTimer = 0;
      performFit(true);
    }, 32);
  }

  performFit(false);
  lastCols = terminal.cols;
  lastRows = terminal.rows;

  terminal.onData((data) => {
    if (!terminal.options.disableStdin) postWebViewMessage({ type: 'input', data });
  });

  terminal.onResize(({ cols, rows }) => {
    lastCols = cols;
    lastRows = rows;
    postWebViewMessage({ type: 'resize', cols, rows });
  });

  terminal.onTitleChange((title) => {
    postWebViewMessage({ type: 'title', title });
  });

  function openSearch() {
    searchBar.classList.add('open');
    searchInput.focus();
    searchInput.select();
  }

  function closeSearch() {
    searchBar.classList.remove('open');
    if (typeof searchAddon.clearDecorations === 'function') {
      searchAddon.clearDecorations();
    }
    terminal.focus();
  }

  terminal.attachCustomKeyEventHandler((event) => {
    if (event.type !== 'keydown') return true;
    const ctrlOrCmd = event.ctrlKey || event.metaKey;
    if (ctrlOrCmd && event.key.toLowerCase() === 'f') {
      event.preventDefault();
      openSearch();
      return false;
    }
    if (event.key === 'Escape' && searchBar.classList.contains('open')) {
      event.preventDefault();
      closeSearch();
      return false;
    }
    return true;
  });

  searchInput.addEventListener('keydown', (event) => {
    if (event.key === 'Enter') {
      event.preventDefault();
      if (event.shiftKey) {
        searchAddon.findPrevious(searchInput.value);
      } else {
        searchAddon.findNext(searchInput.value);
      }
    } else if (event.key === 'Escape') {
      event.preventDefault();
      closeSearch();
    }
  });

  searchInput.addEventListener('input', () => {
    if (searchInput.value) {
      searchAddon.findNext(searchInput.value, { incremental: true });
    } else if (typeof searchAddon.clearDecorations === 'function') {
      searchAddon.clearDecorations();
    }
  });

  searchPrevBtn.addEventListener('click', () => searchAddon.findPrevious(searchInput.value));
  searchNextBtn.addEventListener('click', () => searchAddon.findNext(searchInput.value));
  searchCloseBtn.addEventListener('click', closeSearch);

  window.addEventListener('resize', scheduleFit);
  if (typeof ResizeObserver !== 'undefined') {
    const observer = new ResizeObserver(scheduleFit);
    observer.observe(container);
  }

  function write(data) {
    if (typeof data === 'string' && data.length > 0) {
      terminal.write(data);
    }
  }

  function writeln(data) {
    terminal.writeln(typeof data === 'string' ? data : '');
  }

  function clear() {
    terminal.clear();
  }

  function reset() {
    terminal.reset();
  }

  function setFontSize(size) {
    const numeric = Number(size);
    if (!Number.isFinite(numeric)) return terminal.options.fontSize;
    const clamped = Math.max(9, Math.min(28, Math.round(numeric)));
    terminal.options.fontSize = clamped;
    performFit(true);
    return clamped;
  }

  function getDimensions() {
    return { cols: terminal.cols, rows: terminal.rows };
  }

  function onWebViewMessage(event) {
    let msg = event && event.data;
    if (typeof msg === 'string') {
      try {
        msg = JSON.parse(msg);
      } catch {
        return;
      }
    }
    if (!msg || typeof msg !== 'object') return;
    switch (msg.type) {
      case 'inputEnabled':
        terminal.options.disableStdin = msg.enabled !== true;
        break;
      case 'write':
        write(msg.data);
        break;
      case 'writeln':
        writeln(msg.data);
        break;
      case 'clear':
        clear();
        break;
      case 'reset':
        reset();
        break;
      case 'setFontSize':
        setFontSize(msg.fontSize ?? msg.size);
        break;
      case 'fit':
        performFit(true);
        break;
      case 'focus':
        terminal.focus();
        break;
      case 'find': {
        const opts = {
          caseSensitive: Boolean(msg.caseSensitive),
          regex: Boolean(msg.regex),
          wholeWord: Boolean(msg.wholeWord)
        };
        if (msg.direction === 'prev' || msg.direction === 'previous') {
          searchAddon.findPrevious(msg.query || '', opts);
        } else {
          searchAddon.findNext(msg.query || '', opts);
        }
        break;
      }
      case 'ping':
        postWebViewMessage({ type: 'pong', cols: terminal.cols, rows: terminal.rows });
        break;
      default:
        break;
    }
  }

  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener('message', onWebViewMessage);
  }

  window.kynoveltTerminal = {
    write,
    writeln,
    clear,
    reset,
    setFontSize,
    fit: () => performFit(true),
    focus: () => terminal.focus(),
    findNext: (query, options) => searchAddon.findNext(query, options),
    findPrevious: (query, options) => searchAddon.findPrevious(query, options),
    getSelection: () => terminal.getSelection(),
    getDimensions,
    dispose: () => {
      if (window.chrome && window.chrome.webview) {
        window.chrome.webview.removeEventListener('message', onWebViewMessage);
      }
      terminal.dispose();
    }
  };

  postWebViewMessage({
    type: 'ready',
    module: 'xterm',
    cols: terminal.cols,
    rows: terminal.rows
  });
})();
