# Admin host: packet capture, and sending for test servers (design and test results, 2026-11-25; capture in production since 2026-12-10)

Follows [spawns, boats and rams](admin-host-spawns.md). A client test usually needs to see what the
client sends back, not only what the server sent. A capture records every packet one account sends
and receives, in both directions, for a set time. It keeps the packets in memory, where the tester
reads them with `packet.capture.get`.

The counterpart is `packet.send`: it sends a server packet with any opcode and body to an online
player. With a capture running, a tester can send an opcode that Core never sends and watch whether
the client answers, and with what. Any undecoded opcode can be tested this way, and so can a packet
layout before a client implements it.

A capture shows everything the player sends, including chat and whispers. In the lab test the
capture held `&say capturetest` as typed. Capture is part of `AdminHost.cs`, on the conditions in
[Telling the player](#telling-the-player): the shard's terms of use say that traffic may be logged
for diagnostics, and the player is told while a capture runs.

A crafted packet can crash or disconnect the client, so `packet.send` is in its own file,
[`server-scripts/admin-host-test/AdminHostPackets.cs`](../../server-scripts/admin-host-test/AdminHostPackets.cs),
which goes only on test servers.

## Telling the player

Players connect to a server someone else owns and runs. A shard that installs `AdminHost.cs` should
say so in its terms of use, including that their traffic may be logged for diagnostics or tests.
On top of that, the player is told while a capture of their account runs:

- when the capture starts, if they are in the world, else when they enter it: "Your connection is
  being logged by staff for diagnostics.", in the middle of the screen and in the system window;
- again at each world entry while it runs (a capture outlasts a relog);
- when it ends, if they are still in the world: "Diagnostic logging of your connection has ended."

The notice names nobody: "staff", not the actor's login. Each notice writes an audit line
(`packet.capture.notice`, with the capture id, account, character and `start` or `end`).

A capture started before login records the login and the character screen before the player can be
told; the terms of use cover that part.

`notify=false` skips the notices. It is meant for headless test clients, with nobody to read them;
the start's audit line records it, and `packet.capture.list` shows `notify` for each capture.

## How it fits into the host

The `packet.capture.*` ops are in `AdminHost.cs`. Core compiles every file in `scripts/` into one
assembly, so `AdminHostPackets.cs` is another part of `AdminHost`'s partial class. `AdminHost.cs`
declares two partial methods:

- `AddOps`, which it calls at startup before it listens;
- `StopExtras`, which it calls at shutdown.

Without the test-only file those calls compile to nothing; with it, `AddOps` registers `packet.send`.
The host logs a warning that names the test-only ops it loaded. An unknown op's error also lists
every op the host knows, so a client can tell whether `packet.send` is installed.

Install: copy `AdminHostPackets.cs` next to `AdminHost.cs` in the server's `scripts/` folder, then
restart. To remove it, delete the file and restart.

## Ops

| Op | Args | What it does |
|---|---|---|
| `packet.capture.start` | `name` (an online player) or `account`, optional `seconds` (60, 1 to 900), `max` (5000 lines, up to 20000), `notify` (true), `include` and `exclude` (opcode lists) | Starts a capture; returns its id (`c-` plus 8 hex digits), end time, and `noticeSent` (true if the player was in the world and told at once) |
| `packet.capture.get` | `id`, optional `from` (0), `limit` (500, up to 5000), `dir` (`C>S`, `S>C` or `EVT`), `opcode` (hex), `include` and `exclude` (opcode lists) | Packets from line `from` on, filtered, and `next` to continue from |
| `packet.capture.stop` | `id` | Stops it early; `changed: false` if it had already stopped |
| `packet.capture.list` | | Every stored capture, and whether Core is tracing at all (`traceOn`) |
| `packet.capture.delete` | `id`, or `all=true` | Stops and forgets it |
| `packet.send` (test servers only) | `name` (an online player), `opcode` (hex), optional `body` (hex, up to 4096 bytes), `udp`, `capture` (a capture id) | Sends one server packet; returns the opcode, its name if Core has one, the length and the transport |

Each packet comes back as `n`, `time`, `connection`, `dir`, `transport` (TCP or UDP), `opcode`,
`name`, `length` and `body` (hex). The name is Core's own (`eServerPackets` for S>C,
`eClientPackets` for C>S), such as `MovingObjectCreate` or `CommandHandler`. `EVT` lines are Core's
connection events, with `-` as the opcode and text as the body.

