// QCLR Toolkit (tasks 0013, 0014, 0024): fills in a launch configuration's project, so F5 works in a folder without a
// launch.json, offers one configuration per project in Run and Debug's list, and makes relative paths absolute. Plain
// JavaScript on VS Code's own API: no packages and no build step. The debugging itself is the qclr-debug adapter (bin/),
// which VS Code runs with dotnet, for Mono and nanoCLR. A Tier 0 (netrt1.0) project is native code: it's handed to QNX's
// QNX Toolkit (debug type qnx-gdb: the SDP's GDB through the target's qconn; task 0018 route A), with a build task this
// extension provides, so the user writes neither launch.json nor tasks.json.
'use strict';

const fs = require('fs');
const os = require('os');
const path = require('path');
const { execFile } = require('child_process');
const vscode = require('vscode');

const TYPE = 'qclr';
const QNX_TOOLKIT = 'qnx.qnx-vscode';
const SETUP_URL = 'https://github.com/allisterb/qclr/blob/master/src/QClr.VSCode/README.md#tier-0-netrt10';
const ARCHES = ['x86_64', 'aarch64'];
const MSBUILD_TIMEOUT_MS = 120000;
let state;  // the extension context's workspaceState: the Tier 0 target per project
// build output and vendored trees (a checkout's ext/ can hold thousands of projects)
const EXCLUDE = '**/{bin,obj,node_modules,.git,ext,reference}/**';
const MAX_PROJECTS = 2000;
// a project that uses QClr.Sdk: <Project Sdk="QClr.Sdk[/version]"> or <Sdk Name="QClr.Sdk" .../>
const USES_SDK = /\bSdk\s*=\s*"QClr\.Sdk[/"]|<Sdk\s+Name\s*=\s*"QClr\.Sdk"/;

/** The workspace folder's (or every folder's) .csproj files that use QClr.Sdk; all of them if none does. */
async function projects(folder) {
    const pattern = folder ? new vscode.RelativePattern(folder, '**/*.csproj') : '**/*.csproj';
    const found = await vscode.workspace.findFiles(pattern, EXCLUDE, MAX_PROJECTS);
    if (found.length === MAX_PROJECTS) {
        void vscode.window.showWarningMessage(`QCLR: more than ${MAX_PROJECTS} projects in the workspace; set "project" in launch.json if yours isn't offered.`);
    }
    const all = found.map(u => u.fsPath).sort();
    const decoder = new TextDecoder();
    const qclr = [];
    for (const p of all) {
        try {
            if (USES_SDK.test(decoder.decode(await vscode.workspace.fs.readFile(vscode.Uri.file(p))))) qclr.push(p);
        } catch {
            // unreadable: not offered
        }
    }
    return qclr.length > 0 ? qclr : all;
}

// a program, not a library: what F5 can run (an SDK project without OutputType is a library)
const IS_PROGRAM = /<OutputType>\s*(Exe|WinExe)\s*<\/OutputType>/i;

/** The projects F5 offers: the programs among projects(), or all of them if none says it is one (a props file may). */
async function programs(folder) {
    const found = await projects(folder);
    const decoder = new TextDecoder();
    const exe = [];
    for (const p of found) {
        try {
            if (IS_PROGRAM.test(decoder.decode(await vscode.workspace.fs.readFile(vscode.Uri.file(p))))) exe.push(p);
        } catch {
            // unreadable: left to projects()'s list
        }
    }
    return exe.length > 0 ? exe : found;
}

/** A launch configuration for one project, by a ${workspaceFolder} path when it is inside the folder. */
function launch(folder, project) {
    const rel = folder ? path.relative(folder.uri.fsPath, project) : '';
    const inside = rel && !rel.startsWith('..') && !path.isAbsolute(rel);
    return {
        type: TYPE,
        request: 'launch',
        name: `QCLR: debug ${path.basename(project, '.csproj')} on QNX`,
        project: inside ? '${workspaceFolder}/' + rel.split(path.sep).join('/') : project
    };
}

