// Chooses which Claude account this window uses. Claude Code keeps an account in a folder, and CLAUDE_CONFIG_DIR says which.
// Its extension runs in this same process and reads that variable whenever it starts a session or looks one up. So setting
// it here is enough: nothing reloads, and sessions that are open already stay on the account they were opened on.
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
}

// Claude Code goes on showing the account from before until this setting of its own changes, so it does, for a moment.
async function switchTo(account) {
  if (account === current()) return;
  use(account);
  const settings = vscode.workspace.getConfiguration("claudeCode"), name = "environmentVariables";
  const before = settings.inspect(name)?.globalValue;
  if (before && !Array.isArray(before)) return;
  await settings.update(name, [...before ?? [], { name: "HERRICK_AI_SWITCHED", value: "1" }], true);
  await settings.update(name, before, true);
}

// Opens a session on an account. A session is a file in its account's folder, so one that's on another is moved first.
async function open(session, from, account) {
  const file = list(path.join(accounts()[from], "projects")).map(project => path.join(project, `${session}.jsonl`))
    .find(file => fs.existsSync(file));
  if (file && from !== account) {
    const running = sessions().find(({ sessionId }) => sessionId === session);
    if (running && (running.status === "busy" || !await close(running))) {
      vscode.window.showWarningMessage(`Still running on ${running.account}. Close “${running.name}” first.`);
      return;
    }
    const to = path.join(accounts()[account], "projects", path.basename(path.dirname(file)), path.basename(file));
    fs.mkdirSync(path.dirname(to), { recursive: true });
    // An older copy can be there, as the Multi-Account Switcher extension made them. It's kept beside this one.
    if (fs.existsSync(to)) fs.renameSync(to, `${to}.${Date.now()}.old`);
    fs.renameSync(file, to);
  }
  await switchTo(account);
  await vscode.commands.executeCommand("claude-vscode.editor.open", session);
}

// Closes a session's tab and waits for Claude Code to stop running it. False when no tab here is surely the session's, or
// it goes on running, as in a terminal.
async function close(session) {
  // Opening a session that's open already brings its tab to the front.
  await vscode.commands.executeCommand("claude-vscode.editor.open", session.sessionId);
  const tab = vscode.window.tabGroups.activeTabGroup.activeTab;
  if (!tab || !hasTitle(session) || !session.name.startsWith(tab.label.replace(/…?\s*$/, ""))) return false;
  await vscode.window.tabGroups.close(tab);
  for (let tries = 0; isRunning(session.pid) && tries < 50; tries++) await new Promise(resolve => setTimeout(resolve, 100));
  return !isRunning(session.pid);
}

// A new session goes by its folder until Claude has given it a title, which its tab has too.
const hasTitle = ({ name, nameSource }) => name && nameSource !== "derived";

function isRunning(pid) {
  try { return process.kill(pid, 0); } catch { return false; }
}

// The sessions running in this window's folder. Each has a file meanwhile, which a power cut can leave behind damaged.
function sessions() {
  const folders = (vscode.workspace.workspaceFolders ?? []).map(folder => folder.uri.fsPath.toLowerCase());
  return Object.entries(accounts()).flatMap(([account, folder]) => list(path.join(folder, "sessions")).flatMap(file => {
    try { return { ...JSON.parse(fs.readFileSync(file, "utf8")), account }; } catch { return []; }
  })).filter(({ cwd, pid }) => folders.includes(cwd?.toLowerCase()) && isRunning(pid));
}

// The other accounts, each with what Herrick.AI says is left on it, and the sessions open here that can move to it.
async function choices() {
  const { plans } = await fetch("http://localhost:7341/api/plans").then(response => response.json())
    .catch(() => ({ plans: [] }));
  const planOf = account => plans.find(plan => plan.tool === "Claude" && plan.account === account);
  return Object.keys(accounts()).filter(account => account !== current()).flatMap(account => {
    const plan = planOf(account), isSame = plan?.sameAs === current() || planOf(current())?.sameAs === account;
    const left = plan?.limits.filter(limit => limit.unit === "Percent")
      .map(limit => `${limit.name} ${Math.round(limit.remaining)}% left`) ?? [];
    return [
      { label: `Use ${account}`, account,
        description: [plan?.login?.email, isSame && "the same login as now", ...left].filter(Boolean).join(" · ") },
      ...sessions().filter(session => session.account !== account && session.status === "idle" && hasTitle(session))
        .map(session => ({ label: `Use ${account}, and move “${session.name}” to it`, account, session }))
    ];
  });
}

async function pick() {
  const choice = await vscode.window.showQuickPick(choices(), { title: `This window uses the Claude account ${current()}`,
    placeHolder: "New sessions use the one you choose. Those open already stay on theirs." });
  if (choice) await (choice.session ? open(choice.session.sessionId, choice.session.account, choice.account)
    : switchTo(choice.account));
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
  status.name = status.tooltip = "Claude account of this window";
  status.command = "herrick-ai.switchAccount";
  const saved = context.workspaceState.get("account");
  use(Object.hasOwn(accounts(), saved) ? saved : current());
  if (Object.keys(accounts()).length > 1) status.show();
  context.subscriptions.push(status, vscode.commands.registerCommand("herrick-ai.switchAccount", pick),
    vscode.window.registerUriHandler({ handleUri }));
};
