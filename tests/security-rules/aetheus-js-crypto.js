// SPDX-License-Identifier: EUPL-1.2
// Test corpus for .aetheus/security-rules/opengrep/aetheus-js-crypto.yml (opengrep scan --test).
const crypto = require("crypto");
const jwt = require("jsonwebtoken");
const https = require("https");
const bcrypt = require("bcrypt");

function createSessionToken() {
  // ruleid: aetheus.javascript.math-random-secret
  return Math.random().toString(36).slice(2);
}

function pickColor() {
  // ok: aetheus.javascript.math-random-secret
  return Math.floor(Math.random() * 360);
}

function secureToken() {
  // ok: aetheus.javascript.math-random-secret
  return crypto.randomBytes(32).toString("hex");
}

// ruleid: aetheus.javascript.math-random-secret
const resetOtp =Math.floor(Math.random() * 1000000);

function transport() {
  // ruleid: aetheus.javascript.tls-verification-disabled
  const insecure = new https.Agent({ rejectUnauthorized: false });
  // ruleid: aetheus.javascript.tls-verification-disabled
  process.env.NODE_TLS_REJECT_UNAUTHORIZED = "0";
  // ok: aetheus.javascript.tls-verification-disabled
  const strict = new https.Agent({ rejectUnauthorized: true });
}

function hashes(input, password) {
  // ruleid: aetheus.javascript.weak-hash
  const md5 = crypto.createHash("md5").update(input).digest("hex");
  // ruleid: aetheus.javascript.weak-hash
  const sha1 = crypto.createHash("sha1").update(input).digest("hex");
  // ok: aetheus.javascript.weak-hash
  const sha256 = crypto.createHash("sha256").update(input).digest("hex");

  // ruleid: aetheus.javascript.weak-password-hash-cost
  const cheap = bcrypt.hashSync(password, 4);
  // ruleid: aetheus.javascript.weak-password-hash-cost
  const quick = crypto.pbkdf2Sync(password, "salt", 1000, 32, "sha256");
  // ok: aetheus.javascript.weak-password-hash-cost
  const costly = bcrypt.hashSync(password, 12);
  // ok: aetheus.javascript.weak-password-hash-cost
  const strong = crypto.pbkdf2Sync(password, "salt", 600000, 32, "sha256");
}

function ciphers(key, iv) {
  // ruleid: aetheus.javascript.weak-cipher
  const des = crypto.createCipheriv("des-ede3-cbc", key, iv);
  // ruleid: aetheus.javascript.weak-cipher
  const ecb = crypto.createCipheriv("aes-128-ecb", key, null);
  // ok: aetheus.javascript.weak-cipher
  const gcm = crypto.createCipheriv("aes-256-gcm", key, iv);

  // ruleid: aetheus.javascript.crypto-create-cipher
  const old = crypto.createCipher("aes192", "password");
}

function tokens(token, secretFromEnvironment) {
  // ruleid: aetheus.javascript.jwt-weak-verification
  jwt.verify(token, secretFromEnvironment, { ignoreExpiration: true });
  // ruleid: aetheus.javascript.jwt-weak-verification
  jwt.verify(token, secretFromEnvironment, { algorithms: ["none", "HS256"] });
  // ok: aetheus.javascript.jwt-weak-verification
  jwt.verify(token, secretFromEnvironment, { algorithms: ["HS256"] });

  // ruleid: aetheus.javascript.jwt-hard-coded-secret
  jwt.sign({ user: "admin" }, "super-secret-value");
  // ok: aetheus.javascript.jwt-hard-coded-secret
  jwt.sign({ user: "admin" }, secretFromEnvironment);
}

// ruleid: aetheus.javascript.postmessage-no-origin-check
window.addEventListener("message", (event) => {
  handle(event.data);
});

// ruleid: aetheus.javascript.postmessage-no-origin-check
window.addEventListener("message", function (event) {
  handle(event.data);
});

// ok: aetheus.javascript.postmessage-no-origin-check
window.addEventListener("message", (event) => {
  if (event.origin !== "https://app.example.org") {
    return;
  }
  handle(event.data);
});

// ok: aetheus.javascript.postmessage-no-origin-check
window.addEventListener("resize", () => {
  relayout();
});

// ruleid: aetheus.javascript.postmessage-no-origin-check
window.onmessage = event => handle(event.data);

// ruleid: aetheus.javascript.postmessage-no-origin-check
popupWindow.addEventListener("message", (event) => {
  handle(event.data);
});

// A WebRTC data channel (Atlas finding 2121): its messages come from the connected peer, never from
// another page, and Chrome leaves event.origin empty on them.
// ok: aetheus.javascript.postmessage-no-origin-check
channel.onmessage = event => this.receive(event.data);

// ok: aetheus.javascript.postmessage-no-origin-check
this.dataChannel.addEventListener("message", (event) => {
  receive(event.data);
});

// ok: aetheus.javascript.postmessage-no-origin-check
socket.onmessage = function (event) {
  receive(event.data);
};

// ok: aetheus.javascript.postmessage-no-origin-check
worker.addEventListener("message", (event) => {
  receive(event.data);
});

// ok: aetheus.javascript.postmessage-no-origin-check
messagePort.onmessage = (event) => {
  receive(event.data);
};

