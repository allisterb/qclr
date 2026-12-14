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
const gcTrace = require('./gcTrace');

const TYPE = 'qclr';
const QNX_TOOLKIT = 'qnx.qnx-vscode';
const SETUP_URL = 'https://github.com/allisterb/qclr/blob/master/src/QClr.VSCode/README.md#tier-0-netrt10';
const ARCHES = ['x86_64', 'aarch64'];
const QCONN_PORT = 8000;  // qclr-run's default qconnPort (Target.DefaultQconnPort)
const MSBUILD_TIMEOUT_MS = 120000;
let state;  // the extension context's workspaceState: the Tier 0 target per project
// passwords of targets without an SSH key ("QCLR: Add Target"), in VS Code's secret storage (the OS keychain), never in
// a targets file; a launch passes its target's to the adapter as QCLR_SSH_PASSWORD, which qclr-run reads
let secrets;
const PASSWORD_VARIABLE = 'QCLR_SSH_PASSWORD';  // qclr-run's TargetSession.PasswordVariable
// qclr-run's PasswordTargetVariable: the user@host:port (LoginName) the password is for; qclr-run sends it to no other
const PASSWORD_FOR_VARIABLE = 'QCLR_SSH_PASSWORD_FOR';
const PASSWORD_KEY_PREFIX = 'password:';
const DEFAULT_USER = 'qnxuser';  // qclr-run's Target.DefaultUser: QNX's quick start images log in as qnxuser/qnxuser
// qclr-run's TargetSession.HasDefaultPassword: users whose password, by QNX's default, is their name
const DEFAULT_PASSWORD_USERS = [DEFAULT_USER, 'root'];
const loginName = (user, host, port) => `${user}@${host}:${port}`;
const passwordKey = (user, host, port) => PASSWORD_KEY_PREFIX + loginName(user, host, port);
// build output and vendored trees (a checkout's ext/ can hold thousands of projects)
const EXCLUDE = '**/{bin,obj,node_modules,.git,ext,reference}/**';
const MAX_PROJECTS = 2000;
// a project that uses QClr.Sdk: <Project Sdk="QClr.Sdk[/version]"> or <Sdk Name="QClr.Sdk" .../>
const USES_SDK = /\bSdk\s*=\s*"QClr\.Sdk[/"]|<Sdk\s+Name\s*=\s*"QClr\.Sdk"/;

