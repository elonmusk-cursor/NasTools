(function () {
  "use strict";

  var state = {
    system: null,
    catalogs: [],
    reports: [],
    activeJobId: null,
    activeJobType: null,
    runningJobs: {},
    syncMode: "copy",
    syncPreviewJobId: null,
    syncPage: 1,
    dupJobId: null,
    dupPage: 1,
    dupCustomPaths: [],
    shareMode: "StagingOnly",
    deviceTab: "ios"
  };

  function $(id) { return document.getElementById(id); }

  function escapeHtml(s) {
    if (s === null || s === undefined) return "";
    return String(s)
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;")
      .replace(/'/g, "&#39;");
  }

  function formatBytes(bytes) {
    var b = Number(bytes || 0);
    if (b < 1024) return b + " B";
    if (b < 1048576) return (b / 1024).toFixed(1) + " KB";
    if (b < 1073741824) return (b / 1048576).toFixed(2) + " MB";
    if (b < 1099511627776) return (b / 1073741824).toFixed(2) + " GB";
    return (b / 1099511627776).toFixed(2) + " TB";
  }

  function formatTimeAgo(isoStr) {
    if (!isoStr) return "Never";
    var d = new Date(isoStr);
    if (isNaN(d.getTime())) return isoStr;
    var diffSec = Math.max(0, Math.floor((Date.now() - d.getTime()) / 1000));
    if (diffSec < 60) return "Just now";
    if (diffSec < 3600) return Math.floor(diffSec / 60) + "m ago";
    if (diffSec < 86400) return Math.floor(diffSec / 3600) + "h ago";
    return Math.floor(diffSec / 86400) + "d ago";
  }

  function toast(msg, kind) {
    var host = $("toast-host");
    var el = document.createElement("div");
    el.className = "toast " + (kind || "");
    el.textContent = msg;
    host.appendChild(el);
    setTimeout(function () {
      if (el.parentNode) el.parentNode.removeChild(el);
    }, 4200);
  }

  function copyText(text) {
    if (navigator.clipboard && navigator.clipboard.writeText) {
      navigator.clipboard.writeText(text).then(function () {
        toast("Copied to clipboard: " + text, "ok");
      });
    } else {
      var ta = document.createElement("textarea");
      ta.value = text;
      document.body.appendChild(ta);
      ta.select();
      document.execCommand("copy");
      document.body.removeChild(ta);
      toast("Copied to clipboard", "ok");
    }
  }

  function api(method, url, body) {
    var opts = {
      method: method,
      credentials: "same-origin",
      headers: {}
    };
    if (body !== undefined && body !== null) {
      opts.headers["Content-Type"] = "application/json";
      opts.body = JSON.stringify(body);
    }
    return fetch(url, opts).then(function (resp) {
      return resp.text().then(function (txt) {
        var data = {};
        try { data = txt ? JSON.parse(txt) : {}; } catch (e) { data = { error: txt }; }
        if (!resp.ok) {
          throw new Error((data && data.error) ? data.error : ("HTTP " + resp.status));
        }
        return data;
      });
    });
  }

  // ---------------- Theme ----------------
  function initTheme() {
    var saved = localStorage.getItem("nastools_theme");
    if (!saved && window.matchMedia && window.matchMedia("(prefers-color-scheme: dark)").matches) {
      saved = "dark";
    }
    applyTheme(saved === "dark" ? "dark" : "light");
    $("theme-toggle").addEventListener("click", function () {
      var cur = document.documentElement.getAttribute("data-theme") === "dark" ? "dark" : "light";
      var next = cur === "dark" ? "light" : "dark";
      localStorage.setItem("nastools_theme", next);
      applyTheme(next);
    });
  }

  function applyTheme(theme) {
    if (theme === "dark") {
      document.documentElement.setAttribute("data-theme", "dark");
      $("theme-label").textContent = "Light Mode";
    } else {
      document.documentElement.removeAttribute("data-theme");
      $("theme-label").textContent = "Dark Mode";
    }
  }

  // ---------------- Navigation ----------------
  function switchView(viewName) {
    var navs = document.querySelectorAll(".nav-item");
    for (var i = 0; i < navs.length; i++) {
      navs[i].classList.toggle("active", navs[i].getAttribute("data-view") === viewName);
    }
    var views = document.querySelectorAll(".view");
    for (var j = 0; j < views.length; j++) {
      views[j].classList.toggle("active", views[j].id === "view-" + viewName);
    }
    if (viewName === "catalog") loadCatalogs();
    if (viewName === "duplicates") loadPastReports();
  }

  // ---------------- System & Home ----------------
  function loadSystemStatus() {
    return api("GET", "/api/system/status").then(function (data) {
      state.system = data;
      renderHome();
      populateSyncPickers();
      populateDuplicatePickers();
      populateSharingPickers();
      renderDeviceGuide();
    }).catch(function (err) {
      toast("Failed to read system status: " + err.message, "err");
    });
  }

  function renderHome() {
    var sys = state.system;
    if (!sys) return;

    var smbOk = (sys.lanmanStatus || "").toLowerCase() === "running";
    $("home-smb-status").innerHTML = smbOk
      ? '<span class="badge badge-ok">Ready</span>'
      : '<span class="badge badge-warn">' + escapeHtml(sys.lanmanStatus) + '</span>';

    var lanIps = sys.lanIps || [];
    if (lanIps.length > 0) {
      $("home-lan-ip").innerHTML = '<span class="mono">' + escapeHtml(lanIps[0]) + '</span>' +
        ' <button class="btn btn-secondary btn-sm" id="copy-lan-ip">Copy</button>';
      $("copy-lan-ip").onclick = function () { copyText(lanIps[0]); };
    } else {
      $("home-lan-ip").textContent = "Not detected";
    }

    var shares = sys.smbShares || [];
    if (shares.length > 0) {
      $("home-shares-list").innerHTML = shares.map(function (s) {
        return '<span class="badge badge-info">' + escapeHtml(s.name) + '</span>';
      }).join(" ");
    } else {
      $("home-shares-list").innerHTML = '<span class="muted">None set up yet</span>';
    }

    var drives = sys.drives || [];
    var grid = $("home-drives-grid");
    grid.innerHTML = "";
    drives.forEach(function (d) {
      var usedPct = d.totalBytes > 0 ? Math.round((d.usedBytes / d.totalBytes) * 100) : 0;
      var badge = '<span class="badge badge-muted">Not Cataloged Yet</span>';
      if (d.hasCatalog && d.catalogStats) {
        var cs = d.catalogStats;
        var modeTxt = cs.mode === "Full" ? "Offline Ready" : (cs.mode === "Hybrid" ? "Hybrid Catalog" : "Fast Catalog");
        badge = '<span class="badge badge-ok">' + modeTxt + ' &bull; ' + formatTimeAgo(cs.lastUpdatedUtc) + '</span>';
      }
      var card = document.createElement("div");
      card.className = "drive-card";
      card.innerHTML =
        '<div class="drive-head">' +
          '<div><strong>' + escapeHtml(d.volumeLabel) + '</strong> <span class="muted">(' + escapeHtml(d.fileSystem) + ')</span></div>' +
          '<span class="drive-letter">' + escapeHtml(d.driveLetter) + ':</span>' +
        '</div>' +
        badge +
        '<div class="bar-track"><div class="bar-fill ' + (usedPct > 90 ? "warn" : "") + '" style="width:' + usedPct + '%"></div></div>' +
        '<div class="row-between muted tabular" style="font-size:12px">' +
          '<span>' + formatBytes(d.freeBytes) + ' free</span>' +
          '<span>' + formatBytes(d.totalBytes) + ' total</span>' +
        '</div>';
      grid.appendChild(card);
    });

    renderRecentJobs(sys.jobs || []);
  }

  function renderRecentJobs(jobs) {
    var box = $("home-recent-jobs");
    if (!jobs || jobs.length === 0) {
      box.innerHTML = '<div class="muted">No tasks run in this session yet.</div>';
      return;
    }
    var html = '<div class="table-wrap"><table class="data-table"><thead><tr><th>Task</th><th>Status</th><th>Details</th></tr></thead><tbody>';
    jobs.slice(0, 6).forEach(function (j) {
      var badgeCls = j.status === "completed" ? "badge-ok" : (j.status === "running" ? "badge-info" : (j.status === "cancelled" ? "badge-warn" : "badge-err"));
      var msg = (j.progress && j.progress.Message) ? j.progress.Message : (j.errorMessage || "");
      html += '<tr><td>' + escapeHtml(j.title) + '</td><td><span class="badge ' + badgeCls + '">' + escapeHtml(j.status) + '</span></td><td class="muted">' + escapeHtml(msg) + '</td></tr>';
    });
    html += '</tbody></table></div>';
    box.innerHTML = html;
  }

  // ---------------- Path Validation & COM Picker ----------------
  function pickFolder(initialPath, title, onPicked) {
    api("POST", "/api/system/pick-folder", { initialPath: initialPath || "D:\\", title: title || "Select a folder" })
      .then(function (res) {
        if (!res.cancelled && res.path) {
          onPicked(res.path);
        }
      })
      .catch(function (err) { toast("Folder picker failed: " + err.message, "err"); });
  }

  function validatePathField(path, infoEl) {
    if (!path || !path.trim()) {
      infoEl.innerHTML = "";
      return;
    }
    api("POST", "/api/system/validate-path", { path: path.trim() }).then(function (res) {
      if (res.exists) {
        infoEl.innerHTML = '<span style="color:var(--emerald)">Found (' + escapeHtml(res.fileSystem) + ' &bull; ' + formatBytes(res.freeBytes) + ' free)</span>';
      } else {
        infoEl.innerHTML = '<span style="color:var(--amber)">Folder does not exist yet</span>';
      }
    }).catch(function () {});
  }

  // ---------------- Smart Sync ----------------
  function populateSyncPickers() {
    var sys = state.system;
    if (!sys) return;

    var srcChips = $("sync-src-chips");
    srcChips.innerHTML = "";
    addChip(srcChips, "PC Inbox (D:\\NAS_Staging)", function () {
      $("sync-src-input").value = "D:\\NAS_Staging";
      validatePathField("D:\\NAS_Staging", $("sync-src-info"));
    });

    var dstChips = $("sync-dst-chips");
    dstChips.innerHTML = "";
    var preferredExt = null;
    (sys.drives || []).forEach(function (d) {
      if (d.isSystemDrive) return;
      addChip(dstChips, d.volumeLabel + " (" + d.driveLetter + ":)", function () {
        $("sync-dst-input").value = d.rootPath;
        validatePathField(d.rootPath, $("sync-dst-info"));
      });
      if (!preferredExt && (d.isLikelyExternal || d.hasCatalog)) preferredExt = d.rootPath;
    });

    if (!$("sync-dst-input").value && preferredExt) {
      $("sync-dst-input").value = preferredExt;
    }
    validatePathField($("sync-src-input").value, $("sync-src-info"));
    validatePathField($("sync-dst-input").value, $("sync-dst-info"));
  }

  function addChip(container, label, onClick) {
    var btn = document.createElement("button");
    btn.type = "button";
    btn.className = "chip";
    btn.textContent = label;
    btn.onclick = onClick;
    container.appendChild(btn);
  }

  function startSyncPreview() {
    var src = $("sync-src-input").value.trim();
    var dst = $("sync-dst-input").value.trim();
    if (!src || !dst) {
      toast("Pick both a Source folder and a Destination drive.", "warn");
      return;
    }
    var excludes = parseCommaList($("sync-excludes").value);
    api("POST", "/api/sync/preview", { sourcePath: src, targetPath: dst, excludeDirs: excludes })
      .then(function (job) {
        trackActiveJob(job);
        toast("Checking incoming files against Drive Catalog...", "");
      })
      .catch(function (err) { toast(err.message, "err"); });
  }

  function startSyncRun() {
    var src = $("sync-src-input").value.trim();
    var dst = $("sync-dst-input").value.trim();
    if (!src || !dst) {
      toast("Pick both a Source folder and a Destination drive.", "warn");
      return;
    }
    var moveMode = state.syncMode === "move";
    var deletePerm = $("sync-move-removal").value === "permanent";
    if (moveMode && deletePerm) {
      if (!confirm("Move mode is set to DELETE permanently after copying. Are you sure?")) return;
    }
    api("POST", "/api/sync/run", {
      sourcePath: src,
      targetPath: dst,
      targetSubDir: $("sync-subdir").value.trim(),
      conflictPolicy: $("sync-conflict").value,
      moveMode: moveMode,
      deletePermanently: deletePerm,
      fastMetadataInit: $("sync-fast-init").checked,
      excludeDirs: parseCommaList($("sync-excludes").value)
    }).then(function (job) {
      trackActiveJob(job);
      toast("Sync started...", "");
    }).catch(function (err) { toast(err.message, "err"); });
  }

  function renderSyncPreviewSummary(job) {
    var s = job.summary || {};
    $("sync-results-card").classList.remove("hidden");
    $("sync-kpi-grid").innerHTML =
      kpiHtml("New Files (To Copy)", (s.newCount || 0) + " (" + formatBytes(s.newBytes || 0) + ")", "var(--emerald)") +
      kpiHtml("Already on SSD", s.dupDestCount || 0, "var(--amber)") +
      kpiHtml("Duplicates in Inbox", s.dupBatchCount || 0, "var(--amber)") +
      kpiHtml("Space Saved", formatBytes(s.savedBytes || 0), "var(--primary)") +
      kpiHtml("In Use / Skipped", s.inUseCount || 0, "var(--muted)") +
      kpiHtml("Needs SSD Plugged In", s.needsTargetCheckCount || 0, "var(--muted)");
    state.syncPreviewJobId = job.id;
    state.syncPage = 1;
    fetchSyncPreviewPage();
  }

  function fetchSyncPreviewPage() {
    if (!state.syncPreviewJobId) return;
    var q = encodeURIComponent($("sync-filter-q").value || "");
    var status = encodeURIComponent($("sync-filter-status").value || "All");
    var sort = encodeURIComponent($("sync-filter-sort").value || "path");
    api("GET", "/api/jobs/" + state.syncPreviewJobId + "/results?page=" + state.syncPage + "&pageSize=100&q=" + q + "&status=" + status + "&sort=" + sort)
      .then(function (data) {
        var tbody = $("sync-table-body");
        tbody.innerHTML = "";
        var items = data.items || [];
        if (items.length === 0) {
          tbody.innerHTML = '<tr><td colspan="4" class="muted">No matching files on this view.</td></tr>';
        } else {
          items.forEach(function (it) {
            var st = it.Status || "";
            var badge = statusBadge(st);
            var detail = it.ExistingMatchPath ? ("Matches: " + it.ExistingMatchPath) : (it.ErrorMessage || "Ready to copy");
            var tr = document.createElement("tr");
            tr.innerHTML =
              "<td>" + badge + "</td>" +
              '<td class="mono">' + escapeHtml(it.SourceRelativePath) + "</td>" +
              '<td class="num">' + formatBytes(it.Size) + "</td>" +
              '<td class="muted">' + escapeHtml(detail) + "</td>";
            tbody.appendChild(tr);
          });
        }
        renderPagination($("sync-pagination"), data.page, data.totalPages, data.total, function (p) {
          state.syncPage = p;
          fetchSyncPreviewPage();
        });
      });
  }

  function statusBadge(st) {
    if (st === "New") return '<span class="badge badge-ok">New</span>';
    if (st === "DuplicateOnDestination") return '<span class="badge badge-warn">Already on SSD</span>';
    if (st === "DuplicateInBatch") return '<span class="badge badge-warn">Dup in Inbox</span>';
    if (st === "InUse") return '<span class="badge badge-info">In Use</span>';
    if (st === "NeedsTargetCheck") return '<span class="badge badge-muted">Needs SSD</span>';
    return '<span class="badge badge-err">' + escapeHtml(st) + '</span>';
  }

  // ---------------- Find Duplicates ----------------
  function populateDuplicatePickers() {
    var sys = state.system;
    if (!sys) return;

    var czkPill = $("dup-czk-status");
    if (sys.czkawkaAvailable) {
      czkPill.innerHTML = '<span class="badge badge-ok">Czkawka Ready</span>' +
        (sys.ffmpegAvailable ? ' <span class="badge badge-ok">ffmpeg Ready</span>' : ' <span class="badge badge-muted">No ffmpeg (videos disabled)</span>');
    } else {
      czkPill.innerHTML = '<span class="badge badge-muted">Czkawka CLI not detected</span>';
    }
    updateDupModeUI();

    var box = $("dup-drive-checks");
    box.innerHTML = "";
    (sys.drives || []).forEach(function (d) {
      if (d.isSystemDrive) return;
      var lbl = document.createElement("label");
      lbl.className = "drive-check-card";
      lbl.innerHTML =
        '<input type="checkbox" class="dup-drive-cb" value="' + escapeHtml(d.rootPath) + '">' +
        '<div><strong>' + escapeHtml(d.volumeLabel) + ' (' + escapeHtml(d.driveLetter) + ':)</strong>' +
        '<div class="muted" style="font-size:12px">' + formatBytes(d.usedBytes) + ' used &bull; ' + escapeHtml(d.fileSystem) + '</div></div>';
      box.appendChild(lbl);
    });
  }

  function renderDupCustomPaths() {
    var box = $("dup-custom-paths");
    box.innerHTML = "";
    state.dupCustomPaths.forEach(function (p, idx) {
      var chip = document.createElement("span");
      chip.className = "chip";
      chip.innerHTML = '<span class="mono">' + escapeHtml(p) + '</span> &times;';
      chip.title = "Click to remove";
      chip.onclick = function () {
        state.dupCustomPaths.splice(idx, 1);
        renderDupCustomPaths();
      };
      box.appendChild(chip);
    });
  }

  function updateDupModeUI() {
    var mode = $("dup-scan-mode").value;
    $("dup-czk-image-opts").classList.toggle("hidden", mode !== "similar_images");
    $("dup-czk-music-opts").classList.toggle("hidden", mode !== "similar_music");
    var emptyLbl = $("dup-skip-empty").closest ? $("dup-skip-empty").closest("label") : $("dup-skip-empty").parentNode;
    if (emptyLbl) emptyLbl.classList.toggle("hidden", mode !== "sha256");
  }

  function startDuplicateScan() {
    var targets = [];
    var cbs = document.querySelectorAll(".dup-drive-cb");
    for (var i = 0; i < cbs.length; i++) {
      if (cbs[i].checked) targets.push(cbs[i].value);
    }
    var extra = $("dup-extra-path").value.trim();
    if (extra) targets.push(extra);
    state.dupCustomPaths.forEach(function (p) { if (targets.indexOf(p) < 0) targets.push(p); });

    if (targets.length === 0) {
      toast("Select at least one drive or add a folder to scan.", "warn");
      return;
    }

    var scanMode = $("dup-scan-mode").value || "sha256";
    api("POST", "/api/duplicates/scan", {
      paths: targets,
      excludeDirs: parseCommaList($("dup-excludes").value),
      includeEmptyFiles: !$("dup-skip-empty").checked,
      maxThreads: parseInt($("dup-threads").value, 10) || 4,
      scanMode: scanMode,
      imageMaxDiff: parseInt($("dup-img-diff").value, 10) || 5,
      imageHashSize: parseInt($("dup-img-hashsize").value, 10) || 16,
      musicMethod: $("dup-music-method").value || "TAGS"
    }).then(function (job) {
      trackActiveJob(job);
      toast("Read-only scan started (" + scanMode + ")...", "");
    }).catch(function (err) { toast(err.message, "err"); });
  }

  function renderDuplicateSummary(job) {
    var s = job.summary || {};
    $("dup-results-card").classList.remove("hidden");
    $("dup-kpi-grid").innerHTML =
      kpiHtml("Files Scanned", (s.totalFilesScanned || 0).toLocaleString(), "var(--text)") +
      kpiHtml("Duplicate Groups", (s.groupCount || 0).toLocaleString(), "var(--primary)") +
      kpiHtml("Extra Copies", (s.totalDuplicateFiles || 0).toLocaleString(), "var(--amber)") +
      kpiHtml("Reclaimable Space", formatBytes(s.totalWastedBytes || 0), "var(--emerald)");

    var htmlBtn = $("btn-dup-open-html");
    if (s.htmlReportPath) {
      htmlBtn.classList.remove("hidden");
      htmlBtn.onclick = function () {
        api("POST", "/api/system/open-report", { path: s.htmlReportPath });
      };
    } else {
      htmlBtn.classList.add("hidden");
    }

    state.dupJobId = job.id;
    state.dupPage = 1;
    fetchDuplicatePage();
    loadPastReports();
  }

  function fetchDuplicatePage() {
    if (!state.dupJobId) return;
    var q = encodeURIComponent($("dup-filter-q").value || "");
    var sort = encodeURIComponent($("dup-filter-sort").value || "wasted");
    api("GET", "/api/jobs/" + state.dupJobId + "/results?page=" + state.dupPage + "&pageSize=100&q=" + q + "&sort=" + sort)
      .then(function (data) {
        var box = $("dup-groups-list");
        box.innerHTML = "";
        var items = data.items || [];
        if (items.length === 0) {
          box.innerHTML = '<div class="muted">No duplicate groups match your filter.</div>';
        } else {
          items.forEach(function (g) {
            var grp = document.createElement("div");
            grp.className = "dup-group";
            var badgeTxt = g.badge ? (escapeHtml(g.badge) + " #" + g.groupId) : ("Group #" + g.groupId);
            var sizePart = g.sizeBytes > 0 ? (formatBytes(g.sizeBytes) + (g.fileCount > 1 ? " each" : "")) : "";
            var head =
              '<div class="dup-group-head">' +
                '<div><span class="badge badge-info">' + badgeTxt + '</span> &nbsp;' +
                g.fileCount + (g.fileCount === 1 ? ' item' : ' items') +
                (sizePart ? (' &bull; ' + sizePart) : '') +
                (g.wastedBytes > 0 ? (' &bull; <strong style="color:var(--amber)">Reclaimable: ' + formatBytes(g.wastedBytes) + '</strong>') : '') +
                '</div>' +
                '<div class="mono muted">' + escapeHtml((g.sha256 || "").slice(0, 24)) + '</div>' +
              '</div>';
            var rows = (g.files || []).map(function (f) {
              var metaLine = [];
              if (f.lastModified) metaLine.push("Modified: " + f.lastModified);
              if (f.sizeBytes > 0 && f.sizeBytes !== g.sizeBytes) metaLine.push(formatBytes(f.sizeBytes));
              if (f.details) metaLine.push(f.details);
              return '<div class="dup-file-row">' +
                '<div><div class="dup-file-path">' + escapeHtml(f.fullPath) + '</div>' +
                '<div class="muted" style="font-size:11.5px">' + escapeHtml(metaLine.join(" • ")) + '</div></div>' +
                '<div class="row-gap">' +
                  '<button class="btn btn-secondary btn-sm" data-open="' + escapeHtml(f.fullPath) + '">Open Folder</button>' +
                  '<button class="btn btn-ghost btn-sm" data-copy="' + escapeHtml(f.fullPath) + '">Copy</button>' +
                '</div>' +
              '</div>';
            }).join("");
            grp.innerHTML = head + rows;
            box.appendChild(grp);
          });

          var openBtns = box.querySelectorAll("[data-open]");
          for (var i = 0; i < openBtns.length; i++) {
            openBtns[i].onclick = function () {
              api("POST", "/api/system/open-folder", { path: this.getAttribute("data-open") });
            };
          }
          var copyBtns = box.querySelectorAll("[data-copy]");
          for (var j = 0; j < copyBtns.length; j++) {
            copyBtns[j].onclick = function () {
              copyText(this.getAttribute("data-copy"));
            };
          }
        }
        renderPagination($("dup-pagination"), data.page, data.totalPages, data.total, function (p) {
          state.dupPage = p;
          fetchDuplicatePage();
        });
      });
  }

  function loadPastReports() {
    api("GET", "/api/duplicates/reports").then(function (list) {
      state.reports = list || [];
      var sel = $("dup-past-reports");
      sel.innerHTML = '<option value="">Past Reports (' + state.reports.length + ')…</option>';
      state.reports.forEach(function (r) {
        var opt = document.createElement("option");
        opt.value = r.htmlPath;
        opt.textContent = r.name + " (" + formatTimeAgo(r.createdUtc) + ")";
        sel.appendChild(opt);
      });
    }).catch(function () {});
  }

  // ---------------- Drive Catalog ----------------
  function loadCatalogs() {
    api("GET", "/api/catalog/list").then(function (list) {
      state.catalogs = list || [];
      renderCatalogs();
    }).catch(function (err) { toast(err.message, "err"); });
  }

  function renderCatalogs() {
    var grid = $("catalog-list");
    grid.innerHTML = "";
    state.catalogs.forEach(function (c) {
      var cs = c.stats;
      var badge = '<span class="badge badge-muted">Not Cataloged Yet</span>';
      var details = '<div class="muted" style="font-size:12.5px">No Master File List created for this drive yet.</div>';
      if (c.hasCatalog && cs) {
        var badgeCls = cs.mode === "Full" ? "badge-ok" : "badge-info";
        var modeName = cs.mode === "Full" ? "Full Offline Ready" : (cs.mode === "Hybrid" ? "Hybrid (Metadata + Cached Hashes)" : "Fast Metadata Mode");
        badge = '<span class="badge ' + badgeCls + '">' + modeName + '</span>';
        details =
          '<div class="muted tabular" style="font-size:12.5px;margin-top:6px">' +
          '<strong>' + (cs.totalFiles || 0).toLocaleString() + '</strong> files (' + formatBytes(cs.totalBytes || 0) + ') &bull; ' +
          (cs.hashedFiles || 0).toLocaleString() + ' hashed &bull; Updated ' + formatTimeAgo(cs.lastUpdatedUtc) +
          '</div>';
      }

      var card = document.createElement("div");
      card.className = "drive-card";
      var actions = "";
      if (c.isMounted && c.targetPath) {
        actions =
          '<div class="action-bar">' +
            '<button class="btn btn-primary btn-sm" data-cat-fast="' + escapeHtml(c.targetPath) + '">' + (c.hasCatalog ? "Quick Refresh" : "Fast Catalog (Seconds)") + '</button>' +
            '<button class="btn btn-secondary btn-sm" data-cat-full="' + escapeHtml(c.targetPath) + '">Full Offline SHA-256</button>' +
          '</div>';
      }
      card.innerHTML =
        '<div class="drive-head"><strong>' + escapeHtml(c.name) + '</strong>' +
        (c.driveLetter ? '<span class="drive-letter">' + escapeHtml(c.driveLetter) + ':</span>' : '') +
        '</div>' + badge + details + actions;
      grid.appendChild(card);
    });

    var fastBtns = grid.querySelectorAll("[data-cat-fast]");
    for (var i = 0; i < fastBtns.length; i++) {
      fastBtns[i].onclick = function () { startCatalogUpdate(this.getAttribute("data-cat-fast"), true); };
    }
    var fullBtns = grid.querySelectorAll("[data-cat-full]");
    for (var j = 0; j < fullBtns.length; j++) {
      fullBtns[j].onclick = function () { startCatalogUpdate(this.getAttribute("data-cat-full"), false); };
    }
  }

  function startCatalogUpdate(targetPath, metadataOnly) {
    api("POST", "/api/catalog/update", {
      targetPath: targetPath,
      metadataOnly: metadataOnly,
      maxThreads: 4
    }).then(function (job) {
      trackActiveJob(job);
      toast((metadataOnly ? "Fast metadata catalog" : "Full SHA-256 catalog") + " started for " + targetPath, "");
    }).catch(function (err) { toast(err.message, "err"); });
  }

  // ---------------- Phone & Mac Sharing ----------------
  function populateSharingPickers() {
    var sys = state.system;
    if (!sys) return;
    var sel = $("share-ssd-letter");
    var prev = sel.value;
    sel.innerHTML = "";
    (sys.drives || []).forEach(function (d) {
      if (d.isSystemDrive) return;
      var opt = document.createElement("option");
      opt.value = d.driveLetter;
      opt.textContent = d.driveLetter + ": (" + d.volumeLabel + " - " + formatBytes(d.freeBytes) + " free)";
      if (d.isLikelyExternal && !prev) opt.selected = true;
      sel.appendChild(opt);
    });
    if (prev) sel.value = prev;
  }

  function updateShareModeUI() {
    var m = state.shareMode;
    var cards = document.querySelectorAll(".mode-card");
    for (var i = 0; i < cards.length; i++) {
      cards[i].classList.toggle("selected", cards[i].getAttribute("data-mode") === m);
    }
    $("share-staging-row").classList.toggle("hidden", m === "ExternalSsdOnly");
    $("share-ssd-row").classList.toggle("hidden", m === "StagingOnly");
  }

  function applySharingSetup() {
    var createUser = $("share-create-user").checked;
    var username = createUser ? $("share-username").value.trim() : "";
    var pwd = createUser ? $("share-password").value : "";
    var pwd2 = createUser ? $("share-password-confirm").value : "";

    if (createUser) {
      if (!username) { toast("Enter a NAS username or uncheck the local user box.", "warn"); return; }
      if (!pwd) { toast("Enter a password for '" + username + "'.", "warn"); return; }
      if (pwd !== pwd2) { toast("Passwords do not match.", "err"); return; }
    }

    var btn = $("btn-apply-sharing");
    btn.disabled = true;
    btn.textContent = "Waiting for Admin approval…";

    api("POST", "/api/sharing/setup", {
      mode: state.shareMode,
      stagingPath: $("share-staging-path").value.trim(),
      stagingShareName: $("share-staging-name").value.trim(),
      ssdDriveLetter: state.shareMode === "StagingOnly" ? "" : $("share-ssd-letter").value,
      ssdShareName: $("share-ssd-name").value.trim(),
      createNasUser: username,
      password: pwd
    }).then(function (res) {
      var box = $("share-setup-result");
      box.classList.remove("hidden");
      var logsHtml = (res.logs && res.logs.length) ? '<div class="setup-logs">' + escapeHtml(res.logs.join("\n")) + '</div>' : "";
      if (res.cancelled) {
        box.innerHTML = '<span class="badge badge-warn">Cancelled</span> ' + escapeHtml(res.message);
        toast(res.message, "warn");
      } else if (res.ok) {
        box.innerHTML = '<span class="badge badge-ok">Ready</span> ' + escapeHtml(res.message) + logsHtml;
        $("share-password").value = "";
        $("share-password-confirm").value = "";
        toast("Wi-Fi Sharing configured!", "ok");
        loadSystemStatus();
      } else {
        box.innerHTML = '<span class="badge badge-err">Error</span> ' + escapeHtml(res.message) + logsHtml;
        toast("Sharing setup reported an error.", "err");
      }
    }).catch(function (err) {
      toast("Sharing setup failed: " + err.message, "err");
    }).finally(function () {
      btn.disabled = false;
      btn.textContent = "Apply Sharing Settings (UAC Admin Prompt)";
    });
  }

  function renderDeviceGuide() {
    var sys = state.system || {};
    var ip = (sys.lanIps && sys.lanIps.length > 0) ? sys.lanIps[0] : "<PC-LAN-IP>";
    var tailIp = (sys.tailscaleIps && sys.tailscaleIps.length > 0) ? sys.tailscaleIps[0] : "<Tailscale-IP>";
    var share = $("share-staging-name").value.trim() || "NAS_Inbox";
    if (state.shareMode === "ExternalSsdOnly") share = $("share-ssd-name").value.trim() || "ExternalSSD";

    var body = $("device-guide-body");
    var t = state.deviceTab;
    var smbUrl = "smb://" + ip + "/" + share;
    var winPath = "\\\\" + ip + "\\" + share;

    if (t === "ios") {
      body.innerHTML =
        "<p>Use Apple's built-in <strong>Files</strong> app (no extra app required):</p>" +
        "<ol><li>Open the <strong>Files</strong> app on your iPhone or iPad.</li>" +
        "<li>Tap the <strong>&hellip;</strong> button (top right) &rarr; <strong>Connect to Server</strong>.</li>" +
        "<li>Paste this server address and tap <strong>Connect</strong>:</li></ol>" +
        copyBox(smbUrl) +
        "<p class='muted'>Choose <strong>Registered User</strong> and enter your NAS username &amp; password.</p>";
    } else if (t === "mac") {
      body.innerHTML =
        "<p>Connect directly from <strong>Finder</strong>:</p>" +
        "<ol><li>Open <strong>Finder</strong> and press <strong>Cmd + K</strong> (Go &rarr; Connect to Server).</li>" +
        "<li>Enter this address and click <strong>Connect</strong>:</li></ol>" +
        copyBox(smbUrl) +
        "<p class='muted'>Select <strong>Registered User</strong> and sign in with your NAS username &amp; password.</p>";
    } else if (t === "android") {
      body.innerHTML =
        "<p>Use <strong>CX File Explorer</strong> or <strong>Solid Explorer</strong> from the Play Store:</p>" +
        "<ol><li>Open the app &rarr; <strong>Network</strong> &rarr; <strong>New Location</strong> &rarr; <strong>SMB</strong>.</li>" +
        "<li>Enter Host IP and Share Name:</li></ol>" +
        copyBox("Host: " + ip + "   Share: " + share) +
        "<p class='muted'>Enter your NAS username &amp; password (leave Domain blank).</p>";
    } else if (t === "windows") {
      body.innerHTML =
        "<p>Open from any other Windows PC on your Wi-Fi:</p>" +
        "<ol><li>Open <strong>File Explorer</strong> (Win + E) and click the top address bar.</li>" +
        "<li>Paste this path and press Enter:</li></ol>" +
        copyBox(winPath) +
        "<p class='muted'>Right-click the folder &rarr; <strong>Map network drive</strong> to keep it pinned under This PC.</p>";
    } else {
      body.innerHTML =
        "<p>Access safely from outside your home Wi-Fi without opening router ports:</p>" +
        "<ol><li>Install <strong>Tailscale</strong> (free personal plan) on this PC and on your phone / Mac / iPad.</li>" +
        "<li>Sign into the same Tailscale account on both devices.</li>" +
        "<li>Use your PC's Tailscale IP in the exact same SMB address:</li></ol>" +
        copyBox("smb://" + tailIp + "/" + share);
    }

    var btns = body.querySelectorAll("[data-copy-box]");
    for (var i = 0; i < btns.length; i++) {
      btns[i].onclick = function () { copyText(this.getAttribute("data-copy-box")); };
    }
  }

  function copyBox(val) {
    return '<div class="code-copy-box"><span>' + escapeHtml(val) + '</span>' +
      '<button class="btn btn-secondary btn-sm" data-copy-box="' + escapeHtml(val) + '">Copy</button></div>';
  }

  // ---------------- Active Job Tracking & SSE ----------------
  function trackActiveJob(job) {
    if (!job || !job.id) return;
    state.runningJobs[job.id] = job;
    state.activeJobId = job.id;
    state.activeJobType = job.type;
    updateJobBanner(job);
  }

  function updateJobBanner(job) {
    var banner = $("active-job-banner");
    if (!job || job.status !== "running") {
      banner.classList.add("hidden");
      return;
    }
    banner.classList.remove("hidden");
    var p = job.progress || {};
    $("banner-stage").textContent = p.Stage || "Running";
    $("banner-title").textContent = job.title || "Working...";
    $("banner-msg").textContent = p.Message || "";
    var pct = Math.max(0, Math.min(100, Math.round(p.Percent || 0)));
    $("banner-bar").style.width = pct + "%";
    $("banner-pct").textContent = pct + "%";
    $("banner-speed").textContent = (job.speedMBps && job.speedMBps > 0.05) ? (job.speedMBps.toFixed(1) + " MB/s") : "";
  }

  function handleJobEvent(evtName, job) {
    if (!job || !job.id) return;
    if (job.status === "running") {
      state.runningJobs[job.id] = job;
      if (!state.activeJobId || state.activeJobId === job.id) {
        state.activeJobId = job.id;
        updateJobBanner(job);
      }
      return;
    }

    delete state.runningJobs[job.id];
    if (state.activeJobId === job.id) {
      $("active-job-banner").classList.add("hidden");
      state.activeJobId = null;
    }

    if (evtName === "job_completed") {
      if (job.type === "sync_preview") {
        renderSyncPreviewSummary(job);
        toast("Safe Preview ready!", "ok");
      } else if (job.type === "sync_run") {
        var s = job.summary || {};
        toast("Sync complete! Copied " + (s.copiedCount || 0) + " new files, skipped " + (s.dupSkippedCount || 0) + " duplicates.", "ok");
        loadSystemStatus();
      } else if (job.type === "duplicate_scan") {
        renderDuplicateSummary(job);
        toast("Duplicate scan complete!", "ok");
      } else if (job.type === "catalog_update") {
        toast("Drive Catalog updated!", "ok");
        loadCatalogs();
        loadSystemStatus();
      }
    } else if (evtName === "job_cancelled") {
      toast((job.progress && job.progress.Message) ? job.progress.Message : "Task cancelled.", "warn");
      loadSystemStatus();
      loadCatalogs();
    } else if (evtName === "job_failed") {
      toast("Task failed: " + (job.errorMessage || "Unknown error"), "err");
      loadSystemStatus();
    }
  }

  function connectSse() {
    var es = new EventSource("/api/events");
    es.onopen = function () {
      $("conn-pill").classList.remove("offline");
      $("conn-pill").lastElementChild.textContent = "Connected";
    };
    es.onerror = function () {
      $("conn-pill").classList.add("offline");
      $("conn-pill").lastElementChild.textContent = "Reconnecting…";
    };
    ["job_progress", "job_completed", "job_cancelled", "job_failed"].forEach(function (evName) {
      es.addEventListener(evName, function (ev) {
        try {
          var job = JSON.parse(ev.data);
          handleJobEvent(evName, job);
        } catch (e) { }
      });
    });
  }

  // ---------------- Utilities ----------------
  function kpiHtml(label, val, color) {
    return '<div class="kpi-box"><div class="kpi-label">' + escapeHtml(label) +
      '</div><div class="kpi-val" style="color:' + (color || "var(--text)") + '">' + escapeHtml(val) + '</div></div>';
  }

  function renderPagination(container, page, totalPages, totalItems, onPage) {
    container.innerHTML = "";
    var info = document.createElement("div");
    info.className = "muted tabular";
    info.textContent = "Page " + page + " of " + totalPages + " (" + totalItems.toLocaleString() + " items)";
    var btns = document.createElement("div");
    btns.className = "row-gap";

    var prev = document.createElement("button");
    prev.className = "btn btn-secondary btn-sm";
    prev.textContent = "Previous";
    prev.disabled = page <= 1;
    prev.onclick = function () { onPage(page - 1); };

    var next = document.createElement("button");
    next.className = "btn btn-secondary btn-sm";
    next.textContent = "Next";
    next.disabled = page >= totalPages;
    next.onclick = function () { onPage(page + 1); };

    btns.appendChild(prev);
    btns.appendChild(next);
    container.appendChild(info);
    container.appendChild(btns);
  }

  function parseCommaList(raw) {
    if (!raw || !raw.trim()) return [];
    return raw.split(",").map(function (s) { return s.trim(); }).filter(Boolean);
  }

  // ---------------- Bind Events ----------------
  function init() {
    initTheme();

    var navs = document.querySelectorAll(".nav-item");
    for (var i = 0; i < navs.length; i++) {
      navs[i].addEventListener("click", function () {
        switchView(this.getAttribute("data-view"));
      });
    }
    var quickCards = document.querySelectorAll("[data-nav]");
    for (var j = 0; j < quickCards.length; j++) {
      quickCards[j].addEventListener("click", function () {
        switchView(this.getAttribute("data-nav"));
      });
    }

    $("btn-refresh-home").onclick = loadSystemStatus;

    // Banner cancel
    $("banner-cancel-btn").onclick = function () {
      if (!state.activeJobId) return;
      api("POST", "/api/jobs/" + state.activeJobId + "/cancel", {});
      toast("Cancelling safely…", "warn");
    };

    // Smart Sync bindings
    $("sync-src-browse").onclick = function () {
      pickFolder($("sync-src-input").value, "Choose Source Folder (PC Inbox)", function (p) {
        $("sync-src-input").value = p;
        validatePathField(p, $("sync-src-info"));
      });
    };
    $("sync-dst-browse").onclick = function () {
      pickFolder($("sync-dst-input").value, "Choose Destination SSD Drive or Folder", function (p) {
        $("sync-dst-input").value = p;
        validatePathField(p, $("sync-dst-info"));
      });
    };
    $("sync-src-input").addEventListener("input", function () { validatePathField(this.value, $("sync-src-info")); });
    $("sync-dst-input").addEventListener("input", function () { validatePathField(this.value, $("sync-dst-info")); });

    $("sync-mode-copy").onclick = function () {
      state.syncMode = "copy";
      $("sync-mode-copy").classList.add("active");
      $("sync-mode-move").classList.remove("active");
    };
    $("sync-mode-move").onclick = function () {
      state.syncMode = "move";
      $("sync-mode-move").classList.add("active");
      $("sync-mode-copy").classList.remove("active");
    };
    $("sync-adv-toggle").onclick = function () {
      $("sync-adv-drawer").classList.toggle("hidden");
    };
    $("btn-sync-preview").onclick = startSyncPreview;
    $("btn-sync-run").onclick = startSyncRun;
    $("sync-filter-q").addEventListener("input", function () { state.syncPage = 1; fetchSyncPreviewPage(); });
    $("sync-filter-status").addEventListener("change", function () { state.syncPage = 1; fetchSyncPreviewPage(); });
    $("sync-filter-sort").addEventListener("change", function () { state.syncPage = 1; fetchSyncPreviewPage(); });

    // Duplicates bindings
    $("dup-scan-mode").addEventListener("change", updateDupModeUI);
    $("btn-dup-add-folder").onclick = function () {
      pickFolder($("dup-extra-path").value || "E:\\", "Choose Folder to Scan for Duplicates", function (p) {
        if (state.dupCustomPaths.indexOf(p) < 0) state.dupCustomPaths.push(p);
        renderDupCustomPaths();
      });
    };
    $("dup-adv-toggle").onclick = function () {
      $("dup-adv-drawer").classList.toggle("hidden");
    };
    $("btn-dup-scan").onclick = startDuplicateScan;
    $("dup-filter-q").addEventListener("input", function () { state.dupPage = 1; fetchDuplicatePage(); });
    $("dup-filter-sort").addEventListener("change", function () { state.dupPage = 1; fetchDuplicatePage(); });
    $("dup-past-reports").addEventListener("change", function () {
      $("btn-open-past-report").classList.toggle("hidden", !this.value);
    });
    $("btn-open-past-report").onclick = function () {
      var v = $("dup-past-reports").value;
      if (v) api("POST", "/api/system/open-report", { path: v });
    };

    // Catalog bindings
    $("btn-catalog-custom").onclick = function () {
      pickFolder("F:\\", "Choose Drive or Folder to Catalog", function (p) {
        startCatalogUpdate(p, true);
      });
    };

    // Sharing bindings
    var modeCards = document.querySelectorAll(".mode-card");
    for (var k = 0; k < modeCards.length; k++) {
      modeCards[k].addEventListener("click", function () {
        state.shareMode = this.getAttribute("data-mode");
        var r = this.querySelector("input[type=radio]");
        if (r) r.checked = true;
        updateShareModeUI();
        renderDeviceGuide();
      });
    }
    $("share-staging-browse").onclick = function () {
      pickFolder($("share-staging-path").value, "Choose PC Inbox Folder to Share", function (p) {
        $("share-staging-path").value = p;
      });
    };
    $("share-create-user").addEventListener("change", function () {
      $("share-user-fields").classList.toggle("hidden", !this.checked);
    });
    $("btn-apply-sharing").onclick = applySharingSetup;
    $("share-staging-name").addEventListener("input", renderDeviceGuide);
    $("share-ssd-name").addEventListener("input", renderDeviceGuide);

    var devTabs = document.querySelectorAll("#device-tabs .tab-btn");
    for (var m = 0; m < devTabs.length; m++) {
      devTabs[m].addEventListener("click", function () {
        for (var x = 0; x < devTabs.length; x++) devTabs[x].classList.remove("active");
        this.classList.add("active");
        state.deviceTab = this.getAttribute("data-dev");
        renderDeviceGuide();
      });
    }

    // Warn before closing while a job is running
    window.addEventListener("beforeunload", function (e) {
      if (Object.keys(state.runningJobs).length > 0) {
        e.preventDefault();
        e.returnValue = "A NasTools sync, index, or scan job is currently running.";
        return e.returnValue;
      }
    });

    connectSse();
    loadSystemStatus();
    loadPastReports();
  }

  document.addEventListener("DOMContentLoaded", init);
})();
