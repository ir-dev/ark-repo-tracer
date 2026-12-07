// ARK Repo Tracer: the intake (read → check access → choose the way: lend access once, or for a public GitHub
// repository trace with nothing lent → a trace that reads the history and, for a GitHub repository, plan and usage
// beside it), the progress page, and the report's small interactions, including reading plan and usage again from a
// report. No dependencies. Text from the server is always set with textContent.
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

  // A one-time approval on GitHub (the device flow), for the one access a trace reads everything with. ui names the
  // elements: go, wait, code, link, state; fail(message) reports a refusal to start. onGranted(handle) runs once,
  // when approved.
  function deviceFlow(ui, onGranted) {
    var timer = null;
    if (!ui.go) return { stop: function () { } };
    ui.go.addEventListener("click", function () {
      ui.go.disabled = true;
      post("/auth/github/device", {}).then(function (r) {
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
              ui.state.textContent = "Approved. One moment…";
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

  // ---------- the intake: one form, one road ----------
  // The home page's form traces: the history and, for a GitHub repository, plan and usage beside it. A report page
  // (and a look's own page) carries the same form with the repository in a hidden field and data-purpose="usage": it
  // reads plan and usage again, and data-back names the page to come back to. The access panel, the token and the
  // one-time approval are the same everywhere. The server answers in one shape: go (with the page to open), choose
  // (a public GitHub repository: which report?), auth (with what to lend), or a refusal.
  var form = $("intake");
  if (form) {
    var input = $("repo"), read = $("read"), access = $("access-panel"), steps = $("steps"), token = $("token"), username = $("username");
    var choice = $("choice");   // only under the home page's form: a trace is the only road that asks which report
    var hint = read.firstElementChild ? read.firstElementChild.cloneNode(true) : null;
    var home = form.getAttribute("data-purpose") || "trace";
    var purpose = home;
    var back = form.getAttribute("data-back") || "";
    // answer: the "choose" answer while the visitor is choosing, or lending for the enhanced report; null otherwise.
    var grant = null, seq = 0, busy = false, device = null, answer = null;

    var say = function (nodes, isError) { sayIn(read, nodes, isError); };
    var buttons = function (off) {
      form.querySelectorAll("button[type=submit], button[data-choose]").forEach(function (b) { b.disabled = off; });
      document.querySelectorAll('button[form="intake"]').forEach(function (b) { b.disabled = off; });
    };

    // The four steps under the home page's form tell the story of a trace; a look leaves them alone.
    var setStep = function (n) {
      if (!steps) return;
      Array.prototype.forEach.call(steps.children, function (li) {
        var s = +li.getAttribute("data-step");
        li.classList.toggle("on", s === n);
        li.classList.toggle("done", s < n);
      });
    };

    // Hides the panel and drops what was in it, a pending approval on GitHub included: a hidden panel never goes on
    // to lend, so an approval finished later cannot start a trace nobody asked for.
    var hidePanel = function () {
      access.hidden = true;
      token.value = "";
      username.value = "";
      if (device) device.stop();
      grant = null;
    };
    // Opened from the choice, the panel closes back to it: the visitor can still take the report without access.
    var closeAccess = function () {
      hidePanel();
      if (answer && choice) { choice.hidden = false; setStep(3); }
      else setStep(1);
    };
    $("access-cancel").addEventListener("click", closeAccess);

    // Forgets the choice: the repository changed, or the server answered something else.
    var closeChoice = function () {
      answer = null;
      if (choice) choice.hidden = true;
    };

    // r is a "choose" answer: the repository is public on GitHub and nothing was lent, so the visitor picks the
    // report. The same answer fills the access panel in, should they lend.
    var openChoice = function (r) {
      answer = r;
      hidePanel();
      choice.hidden = false;
      choice.querySelectorAll('[data-fill="repo"]').forEach(function (n) { n.textContent = r.repo || "This repository"; });
      choice.querySelectorAll('[data-fill="owner"]').forEach(function (n) { n.textContent = r.owner ? "@" + r.owner : "the owner"; });
      choice.querySelectorAll('[data-fill="who"]').forEach(function (n) { n.textContent = r.who || "the owner"; });
      setStep(3);
      choice.scrollIntoView({ block: "nearest", behavior: "smooth" });
    };

    // r is the answer to a start that asked for access; without one the panel opens as the page wrote it. For a
    // GitHub.com repository the panel offers the one access that reads everything (data-github); for any other host,
    // that host's own token.
    var openAccess = function (r) {
      access.hidden = false;
      access.setAttribute("data-purpose", purpose);
      var needsUser = false;
      if (r) {
        $("access-title").textContent = r.title || "";
        $("access-msg").textContent = r.message || "";
        if ($("approve")) $("approve").hidden = !r.approve;
        access.setAttribute("data-github", r.github ? "true" : "false");
        if (r.github) {
          if (r.org === true || r.org === false) access.setAttribute("data-org", r.org ? "true" : "false");
          else access.removeAttribute("data-org");
          access.querySelectorAll('[data-fill="owner"]').forEach(function (n) { n.textContent = r.owner ? "@" + r.owner : ""; });
          access.querySelectorAll('[data-fill="repo"]').forEach(function (n) { n.textContent = r.repo || "this repository"; });
          // GitHub's token form, filled in for this owner (the server writes the links, so the grants live in one place).
          if (r.links) access.querySelectorAll("[data-token-link]").forEach(function (a) {
            var link = r.links[a.getAttribute("data-token-link")];
            if (link) a.href = link;
          });
        } else {
          var help = r.help || {};
          needsUser = !!help.username;
          $("help-label").textContent = help.label || "Read-only access token";
          var link = $("help-url");
          link.hidden = !help.url;
          if (help.url) link.href = help.url;
          var list = $("help-steps");
          list.textContent = "";
          (help.steps || []).forEach(function (s) { list.appendChild(el("li", null, s)); });
        }
        $("user-field").hidden = !needsUser;
        $("fields").classList.toggle("solo", !needsUser);
      }
      if (purpose === "trace") setStep(3);
      token.focus();
      access.scrollIntoView({ block: "nearest", behavior: "smooth" });
    };
    document.querySelectorAll("[data-open-access]").forEach(function (b) { b.addEventListener("click", function () { openAccess(null); }); });

    // While the visitor types, say how the text reads (offline: no host is asked anything).
    if (input.type === "text") {
      var resolve = function () {
        var value = input.value.trim();
        var mine = ++seq;
        if (!value) { if (hint) say(hint.cloneNode(true)); return; }
        post("/intake/resolve", { input: value }).then(function (r) {
          if (mine !== seq || busy) return;
          if (!r.ok) { say(r.message || "That does not look like a repository.", true); return; }
          var parts = [el("span", "chip good", r.provider), el("b", null, r.name)];
          if (r.branch) parts.push(el("span", "chip", "branch " + r.branch));
          if (r.hasCredential) parts.push(el("span", "chip warn", "credential found in the link"));
          if (r.usage) parts.push(el("span", "chip", "plan and usage too"));
          (r.notes || []).forEach(function (n) { parts.push(el("span", null, n)); });
          say(parts);
        }).catch(function () { /* offline while typing: stay quiet */ });
      };
      var debounce;
      input.addEventListener("input", function () {
        clearTimeout(debounce);
        debounce = setTimeout(resolve, 220);
        // Another repository: whatever was asked about the last one no longer holds.
        var choosing = !!answer;
        closeChoice();
        if (!access.hidden) closeAccess();
        else if (choosing) setStep(1);
      });
      if (input.value.trim()) resolve();
    }

    // want is the road a button named; without one (lending, looking again) the page's own road is kept. without is
    // true when the visitor chose the report that needs no access: nothing in the panel goes with it. resuming is
    // true when the page starts on its own, back from approving on GitHub: the approval waits in a cookie, so the
    // page holds no grant, but it is lending.
    var start = function (want, without, resuming) {
      var value = input.value.trim();
      if (!value || busy) return;
      if (want && want !== purpose) { closeChoice(); closeAccess(); purpose = want; }
      var lending = !without && (!!resuming || token.value.trim() !== "" || !!grant);
      // Lending for the enhanced report with nothing to lend would only bring the same question back.
      if (answer && !access.hidden && !want && !lending) {
        var canApprove = $("approve") && !$("approve").hidden;
        $("access-msg").textContent = (canApprove ? "Paste a token first, or approve on GitHub." : "Paste a token first.") +
          " Or choose Not now to go back and trace without access.";
        token.focus();
        return;
      }
      busy = true;
      buttons(true);
      if (purpose === "usage") say([el("span", "chip spin", "asking GitHub"), el("span", null, "Up to about thirty questions, one a second, so this takes a little while.")]);
      else {
        setStep(2);
        if (without) say([el("span", "chip spin", "starting"), el("span", null, "Tracing with what anyone may read. Nothing is lent.")]);
        else if (lending) say([el("span", "chip spin", "checking access"), el("span", null, "Checking the access you lent. A GitHub repository's plan and usage are read now too, one question a second.")]);
        else say([el("span", "chip spin", "checking access"), el("span", null, "Asking the host, without any credential, whether this repository is public or private. Nothing is traced until you know which way you are going.")]);
      }
      var fields = { purpose: purpose, input: value, back: back };
      if (without) fields.access = "none";
      else { fields.token = token.value; fields.username = username.value; fields.grant = grant; }
      post("/intake/start", fields).then(function (r) {
        busy = false;
        buttons(false);
        token.value = "";                       // never keep a token in the page longer than the one request
        // One approval, one trace or look: the server has taken it. Asked to choose, it had none it could use.
        if (r.status === "go" || r.status === "choose") grant = null;
        if (purpose === "usage") grant = null;
        if (r.status === "choose" && choice) {
          say([el("span", "chip good", r.chip || "public"), el("span", null, r.note || "Public repository: readable without a credential."), el("span", null, "Choose your report below.")]);
          openChoice(r);
          return;
        }
        if (r.status === "auth" && answer && lending) {
          // Lent for the enhanced report and refused: the panel stays, and Not now still leads back to the choice.
          say([el("span", "chip warn", r.chip || "not accepted"), el("span", null, r.title || "")]);
          openAccess(r);
          return;
        }
        if (r.status !== "go") closeChoice();
        if (r.status === "go") {
          if (purpose === "trace") setStep(4);
          say(r.message || "Opening…");
          // Back to the same page (a report reading plan and usage again): the address only changes its fragment,
          // so the page is reloaded to show what was read.
          var target = new URL(r.url, window.location.href);
          var here = new URL(window.location.href);
          window.location.href = r.url;
          if (target.pathname === here.pathname && target.search === here.search) window.location.reload();
        } else if (r.status === "auth") {
          say([el("span", "chip warn", r.chip || "needs access"), el("span", null, r.message)]);
          openAccess(r);
        } else {
          setStep(1);
          say(r.message || "That repository could not be read.", true);
        }
      }).catch(function () {
        busy = false;
        buttons(false);
        setStep(answer ? 3 : 1);   // still choosing: the choice, or the panel opened from it, stays where it was
        say("Could not reach this host. Check your connection and try again.", true);
      });
    };
    form.addEventListener("submit", function (e) {
      e.preventDefault();
      start(e.submitter ? e.submitter.getAttribute("data-go") : null);
    });
    // Enter in the panel lends for the road the panel is open for. Left to the browser it would press the form's
    // first button, which may be the other road.
    [token, username].forEach(function (field) {
      field.addEventListener("keydown", function (e) {
        if (e.key === "Enter") { e.preventDefault(); start(null); }
      });
    });

    // The two reports of a public GitHub repository: trace now with nothing lent, or lend access for the enhanced one.
    if (choice) {
      $("choose-plain").addEventListener("click", function () { start(null, true); });
      $("choose-lend").addEventListener("click", function () {
        if (!answer || busy) return;
        choice.hidden = true;
        openAccess(answer);
      });
    }

    device = deviceFlow({
      go: $("device-go"), wait: $("device-wait"), code: $("device-code"), link: $("device-url"), state: $("device-state"),
      fail: function (m) { $("access-msg").textContent = m; }
    }, function (handle) { grant = handle; start(null); });

    // The approval by redirect: the server says where on github.com to go, and remembers the repository, the road
    // and the page to come back to. GitHub sends the visitor back there, and the page starts on its own (data-resume).
    var githubGo = $("github-go");
    if (githubGo) githubGo.addEventListener("click", function () {
      githubGo.disabled = true;
      post("/auth/github/start", { purpose: purpose, input: input.value.trim(), back: back }).then(function (r) {
        if (r.ok && r.url) { window.location.href = r.url; return; }
        githubGo.disabled = false;
        $("access-msg").textContent = r.message || "GitHub's approval could not be started. Lend a token instead.";
      }).catch(function () { githubGo.disabled = false; });
    });

    // Back from GitHub. With an approval the server marks the form and holds the grant in a cookie of its own, so
    // the start carries none. Without one, the address says why, in one of three words.
    var came = new URLSearchParams(window.location.search).get("github");
    var why = {
      denied: "Access was declined on GitHub. Nothing was lent.",
      expired: "That approval took too long, or was started in another browser. Start it again.",
      failed: "GitHub did not complete the approval. Try again, or lend a token instead."
    }[came];
    if (came && window.history.replaceState) {
      var clean = new URL(window.location.href);
      clean.searchParams.delete("github");
      window.history.replaceState(null, "", clean.pathname + clean.search + clean.hash);
    }
    if (form.getAttribute("data-resume") === "1" && input.value.trim()) start(null, false, true);
    else if (why) { ++seq; say(why, true); }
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

  // A link to something folded away (a recommendation, #rec-key, or a finding's resolution, #f1-r2) opens it.
  var openTarget = function () {
    var id = location.hash.slice(1);
    var target = null;
    try { target = id ? document.getElementById(decodeURIComponent(id)) : null; } catch (e) { target = null; }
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