/** The workspace folder's (or every folder's) .csproj files, and those of them that use QClr.Sdk. */
async function scan(folder, warn = true) {
    const pattern = folder ? new vscode.RelativePattern(folder, '**/*.csproj') : '**/*.csproj';
    const found = await vscode.workspace.findFiles(pattern, EXCLUDE, MAX_PROJECTS);
    if (warn && found.length === MAX_PROJECTS) {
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
    return { all, qclr };
}

/** The workspace folder's (or every folder's) .csproj files that use QClr.Sdk; all of them if none does. */
async function projects(folder) {
    const { all, qclr } = await scan(folder);
    return qclr.length > 0 ? qclr : all;
}

// F5 and Ctrl+F5 run "QCLR: Debug on QNX" (package.json's keybindings) while this context key is true: some open folder
// has a QClr.Sdk project, so a C# extension launch.json (its "required assets") can't send a QCLR app to the desktop
const HAS_PROJECT = 'qclr.hasProject';
let refreshTimer;
let refreshRun = 0;
let qclrFolders = new Set();  // the workspace folders (uri strings) with a QClr.Sdk project, as of the last refresh

async function refreshHasProject() {
    const run = ++refreshRun;
    const found = new Set();
    for (const f of vscode.workspace.workspaceFolders ?? []) {
        if ((await scan(f, false)).qclr.length > 0) found.add(f.uri.toString());
    }
    if (run !== refreshRun) return;  // a newer refresh started meanwhile: it decides
    qclrFolders = found;
    await vscode.commands.executeCommand('setContext', HAS_PROJECT, found.size > 0);
}

/** Recomputes the context key once project files settle (a restore or a git checkout touches many at once). */
function scheduleRefresh() {
    clearTimeout(refreshTimer);
    refreshTimer = setTimeout(() => void refreshHasProject(), 1000);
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
            // no launch.json: VS Code picked this debugger for a C# file. Only a folder with a QClr.Sdk project is ours;
            // anything else gets VS Code's debugger list instead of a run on QNX
            if (!folder || (await scan(folder, false)).qclr.length === 0) {
                const pick = await vscode.window.showInformationMessage(
                    `QCLR: ${folder ? folder.name : 'this workspace'} has no QClr.Sdk project, so it isn't debugged on QNX.`,
                    'Choose Debugger');
                if (pick) await vscode.commands.executeCommand('workbench.action.debug.selectandstart');
                return undefined;
            }
            // Ctrl+F5's noDebug is kept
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
            const projectDir = typeof resolved.project === 'string' ? path.dirname(resolved.project) : folder?.uri.fsPath;
            let file = targetsFile(projectDir);
            // the project's QClrTargetsFile, asked of MSBuild only when the file found here is missing
            if (!resolved.target && !process.env.QCLR_TARGET && !isFile(file) && typeof resolved.project === 'string') {
                file = await projectTargetsFile(resolved.project) ?? file;
            }
            if (!resolved.target && !process.env.QCLR_TARGET && !isFile(file)) {
                // qclr-run would stop with QCLR1040; offer the way out instead
                const add = await vscode.window.showWarningMessage(
                    'QCLR: no QNX target yet. Add the target to run on (its address, user and login)?', { modal: true }, 'Add Target');
                if (add) await addTarget(projectDir, file);
                if (!isFile(file)) return undefined;
            }
            // which kept password the adapter gets (createDebugAdapterDescriptor): the named target's, else the default's;
            // a project's QClrTarget isn't seen here
            const name = resolved.target || process.env.QCLR_TARGET;
            const entries = qconnTargets(file);
            const t = name ? entries.find(e => e.name.toLowerCase() === String(name).toLowerCase()) : entries.find(e => e.isDefault);
            return t?.usesPassword ? { ...resolved, qclrPasswordKey: passwordKey(t.user, t.host, t.port) } : resolved;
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
 * TargetName, QClrArch, QClrTargetsFile. null if dotnet can't evaluate the project. */
function evaluate(project, framework) {
    const args = ['msbuild', project, '-nologo', '-p:Configuration=Debug', ...(framework ? [`-p:TargetFramework=${framework}`] : []),
        '-getProperty:TargetFramework', '-getProperty:TargetFrameworks', '-getProperty:TargetDir', '-getProperty:TargetName',
        '-getProperty:QClrArch', '-getProperty:QClrTargetsFile'];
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
    return {
        framework: named, targetDir: p.TargetDir, targetName: p.TargetName, built,
        targetsFile: p.QClrTargetsFile ? path.resolve(path.dirname(project), p.QClrTargetsFile) : undefined
    };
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
 * workspace, else asked (and saved). A QCLR target is saved by name, and its host, qconnPort and CPU are read from the
 * targets file on each launch. */
async function tier0Target(config, info) {
    const key = `tier0:${config.project}`;
    let saved = state.get(key) ?? {};
    const file = info.targetsFile || targetsFile(path.dirname(config.project));
    const known = !config.qnxTarget && saved.name ? readQconnTargets(file) : undefined;
    if (known === null) {
        // kept: the file may be half edited
        void vscode.window.showErrorMessage(`QCLR: couldn't read the Tier 0 target ${saved.name} from ${file}: fix the file's JSON and press F5 again.`);
        return undefined;
    }
    const named = known?.find(t => t.name === saved.name);
    if (known && !named) {
        void vscode.window.showWarningMessage(`QCLR: the Tier 0 target ${saved.name} isn't in ${file} (with a host the QNX Toolkit can reach): choose another.`);
        await state.update(key, undefined);
        saved = {};
    }
    let target = config.qnxTarget ?? (named ? `${named.host}:${named.qconnPort}` : saved.target);
    let arch = config.arch ?? named?.arch ?? saved.arch ?? (info.built.length === 1 ? info.built[0] : undefined);
    const ask = { target: !target, arch: !arch };
    let archFrom = config.arch ? '"arch" in launch.json' : named ? `${named.name}'s CPU in ${file}` : 'the saved CPU';
    let pickedName;
    if (ask.target) {
        const picked = await pickTier0Target(config.project, info);
        if (!picked) return undefined;
        target = picked.target;
        pickedName = picked.name;
        // a QCLR target knows its CPU, over a single built architecture or a saved one; launch.json's "arch" still wins
        if (picked.arch && config.arch == null) {
            arch = picked.arch;
            ask.arch = false;  // read from the targets file each time
            archFrom = `${picked.name}'s CPU in ${picked.file}`;
        }
    }
    if (!arch) {
        arch = (await vscode.window.showQuickPick(info.built.map(a => ({ label: a })), {
            title: `QCLR: the CPU of ${target}`,
            placeHolder: 'The QNX Toolkit doesn\'t check it: a program for the wrong CPU fails with "Exec format error"',
            ignoreFocusOut: true
        }))?.label;
        if (!arch) return undefined;
    }
    if (!info.built.includes(arch)) {
        void vscode.window.showErrorMessage(`QCLR: the target's CPU is ${arch} (from ${archFrom}), but ${info.targetName} is built for ${info.built.join(' and ')} (QClrArch). Build for ${arch} too, or change "arch" in launch.json, or run "QCLR: Forget the Tier 0 Debug Target" to choose again.`);
        return undefined;
    }
    // only what was asked is saved: a value from launch.json stays there, and a QCLR target's address and CPU in its file
    if (pickedName) {
        await state.update(key, { name: pickedName, ...(ask.arch ? { arch } : {}) });
    } else if (ask.target || ask.arch) {
        await state.update(key, { ...saved, ...(ask.target ? { target } : {}), ...(ask.arch ? { arch } : {}) });
    }
    return { target, arch };
}

/** Asks for a Tier 0 debug target: one of the project's QCLR targets (host:qconnPort, with its CPU), the QNX Toolkit's
 * default target, or one typed in. { target, arch? }, or undefined if cancelled. */
async function pickTier0Target(project, info) {
    const file = info.targetsFile || targetsFile(path.dirname(project));
    const fromProject = path.basename(file).toLowerCase() === PROJECT_TARGETS;
    const toolkitDefault = vscode.workspace.getConfiguration('qnx').get('targets.defaultTarget');
    const other = { label: '$(edit) Another target...', description: 'a QNX Targets name or host:8000' };
    const items = [
        ...qconnTargets(file).map(t => ({
            label: t.name, description: `${t.host}:${t.qconnPort}  ${t.arch}${t.isDefault ? '  (default)' : ''}`,
            detail: `QCLR target from ${fromProject ? 'the project\'s file ' : ''}${file}`,
            target: `${t.host}:${t.qconnPort}`, arch: t.arch, name: t.name, file
        })),
        ...(typeof toolkitDefault === 'string' && toolkitDefault.trim()
            ? [{ label: toolkitDefault.trim(), description: 'QNX Toolkit default target', target: toolkitDefault.trim() }] : []),
        other
    ];
    const title = `QCLR: debug ${info.targetName} (Tier 0) with the QNX Toolkit`;
    const pick = items.length === 1 ? other : await vscode.window.showQuickPick(items, {
        title, ignoreFocusOut: true,
        placeHolder: 'The target to debug on, through its qconn. Saved for this project; "QCLR: Forget the Tier 0 Debug Target" asks again.'
    });
    if (!pick) return undefined;
    if (pick !== other) return { target: pick.target, arch: pick.arch, name: pick.name, file: pick.file };
    const typed = await vscode.window.showInputBox({
        title,
        prompt: 'The target to debug on: a QNX Targets name (QNX Toolkit) or host:8000. Saved for this project; "QCLR: Forget the Tier 0 Debug Target" asks again.',
        ignoreFocusOut: true,
        validateInput: v => v.trim() ? undefined : 'A target name or host:8000'
    });
    return typed ? { target: typed.trim() } : undefined;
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

/** Runs dotnet with the arguments (no shell) and returns { code, stdout, stderr }; the run is logged to the QCLR channel
 * (the arguments and output, never <extraEnv>, which can hold a password). */
function dotnet(args, cwd, extraEnv = {}) {
    const env = { ...process.env, DOTNET_CLI_UI_LANGUAGE: 'en', DOTNET_NOLOGO: '1', DOTNET_SKIP_FIRST_TIME_EXPERIENCE: '1', ...extraEnv };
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

const PROJECT_TARGETS = 'qclr.targets.json';

/** A file, not a folder (as qclr-run's File.Exists and MSBuild's GetDirectoryNameOfFileAbove see it). */
const isFile = file => !!file && fs.statSync(file, { throwIfNoEntry: false })?.isFile();

/** The project's QClrTargetsFile (QClr.Sdk's default is the nearest qclr.targets.json), absolute; undefined if it is
 * empty or dotnet can't evaluate the project. */
function projectTargetsFile(project) {
    const env = { ...process.env, DOTNET_CLI_UI_LANGUAGE: 'en', DOTNET_NOLOGO: '1', DOTNET_SKIP_FIRST_TIME_EXPERIENCE: '1' };
    return new Promise(resolve => execFile('dotnet', ['msbuild', project, '-nologo', '-getProperty:QClrTargetsFile'],
        { cwd: path.dirname(project), timeout: MSBUILD_TIMEOUT_MS, windowsHide: true, env },
        (error, stdout) => {
            const value = error ? '' : String(stdout).trim();
            resolve(value ? path.resolve(path.dirname(project), value) : undefined);
        }));
}

/** The targets file for a folder, as qclr-run and QClr.Sdk find it (src/QClr.Run/Targets.cs): QCLR_TARGETS_FILE, else
 * the nearest qclr.targets.json in the folder or above it, else %APPDATA%\QClr\targets.json on Windows and
 * ~/.config/qclr/targets.json elsewhere. */
function targetsFile(start) {
    if (process.env.QCLR_TARGETS_FILE) return process.env.QCLR_TARGETS_FILE;
    for (let dir = start && path.resolve(start); dir; dir = path.dirname(dir) === dir ? undefined : path.dirname(dir)) {
        const file = path.join(dir, PROJECT_TARGETS);
        if (isFile(file)) return file;
    }
    return process.platform === 'win32'
        ? path.join(process.env.APPDATA ?? path.join(os.homedir(), 'AppData', 'Roaming'), 'QClr', 'targets.json')
        : path.join(os.homedir(), '.config', 'qclr', 'targets.json');
}

/** JSONC as JSON, as qclr-run reads it (System.Text.Json, comments skipped, trailing commas allowed): // and block
 * comments become white space and a comma before ']' or '}' is dropped, outside strings only. An unterminated block
 * comment is left in, so JSON.parse fails as qclr-run does. */
function withoutComments(text) {
    // the end of the comment at i, or -1 if none starts there (or it's unterminated)
    const commentEnd = i => {
        if (text[i] !== '/') return -1;
        if (text[i + 1] === '/') {
            const end = text.indexOf('\n', i);
            return end < 0 ? text.length : end;
        }
        if (text[i + 1] === '*') {
            const end = text.indexOf('*/', i + 2);
            return end < 0 ? -1 : end + 2;
        }
        return -1;
    };
    let out = '';
    for (let i = 0; i < text.length;) {
        const c = text[i];
        if (c === '"') {
            const start = i;
            for (i++; i < text.length && text[i] !== '"'; i++) {
                if (text[i] === '\\') i++;
            }
            out += text.slice(start, ++i);
            continue;
        }
        const end = commentEnd(i);
        if (end >= 0) {
            out += ' ';
            i = end;
            continue;
        }
        if (c === ',') {
            // a trailing comma: only white space and comments before ']' or '}'
            let j = i + 1;
            for (;;) {
                while (j < text.length && /\s/.test(text[j])) j++;
                const after = commentEnd(j);
                if (after < 0) break;
                j = after;
            }
            // not right after '[', '{' or another comma: [ ,] and {,} stay invalid, as in qclr-run
            if ((text[j] === ']' || text[j] === '}') && !/[[{,]$/.test(out.trimEnd())) {
                i++;
                continue;
            }
        }
        out += c;
        i++;
    }
    return out;
}

/** The folder the target commands work for, as F5 and the build would for that project: the active editor's file's
 * folder when it is in the workspace, else the first workspace folder. */
function commandFolder() {
    const uri = vscode.window.activeTextEditor?.document.uri;
    return uri?.scheme === 'file' && vscode.workspace.getWorkspaceFolder(uri)
        ? path.dirname(uri.fsPath) : vscode.workspace.workspaceFolders?.[0]?.uri.fsPath;
}

/** A targets file's entries the QNX Toolkit can reach (host:qconnPort): [] if it is missing or unreadable. IPv6
 * addresses are left out, since host:port can't carry them. */
const qconnTargets = file => readQconnTargets(file) ?? [];

/** As qconnTargets, but null when the file exists and can't be read or parsed (perhaps half edited); [] if missing. */
function readQconnTargets(file) {
    try {
        // a stat error other than ENOENT (ENOTDIR, EACCES) throws, so counts as unreadable
        if (!isFile(file)) return [];
        // trimStart drops a byte order mark too (U+FEFF is JavaScript white space); comments and trailing commas are
        // allowed, as qclr-run allows them
        const doc = JSON.parse(withoutComments(fs.readFileSync(file, 'utf8').trimStart()));
        return (Array.isArray(doc.targets) ? doc.targets : [])
            .filter(t => t && typeof t.name === 'string' && typeof t.host === 'string' && /^[A-Za-z0-9._-]+$/.test(t.host))
            .map(t => ({
                name: t.name, host: t.host, isDefault: t.default === true,
                // as qclr-run reads them: for the password a launch passes (passwordKey)
                user: typeof t.user === 'string' ? t.user : DEFAULT_USER,
                port: Number.isInteger(t.port) ? t.port : 22,
                usesPassword: typeof t.identity !== 'string' || !t.identity.trim(),
                qconnPort: Number.isInteger(t.qconnPort) && t.qconnPort >= 1 && t.qconnPort <= 65535 ? t.qconnPort : QCONN_PORT,
                arch: ARCHES.includes(t.arch) ? t.arch : 'x86_64'
            }));
    } catch {
        return null;
    }
}

/** qclr-run's error lines (its "... error QCLRnnnn: ..." canonical form), for a message. */
const errorText = r => (r.stderr.trim() || r.stdout.trim()).split(/\r?\n/).filter(Boolean).slice(-3).join(' ');

/** "QCLR: Add Target": into <file>, else the targets file for <start> (a project's folder; default: commandFolder()). */
async function addTarget(start = commandFolder(), file = targetsFile(start)) {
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
    const user = await ask('user', 'The user qclr-run logs in as (its apps go in /tmp/qclr-<user> on the target, /tmp/qclr for root, unless the targets file says otherwise)',
        // as qclr-run's RemoteShell.Name allows
        { value: DEFAULT_USER, validateInput: v => /^(?!-)(?!\.\.?$)[A-Za-z0-9._+-]+$/.test(v) ? undefined : 'A user name' });
    if (!user) return;
    const hasDefault = DEFAULT_PASSWORD_USERS.includes(user);
    const login = await vscode.window.showQuickPick([
        { label: '$(lock) Password', description: hasDefault ? `QNX's quick start images: ${user}` : '', password: true },
        { label: '$(key) SSH key', description: 'a private key file without a passphrase' }
    ], { title: 'QCLR: Add Target — how qclr-run logs in', ignoreFocusOut: true });
    if (!login) return;
    let key, password;
    if (login.password) {
        const where = 'Kept in VS Code\'s secret storage, not in the targets file.';
        password = await ask('password', hasDefault
            ? `${user}'s password on the target; leave it empty for QNX's default (${user}). ${where}` : `${user}'s password on the target. ${where}`,
            { password: true, validateInput: v => v || hasDefault ? undefined : 'A password' });
        if (password === undefined) return;
    } else {
        key = (await vscode.window.showOpenDialog({
            title: 'QCLR: Add Target — the SSH private key (no passphrase) that logs in to the target',
            defaultUri: vscode.Uri.file(path.join(os.homedir(), '.ssh')), canSelectMany: false, openLabel: 'Use this key'
        }))?.[0]?.fsPath;
        if (!key) return;
    }
    output.appendLine(`qclr-run: ${tool}`);
    const existing = await dotnet(['exec', tool, 'target', 'list', '--targets-file', file]);
    if (existing.code === 0 && existing.stdout.split(/\r?\n/).some(l => l.slice(2).split(/\s+/)[0] === name)) {
        const replace = await vscode.window.showWarningMessage(`QCLR: a target named ${name} exists. Replace it?`, { modal: true }, 'Replace');
        if (!replace) return;
    }

    const args = ['exec', tool, 'target', 'add', name, '--host', host, '--user', user, ...(key ? ['--identity', key] : []),
        ...(port ? ['--port', port] : []), '--targets-file', file];
    // an empty password is qclr-run's default one, even if this process has QCLR_SSH_PASSWORD
    const env = key ? {} : { [PASSWORD_VARIABLE]: password, [PASSWORD_FOR_VARIABLE]: loginName(user, host, port ? Number(port) : 22) };
    const run = extra => vscode.window.withProgress(
        { location: vscode.ProgressLocation.Notification, title: `QCLR: connecting to ${address}` }, () => dotnet([...args, ...extra], undefined, env));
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
    // a key or the default password leaves nothing to keep (and drops a password kept before)
    const secret = passwordKey(user, host, port ? Number(port) : 22);
    await (password ? secrets.store(secret, password) : secrets.delete(secret));
    const line = r.stdout.split(/\r?\n/).find(l => l.startsWith('target ')) ?? `target ${name} added`;
    void vscode.window.showInformationMessage(`QCLR: ${line}${login.password && !password ? ' (QNX\'s default password: set up an SSH key for anything but a dev board)' : ''}`);
}

/** The folder of the project the active editor's file belongs to: the nearest folder with a .csproj, from the file's
 * folder up to its workspace folder; else commandFolder(). */
function projectFolder() {
    const uri = vscode.window.activeTextEditor?.document.uri;
    const workspace = uri?.scheme === 'file' ? vscode.workspace.getWorkspaceFolder(uri) : undefined;
    if (workspace) {
        const top = workspace.uri.fsPath;
        for (let dir = path.dirname(uri.fsPath); ; dir = path.dirname(dir)) {
            try {
                if (fs.readdirSync(dir).some(f => f.toLowerCase().endsWith('.csproj'))) return dir;
            } catch {
                break;
            }
            if (path.relative(top, dir) === '' || path.dirname(dir) === dir) break;
        }
    }
    return commandFolder();
}

/** "QCLR: Edit Targets File": opens the targets file the current project uses. With QCLR_TARGETS_FILE set, only that
 * file (created if missing). Otherwise a project's qclr.targets.json opens directly; without one, it offers to create
 * one for this project from the commented template, or to open (creating if missing) the per-user file. A created
 * per-user or QCLR_TARGETS_FILE file is plain JSON, which every qclr-run reads (QClr.Sdk 0.1.0-preview's rejects
 * comments); a project file is only read by later SDKs, which accept them. */
async function editTargets(context) {
    const title = 'QCLR: Edit Targets File';
    const folder = projectFolder();
    const resolved = targetsFile(folder);
    let target;
    if (process.env.QCLR_TARGETS_FILE || path.basename(resolved).toLowerCase() === PROJECT_TARGETS) {
        target = { file: resolved, commented: false };
        if (!isFile(resolved)) {
            const create = await vscode.window.showQuickPick([{ label: `$(new-file) Create ${resolved}`, description: 'QCLR_TARGETS_FILE' }],
                { title, placeHolder: 'QCLR_TARGETS_FILE names a file that doesn\'t exist yet' });
            if (!create) return;
        }
    } else {
        const items = [
            ...(folder ? [{ label: '$(new-file) Create qclr.targets.json for this project', description: folder,
                detail: 'Used instead of your per-user file for the projects in this folder and below (needs QClr.Sdk 0.2.0-preview or later). Keep it out of source control.',
                file: path.join(folder, PROJECT_TARGETS), commented: true }] : []),
            { label: `$(home) ${isFile(resolved) ? 'Open' : 'Create'} your per-user targets file`, description: resolved,
                detail: 'Used by every project without a qclr.targets.json of its own.', file: resolved, commented: false }
        ];
        target = await vscode.window.showQuickPick(items, { title, placeHolder: 'This project has no qclr.targets.json of its own' });
        if (!target) return;
    }

    if (!isFile(target.file)) {
        const template = fs.readFileSync(path.join(context.extensionPath, 'templates', 'targets.jsonc'), 'utf8');
        const text = target.commented ? template : JSON.stringify(JSON.parse(withoutComments(template)), null, 2) + '\n';
        try {
            fs.mkdirSync(path.dirname(target.file), { recursive: true });
            // 'wx': never overwrite; a file that appeared meanwhile is opened below
            fs.writeFileSync(target.file, text, { flag: 'wx' });
            output.appendLine(`created ${target.file} from the template`);
        } catch (e) {
            if (!(e.code === 'EEXIST' && isFile(target.file))) {
                void vscode.window.showErrorMessage(`QCLR: couldn't create ${target.file}: ${e.message}`);
                return;
            }
        }
    }
    await vscode.window.showTextDocument(await vscode.workspace.openTextDocument(vscode.Uri.file(target.file)));
}

async function setDefaultTarget() {
    const tool = await vscode.window.withProgress(
        { location: vscode.ProgressLocation.Window, title: 'QCLR: finding qclr-run' }, findQclrRun);
    if (!tool) return;
    const file = targetsFile(commandFolder());
    const r = await dotnet(['exec', tool, 'target', 'list', '--targets-file', file]);
    if (r.code !== 0) {
        void vscode.window.showErrorMessage(`QCLR: listing targets failed: ${errorText(r)}`);
        return;
    }
    // "* name   user@host:port  arch  root  qconn N" per target; "*" marks the default
    const targets = r.stdout.split(/\r?\n/).map(l => /^([* ]) (\S+)\s+(\S+)\s+(\S+)/.exec(l)).filter(Boolean)
        .map(m => ({ label: m[2], description: `${m[3]}  ${m[4]}${m[1] === '*' ? '  (default)' : ''}` }));
    if (targets.length === 0) {
        const add = await vscode.window.showInformationMessage(`QCLR: no targets in ${file} yet.`, 'Add Target');
        if (add) await addTarget();
        return;
    }
    const pick = await vscode.window.showQuickPick(targets, { title: 'QCLR: Set Default Target', placeHolder: `The target dotnet run and F5 use by default (${file})` });
    if (!pick) return;
    const d = await dotnet(['exec', tool, 'target', 'default', pick.label, '--targets-file', file]);
    if (d.code !== 0) void vscode.window.showErrorMessage(`QCLR: ${errorText(d)}`);
    else void vscode.window.showInformationMessage(`QCLR: ${pick.label} is the default target.`);
}

/** The adapter, as package.json declares it, with the launch's kept target password as QCLR_SSH_PASSWORD (inherited by
 * dotnet run and qclr-run). A QCLR_SSH_PASSWORD VS Code itself has wins. */
const adapterFactory = {
    async createDebugAdapterDescriptor(session, executable) {
        const key = session.configuration.qclrPasswordKey;
        const password = typeof key === 'string' && key.startsWith(PASSWORD_KEY_PREFIX) && !process.env[PASSWORD_VARIABLE]
            ? await secrets.get(key) : undefined;
        // bound to the target it was kept for: a project's QClrTarget may pick another, which then doesn't get it
        const env = { [PASSWORD_VARIABLE]: password, [PASSWORD_FOR_VARIABLE]: password && key.slice(PASSWORD_KEY_PREFIX.length) };
        return password && executable
            ? new vscode.DebugAdapterExecutable(executable.command, executable.args,
                { ...executable.options, env: { ...executable.options?.env, ...env } })
            : executable;
    }
};

function activate(context) {
    state = context.workspaceState;
    secrets = context.secrets;
    output = vscode.window.createOutputChannel('QCLR');
    context.subscriptions.push(
        output,
        // F5 without VS Code's debugger picker (which lists the C# extension's debugger first): the folder's qclr launch
        // configurations if it has any, else one the provider above fills in (or hands to the QNX Toolkit for netrt1.0)
        // args from F5 and Ctrl+F5 ({ keybinding: true, noDebug }): a folder without a QClr.Sdk project (another folder of
        // a multi-root workspace) gets VS Code's own Start Debugging or Run Without Debugging instead
        vscode.commands.registerCommand('qclr.debugOnQnx', async args => {
            const noDebug = args?.noDebug === true;
            const editor = vscode.window.activeTextEditor;
            const editorFolder = editor && vscode.workspace.getWorkspaceFolder(editor.document.uri);
            // no editor in a workspace folder: the first folder with a QClr.Sdk project
            const folder = editorFolder
                ?? vscode.workspace.workspaceFolders?.find(f => qclrFolders.has(f.uri.toString()))
                ?? vscode.workspace.workspaceFolders?.[0];
            if (args?.keybinding === true && (!folder || !qclrFolders.has(folder.uri.toString()))) {
                await vscode.commands.executeCommand(noDebug ? 'workbench.action.debug.run' : 'workbench.action.debug.start');
                return;
            }
            // the folder's own launch.json only: startDebugging(folder, name) finds no user or .code-workspace one
            const launches = ((folder && vscode.workspace.getConfiguration('launch', folder.uri).inspect('configurations')?.workspaceFolderValue) ?? [])
                .filter(c => c && c.type === TYPE && c.request === 'launch' && typeof c.name === 'string');
            const name = launches.length > 1
                ? (await vscode.window.showQuickPick(launches.map(c => c.name), { placeHolder: 'QCLR: debug which launch configuration?' }))
                : launches[0]?.name;
            if (launches.length > 1 && !name) return;
            await vscode.debug.startDebugging(folder, name ?? { type: TYPE, request: 'launch', name: 'QCLR: debug on QNX' }, { noDebug });
        }),
        vscode.commands.registerCommand('qclr.addTarget', () => addTarget()),
        vscode.commands.registerCommand('qclr.setDefaultTarget', setDefaultTarget),
        vscode.commands.registerCommand('qclr.editTargets', () => editTargets(context)),
        vscode.tasks.registerTaskProvider(TYPE, taskProvider),
        vscode.commands.registerCommand('qclr.forgetTier0Target', async () => {
            const keys = state.keys().filter(k => k.startsWith('tier0:'));
            await Promise.all(keys.map(k => state.update(k, undefined)));
            void vscode.window.showInformationMessage(keys.length
                ? 'QCLR: the next Tier 0 debug session asks for its target again.' : 'QCLR: no Tier 0 debug target was saved.');
        }),
        vscode.debug.registerDebugConfigurationProvider(TYPE, provider, vscode.DebugConfigurationProviderTriggerKind.Initial),
        vscode.debug.registerDebugAdapterDescriptorFactory(TYPE, adapterFactory),
        // GC traces (task 0027): qclr-run's "gc trace:" line opens the panel; the command opens a saved one
        vscode.debug.registerDebugAdapterTrackerFactory(TYPE, gcTrace.trackerFactory),
        vscode.commands.registerCommand('qclr.openGcTrace', gcTrace.pickAndOpen),
        // the F5 context key: now, and whenever a project file or the workspace's folders change
        (() => {
            const watcher = vscode.workspace.createFileSystemWatcher('**/*.csproj');
            watcher.onDidCreate(scheduleRefresh);
            watcher.onDidChange(scheduleRefresh);
            watcher.onDidDelete(scheduleRefresh);
            return watcher;
        })(),
        vscode.workspace.onDidChangeWorkspaceFolders(scheduleRefresh),
        { dispose: () => clearTimeout(refreshTimer) },
        // Run and Debug's list: one entry per project found (none when there are none)
        vscode.debug.registerDebugConfigurationProvider(TYPE, {
            provideDebugConfigurations: async folder => (await programs(folder)).map(p => launch(folder, p))
        }, vscode.DebugConfigurationProviderTriggerKind.Dynamic));
    void refreshHasProject();
}

function deactivate() { }

module.exports = { activate, deactivate };
