// ARK Repo Tracer: the home flow (read → check access → lend access → trace), the progress page, and the
// report's small interactions. No dependencies. Text from the server is always set with textContent.
(function () {
  "use strict";

  var $ = function (id) { return document.getElementById(id); };
  var csrf = function () {
    var el = document.querySelector('#csrf input[name="__RequestVerificationToken"]');
    return el ? el.value : "";
  };
  var base = document.querySelector(".brand") ? document.querySelector(".brand").getAttribute("href") : "/";
  var url = function (path) { return base.replace(/\/$/, "") + path; };

  function post(path, fields) {
    var body = new URLSearchParams();
    Object.keys(fields || {}).forEach(function (k) { if (fields[k] != null && fields[k] !== "") body.append(k, fields[k]); });
    return fetch(url(path), {
      method: "POST",
      headers: { "X-CSRF-TOKEN": csrf(), "Content-Type": "application/x-www-form-urlencoded" },
      body: body,
      credentials: "same-origin"
    }).then(function (r) {
      if (r.status === 429) return { status: "busy", ok: false, message: "Too many requests from your address. Wait a few minutes and try again." };
      if (!r.ok) return { status: "error", ok: false, message: "The request was refused. Reload the page and try again." };
      return r.json();
    });
  }

  function el(tag, cls, text) {
    var n = document.createElement(tag);
    if (cls) n.className = cls;
    if (text != null) n.textContent = text;
    return n;
  }

  // Writes a line of status into a ".read" strip: text or nodes, set with textContent only.
  function sayIn(target, nodes, isError) {
    if (!target) return;
    target.textContent = "";
    target.classList.toggle("err", !!isError);
    (Array.isArray(nodes) ? nodes : [nodes]).forEach(function (n) { target.appendChild(typeof n === "string" ? el("span", null, n) : n); });
  }

  // A one-time approval on GitHub (the device flow). ui names the elements: go, wait, code, link, state; fail(message)
  // reports a refusal to start. purpose asks for the scopes of that page. onGranted(handle) runs once, when approved.
  function deviceFlow(ui, purpose, approvedText, onGranted) {
    var timer = null;
    if (!ui.go) return { stop: function () { } };
    ui.go.addEventListener("click", function () {
      ui.go.disabled = true;
      post("/auth/github/device", purpose ? { purpose: purpose } : {}).then(function (r) {
        ui.go.disabled = false;
        if (!r.ok) { ui.fail(r.message || "GitHub did not start the authorisation."); return; }
        ui.wait.hidden = false;
        ui.code.textContent = r.code;
        ui.link.href = r.url;
        ui.link.textContent = r.url.replace(/^https?:\/\//, "");
        ui.state.textContent = "Waiting for you to approve…";
        clearInterval(timer);
        timer = setInterval(function () {
          post("/auth/github/device/poll", { handle: r.handle }).then(function (p) {
            if (p.state === "granted") {
              clearInterval(timer);
              ui.state.textContent = approvedText;
              onGranted(r.handle);
            } else if (p.state === "denied" || p.state === "expired" || p.state === "error") {
              clearInterval(timer);
              ui.state.textContent = p.message || "The authorisation did not complete.";
            }
          }).catch(function () { /* keep waiting */ });
        }, Math.max(2, r.interval || 5) * 1000);
      }).catch(function () { ui.go.disabled = false; });
    });
    return { stop: function () { clearInterval(timer); ui.wait.hidden = true; } };
  }

  // ---------- theme ----------
  var themeBtn = $("theme");
  if (themeBtn) {
    themeBtn.addEventListener("click", function () {
      var root = document.documentElement;
      var current = root.getAttribute("data-theme") || (matchMedia("(prefers-color-scheme: dark)").matches ? "dark" : "light");
      var next = current === "dark" ? "light" : "dark";
      root.setAttribute("data-theme", next);
      try { localStorage.setItem("ark-theme", next); } catch (e) { /* not stored */ }
    });
  }

  // ---------- tooltips for charts ----------
  var tip = $("tip");
  if (tip) {
    var show = function (target, x, y) {
      tip.textContent = target.getAttribute("data-tip");
      tip.classList.add("on");
      var w = tip.offsetWidth, h = tip.offsetHeight;
      var left = Math.min(window.innerWidth - w - 8, Math.max(8, x + 14));
      var top = y + 18 + h > window.innerHeight ? y - h - 10 : y + 18;
      tip.style.left = left + "px";
      tip.style.top = top + "px";
    };
    document.addEventListener("mousemove", function (e) {
      var t = e.target.closest ? e.target.closest("[data-tip]") : null;
      if (t) show(t, e.clientX, e.clientY); else tip.classList.remove("on");
    });
    document.addEventListener("focusin", function (e) {
      var t = e.target.closest ? e.target.closest("[data-tip]") : null;
      if (!t) return;
      var r = t.getBoundingClientRect();
      show(t, r.left + r.width / 2, r.top + r.height / 2);
    });
    document.addEventListener("focusout", function () { tip.classList.remove("on"); });
    document.addEventListener("scroll", function () { tip.classList.remove("on"); }, { passive: true });
  }

  // ---------- home: the tracer ----------
  var form = $("tracer");
  if (form) {
    var input = $("repo"), go = $("go"), read = $("read"), access = $("access"), steps = $("steps");
    var hint = read.firstElementChild.cloneNode(true);
    var grant = null, seq = 0, busy = false, device = null;

    var setStep = function (n) {
      if (!steps) return;
      Array.prototype.forEach.call(steps.children, function (li) {
        var s = +li.getAttribute("data-step");
        li.classList.toggle("on", s === n);
        li.classList.toggle("done", s < n);
      });
    };

    var say = function (nodes, isError) { sayIn(read, nodes, isError); };

    var resolve = function () {
      var value = input.value.trim();
      var mine = ++seq;
      if (!value) { say(hint.cloneNode(true)); return; }
      post("/trace/resolve", { input: value }).then(function (r) {
        if (mine !== seq || busy) return;
        if (!r.ok) { say(r.message || "That does not look like a repository.", true); return; }
        var parts = [el("span", "chip good", r.provider), el("b", null, r.name)];
        if (r.branch) parts.push(el("span", "chip", "branch " + r.branch));
        if (r.hasCredential) parts.push(el("span", "chip warn", "credential found in the link"));
        (r.notes || []).forEach(function (n) { parts.push(el("span", null, n)); });
        say(parts);
      }).catch(function () { /* offline while typing: stay quiet */ });
    };
    var debounce;
    input.addEventListener("input", function () {
      clearTimeout(debounce);
      debounce = setTimeout(resolve, 220);
      if (!access.hidden) hideAccess();
    });
    if (input.value.trim()) resolve();

    var hideAccess = function () {
      access.hidden = true;
      $("token").value = "";
      $("username").value = "";
      if (device) device.stop();
      grant = null;
      setStep(1);
    };
    $("access-cancel").addEventListener("click", hideAccess);

    var showAccess = function (r) {
      access.hidden = false;
      setStep(3);
      $("access-title").textContent = r.state === "AuthFailed" ? "That credential was not accepted" : (r.repo.name + " needs your permission");
      $("access-msg").textContent = r.message;
      $("device").hidden = !r.deviceFlow;
      var help = r.help || {};
      $("help-label").textContent = help.label || "Read-only access token";
      var link = $("help-url");
      link.hidden = !help.url;
      if (help.url) link.href = help.url;
      var list = $("help-steps");
      list.textContent = "";
      (help.steps || []).forEach(function (s) { list.appendChild(el("li", null, s)); });
      $("user-field").hidden = !help.username;
      $("fields").classList.toggle("solo", !help.username);
      $("token").focus();
      access.scrollIntoView({ block: "nearest", behavior: "smooth" });
    };

    var start = function () {
      var value = input.value.trim();
      if (!value || busy) return;
      busy = true;
      go.disabled = true;
      $("lend").disabled = true;
      setStep(2);
      say("Asking the host whether this repository can be read…");
      post("/trace/start", { input: value, token: $("token").value, username: $("username").value, grant: grant }).then(function (r) {
        busy = false;
        go.disabled = false;
        $("lend").disabled = false;
        $("token").value = "";   // never keep a token in the page longer than the one request
        if (r.status === "started") {
          setStep(4);
          say(r.reused ? "Nothing has been pushed since this repository was last traced. Opening that report…" : "Access settled. Starting the trace…");
          window.location.href = r.url;
        } else if (r.status === "auth") {
          say([el("span", "chip warn", "needs access"), el("span", null, r.message)]);
          showAccess(r);
        } else {
          setStep(1);
          say(r.message || "That repository could not be read.", true);
        }
      }).catch(function () {
        busy = false;
        go.disabled = false;
        $("lend").disabled = false;
        setStep(1);
        say("Could not reach the tracer. Check your connection and try again.", true);
      });
    };
    form.addEventListener("submit", function (e) { e.preventDefault(); start(); });

    device = deviceFlow({
      go: $("device-go"), wait: $("device-wait"), code: $("device-code"), link: $("device-url"), state: $("device-state"),
      fail: function (m) { $("access-msg").textContent = m; }
    }, null, "Approved. Starting the trace…", function (handle) { grant = handle; start(); });
  }

  // ---------- plan and usage ----------
  // One form on both pages: on the first a text box, on a look a hidden field with the repository. The access panel,
  // the token and the one-time approval are the same on both.
  var uform = $("usage-form");
  if (uform) {
    var uinput = $("usage-repo"), ugo = $("usage-go"), uread = $("usage-read"), uaccess = $("usage-access"), utoken = $("u-token");
    var uhint = uread && uread.firstElementChild ? uread.firstElementChild.cloneNode(true) : null;
    var ubusy = false, ugrant = null, useq = 0, udevice = null;
    var usay = function (nodes, isError) { sayIn(uread, nodes, isError); };
    var buttons = function (off) {
      [ugo, $("u-lend")].forEach(function (b) { if (b) b.disabled = off; });
      document.querySelectorAll('button[form="usage-form"]').forEach(function (b) { b.disabled = off; });
    };

    var openAccess = function (r) {
      uaccess.hidden = false;
      if (r) {
        if (r.org === true || r.org === false) uaccess.setAttribute("data-org", r.org ? "true" : "false");
        else uaccess.removeAttribute("data-org");
        uaccess.querySelectorAll('[data-fill="owner"]').forEach(function (n) { n.textContent = r.owner ? "@" + r.owner : ""; });
        uaccess.querySelectorAll('[data-fill="repo"]').forEach(function (n) { n.textContent = r.repo || "this repository"; });
        // GitHub's token form, filled in for this owner (the server writes the links, so the grants live in one place).
        if (r.links) uaccess.querySelectorAll("[data-token-link]").forEach(function (a) {
          var link = r.links[a.getAttribute("data-token-link")];
          if (link) a.href = link;
        });
        $("usage-access-title").textContent = r.refused ? "That access was not enough" : "Lend read access for one look";
        $("usage-access-msg").textContent = r.message || "";
      }
      utoken.focus();
      uaccess.scrollIntoView({ block: "nearest", behavior: "smooth" });
    };
    var closeAccess = function () {
      uaccess.hidden = true;
      utoken.value = "";
      if (udevice) udevice.stop();
      ugrant = null;
    };
    document.querySelectorAll("[data-open-access]").forEach(function (b) { b.addEventListener("click", function () { openAccess(null); }); });
    $("u-access-cancel").addEventListener("click", closeAccess);

    // On the first page, say how the pasted text reads while it is typed (offline: nothing is asked of GitHub).
    if (uinput.type === "text") {
      var uresolve = function () {
        var value = uinput.value.trim();
        var mine = ++useq;
        if (!value) { if (uhint) usay(uhint.cloneNode(true)); return; }
        post("/trace/resolve", { input: value }).then(function (r) {
          if (mine !== useq || ubusy) return;
          if (!r.ok) { usay(r.message || "That does not look like a repository.", true); return; }
          var github = r.provider === "GitHub";
          var parts = [el("span", github ? "chip good" : "chip warn", r.provider), el("b", null, r.name)];
          if (!github) parts.push(el("span", null, "Plan and usage reads GitHub repositories for now."));
          if (r.hasCredential) parts.push(el("span", "chip warn", "credential found in the link"));
          usay(parts);
        }).catch(function () { /* offline while typing: stay quiet */ });
      };
      var udebounce;
      uinput.addEventListener("input", function () {
        clearTimeout(udebounce);
        udebounce = setTimeout(uresolve, 220);
        if (!uaccess.hidden) closeAccess();
      });
      if (uinput.value.trim()) uresolve();
    }

    var look = function () {
      var value = uinput.value.trim();
      if (!value || ubusy) return;
      ubusy = true;
      buttons(true);
      usay([el("span", "chip spin", "asking GitHub"), el("span", null, "About eight questions, one a second, so this takes around ten seconds.")]);
      post("/usage/check", { input: value, token: utoken.value, grant: ugrant }).then(function (r) {
        ubusy = false;
        buttons(false);
        utoken.value = "";   // never keep a token in the page longer than the one request
        ugrant = null;       // one approval, one look
        if (r.status === "ready") {
          usay("Done. Opening the figures…");
          window.location.href = r.url;
        } else if (r.status === "auth") {
          usay([el("span", "chip warn", r.refused ? "not enough access" : "needs access"), el("span", null, r.message)]);
          openAccess(r);
        } else {
          usay(r.message || "That repository could not be read.", true);
        }
      }).catch(function () {
        ubusy = false;
        buttons(false);
        usay("Could not reach this host. Check your connection and try again.", true);
      });
    };
    uform.addEventListener("submit", function (e) { e.preventDefault(); look(); });

    udevice = deviceFlow({
      go: $("u-device-go"), wait: $("u-device-wait"), code: $("u-device-code"), link: $("u-device-url"), state: $("u-device-state"),
      fail: function (m) { $("usage-access-msg").textContent = m; }
    }, "usage", "Approved. Looking…", function (handle) { ugrant = handle; look(); });
  }

  // ---------- progress page ----------
  var watch = $("watch");
  if (watch) {
    var id = watch.getAttribute("data-id");
    var cancel = $("cancel");   // only there for the visitor who started the trace
    var list = $("phases"), rows = {};
    var fmt = function (s) { return s < 60 ? s + " s" : Math.floor(s / 60) + " min " + (s % 60) + " s"; };

    var render = function (s) {
      (s.phases || []).forEach(function (p) {
        var row = rows[p.key];
        if (!row) {
          var li = el("li", "phase");
          li.appendChild(el("span", "state"));
          var body = el("div");
          body.appendChild(el("b", null, p.label));
          var detail = el("div", "detail");
          var track = el("div", "track");
          var fill = el("i");
          track.appendChild(fill);
          body.appendChild(detail);
          body.appendChild(track);
          li.appendChild(body);
          list.appendChild(li);
          row = rows[p.key] = { li: li, detail: detail, track: track, fill: fill };
        }
        row.li.setAttribute("data-state", p.state);
        row.detail.textContent = p.detail || "";
        var pct = p.state === "done" ? 100 : (p.total > 0 ? Math.min(100, Math.round(100 * p.done / p.total)) : 0);
        row.track.hidden = !(p.state === "running" && p.total > 0);
        row.fill.style.width = pct + "%";
      });
      $("elapsed").textContent = s.state === "queued" ? "queued" : fmt(s.elapsed || 0);
      var q = $("queue");
      q.hidden = s.state !== "queued";
      if (s.state === "queued") q.textContent = s.queued > 1 ? "Waiting for a berth: " + (s.queued - 1) + " trace(s) ahead of this one." : "Next in line.";
    };

    var tick = function () {
      fetch(url("/trace/" + id + "/status"), { credentials: "same-origin", cache: "no-store" })
        .then(function (r) { return r.json(); })
        .then(function (s) {
          if (s.state === "gone") { window.location.href = s.report || url("/"); return; }
          render(s);
          if (s.state === "done") { window.location.href = s.report; return; }
          if (s.state === "failed" || s.state === "cancelled") {
            $("failed").hidden = false;
            $("failed-msg").textContent = s.error || "";
            if (cancel) cancel.hidden = true;
            return;
          }
          setTimeout(tick, 700);
        })
        .catch(function () { setTimeout(tick, 2500); });
    };
    tick();

    if (cancel) cancel.addEventListener("click", function () {
      this.disabled = true;
      post("/trace/" + id + "/cancel", {});
    });
  }

  // ---------- report ----------
  var toc = document.querySelector(".toc");
  if (toc && "IntersectionObserver" in window) {
    var links = {};
    var strip = toc.querySelector(".wrap");
    toc.querySelectorAll("a").forEach(function (a) { links[a.getAttribute("href").slice(1)] = a; });
    // Keep the current link visible by moving the strip sideways only. scrollIntoView() would also scroll the
    // page: the bar sits above html's scroll-padding-top, so every section change dragged the page back up
    // against the reader's own scrolling.
    var reveal = function (a) {
      if (!strip || !a) return;
      var s = strip.getBoundingClientRect(), r = a.getBoundingClientRect();
      if (r.left < s.left) strip.scrollLeft -= s.left - r.left;
      else if (r.right > s.right) strip.scrollLeft += r.right - s.right;
    };
    var observer = new IntersectionObserver(function (entries) {
      entries.forEach(function (entry) {
        if (!entry.isIntersecting) return;
        Object.keys(links).forEach(function (k) { links[k].classList.toggle("on", k === entry.target.id); });
        reveal(links[entry.target.id]);
      });
    }, { rootMargin: "-20% 0px -70% 0px" });
    document.querySelectorAll("section.section[id]").forEach(function (s) { observer.observe(s); });
  }

  // Sortable tables: click a header that has data-sort ("n" numeric, "s" text).
  document.querySelectorAll("th[data-sort]").forEach(function (th) {
    th.addEventListener("click", function () {
      var table = th.closest("table"), body = table.tBodies[0];
      var index = Array.prototype.indexOf.call(th.parentNode.children, th);
      var numeric = th.getAttribute("data-sort") === "n";
      var asc = th.getAttribute("aria-sort") === "descending";
      table.querySelectorAll("th").forEach(function (h) { h.removeAttribute("aria-sort"); });
      th.setAttribute("aria-sort", asc ? "ascending" : "descending");
      var key = function (tr) {
        var td = tr.children[index];
        var raw = td.getAttribute("data-v");
        if (raw == null) raw = td.textContent.trim();
        return numeric ? (parseFloat(raw) || 0) : raw.toLowerCase();
      };
      Array.prototype.slice.call(body.rows)
        .sort(function (a, b) { var x = key(a), y = key(b); return (x < y ? -1 : x > y ? 1 : 0) * (asc ? 1 : -1); })
        .forEach(function (tr) { body.appendChild(tr); });
    });
  });

  document.querySelectorAll("[data-copy]").forEach(function (btn) {
    btn.addEventListener("click", function () {
      var source = $(btn.getAttribute("data-copy"));
      if (!source || !navigator.clipboard) return;
      navigator.clipboard.writeText(source.textContent).then(function () {
        var old = btn.textContent;
        btn.textContent = "Copied";
        setTimeout(function () { btn.textContent = old; }, 1400);
      });
    });
  });

  // The badge: layout and size go into the address, and the preview and the three snippets follow.
  var kit = $("badge-kit");
  if (kit) {
    var opts = $("badge-opts"), preview = $("badge-preview"), px = $("badge-px");
    var badge = { layout: "horizontal", size: "m" };
    var attr = function (s) { return s.replace(/&/g, "&amp;").replace(/"/g, "&quot;").replace(/</g, "&lt;"); };
    var range = function () {
      var k = badge.layout === "vertical" ? "v" : "h";
      return [+kit.getAttribute("data-" + k + "-min"), +kit.getAttribute("data-" + k + "-max")];
    };
    var draw = function () {
      var parts = [];
      if (badge.layout !== "horizontal") parts.push("layout=" + badge.layout);
      if (badge.size !== "m") parts.push("size=" + badge.size);
      var query = parts.length ? "?" + parts.join("&") : "";
      var svg = kit.getAttribute("data-svg") + query, link = kit.getAttribute("data-link"), alt = kit.getAttribute("data-alt");
      preview.src = kit.getAttribute("data-preview") + query;
      // A private repository's badge is given without a link: nothing leads from the badge to the report.
      var img = '<img src="' + attr(svg) + '" alt="' + attr(alt) + '">';
      $("badge-md").textContent = link ? "[![" + alt + "](" + svg + ")](" + link + ")" : "![" + alt + "](" + svg + ")";
      $("badge-html").textContent = link ? '<a href="' + attr(link) + '">' + img + "</a>" : img;
      $("badge-js").textContent = '<script async src="' + attr(kit.getAttribute("data-js") + query) + '"></' + 'script>';
      opts.querySelectorAll("[data-badge-layout], [data-badge-size]").forEach(function (b) {
        var on = b.getAttribute("data-badge-layout") === badge.layout || b.getAttribute("data-badge-size") === badge.size;
        b.classList.toggle("on", on);
        b.setAttribute("aria-pressed", on ? "true" : "false");
      });
      var r = range();
      px.min = r[0];
      px.max = r[1];
      px.placeholder = badge.layout === "vertical" ? "132" : "20";
      $("badge-px-label").textContent = badge.layout === "vertical" ? "or a width of" : "or a height of";
    };
    opts.hidden = false;
    opts.addEventListener("click", function (e) {
      var b = e.target.closest ? e.target.closest("button") : null;
      if (!b) return;
      if (b.hasAttribute("data-badge-layout")) {
        badge.layout = b.getAttribute("data-badge-layout");
        // A pixel size means a height on one layout and a width on the other: it does not carry over.
        if (/^\d/.test(badge.size)) { badge.size = "m"; px.value = ""; }
      } else if (b.hasAttribute("data-badge-size")) {
        badge.size = b.getAttribute("data-badge-size");
        px.value = "";
      }
      draw();
    });
    var exact = function (settle) {
      var n = Math.round(+px.value), r = range();
      if (!px.value || !isFinite(n)) { if (/^\d/.test(badge.size)) badge.size = "m"; draw(); return; }
      // While typing, "1" on the way to "120" is left alone. On leaving the field the number is brought into range.
      if (n < r[0] || n > r[1]) { if (!settle) return; n = Math.min(r[1], Math.max(r[0], n)); px.value = n; }
      badge.size = String(n);
      draw();
    };
    px.addEventListener("input", function () { exact(false); });
    px.addEventListener("change", function () { exact(true); });
  }

  // Recommendations: show one area at a time.
  var filters = document.querySelectorAll("[data-filter]");
  filters.forEach(function (btn) {
    btn.addEventListener("click", function () {
      var want = btn.getAttribute("data-filter");
      filters.forEach(function (b) {
        var on = b === btn;
        b.classList.toggle("on", on);
        b.setAttribute("aria-pressed", on ? "true" : "false");
      });
      document.querySelectorAll(".rec[data-cat]").forEach(function (rec) {
        rec.hidden = !!want && rec.getAttribute("data-cat") !== want;
      });
    });
  });

  // A link to one recommendation (#rec-key) opens it.
  var openTarget = function () {
    var target = location.hash.indexOf("#rec-") === 0 ? document.getElementById(location.hash.slice(1)) : null;
    if (target && target.tagName === "DETAILS") target.open = true;
  };
  window.addEventListener("hashchange", openTarget);
  openTarget();

  var printBtn = $("print");
  if (printBtn) printBtn.addEventListener("click", function () { window.print(); });

  document.querySelectorAll("form[data-confirm]").forEach(function (f) {
    f.addEventListener("submit", function (e) { if (!window.confirm(f.getAttribute("data-confirm"))) e.preventDefault(); });
  });
})();
