// Chooses which Claude account this window uses. Claude Code keeps an account in a folder, and CLAUDE_CONFIG_DIR says which.
// Its extension runs in this same process and reads that variable whenever it starts a session or looks one up. So setting
// it here is enough, and nothing reloads. A session that's open already keeps the account its process started with, so that
// process is ended, and the session's next message starts another.
const vscode = require("vscode");
const fs = require("fs");
const os = require("os");
const path = require("path");

let context, status;

const list = folder => fs.existsSync(folder) ? fs.readdirSync(folder).map(name => path.join(folder, name)) : [];

// Each account's folder by its name, found as Herrick.AI.Desktop's ClaudeAccount does.
function accounts() {
  const home = os.homedir();
  const folders = [...list(home).filter(folder => path.basename(folder).startsWith(".claude-")),
    ...list(path.join(home, ".claude-accounts"))].filter(folder => fs.existsSync(path.join(folder, ".claude.json")));
  return Object.fromEntries([...folders.map(folder => [path.basename(folder).replace(/^\./, ""), folder]),
    ["default", path.join(home, ".claude")]]);
}

// Whether you're signed in to an account. The usual one's .claude.json is in the user folder, not in .claude.
function isSignedIn(account) {
  const folder = account === "default" ? os.homedir() : accounts()[account];
  try { return !!JSON.parse(fs.readFileSync(path.join(folder, ".claude.json"), "utf8")).oauthAccount; } catch { return false; }
}

const current = () =>
  Object.entries(accounts()).find(([, folder]) => folder === process.env.CLAUDE_CONFIG_DIR)?.[0] ?? "default";

function use(account) {
  const terminals = context.environmentVariableCollection;
  if (account === "default") {
    delete process.env.CLAUDE_CONFIG_DIR;
    terminals.delete("CLAUDE_CONFIG_DIR");
  } else {
    process.env.CLAUDE_CONFIG_DIR = accounts()[account];
    terminals.replace("CLAUDE_CONFIG_DIR", accounts()[account]);
  }
  context.workspaceState.update("account", account);
  status.text = `$(account) Claude: ${account}`;
  // Not the list from before, as that has another account as this window's.
  status.tooltip = "Checking what's left…";
  describe();
}

// What Herrick.AI's app knows of each Claude account: its login, and what's left on its plan. Nothing when it isn't running.
const plans = () => fetch("http://localhost:7341/api/plans").then(response => response.json())
  .then(({ plans }) => Object.fromEntries(plans.filter(plan => plan.tool === "Claude").map(plan => [plan.account, plan])))
  .catch(() => ({}));

// The plan's own limits, such as 5-hour and 7-day. One model's, such as 7-day opus, are left out to keep it short.
const limits = plan => plan?.limits.filter(({ name }) => !name.includes(" ")) ?? [];

// Shows every account when you point at the status bar item, this window's first: who it is, and what's left on it.
async function describe() {
  const known = await plans(), used = current();
  const day = time => new Date(time).toLocaleString([], { weekday: "short", hour: "numeric", minute: "2-digit" });
  const about = account => {
    const plan = known[account], left = limits(plan);
    return [
      account === used ? `${account} (this window)` : account,
      [plan?.login?.email, plan?.login?.plan].filter(Boolean).join(" · "),
      ...left.map(({ name, remaining, resetsAt }) =>
        `${name}: ${Math.round(remaining)}% left${resetsAt ? `, resets ${day(resetsAt)}` : ""}`),
      !isSignedIn(account) ? "Not signed in" : plan && !left.length && "No allowance reported",
      plan?.sameAs && `⚠ Same login as ${plan.sameAs}`
    ].filter(Boolean).join("\n");
  };
  const others = Object.keys(accounts()).filter(account => account !== used);
  status.tooltip = [...[used, ...others].map(about),
    !Object.keys(known).length && "Start Herrick.AI to see what's left."].filter(Boolean).join("\n\n");
}

// Uses an account from now on, in the sessions open here too. Those still working stay on theirs.
async function switchTo(account) {
  const isOther = account !== current();
  if (isOther) use(account);
  await Promise.all([...behind().filter(isAtRest).map(session => move(session.sessionId, session.account, account)),
    isOther && refresh()]);
  if (behind().length) vscode.window.showInformationMessage("What's still working here stays on its account for now. "
    + `Once it's done, click “Claude: ${account}” to move it too.`);
}

