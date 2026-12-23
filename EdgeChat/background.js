let socket, answering = 0;
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));

async function sign(text) {
  const bytes = new TextEncoder();
  const secret = (await (await fetch("pair.js")).text()).split("'")[1];
  const key = await crypto.subtle.importKey("raw", bytes.encode(secret),
    { name: "HMAC", hash: "SHA-256" }, false, ["sign"]);
  return new Uint8Array(await crypto.subtle.sign("HMAC", key, bytes.encode(text))).toHex().toUpperCase();
}

// Herrick.AI listens here. Once each side has proved it knows the secret in pair.js, prompts come one at a time.
function connect() {
  if (socket?.readyState < 2) return;
  const ws = socket = new WebSocket("ws://127.0.0.1:51749/edge");
  let proof, heartbeat;
  const timeout = setTimeout(() => ws.close(), 9000);
  ws.onclose = () => {
    clearTimeout(timeout);
    clearInterval(heartbeat);
    if (socket === ws) chrome.action.setBadgeText({ text: "" });
  };
  ws.onmessage = async ({ data }) => {
    if (!proof) {
      const client = crypto.randomUUID();
      proof = await sign("server" + data + client);
      ws.send(client + "." + await sign("client" + data + client));
    } else if (!heartbeat) {
      if (data !== proof) return ws.close();
      clearTimeout(timeout);
      heartbeat = setInterval(() => ws.send("ping"), 20000);
      chrome.action.setBadgeText({ text: "ON" });
    } else {
      const prompt = JSON.parse(data);
      answering++;
      const answer = await answerTo(prompt).catch(e => ({ error: e.message }));
      answering--;
      ws.send(JSON.stringify({ id: prompt.id, ...answer }));
    }
  };
}

// Edge keeps running the code it first loaded, even once the files have changed and Edge has restarted. So the version
// that's running is noted as it's installed, and when manifest.json has another, the extension reloads itself.
const latest = async () => (await (await fetch("manifest.json")).json()).version;
self.addEventListener("install", event =>
  event.waitUntil(latest().then(running => chrome.storage.local.set({ running }))));

async function update() {
  const { running } = await chrome.storage.local.get("running");
  if (!answering && running !== await latest()) chrome.runtime.reload();
}

chrome.action.onClicked.addListener(connect);
chrome.runtime.onStartup.addListener(connect);
chrome.runtime.onInstalled.addListener(connect);
chrome.alarms.onAlarm.addListener(connect);
chrome.alarms.onAlarm.addListener(update);
chrome.alarms.create("reconnect", { periodInMinutes: 0.5 });
connect();

async function answerTo(prompt) {
  // It stops a little before Herrick.AI does, so Herrick.AI hears why.
  prompt.timeoutSeconds -= 10;
  const end = Date.now() + prompt.timeoutSeconds * 1000;
  // Herrick.AI names the chat its last answer came from, to continue it.
  const tab = await openTab("https://chatgpt.com/" + (prompt.chat ? "c/" + prompt.chat : ""));
  const before = await onPage(tab, "ask", prompt);
  for (let last; Date.now() < end; await delay(1000)) {
    const { text, chat } = await onPage(tab, "reply", before);
    if (text && text === last) return { answer: text, chat };
    last = text;
  }
  throw Error(`ChatGPT didn't finish in ${prompt.timeoutSeconds} seconds.`);
}

// Each prompt's tab takes the place of the last one's, in an Edge window of EdgeChat's own, which opens minimized. A
// prompt that Herrick.AI gave up on ends with its tab.
async function openTab(url) {
  const { tab: last } = await chrome.storage.local.get("tab");
  const own = last && await chrome.tabs.get(last).catch(() => null);
  const { id } = own ? await chrome.tabs.create({ windowId: own.windowId, url })
    : (await chrome.windows.create({ url, state: "minimized" })).tabs[0];
  await chrome.storage.local.set({ tab: id });
  if (own) await chrome.tabs.remove(last);
  for (let i = 0; i < 80; i++) {
    await delay(250);
    if ((await chrome.tabs.get(id)).status === "complete") break;
  }
  await chrome.scripting.executeScript({ target: { tabId: id }, world: "MAIN", func: saveNothing });
  return id;
}

// The page saves an unsent prompt and the chosen model for the next new chat, which may be the user's. In EdgeChat's tab
// it only seems to, so both stay as the user left them.
function saveNothing() {
  const put = IDBObjectStore.prototype.put;
  IDBObjectStore.prototype.put = function (value, key) {
    return key === "codex.browser.persistedAtomState" ? this.count() : put.apply(this, arguments);
  };
}

// Runs one of content.js's functions in the tab. An error there doesn't come back by itself.
async function onPage(tabId, name, ...args) {
  const target = { tabId };
  await chrome.scripting.executeScript({ target, files: ["content.js"] });
  const [{ result }] = await chrome.scripting.executeScript({
    target, args: [name, args], func: async (name, args) => {
      try { return { value: await self[name](...args) }; } catch (e) { return { error: e.message }; }
    }
  });
  if (result.error) throw Error(result.error);
  return result.value;
}
