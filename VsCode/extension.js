// Chooses which Claude account this window uses. Claude Code keeps an account in a folder, and CLAUDE_CONFIG_DIR says which.
// Its extension runs in this same process and reads that variable whenever it starts a session or looks one up. So setting
// it here is enough, and nothing reloads. A session that's open already keeps the account its process started with, so that
// process is ended, once it's done, and the session's next message starts another.
const vscode = require("vscode");
const diagnostics = require("diagnostics_channel");
const fs = require("fs");
const os = require("os");
const path = require("path");
const readline = require("readline");
const { PassThrough } = require("stream");

let context, status, timer, chosenAt;

// What a session's file doesn't say, by its process: what it runs in the background, when that last changed or you last wrote,
// and when it can move.
const said = new WeakMap();

// The sessions open in this window, by their id, each with its account, its name and the process it has here. After a reload, a
// tab has none until you click it, and a session that moved has none until your next message. So this is kept with the window.
const tabs = new Map(), keep = () => context?.workspaceState.update("tabs", [...tabs.values()]);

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
  chosenAt = Date.now();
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

// Uses an account from now on, in the sessions open here too. What's still working moves once it's done.
async function switchTo(account) {
  // First, as one whose tab was just closed stays where it is.
  note();
  const isOther = account !== current();
  if (isOther) use(account);
  await Promise.all([...behind().filter(isAtRest).map(session => move(session.sessionId, session.account, account)),
    isOther && refresh()]);
  if (behind().some(session => !isIdle(session)))
    vscode.window.showInformationMessage(`What's still working here moves to ${account} once it's done.`);
  await follow();
}

// Moves each session that was still working when this window's account was chosen, once it's done.
async function follow() {
  clearTimeout(timer);
  // Not once the window closes, which ends the processes too.
  if (!context) return;
  await Promise.all(behind().filter(isDone).map(bring));
  behind().filter(isHeld).forEach(tell);
  note();
  const used = current();
  if ([...tabs.values()].some(({ account }) => account !== used)) timer = later(1000);
}

// Follows up after that many milliseconds, but not before reading what the processes wrote meanwhile.
const later = time => setTimeout(() => setImmediate(follow), time);

// Notes which sessions are open here. After /clear, a process goes on with another one.
function note() {
  const running = sessions().filter(processOf), folders = accounts();
  for (const [id, { pid }] of tabs) if (running.some(session => session.pid === pid)) tabs.delete(id);
  for (const { sessionId, account, name, pid } of running) tabs.set(sessionId, { sessionId, account, name, pid });
  for (const [id, tab] of tabs) if (isClosed(tab) || !Object.hasOwn(folders, tab.account)) tabs.delete(id);
  keep();
}

// What Claude Code's tabs show, but for those without a message yet: the session's name, cut short if it's long, and with
// spaces after it if another tab shows the same.
const labels = shown => shown.filter(({ input }) => input?.viewType?.includes("claudeVSCodePanel"))
  .map(({ label }) => label.trim()).filter(label => label !== "Claude Code");
const openLabels = () => labels(vscode.window.tabGroups.all.flatMap(group => group.tabs));
const shows = (label, { name = "" }) => label.endsWith("…") ? name.startsWith(label.slice(0, -1)) : label === name;

// Whether a session's tab was closed, which ended its process. Claude Code also ends some itself, such as after a new sign-in.
// Then a tab still shows the session's name, or one that isn't known here. A session on another account has to move first.
function isClosed(tab) {
  if (!tab.pid || processOf(tab) || tab.account !== current()) return false;
  return !openLabels().some(label => shows(label, tab) || ![...tabs.values()].some(other => shows(label, other)));
}

// Forgets a session that had no process when its tab was closed, as nothing ends then.
function forget({ closed }) {
  const open = openLabels(), gone = labels(closed);
  for (const [id, tab] of tabs)
    if (!processOf(tab) && gone.some(label => shows(label, tab)) && !open.some(label => shows(label, tab))) tabs.delete(id);
  if (gone.length) note();
}

// Takes a session along to the account that this window uses now, and says so.
async function bring(session) {
  const account = current();
  try {
    if (await move(session.sessionId, session.account, account))
      vscode.window.showInformationMessage(`Moved to ${account}: ${title(session)}.`);
  } catch (error) {
    vscode.window.showErrorMessage(`Could not move ${title(session)} to ${account}: ${error.message}`);
  }
}

