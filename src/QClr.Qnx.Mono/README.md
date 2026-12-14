# QClr.Qnx

QNX for C# programs on [QCLR](https://github.com/allisterb/qclr)'s Mono runtime (`net10.0` projects on `QClr.Sdk`):

- **Message passing:** `Channel` (create, optionally under a name in `/dev/name/local/`, and receive messages and
  pulses as events), `Connection` (open a channel by name or by process and channel ID; send a message and wait for the
  reply, or send a pulse), `ReceivedMessage` (reply, or fail the sender with an errno).
- **Devices:** `I2cDevice` (QNX's I2C resource manager, `/dev/i2cN`) and `GpioPin` (Raspberry Pi GPIO).
- **Diagnostics:** `RealTimeDiagnostics` (each thread's state, priorities, scheduling policy, CPU and CPU time),
  `IpcDiagnostics` (the receive bridge's counters and clock) and `QnxException` (the failed call and its errno).
- **Scheduling (Mono only):** `Scheduling` sets the calling thread's policy and priority (`Set(SchedulingPolicy.Fifo,
  20)`, round robin, or `SetSporadic` with a budget and period) and pins it to CPUs (`Pin`). .NET's `Thread.Priority`
  only moves a thread a little around the process's priority. Native threads created afterwards inherit the setting;
  a managed `Thread` inherits the policy but not the priority, so call it there too.

QCLR's nanoCLR runtime (`netnano1.0`) has the same API apart from `Scheduling`, built from the QCLR repository's
`src/QClr.Qnx`; this package is the Mono build only.

```csharp
using QClr.Qnx;

// a server: receive messages under a name and reply
using var channel = Channel.Create("echo");
channel.MessageReceived += (ch, message) => message.Reply(message.Data);
channel.Start();

// a client, in this or another process
using var connection = Connection.Open("echo");
var reply = new byte[64];
int status = connection.Send(System.Text.Encoding.UTF8.GetBytes("hello"), reply);  // the reply's bytes fill reply
```

`Channel`'s receive thread raises the events in arrival order. A message with no handler fails with `ENOSYS`, and one
whose handler throws before replying fails with `EIO`. A message's first two bytes, read as a little-endian number,
must not be 0–511: QNX reserves those types for system messages, which never reach the handler (most fail with
`ENOSYS`; type 256, a connect, gets an empty reply). Device access needs the permissions of the device files the
program opens (usually root for `/dev/i2c*` and GPIO).

Runs only on QNX 8 under QCLR's Mono runtime (`QClr.Runtime.Mono.Qnx`, which `QClr.Sdk` deploys): it calls QNX's
libc. MIT licence.