const provider = {
    // "Add Configuration..." and a new launch.json: one configuration per project
    async provideDebugConfigurations(folder) {
        const found = await programs(folder);
        return found.length > 0
            ? found.map(p => launch(folder, p))
            : [{ type: TYPE, request: 'launch', name: 'QCLR: debug on QNX', project: '${workspaceFolder}/App.csproj' }];
    },

    // F5: a launch without a project gets the workspace's, or one the user picks
    async resolveDebugConfiguration(folder, config) {
        if (!config.type && !config.request && !config.name) {
            // no launch.json (Ctrl+F5's noDebug is kept)
            config = { ...config, type: TYPE, request: 'launch', name: 'QCLR: debug on QNX' };
        }
        if (config.request !== 'launch' || config.project) return config;
        const found = await programs(folder);
        if (found.length === 0) {
            void vscode.window.showErrorMessage('QCLR: no .csproj found in the workspace. Open the app\'s folder, or set "project" in launch.json.');
            return undefined;
        }
        const project = found.length === 1 ? found[0] : (await vscode.window.showQuickPick(
            found.map(p => ({ label: path.basename(p), description: vscode.workspace.asRelativePath(p), project: p })),
            { placeHolder: 'The project to debug on QNX' }))?.project;
        if (!project) return undefined;  // cancelled: VS Code starts nothing
        return { ...config, project };
    },

    // after ${...} substitution: qclr-debug needs absolute paths (it doesn't run in the workspace folder): a launch's
    // project, an attach's tokenFile and symbols folders (task 0014). A netrt1.0 launch goes to the QNX Toolkit instead.
    async resolveDebugConfigurationWithSubstitutedVariables(folder, config) {
        const absolute = p =>
            folder && typeof p === 'string' && p && !path.isAbsolute(p) ? path.resolve(folder.uri.fsPath, p) : p;
        if (config.request === 'launch') {
            const resolved = { ...config, project: absolute(config.project) };
            const info = await tier0Info(resolved);
            if (info === undefined) return undefined;  // a Tier 0 project that can't be launched: the user was told why
            if (info) {
                await debugTier0(folder, resolved, info);
                return undefined;  // the QNX Toolkit's session, if any, was started instead
            }
            if (!resolved.target && !process.env.QCLR_TARGET && !fs.existsSync(targetsFile())) {
                // qclr-run would stop with QCLR1040; offer the way out instead
                const add = await vscode.window.showWarningMessage(
                    'QCLR: no QNX target yet. Add the target to run on (its address, user and SSH key)?', { modal: true }, 'Add Target');
                if (add) await addTarget();
                if (!fs.existsSync(targetsFile())) return undefined;
            }
            return resolved;
        }
        if (!folder) return config;
        return {
            ...config,
            ...(config.tokenFile !== undefined && { tokenFile: absolute(config.tokenFile) }),
            ...(Array.isArray(config.symbols) && { symbols: config.symbols.map(absolute) })
        };
    }
};

const TIER0 = 'netrt1.0';
// a TargetFramework or TargetFrameworks element with a literal value (no $(...)): what the project file alone says
const LITERAL_FRAMEWORKS = /<TargetFrameworks?>\s*([^<$]+?)\s*<\/TargetFrameworks?>/g;

/** MSBuild's own evaluation of a Debug build (a props file may set the framework): TargetFramework(s), TargetDir,
 * TargetName, QClrArch. null if dotnet can't evaluate the project. */
function evaluate(project, framework) {
    const args = ['msbuild', project, '-nologo', '-p:Configuration=Debug', ...(framework ? [`-p:TargetFramework=${framework}`] : []),
        '-getProperty:TargetFramework', '-getProperty:TargetFrameworks', '-getProperty:TargetDir', '-getProperty:TargetName',
        '-getProperty:QClrArch'];
    const env = { ...process.env, DOTNET_CLI_UI_LANGUAGE: 'en', DOTNET_NOLOGO: '1', DOTNET_SKIP_FIRST_TIME_EXPERIENCE: '1' };
    return new Promise(resolve => execFile('dotnet', args,
        { cwd: path.dirname(project), timeout: MSBUILD_TIMEOUT_MS, windowsHide: true, env },
        (error, stdout) => {
            try {
                resolve(error ? null : JSON.parse(stdout.slice(stdout.indexOf('{'))).Properties);
            } catch {
                resolve(null);
            }
        }));
}

/** For a launch of a netrt1.0 project (or a multi-targeted one's netrt1.0 leg): what the hand-over needs. null for any
 * other project (qclr-debug's), and undefined when it is Tier 0 but can't be launched (the user is told why). MSBuild is
 * asked only when the project file doesn't settle it, since it costs a second or more per F5. */
