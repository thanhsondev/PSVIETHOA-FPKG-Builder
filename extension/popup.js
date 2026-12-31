"use strict";

const byId = id => document.getElementById(id);
const talk = (action, item) => api.runtime.sendMessage({ action, item }).catch(() => "failed");
document.documentElement.lang = api.i18n.getUILanguage();
for (const el of document.querySelectorAll("[data-label]")) el.textContent = text(el.dataset.label);
for (const el of document.querySelectorAll("[data-label-placeholder]")) el.placeholder = text(el.dataset.labelPlaceholder);
byId("version").textContent = extensionVersion;

function notify(key) {
  byId("note").hidden = !key;
  byId("note").textContent = key ? text(key) : "";
}

byId("pasteForm").onsubmit = async event => {
  event.preventDefault();
  const input = byId("paste");
  let url;
  try { url = new URL(input.value.trim()); } catch { notify("invalidLink"); return; }
  if (!/^https?:$/.test(url.protocol) || url.username || url.password) { notify("invalidLink"); return; }
  const button = byId("pasteSend");
  button.disabled = true;
  button.textContent = text("sending");
  const result = await talk("send", { url: url.href, paste: true });
  button.disabled = false;
  button.textContent = text("send");
  if (result === "page") {
    notify("pageLink");
    const open = document.createElement("button");
    open.type = "button";
    open.textContent = text("openPage");
    open.onclick = () => api.tabs.create({ url: url.href });
    byId("note").append(" ", open);
  } else {
    notify(result === "sent" ? "handed" : result);
    if (result === "sent" || result === "opened") input.value = "";
  }
};

function status(key) {
  const online = key === "connected";
  byId("status").textContent = text(online ? key : "offline");
  byId("status").classList.toggle("online", online);
  byId("connect").hidden = online;
}

byId("connect").onclick = async () => {
  byId("connect").disabled = true;
  notify("pairing");
  const result = await talk("connect");
  status(result);
  notify(result === "connected" ? null : result);
  byId("connect").disabled = false;
};

// Chỉ hàm này chạy trong tab hiện tại sau khi người dùng mở cửa sổ tiện ích.
function scanPage() {
  const links = new Map();
  for (const a of document.links) {
    if (links.size >= 200) break;
    try {
      const url = new URL(a.href);
      if (!/^https?:$/.test(url.protocol) || url.username || url.password || url.href.length > 16384) continue;
      url.hash = "";
      const name = decodeURIComponent(url.pathname.split("/").pop());
      const label = a.textContent.trim().slice(0, 180);
      const file = [a.download, name, label].find(s => /\.f?pkg$/i.test(s));
      const host = url.hostname.replace(/^www\./, "");
      const share = (/^(drive|docs)\.google\.com$/.test(host) && (/^\/file\/d\//.test(url.pathname) || url.searchParams.has("id")))
        || (/^(dropbox\.com|mediafire\.com|pixeldrain\.(com|net))$/.test(host) && /^\/(s|scl|file|u|api\/file)\//.test(url.pathname))
        || (/^(1drv\.ms|onedrive\.live\.com)$/.test(host) || host.endsWith(".sharepoint.com"))
          && (url.pathname.length > 1 || url.searchParams.has("id") || url.searchParams.has("resid"));
      if (file || share) links.set(url.href, file || label || host);
    } catch {}
  }
  return [...links];
}

async function setting(key, site, enabled) {
  const values = new Set((await api.storage.local.get(defaults))[key]);
  if (enabled) values.add(site);
  else values.delete(site);
  await api.storage.local.set({ [key]: [...values] });
}

async function pageSettings(tab, url, prefs) {
  byId("host").textContent = url.hostname;
  const site = byId("site");
  site.disabled = false;
  site.checked = !prefs.excluded.includes(url.hostname);
  site.onchange = () => setting("excluded", url.hostname, !site.checked);

  const login = byId("login");
  const access = siteAccess(url);
  login.disabled = false;
  login.checked = prefs.signedIn.includes(url.origin) && await api.permissions.contains(access);
  login.onchange = async () => {
    let allow = login.checked;
    if (allow) {
      allow = await api.permissions.request(access).catch(() => false);
      login.checked = allow;
      notify(allow ? null : "permissionDenied");
    } else {
      // Không xoá quyền loopback dùng chung với bộ nhận.
      if (url.hostname !== "127.0.0.1") await api.permissions.remove({ origins: access.origins }).catch(() => {});
      notify(null);
    }
    await setting("signedIn", url.origin, allow);
  };

  const [{ result }] = await api.scripting.executeScript({ target: { tabId: tab.id }, func: scanPage });
  for (const [href, label] of result) {
    const link = webUrl(href);
    if (!link) continue;
    const li = document.createElement("li");
    const name = document.createElement("span");
    name.textContent = label;
    name.title = label;
    const host = document.createElement("small");
    host.textContent = link.hostname;
    name.append(host);
    const send = document.createElement("button");
    send.textContent = text("send");
    send.onclick = async () => {
      send.disabled = true;
      send.textContent = text("sending");
      const key = await talk("send", { url: href, page: tab.url, title: tab.title, storeId: tab.cookieStoreId });
      send.textContent = text(key === "sent" ? "sent" : "retry");
      send.disabled = key !== "sent";
      notify(key === "sent" ? null : key);
    };
    li.append(name, send);
    byId("links").append(li);
    byId("empty").hidden = true;
  }
}

async function init() {
  const prefs = await api.storage.local.get(defaults);
  const enabled = byId("enabled");
  enabled.checked = prefs.enabled;
  enabled.onchange = () => api.storage.local.set({ enabled: enabled.checked });
  talk("status").then(status);
  const [tab] = await api.tabs.query({ active: true, currentWindow: true });
  const url = webUrl(tab?.url);
  if (url && !tab.incognito) await pageSettings(tab, url, prefs);
  else byId("empty").textContent = text("restricted");
}

init().catch(() => { byId("empty").textContent = text("restricted"); });