`opcode` is read as hex: `A1`, `0xA1` or `12`. `adminctl.py` sends `opcode=12` as the number 12, and
the op reads a number's digits as hex, so `opcode=12` means 0x12.

**Sending.** `packet.send` builds the packet as Core's own packet code does: a pooled
`GSTCPPacketOut` (or `GSUDPPacketOut` with `udp=true`) with the opcode, then the body bytes as given,
queued to the client. Core writes the size and encrypts it as any other packet, and doesn't remap
the opcode. With `udp=true` the packet goes the way Core sends its own UDP packets, over TCP when
the client has no UDP channel; the capture shows which was used. The body is hex digits, with
optional spaces and `0x`. A number is refused, because `adminctl.py` would have dropped its leading
zeros (`body=0012` arrives as 12); with `adminctl.py`, start the body with `0x`. With
`capture=<id>`, the send first adds an `EVT` line to that capture (`packet.send by <actor>: <opcode>,
<n> bytes`). The capture must be running on the same player's account. The reply to the packet
comes right after it in the capture. Each send writes an audit line with the opcode and body.

**Before login.** `account` need not be logged in, so a capture started first records the login. Core
labels a connection with its account only once the login is accepted. The capture starts at
`LoginGranted` (0x2A), and the login request, which carries the password, isn't in it. Core masks the
password and the encryption keys anyway.

**Limits.** At most 4 captures run at once and 8 are stored. When a 9th starts, the oldest finished
one is dropped; if none has finished, the start is refused. A finished capture is kept for an hour.
A capture that reaches `max` keeps counting the packets it drops (`dropped`).