async function tier0Info(config) {
    const project = config.project;
    if (typeof project !== 'string' || !path.isAbsolute(project)) return null;
    let text = '';
    try {
        text = new TextDecoder().decode(await vscode.workspace.fs.readFile(vscode.Uri.file(project)));
    } catch {
        return null;  // qclr-debug reports the missing project
    }
    const literal = [...text.matchAll(LITERAL_FRAMEWORKS)].flatMap(m => m[1].split(';').map(s => s.trim()));
    const named = config.framework ?? '';
    if (named && named !== TIER0) return null;
    if (!named && literal.length > 0 && !literal.includes(TIER0)) return null;
    const p = await vscode.window.withProgress(
        { location: vscode.ProgressLocation.Window, title: `QCLR: reading ${path.basename(project)}` },
        () => evaluate(project, named));
    if (!p) {
        if (!text.includes(TIER0)) return null;
        void vscode.window.showErrorMessage(`QCLR: dotnet couldn't evaluate ${path.basename(project)} (run "dotnet build" on it to see why).`);
        return undefined;
    }
    if (p.TargetFramework !== TIER0) {
        if (!named && !p.TargetFramework && (p.TargetFrameworks ?? '').split(';').map(s => s.trim()).includes(TIER0)) {
            void vscode.window.showErrorMessage(`QCLR: ${path.basename(project)} has several target frameworks: set "framework" in launch.json to the one to debug (${p.TargetFrameworks}).`);
            return undefined;
        }
        return null;
    }
    const built = (p.QClrArch || ARCHES.join(';')).split(';').map(s => s.trim()).filter(Boolean);
    return { framework: named, targetDir: p.TargetDir, targetName: p.TargetName, built };
}

/** The build task's name ("qclr: <name>" in Run Task). */
const buildName = project => `build ${vscode.workspace.asRelativePath(project)}`;

/** QNX_HOST and QNX_TARGET for the build task, which runs in VS Code's terminal process with VS Code's original
 * environment: nobody sourced qnxsdp-env there, and what the QNX Toolkit sets in the extension host's own environment
 * (measured on Linux, 2026-12-11) doesn't reach it. From the QNX Toolkit's SDP setting (qnx.sdpPath), else from this
 * process's QNX_HOST/QNX_TARGET; nothing if neither names an SDP. A project's own QClrQnxSdp still wins in the SDK. */
function sdpEnvironment() {
    const sdp = vscode.workspace.getConfiguration('qnx').get('sdpPath');
    const env = (() => {
        if (typeof sdp === 'string' && sdp.trim() && sdp.trim() !== 'use_env') {
            const host = path.join(sdp.trim(), 'host', process.platform === 'win32' ? 'win64' : 'linux', 'x86_64');
            if (fs.existsSync(host)) return { QNX_HOST: host, QNX_TARGET: path.join(sdp.trim(), 'target', 'qnx') };
            output?.appendLine(`qnx.sdpPath has no ${host} (an SDP for another host?): using QNX_HOST/QNX_TARGET instead`);
        }
        return process.env.QNX_HOST && process.env.QNX_TARGET
            ? { QNX_HOST: process.env.QNX_HOST, QNX_TARGET: process.env.QNX_TARGET } : {};
    })();
    return { env, note: `qnx.sdpPath ${JSON.stringify(sdp)}, QNX_HOST ${JSON.stringify(process.env.QNX_HOST ?? null)}` +
        ` in the extension host; the build gets ${JSON.stringify(env)}` };
}

function buildTask(project, framework) {
    const scope = vscode.workspace.getWorkspaceFolder(vscode.Uri.file(project)) ?? vscode.TaskScope.Workspace;
    const task = new vscode.Task({ type: TYPE, project, ...(framework ? { framework } : {}) }, scope, buildName(project), TYPE,
        new vscode.ProcessExecution('dotnet', ['build', project, '-c', 'Debug', '-nologo', ...(framework ? ['-f', framework] : [])],
            { env: sdpEnvironment().env }),
        '$msCompile');
    task.group = vscode.TaskGroup.Build;
    return task;
}

const taskProvider = {
    async provideTasks() {
        const folders = vscode.workspace.workspaceFolders ?? [];
        return (await Promise.all(folders.map(projects))).flat().map(p => buildTask(p));
    },
    resolveTask: task => typeof task.definition.project === 'string' && task.definition.project
        ? buildTask(task.definition.project, task.definition.framework) : undefined
};

