// Bridges xterm.js and TeamConnect: output arrives via WebView2 messages, input and resizes go back to the host.
(function () {
  "use strict";
  const themes = {
    dark: { background: "#12151b", foreground: "#d6dce6", cursor: "#8fb4ff", selectionBackground: "#34446a" },
    light: { background: "#ffffff", foreground: "#1f2328", cursor: "#3a5db5", selectionBackground: "#cdd9f6" }
  };
  const params = new URLSearchParams(location.search);
  const themeName = params.get("theme") === "light" ? "light" : "dark";
  document.body.style.background = themes[themeName].background;

  const TerminalType = window.Terminal.Terminal || window.Terminal;
  const term = new TerminalType({
    fontFamily: "'Cascadia Mono', 'Cascadia Code', Consolas, monospace",
    fontSize: 14,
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

  term.onData((data) => send({ type: "input", data: data }));
  term.onTitleChange((title) => send({ type: "title", text: title }));

  // Copy / paste go through the host clipboard. Ctrl+Shift+C/V like other terminals; Ctrl+C copies when text is
  // selected, otherwise it is sent as interrupt. Right-click copies the selection or pastes.
  term.attachCustomKeyEventHandler((event) => {
    if (event.type !== "keydown") return true;
    const key = event.key.toLowerCase();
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
    if (event.key === "F11" || (event.ctrlKey && event.key.toLowerCase() === "v")) event.preventDefault();
  });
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
    }
  });

  new ResizeObserver(() => fitAndReport()).observe(document.getElementById("terminal"));
  fit.fit();
  term.focus();
  send({ type: "ready", cols: term.cols, rows: term.rows });
})();