// Claude Code goes on showing the account from before until this setting of its own changes, so it does, for a moment.
async function refresh() {
  const settings = vscode.workspace.getConfiguration("claudeCode"), name = "environmentVariables";
  const before = settings.inspect(name)?.globalValue;
  if (before && !Array.isArray(before)) return;
  await settings.update(name, [...before ?? [], { name: "HERRICK_AI_SWITCHED", value: "1" }], true);
  await settings.update(name, before, true);
}

// Opens a session on an account, which the window then uses too.
async function open(session, from, account) {
  const running = sessions().find(({ sessionId }) => sessionId === session);
  if (running && from !== account && !(processOf(running) && isAtRest(running))) {
    vscode.window.showWarningMessage(`Still running on ${running.account}. Close “${running.name}” first.`);
    return;
  }
  await switchTo(account);
  if (from !== account) await move(session, from, account);
  await vscode.commands.executeCommand("claude-vscode.editor.open", session);
}

// Moves a session to another account, unless it has moved already. A session is a file in its account's folder.
async function move(session, from, account) {
  const running = sessions().find(({ sessionId, account }) => sessionId === session && account === from);
  if (running) await end(running);
  const file = list(path.join(accounts()[from], "projects")).map(project => path.join(project, `${session}.jsonl`))
    .find(file => fs.existsSync(file));
  if (!file) return;
  const project = path.join("projects", path.basename(path.dirname(file)));
  const to = path.join(accounts()[account], project, path.basename(file));
  fs.mkdirSync(path.dirname(to), { recursive: true });
  // An older copy can be there, as the Multi-Account Switcher extension made them. It's kept beside this one.
  if (fs.existsSync(to)) fs.renameSync(to, `${to}.${Date.now()}.old`);
  fs.renameSync(file, to);
  // Its helpers' transcripts, its large outputs, and the file versions that rewinding goes back to. They're copied, as the
  // conversation can name them by their path.
  for (const extra of [path.join(project, session), path.join("file-history", session)]) {
    const source = path.join(accounts()[from], extra);
    if (fs.existsSync(source)) await fs.promises.cp(source, path.join(accounts()[account], extra), { recursive: true });
  }
}

// The process of a session that this window runs. It's here, as Claude Code's extension started it in this same process.
const processOf = ({ pid }) => process._getActiveHandles().find(handle => handle.pid === pid);

// Ends a session's process as Claude Code's extension does when VS Code closes: by asking it to. It then stops what it runs
// in the background, and removes its own files. After a turn that failed, such as at the plan's limit, it exits with an
// error, which Claude Code would show as a crash. So it's told of a normal exit, both in the event and on the process.
async function end(session) {
  const running = processOf(session), { emit } = running;
  running.emit = (event, ...args) => {
    if (event !== "exit") return emit.call(running, event, ...args);
    Object.assign(running, { exitCode: 0, signalCode: null });
    return emit.call(running, event, 0, null);
  };
  const ended = new Promise(resolve => running.once("exit", resolve));
  running.stdin.end(JSON.stringify({ type: "control_request", request_id: "herrick-ai",
    request: { subtype: "end_session", reason: "other" } }) + "\n");
  // In case it hangs.
  const hanging = setTimeout(() => running.kill(), 5000);
  await ended;
  clearTimeout(hanging);
}

function isRunning(pid) {
  try { return process.kill(pid, 0); } catch { return false; }
}

// Neither working nor waiting for you to answer.
const isAtRest = ({ status }) => status !== "busy" && status !== "waiting";

// The sessions that this window runs on another account than the one it uses now.
const behind = () => sessions().filter(session => session.account !== current() && processOf(session));

// The sessions running in this window's folder. Each has a file meanwhile, which a power cut can leave behind damaged.
function sessions() {
  const folders = (vscode.workspace.workspaceFolders ?? []).map(folder => folder.uri.fsPath.toLowerCase());
  return Object.entries(accounts()).flatMap(([account, folder]) => list(path.join(folder, "sessions")).flatMap(file => {
    try { return { ...JSON.parse(fs.readFileSync(file, "utf8")), account, file }; } catch { return []; }
  })).filter(({ cwd, pid }) => folders.includes(cwd?.toLowerCase()) && isRunning(pid));
}