/** Runs the build task and waits for it: true if it succeeded. */
async function build(project, framework) {
    const task = buildTask(project, framework);
    const ours = e => e.execution.task.definition.type === TYPE && e.execution.task.definition.project === project;
    // listening before the task starts: a build that ends (or fails to start) at once still reports
    let resolveExit;
    const ended = new Promise(resolve => { resolveExit = resolve; });
    const listeners = [
        vscode.tasks.onDidEndTaskProcess(e => { if (ours(e)) resolveExit(e.exitCode); }),
        // a task that ends with no process exit (it couldn't start, or was terminated) counts as failed
        vscode.tasks.onDidEndTask(e => { if (ours(e)) setTimeout(() => resolveExit(undefined), 500); })
    ];
    let exitCode;
    output.appendLine(`build ${project}: ${sdpEnvironment().note}`);
    try {
        await vscode.tasks.executeTask(task);
        exitCode = await ended;
    } catch (e) {
        output.appendLine(`build task for ${project} didn't start: ${e}`);
        exitCode = undefined;
    } finally {
        listeners.forEach(l => l.dispose());
    }
    if (exitCode !== 0) {
        void vscode.window.showErrorMessage(`QCLR: building ${path.basename(project)} failed${exitCode === undefined ? '' : ` (exit ${exitCode})`}; see the Terminal and Problems.`);
    }
    return exitCode === 0;
}

/** The QNX Toolkit target and CPU for a Tier 0 project: the launch's, else the one saved for this project in this
 * workspace, else asked (and saved). */
async function tier0Target(config, info) {
    const key = `tier0:${config.project}`;
    const saved = state.get(key) ?? {};
    let target = config.qnxTarget ?? saved.target;
    let arch = config.arch ?? saved.arch ?? (info.built.length === 1 ? info.built[0] : undefined);
    const ask = { target: !target, arch: !arch };
    if (ask.target) {
        target = await vscode.window.showInputBox({
            title: `QCLR: debug ${info.targetName} (Tier 0) with the QNX Toolkit`,
            prompt: 'The target to debug on: a QNX Targets name (QNX Toolkit) or host:8000. Saved for this project; "QCLR: Forget the Tier 0 Debug Target" asks again.',
            value: vscode.workspace.getConfiguration('qnx').get('targets.defaultTarget') || '',
            ignoreFocusOut: true,
            validateInput: v => v.trim() ? undefined : 'A target name or host:8000'
        });
        if (!target) return undefined;
        target = target.trim();
    }
    if (ask.arch) {
        arch = (await vscode.window.showQuickPick(info.built.map(a => ({ label: a })), {
            title: `QCLR: the CPU of ${target}`,
            placeHolder: 'The QNX Toolkit doesn\'t check it: a program for the wrong CPU fails with "Exec format error"',
            ignoreFocusOut: true
        }))?.label;
        if (!arch) return undefined;
    }
    if (!info.built.includes(arch)) {
        void vscode.window.showErrorMessage(`QCLR: "arch" is ${arch}, but ${info.targetName} is built for ${info.built.join(' and ')} (QClrArch). Change "arch" in launch.json, or run "QCLR: Forget the Tier 0 Debug Target" to choose again.`);
        return undefined;
    }
    // only what was asked is saved: a value from launch.json stays there
    if (ask.target || ask.arch) {
        await state.update(key, { ...saved, ...(ask.target ? { target } : {}), ...(ask.arch ? { arch } : {}) });
    }
    return { target, arch };
}

/** Hands a netrt1.0 launch to the QNX Toolkit (debug type qnx-gdb), which uploads the Debug build's executable for the
 * target's CPU and debugs it with the SDP's GDB, after this extension's build task. */