// Says once what a session still waits for, as that can be a server, which never ends by itself. VS Code shows only the
// first line of a notice that has no button.
async function tell(session) {
  const known = said.get(processOf(session));
  if (known.toldAt >= chosenAt) return;
  known.toldAt = Date.now();
  const choice = await vscode.window.showInformationMessage(`${title(session)} still runs something in the background: `
    + `${known.tasks.map(({ description }) => description).join(", ")}. It moves to ${current()} once that's done.`,
    "Stop it and move now");
  if (choice) moveNow(session);
}

// Moves a session without waiting for what it runs in the background, which that stops. If it's at work again meanwhile, it
// moves after that turn.
async function moveNow(session) {
  const known = said.get(processOf(session));
  if (known) Object.assign(known, { forcedAt: Date.now(), movesFrom: 0 });
  await follow();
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
  if (running && from !== account && !processOf(running)) {
    vscode.window.showWarningMessage(`Still running on ${running.account}. Close ${title(running)} first.`);
    return;
  }
  await switchTo(account);
  // One that's still working here moves once it's done, so this only brings its tab to the front.
  if (from !== account && !behind().some(({ sessionId }) => sessionId === session)) await move(session, from, account);
  await vscode.commands.executeCommand("claude-vscode.editor.open", session);
}

// Moves a session to another account, unless it has moved already. A session is a file in its account's folder.
async function move(session, from, account) {
  const running = sessions().find(({ sessionId, account }) => sessionId === session && account === from);
  const tab = running ? { name: running.name } : tabs.get(session);
  // Only once, as it takes a moment, in which it can be asked for again.
  if (running) await ((said.get(processOf(running)) ?? {}).ending ??= end(running));
  // Nor again and again if it can't move.
  if (tabs.get(session)?.account === from) tabs.delete(session);
  const file = list(path.join(accounts()[from], "projects")).map(project => path.join(project, `${session}.jsonl`))
    .find(file => fs.existsSync(file));
  if (!file) return false;
  const project = path.join("projects", path.basename(path.dirname(file)));
  const to = path.join(accounts()[account], project, path.basename(file));
  fs.mkdirSync(path.dirname(to), { recursive: true });
  // An older copy can be there, as the Multi-Account Switcher extension made them. It's kept beside this one.
  if (fs.existsSync(to)) fs.renameSync(to, `${to}.${Date.now()}.old`);
  fs.renameSync(file, to);
  tabs.set(session, { ...tab, sessionId: session, account });
  keep();
  // Its helpers' transcripts, its large outputs, and the file versions that rewinding goes back to. They're copied, as the
  // conversation can name them by their path.
  for (const extra of [path.join(project, session), path.join("file-history", session)]) {
    const source = path.join(accounts()[from], extra);
    if (fs.existsSync(source)) await fs.promises.cp(source, path.join(accounts()[account], extra), { recursive: true });
  }
  return true;
}

// The process of a session that this window runs. It's here, as Claude Code's extension started it in this same process.
const processOf = ({ pid }) => pid && process._getActiveHandles().find(handle => handle.pid === pid);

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

// Reads along with what Claude Code and its extension write to each other. A listener on the stream would set it going before
// that extension listens, which would then miss the start.
function listen(started) {
  const { spawnargs, stdin, stdout } = started;
  if (!stdin || !stdout || !/stream-json/.test(spawnargs?.join(" "))) return;
  const known = { tasks: [] }, copy = new PassThrough(), { write } = stdin, { emit } = stdout;
  said.set(started, known);
  // It goes on, so it mustn't move until it has a file again.
  const [, session] = spawnargs.join(" ").match(/--resume[= ](\S+)/) ?? [];
  if (session) tabs.set(session, { sessionId: session, account: current(), ...tabs.get(session), pid: started.pid });
  // By then its file says which session it runs. And once it ended, whether its tab is gone too.
  later(2000);
  started.once("exit", () => later(1000));
  stdin.write = (data, ...args) => {
    if (/"type":"user"/.test(data)) known.changedAt = Date.now();
    return write.call(stdin, data, ...args);
  };
  stdout.emit = (event, ...args) => {
    if (event === "data") copy.write(args[0]);
    return emit.call(stdout, event, ...args);
  };
  readline.createInterface({ input: copy }).on("line", line => {
    if (!/"(background_tasks_changed|result|prompt_suggestion)"/.test(line)) return;
    try {
      const { type, subtype, tasks, is_error } = JSON.parse(line);
      // All of them again, after every change. The ambient ones are Claude Code's own.
      if (subtype === "background_tasks_changed")
        Object.assign(known, { tasks: tasks.filter(({ ambient }) => !ambient), changedAt: Date.now() });
      // The reply that Claude suggests for the prompt box comes a few seconds after a turn, unless that failed.
      if (type === "result") known.movesFrom = is_error ? 0 : Date.now() + 10_000;
      if (type === "prompt_suggestion") known.movesFrom = 0;
      setImmediate(follow);
    } catch { /* The rest of a line, from a process that ran before this extension did. */ }
  });
}

