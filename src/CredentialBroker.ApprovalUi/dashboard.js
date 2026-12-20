(() => {
  "use strict";
  const $ = (q, root = document) => root.querySelector(q);
  const all = (q, root = document) => [...root.querySelectorAll(q)];
  if (!$("#requests")) return;
  const pages = {
    requests: ["Žádosti o přístup", "Zkontrolujte cíl, oprávnění a dobu platnosti."],
    access: ["Přístupy a procesy", "Odvoláním přístupu zastavíte i jeho běžící procesy."],
    profiles: ["Servery a profily", "Oprávnění vycházejí z registru. Skutečný rozsah určuje poskytovatel."],
    clients: ["Spárovaní klienti", "Párování propojuje klienta s účtem v operačním systému."],
    audit: ["Historie událostí", "Posledních 25 událostí brokeru v místním čase."],
    vault: ["Trezor", "Spravujte přihlašovací údaje bez zveřejnění jejich hodnot."],
    settings: ["Nastavení", "Správa registru serverů, profilů a pravidel přístupu."]
  };
  let selected, descending = false, timer, polling, saving = false, generation = 0;
  let nextSelection = true;
  const rows = () => all("#rows .request");
  function notify(message, error = false) {
    const box = $("#feedback");
    box.hidden = false;
    box.classList.toggle("error", error);
    const close = document.createElement("button");
    close.textContent = "×";
    close.setAttribute("aria-label", "Zavřít zprávu");
    close.onclick = () => box.hidden = true;
    box.replaceChildren(document.createTextNode(message), close);
    clearTimeout(timer);
    if (!error) timer = setTimeout(() => box.hidden = true, 6000);
  }
  function showPage() {
    const key = Object.hasOwn(pages, location.hash.slice(1)) ? location.hash.slice(1) : "requests";
    for (const el of all(".view")) el.hidden = el.id !== key;
    for (const link of all("nav a")) {
      if (link.hash === "#" + key) link.setAttribute("aria-current", "page");
      else link.removeAttribute("aria-current");
    }
    $("#metrics").hidden = !["requests","access"].includes(key);
    $("#heading").textContent = pages[key][0];
    $("#subtitle").textContent = pages[key][1];
    document.title = pages[key][0] + " · Credential Broker";
    $("aside").classList.remove("open");
    $("#menu").setAttribute("aria-expanded", "false");
    window.scrollTo(0,0);
  }
  $("#menu").onclick = () => $("#menu").setAttribute("aria-expanded", $("aside").classList.toggle("open"));
  $("nav").onclick = () => { $("aside").classList.remove("open"); $("#menu").setAttribute("aria-expanded","false"); };
  window.addEventListener("hashchange", showPage);
  const normalize = s => s.normalize("NFD").replace(/[\u0300-\u036f]/g,"").toLowerCase();
  function filter() {
    const query = normalize($("#search").value.trim()), env = $("#env").value;
    const items = rows();
    const visible = items.filter(row => {
      row.hidden = (env !== "" && row.dataset.env !== env) || !normalize(row.dataset.find).includes(query);
      return !row.hidden;
    });
    if (!visible.some(r => r.dataset.id === selected)) selected = nextSelection ? visible[0]?.dataset.id : null;
    $("#matches").textContent = visible.length + " / " + items.length;
    $(".workspace").hidden = !visible.length;
    $("#empty").hidden = !!items.length;
    $("#filtered").hidden = !items.length || !!visible.length;
    for (const row of items) row.setAttribute("aria-pressed", row.dataset.id === selected);
    for (const el of all(".detail")) el.hidden = el.dataset.id !== selected;
    $("#choose").hidden = !!selected;
    $("#details").hidden = !selected;
  }
  function ages() {
    for (const age of all(".age")) {
      const dt = new Date(age.dataset.date);
      const minutes = Math.max(0, Math.floor((Date.now() - dt)/60000));
      age.textContent = !minutes ? "právě teď" : minutes < 60 ? "před " + minutes + " min" : Math.floor(minutes/60) + " h " + minutes%60 + " min";
      age.title = dt.toLocaleString("cs");
    }
  }
  $("#rows").onclick = e => {
    const row = e.target.closest(".request");
    if (!row) return;
    selected = row.dataset.id;
    nextSelection = true;
    filter();
    if (matchMedia("(max-width:740px)").matches) $(".detail:not([hidden])").scrollIntoView({block:"start"});
  };
  $("#search").oninput = $("#env").onchange = () => {nextSelection = true; filter();};
  $("#clear").onclick = () => {$("#search").value = $("#env").value = ""; nextSelection = true; filter();};
  $("#order").onclick = () => {
    descending = !descending;
    $("#order").textContent = descending ? "Nejnovější první" : "Nejstarší první";
    $("#rows").replaceChildren(...rows().reverse());
  };
  // Preserve typed text and focus in unchanged requests. Never retarget an open approval form.
  function merge(old, fresh, reverse = false) {
    const incoming = [...fresh.children];
    if (reverse) incoming.reverse();
    const indexed = new Map([...old.children].map(node => [node.dataset.id, node]));
    const retained = new Set(incoming.map(node => node.dataset.id));
    for (const [id, node] of indexed) if (!retained.has(id)) node.remove();
    for (const [index, node] of incoming.entries()) {
      let current = indexed.get(node.dataset.id);
      if (current && !current.classList.contains("request") && !current.classList.contains("detail") && current.innerHTML !== node.innerHTML) {
        current.replaceWith(node);
        current = node;
      }
      if (!current) current = node;
      if (old.children[index] !== current) old.insertBefore(current, old.children[index] || null);
    }
  }
  function connection(ok) {
    const badge = $("#connection");
    badge.classList.toggle("down", !ok);
    badge.lastChild.textContent = ok ? " Připojeno" : " Odpojeno";
    badge.title = ok ? "Aktualizováno " + new Date().toLocaleTimeString("cs") : "Broker není dostupný";
  }
  async function update(force = false) {
    if (!force && (polling || saving || document.hidden)) return;
    const sequence = ++generation;
    polling = true;
    try {
      const resp = await fetch("/live", {cache:"no-store", signal:AbortSignal.timeout(9000)});
      if (!resp.ok) throw Error();
      const fresh = new DOMParser().parseFromString(await resp.text(), "text/html");
      if (sequence !== generation) return;
      if ($("input[name=csrf]", fresh)?.value && $("input[name=csrf]", fresh).value !== $("input[name=csrf]").value) {
        notify("Správa byla restartována. Před další změnou znovu načtěte stránku.", true);
        return;
      }
      const first = !rows().length;
      merge($("#rows"), $("#rows",fresh), descending);
      merge($("#details"), $("#details",fresh));
      if (first) nextSelection = true;
      if (selected && !rows().some(r => r.dataset.id === selected)) {
        nextSelection = false;
        selected = null;
        if (!saving) notify("Žádost již není ve frontě. Stav ověříte v historii.");
      }
      for (const id of ["sessions","servers","paired","events"]) {
        const node = $("#"+id), newer = $("#"+id,fresh);
        if (node.innerHTML !== newer.innerHTML) node.replaceChildren(...newer.childNodes);
      }
      for (const counter of all("[data-count]")) {
        counter.textContent = $('[data-count="'+counter.dataset.count+'"]',fresh).textContent;
      }
      filter();
      ages();
      connection(true);
    } catch {
      if (sequence === generation) {
        connection(false);
        if (force) notify("Stav se nepodařilo načíst. Před dalším rozhodnutím obnovte připojení.",true);
      }
    } finally { polling = false; }
  }
  $("#refresh").onclick = () => update(true);
  document.addEventListener("visibilitychange", () => { if (!document.hidden) update(); });
  document.addEventListener("submit", async e => {
    e.preventDefault();
    if (saving || e.target.id === "profileEditor") return;
    const form = e.target, button = e.submitter, data = new FormData(form, button);
    const path = new URL(form.action).pathname;
    if (path === "/manage/settings") {
      try { if (!Array.isArray(JSON.parse(data.get("json")))) throw Error(); }
      catch { notify("Zkontrolujte JSON. Registr musí být pole profilů.", true); return; }
    }
    saving = true;
    generation++;
    const controls = all("button",form);
    for (const item of controls) item.disabled = true;
    try {
      const response = await fetch(path, {method:"POST", body:data, headers:{"X-CB-UI":"1"},signal:AbortSignal.timeout(15000)});
      if (!response.ok) {
        if (response.status === 409) await update(true);
        notify(response.status === 403 ? "Platnost stránky skončila. Načtěte ji znovu." :
          response.status === 400 || response.status === 409 ? await response.text() : "Operaci se nepodařilo ověřit. Zkontrolujte historii.", true);
        return;
      }
      if (path === "/manage/settings") { location.reload(); return; }
      const message = path.startsWith("/approve/") ? (data.get("reusable") ? "Přístup pro konverzaci povolen." : "Jednorázový přístup povolen.") :
        path.startsWith("/deny/") ? "Žádost zamítnuta." : path.endsWith("secret") ? "Údaj uložen do trezoru." :
        path.endsWith("unpair") ? "Párování zrušeno." : "Přístup odvolán.";
      form.reset();
      notify(message);
      await update(true);
    } catch { notify("Výsledek není potvrzený. Než akci zopakujete, zkontrolujte historii.",true); }
    finally {
      if (path.endsWith("secret")) form.elements.value.value = "";
      for (const item of controls) item.disabled = false;
      saving = false;
    }
  });
  function initProfiles() {
    const form = $("#profileEditor");
    const selector = $("#resource");
    const raw = $('textarea[name=json]');
    let dirty = false, previous;
    const commit = $('form[action="/manage/settings"]');
    $("#profiles").addEventListener("click", open);
    function open(event) {
      const row = event.target.closest("[data-resource]");
      if (!row) return;
      if (form && !dirty) {
        try {
          populate(row.dataset.resource);
          if (!selector.value) throw Error();
        } catch { notify("Profil se změnil. Znovu načtěte stránku.", true); return; }
      }
      location.hash = "settings";
    }
    if (!form) return;
    const field = name => form.elements.namedItem(name);
    const list = name => [...new Set(field(name).value.split(",").map(s => s.trim()).filter(Boolean))];
    function populate(id) {
      const profiles = JSON.parse(raw.value);
      if (!Array.isArray(profiles)) throw Error();
      selector.replaceChildren(...profiles.map(p => new Option(p.displayName + " · " + p.id, p.id)));
      if (id) selector.value = id;
      const profile = profiles.find(p => p.id === selector.value);
      form.hidden = !profiles.length;
      if (!profile) return;
      previous = profile.id;
      field("display").value = profile.displayName;
      field("ttl").value = profile.maxTtlSeconds ?? "";
      field("clients").value = (profile.allowedClients ?? []).join(", ");
      field("scopes").value = (profile.permissions ?? []).join(", ");
      const manual = field("manual");
      manual.disabled = !["LocalTest", "Dev"].includes(profile.environment) || !!profile.processProfile?.scriptMode;
      manual.checked = manual.disabled || profile.approvalMode !== "Auto";
      const container = $("#bindings");
      container.replaceChildren();
      for (const [key, reference] of Object.entries(profile.processProfile?.staticSecretBindings ?? {})) {
        const label = document.createElement("label");
        label.textContent = "Odkaz v trezoru pro " + key;
        const input = document.createElement("input");
        input.dataset.binding = key;
        input.value = reference;
        input.required = true;
        label.append(input);
        container.append(label);
      }
    }
    try { populate(); } catch { form.hidden = true; $("#advanced").open = true; }
    selector.onchange = () => {
      if (dirty) { selector.value = previous; notify("Nejprve připravte rozepsané změny.", true); return; }
      populate(selector.value);
    };
    form.oninput = e => {
      if (e.target === selector) return;
      dirty = true;
      raw.readOnly = true;
      commit.elements.confirm.checked = false;
    };
    raw.oninput = () => {
      form.hidden = true;
      commit.elements.confirm.checked = false;
      $("#changes").textContent = "Upravujete JSON. Po uložení se formulář znovu načte.";
    };
    commit.onsubmit = e => {
      if (!dirty) return;
      e.preventDefault();
      e.stopPropagation();
      notify("Nejprve klikněte na Připravit změny.", true);
    };
    form.onsubmit = e => {
      e.preventDefault();
      const profiles = JSON.parse(raw.value);
      const profile = profiles.find(p => p.id === selector.value);
      if (!profile || !field("display").value.trim() || list("clients").some(c => !/^[a-zA-Z0-9._-]{1,80}$/.test(c))) {
        notify("Ověřte název profilu a ID klientů.", true);
        return;
      }
      profile.displayName = field("display").value.trim();
      profile.allowedClients = list("clients");
      profile.permissions = list("scopes");
      if (field("ttl").value) profile.maxTtlSeconds = Number(field("ttl").value);
      else delete profile.maxTtlSeconds;
      profile.approvalMode = field("manual").checked ? "Manual" : "Auto";
      for (const input of all("[data-binding]", form)) {
        if (!input.value.trim()) { notify("Odkaz na údaj musí být vyplněný.",true); return; }
        profile.processProfile.staticSecretBindings[input.dataset.binding] = input.value.trim();
      }
      raw.value = JSON.stringify(profiles, null, 2);
      raw.readOnly = dirty = false;
      commit.elements.confirm.checked = false;
      populate(profile.id);
      $("#changes").textContent = "Změny profilu " + profile.id + " jsou připravené. Pro použití je níže potvrďte a uložte.";
      commit.scrollIntoView({block:"nearest"});
    };
  }
  initProfiles();
  showPage();
  filter();
  ages();
  setInterval(update, 4000);
})();