async function debugTier0(folder, config, info) {
    if (!vscode.extensions.getExtension(QNX_TOOLKIT)) {
        const choice = await vscode.window.showErrorMessage(
            'QCLR: debugging a Tier 0 (netrt1.0) program needs QNX\'s QNX Toolkit extension and a licensed QNX SDP.',
            'Show QNX Toolkit', 'How to set up');
        if (choice === 'Show QNX Toolkit') await vscode.commands.executeCommand('extension.open', QNX_TOOLKIT);
        else if (choice === 'How to set up') await vscode.env.openExternal(vscode.Uri.parse(SETUP_URL));
        return;
    }
    const chosen = await tier0Target(config, info);
    if (!chosen) return;
    if (!config.noBuild && !await build(config.project, info.framework)) return;
    const name = info.targetName;
    const launch = {
        type: 'qnx-gdb',
        request: 'launch',
        name: `QCLR Tier 0: ${name} on ${chosen.target} (${chosen.arch})`,
        // the qclr configuration's own tasks run around the QNX Toolkit's session instead
        ...(config.preLaunchTask ? { preLaunchTask: config.preLaunchTask } : {}),
        ...(config.postDebugTask ? { postDebugTask: config.postDebugTask } : {}),
        program: path.join(info.targetDir, 'qnx', chosen.arch, name),
        upload: true,  // must be given: VS Code doesn't apply the Toolkit's schema default
        remotePath: `/tmp/qclr-tier0-${name.replace(/[^A-Za-z0-9._-]/g, '_')}`,
        args: Array.isArray(config.args) ? config.args : [],
        qnxtarget: chosen.target
    };
    if (!await vscode.debug.startDebugging(folder, launch, { noDebug: !!config.noDebug })) {
        void vscode.window.showErrorMessage(`QCLR: the QNX Toolkit didn't start debugging ${name}; see the Debug Console.`);
    }
}

// ---- qclr-run's targets (task 0024 step 2): "QCLR: Add Target" and "QCLR: Set Default Target" run qclr-run's own
// target commands, so the targets file, known_hosts and the host-key check stay qclr-run's.

const TARGET_NAME = /^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$/;
// qclr-run's message for an unknown host key: "<host> offered <type> SHA256:<hash>, which <file> doesn't list."
const OFFERED = /offered (\S+) (SHA256:[A-Za-z0-9+/=]+), which .* doesn't list/;
let output;  // the "QCLR" output channel

/** Runs dotnet with the arguments (no shell) and returns { code, stdout, stderr }; the run is logged to the QCLR channel. */
function dotnet(args, cwd) {
    const env = { ...process.env, DOTNET_CLI_UI_LANGUAGE: 'en', DOTNET_NOLOGO: '1', DOTNET_SKIP_FIRST_TIME_EXPERIENCE: '1' };
    return new Promise(resolve => execFile('dotnet', args, { cwd, timeout: MSBUILD_TIMEOUT_MS, windowsHide: true, env },
        (error, stdout, stderr) => {
            const code = error ? (typeof error.code === 'number' ? error.code : -1) : 0;
            output.appendLine(`> dotnet ${args.join(' ')}\n${stdout}${stderr}${code ? `(exit ${code})\n` : ''}`);
            resolve({ code, stdout: String(stdout), stderr: String(stderr || (error && !stdout ? error.message : '')) });
        }));
}

/** NuGet versions, oldest first: the numbers, then a release above its prereleases, then the labels (numeric-aware). */
function byVersion(a, b) {
    const [an, al = ''] = a.split(/-(.*)/s), [bn, bl = ''] = b.split(/-(.*)/s);
    return an.localeCompare(bn, 'en', { numeric: true })
        || (al === bl ? 0 : !al ? 1 : !bl ? -1 : al.localeCompare(bl, 'en', { numeric: true }));
}

/** qclr-run.dll: the one a workspace project's QClr.Sdk uses (MSBuild's QClrRunTool), else the newest QClr.Sdk in the
 * NuGet cache. undefined if neither exists (the user is told to build a project once). */
async function findQclrRun() {
    for (const folder of vscode.workspace.workspaceFolders ?? []) {
        for (const project of (await projects(folder)).slice(0, 3)) {
            const r = await dotnet(['msbuild', project, '-nologo', '-getProperty:QClrRunTool'], path.dirname(project));
            const tool = r.code === 0 ? r.stdout.trim() : '';
            if (tool && fs.existsSync(tool)) return tool;
        }
    }
    const r = await dotnet(['nuget', 'locals', 'global-packages', '-l']);
    const root = /global-packages:\s*(.+)/.exec(r.stdout)?.[1]?.trim();
    const sdk = root && path.join(root, 'qclr.sdk');
    if (sdk && fs.existsSync(sdk)) {
        const tools = fs.readdirSync(sdk).sort(byVersion).reverse()
            .map(v => path.join(sdk, v, 'Sdk', 'tools', 'QClr.Run', 'qclr-run.dll'));
        const tool = tools.find(t => fs.existsSync(t));
        if (tool) return tool;
    }
    const choice = await vscode.window.showErrorMessage(
        'QCLR: qclr-run wasn\'t found. Build a project that uses QClr.Sdk once (dotnet build), so QClr.Sdk is in your NuGet cache, then try again.',
        'How to set up');
    if (choice) await vscode.env.openExternal(vscode.Uri.parse(SETUP_URL.replace('#tier-0-netrt10', '#getting-started')));
    return undefined;
}

