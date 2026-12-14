# Changelog

## 0.2.2 (preview)

Goes with QClr.Sdk 0.2.2-preview.

- GC traces for Mono programs: `"trace": true` in a launch configuration records every garbage-collection pause of the
  run (EventPipe in file mode on the target; no diagnostic port or extra tools), and when the program ends the GC
  pauses panel opens: a timeline, p50/p99/max, total pause time and the share of the run, and every pause in a table.
  **QCLR: Open Trace** opens a saved trace (`.trace.json`); the `qclr.trace.openPanel` setting turns off opening the
  panel after a run. Needs QClr.Sdk 0.2.2-preview, whose `qclr-run` has `--trace`.

## 0.2.1 (preview)

Goes with QClr.Sdk 0.2.1-preview.

- F5 and Ctrl+F5 in a folder with a `QClr.Sdk` project run "QCLR: Debug on QNX" (with or without the debugger), so the
  C# extension's desktop `launch.json` ("required assets to build and debug") can't take over. The new `qclr.handleF5`
  setting turns it off; other folders of a multi-root workspace keep VS Code's F5.
- The extension now activates in any workspace with a `.csproj`, to find out whether it holds a `QClr.Sdk` project.
- Fixed: F5 without a `launch.json` in a folder with no `QClr.Sdk` project no longer runs a project on QNX; it offers
  VS Code's debugger list instead.
- The README shows the per-project `.vscode/settings.json` that turns the C# extension's assets offer off.
- Password logins: "QCLR: Add Target" offers a password or an SSH key, and its user is `qnxuser` (the user of QNX's
  quick start images) by default. A password is kept in VS Code's secret storage, never in the targets file, and F5
  passes it to `qclr-run`; left empty for `qnxuser` or `root`, QNX's default password is used, with a warning on each
  run. A
  target without `identity` needs a QClr.Sdk whose `qclr-run` has password logins (0.2.1-preview).
- A new target's folder on the QNX machine is `/tmp/qclr-<user>`, or `/tmp/qclr` for root, since each user's folder
  is private to them. "QCLR: Add Target" moves an existing non-root target off `/tmp/qclr`; the next run uploads its
  runtime again, and the old folder goes at the target's next reboot (or with `qclr-run clean --all` as its owner).

## 0.2.0 (preview)

Goes with QClr.Sdk 0.2.0-preview.


- A project's own targets: a `qclr.targets.json` in the project's folder or above it is used instead of your
  per-user targets file, by F5, "QCLR: Add Target" and "QCLR: Set Default Target". `dotnet run` and F5's build use it
  from QClr.Sdk 0.2.0-preview (0.1.0-preview ignores it and reports QCLR1040 if you have no per-user targets file). A
  project's `QClrTargetsFile` property is honoured too.
- Tier 0 debugging offers your QCLR targets as the target to debug on, through their `qconn` port, and takes the CPU
  from the one you pick. It remembers the target by name and reads its host, port and CPU from the targets file on each
  F5, so editing the target there is enough.
- "QCLR: Edit Targets File" opens the project's targets file, or creates one from a commented template.
  - Targets files may hold comments, from QClr.Sdk 0.2.0-preview (0.1.0-preview's qclr-run doesn't read them).
  - Targets files get a JSON schema, so the editor describes and checks each property.
- "QCLR: Add Target" keeps a replaced target's `root` (with QClr.Sdk 0.2.0-preview).
- The README has a command list, the attach properties and a troubleshooting table.
- Fixed: the "Starting … on QNX" notification stayed up after a launch failed before the program started (for example
  on a target's unknown host key).

## 0.1.0 (preview)

The first Marketplace release, as **QCLR Toolkit**.

- F5 on a Tier 0 (`netrt1.0`) project builds it and hands the session to QNX's QNX Toolkit, which debugs it with the
  QNX SDP's GDB. The first F5 asks for the target and its CPU.
- A `qclr: build <project>` task for each project, so Tier 0 debugging needs no `tasks.json`.
- The "QCLR: Forget the Tier 0 Debug Target" command.
- "QCLR: Add Target" and "QCLR: Set Default Target": add a QNX target (checking its host key with you) and choose the
  default, without the command line.
- "QCLR: Debug on QNX": starts debugging without VS Code's debugger picker, using the folder's `qclr` launch
  configuration when it has one.
- F5 offers only programs, not libraries, when it asks which project to debug.
- Mono (`net10.0`) and nanoCLR (`netnano1.0`) debugging
