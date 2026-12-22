// Runs only in the new tab. Keep page-specific selectors here.
async function askPage(question, images, continuing) {
  const wait = async (test, ms) => {
    const end = Date.now() + ms;
    while (Date.now() < end) {
      const value = test();
      if (value) return value;
      await new Promise(resolve => setTimeout(resolve, 400));
    }
  };
  try {
    const visible = el => el.getClientRects().length && getComputedStyle(el).visibility === "visible"
      && !el.closest('[hidden],[inert],[aria-hidden="true"],aside,nav,[role="dialog"]');
    const selector = 'textarea, [contenteditable]:not([contenteditable="false"]), [role="textbox"]';
    const candidates = () => [...document.querySelectorAll(selector)].filter(el =>
      visible(el) && !el.disabled && !el.readOnly && (el.isContentEditable || el.tagName === "TEXTAREA"));
    function locate() {
      const inputs = candidates();
      const known = inputs.filter(el => el.matches('#prompt-textarea, .ProseMirror, [data-lexical-editor], [data-testid*="composer" i], [data-testid*="prompt" i]') ||
        el.closest('[id*="composer" i], [data-testid*="composer" i], #prompt-textarea'));
      if (known.length === 1) return known[0];
      if (inputs.length === 1 && inputs[0].closest('main, [role="main"], form')) return inputs[0];
    }
    const editor = await wait(locate, 25000);
    if (!editor) throw Error("No unique prompt box. Visible editors: " + candidates().length +
      ", possible fields: " + document.querySelectorAll(selector).length +
      ", frames: " + document.querySelectorAll("iframe").length + ", tab: " + document.visibilityState);
    // A chat being continued shows its earlier turns first. A new chat has none.
    const turns = () => document.querySelectorAll('[data-message-author-role]').length;
    if (continuing) await wait(turns, 25000);
    const before = turns();
    if (before && !continuing || (editor.value || editor.innerText || "").trim())
      throw Error("Existing chat or draft detected. Left untouched.");

    if (images.length) {
      // ChatGPT's own upload input, the one that takes several images. It can come a moment after the editor.
      const fileInputs = () => [...document.querySelectorAll('input[type="file"]')];
      const input = await wait(() => fileInputs().find(i => i.multiple && /image|^$/.test(i.accept || "")) ||
        fileInputs().find(i => /image/.test(i.accept || "")), 15000);
      if (!input) {
        const found = fileInputs().map(i => (i.multiple ? "multiple " : "") + (i.accept || "any").slice(0, 40));
        const buttons = [...(editor.closest("form") || document).querySelectorAll("button")].filter(visible)
          .map(b => b.getAttribute("aria-label") || b.getAttribute("data-testid")).filter(Boolean).slice(0, 8);
        throw Error("No file upload input found. File inputs: " + (found.join(", ") || "none") +
          ". Buttons: " + (buttons.join(", ") || "none") + ". Nothing sent.");
      }
      // The images of a continued chat's earlier turns can still be loading, so they aren't counted.
      const loose = () => [...document.images].filter(i => !i.closest("[data-message-author-role],[data-turn]")).length;
      const shown = loose();
      const files = new DataTransfer();
      for (const { name, type, data } of images)
        files.items.add(new File([Uint8Array.from(atob(data), c => c.charCodeAt(0))], name, { type }));
      input.files = files.files;
      input.dispatchEvent(new Event("change", { bubbles: true }));
      // Each image shows in the composer once it's attached. A prompt without them would be answered without them, so
      // it isn't sent, and the error says what the page said about them, which shows only for a moment.
      let said = "";
      if (!await wait(() => {
        said = [...document.querySelectorAll('[role="alert"],[role="status"]')].map(e => e.innerText.trim())
          .filter(Boolean).join(" ").slice(0, 200) || said;
        return loose() - shown >= images.length;
      }, 60000))
        throw Error(`${loose() - shown} of the ${images.length} images showed in the composer` +
          (said && `, and the page said: ${said.replace(/\.$/, "")}`) + ". Nothing sent.");
    }

    const box = locate() || editor;
    box.focus();
    if (!document.execCommand("insertText", false, question)) {
      if (box.isContentEditable) box.textContent = question;
      else Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, "value").set.call(box, question);
      box.dispatchEvent(new InputEvent("input", { bubbles: true, inputType: "insertText", data: question }));
    }
    const normalize = text => text.replace(/\s+/g, " ").trim();
    const same = el => el && normalize(el.value || el.innerText || "") === normalize(question);
    let reason = "No matching editor";
    const send = await wait(() => {
      const live = locate();
      if (!live) { reason = "Editor disappeared or multiple editors found"; return; }
      if (!same(live)) { reason = "Prompt changed or cleared after insertion"; return; }
      const form = live.closest("form");
      const buttons = root => [...root.querySelectorAll('button, [role="button"]')].filter(visible);
      const label = b => [b.getAttribute("aria-label"), b.title, b.getAttribute("data-testid"),
        b.id, b.getAttribute("data-tooltip"), b.querySelector("svg title")?.textContent,
        b.innerText?.length <= 32 ? b.innerText : ""].filter(Boolean);
      const enabled = b => !b.disabled && b.getAttribute("aria-disabled") !== "true";
      const isSend = b => label(b).some(t => /^(send(?:[ _-](?:message|prompt|button|request|chat|query|now|your message))*|composer-submit-button|submit (?:message|prompt))(?:\s*[(\[].*)?$/i.test(t.trim()))
        && !label(b).some(t => /voice|microphone|stop|record|feedback/i.test(t));
      let local = [], matches = [];
      for (let root = live.parentElement; root; root = root.parentElement) {
        const list = buttons(root);
        if (list.length && list.length <= 12) local = list;
        matches = list.filter(isSend);
        if (matches.length || root === form || root.matches('main,body,[role="main"]')) break;
      }
      if (!matches.length && form) {
        matches = buttons(form).filter(b => b.matches('button[type="submit"]') &&
          !label(b).some(t => /voice|microphone|stop|record|feedback|upload|attach|search/i.test(t)));
      }
      if (matches.length === 1 && enabled(matches[0])) return matches[0];
      const hints = local.slice(-6).map(b => [b.getAttribute("aria-label"), b.getAttribute("data-testid"),
        b.getAttribute("type")].filter(Boolean).join("/").slice(0,55) || "unlabeled");
      reason = (matches.length > 1 ? "Multiple Send buttons" : matches.length ? "Send disabled" : "No Send match")
        + ". Nearby buttons: " + (hints.join(", ") || "none");
    }, images.length ? 180000 : 12000);
    if (!send) throw Error(reason + ". Nothing sent.");
    if (!same(locate()) || !send.isConnected || turns() !== before)
      throw Error("Page changed before click. Nothing sent.");
    send.click();
    return { sent: true };
  } catch (e) { return { error: e.message }; }
}

// Each check runs in the tab's current document, even after a navigation.
function readReply(question) {
  if (location.origin !== 'https://chatgpt.com') return { error: 'Unexpected tab origin' };
  const main = document.querySelector('main, [role="main"]') || document.body;
  if (!main) return { state: 'loading' };
  const visible = e => e.getClientRects().length > 0 && !e.closest('aside, nav, [hidden], [aria-hidden="true"], [role="dialog"], [contenteditable="true"]');
  const all = (sel,root=main) => [...root.querySelectorAll(sel)].filter(visible);
  const norm = s => s.replace(/\s+/g,' ').trim();
  const user = '[data-message-author-role="user"],[data-turn="user"],[data-author="user"],[data-role="user"]';
  const assistant = '[data-message-author-role="assistant"],[data-turn="assistant"],[data-author="assistant"],[data-role="assistant"],[data-testid="assistant-message"]';
  const roles = all(assistant);
  const blocks = all('.markdown, [class*="markdown-body"], [data-testid="message-content"], .prose').filter(e => !e.closest(user));
  const controls = all('button,[role="button"]');
  const names = b => ['aria-label','title','data-testid'].map(a=>b.getAttribute(a)||'');
  const copies = controls.filter(b => !b.closest(user+',pre,code') && names(b).some(s=>/^copy(?: (?:response|message|text|answer|to clipboard)|-turn-action-button)?$/i.test(s)));
  const stop = controls.some(b=>names(b).some(s=>/^stop(?: generating| streaming| response|-button)?$/i.test(s)));
  // What the page shows, for an error to say, and none of its text.
  const stats = 'assistant=' + roles.length + ', user=' + all(user).length + ', markdown=' + blocks.length +
    ', copy=' + copies.length + ', stop=' + stop + ', marked=' + document.querySelectorAll('[data-message-author-role],[data-turn]').length +
    ', dialogs=' + document.querySelectorAll('[role="dialog"]').length + ', view=' + innerWidth + 'x' + innerHeight + ' ' + document.visibilityState;
  const textOf = e => {
    const clone = e.cloneNode(true);
    clone.querySelectorAll('button,[role="button"],svg,script,style,textarea,nav,aside,.sr-only,[aria-hidden="true"],[hidden],form').forEach(n=>n.remove());
    // A code block's text is as the reply wrote it, which the Markdown around it isn't. It's read without its header,
    // in the fences it had.
    clone.querySelectorAll('pre').forEach(pre => pre.replaceWith('\n```\n' + (pre.querySelector('code') || pre).textContent + '\n```\n'));
    clone.querySelectorAll('br,p,li,div,h1,h2,h3,h4,tr').forEach(n=>n.append('\n'));
    return clone.textContent.replace(/\n{3,}/g,'\n\n').trim();
  };
  const last = roles.at(-1);
  const copy = copies.at(-1);
  // In a continued chat, the replies above this prompt aren't its answer.
  if (last && all(user).at(-1)?.compareDocumentPosition(last) & Node.DOCUMENT_POSITION_PRECEDING)
    return { text: '', complete: false, streaming: stop, state: stats + ', waiting for the reply' };
  let text = '', complete = false;
  // In the plain layout the controls mark the turn boundaries. Some builds
  // render both messages with generic div/span nodes and a separate toolbar.
  let method = 'none';
  if (!last && copies.length >= 2 && !stop) {
    const first = copies.at(-2);
    const range = document.createRange();
    range.setStartAfter(first);
    range.setEndBefore(copy);
    const skip = 'button,[role="button"],[role="toolbar"],svg,style,script,textarea,form,nav,aside,header,footer,.sr-only,[hidden],[aria-hidden="true"],[contenteditable="true"]';
    const fragment = range.cloneContents();
    fragment.querySelectorAll(skip).forEach(e => e.remove());
    fragment.querySelectorAll('br,div,p,pre,li,h1,h2,h3,tr,blockquote').forEach(e=>e.append('\n'));
    const clean = raw => raw.replace(/^\s*(?:ChatGPT said|Assistant):\s*/i,'').replace(/\n{3,}/g,'\n\n').trim();
    const candidate = clean(fragment.textContent);
    const prompt = norm(question);
    if (candidate && norm(candidate)!==prompt && !norm(candidate).startsWith(prompt+' ')) {
      text = candidate;
      method = 'between-copy-controls';
    }
    // Toolbars can be siblings rendered after both turns in DOM order.
    // Limit fallback text nodes to those physically between prompt and toolbar.
    if (!text) {
      const anchor = all('div,span,p,pre').find(e=>e.childElementCount<4 &&
        !e.closest(skip) && norm(e.textContent)===prompt);
      const bottom = copy.getBoundingClientRect().top;
      if (anchor && bottom > anchor.getBoundingClientRect().bottom) {
        const top = anchor.getBoundingClientRect().bottom;
        const walker = document.createTreeWalker(main,NodeFilter.SHOW_TEXT);
        const pieces = [];
        for (let node=walker.nextNode();node;node=walker.nextNode()) {
          if (!node.data.trim() || node.parentElement.closest(skip) || !visible(node.parentElement)) continue;
          const r = document.createRange();
          r.selectNodeContents(node);
          const rect = r.getBoundingClientRect();
          if (rect.height && rect.top >= top-1 && rect.bottom <= bottom+2)
            pieces.push({top:rect.top,bottom:rect.bottom,value:node.data});
        }
        text = clean(pieces.map((p,i)=> (i && p.top>=pieces[i-1].bottom-1?'\n':'')+p.value).join(''));
        if (text) method = 'visible-reply';
      }
    }
    complete = !!text;
  }
  if (last) {
    const parts = blocks.filter(b=>last.contains(b) && !blocks.some(o=>o!==b && last.contains(o) && o.contains(b)));
    text = parts.length ? parts.map(textOf).join('\n\n') : textOf(last);
    complete = !!copy && (last.contains(copy) || !!(last.compareDocumentPosition(copy) & 4));
  }
  // A completed reply has a row of actions underneath it. Walk up only
  // to the smallest container with reply text, never the whole conversation.
  if (!text && copy) {
    for (let n=copy.parentElement; n && n!==main && n!==document.body; n=n.parentElement) {
      if (n.querySelector(user+',textarea,[contenteditable="true"]') || n.closest(user)) break;
      if (n.getAttribute('role')==='toolbar') continue;
      const value = textOf(n);
      if (!value || norm(value)===norm(question)) continue;
      if (norm(value).startsWith(norm(question)+' ')) break;
      if (!n.querySelector('p,pre,li,.markdown,[dir="auto"],[data-testid="message-content"]') && n.querySelectorAll('button').length < 2) continue;

      text = value;
      complete = true;
      break;
    }
  }
  if (!text && blocks.length) {
    const b = blocks.at(-1);
    if (norm(b.innerText)!==norm(question) && (copy || all(user).length || location.pathname.includes('/c/'))) {
      text = b.innerText.trim();
      complete = !!copy && !!(b.compareDocumentPosition(copy) & 4);
    }
  }
  // Plain-text layout: take only visible reply paragraphs after the prompt
  // and before the first response action, never the entire page.
  let paragraphs = 0;
  if (!text && location.pathname.includes('/c/')) {
    const prompt = all('div,span,p,pre').filter(e => e.childElementCount < 4 &&
      !e.closest('button,form,header,'+assistant) && norm(e.innerText || '')===norm(question)).at(-1);
    if (prompt) {
      const follows = (a,b) => !!(a.compareDocumentPosition(b) & 4) && !a.contains(b);
      const action = controls.find(b => follows(prompt,b) && !b.closest('form,pre,code,'+user) &&
        names(b).some(s => /copy|read aloud|share response|feedback/i.test(s)));
      const parts = all('p,pre,li,h1,h2,h3,blockquote').filter(e => follows(prompt,e) &&
        !e.closest('button,form,footer,header,'+user) && (!action || follows(e,action)) &&
        !e.parentElement.closest('li,blockquote,pre') && norm(e.innerText || '')!==norm(question));
      paragraphs = parts.length;
      if (parts.length && action) {
        text = parts.map(e=>e.innerText.trim()).filter(Boolean).join('\n\n');
        complete = true;
      }
    }
  }
  return { text, complete, streaming: stop || (!complete && !!all('.result-streaming,[data-is-streaming="true"]').length), state: stats + ', paragraphs=' + paragraphs + ', mode=' + method + ', chars=' + text.length };
}
