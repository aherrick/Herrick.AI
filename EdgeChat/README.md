# EdgeChat

The Edge extension Herrick.AI's `chatgpt` provider works through. Each prompt opens a background tab at chatgpt.com in your own Edge, attaches its images, sends its text and reads the answer off the page. Its chats stay in your ChatGPT history. Use it only where you may automate ChatGPT.

1. Sign in at chatgpt.com in Edge.
2. Give Herrick.AI this folder, `"chatgpt": { "model": "chatgpt", "extension": "C:\\code\\Herrick.AI\\EdgeChat" }`, and send a prompt. Herrick.AI writes a secret to `pair.js` here, which git ignores, and waits 90 seconds for the extension.
3. Meanwhile, in `edge://extensions`, turn on Developer mode, choose Load unpacked and pick this folder. Its badge shows ON once it's connected.

It connects to Herrick.AI on 127.0.0.1:51749 every 30 seconds, or at once when you click its icon. Edge needs no window open: Herrick.AI starts it minimized if it isn't running, and a chat with no window to open in gets a minimized one of its own, which stays so Edge keeps running. Reload the extension after `pair.js` or its code changes. A prompt that goes wrong leaves its tab open, so you can see why. `content.js` holds what it looks for on the page, which may need updating when chatgpt.com changes.
