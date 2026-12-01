// Universal persistent JSON-lines stdio worker for Shazam Chrome Extension sigx.wasm.
// Runs identically under bundled tools/deno.exe and node.exe with zero external packages.
const fs = require("node:fs");
const path = require("node:path");

const dir = __dirname;

let pendingResolve = null;
const onPostMessage = (msg) => {
  if (pendingResolve) {
    const r = pendingResolve;
    pendingResolve = null;
    r(msg);
  }
};
if (typeof globalThis.self === "object" && globalThis.self !== null) {
  globalThis.self.postMessage = onPostMessage;
} else {
  globalThis.self = { postMessage: onPostMessage };
}

const savedFetch = globalThis.fetch;
try { delete globalThis.fetch; } catch {}
const sigx = require(path.join(dir, "sigx.js"));
if (savedFetch) globalThis.fetch = savedFetch;

async function waitReady() {
  for (let i = 0; i < 400 && !sigx.calledRun; i++) {
    await new Promise((r) => setTimeout(r, 5));
  }
  if (!sigx.calledRun) throw new Error("sigx_init_timeout");
}

let queue = Promise.resolve();
let closed = false;

async function handleLine(line) {
  let req;
  try { req = JSON.parse(line); } catch { return; }
  const id = req.id;
  try {
    await waitReady();
    const raw = req.pcmFile ? fs.readFileSync(req.pcmFile) : Buffer.from(req.pcmBase64, "base64");
    const sampleCount = Math.floor(raw.byteLength / 4);
    if (sampleCount < 4096) {
      process.stdout.write(JSON.stringify({ id, ok: false, error: "short_pcm" }) + "\n");
      return;
    }
    const f32 = new Float32Array(raw.buffer, raw.byteOffset, sampleCount);
    const sr = req.sampleRate || 44100;
    const msg = await new Promise((res, rej) => {
      const timer = setTimeout(() => { pendingResolve = null; rej(new Error("sigx_timeout")); }, 8000);
      pendingResolve = (m) => { clearTimeout(timer); res(m); };
      const ptr = sigx._malloc(4 * sampleCount);
      try {
        sigx.HEAPF32.set(f32, ptr >>> 2);
        const p = sigx.ccall("extract_signature", null, ["number", "number", "number", "number"], [0, sr, ptr, sampleCount], { async: true });
        if (p && typeof p.then === "function") {
          p.then(() => sigx._free(ptr), (err) => { sigx._free(ptr); clearTimeout(timer); pendingResolve = null; rej(err); });
        } else {
          sigx._free(ptr);
        }
      } catch (e) {
        try { sigx._free(ptr); } catch {}
        clearTimeout(timer);
        pendingResolve = null;
        rej(e);
      }
    });
    const arr = msg.signatureArray;
    const sigB64 = Buffer.from(arr.buffer, arr.byteOffset, arr.byteLength).toString("base64");
    process.stdout.write(JSON.stringify({ id, ok: true, sig: sigB64, bytes: arr.byteLength }) + "\n");
  } catch (err) {
    process.stdout.write(JSON.stringify({ id, ok: false, error: String(err && err.message || err) }) + "\n");
  }
}

const keepAlive = setInterval(() => {
  if (closed) clearInterval(keepAlive);
}, 1000);

let buf = "";
process.stdin.setEncoding("utf8");
process.stdin.on("data", (chunk) => {
  buf += chunk;
  let nl;
  while ((nl = buf.indexOf("\n")) >= 0) {
    const line = buf.slice(0, nl).trim();
    buf = buf.slice(nl + 1);
    if (line.length > 0) {
      queue = queue.then(() => handleLine(line));
    }
  }
});
process.stdin.on("end", () => {
  if (buf.trim().length > 0) {
    const rem = buf.trim();
    buf = "";
    queue = queue.then(() => handleLine(rem));
  }
  closed = true;
  queue.finally(() => {
    clearInterval(keepAlive);
    process.exit(0);
  });
});
process.stdin.resume();