// Asks for a new account's name. Claude Code makes its folder when it signs in.
async function add() {
  const account = await vscode.window.showInputBox({ title: "Add a Claude account", placeHolder: "Its name, such as work",
    prompt: "Signing in takes the login that claude.ai has in your browser, so switch to the right one there first.",
    // It stays open while you do that.
    ignoreFocusOut: true,
    validateInput: name => !/^[\w-]+$/.test(name) ? "Use only letters, digits, - and _."
      : Object.keys(accounts()).some(account => account.toLowerCase() === name.toLowerCase()) ? `You already have ${name}.` : "" });
  if (account) signIn(account);
}

// Signs in to an account in a terminal, and uses it once that's done. Claude Code's own sign-in page won't do: in a tab
// with a session open, it signs in to the account which that session is on.
function signIn(account) {
  const folder = accounts()[account] ?? path.join(os.homedir(), ".claude-accounts", account);
  const terminal = vscode.window.createTerminal({ name: `Sign in to ${account}`, shellPath: "claude", shellArgs: ["auth", "login"],
    // Strict, as use() gives every other terminal the account of this window. A browser that this starts would pass on
    // ELECTRON_RUN_AS_NODE, which is VS Code's own, to the apps it opens, and break them.
    strictEnv: true, env: { ...process.env, ELECTRON_RUN_AS_NODE: null,
      CLAUDE_CONFIG_DIR: account === "default" ? null : folder } });
  terminal.show();
  const closing = vscode.window.onDidCloseTerminal(closed => {
    if (closed !== terminal) return;
    closing.dispose();
    if (closed.exitStatus.code === 0) switchTo(account);
  });
}

// Moving the sessions that were still working when this window's account was chosen, once they're done. Then the other
// accounts, each with what Herrick.AI says is left on it, and the way to add one.
async function choices() {
  const known = await plans();
  const others = Object.keys(accounts()).filter(account => account !== current()).map(account => {
    if (!isSignedIn(account)) return { label: `Sign in to ${account}`, description: "not signed in", run: () => signIn(account) };
    const plan = known[account], isSame = plan?.sameAs === current() || known[current()]?.sameAs === account;
    return { label: `Use ${account}`, run: () => switchTo(account), description: [plan?.login?.email,
      isSame && "the same login as now", ...limits(plan).map(limit => `${limit.name} ${Math.round(limit.remaining)}% left`)]
      .filter(Boolean).join(" · ") };
  });
  const rest = behind().some(isAtRest) ? [{ label: `Move the other open sessions to ${current()} too`,
    run: () => switchTo(current()) }] : [];
  return [...rest, ...others, { label: "Add an account…", run: add }];
}

async function pick() {
  const choice = await vscode.window.showQuickPick(choices(), { title: `This window uses the Claude account ${current()}`,
    placeHolder: "The sessions open here go on with the one you choose, except what's still working." });
  await choice?.run();
}

// The dashboard's links. Any web page could send one, so it only gets to name a session, and accounts that are here.
function handleUri(uri) {
  const { session, from, account } = Object.fromEntries(new URLSearchParams(uri.query));
  if (/^[0-9a-f-]{36}$/.test(session) && [from, account].every(name => Object.hasOwn(accounts(), name)))
    open(session, from, account).catch(error => vscode.window.showErrorMessage(`Could not open the session: ${error.message}`));
}

exports.activate = extension => {
  context = extension;
  status = vscode.window.createStatusBarItem("account", vscode.StatusBarAlignment.Left);
  status.name = "Claude account of this window";
  status.command = "herrick-ai.switchAccount";
  const saved = context.workspaceState.get("account");
  use(Object.hasOwn(accounts(), saved) ? saved : current());
  status.show();
  context.subscriptions.push(status, vscode.commands.registerCommand("herrick-ai.switchAccount", pick),
    vscode.window.registerUriHandler({ handleUri }),
    vscode.window.onDidChangeWindowState(({ focused }) => { if (focused) describe(); }));
};
