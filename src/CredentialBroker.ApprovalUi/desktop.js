(() => {
  "use strict";
  if (window !== window.top) return;
  const pending = new Map();
  let sequence = 0;
  const send = (path, fields = {}) => {
    const id = ++sequence;
    const packet = JSON.stringify({id, path, fields});
    if (window.chrome?.webview) window.chrome.webview.postMessage(packet);
    else window.webkit.messageHandlers.credBroker.postMessage(packet);
    return id;
  };
  window.cbReceive = reply => {
    if (reply.navigate) { location.hash = reply.navigate; return; }
    const finish = pending.get(reply.id);
    pending.delete(reply.id);
    if (finish) finish(reply);
  };
  window.chrome?.webview?.addEventListener("message", e => window.cbReceive(e.data));
  window.cbDesktop = path => send(path, {view:location.hash});
  window.fetch = (path, options = {}) => new Promise((resolve,reject) => {
    const fields = Object.fromEntries(options.body || []);
    const id = send(path, fields);
    const abort = () => {pending.delete(id); reject(new Error("Cancelled"));};
    options.signal?.addEventListener("abort",abort,{once:true});
    pending.set(id, reply => {
      options.signal?.removeEventListener("abort",abort);
      resolve(new Response(reply.status === 204 ? null : reply.body, {status:reply.status}));
    });
  });
  let active = 0;
  for (const event of ["pointerdown","keydown","wheel"]) document.addEventListener(event,e => {
    if (e.isTrusted && Date.now()-active > 2000) {active = Date.now(); send("/activity");}
  },true);
  document.addEventListener("DOMContentLoaded", async () => {
    document.getElementById("lockDesktop")?.addEventListener("click",()=>send("/lock"));
    if (document.querySelector("#backups form") && (!document.querySelector("#backups #recovery") ||
        !document.querySelector("#backups form[data-identity=yes] button[value=create]"))) return;
    if (location.hash === "#settings" && (!document.querySelector("#settings:not([hidden]) .protection") ||
        document.querySelectorAll(".policyGrid select").length !== 6)) return;
    if (document.documentElement.dataset.initialized === "yes" && document.querySelector("#requests") && !document.querySelector("[name^='field.'],input[type=password],input[type=file]")) {
      const probe = await fetch("/live");
      if (probe.ok && (await probe.text()).includes('id="rows"')) send("/ready");
    }
  });
})();
