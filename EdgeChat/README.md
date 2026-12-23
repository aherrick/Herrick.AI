# EdgeChat

The Edge extension Herrick.AI's `chatgpt` provider works through. Each prompt opens a tab at chatgpt.com in an Edge window of its own, chooses the model and effort your settings name, attaches its images, sends its text in a code block, so it arrives exactly as written, and reads the answer off the page. Its chats stay in your ChatGPT history. Use it only where you may automate ChatGPT.

1. Sign in at chatgpt.com in Edge.
2. Give Herrick.AI this folder, `"chatgpt": { "model": "chatgpt", "extension": "C:\\code\\Herrick.AI\\EdgeChat" }`, and send a prompt. Herrick.AI writes a secret to `pair.js` here, which git ignores, and waits 90 seconds for the extension.
3. Meanwhile, in `edge://extensions`, turn on Developer mode, choose Load unpacked and pick this folder. Its badge shows ON once it's connected.

It connects to Herrick.AI on 127.0.0.1:51749 every 30 seconds, or at once when you click its icon. Edge needs no window open: Herrick.AI opens one, minimized, when Edge isn't running or has none, as Edge can run in the background without running its extensions. The first prompt opens EdgeChat's own window, minimized too. Leave it minimized or covered if you like: it works without being seen. Each prompt's tab replaces the last one's, so the last one is there to look at when a prompt goes wrong. The model you chose for your own chats stays as it was, and so does a prompt you typed and haven't sent.

`content.js` holds what it looks for on the page, which may need updating when chatgpt.com changes. After changing the code, raise `version` in `manifest.json`, and the extension reloads itself within a minute.
