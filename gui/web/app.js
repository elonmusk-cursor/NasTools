(function () {
  "use strict";

  var state = {
    view: "sync",
    system: null,
    catalogs: [],
    syncMode: "copy",
    shareMode: "StagingOnly",
    activeJobId: null,
    runningJobs: {},
    completedJobs: [],
    logs: [],
    previewStatusMap: {},
    previewSkipped: [],
    previewQueue: [],
    dupJobId: null,
    dupPage: 1,
    dupCustomPaths: [],
    dupChecked: {},
    ctxPath: "",
    ctxJobId: "",
    panes: {
      left: { path: "D:\\NAS_Staging", catalogId: "", subPath: "", offline: false, items: [], parentPath: null, sortCol: "name", sortAsc: true, selected: "", filter: "", checked: {} },
      right: { path: "", catalogId: "", subPath: "", offline: false, items: [], parentPath: null, sortCol: "name", sortAsc: true, selected: "", filter: "", checked: {} }
    }
  };

  function $(id) { return document.getElementById(id); }

  function esc(s) {
    if (s === null || s === undefined) return "";
    return String(s).replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;").replace(/'/g, "&#39;");
  }

  function fmtBytes(b) {
    var n = Number(b || 0);
    if (n === 0) return "0 B";
    if (n < 1024) return n + " B";
    if (n < 1048576) return (n / 1024).toFixed(1) + " KB";
    if (n < 1073741824) return (n / 1048576).toFixed(1) + " MB";
    if (n < 1099511627776) return (n / 1073741824).toFixed(2) + " GB";
    return (n / 1099511627776).toFixed(2) + " TB";
  }

  function fmtTimeAgo(iso) {
    if (!iso) return "Never";
    var d = new Date(iso);
    if (isNaN(d.getTime())) return iso;
    var s = Math.max(0, Math.floor((Date.now() - d.getTime()) / 1000));
    if (s < 60) return "Just now";
    if (s < 3600) return Math.floor(s / 60) + "m ago";
    if (s < 86400) return Math.floor(s / 3600) + "h ago";
    return Math.floor(s / 86400) + "d ago";
  }

  function addLog(msg, level) {
    var ts = new Date().toTimeString().slice(0, 8);
    var lvl = level || (msg.indexOf("ERR") === 0 ? "err" : (msg.indexOf("SKIP") >= 0 ? "warn" : "info"));
    state.logs.push({ ts: ts, msg: msg, level: lvl });
    if (state.logs.length > 300) state.logs.shift();
    var el = $("dock-log-lines");
    if (el) {
      var div = document.createElement("div");
      div.className = "log-line " + (lvl === "err" ? "log-err" : (lvl === "ok" ? "log-ok" : (lvl === "warn" ? "log-warn" : "log-cmd")));
      div.textContent = "[" + ts + "] " + msg;
      el.appendChild(div);
      while (el.children.length > 300) el.removeChild(el.firstChild);
      el.scrollTop = el.scrollHeight;
    }
  }

  function copyText(text) {
    if (!text) return;
    if (navigator.clipboard && navigator.clipboard.writeText) {
      navigator.clipboard.writeText(text).then(function () { addLog("Copied: " + text, "ok"); });
    } else {
      var ta = document.createElement("textarea");
      ta.value = text;
      document.body.appendChild(ta);
      ta.select();
      document.execCommand("copy");
      document.body.removeChild(ta);
      addLog("Copied: " + text, "ok");
    }
  }

  function api(method, url, body) {
    var opts = { method: method, credentials: "same-origin", headers: {} };
    if (body !== undefined && body !== null) {
      opts.headers["Content-Type"] = "application/json";
      opts.body = JSON.stringify(body);
    }
    return fetch(url, opts).then(function (resp) {
      return resp.text().then(function (txt) {
        var data = {};
        try { data = txt ? JSON.parse(txt) : {}; } catch (e) { data = { error: txt }; }
        if (!resp.ok) throw new Error((data && data.error) ? data.error : ("HTTP " + resp.status));
        return data;
      });
    });
  }

  // ---------------- Theme ----------------
  function initTheme() {
    var saved = localStorage.getItem("nastools_theme");
    if (!saved && window.matchMedia && window.matchMedia("(prefers-color-scheme: dark)").matches) saved = "dark";
    applyTheme(saved === "dark" ? "dark" : "light");
    $("theme-toggle").onclick = function () {
      var cur = document.documentElement.getAttribute("data-theme") === "dark" ? "dark" : "light";
      var next = cur === "dark" ? "light" : "dark";
      localStorage.setItem("nastools_theme", next);
      applyTheme(next);
    };
  }

  function applyTheme(t) {
    if (t === "dark") {
      document.documentElement.setAttribute("data-theme", "dark");
      $("theme-label").textContent = "Light";
    } else {
      document.documentElement.removeAttribute("data-theme");
      $("theme-label").textContent = "Dark";
    }
  }

  // ---------------- Navigation ----------------
  function switchView(name) {
    state.view = name;
    var tabs = document.querySelectorAll(".tb-tab");
    for (var i = 0; i < tabs.length; i++) tabs[i].classList.toggle("active", tabs[i].getAttribute("data-view") === name);
    var views = document.querySelectorAll(".view");
    for (var j = 0; j < views.length; j++) views[j].classList.toggle("active", views[j].id === "view-" + name);
    if (name === "catalog") loadCatalogs();
  }

  function switchDockTab(name) {
    var tabs = document.querySelectorAll(".dock-tab");
    for (var i = 0; i < tabs.length; i++) tabs[i].classList.toggle("active", tabs[i].getAttribute("data-dock") === name);
    var panes = document.querySelectorAll(".dock-pane");
    for (var j = 0; j < panes.length; j++) panes[j].classList.toggle("active", panes[j].id === "dock-pane-" + name);
    $("bottom-dock").classList.remove("collapsed");
  }

  function updateDockTabCounts() {
    $("dock-tab-queue").textContent = "Active / Queue (" + state.previewQueue.length + ")";
    $("dock-tab-skipped").textContent = "Skipped (Duplicates) (" + state.previewSkipped.length + ")";
    $("dock-tab-completed").textContent = "Completed (" + state.completedJobs.length + ")";
  }

  // ---------------- System Status & Status Bar ----------------
  function loadSystemStatus() {
    return Promise.all([
      api("GET", "/api/system/status"),
      api("GET", "/api/catalog/list")
    ]).then(function (arr) {
      state.system = arr[0];
      state.catalogs = arr[1] || [];
      renderStatusBar();
      renderDriveBars();
      populateDuplicatePickers();
      renderCatalogTable();
      populateSharingPickers();
      renderNasRightTables();

      if (!state.panes.right.path && !state.panes.right.catalogId) {
        pickDefaultRightPane();
      }
      refreshPane("left");
      refreshPane("right");
    }).catch(function (err) {
      addLog("ERR system status: " + err.message, "err");
    });
  }

  function renderStatusBar() {
    var sys = state.system;
    if (!sys) return;
    var ip = (sys.lanIps && sys.lanIps.length > 0) ? sys.lanIps[0] : "No LAN IP";
    $("sb-smb").textContent = "SMB: " + (sys.lanmanStatus || "Unknown") + " • " + ip;

    var catCount = 0;
    var catFiles = 0;
    state.catalogs.forEach(function (c) {
      if (c.hasCatalog && c.stats) {
        catCount++;
        catFiles += (c.stats.totalFiles || 0);
      }
    });
    $("sb-catalog").textContent = "Catalogs: " + catCount + " (" + catFiles.toLocaleString() + " files)";
  }

  function pickDefaultRightPane() {
    var drives = (state.system && state.system.drives) ? state.system.drives : [];
    var ext = null;
    for (var i = 0; i < drives.length; i++) {
      if (drives[i].isSystemDrive) continue;
      if (drives[i].isLikelyExternal || drives[i].hasCatalog) { ext = drives[i]; break; }
    }
    if (ext) {
      state.panes.right.path = ext.rootPath;
      $("right-path").value = ext.rootPath;
      return;
    }
    for (var j = 0; j < state.catalogs.length; j++) {
      if (state.catalogs[j].hasCatalog && !state.catalogs[j].isMounted) {
        state.panes.right.catalogId = state.catalogs[j].safeId;
        state.panes.right.subPath = "";
        state.panes.right.offline = true;
        $("right-path").value = "[" + state.catalogs[j].safeId + "]\\";
        return;
      }
    }
    if (drives.length > 0) {
      var fallback = drives[drives.length - 1].rootPath;
      state.panes.right.path = fallback;
      $("right-path").value = fallback;
    }
  }

  // ---------------- Dual-Pane File Browser ----------------
  function renderDriveBars() {
    var drives = (state.system && state.system.drives) ? state.system.drives : [];
    ["left", "right"].forEach(function (side) {
      var bar = $(side + "-drive-bar");
      bar.innerHTML = "";
      if (side === "left") {
        addDrvBtn(bar, "Inbox", state.panes.left.path === "D:\\NAS_Staging", false, null, function () {
          setPaneLivePath("left", "D:\\NAS_Staging");
        }, "D:\\NAS_Staging");
      }
      drives.forEach(function (d) {
        var active = !state.panes[side].offline &&
          state.panes[side].path.toUpperCase().indexOf(d.rootPath.toUpperCase()) === 0;
        var pct = d.totalBytes > 0 ? Math.round((d.usedBytes / d.totalBytes) * 100) : 0;
        addDrvBtn(bar, d.driveLetter + ":", active, false, pct, function () {
          setPaneLivePath(side, d.rootPath);
        }, d.volumeLabel + " — " + fmtBytes(d.freeBytes) + " free / " + fmtBytes(d.totalBytes));
      });
      if (side === "right") {
        state.catalogs.forEach(function (c) {
          if (!c.isMounted && c.hasCatalog) {
            var active = state.panes.right.offline && state.panes.right.catalogId === c.safeId;
            addDrvBtn(bar, c.safeId.split("_")[0] + " [OFF]", active, true, null, function () {
              state.panes.right.offline = true;
              state.panes.right.catalogId = c.safeId;
              state.panes.right.subPath = "";
              state.panes.right.path = "";
              $("right-path").value = "[" + c.safeId + "]\\";
              renderDriveBars();
              refreshPane("right");
            }, "Browse offline catalog");
          }
        });
      }
    });
  }

  function addDrvBtn(container, label, active, isOffline, capPct, onClick, title) {
    var b = document.createElement("button");
    b.type = "button";
    b.className = "drv-btn" + (active ? " active" : "") + (isOffline ? " offline" : "");
    var capHtml = (capPct !== null && capPct !== undefined)
      ? ('<span class="drv-cap"><span class="drv-cap-fill' + (capPct > 90 ? ' warn' : '') + '" style="width:' + capPct + '%"></span></span>')
      : '';
    b.innerHTML = '<span>' + esc(label) + '</span>' + capHtml;
    if (title) b.title = title;
    b.onclick = onClick;
    container.appendChild(b);
  }

  function setPaneLivePath(side, p) {
    state.panes[side].offline = false;
    state.panes[side].catalogId = "";
    state.panes[side].subPath = "";
    state.panes[side].path = p;
    state.panes[side].checked = {};
    $(side + "-path").value = p;
    renderDriveBars();
    updatePaneTransferButtons();
    refreshPane(side);
  }

  function swapPanes() {
    var l = state.panes.left;
    var r = state.panes.right;
    state.panes.left = r;
    state.panes.right = l;
    state.panes.left.checked = {};
    state.panes.right.checked = {};
    state.previewStatusMap = {};

    $("left-path").value = state.panes.left.offline
      ? ("[" + state.panes.left.catalogId + "]\\" + state.panes.left.subPath)
      : state.panes.left.path;
    $("right-path").value = state.panes.right.offline
      ? ("[" + state.panes.right.catalogId + "]\\" + state.panes.right.subPath)
      : state.panes.right.path;
    $("left-filter").value = state.panes.left.filter || "";
    $("right-filter").value = state.panes.right.filter || "";

    renderDriveBars();
    updatePaneTransferButtons();
    refreshPane("left");
    refreshPane("right");
    addLog("Swapped Left <-> Right panes.", "info");
  }

  function updatePaneTransferButtons() {
    var lKeys = Object.keys(state.panes.left.checked);
    var rKeys = Object.keys(state.panes.right.checked);
    var lCnt = lKeys.length;
    var rCnt = rKeys.length;
    var total = lCnt + rCnt;

    var copyBtn = $("btn-xfer-copy");
    var moveBtn = $("btn-xfer-move");
    var delBtn = $("btn-xfer-del");

    if (lCnt > 0 && rCnt === 0 && !state.panes.right.offline && $("right-path").value.trim()) {
      copyBtn.disabled = false;
      moveBtn.disabled = false;
      copyBtn.textContent = "Copy L\u2192R (" + lCnt + ")";
      moveBtn.textContent = "Move L\u2192R (" + lCnt + ")";
    } else if (rCnt > 0 && lCnt === 0 && !state.panes.left.offline && $("left-path").value.trim()) {
      copyBtn.disabled = false;
      moveBtn.disabled = false;
      copyBtn.textContent = "Copy R\u2192L (" + rCnt + ")";
      moveBtn.textContent = "Move R\u2192L (" + rCnt + ")";
    } else {
      copyBtn.disabled = true;
      moveBtn.disabled = true;
      copyBtn.textContent = "Copy Checked";
      moveBtn.textContent = "Move Checked";
    }

    delBtn.disabled = total === 0;
    delBtn.textContent = total > 0 ? ("Delete (" + total + ")") : "Delete Checked";
  }

  function transferChecked(action) {
    var lKeys = Object.keys(state.panes.left.checked);
    var rKeys = Object.keys(state.panes.right.checked);
    var items = lKeys.length > 0 ? lKeys : rKeys;
    var targetDir = lKeys.length > 0 ? $("right-path").value.trim() : $("left-path").value.trim();
    if (items.length === 0 || !targetDir) return;

    var perm = $("set-move-removal").value === "permanent";
    if (action === "move" && perm && !confirm("Move is set to PERMANENT DELETE after copy. Continue?")) return;

    api("POST", "/api/fs/transfer", {
      action: action,
      items: items,
      targetDir: targetDir,
      conflictPolicy: $("set-conflict").value,
      deletePermanently: perm
    }).then(function (job) {
      state.panes.left.checked = {};
      state.panes.right.checked = {};
      updatePaneTransferButtons();
      trackJob(job);
      addLog((action === "move" ? "Move " : "Copy ") + items.length + " item(s) -> " + targetDir, "info");
    }).catch(function (e) { addLog("ERR transfer: " + e.message, "err"); });
  }

  function deleteCheckedInPanes() {
    var items = Object.keys(state.panes.left.checked).concat(Object.keys(state.panes.right.checked));
    if (items.length === 0) return;
    if (!confirm("Move " + items.length + " selected file(s)/folder(s) to the Windows Recycle Bin?")) return;

    api("POST", "/api/fs/recycle", { paths: items, jobId: "" }).then(function (res) {
      state.panes.left.checked = {};
      state.panes.right.checked = {};
      updatePaneTransferButtons();
      addLog("Moved " + (res.recycledCount || 0) + " item(s) to Recycle Bin.", res.failedCount ? "warn" : "ok");
      refreshPane("left");
      refreshPane("right");
      loadCatalogs();
    }).catch(function (e) { addLog("ERR recycle: " + e.message, "err"); });
  }

  function refreshPane(side) {
    var p = state.panes[side];
    var url = p.offline && p.catalogId
      ? ("/api/fs/list?catalogId=" + encodeURIComponent(p.catalogId) + "&subPath=" + encodeURIComponent(p.subPath))
      : ("/api/fs/list?path=" + encodeURIComponent(p.path));

    if (!p.offline && !p.path) {
      $(side + "-tbody").innerHTML = "";
      $(side + "-foot").textContent = "Select drive";
      return;
    }

    api("GET", url).then(function (data) {
      p.parentPath = data.parentPath;
      p.items = data.items || [];
      p.lastData = data;
      renderPaneTable(side, data);
    }).catch(function (err) {
      $(side + "-tbody").innerHTML = '<tr><td colspan="4" class="muted">' + esc(err.message) + "</td></tr>";
    });
  }

  function updateSortIndicators(side) {
    var p = state.panes[side];
    ["name", "size", "modified", "status"].forEach(function (col) {
      var el = $("sort-" + side + "-" + col);
      if (!el) return;
      el.innerHTML = (p.sortCol === col) ? (p.sortAsc ? "&#9652;" : "&#9662;") : "";
    });
  }

  function renderPaneTable(side, data) {
    var p = state.panes[side];
    updateSortIndicators(side);
    var tbody = $(side + "-tbody");
    tbody.innerHTML = "";

    if (!data || !data.exists) {
      tbody.innerHTML = '<tr><td colspan="5" class="muted">' + esc((data && data.error) || "Folder not found") + "</td></tr>";
      $(side + "-foot").textContent = "Not found";
      return;
    }

    var needle = (p.filter || "").toLowerCase();
    var filtered = needle
      ? p.items.filter(function (it) { return String(it.name || "").toLowerCase().indexOf(needle) >= 0; })
      : p.items.slice();

    var sorted = filtered.sort(function (a, b) {
      if (a.isDir !== b.isDir) return a.isDir ? -1 : 1;
      var dir = p.sortAsc ? 1 : -1;
      if (p.sortCol === "size") return (Number(a.size) - Number(b.size)) * dir;
      if (p.sortCol === "modified") return ((a.modifiedTicks || 0) - (b.modifiedTicks || 0)) * dir;
      if (p.sortCol === "status") {
        var sa = (side === "left" && !a.isDir && state.previewStatusMap[a.fullPath]) ? state.previewStatusMap[a.fullPath] : (a.status || "");
        var sb = (side === "left" && !b.isDir && state.previewStatusMap[b.fullPath]) ? state.previewStatusMap[b.fullPath] : (b.status || "");
        return String(sa).localeCompare(String(sb)) * dir;
      }
      return String(a.name || "").localeCompare(String(b.name || "")) * dir;
    });

    if (sorted.length === 0) {
      tbody.innerHTML = '<tr><td colspan="5" class="muted">' + (needle ? "No matches" : "Empty folder") + '</td></tr>';
    } else {
      var frag = document.createDocumentFragment();
      sorted.forEach(function (it) {
        var tr = document.createElement("tr");
        if (it.isDir) tr.className = "dir-row";
        if (p.selected === it.fullPath) tr.classList.add("selected");

        var st = (side === "left" && !it.isDir && state.previewStatusMap[it.fullPath]) ? state.previewStatusMap[it.fullPath] : (it.status || "");
        if (st === "New" || st === "NEW") tr.classList.add("row-new");
        else if (st === "DuplicateOnDestination" || st === "DuplicateInBatch" || st === "DUP") tr.classList.add("row-dup");
        else if (st === "InUse" || st === "IN-USE") tr.classList.add("row-inuse");

        var tagHtml = st ? renderStatusTag(st) : "";
        var isChecked = !!p.checked[it.fullPath];

        var ico = it.isDir
          ? '<svg class="ico-dir" width="13" height="13" viewBox="0 0 16 16" fill="currentColor"><path d="M1 3.5A1.5 1.5 0 0 1 2.5 2h3.2l1.2 1.5H13.5A1.5 1.5 0 0 1 15 5v7.5A1.5 1.5 0 0 1 13.5 14h-11A1.5 1.5 0 0 1 1 12.5z"/></svg>'
          : '<svg class="ico-file" width="13" height="13" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.3"><path d="M3.5 1.5h6l3 3v10h-9z"/></svg>';

        tr.innerHTML =
          '<td class="chk-col"><input type="checkbox" class="pane-row-chk"' + (isChecked ? ' checked' : '') + (p.offline ? ' disabled' : '') + '></td>' +
          '<td><div class="name-cell">' + ico + '<span title="' + esc(it.name) + '">' + esc(it.name) + '</span></div></td>' +
          '<td class="num">' + (it.isDir ? "&lt;DIR&gt;" : fmtBytes(it.size)) + '</td>' +
          '<td class="muted tabular">' + esc(it.modified || "") + '</td>' +
          '<td>' + tagHtml + '</td>';

        var cb = tr.querySelector(".pane-row-chk");
        if (cb) {
          cb.onclick = function (ev) {
            ev.stopPropagation();
            if (this.checked) p.checked[it.fullPath] = true;
            else delete p.checked[it.fullPath];
            updatePaneTransferButtons();
          };
        }

        tr.onclick = function () {
          p.selected = it.fullPath;
          var all = tbody.querySelectorAll("tr");
          for (var i = 0; i < all.length; i++) all[i].classList.remove("selected");
          tr.classList.add("selected");
        };

        if (it.isDir) {
          tr.ondblclick = function () {
            if (p.offline) {
              p.subPath = it.fullPath;
              $(side + "-path").value = "[" + p.catalogId + "]\\" + it.fullPath;
              refreshPane(side);
            } else {
              setPaneLivePath(side, it.fullPath);
            }
          };
        }

        if (!p.offline) {
          tr.oncontextmenu = function (ev) {
            ev.preventDefault();
            tr.click();
            showContextMenu(ev.clientX, ev.clientY, it.fullPath, "");
          };
        }
        frag.appendChild(tr);
      });
      tbody.appendChild(frag);
    }

    var chkAll = $(side + "-chk-all");
    if (chkAll) {
      chkAll.disabled = !!p.offline;
      chkAll.checked = false;
      chkAll.onchange = function () {
        var cbs = tbody.querySelectorAll(".pane-row-chk");
        for (var i = 0; i < cbs.length; i++) {
          if (cbs[i].disabled) continue;
          cbs[i].checked = this.checked;
        }
        p.checked = {};
        if (this.checked) {
          sorted.forEach(function (it) { p.checked[it.fullPath] = true; });
        }
        updatePaneTransferButtons();
      };
    }

    var modeTag = data.offline ? " [OFFLINE]" : "";
    var truncTag = data.truncated ? " (first 2,500)" : "";
    $(side + "-foot").textContent = (data.dirCount || 0) + " dirs, " + (data.fileCount || 0) + " files • " + fmtBytes(data.totalBytes || 0) + modeTag + truncTag;
  }

  function renderStatusTag(st) {
    if (st === "New" || st === "NEW") return '<span class="tag tag-new">NEW</span>';
    if (st === "DuplicateOnDestination" || st === "DuplicateInBatch" || st === "DUP") return '<span class="tag tag-dup">DUP</span>';
    if (st === "InUse" || st === "IN-USE") return '<span class="tag tag-inuse">IN-USE</span>';
    if (st === "NeedsTargetCheck" || st === "OFFLINE" || st === "META") return '<span class="tag tag-offline">' + esc(st === "NeedsTargetCheck" ? "OFFLINE" : st) + '</span>';
    return '<span class="tag tag-info">' + esc(st) + '</span>';
  }

  function paneGoUp(side) {
    var p = state.panes[side];
    if (p.parentPath === null || p.parentPath === undefined) return;
    if (p.offline) {
      p.subPath = p.parentPath;
      $(side + "-path").value = "[" + p.catalogId + "]\\" + p.subPath;
      refreshPane(side);
    } else {
      setPaneLivePath(side, p.parentPath);
    }
  }

  function pickFolder(initial, title, cb) {
    api("POST", "/api/system/pick-folder", { initialPath: initial || "D:\\", title: title || "Select Folder" })
      .then(function (r) { if (!r.cancelled && r.path) cb(r.path); })
      .catch(function (e) { addLog("ERR picker: " + e.message, "err"); });
  }

  // ---------------- Sync Preview & Run ----------------
  function startSyncPreview() {
    var src = $("left-path").value.trim();
    var r = state.panes.right;
    var catId = (r.offline && r.catalogId) ? r.catalogId : "";
    var dst = catId ? "" : $("right-path").value.trim();
    if (!src || (!dst && !catId)) { addLog("Select source and destination first.", "warn"); return; }
    api("POST", "/api/sync/preview", {
      sourcePath: src,
      targetPath: dst,
      catalogId: catId,
      excludeDirs: parseCommaList($("set-excludes").value)
    }).then(function (job) {
      trackJob(job);
      addLog("Preview: " + src + " -> " + (catId ? ("[" + catId + "]") : dst), "info");
    }).catch(function (e) { addLog("ERR preview: " + e.message, "err"); });
  }

  function startSyncRun() {
    var src = $("left-path").value.trim();
    var dst = $("right-path").value.trim();
    if (!src || !dst || state.panes.right.offline) {
      addLog("ERR: Connect destination drive to sync.", "err");
      return;
    }
    var moveMode = state.syncMode === "move";
    var perm = $("set-move-removal").value === "permanent";
    if (moveMode && perm && !confirm("Move mode is set to PERMANENT DELETE. Continue?")) return;

    api("POST", "/api/sync/run", {
      sourcePath: src,
      targetPath: dst,
      targetSubDir: $("set-subdir").value.trim(),
      conflictPolicy: $("set-conflict").value,
      moveMode: moveMode,
      deletePermanently: perm,
      fastMetadataInit: $("set-fast-init").checked,
      excludeDirs: parseCommaList($("set-excludes").value)
    }).then(function (job) {
      trackJob(job);
      addLog("Sync (" + state.syncMode.toUpperCase() + "): " + src + " -> " + dst, "info");
    }).catch(function (e) { addLog("ERR sync: " + e.message, "err"); });
  }

  function populatePreviewDockAndTags(job) {
    var s = job.summary || {};
    $("sync-summary-badges").innerHTML =
      '<span class="tag tag-new">New: ' + (s.newCount || 0) + ' (' + fmtBytes(s.newBytes || 0) + ')</span>' +
      '<span class="tag tag-dup">Dup: ' + ((s.dupDestCount || 0) + (s.dupBatchCount || 0)) + ' (' + fmtBytes(s.savedBytes || 0) + ' saved)</span>' +
      ((s.inUseCount || 0) > 0 ? ('<span class="tag tag-inuse">In-Use: ' + s.inUseCount + '</span>') : '');

    api("GET", "/api/jobs/" + job.id + "/results?page=1&pageSize=500").then(function (data) {
      var items = data.items || [];
      state.previewStatusMap = {};
      state.previewQueue = [];
      state.previewSkipped = [];

      items.forEach(function (it) {
        if (it.SourceFullPath) state.previewStatusMap[it.SourceFullPath] = it.Status;
        if (it.Status === "New") state.previewQueue.push(it);
        else state.previewSkipped.push(it);
      });

      renderDockQueue();
      renderDockSkipped();
      updateDockTabCounts();
      refreshPane("left");
      if (state.previewSkipped.length > 0 && state.previewQueue.length === 0) switchDockTab("skipped");
      else switchDockTab("queue");
    });
  }

  function renderDockQueue() {
    var tb = $("dock-queue-tbody");
    tb.innerHTML = "";
    var targetLabel = $("right-path").value.trim() || "Target";
    if (state.previewQueue.length === 0) {
      tb.innerHTML = '<tr><td colspan="6" class="muted">No queued files</td></tr>';
      return;
    }
    var frag = document.createDocumentFragment();
    state.previewQueue.slice(0, 300).forEach(function (it) {
      var tr = document.createElement("tr");
      tr.innerHTML =
        '<td>' + renderStatusTag("NEW") + '</td>' +
        '<td class="mono">' + esc(it.SourceRelativePath) + '</td>' +
        '<td style="text-align:center" class="muted">&rarr;</td>' +
        '<td class="mono muted">' + esc(targetLabel) + '</td>' +
        '<td class="num">' + fmtBytes(it.Size) + '</td>' +
        '<td><div class="q-bar"><div class="q-track"><div class="q-fill" style="width:0%"></div></div><span class="muted">Queued</span></div></td>';
      frag.appendChild(tr);
    });
    tb.appendChild(frag);
  }

  function renderDockSkipped() {
    var tb = $("dock-skipped-tbody");
    tb.innerHTML = "";
    if (state.previewSkipped.length === 0) {
      tb.innerHTML = '<tr><td colspan="4" class="muted">No skipped duplicates</td></tr>';
      return;
    }
    var frag = document.createDocumentFragment();
    state.previewSkipped.slice(0, 300).forEach(function (it) {
      var tr = document.createElement("tr");
      tr.innerHTML = '<td>' + renderStatusTag(it.Status) + '</td><td class="mono">' + esc(it.SourceRelativePath) + '</td><td class="num">' + fmtBytes(it.Size) + '</td><td class="mono muted">' + esc(it.ExistingMatchPath || it.ErrorMessage || "") + '</td>';
      frag.appendChild(tr);
    });
    tb.appendChild(frag);
  }

  function renderDockCompleted() {
    var tb = $("dock-completed-tbody");
    tb.innerHTML = "";
    if (state.completedJobs.length === 0) {
      tb.innerHTML = '<tr><td colspan="4" class="muted">No completed tasks</td></tr>';
      return;
    }
    state.completedJobs.slice(0, 30).forEach(function (j) {
      var tag = j.status === "completed" ? '<span class="tag tag-new">OK</span>' : (j.status === "cancelled" ? '<span class="tag tag-dup">CANCEL</span>' : '<span class="tag tag-inuse">ERR</span>');
      var msg = (j.progress && j.progress.Message) ? j.progress.Message : (j.errorMessage || "");
      var dur = (j.summary && j.summary.durationSec !== undefined) ? (j.summary.durationSec + "s") : "";
      var tr = document.createElement("tr");
      tr.innerHTML = '<td>' + tag + '</td><td>' + esc(j.title) + '</td><td class="muted">' + esc(msg) + '</td><td class="num muted">' + esc(dur) + '</td>';
      tb.appendChild(tr);
    });
  }

  // ---------------- Duplicates View ----------------
  function populateDuplicatePickers() {
    var box = $("dup-drive-checks");
    box.innerHTML = "";
    var drives = (state.system && state.system.drives) ? state.system.drives : [];
    drives.forEach(function (d) {
      if (d.isSystemDrive) return;
      var lbl = document.createElement("label");
      lbl.className = "chk-lbl";
      lbl.innerHTML = '<input type="checkbox" class="dup-drive-cb" value="' + esc(d.rootPath) + '"> ' + esc(d.driveLetter) + ': (' + esc(d.volumeLabel) + ')';
      box.appendChild(lbl);
    });
  }

  function renderDupCustomPaths() {
    var box = $("dup-custom-paths");
    box.innerHTML = "";
    box.classList.toggle("hidden", state.dupCustomPaths.length === 0);
    state.dupCustomPaths.forEach(function (p, idx) {
      var sp = document.createElement("span");
      sp.className = "chip mono";
      sp.innerHTML = esc(p) + " &times;";
      sp.onclick = function () { state.dupCustomPaths.splice(idx, 1); renderDupCustomPaths(); };
      box.appendChild(sp);
    });
  }

  function startDuplicateScan() {
    var targets = [];
    var cbs = document.querySelectorAll(".dup-drive-cb");
    for (var i = 0; i < cbs.length; i++) if (cbs[i].checked) targets.push(cbs[i].value);
    state.dupCustomPaths.forEach(function (p) { if (targets.indexOf(p) < 0) targets.push(p); });
    if (targets.length === 0) { addLog("Select at least one drive or folder to scan.", "warn"); return; }

    var scanMode = $("dup-scan-mode").value;
    api("POST", "/api/duplicates/scan", {
      paths: targets,
      excludeDirs: parseCommaList($("set-excludes").value),
      includeEmptyFiles: !$("set-skip-empty").checked,
      maxThreads: parseInt($("set-threads").value, 10) || 4,
      scanMode: scanMode,
      imageMaxDiff: parseInt($("set-img-diff").value, 10) || 15,
      imageHashSize: parseInt($("set-img-hashsize").value, 10) || 16,
      musicMethod: $("set-music-method").value || "TAGS"
    }).then(function (job) {
      trackJob(job);
      addLog("Scan (" + scanMode + "): " + targets.join(", "), "info");
    }).catch(function (e) { addLog("ERR scan: " + e.message, "err"); });
  }

  function loadDuplicateResults(job) {
    state.dupJobId = job.id;
    state.dupPage = 1;
    state.dupChecked = {};
    $("dup-actions-bar").classList.remove("hidden");
    updateDupCheckedBar();
    fetchDuplicatePage();
  }

  function updateDupCheckedBar() {
    var keys = Object.keys(state.dupChecked);
    var totalBytes = 0;
    for (var i = 0; i < keys.length; i++) totalBytes += Number(state.dupChecked[keys[i]] || 0);
    $("btn-dup-delete").disabled = keys.length === 0;
    $("btn-dup-delete").textContent = keys.length > 0
      ? ("Delete Checked (" + keys.length + " • " + fmtBytes(totalBytes) + ")")
      : "Delete Checked (Recycle Bin)";
    $("dup-checked-info").textContent = keys.length + " checked (" + fmtBytes(totalBytes) + ")";
  }

  function autoSelectDuplicates(strategy) {
    if (!state.dupJobId) return;
    api("GET", "/api/jobs/" + state.dupJobId + "/auto-select?strategy=" + encodeURIComponent(strategy)).then(function (res) {
      state.dupChecked = {};
      var paths = res.paths || [];
      var avgSize = paths.length > 0 ? Math.round((res.totalBytes || 0) / paths.length) : 0;
      for (var i = 0; i < paths.length; i++) state.dupChecked[paths[i]] = avgSize;
      // Refresh visible checkboxes and exact sizes from current page
      fetchDuplicatePage(res.totalBytes);
      addLog("Auto-selected " + paths.length + " extra copies (" + strategy + " kept).", "info");
    }).catch(function (e) { addLog("ERR auto-select: " + e.message, "err"); });
  }

  function deleteCheckedDuplicates() {
    var paths = Object.keys(state.dupChecked);
    if (paths.length === 0) return;
    var totalBytes = 0;
    for (var i = 0; i < paths.length; i++) totalBytes += Number(state.dupChecked[paths[i]] || 0);

    if (!confirm("Move " + paths.length + " checked duplicate item(s) (" + fmtBytes(totalBytes) + ") to the Windows Recycle Bin?")) return;

    api("POST", "/api/fs/recycle", { paths: paths, jobId: state.dupJobId || "" }).then(function (res) {
      state.dupChecked = {};
      updateDupCheckedBar();
      addLog("Recycled " + (res.recycledCount || 0) + " duplicate item(s).", res.failedCount ? "warn" : "ok");
      fetchDuplicatePage();
      loadSystemStatus();
    }).catch(function (e) { addLog("ERR delete: " + e.message, "err"); });
  }

  function fetchDuplicatePage(overrideTotalBytes) {
    if (!state.dupJobId) return;
    var q = encodeURIComponent($("dup-filter-q").value || "");
    var sort = encodeURIComponent($("dup-filter-sort").value || "wasted");
    api("GET", "/api/jobs/" + state.dupJobId + "/results?page=" + state.dupPage + "&pageSize=100&q=" + q + "&sort=" + sort)
      .then(function (data) {
        var tb = $("dup-tbody");
        tb.innerHTML = "";
        var items = data.items || [];
        if (items.length === 0) {
          tb.innerHTML = '<tr><td colspan="7" class="muted">No duplicate groups found.</td></tr>';
        } else {
          var frag = document.createDocumentFragment();
          items.forEach(function (g) {
            (g.files || []).forEach(function (f, idx) {
              var tr = document.createElement("tr");
              var itemSz = (f.sizeBytes && f.sizeBytes > 0) ? f.sizeBytes : g.sizeBytes;
              var isChecked = state.dupChecked.hasOwnProperty(f.fullPath);
              if (isChecked) state.dupChecked[f.fullPath] = itemSz;

              var grpCell = idx === 0 ? ('<span class="tag tag-info">' + esc(g.badge || "Group") + ' #' + g.groupId + '</span>') : '';
              var szCell = idx === 0 ? fmtBytes(g.sizeBytes) : (f.sizeBytes && f.sizeBytes !== g.sizeBytes ? fmtBytes(f.sizeBytes) : "");
              var cpCell = idx === 0 ? String(g.fileCount) : "";
              var det = f.details || (f.lastModified || "");

              tr.innerHTML =
                '<td class="chk-col"><input type="checkbox" class="dup-row-chk"' + (isChecked ? ' checked' : '') + '></td>' +
                '<td>' + grpCell + '</td>' +
                '<td class="num">' + szCell + '</td>' +
                '<td class="num">' + cpCell + '</td>' +
                '<td class="mono" title="' + esc(f.fullPath) + '">' + esc(f.fullPath) + '</td>' +
                '<td class="muted">' + esc(det) + '</td>' +
                '<td><button class="btn btn-xs" data-open="' + esc(f.fullPath) + '">Open</button> <button class="btn btn-xs" data-copy="' + esc(f.fullPath) + '">Copy</button></td>';

              var cb = tr.querySelector(".dup-row-chk");
              cb.onchange = function () {
                if (this.checked) state.dupChecked[f.fullPath] = itemSz;
                else delete state.dupChecked[f.fullPath];
                updateDupCheckedBar();
              };

              tr.oncontextmenu = function (ev) {
                ev.preventDefault();
                showContextMenu(ev.clientX, ev.clientY, f.fullPath, state.dupJobId || "");
              };
              frag.appendChild(tr);
            });
          });
          tb.appendChild(frag);

          var oBtns = tb.querySelectorAll("[data-open]");
          for (var i = 0; i < oBtns.length; i++) oBtns[i].onclick = function () { api("POST", "/api/system/open-folder", { path: this.getAttribute("data-open") }); };
          var cBtns = tb.querySelectorAll("[data-copy]");
          for (var j = 0; j < cBtns.length; j++) cBtns[j].onclick = function () { copyText(this.getAttribute("data-copy")); };
        }
        updateDupCheckedBar();
        if (overrideTotalBytes !== undefined && Object.keys(state.dupChecked).length > 0) {
          $("dup-checked-info").textContent = Object.keys(state.dupChecked).length + " checked (" + fmtBytes(overrideTotalBytes) + ")";
        }
        renderPager($("dup-pagination"), data.page, data.totalPages, data.total, function (p) { state.dupPage = p; fetchDuplicatePage(); });
      });
  }

  // ---------------- Drive Catalogs View (Spacedrive style) ----------------
  function loadCatalogs() {
    api("GET", "/api/catalog/list").then(function (list) {
      state.catalogs = list || [];
      renderCatalogTable();
      renderStatusBar();
    });
  }

  function renderCatalogTable() {
    var tb = $("catalog-tbody");
    tb.innerHTML = "";
    var drivesByLetter = {};
    ((state.system && state.system.drives) || []).forEach(function (d) {
      drivesByLetter[d.driveLetter] = d;
    });

    var readyCount = 0;
    state.catalogs.forEach(function (c) {
      var cs = c.stats;
      if (c.hasCatalog) readyCount++;
      var statusTag = '<span class="tag tag-offline">NONE</span>';
      if (c.hasCatalog && cs) {
        statusTag = cs.mode === "Full" ? '<span class="tag tag-new">FULL SHA-256</span>' : (cs.mode === "Hybrid" ? '<span class="tag tag-info">HYBRID</span>' : '<span class="tag tag-dup">METADATA</span>');
      }

      var capHtml = '<span class="muted">Offline</span>';
      var drv = c.driveLetter ? drivesByLetter[c.driveLetter] : null;
      if (drv && drv.totalBytes > 0) {
        var pct = Math.round((drv.usedBytes / drv.totalBytes) * 100);
        capHtml = '<div class="cap-wrap"><div class="cap-bar"><div class="cap-fill' + (pct > 90 ? ' warn' : '') + '" style="width:' + pct + '%"></div></div><span class="tabular muted">' + pct + '%</span></div>';
      }

      var dotHtml = '<span class="dot ' + (c.isMounted ? 'dot-on' : 'dot-off') + '"></span>';
      var actions = c.isMounted && c.targetPath
        ? '<button class="btn btn-xs" data-cat-fast="' + esc(c.targetPath) + '">Update</button> <button class="btn btn-xs" data-cat-full="' + esc(c.targetPath) + '">Full Hash</button>'
        : '<span class="muted">Unplugged</span>';

      var tr = document.createElement("tr");
      tr.innerHTML =
        '<td>' + dotHtml + '<strong>' + esc(c.name) + '</strong> ' + (c.driveLetter ? ('(' + esc(c.driveLetter) + ':)') : '') + '</td>' +
        '<td class="mono muted">' + esc(c.serialNumber || "") + '</td>' +
        '<td>' + capHtml + '</td>' +
        '<td>' + statusTag + '</td>' +
        '<td class="num">' + (cs ? Number(cs.totalFiles || 0).toLocaleString() : "—") + '</td>' +
        '<td class="num">' + (cs ? fmtBytes(cs.totalBytes || 0) : "—") + '</td>' +
        '<td class="muted">' + (cs ? fmtTimeAgo(cs.lastUpdatedUtc) : "—") + '</td>' +
        '<td>' + actions + '</td>';
      tb.appendChild(tr);
    });
    $("catalog-summary").textContent = readyCount + " catalog(s)";

    var fBtns = tb.querySelectorAll("[data-cat-fast]");
    for (var i = 0; i < fBtns.length; i++) fBtns[i].onclick = function () { startCatalog(this.getAttribute("data-cat-fast"), true); };
    var hBtns = tb.querySelectorAll("[data-cat-full]");
    for (var j = 0; j < hBtns.length; j++) hBtns[j].onclick = function () { startCatalog(this.getAttribute("data-cat-full"), false); };
  }

  function startCatalog(targetPath, metadataOnly) {
    api("POST", "/api/catalog/update", {
      targetPath: targetPath,
      metadataOnly: metadataOnly,
      maxThreads: parseInt($("set-threads").value, 10) || 4
    }).then(function (job) {
      trackJob(job);
      addLog("Catalog (" + (metadataOnly ? "Metadata" : "Full SHA-256") + "): " + targetPath, "info");
    }).catch(function (e) { addLog("ERR catalog: " + e.message, "err"); });
  }

  // ---------------- NAS Share View ----------------
  function populateSharingPickers() {
    var sel = $("share-ssd-letter");
    var prev = sel.value;
    sel.innerHTML = "";
    ((state.system && state.system.drives) || []).forEach(function (d) {
      if (d.isSystemDrive) return;
      var o = document.createElement("option");
      o.value = d.driveLetter;
      o.textContent = d.driveLetter + ": (" + d.volumeLabel + ")";
      if (d.isLikelyExternal && !prev) o.selected = true;
      sel.appendChild(o);
    });
    if (prev) sel.value = prev;
  }

  function updateShareModeUI() {
    var m = state.shareMode;
    $("share-staging-row").classList.toggle("hidden", m === "ExternalSsdOnly");
    $("share-staging-name-row").classList.toggle("hidden", m === "ExternalSsdOnly");
    $("share-ssd-row").classList.toggle("hidden", m === "StagingOnly");
  }

  function applySharingSetup() {
    var createUser = $("share-create-user").checked;
    var user = createUser ? $("share-username").value.trim() : "";
    var pwd = createUser ? $("share-password").value : "";
    var pwd2 = createUser ? $("share-password-confirm").value : "";
    if (createUser && (!user || !pwd || pwd !== pwd2)) {
      addLog("ERR NAS Setup: Check username and matching passwords.", "err");
      return;
    }
    var btn = $("btn-apply-sharing");
    btn.disabled = true;
    api("POST", "/api/sharing/setup", {
      mode: state.shareMode,
      stagingPath: $("share-staging-path").value.trim(),
      stagingShareName: $("share-staging-name").value.trim(),
      ssdDriveLetter: state.shareMode === "StagingOnly" ? "" : $("share-ssd-letter").value,
      ssdShareName: $("share-ssd-name").value.trim(),
      createNasUser: user,
      password: pwd
    }).then(function (res) {
      var logBox = $("share-setup-log");
      logBox.classList.remove("hidden");
      logBox.textContent = (res.logs && res.logs.length) ? res.logs.join("\n") : (res.message || "");
      addLog(res.message || "NAS setup finished.", res.ok ? "ok" : "warn");
      if (res.ok) {
        $("share-password").value = "";
        $("share-password-confirm").value = "";
        loadSystemStatus();
      }
    }).catch(function (e) { addLog("ERR NAS Setup: " + e.message, "err"); })
      .finally(function () { btn.disabled = false; });
  }

  function renderNasRightTables() {
    var sys = state.system || {};
    var ip = (sys.lanIps && sys.lanIps.length > 0) ? sys.lanIps[0] : "<PC-IP>";
    var tailIp = (sys.tailscaleIps && sys.tailscaleIps.length > 0) ? sys.tailscaleIps[0] : "<Tailscale-IP>";
    var share = state.shareMode === "ExternalSsdOnly"
      ? ($("share-ssd-name").value.trim() || "ExternalSSD")
      : ($("share-staging-name").value.trim() || "NAS_Inbox");

    var rows = [
      ["Windows", "\\\\" + ip + "\\" + share],
      ["Mac / iOS", "smb://" + ip + "/" + share],
      ["Android", "Host: " + ip + " | Share: " + share],
      ["Tailscale", "smb://" + tailIp + "/" + share]
    ];
    var epTb = $("nas-endpoints-tbody");
    epTb.innerHTML = "";
    rows.forEach(function (r) {
      var tr = document.createElement("tr");
      tr.innerHTML = '<td><strong>' + esc(r[0]) + '</strong></td><td class="mono">' + esc(r[1]) + '</td><td><button class="btn btn-xs" data-ep="' + esc(r[1]) + '">Copy</button></td>';
      epTb.appendChild(tr);
    });
    var btns = epTb.querySelectorAll("[data-ep]");
    for (var i = 0; i < btns.length; i++) btns[i].onclick = function () { copyText(this.getAttribute("data-ep")); };

    var hTb = $("nas-health-tbody");
    var sharesTxt = ((sys.smbShares || []).map(function (s) { return s.name; }).join(", ")) || "None";
    var smbOk = (sys.lanmanStatus || "").toLowerCase() === "running";
    hTb.innerHTML =
      '<tr><td>LanmanServer</td><td>' + (smbOk ? '<span class="tag tag-new">RUNNING</span>' : '<span class="tag tag-inuse">' + esc(sys.lanmanStatus) + '</span>') + '</td><td class="muted">' + esc(sys.computerName || "") + '</td></tr>' +
      '<tr><td>LAN IPv4</td><td>' + (sys.lanIps && sys.lanIps.length ? '<span class="tag tag-new">OK</span>' : '<span class="tag tag-dup">NONE</span>') + '</td><td class="mono">' + esc((sys.lanIps || []).join(", ")) + '</td></tr>' +
      '<tr><td>Tailscale</td><td>' + (sys.tailscaleIps && sys.tailscaleIps.length ? '<span class="tag tag-new">OK</span>' : '<span class="tag tag-offline">OFF</span>') + '</td><td class="mono">' + esc((sys.tailscaleIps || []).join(", ") || "Not active") + '</td></tr>' +
      '<tr><td>SMB Shares</td><td><span class="tag tag-info">' + (sys.smbShares ? sys.smbShares.length : 0) + '</span></td><td class="mono">' + esc(sharesTxt) + '</td></tr>';
  }

  // ---------------- Jobs & SSE ----------------
  function trackJob(job) {
    if (!job || !job.id) return;
    state.runningJobs[job.id] = job;
    state.activeJobId = job.id;
    updateJobUI(job);
  }

  function updateJobUI(job) {
    var running = job && job.status === "running";
    $("dock-progress").classList.toggle("hidden", !running);
    $("btn-sync-cancel").classList.toggle("hidden", !(running && (job.type === "sync_preview" || job.type === "sync_run" || job.type === "fs_transfer")));
    $("btn-dup-cancel").classList.toggle("hidden", !(running && job.type === "duplicate_scan"));
    $("sb-led").className = "led " + (running ? "led-busy" : "led-ok");

    if (running) {
      var p = job.progress || {};
      var pct = Math.max(0, Math.min(100, Math.round(p.Percent || 0)));
      $("dock-prog-stage").textContent = p.Stage || "RUN";
      $("dock-bar-fill").style.width = pct + "%";
      $("dock-prog-pct").textContent = pct + "%";
      $("dock-prog-speed").textContent = (job.speedMBps && job.speedMBps > 0.05) ? (job.speedMBps.toFixed(1) + " MB/s") : "";
      $("sb-state").textContent = "State: " + (p.Message || job.title);
    } else {
      $("sb-state").textContent = "State: Ready";
    }
  }

  function handleSseJob(evName, job) {
    if (!job || !job.id) return;
    if (job.status === "running") {
      state.runningJobs[job.id] = job;
      if (!state.activeJobId || state.activeJobId === job.id) {
        state.activeJobId = job.id;
        updateJobUI(job);
      }
      return;
    }

    delete state.runningJobs[job.id];
    if (state.activeJobId === job.id) {
      state.activeJobId = null;
      updateJobUI(null);
    }

    state.completedJobs.unshift(job);
    renderDockCompleted();
    updateDockTabCounts();

    var msg = (job.progress && job.progress.Message) ? job.progress.Message : (job.errorMessage || job.status);
    addLog("[" + job.status.toUpperCase() + "] " + job.title + " — " + msg, job.status === "completed" ? "ok" : (job.status === "cancelled" ? "warn" : "err"));

    if (evName === "job_completed") {
      if (job.type === "sync_preview") populatePreviewDockAndTags(job);
      else if (job.type === "sync_run" || job.type === "fs_transfer") { loadSystemStatus(); switchDockTab("completed"); }
      else if (job.type === "duplicate_scan") loadDuplicateResults(job);
      else if (job.type === "catalog_update") loadCatalogs();
    } else if (evName === "job_cancelled") {
      loadSystemStatus();
    }
  }

  function connectSse() {
    var es = new EventSource("/api/events");
    ["job_progress", "job_completed", "job_cancelled", "job_failed"].forEach(function (evName) {
      es.addEventListener(evName, function (ev) {
        try { handleSseJob(evName, JSON.parse(ev.data)); } catch (e) { }
      });
    });
  }

  // ---------------- Context Menu, Splitters & Utilities ----------------
  function showContextMenu(x, y, path, jobId) {
    state.ctxPath = path;
    state.ctxJobId = jobId || "";
    var m = $("ctx-menu");
    m.style.left = Math.min(x, window.innerWidth - 165) + "px";
    m.style.top = Math.min(y, window.innerHeight - 95) + "px";
    m.classList.remove("hidden");
  }

  function hideContextMenu() { $("ctx-menu").classList.add("hidden"); }

  function renderPager(el, page, totalPages, total, onPage) {
    el.innerHTML = '<span>Page ' + page + ' / ' + totalPages + ' (' + total.toLocaleString() + ' items)</span>' +
      '<div class="row-gap"><button class="btn btn-xs" id="pg-prev">Prev</button><button class="btn btn-xs" id="pg-next">Next</button></div>';
    $("pg-prev").disabled = page <= 1;
    $("pg-next").disabled = page >= totalPages;
    $("pg-prev").onclick = function () { onPage(page - 1); };
    $("pg-next").onclick = function () { onPage(page + 1); };
  }

  function parseCommaList(raw) {
    if (!raw || !raw.trim()) return [];
    return raw.split(",").map(function (s) { return s.trim(); }).filter(Boolean);
  }

  function initSplitters() {
    var vs = $("pane-splitter");
    vs.onmousedown = function (e) {
      e.preventDefault();
      var container = $("dual-panes");
      var rect = container.getBoundingClientRect();
      function onMove(ev) {
        var pct = Math.max(20, Math.min(80, ((ev.clientX - rect.left) / rect.width) * 100));
        $("pane-left").style.flex = "0 0 " + pct + "%";
        $("pane-right").style.flex = "1 1 " + (100 - pct) + "%";
      }
      function onUp() {
        document.removeEventListener("mousemove", onMove);
        document.removeEventListener("mouseup", onUp);
      }
      document.addEventListener("mousemove", onMove);
      document.addEventListener("mouseup", onUp);
    };

    var hs = $("dock-splitter");
    hs.onmousedown = function (e) {
      e.preventDefault();
      var startY = e.clientY;
      var startH = $("bottom-dock").offsetHeight;
      $("bottom-dock").classList.remove("collapsed");
      function onMove(ev) {
        var nextH = Math.max(80, Math.min(420, startH + (startY - ev.clientY)));
        document.documentElement.style.setProperty("--dock-h", nextH + "px");
      }
      function onUp() {
        document.removeEventListener("mousemove", onMove);
        document.removeEventListener("mouseup", onUp);
      }
      document.addEventListener("mousemove", onMove);
      document.addEventListener("mouseup", onUp);
    };
  }

  function init() {
    initTheme();
    initSplitters();

    var tbTabs = document.querySelectorAll(".tb-tab");
    for (var i = 0; i < tbTabs.length; i++) {
      tbTabs[i].onclick = function () { switchView(this.getAttribute("data-view")); };
    }

    var dTabs = document.querySelectorAll(".dock-tab");
    for (var j = 0; j < dTabs.length; j++) {
      dTabs[j].onclick = function () { switchDockTab(this.getAttribute("data-dock")); };
    }

    $("btn-dock-toggle").onclick = function () {
      var d = $("bottom-dock");
      d.classList.toggle("collapsed");
      this.innerHTML = d.classList.contains("collapsed") ? "&#9652;" : "&#9662;";
    };

    $("btn-global-refresh").onclick = loadSystemStatus;

    $("btn-open-settings").onclick = function () { $("settings-modal").classList.remove("hidden"); };
    $("btn-close-settings").onclick = function () { $("settings-modal").classList.add("hidden"); };
    $("btn-save-settings").onclick = function () { $("settings-modal").classList.add("hidden"); addLog("Settings saved.", "ok"); };

    $("left-up").onclick = function () { paneGoUp("left"); };
    $("right-up").onclick = function () { paneGoUp("right"); };
    $("left-browse").onclick = function () { pickFolder($("left-path").value, "Source Folder", function (p) { setPaneLivePath("left", p); }); };
    $("right-browse").onclick = function () { pickFolder($("right-path").value, "Target Drive", function (p) { setPaneLivePath("right", p); }); };
    $("left-path").onkeydown = function (e) { if (e.key === "Enter") setPaneLivePath("left", this.value.trim()); };
    $("right-path").onkeydown = function (e) { if (e.key === "Enter") setPaneLivePath("right", this.value.trim()); };
    $("left-filter").oninput = function () { state.panes.left.filter = this.value; renderPaneTable("left", state.panes.left.lastData); };
    $("right-filter").oninput = function () { state.panes.right.filter = this.value; renderPaneTable("right", state.panes.right.lastData); };

    var sortHeaders = document.querySelectorAll("th.sortable");
    for (var k = 0; k < sortHeaders.length; k++) {
      sortHeaders[k].onclick = function () {
        var side = this.getAttribute("data-pane");
        var col = this.getAttribute("data-sort");
        var p = state.panes[side];
        if (p.sortCol === col) p.sortAsc = !p.sortAsc;
        else { p.sortCol = col; p.sortAsc = true; }
        renderPaneTable(side, p.lastData);
      };
    }

    $("sync-mode-copy").onclick = function () { state.syncMode = "copy"; this.classList.add("active"); $("sync-mode-move").classList.remove("active"); };
    $("sync-mode-move").onclick = function () { state.syncMode = "move"; this.classList.add("active"); $("sync-mode-copy").classList.remove("active"); };
    $("btn-sync-preview").onclick = startSyncPreview;
    $("btn-sync-run").onclick = startSyncRun;
    $("btn-swap-panes").onclick = swapPanes;
    $("btn-xfer-copy").onclick = function () { transferChecked("copy"); };
    $("btn-xfer-move").onclick = function () { transferChecked("move"); };
    $("btn-xfer-del").onclick = deleteCheckedInPanes;
    $("btn-sync-cancel").onclick = function () { if (state.activeJobId) api("POST", "/api/jobs/" + state.activeJobId + "/cancel", {}); };

    $("btn-dup-add-folder").onclick = function () {
      pickFolder("E:\\", "Scan Folder", function (p) {
        if (state.dupCustomPaths.indexOf(p) < 0) state.dupCustomPaths.push(p);
        renderDupCustomPaths();
      });
    };
    $("btn-dup-scan").onclick = startDuplicateScan;
    $("btn-dup-cancel").onclick = function () { if (state.activeJobId) api("POST", "/api/jobs/" + state.activeJobId + "/cancel", {}); };
    $("dup-filter-q").oninput = function () { state.dupPage = 1; fetchDuplicatePage(); };
    $("dup-filter-sort").onchange = function () { state.dupPage = 1; fetchDuplicatePage(); };
    $("btn-dup-keep-oldest").onclick = function () { autoSelectDuplicates("oldest"); };
    $("btn-dup-keep-newest").onclick = function () { autoSelectDuplicates("newest"); };
    $("btn-dup-keep-shortest").onclick = function () { autoSelectDuplicates("shortest"); };
    $("btn-dup-clear-sel").onclick = function () { state.dupChecked = {}; fetchDuplicatePage(); };
    $("btn-dup-delete").onclick = deleteCheckedDuplicates;

    $("btn-catalog-custom").onclick = function () { pickFolder("F:\\", "Catalog Folder", function (p) { startCatalog(p, true); }); };
    $("btn-catalog-refresh").onclick = loadCatalogs;

    var radios = document.querySelectorAll('input[name="shareMode"]');
    for (var m = 0; m < radios.length; m++) {
      radios[m].onchange = function () { state.shareMode = this.value; updateShareModeUI(); renderNasRightTables(); };
    }
    $("share-staging-browse").onclick = function () { pickFolder($("share-staging-path").value, "Inbox Folder", function (p) { $("share-staging-path").value = p; }); };
    $("share-create-user").onchange = function () { $("share-user-fields").classList.toggle("hidden", !this.checked); };
    $("btn-apply-sharing").onclick = applySharingSetup;
    $("share-staging-name").oninput = renderNasRightTables;
    $("share-ssd-name").oninput = renderNasRightTables;

    document.addEventListener("click", hideContextMenu);
    $("ctx-open-explorer").onclick = function () { api("POST", "/api/system/open-folder", { path: state.ctxPath }); };
    $("ctx-copy-path").onclick = function () { copyText(state.ctxPath); };
    $("ctx-recycle").onclick = function () {
      var p = state.ctxPath;
      if (!p) return;
      if (!confirm("Move to Windows Recycle Bin?\n\n" + p)) return;
      api("POST", "/api/fs/recycle", { paths: [p], jobId: state.ctxJobId || "" }).then(function (res) {
        addLog("Recycled: " + p, res.failedCount ? "warn" : "ok");
        if (state.ctxJobId && state.ctxJobId === state.dupJobId) {
          delete state.dupChecked[p];
          fetchDuplicatePage();
        } else {
          refreshPane("left");
          refreshPane("right");
        }
        loadSystemStatus();
      }).catch(function (e) { addLog("ERR recycle: " + e.message, "err"); });
    };

    document.addEventListener("keydown", function (e) {
      if (e.key === "F5") {
        e.preventDefault();
        loadSystemStatus();
      } else if (e.key === "Escape") {
        hideContextMenu();
        if (!$("settings-modal").classList.contains("hidden")) {
          $("settings-modal").classList.add("hidden");
        } else if (state.activeJobId) {
          api("POST", "/api/jobs/" + state.activeJobId + "/cancel", {});
        }
      }
    });

    window.addEventListener("beforeunload", function (e) {
      if (Object.keys(state.runningJobs).length > 0) {
        e.preventDefault();
        e.returnValue = "A NasTools job is running.";
        return e.returnValue;
      }
    });

    addLog("NasTools ready.", "ok");
    connectSse();
    loadSystemStatus();
    renderDockQueue();
    renderDockSkipped();
    renderDockCompleted();
    updateDockTabCounts();
  }

  document.addEventListener("DOMContentLoaded", init);
})();