/** qclr-run's targets file, where it looks for it (src/QClr.Run/Targets.cs): QCLR_TARGETS_FILE, else
 * %APPDATA%\QClr\targets.json on Windows and ~/.config/qclr/targets.json elsewhere. */
function targetsFile() {
    if (process.env.QCLR_TARGETS_FILE) return process.env.QCLR_TARGETS_FILE;
    return process.platform === 'win32'
        ? path.join(process.env.APPDATA ?? path.join(os.homedir(), 'AppData', 'Roaming'), 'QClr', 'targets.json')
        : path.join(os.homedir(), '.config', 'qclr', 'targets.json');
}

/** qclr-run's error lines (its "... error QCLRnnnn: ..." canonical form), for a message. */
const errorText = r => (r.stderr.trim() || r.stdout.trim()).split(/\r?\n/).filter(Boolean).slice(-3).join(' ');

async function addTarget() {
    const tool = await vscode.window.withProgress(
        { location: vscode.ProgressLocation.Notification, title: 'QCLR: finding qclr-run' }, findQclrRun);
    if (!tool) return;
    const ask = (title, prompt, opts = {}) => vscode.window.showInputBox({ title: `QCLR: Add Target — ${title}`, prompt, ignoreFocusOut: true, ...opts });
    const name = await ask('name', 'A name for the target, used by QClrTarget and in launch.json\'s "target"',
        { value: 'qnx', validateInput: v => TARGET_NAME.test(v) ? undefined : 'Letters, digits, ".", "_" and "-", starting with a letter or digit' });
    if (!name) return;
    const address = await ask('host', 'The target\'s host name or IP address, with :port if its SSH server isn\'t on 22',
        { validateInput: v => /^[A-Za-z0-9._-]+(:\d{1,5})?$/.test(v.trim()) ? undefined : 'host or host:port' });
    if (!address) return;
    const [host, port] = address.trim().split(':');
    const user = await ask('user', 'The user qclr-run logs in as (it needs write access to /tmp)',
        { value: 'root', validateInput: v => /^[A-Za-z0-9._-]+$/.test(v) ? undefined : 'A user name' });
    if (!user) return;
    const key = (await vscode.window.showOpenDialog({
        title: 'QCLR: Add Target — the SSH private key (no passphrase) that logs in to the target',
        defaultUri: vscode.Uri.file(path.join(os.homedir(), '.ssh')), canSelectMany: false, openLabel: 'Use this key'
    }))?.[0]?.fsPath;
    if (!key) return;
    output.appendLine(`qclr-run: ${tool}`);
    const existing = await dotnet(['exec', tool, 'target', 'list']);
    if (existing.code === 0 && existing.stdout.split(/\r?\n/).some(l => l.slice(2).split(/\s+/)[0] === name)) {
        const replace = await vscode.window.showWarningMessage(`QCLR: a target named ${name} exists. Replace it?`, { modal: true }, 'Replace');
        if (!replace) return;
    }

    const args = ['exec', tool, 'target', 'add', name, '--host', host, '--user', user, '--identity', key, ...(port ? ['--port', port] : [])];
    const run = extra => vscode.window.withProgress(
        { location: vscode.ProgressLocation.Notification, title: `QCLR: connecting to ${address}` }, () => dotnet([...args, ...extra]));
    let r = await run([]);
    const offered = r.code !== 0 ? OFFERED.exec(r.stderr + r.stdout) : null;
    if (offered) {
        // never trusted silently: the user compares the fingerprint with the target's own
        const trust = await vscode.window.showWarningMessage(
            `QCLR: ${host} offered a host key that isn't in your known_hosts`,
            {
                modal: true,
                detail: `${offered[1]} ${offered[2]}\n\nCompare it with what the target's own console prints ` +
                    '(ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub). Trust it only if they match.'
            },
            'They match: trust it');
        if (!trust) return;
        r = await run(['--host-key', offered[2]]);
    }
    if (r.code !== 0) {
        void vscode.window.showErrorMessage(`QCLR: adding ${name} failed: ${errorText(r)}`, 'Show Output').then(c => c && output.show());
        return;
    }
    const line = r.stdout.split(/\r?\n/).find(l => l.startsWith('target ')) ?? `target ${name} added`;
    void vscode.window.showInformationMessage(`QCLR: ${line}`);
}

