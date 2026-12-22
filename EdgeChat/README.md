# EdgeChat

The Edge extension Herrick.AI's `chatgpt` provider works through. Each prompt opens a tab at chatgpt.com in an Edge window of its own, attaches its images, sends its text and reads the answer off the page. Its chats stay in your ChatGPT history. Use it only where you may automate ChatGPT.

1. Sign in at chatgpt.com in Edge.
2. Give Herrick.AI this folder, `"chatgpt": { "model": "chatgpt", "extension": "C:\\code\\Herrick.AI\\EdgeChat" }`, and send a prompt. Herrick.AI writes a secret to `pair.js` here, which git ignores, and waits 90 seconds for the extension.
3. Meanwhile, in `edge://extensions`, turn on Developer mode, choose Load unpacked and pick this folder. Its badge shows ON once it's connected.

It connects to Herrick.AI on 127.0.0.1:51749 every 30 seconds, or at once when you click its icon. Edge needs no window open: Herrick.AI opens one, minimized, when Edge isn't running or has none, as Edge can run in the background without running its extensions. The first prompt opens EdgeChat's window, which it keeps. Keep that window in view, not minimized or covered: ChatGPT waits while its tab isn't showing, so its images don't finish uploading and its reply doesn't come. Each prompt's tab replaces the last one's, except a tab whose prompt went wrong, which stays so you can see why. Reload the extension after `pair.js` or its code changes. `content.js` holds what it looks for on the page, which may need updating when chatgpt.com changes.
