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
    var grant = null, pollTimer = null, seq = 0, busy = false;

    var setStep = function (n) {
      if (!steps) return;
      Array.prototype.forEach.call(steps.children, function (li) {
        var s = +li.getAttribute("data-step");
        li.classList.toggle("on", s === n);
        li.classList.toggle("done", s < n);
      });
    };

    var say = function (nodes, isError) {
      read.textContent = "";
      read.classList.toggle("err", !!isError);
      (Array.isArray(nodes) ? nodes : [nodes]).forEach(function (n) { read.appendChild(typeof n === "string" ? el("span", null, n) : n); });
    };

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
      $("device-wait").hidden = true;
      clearInterval(pollTimer);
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

    var deviceGo = $("device-go");
    if (deviceGo) {
      deviceGo.addEventListener("click", function () {
        deviceGo.disabled = true;
        post("/auth/github/device", {}).then(function (r) {
          deviceGo.disabled = false;
          if (!r.ok) { $("access-msg").textContent = r.message || "GitHub did not start the authorisation."; return; }
          $("device-wait").hidden = false;
          $("device-code").textContent = r.code;
          $("device-url").href = r.url;
          $("device-url").textContent = r.url.replace(/^https?:\/\//, "");
          $("device-state").textContent = "Waiting for you to approve…";
          clearInterval(pollTimer);
          pollTimer = setInterval(function () {
            post("/auth/github/device/poll", { handle: r.handle }).then(function (p) {
              if (p.state === "granted") {
                clearInterval(pollTimer);
                grant = r.handle;
                $("device-state").textContent = "Approved. Starting the trace…";
                start();
              } else if (p.state === "denied" || p.state === "expired" || p.state === "error") {
                clearInterval(pollTimer);
                $("device-state").textContent = p.message || "The authorisation did not complete.";
              }
            }).catch(function () { /* keep waiting */ });
          }, Math.max(2, r.interval || 5) * 1000);
        }).catch(function () { deviceGo.disabled = false; });
      });
    }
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
