"use strict";

if (typeof importScripts === "function") importScripts("common.js");

const ports = [19700, 19701, 19702, 19703];
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
const utf8 = new TextEncoder();
const hex = bytes => Array.from(bytes, b => b.toString(16).padStart(2, "0")).join("");
const random = length => hex(crypto.getRandomValues(new Uint8Array(length)));
const heartbeat = "contact";
const recovery = "resume:";
const decisionAlarm = "decision:";
const caughtAlarm = "caught:";
const inFlight = new Set();
const allowNext = new Set();
// storage.session không ghi ra đĩa. Firefox cũ không có nó thì dùng local cho
// bản ghi chỉ chứa mã tải và hàm băm, tuyệt đối không chứa URL hay cookie.
const transientStore = api.storage.session || api.storage.local;

async function transientList(key) {
  const result = await transientStore.get({ [key]: [] });
  return Array.isArray(result[key]) ? result[key] : [];
}

async function rememberPending(record) {
  const records = (await transientList("pendingCatches")).filter(item => item?.id !== record.id);
  records.push(record);
  await transientStore.set({ pendingCatches: records.slice(-64) });
}

async function forgetPending(id) {
  const records = (await transientList("pendingCatches")).filter(item => item?.id !== id);
  await transientStore.set({ pendingCatches: records });
}

async function hashUrl(url) {
  return hex(new Uint8Array(await crypto.subtle.digest("SHA-256", utf8.encode(url))));
}

async function rememberAllowNext(url) {
  const hash = await hashUrl(url);
  allowNext.add(url);
  const now = Date.now();
  const records = (await transientList("allowNext")).filter(item => item?.at > now - 10 * 60 * 1000 && item?.hash !== hash);
  records.push({ hash, at: now });
  await transientStore.set({ allowNext: records.slice(-128) });
}

async function consumeAllowNext(url) {
  if (allowNext.delete(url)) return true;
  const hash = await hashUrl(url);
  const now = Date.now();
  const records = await transientList("allowNext");
  const found = records.some(item => item?.hash === hash && item?.at > now - 10 * 60 * 1000);
  await transientStore.set({ allowNext: records.filter(item => item?.hash !== hash && item?.at > now - 10 * 60 * 1000) });
  return found;
}