**Choosing opcodes.** In a city about 89% of a capture is S>C `ObjectUpdate` (0xA1), and 5000 lines
fill in about 6 minutes. `exclude=A1` on `start` leaves those packets out: they aren't stored and
don't count toward `max`. `include` keeps only the opcodes listed. An entry is a hex opcode for both
directions (`A1`) or for one (`S>C:A1`, `C>S:A1`), because the same byte is a different packet in
each direction. A list is comma-separated (`exclude=A1,S>C:DA`) or a JSON array. Connection events
(`EVT`) are always kept. The capture reports what it left out: `skipped` (the total) and
`skippedByOpcode` (direction, opcode, Core's name and count, largest first), so the gaps are visible.
`get` takes the same two lists, to filter what is read back from a capture taken without them.

**Audit.** Start, stop and delete write one audit line each, as the other ops do. So does every
`get`: it records who read which account's capture and how many packets came back, but not the
packets themselves.

## Where the packets come from

Capture needs `PacketTrace` (`GameServer/packets/Server/PacketTrace.cs`), which is not in upstream
OpenDAoC-Core. It lives in our fork, on its own branch `pr/packet-trace`, and is merged into our
fork's `fork/main`. On a Core without it, `packet.capture.start` succeeds but nothing is captured,
because nothing writes to the logger. A script can't take its place: the server's outgoing packets
pass through methods that aren't virtual, so no script can get at them. `PacketTrace` logs one
tab-separated line per packet, at Trace level, to the NLog logger `DOL.GS.PacketTrace`. The line holds
the time, connection, account, direction, transport, opcode, length and body hex. `logconfig.xml` has
a disabled rule for it.

While at least one capture runs, the script inserts an NLog rule that sends that logger, at Trace
level only, to a target of its own. It then calls `LogManager.ReconfigExistingLoggers()`. The target
keeps the lines of the accounts being captured, and only those inside each capture's window. Two
seconds after the last capture stops, the script removes the rule, because Core's log lines can
arrive a moment after the packet. Core's `IsTraceEnabled` then reads false again, and Core stops
formatting packets.

While the rule is on, Core formats every client's packets, not only the captured account's. That costs
CPU on a busy server, so keep captures short there (`seconds` defaults to 60). A reload of `logconfig.xml` drops the rule; the
next `start` adds it back, and `packet.capture.list` shows `traceOn: false` in the meantime.

## Tested (2026-11-25, Core `0ac41d443`)

On the lab copy with the headless client (`DaocCli`), logging LabChar in during a capture.

| Check | Result |
|---|---|
| Loaded | `Script compilation: True`, and a warning naming the five test-only ops. `AdminHost.cs` alone also compiles (`ScriptCheck.csproj` without the test-only folder) |
| Capture by account, before login | Started with `traceOn: true`; 247 to 273 lines over one login, from `LoginGranted` on. No `MASKED` lines: the login request isn't labelled with the account yet |
| Contents | C>S `CommandHandler` (0xAF) bodies `&say capturetest` and `&quit`, as typed; S>C `MovingObjectCreate` (0x12, 40 bytes) for a boat spawned during the capture; `ObjectUpdate`, `PingReply`, `QuestEntry` and the rest of world entry, named |
| Second capture, by online name, `max=10` | Ran alongside the first; stopped by time with `lines: 10`, `dropped: 26` |
| Filters | `dir=S>C opcode=12` gave the one 0x12. `from=5 limit=2` gave lines 5 and 6 with `next: 7`. `opcode` 12, `A1` and `0xa1` accepted |
| Stop | `stopReason: "stopped by labtest"`; stopping again gave `changed: false`; `traceOn: false` 3 s later |
| End by time | A 5 s capture ended with `stopReason: "time"`, and `traceOn` read false afterwards |
| Busy | A 5th running capture refused (`busy`); `delete all=true` cleared all 6, then `traceOn: false` |
| Refusals | Neither or both of `name` and `account`; an unknown account; `name` of a player who isn't online; `seconds=0`; `max=99999`; an unknown id; `dir=X`; `opcode` `ZZ` and `123` |
| Audit | Start, get (with `returned`, not the packets), stop and delete each wrote a line |
| Send | With a capture running: 0xD5 with no body, 0x4D with 19 bytes and 0xED with 4 bytes and `udp=true`. The capture held each marker line and then the packet, body as sent; 0xED went over TCP (the headless client has no UDP channel). The client logged `[D5] 3 bytes`, `[4D] 22 bytes` and `[ED] 7 bytes` (with the 2-byte size and the opcode) and stayed connected. One audit line per send |
| Send refusals | No `name`; a player who isn't online; no `opcode`; `opcode=ZZ`; an odd number of digits; non-hex digits; `body=0012` (a number); 4097 bytes; an unknown capture id |

## Tested: the notice, and capture in `AdminHost.cs` (2026-12-10)

On the lab copy with the headless client.

| Check | Result |
|---|---|
| Loaded | `AdminHost.cs` alone: `Script compilation: True`, capture ops present, no test-only warning. With `AdminHostPackets.cs`: the warning names only `packet.send` |
| Capture by account, before login | `noticeSent: false`. At world entry the capture held the notice as S>C `Message` (0xAF) twice: middle of the screen (type 0xC8) and system window (0x12); one `packet.capture.notice` audit line, `start` |
| Stop while in the world | An audit line for the `end` notice |
| By online name | `noticeSent: true`; a 3 s capture wrote a `start` and an `end` notice line |
| `notify=false` | No notice, no notice audit line |
| `packet.send` with `capture=` | Marked the capture as before |

## Tested: choosing opcodes (2026-12-24, lab)

Three captures of one login ran side by side: no filter, `exclude=A1`, and `exclude=A1 max=20`. The
headless client counted 148 `ObjectUpdate` (0xA1) packets received.

| Check | Result |
|---|---|
| No filter | 336 lines, 148 of them S>C 0xA1, 2 `EVT` |
| `exclude=A1` | 188 lines, none 0xA1, both `EVT`; `skipped: 148`, `skippedByOpcode` `S>C A1 ObjectUpdate 148`. 188 + 148 = 336 |
| `exclude=A1 max=20` | 20 lines, `dropped: 168`, `skipped: 148`: skipped lines don't count toward `max` |
| `get exclude=S>C:A1` on the unfiltered capture | 188 lines, none 0xA1 |
| `get include=S>C:DA` | 27 lines of 0xDA and the 2 `EVT` lines |
| Lists | `include=A1,S>C:2B,0x16` read as `C>S:16, C>S:A1, S>C:16, S>C:2B, S>C:A1` |
| Refusals | `ZZ`, `X>C:A1`, `S>C:` (no opcode) and `1FF` |
| Audit | The start line holds `include` and `exclude` as given |

Not tested: the notice on a retail client, a real client (how it reacts to the opcodes above), a send over a real UDP channel, a
capture across a zone change, and a `logconfig.xml` reload during a capture.
