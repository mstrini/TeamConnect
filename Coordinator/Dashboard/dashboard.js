// Read-only status page: loads /api/v1/catalog with the visitor's Windows credentials and refreshes it every
// 30 seconds while the page is visible, and right away when it becomes visible again.
// All data is inserted as text (never as HTML).
(function () {
  "use strict";
  const refreshMilliseconds = 30000;
  const statusOrder = ["Free", "InUse", "Reserved", "Offline", "Unknown"];
  const statusLabels = { Free: "Available", InUse: "In use", Reserved: "Reserved", Offline: "Offline", Unknown: "Status unknown" };

  const $ = (id) => document.getElementById(id);
  const foldersElement = $("folders"), summaryElement = $("summary"), errorElement = $("error");
  const emptyElement = $("empty"), updatedElement = $("updated"), filterElement = $("filter");

  let catalog = null;
  let loadedAt = 0;
  let attemptedAt = 0;
  let timer = 0;
  let loading = false;

  function element(tag, className, text) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined && text !== null) node.textContent = String(text);
    return node;
  }

  function normalizeStatus(status) {
    return statusOrder.includes(status) ? status : "Unknown";
  }

  function formatDuration(seconds) {
    seconds = Math.max(0, Math.floor(seconds));
    const days = Math.floor(seconds / 86400), hours = Math.floor(seconds % 86400 / 3600), minutes = Math.floor(seconds % 3600 / 60);
    if (days >= 1) return `${days}d ${hours}h`;
    if (hours >= 1) return `${hours}h ${minutes}m`;
    return `${minutes}m`;
  }

  function matches(machine, folderName, filter) {
    if (!filter) return true;
    const tags = machine.tags || [];
    if (filter.startsWith("#")) {
      const tagFilter = filter.slice(1).trim();
      return tagFilter.length === 0 || tags.some((tag) => tag.toLowerCase().includes(tagFilter));
    }
    const status = statusLabels[normalizeStatus(machine.status)];
    return [machine.name, machine.host, machine.connectedUser, machine.clientName, machine.reservationMessage, folderName, status, ...tags]
      .some((value) => (value || "").toLowerCase().includes(filter));
  }

  function renderSummary(machines) {
    summaryElement.replaceChildren();
    const counts = Object.fromEntries(statusOrder.map((status) => [status, 0]));
    machines.forEach((machine) => counts[normalizeStatus(machine.status)]++);
    const total = element("div", "stat");
    total.append(element("div", "value", machines.length), element("div", "label", "Shared desktops"));
    summaryElement.append(total);
    statusOrder.forEach((status) => {
      if (status === "Unknown" && counts.Unknown === 0) return;
      const stat = element("div", `stat status-${status}`);
      const label = element("div", "label");
      label.append(element("span", "dot"), document.createTextNode(statusLabels[status]));
      stat.append(element("div", "value", counts[status]), label);
      summaryElement.append(stat);
    });
  }

  function renderTile(machine, ageSeconds) {
    const status = normalizeStatus(machine.status);
    const tile = element("article", `tile status-${status}`);
    const head = element("div", "tile-head");
    const pill = element("span", "pill");
    pill.append(element("span", "dot"), document.createTextNode(statusLabels[status]));
    head.append(element("div", "name", machine.name || machine.host), pill);
    tile.append(head);
    if (machine.host && machine.host !== machine.name) tile.append(element("div", "host", machine.port && machine.port !== 3389 ? `${machine.host}:${machine.port}` : machine.host));

    if (machine.connectedUser) {
      const who = element("div", "detail");
      who.append(document.createTextNode(machine.connectedUser));
      if (machine.clientName) who.append(element("span", "muted", ` · from ${machine.clientName}`));
      tile.append(who);
      const times = [];
      if (machine.connectedSince) {
        const since = Date.parse(machine.connectedSince);
        if (!Number.isNaN(since)) times.push(`connected ${formatDuration((Date.now() - since) / 1000)}`);
      }
      if (typeof machine.idleSeconds === "number") times.push(`idle ${formatDuration(machine.idleSeconds + ageSeconds)}`);
      if (times.length) tile.append(element("div", "detail muted", times.join(" · ")));
    }

    if (machine.reservationMessage) {
      const note = element("div", "note");
      note.append(element("b", "", "Note: "), document.createTextNode(machine.reservationMessage));
      tile.append(note);
    }

    if (machine.tags && machine.tags.length) {
      const tags = element("div", "tags");
      machine.tags.forEach((tag) => {
        const chip = element("span", "tag", tag);
        chip.title = `Show only #${tag}`;
        chip.addEventListener("click", () => { filterElement.value = `#${tag}`; render(); });
        tags.append(chip);
      });
      tile.append(tags);
    }
    return tile;
  }

  function render() {
    if (!catalog) return;
    const filter = filterElement.value.trim().toLowerCase();
    const folders = catalog.folders || [];
    renderSummary(folders.flatMap((folder) => folder.machines || []));
    const ageSeconds = (Date.now() - loadedAt) / 1000;
    foldersElement.replaceChildren();
    let shown = 0;
    folders.forEach((folder) => {
      const machines = (folder.machines || [])
        .filter((machine) => matches(machine, folder.name, filter))
        .sort((a, b) => (a.name || a.host || "").localeCompare(b.name || b.host || "", undefined, { sensitivity: "base" }));
      if (machines.length === 0) return;
      shown += machines.length;
      const section = element("section", "folder");
      const head = element("div", "folder-head");
      head.append(element("h2", "", folder.name || folder.id), element("span", "count", `${machines.length} ${machines.length === 1 ? "desktop" : "desktops"}`));
      const grid = element("div", "grid");
      machines.forEach((machine) => grid.append(renderTile(machine, ageSeconds)));
      section.append(head, grid);
      foldersElement.append(section);
    });
    emptyElement.hidden = shown > 0;
    emptyElement.textContent = folders.length === 0
      ? "No shared desktops are available for your account."
      : "No shared desktops match the filter.";
  }

  function showError(text) {
    errorElement.textContent = text;
    errorElement.hidden = false;
    foldersElement.classList.add("stale");
  }

  async function load() {
    if (loading) return;
    loading = true;
    attemptedAt = Date.now();
    clearTimeout(timer);
    try {
      const response = await fetch("api/v1/catalog", { credentials: "same-origin", cache: "no-store", headers: { Accept: "application/json" } });
      if (response.status === 401 || response.status === 403) {
        showError("You are not signed in with a Windows account that may see shared desktops.");
      } else if (!response.ok) {
        showError(`The status could not be loaded (HTTP ${response.status}). Showing the last known state.`);
      } else {
        catalog = await response.json();
        loadedAt = Date.now();
        errorElement.hidden = true;
        foldersElement.classList.remove("stale");
        updatedElement.textContent = `Updated ${new Date(loadedAt).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit", second: "2-digit" })}`;
        render();
      }
    } catch (error) {
      showError("The Coordinator could not be reached. Showing the last known state.");
    } finally {
      loading = false;
      schedule();
    }
  }

  // Refresh only while visible; a hidden page waits and refreshes as soon as it is shown again.
  function schedule() {
    clearTimeout(timer);
    if (document.visibilityState === "visible")
      timer = setTimeout(load, Math.max(0, refreshMilliseconds - (Date.now() - attemptedAt)));
  }

  document.addEventListener("visibilitychange", () => {
    if (document.visibilityState !== "visible") { clearTimeout(timer); return; }
    schedule();
  });
  $("reload").addEventListener("click", load);
  filterElement.addEventListener("input", render);
  filterElement.addEventListener("keydown", (event) => { if (event.key === "Escape") { filterElement.value = ""; render(); } });

  load();
})();
