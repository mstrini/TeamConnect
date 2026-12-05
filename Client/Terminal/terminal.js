// Bridges xterm.js and TeamConnect: output arrives via WebView2 messages, input and resizes go back to the host.
(async function () {
  "use strict";
  const themes = {
    dark: { background: "#12151b", foreground: "#d6dce6", cursor: "#8fb4ff", selectionBackground: "#34446a" },
    light: { background: "#ffffff", foreground: "#1f2328", cursor: "#3a5db5", selectionBackground: "#cdd9f6" }
  };
  const params = new URLSearchParams(location.search);
  const themeName = params.get("theme") === "light" ? "light" : "dark";
  document.body.style.background = themes[themeName].background;

  // Font size: Ctrl+mouse wheel, Ctrl+Plus/Minus, Ctrl+0 resets. Remembered for the next terminals.
  const defaultFontSize = 14, minimumFontSize = 8, maximumFontSize = 36;
  const storedFontSize = parseInt(localStorage.getItem("fontSize") || "", 10);
  const initialFontSize = storedFontSize >= minimumFontSize && storedFontSize <= maximumFontSize ? storedFontSize : defaultFontSize;

  // The bundled font must be loaded before xterm.js measures the character cell.
  try {
    await Promise.all([
      document.fonts.load(`400 ${initialFontSize}px 'JetBrains Mono'`),
      document.fonts.load(`700 ${initialFontSize}px 'JetBrains Mono'`)
    ]);
  } catch (e) { /* falls back to the next font */ }

  const TerminalType = window.Terminal.Terminal || window.Terminal;
  const term = new TerminalType({
    fontFamily: "'JetBrains Mono', 'Cascadia Mono', Consolas, monospace",
    fontSize: initialFontSize,
    lineHeight: 1.15,
    cursorBlink: true,
    scrollback: 10000,
    allowProposedApi: false,
    theme: themes[themeName]
  });
  const fit = new window.FitAddon.FitAddon();
  term.loadAddon(fit);
  term.open(document.getElementById("terminal"));

  const host = window.chrome.webview;
  const send = (message) => host.postMessage(message);

  function fitAndReport() {
    try { fit.fit(); } catch (e) { /* not visible yet */ }
    send({ type: "resize", cols: term.cols, rows: term.rows });
  }

  function setFontSize(size) {
    size = Math.max(minimumFontSize, Math.min(maximumFontSize, size));
    if (size === term.options.fontSize) return;
    term.options.fontSize = size;
    if (size === defaultFontSize) localStorage.removeItem("fontSize"); else localStorage.setItem("fontSize", String(size));
    fitAndReport();
  }

  term.onData((data) => send({ type: "input", data: data }));
  term.onTitleChange((title) => send({ type: "title", text: title }));

  // Copy / paste go through the host clipboard. Ctrl+Shift+C/V like other terminals; Ctrl+C copies when text is
  // selected, otherwise it is sent as interrupt. Right-click copies the selection or pastes.
  term.attachCustomKeyEventHandler((event) => {
    if (event.type !== "keydown") return true;
    const key = event.key.toLowerCase();
    if (event.ctrlKey && !event.altKey && (key === "+" || key === "=" || event.code === "NumpadAdd")) {
      setFontSize(term.options.fontSize + 1);
      return false;
    }
    if (event.ctrlKey && !event.altKey && (key === "-" || event.code === "NumpadSubtract")) {
      setFontSize(term.options.fontSize - 1);
      return false;
    }
    if (event.ctrlKey && !event.altKey && !event.shiftKey && (key === "0" || event.code === "Numpad0")) {
      setFontSize(defaultFontSize);
      return false;
    }
    if (event.ctrlKey && event.shiftKey && key === "c") {
      if (term.hasSelection()) send({ type: "copy", text: term.getSelection() });
      return false;
    }
    if ((event.ctrlKey && event.shiftKey && key === "v") || (event.shiftKey && event.key === "Insert")) {
      send({ type: "paste" });
      return false;
    }
    if (event.ctrlKey && !event.shiftKey && key === "c" && term.hasSelection()) {
      send({ type: "copy", text: term.getSelection() });
      term.clearSelection();
      return false;
    }
    if (event.ctrlKey && !event.shiftKey && key === "v") {
      send({ type: "paste" });
      return false;
    }
    if (event.key === "F11") {
      send({ type: "fullscreen" });
      return false;
    }
    return true;
  });
  document.addEventListener("keydown", (event) => {
    const key = event.key.toLowerCase();
    if (event.key === "F11" || (event.ctrlKey && (key === "v" || key === "+" || key === "=" || key === "-" || key === "0")))
      event.preventDefault();
  });
  // Capture phase, so xterm.js does not scroll while zooming.
  document.addEventListener("wheel", (event) => {
    if (!event.ctrlKey) return;
    event.preventDefault();
    event.stopPropagation();
    if (event.deltaY !== 0) setFontSize(term.options.fontSize + (event.deltaY < 0 ? 1 : -1));
  }, { capture: true, passive: false });
  document.addEventListener("contextmenu", (event) => {
    event.preventDefault();
    if (term.hasSelection()) {
      send({ type: "copy", text: term.getSelection() });
      term.clearSelection();
    } else {
      send({ type: "paste" });
    }
  });

  host.addEventListener("message", (event) => {
    const message = event.data;
    if (!message || typeof message !== "object") return;
    switch (message.type) {
      case "output": term.write(message.data); break;
      case "paste": term.paste(message.data); break;
      case "focus": term.focus(); break;
      case "fit": fitAndReport(); break;
      case "theme": {
        const theme = themes[message.name === "light" ? "light" : "dark"];
        term.options.theme = theme;
        document.body.style.background = theme.background;
        break;
      }
    }
  });

  new ResizeObserver(() => fitAndReport()).observe(document.getElementById("terminal"));
  fit.fit();
  term.focus();
  send({ type: "ready", cols: term.cols, rows: term.rows });
})();
