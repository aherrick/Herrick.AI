importScripts("pair.js", "content.js");
let socket;
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));

async function sign(text) {
  const bytes = new TextEncoder();
  const key = await crypto.subtle.importKey("raw", bytes.encode(secret),
    { name: "HMAC", hash: "SHA-256" }, false, ["sign"]);
  const mac = await crypto.subtle.sign("HMAC", key, bytes.encode(text));
  return Array.from(new Uint8Array(mac), b => b.toString(16).padStart(2, "0")).join("").toUpperCase();
}

// Herrick.AI listens here. Once each side has proved it knows the secret in pair.js, prompts come one at a time.
function connect() {
  if (socket && socket.readyState < 2) return;
  const ws = socket = new WebSocket("ws://127.0.0.1:51749/edge");
  let proof, heartbeat, busy = false;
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
      return;
    }
    if (!heartbeat) {
      if (data !== proof) return ws.close();
      clearTimeout(timeout);
      heartbeat = setInterval(() => ws.send("ping"), 20000);
      chrome.action.setBadgeText({ text: "ON" });
      return;
    }
    const { id, question, images, timeoutSeconds, chat } = JSON.parse(data);
    if (busy) return ws.send(JSON.stringify({ id, error: "Busy" }));
    busy = true;
    try {
      const start = Date.now();
      // Herrick.AI names the chat its last answer came from, to continue it.
      const tab = await openTab("https://chatgpt.com/" + (chat ? "c/" + chat : ""));
      for (let i = 0; i < 80; i++) {
        await delay(250);
        if ((await chrome.tabs.get(tab.id)).status === "complete") break;
      }
      if (ws.readyState !== WebSocket.OPEN) return;
      const [injection] = await chrome.scripting.executeScript({ target: { tabId: tab.id }, func: askPage, args: [question, images, !!chat] });
      if (injection?.result?.error) throw Error(injection.result.error);
      // Stop a little before Herrick.AI does, so it hears why.
      const answer = await waitForReply({ tabId: tab.id }, ws, start, Math.max(60, timeoutSeconds - 10) * 1000, question);
      // The chat it's in, for the next prompt to continue.
      const current = await chrome.tabs.get(tab.id);
      ws.send(JSON.stringify({ id, answer, chat: new URL(current.url).pathname.match(/^\/c\/([^/]+)/)?.[1] }));
      // The next prompt's tab replaces this one. One that went wrong stays, to show why.
      await chrome.storage.session.set({ done: tab.id });
    } catch (e) {
      if (ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify({ id, error: e.message }));
    } finally { busy = false; }
  };
}

chrome.action.onClicked.addListener(connect);
chrome.runtime.onStartup.addListener(connect);
chrome.runtime.onInstalled.addListener(connect);
chrome.alarms.onAlarm.addListener(connect);
chrome.alarms.create("reconnect", { periodInMinutes: 0.5 });
connect();

// ChatGPT waits while its tab isn't showing: its images don't finish uploading and its reply doesn't come. So each
// prompt opens as the tab showing in EdgeChat's own window, which is made once and kept, and must stay in view.
async function openTab(url) {
  const { windowId, done } = await chrome.storage.session.get(["windowId", "done"]);
  const own = windowId && await chrome.windows.get(windowId).catch(() => null);
  if (!own) {
    const made = await chrome.windows.create({ url, focused: true });
    await chrome.storage.session.set({ windowId: made.id });
    return made.tabs[0];
  }
  if (own.state === "minimized") await chrome.windows.update(own.id, { state: "normal" });
  const tab = await chrome.tabs.create({ windowId: own.id, url, active: true });
  if (done) await chrome.tabs.remove(done).catch(() => {});
  return tab;
}

async function waitForReply(target, ws, start, limit, question) {
  // While its images upload, the prompt can show where the reply goes, so text that has the prompt's opening isn't the
  // reply. It's compared in words alone, as the chat shows the prompt with its Markdown escaped. A short prompt is left
  // out, as a reply could start the same way.
  const words = text => text.replace(/[^\p{L}\p{N}]+/gu, ' ').trim();
  const opening = words(question).slice(0, 60);
  let last = '', since = 0, state = 'waiting', url = '';
  while (Date.now() - start < limit) {
    await delay(750);
    if (ws.readyState !== WebSocket.OPEN) throw Error('Herrick.AI disconnected');
    const tab = await chrome.tabs.get(target.tabId);
    const chat = (tab.url ? new URL(tab.url).pathname : "").match(/^\/c\/([^/]+)/)?.[1];
    if (url && !chat) {
      last = '';
      state = 'Waiting for the chat page';
      continue;
    }
    // A new chat moves from its local id to its saved one, and stays the same chat. No other move is expected.
    if (chat && url && chat !== url) {
      if (!url.startsWith('local-')) throw Error(`The chat moved from ${url} to ${chat}. Tab left open.`);
      last = '';
    }
    if (chat) url = chat;
    let snapshot;
    try {
      const [r] = await chrome.scripting.executeScript({ target, func: readReply });
      snapshot = r?.result;
    } catch (e) { state = e.message; last = ''; continue; }
    if (snapshot?.error) throw Error(snapshot.error);
    state = snapshot?.state || 'no document';
    const prompt = opening.length >= 40 && words(snapshot?.text || '').includes(opening);
    if (prompt) state += ', and the prompt shows where the reply goes';
    if (!snapshot?.text || snapshot.streaming || prompt) { last = ''; continue; }
    if (last !== snapshot.text) { last = snapshot.text; since = Date.now(); continue; }
    if (Date.now() - since >= (snapshot.complete ? 1500 : 8000)) {
      const current = await chrome.tabs.get(target.tabId);
      if (current.url !== tab.url) { last = ''; continue; }
      return last;
    }
  }
  throw Error('Reply not confirmed. ' + state + (state.includes(' hidden')
    ? ". ChatGPT waits while its tab is out of view, so keep EdgeChat's window in view" : '') + '. Tab left open.');
}
