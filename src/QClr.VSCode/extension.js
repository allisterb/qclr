// QCLR Debugger (tasks 0013, 0014): fills in a launch configuration's project, so F5 works in a folder without a
// launch.json, offers one configuration per project in Run and Debug's list, and makes relative paths absolute. Plain
// JavaScript on VS Code's own API: no packages and no build step. The debugging itself is the qclr-debug adapter (bin/),
// which VS Code runs with dotnet.
'use strict';

const path = require('path');
const vscode = require('vscode');

const TYPE = 'qclr';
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
        const found = await projects(folder);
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
        const found = await projects(folder);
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
    // project, an attach's tokenFile and symbols folders (task 0014)
    resolveDebugConfigurationWithSubstitutedVariables(folder, config) {
        if (!folder) return config;
        const absolute = p =>
            typeof p === 'string' && p && !path.isAbsolute(p) ? path.resolve(folder.uri.fsPath, p) : p;
        if (config.request === 'launch') return { ...config, project: absolute(config.project) };
        return {
            ...config,
            ...(config.tokenFile !== undefined && { tokenFile: absolute(config.tokenFile) }),
            ...(Array.isArray(config.symbols) && { symbols: config.symbols.map(absolute) })
        };
    }
};

function activate(context) {
    context.subscriptions.push(
        vscode.debug.registerDebugConfigurationProvider(TYPE, provider, vscode.DebugConfigurationProviderTriggerKind.Initial),
        // Run and Debug's list: one entry per project found (none when there are none)
        vscode.debug.registerDebugConfigurationProvider(TYPE, {
            provideDebugConfigurations: async folder => (await projects(folder)).map(p => launch(folder, p))
        }, vscode.DebugConfigurationProviderTriggerKind.Dynamic));
}

function deactivate() { }

module.exports = { activate, deactivate };
