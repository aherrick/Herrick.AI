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
      // Herrick.AI names the chat its last answer came from, to continue it. With no Edge window open, the chat gets a
      // window of its own, minimized, which stays, since Edge can close with its last window.
      const url = "https://chatgpt.com/" + (chat ? "c/" + chat : "");
      const tab = await chrome.tabs.create({ url, active: false }).catch(async () =>
        (await chrome.windows.create({ url, focused: false, state: "minimized" })).tabs[0]);
      for (let i = 0; i < 80; i++) {
        await delay(250);
        if ((await chrome.tabs.get(tab.id)).status === "complete") break;
      }
      if (ws.readyState !== WebSocket.OPEN) return;
      const [injection] = await chrome.scripting.executeScript({ target: { tabId: tab.id }, func: askPage, args: [question, images, !!chat] });
      if (injection?.result?.error) throw Error(injection.result.error);
      // Stop a little before Herrick.AI does, so it hears why.
      const answer = await waitForReply({ tabId: tab.id }, question, ws, start, Math.max(60, timeoutSeconds - 10) * 1000);
      // The chat it's in, for the next prompt to continue.
      const current = await chrome.tabs.get(tab.id);
      ws.send(JSON.stringify({ id, answer, chat: new URL(current.url).pathname.match(/^\/c\/([^/]+)/)?.[1] }));
      if (!current.active) await chrome.tabs.remove(tab.id).catch(() => {});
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

async function waitForReply(target, question, ws, start, limit) {
  let last = '', since = 0, state = 'waiting', url = '', from = '', locked = false, verify = false, changedAt = 0;
  while (Date.now() - start < limit) {
    await delay(750);
    if (ws.readyState !== WebSocket.OPEN) throw Error('Herrick.AI disconnected');
    const tab = await chrome.tabs.get(target.tabId);
    const path = tab.url ? new URL(tab.url).pathname : "";
    const chat = path.match(/^\/c\/([^/]+)/)?.[1];
    if (url && !chat) {
      last = '';
      state = 'Waiting for the chat page';
      continue;
    }
    if (chat && url && chat !== url) {
      if (locked || verify) throw Error('Conversation switched after initialization. Tab left open.');
      // A new chat moves from its local id to its saved one, and stays the same chat. After any other move, the old
      // text is dropped, and the prompt has to be on the new page.
      last = '';
      if (!url.startsWith('local-')) {
        verify = true;
        changedAt = Date.now();
        from = url;
      }
    }
    if (chat) url = chat;
    if (verify) {
      const [check] = await chrome.scripting.executeScript({
        target, func: verifyPrompt, args: [question, url]
      });
      if (check?.result !== true) {
        if (Date.now() - changedAt > 12000)
          throw Error(`The chat moved from ${from} to ${url}, and the prompt isn't there: ${check?.result}. Tab left open.`);
        continue;
      }
      locked = true;
      verify = false;
    }
    let snapshot;
    try {
      const [r] = await chrome.scripting.executeScript({ target, func: readReply, args: [question] });
      snapshot = r?.result;
    } catch (e) { state = e.message; last = ''; continue; }
    if (snapshot?.error) throw Error(snapshot.error);
    state = snapshot?.state || 'no document';
    if (!snapshot?.text || snapshot.streaming) { last = ''; continue; }
    if (url && snapshot.complete && !/^(local|temp|pending|new|draft)/i.test(url)) locked = true;
    if (last !== snapshot.text) { last = snapshot.text; since = Date.now(); continue; }
    if (Date.now() - since >= (snapshot.complete ? 1500 : 8000)) {
      const current = await chrome.tabs.get(target.tabId);
      if (current.url !== tab.url) { last = ''; continue; }
      return last;
    }
  }
  throw Error('Reply not confirmed. ' + state + '. Tab left open.');
}

// Whether the tab shows chat id with the prompt as its only one: true, or why not. The page can format a prompt, as with
// lists or curly quotes, so only its letters are compared. Nothing of the page leaves the tab.
function verifyPrompt(question, id) {
  if (location.origin !== 'https://chatgpt.com' || location.pathname.split('/')[2] !== id) return 'another page';
  const root = document.querySelector('main,[role="main"]') || document.body;
  const letters = s => (s || '').replace(/[^\p{L}]+/gu, '').toLowerCase();
  const prompt = letters(question);
  const shown = e => e.getClientRects().length && !e.closest('nav,aside,header,button,form,textarea,[contenteditable="true"],[aria-hidden="true"],[hidden]');
  const users = [...root.querySelectorAll('[data-message-author-role="user"],[data-turn="user"],[data-role="user"],[data-author="user"]')].filter(shown);
  if (!users.length)
    return [...root.querySelectorAll('div,p,span,pre')].some(el =>
      el.childElementCount < 4 && letters(el.textContent) === prompt && shown(el) &&
      !el.closest('[data-message-author-role="assistant"],[data-turn="assistant"],.markdown')) ||
      `no prompt shown, ${document.querySelectorAll('[data-message-author-role],[data-turn]').length} turns marked, ` +
      `${document.querySelectorAll('[role="dialog"]').length} dialogs, ${innerWidth}x${innerHeight} ${document.visibilityState}`;
  const turns = users.filter(e => !users.some(other => other !== e && other.contains(e)));
  if (turns.length !== 1) return turns.length + ' prompts shown';
  // With images attached, the turn also holds them, so the prompt only has to be in it.
  const text = letters(turns[0].innerText);
  if (text.includes(prompt)) return true;
  let found = 0;
  while (text.includes(prompt.slice(0, found + 1))) found++;
  return `the prompt shown has the first ${found} of its ${prompt.length} letters`;
}