const title = ({ name }) => `“${name ?? "Untitled"}”`;

// Neither working nor waiting for you to answer, for 2 seconds now. When you write, or when something ended in the background,
// which Claude hears of, a turn begins. Its file says so only a moment later, and moving it before that would cut the turn off.
function isIdle(session) {
  const changedAt = Math.max(session.statusUpdatedAt ?? 0, said.get(processOf(session))?.changedAt ?? 0);
  return session.status !== "busy" && session.status !== "waiting" && Date.now() > changedAt + 2000;
}

// Only waiting for what it runs in the background, which moving it would stop.
function isHeld(session) {
  const known = said.get(processOf(session));
  return isIdle(session) && !!known?.tasks.length && !(known.forcedAt >= chosenAt);
}

const isAtRest = session => isIdle(session) && !isHeld(session);

function isDone(session) {
  const known = said.get(processOf(session));
  return isAtRest(session) && !known?.ending && !(Date.now() < known?.movesFrom);
}

// The sessions open here that are on another account than the one this window uses now. One without a process here can still
// run elsewhere, such as in a terminal.
function behind() {
  const running = sessions();
  const resting = [...tabs.values()].filter(tab => !processOf(tab) && !running.some(({ sessionId }) => sessionId === tab.sessionId));
  return [...running.filter(processOf), ...resting].filter(({ account }) => account !== current());
}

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

// Moving the sessions that only wait for what they run in the background. Then the other accounts, each with what
// Herrick.AI says is left on it, and the way to add one.
async function choices() {
  const known = await plans();
  const others = Object.keys(accounts()).filter(account => account !== current()).map(account => {
    if (!isSignedIn(account)) return { label: `Sign in to ${account}`, description: "not signed in", run: () => signIn(account) };
    const plan = known[account], isSame = plan?.sameAs === current() || known[current()]?.sameAs === account;
    return { label: `Use ${account}`, run: () => switchTo(account), description: [plan?.login?.email,
      isSame && "the same login as now", ...limits(plan).map(limit => `${limit.name} ${Math.round(limit.remaining)}% left`)]
      .filter(Boolean).join(" · ") };
  });
  const held = behind().filter(isHeld).map(session => ({ label: `Move ${title(session)} to ${current()} now`,
    description: "stops what it runs in the background", run: () => moveNow(session) }));
  return [...held, ...others, { label: "Add an account…", run: add }];
}

async function pick() {
  const choice = await vscode.window.showQuickPick(choices(), { title: `This window uses the Claude account ${current()}`,
    placeHolder: "The sessions open here go on with the one you choose. What's still working moves once it's done." });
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
  const onStart = ({ process: started }) => started.once("spawn", () => listen(started));
  diagnostics.subscribe("child_process", onStart);
  process._getActiveHandles().forEach(listen);
  status = vscode.window.createStatusBarItem("account", vscode.StatusBarAlignment.Left);
  status.name = "Claude account of this window";
  status.command = "herrick-ai.switchAccount";
  const saved = context.workspaceState.get("account");
  use(Object.hasOwn(accounts(), saved) ? saved : current());
  for (const tab of context.workspaceState.get("tabs") ?? []) tabs.set(tab.sessionId, tab);
  // Claude Code's extension looks for the sessions of its tabs right after this, so what's left has to move first. After a
  // reload that's possible once its process has ended.
  const left = sessions().filter(({ sessionId, account, pid }) => account !== current() && tabs.get(sessionId)?.pid === pid);
  const clock = new Int32Array(new SharedArrayBuffer(4));
  for (let i = 0; i < 30 && left.some(({ pid }) => isRunning(pid)); i++) Atomics.wait(clock, 0, 0, 100);
  tabs.forEach(tab => delete tab.pid);
  note();
  follow();
  status.show();
  context.subscriptions.push(status, vscode.commands.registerCommand("herrick-ai.switchAccount", pick),
    vscode.window.registerUriHandler({ handleUri }),
    vscode.window.onDidChangeWindowState(({ focused }) => { if (focused) describe(); }),
    vscode.window.tabGroups.onDidChangeTabs(forget),
    { dispose: () => { diagnostics.unsubscribe("child_process", onStart); clearTimeout(timer); context = undefined; } });
};