// The WebDriver BiDi socket of Atlas (R-21, scripts/firefox-bidi.mjs): single quotes, a bare parameter.
async function openBidi(port) {
  const socket = await connect(port);
  // ok: aetheus.javascript.postmessage-no-origin-check
  socket.addEventListener('message', event => {
    const message = JSON.parse(event.data);
    resolvePending(message);
  });
  return socket;
}

// ok: aetheus.javascript.postmessage-no-origin-check
this.ws.addEventListener("message", (event) => {
  receive(event.data);
});

// ok: aetheus.javascript.postmessage-no-origin-check
ws.onmessage = (event) => receive(event.data);

// ok: aetheus.javascript.postmessage-no-origin-check
messages.port1.onmessage = (event) => {
  receive(event.data);
};

// ok: aetheus.javascript.postmessage-no-origin-check
new EventSource("/events").addEventListener("message", (event) => {
  receive(event.data);
});

// A socket recognised by where it comes from, not by its name.
function openDevTools(url) {
  const devtools = new WebSocket(url);
  // ok: aetheus.javascript.postmessage-no-origin-check
  devtools.addEventListener("message", (event) => {
    receive(event.data);
  });
}

// ruleid: aetheus.javascript.postmessage-no-origin-check
window.addEventListener('message', event => {
  handle(event.data);
});

// ruleid: aetheus.javascript.postmessage-no-origin-check
addEventListener("message", (event) => {
  handle(event.data);
});

// A name that merely ends in "ws" is not a socket.
// ruleid: aetheus.javascript.postmessage-no-origin-check
views.addEventListener("message", (event) => {
  handle(event.data);
});

// `self` is the window of a page as much as the scope of a dedicated worker, and nothing in a file says for sure which one
// runs it: answering through self.postMessage is valid in both. A listener set on `self` is therefore always held to the
// check, the one of a real worker included (Atlas, wwwroot/js/pdf-worker.js: its exception belongs to that project).
// ruleid: aetheus.javascript.postmessage-no-origin-check
self.addEventListener("message", (event) => {
  document.body.innerHTML = event.data.html;
  self.postMessage({ type: "done" });
});

// ruleid: aetheus.javascript.postmessage-no-origin-check
self.onmessage = (event) => {
  eval(event.data);
  self.postMessage("ok");
};

// ruleid: aetheus.javascript.postmessage-no-origin-check
self.addEventListener("message", function (event) {
  const target = "https://app.example.org";
  self.postMessage(document.cookie, target);
  handle(event.data);
});

// ruleid: aetheus.javascript.postmessage-no-origin-check
self.onmessage = function (event) {
  window.location.href = event.data.url;
  self.postMessage({ type: "moved" });
};

// ruleid: aetheus.javascript.postmessage-no-origin-check
self.addEventListener("message", (event) => {
  handle(event.data);
  if (false) {
    self.postMessage("never sent");
  }
});

// ruleid: aetheus.javascript.postmessage-no-origin-check
self.addEventListener("message", (event) => {
  handle(event.data);
});

// ruleid: aetheus.javascript.postmessage-no-origin-check
self.addEventListener("message", (event) => {
  const { requestId, args } = event.data;
  self.postMessage({ type: "result", requestId, result: compute(...args) });
});

// ruleid: aetheus.javascript.postmessage-no-origin-check
window.addEventListener("message", (event) => {
  window.postMessage(compute(event.data));
});

// ok: aetheus.javascript.postmessage-no-origin-check
self.addEventListener("message", (event) => {
  if (event.origin !== self.location.origin) return;
  self.postMessage(compute(event.data));
});

function messages(frame, payload) {
  // ruleid: aetheus.javascript.postmessage-wildcard-target
  frame.contentWindow.postMessage(payload, "*");
  // ok: aetheus.javascript.postmessage-wildcard-target
  frame.contentWindow.postMessage(payload, "https://app.example.org");
}

function cookies(res, value) {
  // ruleid: aetheus.javascript.cookie-without-secure
  document.cookie = "theme=" + value + "; path=/";
  // ok: aetheus.javascript.cookie-without-secure
  document.cookie = "theme=" + value + "; path=/; Secure; SameSite=Lax";
  // ok: aetheus.javascript.cookie-without-secure
  document.cookie = "theme=; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/";

  // ruleid: aetheus.javascript.cookie-flags-disabled
  res.cookie("session", value, { httpOnly: false, secure: true });
  // ruleid: aetheus.javascript.cookie-flags-disabled
  res.cookie("session", value, { httpOnly: true, secure: false });
  // ok: aetheus.javascript.cookie-flags-disabled
  res.cookie("session", value, { httpOnly: true, secure: true });
}

function storage(value) {
  // ruleid: aetheus.javascript.web-storage-secret
  localStorage.setItem("access_token", value);
  // ok: aetheus.javascript.web-storage-secret
  localStorage.setItem("theme", value);
}

function sockets() {
  // ruleid: aetheus.javascript.cleartext-websocket
  const remote = new WebSocket("ws://events.example.org/stream");
  // ok: aetheus.javascript.cleartext-websocket
  const secure = new WebSocket("wss://events.example.org/stream");
  // ok: aetheus.javascript.cleartext-websocket
  const local = new WebSocket("ws://localhost:5000/stream");
}
