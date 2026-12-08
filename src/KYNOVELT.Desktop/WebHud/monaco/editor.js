(() => {
  'use strict';

  const EXT_LANGUAGE_MAP = {
    '.cs': 'csharp',
    '.csx': 'csharp',
    '.ts': 'typescript',
    '.mts': 'typescript',
    '.cts': 'typescript',
    '.tsx': 'typescript',
    '.js': 'javascript',
    '.mjs': 'javascript',
    '.cjs': 'javascript',
    '.jsx': 'javascript',
    '.html': 'html',
    '.htm': 'html',
    '.css': 'css',
    '.scss': 'scss',
    '.less': 'less',
    '.json': 'json',
    '.jsonc': 'json',
    '.py': 'python',
    '.pyw': 'python',
    '.md': 'markdown',
    '.markdown': 'markdown',
    '.xaml': 'xml',
    '.axaml': 'xml',
    '.xml': 'xml',
    '.csproj': 'xml',
    '.slnx': 'xml',
    '.props': 'xml',
    '.targets': 'xml',
    '.config': 'xml',
    '.svg': 'xml',
    '.ps1': 'powershell',
    '.psm1': 'powershell',
    '.sh': 'shell',
    '.bash': 'shell',
    '.yaml': 'yaml',
    '.yml': 'yaml',
    '.sql': 'sql',
    '.bat': 'bat',
    '.cmd': 'bat',
    '.txt': 'plaintext',
    '.log': 'plaintext'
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

  function inferLanguage(pathOrLang, explicitLanguage) {
    if (explicitLanguage && typeof explicitLanguage === 'string' && explicitLanguage.trim()) {
      const normalized = explicitLanguage.trim().toLowerCase();
      if (normalized === 'xaml' || normalized === 'axaml') return 'xml';
      if (normalized === 'c#') return 'csharp';
      if (normalized === 'js') return 'javascript';
      if (normalized === 'ts') return 'typescript';
      if (normalized === 'py') return 'python';
      if (normalized === 'md') return 'markdown';
      return normalized;
    }
    if (typeof pathOrLang !== 'string' || !pathOrLang) return 'plaintext';
    const lower = pathOrLang.trim().toLowerCase();
    const dotIdx = lower.lastIndexOf('.');
    if (dotIdx >= 0) {
      const ext = lower.slice(dotIdx);
      if (Object.prototype.hasOwnProperty.call(EXT_LANGUAGE_MAP, ext)) {
        return EXT_LANGUAGE_MAP[ext];
      }
    }
    return 'plaintext';
  }

  const codeHost = document.getElementById('code-host');
  const diffHost = document.getElementById('diff-host');
  const diffHeader = document.getElementById('diff-header');
  const diffOrigLabelEl = document.getElementById('diff-original-label');
  const diffModLabelEl = document.getElementById('diff-modified-label');
  const diffToggleBtn = document.getElementById('diff-toggle-btn');
  const loadingBanner = document.getElementById('loading-banner');

  const state = {
    ready: false,
    mode: 'editor',
    currentPath: 'untitled.txt',
    readOnly: true,
    fontSize: 13,
    sideBySide: true,
    monaco: null,
    codeEditor: null,
    diffEditor: null,
    codeModel: null,
    diffOrigModel: null,
    diffModModel: null,
    suppressChangeEvent: false,
    changeTimer: 0,
    pendingActions: []
  };

  function defineHudTheme(monaco) {
    monaco.editor.defineTheme('kynovelt-hud-dark', {
      base: 'vs-dark',
      inherit: true,
      rules: [
        { token: 'comment', foreground: '5A7D8F', fontStyle: 'italic' },
        { token: 'keyword', foreground: '00E5FF' },
        { token: 'type', foreground: '59DFCA' },
        { token: 'string', foreground: 'A7F3D0' },
        { token: 'number', foreground: 'FBBF24' },
        { token: 'tag', foreground: '38BDF8' },
        { token: 'attribute.name', foreground: '67E8F9' },
        { token: 'attribute.value', foreground: 'A7F3D0' }
      ],
      colors: {
        'editor.background': '#07111A',
        'editor.foreground': '#E6F4F8',
        'editorGutter.background': '#050C12',
        'editorLineNumber.foreground': '#4B6B7C',
        'editorLineNumber.activeForeground': '#00E5FF',
        'editorCursor.foreground': '#00E5FF',
        'editor.selectionBackground': '#00E5FF38',
        'editor.inactiveSelectionBackground': '#38BDF822',
        'editor.lineHighlightBackground': '#0D1F2D',
        'editor.lineHighlightBorder': '#133044',
        'editorIndentGuide.background1': '#152A38',
        'editorIndentGuide.activeBackground1': '#00E5FF55',
        'editorWidget.background': '#0B1926',
        'editorWidget.border': '#00E5FF44',
        'diffEditor.insertedTextBackground': '#10B98126',
        'diffEditor.removedTextBackground': '#EF444426',
        'diffEditor.insertedLineBackground': '#10B9811A',
        'diffEditor.removedLineBackground': '#EF44441A',
        'scrollbarSlider.background': '#00E5FF30',
        'scrollbarSlider.hoverBackground': '#00E5FF55',
        'scrollbarSlider.activeBackground': '#00E5FF80'
      }
    });
  }

  function setMode(mode) {
    state.mode = mode === 'diff' ? 'diff' : 'editor';
    const isDiff = state.mode === 'diff';
    codeHost.classList.toggle('hidden', isDiff);
    diffHost.classList.toggle('hidden', !isDiff);
    diffHeader.classList.toggle('visible', isDiff);
    if (state.ready) {
      layout();
      postWebViewMessage({ type: 'modeChanged', mode: state.mode });
    }
  }

  function layout() {
    if (!state.ready) return;
    if (state.mode === 'diff' && state.diffEditor) {
      state.diffEditor.layout();
    } else if (state.codeEditor) {
      state.codeEditor.layout();
    }
  }

  function disposeDiffModels() {
    if (state.diffEditor) {
      state.diffEditor.setModel(null);
    }
    if (state.diffOrigModel) {
      state.diffOrigModel.dispose();
      state.diffOrigModel = null;
    }
    if (state.diffModModel) {
      state.diffModModel.dispose();
      state.diffModModel = null;
    }
  }

  function runOrQueue(fn) {
    if (state.ready) {
      fn();
    } else {
      state.pendingActions.push(fn);
    }
  }

  function openFile(path, content, language) {
    runOrQueue(() => {
      const monaco = state.monaco;
      const resolvedPath = typeof path === 'string' && path.trim() ? path.trim() : 'untitled.txt';
      const resolvedText = typeof content === 'string' ? content : '';
      const resolvedLang = inferLanguage(resolvedPath, language);
      state.currentPath = resolvedPath;

      setMode('editor');

      const targetUri = monaco.Uri.parse(`inmemory://kynovelt/${encodeURIComponent(resolvedPath)}`);
      let model = monaco.editor.getModel(targetUri);

      state.suppressChangeEvent = true;
      try {
        if (!model) {
          if (state.codeModel && state.codeModel !== model) {
            state.codeEditor.setModel(null);
            state.codeModel.dispose();
          }
          model = monaco.editor.createModel(resolvedText, resolvedLang, targetUri);
        } else {
          if (model.getValue() !== resolvedText) {
            model.setValue(resolvedText);
          }
          monaco.editor.setModelLanguage(model, resolvedLang);
        }
        state.codeModel = model;
        state.codeEditor.setModel(model);
        state.codeEditor.setScrollTop(0);
        state.codeEditor.setPosition({ lineNumber: 1, column: 1 });
        layout();
      } finally {
        state.suppressChangeEvent = false;
      }
    });
  }

  function getContent() {
    if (!state.ready) return '';
    if (state.mode === 'diff' && state.diffModModel) {
      return state.diffModModel.getValue();
    }
    return state.codeModel ? state.codeModel.getValue() : '';
  }

  function showDiff(original, modified, originalLabel, modifiedLabel, language) {
    runOrQueue(() => {
      const monaco = state.monaco;
      const origText = typeof original === 'string' ? original : '';
      const modText = typeof modified === 'string' ? modified : '';
      const origLabel = typeof originalLabel === 'string' && originalLabel ? originalLabel : 'Original';
      const modLabel = typeof modifiedLabel === 'string' && modifiedLabel ? modifiedLabel : 'Modified';
      const resolvedLang = inferLanguage(modLabel || origLabel, language);

      diffOrigLabelEl.textContent = origLabel;
      diffOrigLabelEl.title = origLabel;
      diffModLabelEl.textContent = modLabel;
      diffModLabelEl.title = modLabel;
      diffToggleBtn.textContent = state.sideBySide ? 'Inline' : 'Side-by-Side';

      setMode('diff');
      disposeDiffModels();

      const stamp = Date.now();
      state.diffOrigModel = monaco.editor.createModel(
        origText,
        resolvedLang,
        monaco.Uri.parse(`inmemory://kynovelt-diff/orig-${stamp}`)
      );
      state.diffModModel = monaco.editor.createModel(
        modText,
        resolvedLang,
        monaco.Uri.parse(`inmemory://kynovelt-diff/mod-${stamp}`)
      );
      state.diffEditor.setModel({
        original: state.diffOrigModel,
        modified: state.diffModModel
      });
      layout();
    });
  }

  function setReadOnly(flag) {
    state.readOnly = Boolean(flag);
    runOrQueue(() => {
      state.codeEditor.updateOptions({ readOnly: state.readOnly });
      state.diffEditor.updateOptions({ readOnly: state.readOnly });
    });
  }

  function setFontSize(size) {
    const numeric = Number(size);
    if (!Number.isFinite(numeric)) return state.fontSize;
    state.fontSize = Math.max(10, Math.min(28, Math.round(numeric)));
    runOrQueue(() => {
      state.codeEditor.updateOptions({ fontSize: state.fontSize });
      state.diffEditor.updateOptions({ fontSize: state.fontSize });
      layout();
    });
    return state.fontSize;
  }

  function setRenderSideBySide(sideBySide) {
    state.sideBySide = Boolean(sideBySide);
    diffToggleBtn.textContent = state.sideBySide ? 'Inline' : 'Side-by-Side';
    runOrQueue(() => {
      state.diffEditor.updateOptions({ renderSideBySide: state.sideBySide });
      layout();
    });
  }

  function revealLine(lineNumber) {
    const line = Math.max(1, Number(lineNumber) || 1);
    runOrQueue(() => {
      if (state.mode === 'editor' && state.codeEditor) {
        state.codeEditor.revealLineInCenter(line);
        state.codeEditor.setPosition({ lineNumber: line, column: 1 });
        state.codeEditor.focus();
      }
    });
  }

  diffToggleBtn.addEventListener('click', () => {
    setRenderSideBySide(!state.sideBySide);
  });

  function initMonaco() {
    if (typeof window.require !== 'function') {
      loadingBanner.textContent = 'MONACO LOADER UNAVAILABLE';
      return;
    }

    window.require.config({ paths: { vs: './vs' } });
    window.require(['vs/editor/editor.main'], (monacoModule) => {
      const monaco = window.monaco || monacoModule;
      state.monaco = monaco;
      defineHudTheme(monaco);

      state.codeEditor = monaco.editor.create(codeHost, {
        value: '',
        language: 'plaintext',
        theme: 'kynovelt-hud-dark',
        fontFamily: "'Cascadia Mono', 'Cascadia Code', 'Consolas', monospace",
        fontSize: state.fontSize,
        lineHeight: 20,
        automaticLayout: true,
        minimap: { enabled: true },
        scrollBeyondLastLine: false,
        smoothScrolling: true,
        cursorBlinking: 'smooth',
        renderWhitespace: 'selection',
        bracketPairColorization: { enabled: true },
        readOnly: state.readOnly
      });

      state.diffEditor = monaco.editor.createDiffEditor(diffHost, {
        theme: 'kynovelt-hud-dark',
        fontFamily: "'Cascadia Mono', 'Cascadia Code', 'Consolas', monospace",
        fontSize: state.fontSize,
        lineHeight: 20,
        automaticLayout: true,
        renderSideBySide: state.sideBySide,
        readOnly: state.readOnly,
        scrollBeyondLastLine: false
      });

      state.codeEditor.onDidChangeModelContent(() => {
        if (state.suppressChangeEvent || !state.codeModel) return;
        if (state.changeTimer) window.clearTimeout(state.changeTimer);
        state.changeTimer = window.setTimeout(() => {
          state.changeTimer = 0;
          if (!state.codeModel) return;
          postWebViewMessage({
            type: 'contentChanged',
            path: state.currentPath,
            content: state.codeModel.getValue(),
            versionId: state.codeModel.getVersionId()
          });
        }, 140);
      });

      state.codeEditor.onDidChangeCursorPosition((event) => {
        if (!event || !event.position) return;
        postWebViewMessage({
          type: 'cursorChanged',
          path: state.currentPath,
          lineNumber: event.position.lineNumber,
          column: event.position.column
        });
      });

      state.codeEditor.addCommand(monaco.KeyMod.CtrlCmd | monaco.KeyCode.KeyS, () => {
        postWebViewMessage({
          type: 'saveRequested',
          path: state.currentPath,
          content: getContent()
        });
      });

      state.ready = true;
      loadingBanner.classList.add('hidden');

      while (state.pendingActions.length > 0) {
        const fn = state.pendingActions.shift();
        try {
          fn();
        } catch {
          // Continue draining queued setup actions
        }
      }

      layout();
      postWebViewMessage({ type: 'ready', module: 'monaco' });
    });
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
      case 'openFile':
        if (msg.readOnly !== undefined) setReadOnly(msg.readOnly);
        openFile(msg.path, msg.content, msg.language);
        break;
      case 'showDiff':
        if (msg.sideBySide !== undefined) setRenderSideBySide(msg.sideBySide);
        if (msg.readOnly !== undefined) setReadOnly(msg.readOnly);
        showDiff(msg.original, msg.modified, msg.originalLabel, msg.modifiedLabel, msg.language);
        break;
      case 'setReadOnly':
        setReadOnly(msg.readOnly);
        break;
      case 'setFontSize':
        setFontSize(msg.fontSize ?? msg.size);
        break;
      case 'revealLine':
        revealLine(msg.lineNumber);
        break;
      case 'requestContent':
        postWebViewMessage({
          type: 'contentResponse',
          path: state.currentPath,
          content: getContent()
        });
        break;
      case 'ping':
        postWebViewMessage({
          type: 'pong',
          ready: state.ready,
          mode: state.mode,
          path: state.currentPath,
          readOnly: state.readOnly
        });
        break;
      default:
        break;
    }
  }

  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener('message', onWebViewMessage);
  }

  window.addEventListener('resize', layout);

  window.kynoveltEditor = {
    openFile,
    getContent,
    showDiff,
    setReadOnly,
    setFontSize,
    setRenderSideBySide,
    revealLine,
    focus: () => {
      if (state.mode === 'diff' && state.diffEditor) {
        state.diffEditor.focus();
      } else if (state.codeEditor) {
        state.codeEditor.focus();
      }
    },
    getState: () => ({
      ready: state.ready,
      mode: state.mode,
      path: state.currentPath,
      readOnly: state.readOnly,
      fontSize: state.fontSize,
      sideBySide: state.sideBySide
    }),
    dispose: () => {
      if (window.chrome && window.chrome.webview) {
        window.chrome.webview.removeEventListener('message', onWebViewMessage);
      }
      disposeDiffModels();
      if (state.codeModel) state.codeModel.dispose();
      if (state.codeEditor) state.codeEditor.dispose();
      if (state.diffEditor) state.diffEditor.dispose();
    }
  };

  initMonaco();
})();
