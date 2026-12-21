// Status page: loads /api/v1/catalog with the visitor's Windows credentials and refreshes it every 30 seconds while
// the page is visible, and right away when it becomes visible again. Reservation notes can be edited in place; the
// API checks the folder permission and records who changed the note.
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
  let reloadRequested = false;
  // The note being edited ({ folderId, machineId }); refreshes keep the data but do not redraw while it is open.
  let editing = null;
  const maximumNoteLength = 1000;
  const guidPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

  function element(tag, className, text) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined && text !== null) node.textContent = String(text);
    return node;
  }

  function normalizeStatus(status) {
    return statusOrder.includes(status) ? status : "Unknown";
  }

  // A Windows Server in use that still allows another remote session counts as available.
  function displayStatus(machine) {
    const status = normalizeStatus(machine.status);
    return status === "InUse" && machine.hasFreeSession ? "Free" : status;
  }

  // "1/2" for machines that allow more than one remote session (console sessions do not count there).
  function sessionUsage(machine) {
    const sessions = machine.sessions || [];
    if (!(machine.maxSessions >= 2) || sessions.length === 0) return "";
    return `${sessions.filter((session) => session.kind === "Rdp").length}/${machine.maxSessions}`;
  }

  function formatDuration(seconds) {
    seconds = Math.max(0, Math.floor(seconds));
    const days = Math.floor(seconds / 86400), hours = Math.floor(seconds % 86400 / 3600), minutes = Math.floor(seconds % 3600 / 60);
    if (days >= 1) return `${days}d ${hours}h`;
    if (hours >= 1) return `${hours}h ${minutes}m`;
    return `${minutes}m`;
  }

  function formatAt(milliseconds) {
    return new Date(milliseconds).toLocaleString(undefined, { dateStyle: "short", timeStyle: "short" });
  }

  function formatPointInTime(milliseconds) {
    return `${formatAt(milliseconds)} (${formatDuration((Date.now() - milliseconds) / 1000)} ago)`;
  }

  // As in the client: the tile shows the last (re)connect, because a user who takes over a disconnected session keeps
  // the old logon time, so the session length says little; it goes in the tooltip. Older Agents report only the logon.
  function connectionTimes(loggedOnAt, lastConnectedAt, idleSeconds, ageSeconds) {
    const since = loggedOnAt ? Date.parse(loggedOnAt) : NaN;
    const lastConnected = lastConnectedAt ? Date.parse(lastConnectedAt) : NaN;
    const shown = [];
    if (!Number.isNaN(lastConnected)) shown.push(`last connected ${formatDuration((Date.now() - lastConnected) / 1000)} ago`);
    else if (!Number.isNaN(since)) shown.push(`session ${formatDuration((Date.now() - since) / 1000)}`);
    if (typeof idleSeconds === "number") shown.push(`idle ${formatDuration(idleSeconds + ageSeconds)}`);
    const tooltip = [];
    if (!Number.isNaN(since)) tooltip.push(`Session: ${formatDuration((Date.now() - since) / 1000)} (logged on ${formatAt(since)})`);
    if (!Number.isNaN(lastConnected)) tooltip.push(`Last connected: ${formatPointInTime(lastConnected)}`);
    if (typeof idleSeconds === "number") {
      const idle = Math.max(0, idleSeconds) + ageSeconds;
      tooltip.push(`Idle since: ${formatAt(Date.now() - idle * 1000)} (${formatDuration(idle)})`);
    }
    const text = shown.join(" · ");
    return { text: text.charAt(0).toUpperCase() + text.slice(1), tooltip: tooltip.join("\n") };
  }

  function matches(machine, folderName, filter) {
    if (!filter) return true;
    const tags = machine.tags || [];
    if (filter.startsWith("#")) {
      const tagFilter = filter.slice(1).trim();
      return tagFilter.length === 0 || tags.some((tag) => tag.toLowerCase().includes(tagFilter));
    }
    const status = statusLabels[displayStatus(machine)];
    const users = (machine.sessions || []).flatMap((session) => [session.user, session.clientName]);
    return [machine.name, machine.host, machine.connectedUser, machine.clientName, ...users, machine.reservationMessage, machine.description, folderName, status, ...tags]
      .some((value) => (value || "").toLowerCase().includes(filter));
  }

  function renderSummary(machines) {
    summaryElement.replaceChildren();
    const counts = Object.fromEntries(statusOrder.map((status) => [status, 0]));
    machines.forEach((machine) => counts[displayStatus(machine)]++);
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

  function formatChanged(machine) {
    const parts = [];
    if (machine.reservationUpdatedBy) parts.push(`by ${machine.reservationUpdatedBy}`);
    const at = machine.reservationUpdatedAt ? new Date(machine.reservationUpdatedAt) : null;
    if (at && !Number.isNaN(at.getTime())) {
      const time = at.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
      parts.push(at.toDateString() === new Date().toDateString() ? `today ${time}` : `${at.toLocaleDateString()} ${time}`);
    }
    return parts.join(" · ");
  }

  function renderNote(machine, folder) {
    const editable = guidPattern.test(machine.id || "");
    if (editing && editing.machineId === machine.id && editing.folderId === folder.id) return renderEditor(machine, folder);
    const fragment = document.createDocumentFragment();
    if (machine.reservationMessage) {
      const note = element("div", "note");
      note.append(element("b", "", "Note: "), document.createTextNode(machine.reservationMessage));
      const changed = formatChanged(machine);
      if (changed) note.append(element("div", "note-meta", changed));
      fragment.append(note);
    }
    if (editable) {
      const edit = element("button", "link", machine.reservationMessage ? "Edit note" : "Add note");
      edit.type = "button";
      edit.addEventListener("click", () => { editing = { folderId: folder.id, machineId: machine.id }; render(); });
      fragment.append(edit);
    }
    return fragment;
  }

  function renderEditor(machine, folder) {
    const form = element("div", "editor");
    const text = element("textarea");
    text.maxLength = maximumNoteLength;
    text.rows = 3;
    text.placeholder = "e.g. Running tests until 3 pm";
    text.value = machine.reservationMessage || "";
    const hint = element("div", "note-meta", "Visible to everyone who can see this folder. Empty clears the note.");
    const problem = element("div", "editor-error");
    problem.hidden = true;
    const buttons = element("div", "editor-buttons");
    const cancel = element("button", "", "Cancel");
    const clear = element("button", "", "Clear note");
    const save = element("button", "primary", "Save");
    [cancel, clear, save].forEach((button) => { button.type = "button"; });
    if (machine.reservationMessage) buttons.append(clear);
    buttons.append(cancel, save);

    const close = () => { editing = null; render(); };
    const submit = async (message) => {
      [text, cancel, clear, save].forEach((control) => { control.disabled = true; });
      problem.hidden = true;
      try {
        const response = await fetch(`api/v1/folders/${encodeURIComponent(folder.id)}/machines/${encodeURIComponent(machine.id)}/reservation`, {
          method: "PUT",
          credentials: "same-origin",
          cache: "no-store",
          headers: { "Content-Type": "application/json", Accept: "application/json" },
          body: JSON.stringify({ message })
        });
        if (!response.ok) throw new Error(response.status === 404 || response.status === 403
          ? "You may not change notes in this folder."
          : `The note could not be saved (HTTP ${response.status}).`);
        const saved = await response.json();
        machine.reservationMessage = saved.message || "";
        machine.reservationUpdatedBy = saved.updatedBy || "";
        machine.reservationUpdatedAt = saved.updatedAt || null;
        editing = null;
        render();
        load();
      } catch (error) {
        problem.textContent = error instanceof TypeError ? "The Coordinator could not be reached." : error.message;
        problem.hidden = false;
        [text, cancel, clear, save].forEach((control) => { control.disabled = false; });
        text.focus();
      }
    };
    cancel.addEventListener("click", close);
    clear.addEventListener("click", () => submit(""));
    save.addEventListener("click", () => submit(text.value));
    text.addEventListener("keydown", (event) => {
      if (event.key === "Escape") { event.preventDefault(); close(); }
      else if (event.key === "Enter" && (event.ctrlKey || event.metaKey)) { event.preventDefault(); submit(text.value); }
    });
    form.append(text, hint, problem, buttons);
    setTimeout(() => { text.focus(); text.setSelectionRange(text.value.length, text.value.length); }, 0);
    return form;
  }

  // The first lines of a description, for the info button's tooltip.
  function descriptionPreview(text) {
    const lines = text.split("\n");
    let preview = lines.slice(0, 12).join("\n");
    let shortened = lines.length > 12;
    if (preview.length > 600) { preview = preview.slice(0, 600).trimEnd(); shortened = true; }
    return shortened ? `${preview} …` : preview;
  }

  // Read-only dialog with the whole description; long texts scroll inside it.
  function showDescription(machine) {
    const dialog = $("description-dialog");
    $("description-title").textContent = machine.name || machine.host;
    $("description-host").textContent = machine.host && machine.host !== machine.name ? machine.host : "";
    const text = $("description-text");
    text.textContent = machine.description;
    if (dialog.open) dialog.close();
    dialog.showModal();
    text.scrollTop = 0;
  }

  // One line per session (user, client, state) and one with its times, for machines with several sessions.
  function renderSession(session, ageSeconds) {
    const who = element("div", "detail");
    who.append(document.createTextNode(session.user));
    const where = session.kind === "Console" ? "at the console" : session.clientName ? `from ${session.clientName}` : "";
    const state = session.state === "Disconnected" ? "disconnected" : "";
    const extra = [where, state].filter(Boolean).join(", ");
    if (extra) who.append(element("span", "muted", ` · ${extra}`));
    return [who, ...renderTimes(who, connectionTimes(session.loggedOnAt, session.lastConnectedAt, session.idleSeconds, ageSeconds))];
  }

  // The times line under a user, with the full times as tooltip on both lines.
  function renderTimes(who, times) {
    if (times.tooltip) who.title = times.tooltip;
    if (!times.text) return [];
    const timesElement = element("div", "detail muted", times.text);
    if (times.tooltip) timesElement.title = times.tooltip;
    return [timesElement];
  }

  function renderTile(machine, folder, ageSeconds) {
    const status = displayStatus(machine);
    const tile = element("article", `tile status-${status}`);
    const head = element("div", "tile-head");
    const pill = element("span", "pill");
    const usage = sessionUsage(machine);
    pill.textContent = usage ? `${statusLabels[status]} · ${usage}` : statusLabels[status];
    if (usage) pill.title = `${usage.replace("/", " of ")} remote sessions in use`;
    const actions = element("div", "head-actions");
    if (machine.description) {
      const info = element("button", "info", "i");
      info.type = "button";
      info.title = `${descriptionPreview(machine.description)}\n\nClick to show the description.`;
      info.setAttribute("aria-label", "Show description");
      info.addEventListener("click", () => showDescription(machine));
      actions.append(info);
    }
    actions.append(pill);
    head.append(element("div", "name", machine.name || machine.host), actions);
    tile.append(head);
    if (machine.host && machine.host !== machine.name) tile.append(element("div", "host", machine.port && machine.port !== 3389 ? `${machine.host}:${machine.port}` : machine.host));

    const sessions = machine.sessions || [];
    if (sessions.length > 1) {
      sessions.forEach((session) => tile.append(...renderSession(session, ageSeconds)));
    } else if (machine.connectedUser) {
      const who = element("div", "detail");
      who.append(document.createTextNode(machine.connectedUser));
      if (machine.clientName) who.append(element("span", "muted", ` · from ${machine.clientName}`));
      tile.append(who, ...renderTimes(who, connectionTimes(machine.connectedSince, machine.lastConnectedAt, machine.idleSeconds, ageSeconds)));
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
    tile.append(renderNote(machine, folder));
    // At the bottom of the tile, so the buttons of a row line up.
    const foot = element("div", "tile-foot");
    if (guidPattern.test(machine.id || "")) {
      // Handled by the TeamConnect client (teamconnect://), which opens the desktop it knows by this id.
      const open = element("a", "open", "Open in TeamConnect");
      open.href = `teamconnect://connect/${machine.id}`;
      open.title = "Connect with the TeamConnect client on this computer";
      foot.append(open);
    }
    const version = renderAgentVersion(machine);
    if (version) foot.append(version);
    if (foot.childElementCount) tile.append(foot);
    return tile;
  }

  // "1.2.3-preview.1" → [1, 2, 3]; the pre-release part is not compared.
  function versionParts(version) {
    return String(version || "").split("-")[0].split(".").map((part) => parseInt(part, 10) || 0);
  }

  function compareVersions(a, b) {
    const left = versionParts(a), right = versionParts(b);
    for (let i = 0; i < Math.max(left.length, right.length); i++) {
      const difference = (left[i] || 0) - (right[i] || 0);
      if (difference) return difference;
    }
    return 0;
  }

  // A connected Agent older than the Coordinator; "" is a connected Agent too old to report its version.
  function isOutdatedAgent(machine) {
    const version = machine.agentVersion;
    if (version === null || version === undefined || !catalog.coordinatorVersion) return false;
    return version === "" || compareVersions(version, catalog.coordinatorVersion) < 0;
  }

  // Small and muted; only an outdated Agent is marked. Nothing without a connected Agent.
  function renderAgentVersion(machine) {
    const version = machine.agentVersion;
    if (version === null || version === undefined) return null;
    const outdated = isOutdatedAgent(machine);
    const label = element("span", outdated ? "agent-version outdated" : "agent-version", version ? `Agent ${version}` : "Agent outdated");
    label.title = outdated
      ? `This Agent is older than the Coordinator (${catalog.coordinatorVersion}). Update it with Update-AgentService.ps1.`
      : "Version of the TeamConnect Agent on this desktop";
    return label;
  }

  // In the footer: "Coordinator 0.0.28 · 2 Agents outdated" (independent of the filter).
  function renderVersions(machines) {
    const versionElement = $("versions");
    if (!catalog.coordinatorVersion) { versionElement.textContent = ""; return; }
    const outdated = machines.filter(isOutdatedAgent).length;
    versionElement.replaceChildren(document.createTextNode(`Coordinator ${catalog.coordinatorVersion}`));
    if (outdated) {
      const warning = element("span", "agent-version outdated", ` · ${outdated} ${outdated === 1 ? "Agent" : "Agents"} outdated`);
      warning.title = "Agents older than the Coordinator; their tiles are marked. Update them with Update-AgentService.ps1.";
      versionElement.append(warning);
    }
  }

  function render() {
    if (!catalog) return;
    const filter = filterElement.value.trim().toLowerCase();
    const folders = catalog.folders || [];
    // Folders with the same name (e.g. one per AD group) are shown as one section. A machine shared through
    // several folders is shown once, with the first folder that lists it (used for its note).
    const groups = new Map(), seenMachines = new Set();
    folders.forEach((folder) => {
      const name = (folder.name || folder.id || "").trim();
      const key = name.toLowerCase();
      if (!groups.has(key)) groups.set(key, { name, entries: [] });
      (folder.machines || []).forEach((machine) => {
        const machineKey = String(machine.id).toLowerCase();
        if (seenMachines.has(machineKey)) return;
        seenMachines.add(machineKey);
        groups.get(key).entries.push({ machine, folder });
      });
    });
    const groupList = [...groups.values()];
    const allMachines = groupList.flatMap((group) => group.entries.map((entry) => entry.machine));
    renderSummary(allMachines);
    renderVersions(allMachines);
    const ageSeconds = (Date.now() - loadedAt) / 1000;
    foldersElement.replaceChildren();
    let shown = 0;
    groupList.forEach((group) => {
      const entries = group.entries
        .filter((entry) => matches(entry.machine, group.name, filter))
        .sort((a, b) => (a.machine.name || a.machine.host || "").localeCompare(b.machine.name || b.machine.host || "", undefined, { sensitivity: "base" }));
      if (entries.length === 0) return;
      shown += entries.length;
      const section = element("section", "folder");
      const head = element("div", "folder-head");
      head.append(element("h2", "", group.name), element("span", "count", `${entries.length} ${entries.length === 1 ? "desktop" : "desktops"}`));
      const grid = element("div", "grid");
      entries.forEach((entry) => grid.append(renderTile(entry.machine, entry.folder, ageSeconds)));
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
    // A refresh already running may have started before a save: load once more when it ends.
    if (loading) { reloadRequested = true; return; }
    loading = true;
    reloadRequested = false;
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
        if (!editing) render();
      }
    } catch (error) {
      showError("The Coordinator could not be reached. Showing the last known state.");
    } finally {
      loading = false;
      if (reloadRequested) load(); else schedule();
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
  // A click on the backdrop (outside the dialog box) closes the description.
  $("description-dialog").addEventListener("click", (event) => { if (event.target === event.currentTarget) event.currentTarget.close(); });
  // Filtering closes an open editor (its tile may disappear).
  filterElement.addEventListener("input", () => { editing = null; render(); });
  filterElement.addEventListener("keydown", (event) => { if (event.key === "Escape") { filterElement.value = ""; editing = null; render(); } });

  load();
})();
