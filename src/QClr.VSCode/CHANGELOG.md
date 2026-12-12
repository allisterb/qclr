# Changelog

## 0.1.1 (preview)

- A project's own targets: a `qclr.targets.json` in the project's folder or above it is used instead of your
  per-user targets file, by F5, "QCLR: Add Target" and "QCLR: Set Default Target". `dotnet run` and F5's build use it
  only with the QClr.Sdk release that has this change (QClr.Sdk 0.1.0-preview ignores it and reports QCLR1040 if you
  have no per-user targets file). A project's `QClrTargetsFile` property is honoured too.
- Tier 0 debugging offers your QCLR targets as the target to debug on, through their `qconn` port, and takes the CPU
  from the one you pick.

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