async function browserName() {
  const ua = navigator.userAgent;
  if (/Firefox\//.test(ua)) return "Firefox";
  if (/Edg\//.test(ua)) return "Edge";
  if (/coc_coc|coccoc/i.test(ua)) return "Cốc Cốc";
  if (/OPR\//.test(ua)) return "Opera";
  if (/Vivaldi\//.test(ua) || navigator.userAgentData?.brands.some(b => b.brand === "Vivaldi")) return "Vivaldi";
  if (await navigator.brave?.isBrave()) return "Brave";
  return "Chrome";
}

async function post(port, path, authorization, body, timeout) {
  const response = await fetch("http://127.0.0.1:" + port + path, {
    method: "POST", cache: "no-store", redirect: "error", credentials: "omit", referrerPolicy: "no-referrer",
    headers: { "Content-Type": "application/json", Authorization: authorization },
    body, signal: AbortSignal.timeout(timeout)
  });
  return { status: response.status, data: await response.json() };
}

// Chỉ xin ghép đôi khi người dùng bấm Kết nối. Mỗi lần thử dùng khoá riêng.
async function pair() {
  const body = JSON.stringify({ name: await browserName(), version: extensionVersion });
  for (const port of ports) {
    try {
      const secret = random(32);
      const { status, data } = await post(port, "/pair", "Bearer " + secret, body, 61000);
      if (status === 403 || status === 429) return "denied";
      if (status !== 200 || !/^[0-9a-f]{32}$/.test(data?.id)) continue;
      await api.storage.local.set({ pairing: { id: data.id, secret } });
      if (data.version) await reloadForVersion(data.version);
      return "connected";
    } catch {}
  }
  return "failed";
}

async function signed(port, path, pairing, payload, timeout) {
  const key = await crypto.subtle.importKey("raw", Uint8Array.from(pairing.secret.match(/../g), h => parseInt(h, 16)),
    { name: "HMAC", hash: "SHA-256" }, false, ["sign"]);
  const sign = async value => hex(new Uint8Array(await crypto.subtle.sign("HMAC", key, utf8.encode(value))));
  const body = JSON.stringify(payload);
  const nonce = random(16);
  const message = [port, path, nonce, body].join("\n");
  const auth = "PSVIETHOA " + [pairing.id, nonce, await sign(message)].join(".");
  const { status, data } = await post(port, path, auth, body, timeout);
  return { ok: status === 200 && data?.proof === await sign("ok\n" + message), data, status };
}

// App vừa lên bản khác thì nó đã ghi tệp mới vào thư mục tiện ích: nạp lại một lần cho mỗi số. Nạp rồi mà số vẫn lệch (tiện ích nằm ở thư mục khác) thì cứ
// chạy tiếp, hai bên vẫn hiểu nhau.
async function reloadForVersion(version) {
  if (version === extensionVersion) return false;
  const { reloadedVersion } = await api.storage.local.get({ reloadedVersion: "" });
  if (reloadedVersion === version) return false;
  await api.storage.local.set({ reloadedVersion: version });
  api.runtime.reload();
  return true;
}

// Không gửi địa chỉ hoặc thông tin đăng nhập tới cổng chưa chứng minh được khoá.
async function receiver() {
  const { pairing } = await api.storage.local.get("pairing");
  if (pairing) {
    for (const port of ports) {
      try {
        const result = await signed(port, "/status", pairing, { version: extensionVersion }, 350);
        if (!result.ok) continue;
        if (result.data?.version && await reloadForVersion(result.data.version)) return null;
        await arm(port);
        return { port, pairing };
      } catch {}
    }
  }
  await arm(0);
  return null;
}

// ── Bắt ngay từ câu trả lời của máy chủ ──
// Máy chủ vừa trả lời bằng một gói là dừng ở đó, trước khi trình duyệt tạo lượt tải: trình quản lý tải khác (IDM…) chỉ giành được lượt tải đã tạo. App đang mở thì
// chuyển hướng tới nó, nó đáp "không có gì" nên trang đứng yên. App đang tắt thì chặn, đưa thẻ về trang cũ rồi gọi app dậy.
// Chỉ Chromium từ bản 128 so được câu trả lời trong luật; trình duyệt khác giữ cách nhìn lượt tải ở dưới.
const ruleIds = [1, 2, 3, 4];
const answers = new Map();
const freshTabs = new Map();
const caughtUrls = new Map();
let armed = null, asleep = false;

function rules(port, excluded) {
  const skip = excluded.length ? { excludedRequestDomains: excluded, excludedInitiatorDomains: excluded } : {};
  const byName = {
    responseHeaders: [{ header: "content-disposition", values: ["pkg", "fpkg"].flatMap(end => ["*." + end, "*." + end + "\"*", "*." + end + ";*"]) }],
    excludedResponseHeaders: [{ header: "location" }]
  };
  const byPath = {
    regexFilter: "^https?://[^/?#]+/[^?#]*\\.f?pkg([?#]|$)", isUrlFilterCaseSensitive: false,
    excludedResponseHeaders: [{ header: "location" }, { header: "content-type", values: ["text/*", "application/json*", "application/xhtml*", "application/xml*"] }]
  };
  const page = port ? { type: "redirect", redirect: { url: "http://127.0.0.1:" + port + "/caught" } } : { type: "block" };
  return [[page, "main_frame", byName], [{ type: "block" }, "sub_frame", byName], [page, "main_frame", byPath], [{ type: "block" }, "sub_frame", byPath]]
    .map(([action, type, condition], i) => ({ id: ruleIds[i], action, condition: { ...condition, ...skip, resourceTypes: [type], requestMethods: ["get"] } }));
}

async function arm(port) {
  if (!api.webRequest || !api.declarativeNetRequest?.updateSessionRules) return;
  if (port) asleep = false;
  const prefs = await api.storage.local.get({ ...defaults, pairing: null });
  // Gọi mãi app không dậy (đã gỡ): thôi chặn, để trình duyệt tải như thường tới khi thấy lại app.
  const wanted = prefs.pairing && prefs.enabled && (port || !asleep) ? rules(port, [...new Set(prefs.excluded)]) : [];
  const key = JSON.stringify(wanted);
  if (key === armed) return;
  try {
    await api.declarativeNetRequest.updateSessionRules({ removeRuleIds: ruleIds, addRules: wanted });
    armed = key;
  } catch {
    // Bản Chromium cũ không biết điều kiện theo câu trả lời.
    await api.declarativeNetRequest.updateSessionRules({ removeRuleIds: ruleIds }).catch(() => {});
    armed = key;
  }
}

function headerOf(details, name) {
  return details.responseHeaders?.find(h => h.name.toLowerCase() === name)?.value ?? "";
}

function dispositionName(value) {
  const star = /filename\*\s*=\s*[\w-]*'[^']*'([^;]+)/i.exec(value);
  try { if (star) return decodeURIComponent(star[1].trim()); } catch {}
  const plain = /filename\s*=\s*("([^"]*)"|[^;]+)/i.exec(value);
  return plain ? (plain[2] ?? plain[1]).trim() : "";
}

// Ghi lại câu trả lời là một gói; luật ở trên quyết định có chặn hay không, ở đây chỉ để biết tên và cỡ.
function remember(details) {
  const url = webUrl(details.url);
  if (!url || headerOf(details, "location")) return;
  const given = dispositionName(headerOf(details, "content-disposition"));
  const name = [given, basename(url)].find(packageName);
  if (!name || !given && /^(text\/|application\/(json|xhtml|xml))/i.test(headerOf(details, "content-type"))) return;
  answers.set(details.requestId, { url: url.href, fileName: name.split(/[/\\]/).pop(), size: Number(headerOf(details, "content-length")) || undefined });
  if (answers.size > 64) answers.delete(answers.keys().next().value);
}

// Thẻ mở ra chỉ để tải thì đóng lại. Thẻ đang hiện trang báo chặn thì quay về trang cũ, nhưng phải đợi trang báo đó hiện xong: lùi sớm là lùi quá một trang.
async function tidy(details, blocked) {
  const id = details.tabId;
  if (id < 0) return;
  const tab = await api.tabs.get(id).catch(() => null);
  if (!tab) return;
  if (freshTabs.has(id) && (blocked || !tab.url || tab.url === "about:blank")) { await api.tabs.remove(id).catch(() => {}); return; }
  if (!blocked) return;
  for (let i = 0; i < 20; i++) {
    const now = await api.tabs.get(id).catch(() => null);
    if (!now) return;
    if (now.status === "complete" && now.url === details.url) { await api.tabs.goBack(id).catch(() => {}); return; }
    await sleep(100);
  }
}

async function settle(target, record) {
  const key = caughtAlarm + record.catchId;
  if (inFlight.has(key)) return;
  inFlight.add(key);
  try {
    await rememberPending(record);
    await api.alarms.create(key, { periodInMinutes: 0.5 });
    const decision = await catchDecision(target, record.catchId);
    await forgetPending(record.id);
    await api.alarms.clear(key).catch(() => {});
    if (decision !== "accepted") await downloadAgain(record.fileName, record.url);
  } finally {
    inFlight.delete(key);
  }
}

async function caught(details, blocked) {
  const found = answers.get(details.requestId);
  answers.delete(details.requestId);
  if (!found) return;
  let tab = details.tabId >= 0 ? await api.tabs.get(details.tabId).catch(() => null) : null;
  if (tab?.openerTabId != null && (!webUrl(tab.url) || tab.url === details.url)) tab = await api.tabs.get(tab.openerTabId).catch(() => tab);
  const page = webUrl(tab?.url) && tab.url !== details.url ? tab.url : details.initiator;
  if (details.type === "main_frame") tidy(details, blocked).catch(() => {});
  // Cửa sổ riêng tư không đi qua ứng dụng.
  if (tab?.incognito) { await api.downloads.download({ url: found.url, filename: found.fileName, incognito: true }).catch(() => {}); return; }
  // Trang bấm hai lần, hoặc khung ẩn và thẻ cùng mở một địa chỉ: chỉ hỏi một lần.
  const now = Date.now();
  for (const [url, at] of caughtUrls) if (now - at > 5000) caughtUrls.delete(url);
  if (caughtUrls.has(found.url)) return;
  caughtUrls.set(found.url, now);

  let target = await receiver();
  if (!target) {
    target = await wake("psviethoa://install", receiver);
    if (!target) { asleep = true; await arm(0); }
  }
  const result = target && await send(target, { ...found, page, title: tab?.title, storeId: tab?.cookieStoreId }, false, true).catch(() => null);
  if (!result?.catchId) { await downloadAgain(found.fileName, found.url); return; }
  await settle(target, { id: "r" + result.catchId, catchId: result.catchId, url: found.url, fileName: found.fileName });
}

// Gọi app dậy qua psviethoa:// rồi đợi nó mở cổng: app khởi động mất vài giây, và lần đầu trình duyệt còn hỏi người dùng. Thẻ trống mở ra để gọi thì tự đóng.
async function wake(address, ready) {
  const tab = await api.tabs.create({ url: address, active: true }).catch(() => null);
  let target = null;
  for (let i = 0; i < 40 && !target; i++) {
    await sleep(500);
    target = await ready();
    if (target === "denied") break;
  }
  if (target && tab?.id != null) await api.tabs.remove(tab.id).catch(() => {});
  return target;
}

async function send(target, item, quick, automatic = quick) {
  const url = webUrl(item.url);
  if (!url) return false;
  const page = webUrl(item.page);
  const headers = { "User-Agent": navigator.userAgent };
  if (page) headers.Referer = page.origin === url.origin ? page.origin + page.pathname : page.origin + "/";
  const { signedIn } = await api.storage.local.get(defaults);
  if (signedIn.includes(url.origin) && await api.permissions.contains(siteAccess(url))) {
    try {
      // Chỉ hỏi cookie áp dụng được cho đúng tệp và kho của tab này. Không lưu bản sao.
      const query = { url: url.href };
      if (item.storeId) query.storeId = item.storeId;
      const cookies = await api.cookies.getAll(query);
      if (cookies.length) headers.Cookie = cookies.map(c => c.name + "=" + c.value).join("; ");
    } catch {}
  }
  const fileName = item.fileName && !/[<>:"/\\|?*\x00-\x1f]/.test(item.fileName) ? item.fileName : undefined;
  const result = await signed(target.port, "/link", target.pairing, {
    url: url.href, fileName, size: item.size > 0 ? item.size : undefined, pageHost: page?.hostname,
    pageTitle: item.title?.replace(/[\x00-\x1f\x7f]/g, " ").slice(0, 512), headers, automatic
  }, quick ? 1100 : 3400);
  return result.ok ? result.data : null;
}

// Chỉ thao tác gửi thủ công mới mở ứng dụng. Địa chỉ có truy vấn hoặc phiên riêng không đi qua hệ điều hành.
async function manual(item) {
  const url = webUrl(item.url);
  if (!url) return "failed";
  if (item.paste && !fileAddress(url)) return "page";
  let target = await receiver();
  if (!target) {
    let { signedIn, pairing } = await api.storage.local.get({ signedIn: [], pairing: null });
    const direct = !url.search && !signedIn.includes(url.origin);
    const address = "psviethoa://install" + (direct ? "?url=" + encodeURIComponent(url.href) : "");
    // Lệnh hệ điều hành đã mang liên kết thì không gửi thêm lần thứ hai.
    if (direct && !pairing) { await api.tabs.create({ url: address }); return "opened"; }
    target = await wake(address, async () => {
      if (!pairing) {
        const result = await pair();
        if (result === "denied") return result;
        if (result !== "connected") return null;
        ({ pairing } = await api.storage.local.get({ pairing: null }));
      }
      return receiver();
    });
    if (target === "denied") return target;
    if (direct) return target ? "sent" : "opened";
  }
  return target && await send(target, item, false) ? "sent" : "failed";
}

async function catchDecision(target, catchId) {
  let missingSince = 0;
  for (;;) {
    if (!target) target = await receiver();
    try {
      if (target) {
        const result = await signed(target.port, "/status", target.pairing,
          { version: extensionVersion, catchId }, 900);
        if (result.ok && (result.data?.linkState === "accepted" || result.data?.linkState === "rejected")) {
          return result.data.linkState;
        }
        // pending là câu trả lời sống của app. Chờ vô hạn khi app còn giữ link.
        if (result.ok && result.data?.linkState === "pending") {
          missingSince = 0;
        } else if (!missingSince) {
          missingSince = Date.now();
        }
      }
    } catch {}
    if (!missingSince) missingSince = Date.now();
    if (Date.now() - missingSince >= 30_000) return "offline";
    await sleep(500);
  }
}

async function downloadAgain(fileName, finalUrl) {
  if (!finalUrl || await consumeAllowNext(finalUrl)) return false;
  await rememberAllowNext(finalUrl);
  try {
    await api.downloads.download({ url: finalUrl, filename: fileName || undefined, saveAs: false });
    return true;
  } catch { return false; }
}

async function resume(id) {
  try {
    const [item] = await api.downloads.search({ id });
    if (item?.paused) await api.downloads.resume(id);
    return true;
  } catch { return false; }
}

async function recoverPending(id) {
  if (inFlight.has(id)) return;
  const records = await transientList("pendingCatches");
  const pending = records.find(item => item?.id === id);
  if (!pending || !pending.catchId) {
    await forgetPending(id);
    await api.alarms.clear(decisionAlarm + id).catch(() => {});
    return;
  }

  inFlight.add(id);
  try {
    const [item] = await api.downloads.search({ id });
    if (!item) {
      await forgetPending(id);
      await api.alarms.clear(decisionAlarm + id).catch(() => {});
      return;
    }
    const target = await receiver();
    const decision = await catchDecision(target, pending.catchId);
    const finalUrl = item.finalUrl || item.url;
    if (decision === "accepted") {
      await api.downloads.cancel(id).catch(() => {});
    } else if (finalUrl && (decision === "rejected" || decision === "offline")) {
      await api.downloads.cancel(id).catch(() => {});
      await downloadAgain(item.filename?.split(/[/\\]/).pop() || basename(webUrl(finalUrl)), finalUrl);
    }
    const [cancelled] = await api.downloads.search({ id });
    if (cancelled?.state === "interrupted") await api.downloads.erase({ id }).catch(() => {});
    await forgetPending(id);
    await api.alarms.clear(decisionAlarm + id).catch(() => {});
  } finally {
    inFlight.delete(id);
  }
}

// Bản ghi của lượt bắt từ câu trả lời: không có lượt tải nào trong trình duyệt để hỏi, chỉ có mã bắt và địa chỉ (giữ trong RAM của trình duyệt).
async function recoverCaught(catchId) {
  const record = (await transientList("pendingCatches")).find(item => item?.catchId === catchId && item.url);
  if (record) await settle(await receiver(), record);
  else await api.alarms.clear(caughtAlarm + catchId).catch(() => {});
}

async function catchDownload(item) {
  const { id } = item;
  if (inFlight.has(id) || item.incognito || item.paused || item.state !== "in_progress") return;
  const url = webUrl(item.finalUrl || item.url);
  // Lượt tải không qua thẻ hay khung (nút có thuộc tính download): tên đã biết từ câu trả lời, không phải đợi trình duyệt đặt tên.
  const answer = [...answers.values()].find(found => found.url === url?.href);
  const name = item.filename?.split(/[/\\]/).pop() || answer?.fileName;
  // Chỉ dùng tên đã giải mã từ Content-Disposition hoặc tên của URL cuối.
  // URL trang trung gian có thể kết thúc bằng .pkg dù dữ liệu thật không phải gói.
  const candidates = [name, basename(url)].filter(Boolean);
  if (!url || !candidates.some(packageName)) return;
  if (await consumeAllowNext(url.href)) return;

  inFlight.add(id);
  const alarm = recovery + id;
  let paused = false;
  try {
    const page = webUrl(item.referrer);
    const prefs = await api.storage.local.get({ ...defaults, pairing: null });
    if (!prefs.pairing || !prefs.enabled || prefs.excluded.includes(url.hostname)
        || prefs.excluded.includes(page?.hostname)) return;

    // Đánh thức ứng dụng đã ghép đôi khi ứng dụng đang tắt. Không mang URL, cookie
    // hoặc chữ ký qua hệ điều hành, rồi thử lại cổng nội bộ sau khi ứng dụng mở.
    let target = await receiver() || await wake("psviethoa://install", receiver);

    // Không đụng vào lượt tải đã xong hoặc người dùng tự tạm dừng.
    const [current] = await api.downloads.search({ id });
    if (current?.state !== "in_progress" || current.paused) return;
    const finalUrl = current.finalUrl || current.url || url.href;
    const fileName = candidates.find(packageName) || name || basename(url);
    // Firefox có thể biến pause thành USER_CANCELED khi chưa giữ được phần đã tải.
    // Nếu chưa thể tiếp tục, cứ để trình duyệt tải trong lúc ứng dụng kiểm tra.
    const canPause = !api.runtime.getBrowserInfo || current.canResume;
    if (canPause) {
      await api.alarms.create(alarm, { when: Date.now() + 5500 });
      await api.downloads.pause(id);
      paused = true;
    }
    const offer = async () => {
      target ??= await receiver();
      if (!target) return null;
      // Gửi đúng URL cuối cùng mà trình duyệt đã nhận sau chuyển hướng. URL trang
      // gốc có thể bị giới hạn lượt hỏi, nên không được đưa lại cho app.
      return { target, result: await send(target, {
        url: finalUrl, fileName, size: item.totalBytes,
        page: item.referrer, storeId: item.cookieStoreId
      }, true) };
    };
    const accepted = await Promise.race([offer(), sleep(1200).then(() => null)]);
    if (!accepted?.result?.catchId) return;

    const [check] = await api.downloads.search({ id });
    if (!check || (paused ? !check.paused : check.paused || check.state !== "in_progress")) return;
    // Ghi dấu trước khi huỷ lượt tải. Nếu service worker bị dừng đúng lúc này,
    // alarm vẫn hỏi lại app và giữ được lựa chọn của người dùng.
    await rememberPending({ id, catchId: accepted.result.catchId, createdAt: Date.now() });
    await api.alarms.create(decisionAlarm + id, { periodInMinutes: 0.5 });
    await api.alarms.clear(alarm).catch(() => {});
    await api.downloads.cancel(id);
    paused = false;
    const decision = await catchDecision(accepted.target, accepted.result.catchId);
    await forgetPending(id);
    await api.alarms.clear(decisionAlarm + id).catch(() => {});
    if (decision !== "accepted") await downloadAgain(fileName, finalUrl);
    const [cancelled] = await api.downloads.search({ id });
    if (cancelled?.state === "interrupted") await api.downloads.erase({ id }).catch(() => {});
  } finally {
    if (!paused || await resume(id)) await api.alarms.clear(alarm).catch(() => {});
    inFlight.delete(id);
  }
}

function consider(item) {
  if (item) catchDownload(item).catch(() => {});
}

api.downloads.onCreated.addListener(consider);
api.downloads.onChanged.addListener(delta => {
  if (delta.filename || delta.finalUrl) {
    api.downloads.search({ id: delta.id }).then(([item]) => consider(item)).catch(() => {});
  }
});
// Chromium đã giải mã filename / filename* trong Content-Disposition ở bước này.
api.downloads.onDeterminingFilename?.addListener((item, suggest) => {
  suggest();
  consider(item);
});

if (api.webRequest && api.declarativeNetRequest) {
  const filter = { urls: ["http://*/*", "https://*/*"], types: ["main_frame", "sub_frame", "other"] };
  const local = /^http:\/\/127\.0\.0\.1:1970[0-3]\/caught$/;
  api.webRequest.onHeadersReceived.addListener(remember, filter, ["responseHeaders"]);
  api.webRequest.onBeforeRedirect.addListener(details => {
    if (local.test(details.redirectUrl)) caught(details, false).catch(() => {});
  }, filter);
  api.webRequest.onErrorOccurred.addListener(details => {
    if (details.error === "net::ERR_BLOCKED_BY_CLIENT" && details.type !== "other") caught(details, true).catch(() => {});
    // App vừa tắt ngay trước đó: cổng của nó không còn ai trả lời, thẻ đang hiện trang báo lỗi.
    else if (local.test(details.url) && details.error !== "net::ERR_ABORTED") tidy(details, true).catch(() => {});
  }, filter);
  api.tabs.onCreated.addListener(tab => {
    if (tab.openerTabId == null) return;
    freshTabs.set(tab.id, true);
    setTimeout(() => freshTabs.delete(tab.id), 15000);
  });
  // Thẻ đã hiện một trang thật thì không còn là thẻ mở ra chỉ để tải.
  api.tabs.onUpdated.addListener((id, change) => { if (webUrl(change.url)) freshTabs.delete(id); });
  api.storage.onChanged.addListener((changes, area) => {
    if (area === "local" && (changes.enabled || changes.excluded || changes.pairing)) receiver().catch(() => {});
  });
}

api.runtime.onInstalled.addListener(() => {
  api.contextMenus.removeAll().then(() => {
    api.contextMenus.create({ id: "send", title: text("menu"), contexts: ["link"], targetUrlPatterns: ["http://*/*", "https://*/*"] });
  });
  api.alarms.create(heartbeat, { periodInMinutes: 0.5 });
  receiver().catch(() => {});
  transientList("pendingCatches").then(records => records.forEach(item => {
    if (item?.url) recoverCaught(item.catchId).catch(() => {});
    else if (item?.id != null) recoverPending(item.id).catch(() => {});
  })).catch(() => {});
});
api.runtime.onStartup.addListener(async () => {
  await api.alarms.create(heartbeat, { periodInMinutes: 0.5 });
  receiver().catch(() => {});
  for (const pending of await transientList("pendingCatches")) {
    if (pending?.id != null) recoverPending(pending.id).catch(() => {});
  }
});
api.alarms.onAlarm.addListener(alarm => {
  if (alarm.name === heartbeat) receiver().catch(() => {});
  if (alarm.name.startsWith(caughtAlarm)) recoverCaught(alarm.name.slice(caughtAlarm.length)).catch(() => {});
  if (alarm.name.startsWith(recovery)) resume(Number(alarm.name.slice(recovery.length)));
  if (alarm.name.startsWith(decisionAlarm)) recoverPending(Number(alarm.name.slice(decisionAlarm.length))).catch(() => {});
});
api.contextMenus.onClicked.addListener((info, tab) => {
  if (info.menuItemId !== "send" || tab?.incognito) return;
  manual({ url: info.linkUrl, page: info.pageUrl, title: tab?.title, storeId: tab?.cookieStoreId })
    .catch(() => "failed").then(result => {
      const failed = result === "failed" || result === "denied";
      api.action.setBadgeText({ text: failed ? "!" : "" });
      api.action.setTitle({ title: text(failed ? result : "name") });
    });
});

api.runtime.onMessage.addListener((message, sender, respond) => {
  if (sender.url !== api.runtime.getURL("popup.html")) return;
  api.action.setBadgeText({ text: "" });
  api.action.setTitle({ title: text("name") });
  const action = message.action === "connect" ? pair() : message.action === "send" ? manual(message.item)
    : receiver().then(target => target ? "connected" : "offline");
  action.then(respond).catch(() => respond("failed"));
  return true;
});
