(() => {
  "use strict";
  const $ = (q, root = document) => root.querySelector(q);
  const all = (q, root = document) => [...root.querySelectorAll(q)];
  if (!$("#requests")) return;
  const pages = {
    requests: ["Žádosti o přístup", "Zkontrolujte cíl, oprávnění a dobu platnosti."],
    overview: ["Přehled", "Provoz brokeru a platnost přihlašovacích údajů."],
    access: ["Konverzace", "Odvoláním přístupu zastavíte i jeho běžící procesy."],
    create: ["Přidat přístup", "Vyberte službu ze seznamu nebo napište novou. Každý přístup pojmenujte podle jeho účelu."],
    clients: ["Aplikace", "Párování propojuje klienta s účtem v operačním systému."],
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
    if (location.hash === "#profiles") history.replaceState(null, "", "#vault");
    const target = location.hash.match(/^#requests\/([A-Za-z0-9_-]+)$/)?.[1];
    if (target) {
      $("#search").value = $("#env").value = "";
      selected = target;
      nextSelection = false;
      filter();
      if (!selected) notify("Tato žádost už není ve frontě. Stav ověříte v historii.");
    }
    const key = Object.hasOwn(pages, location.hash.slice(1)) ? location.hash.slice(1) : "requests";
    for (const el of all(".view")) el.hidden = el.id !== key;
    for (const link of all("nav a")) {
      if (link.hash === "#" + key) link.setAttribute("aria-current", "page");
      else link.removeAttribute("aria-current");
    }
    $("#addAccess").hidden = key === "create";
    if (key === "create") $("#feedback").hidden = true;
    if (key !== "create") $("#wizard").reset();
    if (key !== "vault") $("#vaultImport").open = false;
    $("#metrics").hidden = !["requests","access","overview"].includes(key);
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
    for (const node of all(".countdown")) {
      const remaining = Math.ceil((Date.parse(node.dataset.expiry) - Date.now()) / 1000);
      node.textContent = remaining <= 0 ? "Platnost skončila" : "Zbývá " +
        (remaining >= 86400 ? Math.floor(remaining / 86400) + " d" : remaining >= 3600 ?
        Math.floor(remaining / 3600) + " h " + Math.floor(remaining % 3600 / 60) + " min" :
        remaining >= 60 ? Math.floor(remaining / 60) + " min " + remaining % 60 + " s" : remaining + " s");
    }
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
      for (const id of ["sessions","servers","paired","events","vaultOverview"]) {
        const node = $("#"+id), newer = $("#"+id,fresh);
        if (node.innerHTML !== newer.innerHTML) node.replaceChildren(...newer.childNodes);
      }
      refreshVault(fresh);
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
  function initCredentialForm(form) {
    if (!form || window.cbDesktop) return;
    const kind = form.elements.kind;
    function selectKind() {
      for (const group of all(".credential-fields", form)) {
        const active = group.dataset.kind === kind.value;
        group.hidden = group.disabled = !active;
        if (!active) for (const input of all("input,textarea", group)) input.value = "";
      }
    }
    kind.addEventListener("change", selectKind);
    form.addEventListener("reset", () => setTimeout(selectKind, 0));
    form.addEventListener("submit", e => {
      const fields = JSON.parse(kind.selectedOptions[0].dataset.fields);
      const group = all(".credential-fields", form).find(g => g.dataset.kind === kind.value);
      let total = 0;
      for (const field of fields) {
        const value = $('[name="field.' + field.name + '"]', group)?.value ?? "";
        const file = $('[name="file.' + field.name + '"]', group)?.files?.[0];
        total += file ? (field.name.endsWith("Base64") ? 4 * Math.ceil(file.size / 3) : file.size) : new TextEncoder().encode(value).length;
        if ((file && (value.length > 0 || file.size > 24576)) ||
            (!field.optional && !value.trim() && !file?.size) ||
            total > 24576) {
          e.preventDefault();
          e.stopImmediatePropagation();
          notify("Vyplňte povinné hodnoty. Celkový limit včetně Base64 je 24 KiB.", true);
          return;
        }
      }
      if (kind.value === "ServiceAccountJson") {
        const text = $('[name="field.json"]', group).value;
        if (text) {
          try {
            const json = JSON.parse(text);
            if (!json || Array.isArray(json) || typeof json !== "object" || !Object.keys(json).length) throw Error();
          } catch {
            e.preventDefault();
            e.stopImmediatePropagation();
            notify("JSON musí obsahovat neprázdný objekt.", true);
          }
        }
      }
    });
    selectKind();
  }
  document.addEventListener("submit", async e => {
    e.preventDefault();
    if (saving || e.target.id === "profileEditor") return;
    const form = e.target, button = e.submitter, data = new FormData(form, button);
    const path = new URL(form.action).pathname;
    if (data.get("expiry")) data.set("expiresAt", new Date(data.get("expiry")).toISOString());
    if (form.dataset.revision) data.set("revision", form.dataset.revision);
    const operation = data.get("operation");
    if (operation === "verify" && !confirm("Odeslat token přímo službě " + button.dataset.provider + " pro ověření přihlášení?")) return;
    if (path === "/manage/vault" && ["delete","disable"].includes(operation)) {
      const row = form.closest(".vaultRow");
      const warning = operation === "delete" ? "Trvale odstranit údaj? Profily zůstanou bez hodnoty." : "Deaktivovat údaj?";
      if (!confirm(row.dataset.title + "\n" + warning + " Zruší se související oprávnění a běžící úlohy všech propojených profilů.")) return;
    }
    if (path.startsWith("/proposal/") && data.has("executable") &&
        (!!data.get("executable").trim() === data.has("checkOnly") || data.has("checkOnly") && data.get("arguments").trim())) {
      notify("Vyberte buď konkrétní program, nebo pouze test předání bez argumentů.",true);
      return;
    }
    if (path === "/manage/settings") {
      try { if (!Array.isArray(JSON.parse(data.get("json")))) throw Error(); }
      catch { notify("Zkontrolujte JSON. Registr musí být pole profilů.", true); return; }
    }
    saving = true;
    generation++;
    const controls = all("button",form);
    for (const item of controls) item.disabled = true;
    try {
      const selection = form.querySelector("[data-project-file]");
      if (selection) {
        const {projectFile,line,column,count} = selection.dataset;
        const file = selection.files[0];
        if (!file || file.name !== projectFile || file.size > 8388608) {
          notify("Vyberte uvedený soubor do 8 MiB.", true);
          return;
        }
        let literal;
        try {
          const text = new TextDecoder("utf-8", {fatal:true}).decode(await file.arrayBuffer());
          const row = text.split(/\r\n?|\n/, Number(line))[line-1];
          literal = row?.slice(column-1, Number(column)-1+Number(count));
        } catch { /* Invalid file. Do not log its contents. */ }
        if (!literal || literal.length !== Number(count) || /[\u0000-\u001f\u007f]/.test(literal)) {
          notify("Pozice nesouhlasí. Zkontrolujte soubor, řádek, sloupec a kódování UTF-8.", true);
          return;
        }
        data.set("projectLiteral", literal);
      }
      const verifying = form.dataset.identity === "yes";
      if (verifying) notify("Dokončete ověření identity v systémovém okně.");
      const response = await fetch(path, {method:"POST", body:data, headers:{"X-CB-UI":"1"},signal:AbortSignal.timeout(verifying || path.startsWith("/proposal/") || path.startsWith("/manage/") ? 105000 : 15000)});
      if (!response.ok) {
        if (response.status === 409) await update(true);
        notify(response.status === 403 ? "Platnost stránky skončila. Načtěte ji znovu." :
          response.status === 400 || response.status === 409 ? await response.text() : "Operaci se nepodařilo ověřit. Zkontrolujte historii.", true);
        return;
      }
      if (path === "/manage/verify") { notify("Identita ověřena. Žádné oprávnění nebylo vydáno."); return; }
      if (path === "/manage/security") { window.cbDesktop ? window.cbDesktop("/reload") : location.reload(); return; }
      if (path === "/manage/create") {
        form.reset();
        history.replaceState(null, "", "#vault");
        sessionStorage.setItem("createdAccess", "yes");
        window.cbDesktop ? window.cbDesktop("/reload") : location.reload();
        return;
      }
      if (path === "/manage/vault-edit") { sessionStorage.setItem("editedAccess","yes"); window.cbDesktop ? window.cbDesktop("/reload") : location.reload(); return; }
      if (path === "/manage/settings") { window.cbDesktop ? window.cbDesktop("/reload") : location.reload(); return; }
      const vaultMessages = {verify:"Služba ověřila token pro čtení účtu. Další oprávnění nebyla testována.", check:"Údaj lze dešifrovat a má očekávaný formát. Přihlášení u služby nebylo ověřeno.",
        delete:"Údaj odstraněn z trezoru. U poskytovatele ho odvolejte zvlášť.", enable:"Údaj aktivován.", disable:"Údaj deaktivován."};
      const message = path.startsWith("/proposal/") ? "Údaj uložen. Program se nespustil. Použití vyžaduje samostatnou žádost." :
        path === "/manage/vault" ? vaultMessages[operation] : path.startsWith("/approve/") ? (data.get("reusable") ? "Přístup pro konverzaci povolen." : "Jednorázový přístup povolen.") :
        path.startsWith("/deny/") ? "Žádost zamítnuta." : (path.endsWith("secret") || path.endsWith("credential")) ? "Údaj uložen do trezoru." :
        path.endsWith("unpair") ? "Párování zrušeno." : "Přístup odvolán.";
      form.reset();
      if (form.dataset.revision) closeImport();
      notify(message);
      await update(true);
    } catch { notify("Výsledek není potvrzený. Než akci zopakujete, zkontrolujte historii.",true); }
    finally {
      if (path.endsWith("secret") && form.elements.value) form.elements.value.value = "";
      if (path.endsWith("credential") || path.endsWith("create")) {
        for (const input of all(".credential-fields input,.credential-fields textarea", form)) input.value = "";
      }
      for (const item of controls) item.disabled = false;
      saving = false;
    }
  });
  const vaultRows = () => all(".vaultRow");
  let vaultHtml = $("#vaultRows").innerHTML;
  function filterVault() {
    const query = normalize($("#vaultQuery").value.trim()), env = $("#vaultEnv").value;
    const kind = $("#vaultKind").value, state = $("#vaultState").value;
    const items = vaultRows();
    for (const row of items) {
      const d = row.dataset;
      row.hidden = !normalize(d.find).includes(query) || !!(env && !d.env.split(" ").includes(env) ||
        kind && d.kind !== kind || state && d.state !== state);
    }
    $("#vaultEmpty").hidden = items.some(r => !r.hidden);
    $("#vaultEmpty").textContent = items.length ? "Žádné položky neodpovídají výběru." : "Zatím nemáte uložené údaje. Zvolte Přidat přístup.";
  }
  function refreshVault(fresh) {
    const next = $("#vaultRows", fresh);
    if (next.innerHTML === vaultHtml) return;
    vaultHtml = next.innerHTML;
    const expanded = new Map(vaultRows().filter(r => r.open).map(r => [r.dataset.ref, !!$(".changes",r)?.open]));
    $("#vaultRows").replaceChildren(...next.childNodes);
    for (const row of vaultRows()) {
      row.open = expanded.has(row.dataset.ref);
      if (expanded.get(row.dataset.ref) && $(".changes",row)) $(".changes",row).open = true;
    }
    filterVault();
  }
  function closeImport() {
    const panel = $("#vaultImport");
    panel.open = false;
    $("#importTitle").textContent = "Samostatný údaj";
    $(".legacy-secret").open = false;
    $(".legacy-secret").hidden = false;
    for (const form of all("form", panel)) {
      form.reset();
      form.hidden = false;
      delete form.dataset.revision;
      delete form.dataset.identity;
      for (const label of all("label",form)) label.hidden = false;
    }
  }
  $("#cancelEdit").onclick = () => $("#vaultEditor").hidden = true;
  if (sessionStorage.getItem("editedAccess")) {
    sessionStorage.removeItem("editedAccess");
    notify("Přístup byl upraven.");
  }
  $("#cancelImport").onclick = closeImport;
  $("#vaultImport").ontoggle = e => { if (!e.target.open) closeImport(); };
  $(".vaultFilters").oninput = filterVault;
  $("#overview").onclick = e => {
    const link = e.target.closest("[data-filter]");
    if (link) {
      for (const input of all(".vaultFilters input,.vaultFilters select")) input.value = "";
      $("#vaultState").value = link.dataset.filter;
      filterVault();
    }
  };
  $("#vaultRows").onclick = e => {
    const edit = e.target.closest(".editVault");
    if (edit) {
      closeImport();
      const p = JSON.parse(edit.dataset.profile), editor = $("#vaultEditor"), form = $("form", editor);
      form.reset();
      for (const [name,value] of Object.entries({id:p.id, version:p.version, display:p.displayName, endpoint:p.endpoint,
        purpose:p.purpose, aliases:p.aliases?.join(", "), permissions:p.permissions?.join(", "), mode:p.approvalMode}))
        form.elements.namedItem(name).value = value ?? "";
      for (const option of form.elements.mode.options) option.disabled = p.environment === "ProdAdmin"
        ? option.value !== "Identity" : option.value === "Auto" && (p.environment === "Prod" || !!p.scriptMode);
      editor.hidden = false;
      editor.scrollIntoView({block:"start"});
      form.elements.display.focus();
      return;
    }
    if (!e.target.closest(".replaceSecret")) return;
    $("#vaultEditor").hidden = true;
    const row = e.target.closest(".vaultRow"), info = row.dataset;
    const panel = $("#vaultImport"), legacy = info.kind === "imported";
    closeImport();
    $("#importTitle").textContent = info.title + " · " + (info.state === "missing" ? "Doplnit údaj" : "Nahradit údaj");
    $("#credentialForm").hidden = legacy;
    $(".legacy-secret").hidden = !legacy;
    $(".legacy-secret").open = legacy;
    const form = legacy ? $(".legacy-secret form") : $("#credentialForm");
    form.dataset.revision = info.revision;
    form.dataset.identity = info.identity;
    for (const name of ["id","owner","kind"]) {
      const input = form.elements.namedItem(name);
      if (!input) continue;
      input.value = name === "id" ? info.ref : info[name];
      input.closest("label").hidden = true;
    }
    if (!legacy) form.elements.kind.dispatchEvent(new Event("change"));
    panel.open = true;
    panel.scrollIntoView({block:"start"});
    $("input[type=password]:enabled, input[type=text]:enabled, textarea:enabled", form)?.focus();
  };
  filterVault();

  function initWizard() {
    const form = $("#wizard"), field = name => form.elements.namedItem(name);
    let suggested = "";
    function service() {
      const match = all("#services option").find(o => o.value.toLowerCase() === field("server").value.trim().toLowerCase());
      if (!field("endpoint").value || field("endpoint").value === suggested) {
        suggested = match?.dataset.endpoint ?? "";
        field("endpoint").value = suggested;
      }
    }
    function preview() {
      const service = field("server").value.trim();
      const label = field("display").value.trim();
      $("#review").hidden = !service || !label;
      const env = field("environment").value;
      $("#chatExample").textContent = "„Použij přístup " + label + " pro " + service + " v prostředí " + env + ".“";
    }
    function policy() {
      const env = field("environment").value, mode = field("approvalMode"), admin = env === "ProdAdmin";
      for (const option of mode.options)
        option.disabled = admin ? option.value !== "Identity" : env === "Prod" && option.value === "Auto";
      if (admin) mode.value = "Identity";
      else if (env === "Prod" && mode.value === "Auto") mode.value = "Manual";
      $("#policyNote").textContent = admin ? "Každé použití vyžaduje nové ověření identity." :
        mode.value === "Identity" ? "Při schválení ověříte identitu v systémovém okně." :
        mode.value === "Auto" ? "Automaticky projde pouze jednorázový přístup." :
        "Každou novou žádost schválíte ve správě brokeru.";
    }
    function delivery() {
      $("#program").disabled = $("#program").hidden = field("delivery").value !== "custom";
      $("#checkNote").hidden = field("delivery").value !== "check";
    }
    function mapping() {
      const spec = JSON.parse(field("kind").selectedOptions[0].dataset.fields);
      $("#variables").textContent = "Proměnné procesu · " + spec.map(f => f.environmentVariable).join(", ");
    }
    field("server").oninput = service;
    field("environment").onchange = field("approvalMode").onchange = policy;
    field("delivery").onchange = delivery;
    field("kind").onchange = mapping;
    form.addEventListener("input", preview);
    form.addEventListener("reset", () => setTimeout(() => {
      suggested = "";
      policy(); delivery(); mapping(); preview();
    }, 0));
    if (sessionStorage.getItem("createdAccess")) {
      sessionStorage.removeItem("createdAccess");
      notify("Přístup byl vytvořen a údaj uložen do trezoru.");
    }
    policy(); delivery(); mapping(); preview();
  }
  function initProfiles() {
    const form = $("#profileEditor");
    const selector = $("#resource");
    const raw = $('textarea[name=json]');
    let dirty = false, previous, currentProfile;
    const commit = $('form[action="/manage/settings"]');
    $("#vault").addEventListener("click", open);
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
    function mapping() {
      const option = field("credentialKind").selectedOptions[0];
      const fields = option ? JSON.parse(option.dataset.fields) : [];
      $("#fieldMapping").replaceChildren(...fields.map(f => {
        const item = document.createElement("li");
        const variable = currentProfile?.processProfile?.scriptMode ? "CB_SCRIPT_" + f.name.toUpperCase() : f.environmentVariable;
        item.textContent = f.label + " → " + variable + (f.optional ? " (volitelné)" : "");
        return item;
      }));
    }
    function bindingMode() {
      const typed = field("bindingMode").value === "typed";
      $("#typedProfile").hidden = !typed;
      $("#bindings").hidden = typed;
      field("credentialReference").required = typed;
      const container = $("#bindings");
      if (!typed && !container.children.length && currentProfile?.processProfile?.credentialReference) {
        const fields = JSON.parse(field("credentialKind").selectedOptions[0].dataset.fields);
        for (const f of fields) {
          const key = currentProfile.processProfile.scriptMode ? "CB_SCRIPT_" + f.name.toUpperCase() : f.environmentVariable;
          addBinding(container, key, "");
        }
      }
      for (const input of all("[data-binding]", form)) input.disabled = typed;
      mapping();
    }
    function addBinding(container, key, reference) {
      const label = document.createElement("label");
      label.textContent = "Odkaz v trezoru pro " + key;
      const input = document.createElement("input");
      input.dataset.binding = key;
      input.value = reference;
      input.required = true;
      label.append(input);
      container.append(label);
    }
    function constrainKinds(profile) {
      const mode = profile.processProfile?.scriptMode;
      const required = mode === "Token" ? "Token" : mode === "Credential" ? "UsernamePassword" : null;
      for (const option of field("credentialKind").options) option.disabled = !!required && option.value !== required;
      if (required) field("credentialKind").value = required;
    }
    function constrainApproval() {
      const mode = field("approvalMode"), env = field("environment").value;
      const admin = env === "ProdAdmin";
      const auto = !admin && env !== "Prod" && !currentProfile?.processProfile?.scriptMode;
      for (const option of mode.options)
        option.disabled = (admin && option.value !== "Identity") || (!auto && option.value === "Auto");
      if (admin) mode.value = "Identity";
      else if (!auto && mode.value === "Auto") mode.value = "Manual";
      mode.disabled = admin;
      $("#approvalHint").textContent = admin ? "Každé použití vyžaduje nové ověření. Povolení pro konverzaci není dostupné." :
        mode.value === "Identity" ? "Schválení vyžaduje ověření v operačním systému." :
        !auto ? "Automatické schválení není dostupné pro produkci ani ověřované skripty." :
        "Automatické schválení platí pro jednorázový přístup. Opakované použití schvalujete ručně.";
    }
    field("environment").onchange = field("approvalMode").onchange = constrainApproval;
    function populate(id) {
      const profiles = JSON.parse(raw.value);
      if (!Array.isArray(profiles)) throw Error();
      selector.replaceChildren(...profiles.map(p => new Option(p.displayName + " · " + p.id, p.id)));
      if (id) selector.value = id;
      const profile = profiles.find(p => p.id === selector.value);
      form.hidden = !profiles.length;
      if (!profile) return;
      previous = profile.id;
      currentProfile = profile;
      field("display").value = profile.displayName;
      field("aliases").value = (profile.aliases ?? []).join(", ");
      field("purpose").value = profile.purpose ?? "";
      field("ttl").value = profile.maxTtlSeconds ?? "";
      field("clients").value = (profile.allowedClients ?? []).join(", ");
      field("scopes").value = (profile.permissions ?? []).join(", ");
      field("environment").value = profile.environment;
      field("approvalMode").value = profile.approvalMode ?? "Manual";
      constrainApproval();
      const process = profile.processProfile;
      field("bindingMode").options[1].disabled = !process;
      field("bindingMode").value = process?.credentialReference ? "typed" : "legacy";
      field("credentialKind").value = profile.credentialKind || "Token";
      constrainKinds(profile);
      field("credentialReference").value = process?.credentialReference ?? "";
      const container = $("#bindings");
      container.replaceChildren();
      for (const [key, reference] of Object.entries(profile.processProfile?.staticSecretBindings ?? {})) {
        addBinding(container, key, reference);
      }
      bindingMode();
    }
    try { populate(); } catch { form.hidden = true; $("#advanced").open = true; }
    selector.onchange = () => {
      if (dirty) { selector.value = previous; notify("Nejprve připravte rozepsané změny.", true); return; }
      populate(selector.value);
    };
    field("bindingMode").onchange = bindingMode;
    field("credentialKind").onchange = mapping;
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
      if (list("aliases").length) profile.aliases = list("aliases");
      else delete profile.aliases;
      if (field("purpose").value.trim()) profile.purpose = field("purpose").value.trim();
      else delete profile.purpose;
      profile.allowedClients = list("clients");
      profile.permissions = list("scopes");
      if (field("ttl").value) profile.maxTtlSeconds = Number(field("ttl").value);
      else delete profile.maxTtlSeconds;
      profile.environment = field("environment").value;
      profile.approvalMode = field("approvalMode").value;
      if (field("bindingMode").value === "typed") {
        if (!profile.processProfile || !field("credentialReference").value.trim()) {
          notify("Vyplňte odkaz na typovaný údaj.", true); return;
        }
        profile.credentialKind = field("credentialKind").value;
        profile.processProfile.credentialReference = field("credentialReference").value.trim();
        delete profile.processProfile.staticSecretBindings;
        delete profile.processProfile.allowedDynamicEnvironmentVariables;
      } else {
        if (profile.processProfile) {
          delete profile.processProfile.credentialReference;
          profile.processProfile.staticSecretBindings ??= {};
        }
        for (const input of all("[data-binding]", form)) {
          if (!input.value.trim()) { notify("Odkaz na údaj musí být vyplněný.",true); return; }
          profile.processProfile.staticSecretBindings[input.dataset.binding] = input.value.trim();
        }
      }
      raw.value = JSON.stringify(profiles, null, 2);
      raw.readOnly = dirty = false;
      commit.elements.confirm.checked = false;
      populate(profile.id);
      $("#changes").textContent = "Změny profilu " + profile.id + " jsou připravené. Pro použití je níže potvrďte a uložte.";
      commit.scrollIntoView({block:"nearest"});
    };
  }
  initCredentialForm($("#credentialForm"));
  initWizard();
  initCredentialForm($("#wizard"));
  initProfiles();
  showPage();
  filter();
  ages();
  if (window.cbDesktop) document.documentElement.dataset.initialized = "yes";
  setInterval(update, 4000);
})();