async function setDefaultTarget() {
    const tool = await vscode.window.withProgress(
        { location: vscode.ProgressLocation.Window, title: 'QCLR: finding qclr-run' }, findQclrRun);
    if (!tool) return;
    const r = await dotnet(['exec', tool, 'target', 'list']);
    if (r.code !== 0) {
        void vscode.window.showErrorMessage(`QCLR: listing targets failed: ${errorText(r)}`);
        return;
    }
    // "* name   user@host:port  arch  root  qconn N" per target; "*" marks the default
    const targets = r.stdout.split(/\r?\n/).map(l => /^([* ]) (\S+)\s+(\S+)\s+(\S+)/.exec(l)).filter(Boolean)
        .map(m => ({ label: m[2], description: `${m[3]}  ${m[4]}${m[1] === '*' ? '  (default)' : ''}` }));
    if (targets.length === 0) {
        const add = await vscode.window.showInformationMessage('QCLR: no targets yet.', 'Add Target');
        if (add) await addTarget();
        return;
    }
    const pick = await vscode.window.showQuickPick(targets, { title: 'QCLR: Set Default Target', placeHolder: 'The target dotnet run and F5 use by default' });
    if (!pick) return;
    const d = await dotnet(['exec', tool, 'target', 'default', pick.label]);
    if (d.code !== 0) void vscode.window.showErrorMessage(`QCLR: ${errorText(d)}`);
    else void vscode.window.showInformationMessage(`QCLR: ${pick.label} is the default target.`);
}

function activate(context) {
    state = context.workspaceState;
    output = vscode.window.createOutputChannel('QCLR');
    context.subscriptions.push(
        output,
        // F5 without VS Code's debugger picker (which lists the C# extension's debugger first): the folder's qclr launch
        // configurations if it has any, else one the provider above fills in (or hands to the QNX Toolkit for netrt1.0)
        vscode.commands.registerCommand('qclr.debugOnQnx', async () => {
            const editor = vscode.window.activeTextEditor;
            const folder = (editor && vscode.workspace.getWorkspaceFolder(editor.document.uri)) ?? vscode.workspace.workspaceFolders?.[0];
            // the folder's own launch.json only: startDebugging(folder, name) finds no user or .code-workspace one
            const launches = ((folder && vscode.workspace.getConfiguration('launch', folder.uri).inspect('configurations')?.workspaceFolderValue) ?? [])
                .filter(c => c && c.type === TYPE && c.request === 'launch' && typeof c.name === 'string');
            const name = launches.length > 1
                ? (await vscode.window.showQuickPick(launches.map(c => c.name), { placeHolder: 'QCLR: debug which launch configuration?' }))
                : launches[0]?.name;
            if (launches.length > 1 && !name) return;
            await vscode.debug.startDebugging(folder, name ?? { type: TYPE, request: 'launch', name: 'QCLR: debug on QNX' });
        }),
        vscode.commands.registerCommand('qclr.addTarget', addTarget),
        vscode.commands.registerCommand('qclr.setDefaultTarget', setDefaultTarget),
        vscode.tasks.registerTaskProvider(TYPE, taskProvider),
        vscode.commands.registerCommand('qclr.forgetTier0Target', async () => {
            const keys = state.keys().filter(k => k.startsWith('tier0:'));
            await Promise.all(keys.map(k => state.update(k, undefined)));
            void vscode.window.showInformationMessage(keys.length
                ? 'QCLR: the next Tier 0 debug session asks for its target again.' : 'QCLR: no Tier 0 debug target was saved.');
        }),
        vscode.debug.registerDebugConfigurationProvider(TYPE, provider, vscode.DebugConfigurationProviderTriggerKind.Initial),
        // Run and Debug's list: one entry per project found (none when there are none)
        vscode.debug.registerDebugConfigurationProvider(TYPE, {
            provideDebugConfigurations: async folder => (await programs(folder)).map(p => launch(folder, p))
        }, vscode.DebugConfigurationProviderTriggerKind.Dynamic));
}

function deactivate() { }

module.exports = { activate, deactivate };
