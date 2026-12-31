"use strict";

const api = globalThis.browser || chrome;
const extensionVersion = "__PSVIETHOA_EXTENSION_VERSION__";
const text = key => api.i18n.getMessage(key);
const defaults = { enabled: true, excluded: [], signedIn: [] };

function webUrl(value) {
  try {
    const url = new URL(value);
    if (/^https?:$/.test(url.protocol) && !url.username && !url.password && url.href.length <= 16384) {
      url.hash = "";
      return url;
    }
  } catch {}
  return null;
}

function packageName(name) {
  return typeof name === "string" && /\.f?pkg$/i.test(name);
}

// Địa chỉ của chính một tệp, không phải trang tải: kho tệp phát địa chỉ có chữ ký hoặc một mã rất dài. Đuôi .pkg thường chỉ nằm trong câu trả lời của máy chủ.
function fileAddress(url) {
  return packageName(basename(url)) || basename(url).length >= 40
    || /[?&](sig|sign|signature|token|key|hash|expires?|exp?|x-amz-[a-z-]+|download)=/i.test(url.search);
}

function basename(url) {
  if (!url) return "";
  try { return decodeURIComponent(url.pathname.split("/").pop()); } catch { return ""; }
}

function siteAccess(url) {
  return { permissions: ["cookies"], origins: [url.protocol + "//" + url.hostname + "/*"] };
}
