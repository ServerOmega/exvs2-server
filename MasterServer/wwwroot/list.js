(function () {
  const q = document.getElementById("q"), sort = document.getElementById("sort");
  const REGIONS = { NA: "North America", CAM: "Central America", SA: "South America", EU: "Europe", RU: "Russia / CIS", ME: "Middle East", AF: "Africa", IN: "South Asia", CN: "Mainland China", HK: "Hong Kong / Macau", TWN: "Taiwan", KR: "Korea", JP: "Japan", SEA: "Southeast Asia", AUS: "Australia", OCE: "Oceania" };
  function regionChip(code) { code = String(code || "").toUpperCase(); if (!REGIONS[code]) return null; const t = "Region: " + REGIONS[code]; return el("span", { class: "rchip r-" + code.toLowerCase(), title: t }, code); }
  async function load() {
    const p = new URLSearchParams({ sort: sort.value }); if (q.value.trim()) p.set("q", q.value.trim());
    const r = await fetch("/api/v1/servers?" + p); if (!r.ok) return;
    const d = await r.json(); const tb = document.getElementById("rows"); tb.replaceChildren();
    for (const x of d.servers) tb.append(el("tr", {},
      el("td", {}, el("b", {}, x.name), x.verified ? " " : "", x.verified ? chip("verified", "ok") : null, x.connFilter && x.connFilter.enabled ? " " : "", x.connFilter && x.connFilter.enabled ? chip(x.connFilter.verifiedWired ? "wired filter (probed)" : "wired filter", "cyan") : null, x.connFilter && x.connFilter.bars ? " " : "", x.connFilter && x.connFilter.bars ? chip("min bars", "cyan") : null, x.connFilter && x.connFilter.enabled && x.connFilter.widenSteps && x.connFilter.widenSteps.length ? " " : "", x.connFilter && x.connFilter.enabled && x.connFilter.widenSteps && x.connFilter.widenSteps.length ? chip("widens " + x.connFilter.widenSteps.join("/") + "s", "muted") : null, el("div", { class: "muted" }, x.description)),
      el("td", {}, regionChip(x.regionCode), x.regionCode && x.region ? " · " : null, x.region || (x.regionCode ? null : "-")), el("td", { class: "mono" }, x.endpoint),
      el("td", { class: "num" }, x.online), el("td", { class: "num" }, x.searching), el("td", { class: "num" }, x.inMatch),
      el("td", {}, x.lms.map(l => chip(l.name + " (" + l.maxCabs + ")", "cyan"))),
      el("td", { class: "mono" }, x.version, el("div", { class: "muted" }, x.gameVersion))));
    document.getElementById("empty").style.display = d.servers.length ? "none" : "";
    document.getElementById("updated").textContent = d.count + " server(s), updated " + new Date(d.updatedAt).toLocaleTimeString();
  }
  q.addEventListener("input", () => { clearTimeout(q.t); q.t = setTimeout(load, 300); }); sort.addEventListener("change", load);
  load(); setInterval(load, 15000);
})();
