// WinIsland Downloads: reports download progress to the WinIsland app running
// on this PC (http://127.0.0.1:47613). Nothing leaves the computer.

const ENDPOINT = "http://127.0.0.1:47613";
const HEADERS = { "Content-Type": "application/json", "X-WinIsland": "1" };
let timer = null;

const baseName = (p) => (p || "").split(/[\\/]/).pop() || "Download";

async function post(path, body) {
  try {
    await fetch(ENDPOINT + path, { method: "POST", headers: HEADERS, body: JSON.stringify(body) });
  } catch {
    // WinIsland isn't running: nothing to do.
  }
}

async function push() {
  const items = await chrome.downloads.search({ state: "in_progress" });
  await post("/downloads", {
    items: items.map((d) => ({
      id: String(d.id),
      name: baseName(d.filename) || baseName(d.finalUrl || d.url),
      received: d.bytesReceived || 0,
      total: d.totalBytes > 0 ? d.totalBytes : (d.fileSize > 0 ? d.fileSize : -1),
      paused: !!d.paused,
    })),
  });
  if (items.length === 0) stop();
}

function start() {
  if (timer !== null) return;
  timer = setInterval(push, 1000);
  push();
}

function stop() {
  if (timer === null) return;
  clearInterval(timer);
  timer = null;
}

chrome.downloads.onCreated.addListener(start);

chrome.downloads.onChanged.addListener(async (delta) => {
  if (delta.state && delta.state.current === "complete") {
    const [d] = await chrome.downloads.search({ id: delta.id });
    if (d) await post("/downloads/done", { name: baseName(d.filename) });
  }
  start();
});

chrome.runtime.onStartup.addListener(start);
chrome.runtime.onInstalled.addListener(start);
