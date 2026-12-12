# Changelog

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
