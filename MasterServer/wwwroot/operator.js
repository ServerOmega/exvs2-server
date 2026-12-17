(function () {
  const $ = id => document.getElementById(id);
  const post = (url, body) => fetch(url, { method: "POST", headers: { "Content-Type": "application/json", "X-Master-Operator": "1" }, body: JSON.stringify(body || {}) });
  async function me() {
    const m = await (await fetch("/api/operator/me")).json();
    document.body.classList.toggle("signed-in", !!m.operator);
    $("login").classList.toggle("hidden", m.operator); $("app").classList.toggle("hidden", !m.operator);
    $("logout").classList.toggle("hidden", !m.operator || m.loopback);
    $("who").textContent = m.operator ? (m.loopback ? "Signed in (this machine)" : "Signed in") : "";
    if (!m.passwordSet && !m.operator) $("loginhelp").textContent = "No operator password is set. Open this page on the master's own machine, or run set-password there.";
    if (m.operator) load();
  }
  async function load() {
    const r = await fetch("/api/operator/state"); if (r.status === 403) return me();
    const d = await r.json();
    const br = await fetch("/api/operator/bans");
    d.bans = br.ok ? ((await br.json()).rows || []) : [];
    const live = d.servers.filter(s => !s.stale), listed = live.filter(s => s.listed && s.keyEnabled);
    $("stats").replaceChildren(
      el("span", { class: "stat" }, el("b", {}, listed.length), "listed"), el("span", { class: "stat" }, el("b", {}, live.length), "live"),
      el("span", { class: "stat" }, el("b", {}, d.keys.length), "keys"),
      el("span", { class: "stat" }, el("b", {}, live.reduce((a, s) => a + s.online, 0)), "players online"),
      el("span", { class: "stat" }, el("b", {}, live.reduce((a, s) => a + s.searching, 0)), "searching"));
    const st = d.settings;
    $("settings").textContent = `Heartbeat every ${st.heartbeatSeconds}s, hidden after ${st.staleAfterSeconds}s, forgotten after ${st.forgetAfterSeconds}s. ` +
      `Endpoint checks ${st.verifyEndpoints ? "on" : "off"}${st.requireVerified ? " (required)" : ""}; private endpoints ${st.allowPrivateEndpoints ? "allowed" : "refused"}; max ${st.maxServers} servers.`;
    const tb = $("servers"); tb.replaceChildren(); $("noservers").classList.toggle("hidden", d.servers.length > 0);
    for (const s of d.servers) {
      const status = [];
      if (s.stale) status.push(chip("stale", "bad")); else status.push(chip("live", "ok"));
      status.push(s.listed ? chip("listed", "cyan") : chip("unlisted", "warn"));
      if (!s.keyEnabled) status.push(chip("key disabled", "bad"));
      status.push(s.verified ? chip("verified", "ok") : chip(s.verifyError ? "unverified: " + s.verifyError : "unverified", "warn"));
      tb.append(el("tr", {},
        el("td", {}, el("b", {}, s.name), el("div", { class: "muted mono" }, s.id + " - " + s.label)),
        el("td", {}, s.region || "-"), el("td", { class: "mono" }, s.endpoint),
        el("td", { class: "num" }, s.online), el("td", { class: "num" }, s.searching), el("td", { class: "num" }, s.inMatch),
        el("td", {}, s.lms.map(l => chip(l.name + " (" + l.maxCabs + ")", "cyan"))),
        el("td", { class: "mono" }, s.version, el("div", { class: "muted" }, s.gameVersion)),
        el("td", {}, status), el("td", {}, ago(s.lastSeen), el("div", { class: "muted" }, s.heartbeats + " beats")),
        el("td", {}, el("button", { class: "small", onclick: async () => { await post(`/api/operator/servers/${s.id}/forget`); load(); } }, "Forget"))));
    }
    const bb = $("bans"); bb.replaceChildren();
    const brows = d.bans || [];
    $("nobans").classList.toggle("hidden", brows.length > 0);
    for (const b of brows) {
      const kind = b.kind === "card-timeout" ? "Timeout" : b.kind === "ip-ban" ? "IP ban" : "Card ban";
      bb.append(el("tr", {},
        el("td", {}, kind, b.ended ? chip("ended", "warn") : chip("active", "ok")),
        el("td", {}, b.where || ""),
        el("td", { class: "mono" }, b.subject || "(shared)"),
        el("td", {}, b.reason || ""),
        el("td", {}, b.until || "Until removed"),
        el("td", {}, el("button", { class: "small", onclick: async () => {
          await post("/api/operator/bans/remove", { issuer: b.issuer, id: b.id }); load();
        } }, b.kind === "card-timeout" ? "Remove timeout" : "Unban"))));
    }
    const kb = $("keys"); kb.replaceChildren();
    for (const k of d.keys) kb.append(el("tr", {},
      el("td", { class: "mono" }, k.id), el("td", {}, k.label), el("td", {}, k.enabled ? chip("enabled", "ok") : chip("disabled", "bad")),
      el("td", {}, new Date(k.createdAt).toLocaleDateString()), el("td", {}, k.lastSeen ? ago(k.lastSeen) : "never"),
      el("td", {}, el("div", { class: "row" },
        el("button", { class: "small", onclick: async () => { await post(`/api/operator/keys/${k.id}/${k.enabled ? "disable" : "enable"}`); load(); } }, k.enabled ? "Disable" : "Enable"),
        el("button", { class: "small danger", onclick: async () => { if (confirm(`Remove key ${k.id} (${k.label})? Its server stops being listed and must get a new key.`)) { await post(`/api/operator/keys/${k.id}/remove`); load(); } } }, "Remove")))));
  }
  $("signin").addEventListener("click", async () => {
    const r = await post("/api/operator/login", { password: $("pw").value }); $("pw").value = "";
    if (r.ok) { $("loginerr").classList.add("hidden"); me(); } else { const d = await r.json().catch(() => ({})); $("loginerr").textContent = d.error || "Sign-in failed"; $("loginerr").classList.remove("hidden"); }
  });
  function paintTheme() {
    const dark = window.exvs2OperatorTheme.isDark();
    $("theme").textContent = dark ? "Dark" : "Light";
    $("theme").setAttribute("aria-label", dark ? "Switch to light" : "Switch to dark");
  }
  $("theme").addEventListener("click", () => { window.exvs2OperatorTheme.toggle(); paintTheme(); });
  paintTheme();
  $("logout").addEventListener("click", async () => { await post("/api/operator/logout"); me(); });
  $("addkey").addEventListener("click", async () => {
    const r = await post("/api/operator/keys", { label: $("label").value }); if (!r.ok) return;
    const d = await r.json(); $("label").value = "";
    const box = $("issued"); box.classList.remove("hidden");
    box.replaceChildren(el("div", {}, el("b", {}, `Key ${d.id} (${d.label}) issued. `), "Copy this credential now; it is not shown again:"),
      el("div", { class: "mono", style: "margin-top:6px" }, d.credential));
    load();
  });
  $("addban").addEventListener("click", async () => {
    const r = await post("/api/operator/bans", {
      kind: $("bankind").value, subject: $("bansubject").value, reason: $("banreason").value, minutes: Number($("banminutes").value || 0),
    });
    const d = await r.json().catch(() => ({}));
    $("banerr").classList.toggle("hidden", r.ok);
    if (!r.ok) $("banerr").textContent = d.error || "Could not add that.";
    else { $("bansubject").value = ""; $("banreason").value = ""; load(); }
  });
  function show(id) {
    const known = ["overview", "servers", "keys", "bans"];
    if (!known.includes(id)) id = "overview";
    document.querySelectorAll("[data-panel]").forEach(s => { s.hidden = s.dataset.panel !== id; });
    document.querySelectorAll(".sidenav a").forEach(a => a.classList.toggle("on", a.dataset.sec === id));
  }
  document.querySelectorAll(".sidenav a").forEach(a => a.addEventListener("click", e => {
    e.preventDefault();
    const id = a.dataset.sec;
    history.replaceState(null, "", "#" + id);
    show(id);
  }));
  window.addEventListener("hashchange", () => show((location.hash || "#overview").slice(1)));
  show((location.hash || "#overview").slice(1));
  me(); setInterval(() => { if (!$("app").classList.contains("hidden")) load(); }, 10000);
})();
