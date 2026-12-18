import { readFileSync } from "node:fs";
import vm from "node:vm";

const source = readFileSync(new URL("../extension/background.js", import.meta.url), "utf8");
const sent = [];
let frames = [];
let pageListener;
let socket;

const video = (currentTime, duration, paused) => ({ currentTime, duration, paused });
const frame = (...videos) => ({ querySelectorAll: selector => (selector === "video" ? videos : []) });
const noop = () => {};

const context = vm.createContext({
  console,
  URL,
  navigator: { userAgentData: { brands: [{ brand: "Test Browser" }] } },
  WebSocket: class {
    static OPEN = 1;
    readyState = 1;
    constructor() {
      socket = this;
    }
    send(text) {
      sent.push(JSON.parse(text));
    }
  },
  chrome: {
    runtime: { getManifest: () => ({ version: "9.9.9" }), onMessage: { addListener: listener => (pageListener = listener) }, reload: noop },
    tabs: { onRemoved: { addListener: noop }, query: async () => [] },
    alarms: { onAlarm: { addListener: noop }, create: noop },
    action: { setBadgeText: noop, setBadgeBackgroundColor: noop, setTitle: noop },
    scripting: {
      unregisterContentScripts: async () => {},
      registerContentScripts: async () => {},
      executeScript: async ({ target, func }) => {
        if (!target.allFrames) throw new Error("expected all frames");
        if (frames === "denied") throw new Error("Cannot access contents of the page.");
        return frames.map(document => {
          context.document = document;
          return { result: vm.runInContext(`(${func})()`, context) };
        });
      }
    }
  }
});

vm.runInContext(source, context);
socket.onopen();
await socket.onmessage({ data: JSON.stringify({ type: "hosts", hosts: ["serienstream.to", "www.netflix.com"] }) });

async function report(url, framesInTab) {
  frames = framesInTab;
  sent.length = 0;
  pageListener({ type: "page", url, title: "Page", video: null }, { tab: { id: 4, active: true } });
  for (let attempt = 0; attempt < 50 && sent.length === 0; attempt++) await new Promise(resolve => setTimeout(resolve, 5));
  return sent[0];
}

let failures = 0;
function check(condition, name) {
  if (!condition) failures++;
  console.log(`${condition ? "ok  " : "FAIL"} ${name}`);
}
const same = (actual, expected) => JSON.stringify(actual) === JSON.stringify(expected);

const episode = "http://serienstream.to/serie/shadowhunters-the-mortal-instruments/staffel-2/episode-1";
const iframe = await report(episode, [frame(), frame(video(5, 30, false)), frame(video(600, 2520, true))]);
check(same(iframe?.video, { position: 600, duration: 2520, paused: true }), `the episode in a child frame beats a short ad: ${JSON.stringify(iframe?.video)}`);
check(iframe?.tab === 4 && iframe?.active === true && iframe?.url === episode, "the page keeps its tab and address");

const netflix = await report("https://www.netflix.com/watch/1", [frame(video(10, 3000, false))]);
check(same(netflix?.video, { position: 10, duration: 3000, paused: false }), "a video in the page itself still counts");

const live = await report(episode, [frame(video(1, 20, false), video(7, Infinity, false))]);
check(same(live?.video, { position: 7, duration: null, paused: false }), "a live stream counts as the longest");

const empty = await report(episode, [frame(video(0, NaN, true))]);
check(empty !== undefined && empty.video === null, "a video that hasn't loaded is no video");

const denied = await report(episode, "denied");
check(denied !== undefined && denied.video === null, "a page the extension can't read still reports, without a video");

const elsewhere = await report("https://example.com/", [frame(video(1, 100, false))]);
check(elsewhere === undefined, "pages on hosts no plugin reads are not sent");

console.log(failures === 0 ? "All extension checks passed." : `${failures} extension check(s) failed.`);
process.exit(failures === 0 ? 0 : 1);
