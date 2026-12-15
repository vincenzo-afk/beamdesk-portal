import puppeteer from "puppeteer-core";
import { spawn, execFileSync } from "node:child_process";
import path from "node:path";

// Real-desktop acceptance run: portal + Windows host app + headless Chrome operator.
// Usage: node e2e.mjs <path-to-BeamDesk.HostAgent.exe>   (portal must already run locally)
// It moves the real mouse pointer of this PC to the centre of the primary display.
const PORTAL = process.env.BEAMDESK_E2E_PORTAL || "http://127.0.0.1:4173/";
const BROWSER = process.env.BEAMDESK_E2E_BROWSER || "C:/Program Files/Google/Chrome/Application/chrome.exe";
const HOST_EXE = process.argv[2];
const HERE = path.dirname((await import("node:url")).fileURLToPath(import.meta.url));
const ui = (...args) => execFileSync("powershell", ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", path.join(HERE, "host-ui.ps1"), ...args], { encoding: "utf8" }).trim();
// The approval panels collapse as soon as they are clicked, which can make UI Automation
// report the element as missing after a successful invoke; the page state is then checked instead.
const click = (name) => {
  // Retry until the host status changes, so a slow machine cannot turn a missed click into a false result.
  const before = ui("status");
  for (let attempt = 1; attempt <= 3; attempt++) {
    try { ui("click", name); return; }
    catch (error) {
      // The click may have landed (the panel collapses under UI Automation); give a slow host time to update.
      for (let i = 0; i < 10; i++) { if (ui("status") !== before) return; execFileSync("powershell", ["-NoProfile", "-Command", "Start-Sleep -Seconds 1"]); }
      console.log(`  (retrying click "${name}", attempt ${attempt})`);
    }
  }
  throw new Error(`could not click "${name}" in the host window`);
};
const step = (msg) => console.log(`[${new Date().toISOString().slice(11, 19)}] ${msg}`);
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

const host = spawn(HOST_EXE, [], { env: { ...process.env, BEAMDESK_PORTAL_URL: PORTAL }, stdio: "ignore" });
const browser = await puppeteer.launch({ executablePath: BROWSER, headless: true, args: ["--autoplay-policy=no-user-gesture-required"] });
let failed = false;
try {
  const page = await browser.newPage();
  page.on("console", (m) => { if (m.type() === "warning" || m.type() === "error") console.log("  browser:", m.text()); });
  await page.setViewport({ width: 1400, height: 1000 });
  const relayOnly = process.env.BEAMDESK_E2E_RELAY_ONLY === "1";
  if (relayOnly) await page.evaluateOnNewDocument(() => {
    const Native = window.RTCPeerConnection;
    window.RTCPeerConnection = function (config = {}) { return new Native({ ...config, iceTransportPolicy: "relay" }); };
    window.RTCPeerConnection.prototype = Native.prototype;
  });
  // Keep a handle on the operator peer so the test can read its live ICE statistics.
  await page.evaluateOnNewDocument(() => {
    const Base = window.RTCPeerConnection;
    window.RTCPeerConnection = function (...args) { const pc = new Base(...args); window.__beamdeskPeer = pc; return pc; };
    window.RTCPeerConnection.prototype = Base.prototype;
  });
  await page.goto(PORTAL);
  await page.click("#create");
  await page.waitForSelector(".code-box strong");
  const code = await page.$eval(".code-box strong", (e) => e.textContent.trim());
  step(`operator created code ${code}`);

  ui("join", code);
  await page.waitForSelector("#request-view", { timeout: 60000 });
  step(`host joined: ${ui("status")}`);

  await page.click("#request-view");
  click("Approve screen view");
  step("host approved screen view on its selected display");

  await page.waitForFunction(() => { const v = document.querySelector("#remote-view"); return v && v.videoWidth > 0 && v.currentTime > 0.5; }, { timeout: 90000 });
  const video = await page.$eval("#remote-view", (v) => ({ w: v.videoWidth, h: v.videoHeight, t: v.currentTime.toFixed(1) }));
  const stats = await page.evaluate(async () => {
    const v = document.querySelector("#remote-view");
    const c = document.createElement("canvas"); c.width = 64; c.height = 36;
    const g = c.getContext("2d"); g.drawImage(v, 0, 0, 64, 36);
    const d = g.getImageData(0, 0, 64, 36).data; let sum = 0, nonBlack = 0;
    for (let i = 0; i < d.length; i += 4) { const l = d[i] + d[i + 1] + d[i + 2]; sum += l; if (l > 30) nonBlack++; }
    return { nonBlackPixels: nonBlack, total: d.length / 4 };
  });
  step(`operator receives live video ${video.w}x${video.h}, playing ${video.t}s, ${stats.nonBlackPixels}/${stats.total} sampled pixels non-black`);
  if (stats.nonBlackPixels === 0) throw new Error("video is all black");
  const path = await page.evaluate(async () => {
    const report = await window.__beamdeskPeer.getStats();
    const all = [...report.values()];
    const transport = all.find((s) => s.type === "transport" && s.selectedCandidatePairId);
    const pair = transport ? report.get(transport.selectedCandidatePairId) : all.find((s) => s.type === "candidate-pair" && s.nominated && s.state === "succeeded");
    return { local: report.get(pair.localCandidateId)?.candidateType, remote: report.get(pair.remoteCandidateId)?.candidateType, bytes: pair.bytesReceived };
  });
  step(`selected ICE path: operator ${path.local} <-> host ${path.remote}, ${path.bytes} bytes received`);
  if (relayOnly && path.local !== "relay") throw new Error("relay-only run did not use a TURN relay candidate");

  // Soak: the stream must keep delivering video, not merely connect.
  const soakSeconds = Number(process.env.BEAMDESK_E2E_SOAK_SECONDS || 0);
  let lastBytes = path.bytes;
  for (let elapsed = 10; elapsed <= soakSeconds; elapsed += 10) {
    await sleep(10000);
    const now = await page.evaluate(async () => {
      const pc = window.__beamdeskPeer; const report = await pc.getStats();
      const inbound = [...report.values()].find((s) => s.type === "inbound-rtp" && s.kind === "video");
      return { state: pc.connectionState, bytes: inbound?.bytesReceived ?? 0, frames: inbound?.framesDecoded ?? 0 };
    });
    step(`soak ${elapsed}s: ${now.state}, ${now.bytes - lastBytes} new bytes, ${now.frames} frames decoded`);
    if (now.state !== "connected" || now.bytes <= lastBytes) throw new Error(`stream stopped during soak at ${elapsed}s`);
    lastBytes = now.bytes;
  }

  await page.waitForSelector("#request-control");
  await page.click("#request-control");
  click("Approve remote control");
  await page.waitForFunction(() => document.querySelector(".viewer-surface.control-enabled"), { timeout: 60000 });
  step(`host approved control: ${ui("status")}`);

  const box = await (await page.$("#remote-view")).boundingBox();
  // The video is letterboxed inside its element only if aspect differs; we target the element centre, which maps to 0.5,0.5.
  await page.mouse.move(box.x + box.width * 0.25, box.y + box.height * 0.25);
  await page.mouse.move(box.x + box.width * 0.5, box.y + box.height * 0.5, { steps: 3 });
  await sleep(1500);
  const cursor = ui("cursor");
  step(`host cursor after operator moved to the centre of the view: ${cursor}`);
  const [cx, cy] = cursor.split(",").map(Number);
  const ex = video.w / 2, ey = video.h / 2; // stream is the physical-pixel display
  step(`expected near ${ex},${ey}`);
  if (Math.abs(cx - ex) > 8 || Math.abs(cy - ey) > 8) throw new Error("remote pointer did not land on the shared display centre");

  click("Pause remote control");
  await page.waitForFunction(() => !document.querySelector(".viewer-surface.control-enabled"), { timeout: 60000 });
  await page.mouse.move(box.x + 5, box.y + 5, { steps: 3 });
  await sleep(1500);
  const after = ui("cursor");
  step(`after host paused control the operator moved again; host cursor: ${after}`);
  if (after !== cursor) throw new Error("input still applied after pause");

  click("End session");
  await sleep(1500);
  step(`host ended session: ${ui("status")}`);
  const operatorState = await page.evaluate(() => document.body.innerText.includes("ENDED") || !document.querySelector("#remote-view"));
  step(`operator view closed: ${operatorState}`);
} catch (error) {
  failed = true;
  console.error("E2E FAILED:", error.message);
  try { console.error("host status:", ui("status")); } catch {}
} finally {
  await browser.close();
  host.kill();
}
process.exit(failed ? 1 : 0);
