// What EdgeChat does in ChatGPT's page. All it looks for there is in this file, which may need updating when the page
// changes. It's put in the tab again for each call, so it holds only functions.

// Sends a prompt, and returns the key of the turn before it.
async function ask({ question, images, chat, model, effort, timeoutSeconds }) {
  await waitFor("a prompt box that's ready, as it does once you're signed in", modelButton);
  if (chat) await waitFor("the chat to continue", lastTurn);
  const before = lastTurn()?.dataset.turnKey;
  if (model || effort) await choose(model, effort);
  if (images.length) await attach(images, timeoutSeconds);
  write(question);
  // Nothing else is ever sent, such as what the user had left in the box.
  const plain = text => text.replace(/\s/g, "");
  (await waitFor("the prompt ready to send", () => plain(promptBox().innerText).endsWith(plain(question)) &&
    composer().querySelector('button[type="submit"]:enabled'))).click();
  await waitFor("the prompt in the chat", () => newTurn(before), timeoutSeconds);
  return before;
}

// The reply to the prompt sent after that turn, with its chat, once the page has marked it finished.
function reply(before) {
  const turn = newTurn(before);
  if (!turn?.querySelector('[data-talvt-turn-state="complete"]')) return {};
  const final = turn.querySelector("[data-final-response]");
  if (!final) check(turn);
  return { text: final && textOf(final), chat: location.pathname.match(/^\/c\/(?!local-)([^/]+)/)?.[1] };
}

function composer() { return document.querySelector("main form"); }

function promptBox() { return composer()?.querySelector('[contenteditable="true"]'); }

// The page loses a prompt that's sent before its models have loaded.
function modelButton() { return composer()?.querySelector('[data-selected-reasoning-effort]:not([aria-busy="true"])'); }

function lastTurn() { return [...document.querySelectorAll("[data-turn-key]")].at(-1); }

function newTurn(before) {
  const turn = lastTurn();
  return turn?.dataset.turnKey === before ? null : turn;
}

function pause() { return new Promise(resolve => setTimeout(resolve, 250)); }

// Waits for what the page should show next.
async function waitFor(what, find, seconds = 30) {
  for (const end = Date.now() + seconds * 1000; Date.now() < end; await pause()) {
    const found = find();
    if (found) return found;
  }
  throw Error(`ChatGPT's page didn't show ${what}.`);
}

// Stops if the page has an alert there, as it does on an image it can't use, and in the turn of a reply that failed.
function check(element) {
  const alert = element?.querySelector('[role="alert"]');
  if (!alert) return;
  throw Error("ChatGPT says: " + [alert.ariaLabel, alert.innerText.split("\n")[0]].filter(Boolean).join(": "));
}

// Attaches the images and waits until they're uploaded. Until then, an image's preview is a blob.
async function attach(images, seconds) {
  const input = await waitFor("an upload for images",
    () => composer().querySelector('input[type="file"][multiple][accept="image/*"]'));
  const files = new DataTransfer();
  for (const { name, type, data } of images) files.items.add(new File([Uint8Array.fromBase64(data)], name, { type }));
  input.files = files.files;
  input.dispatchEvent(new Event("change", { bubbles: true }));
  await waitFor(`all ${images.length} images uploaded`, () => {
    const attached = composer().querySelector("[data-composer-attachments]");
    check(attached);
    return attached?.querySelectorAll('img:not([src^="blob:"])').length >= images.length;
  }, seconds);
}

// Puts the prompt in place of what's in the box, such as one the user hasn't sent. It goes in a code block, as anywhere
// else the page sends its Markdown escaped, with \* for *. A paste of 10,000 characters would become a file, so a long
// prompt goes in parts, each below that even if it's all emoji, which count twice.
function write(text) {
  const [first, ...rest] = text.match(/[^]{1,4500}/gu);
  const code = first.replace(/&/g, "&amp;").replace(/</g, "&lt;");
  promptBox().focus();
  document.execCommand("selectAll");
  paste(first, `<p>Answer this prompt:</p><pre><code class="language-text">${code}</code></pre>`);
  rest.forEach(part => paste(part));
}

function paste(text, html) {
  const clipboardData = new DataTransfer();
  clipboardData.setData("text/plain", text);
  if (html) clipboardData.setData("text/html", html);
  promptBox().dispatchEvent(new ClipboardEvent("paste", { clipboardData, bubbles: true, cancelable: true }));
}

function press(element, key) {
  element.dispatchEvent(new KeyboardEvent("keydown", { key, bubbles: true, cancelable: true }));
}

function models() { return [...document.querySelectorAll('[role="menuitemradio"]')]; }

function modelName(item) { return item.querySelector("span").textContent; }

function slider() { return document.querySelector('[role="menu"] [role="slider"]'); }

// Chooses the model in the composer's menu, or keeps the one that's chosen, and then the effort.
async function choose(model, effort) {
  await waitFor("its models", () => {
    if (modelButton()?.ariaExpanded === "false")
      modelButton().dispatchEvent(new PointerEvent("pointerdown", { bubbles: true, cancelable: true, button: 0 }));
    return models().length;
  });
  // "gpt-6.3-astra" is the page's GPT-6.3 Astra.
  const key = name => name.toLowerCase().replace(/[^a-z0-9]/g, "");
  const find = () => models().find(item => model ? key(modelName(item)) === key(model) : item.ariaChecked === "true");
  if (!find()) {
    document.querySelector('[role="menu"] [aria-haspopup="menu"]').click();
    await waitFor("its older models", () => document.querySelectorAll('[role="menu"]').length > 1);
  }
  const item = find();
  if (!item) throw Error(`ChatGPT has no model "${model}". It has ${models().map(modelName).join(", ")}.`);
  item.click();
  await pause();
  const there = () => !effort || modelButton().dataset.selectedReasoningEffort === effort;
  // The slider goes one step for each key, up to its end and then down to the other.
  for (const arrow of ["ArrowRight", "ArrowLeft"])
    for (let last; !there() && last !== slider().ariaValueNow; await pause()) {
      last = slider().ariaValueNow;
      press(slider().closest("[data-reasoning-slider]"), arrow);
    }
  if (!there()) throw Error(`ChatGPT has no effort "${effort}" for ${modelName(item)}.`);
  document.querySelectorAll('[role="menu"]').forEach(menu => press(menu, "Escape"));
  await waitFor("its model menu closed", () => !models().length);
}

// The reply's text. A code block's is as the reply wrote it, which the Markdown around it isn't: there, a quote inside a
// JSON string has lost its backslash. A link's address isn't in the text, so it's added.
function textOf(reply) {
  const copy = reply.cloneNode(true);
  const each = (selector, change) => copy.querySelectorAll(selector).forEach(change);
  each('[data-conversation-role],[data-markdown-copy="exclude"],[aria-hidden="true"]', e => e.remove());
  each("ul,ol", e => e.before("\n"));
  each('br,p,li,h1,h2,h3,h4,h5,h6,tr,[data-math-display="true"]', e => e.after("\n"));
  each("th,td", e => e.append("\t"));
  each("[data-math-source]", e => e.replaceWith(e.dataset.mathSource));
  each("[data-code-block]", e => e.replaceWith("\n```\n" + e.querySelector("code").textContent + "\n```\n"));
  each('a[href^="http"]', e => e.textContent.includes("://") || e.replaceWith(`[${e.textContent}](${e.href})`));
  return copy.textContent.replace(/\n{3,}/g, "\n\n").trim();
}
