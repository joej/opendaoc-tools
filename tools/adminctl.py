#!/usr/bin/env python3
"""Send one request to the OpenDAoC admin host and print the answer (server-scripts/admin-host/AdminHost.cs).

Run it as the server's user, on the server's machine; the socket is mode 0600.

    adminctl.py server.status
    adminctl.py player.list
    adminctl.py player.get name=LabChar
    adminctl.py player.spec.set name=LabChar spec=Slash level=5
    adminctl.py player.spec.set name=LabChar spec=Slash level=5 queue=true   # offline: at next login
    adminctl.py player.move name=LabChar region=1 x=560000 y=511000 z=2500 heading=2048   # queue=true too
    adminctl.py player.money.set name=LabChar platinum=5                                   # absolute; queue=true too
    adminctl.py player.item.set name=LabChar id=adder_venom count=20                       # backpack count; queue=true too
    adminctl.py player.level.set name=LabChar level=20                                     # lowering respecs; queue=true too
    adminctl.py player.revive name=LabChar clearPenalty=true                               # online only
    adminctl.py spawn.boat near=LabChar                                                    # also spawn.npc, spawn.ram size=light
    adminctl.py spawn.board id=s-1a2b3c4d name=LabChar
    adminctl.py spawn.path id=s-1a2b3c4d points="560600,511000,2500;560600,511600,2500" speed=300
    adminctl.py spawn.list
    adminctl.py spawn.delete all=true
    adminctl.py player.kick name=LabChar message="Server restart in 5 minutes"
    adminctl.py player.kick account=labprobe force=true                                    # no 60 s link death: saved and removed now
    adminctl.py player.kick name=LabChar mark=true                                         # others see a ghost for the 60 s link death
    adminctl.py player.mute name=LabChar muted=true                                        # accountWide=true, or account=...
    adminctl.py player.priv.set name=LabChar level=2 reason="event GM"                     # 1 player, 2 GM, 3 admin (needs confirm=true)
    adminctl.py player.stealth.set name=LabChar on=false                                   # as /gmstealth off; online only
    adminctl.py server.announce message="Restart at 20:00" style=center                   # log, send, center, window, confirm
    adminctl.py appeal.list
    adminctl.py appeal.close account=labprobe
    adminctl.py player.pending
    adminctl.py player.pending.cancel id=p-1a2b3c4d
    adminctl.py packet.capture.start account=labprobe seconds=60                         # the player is told; notify=false for test clients
    adminctl.py packet.capture.start name=LabChar exclude=A1                              # leave out ObjectUpdate; or 'include=S>C:AF,C>S:AF'
    adminctl.py packet.capture.get id=c-1a2b3c4d 'dir=S>C' opcode=12                     # also include=/exclude= lists
    adminctl.py packet.send name=LabChar opcode=D5 body=0x capture=c-1a2b3c4d                # test servers only
    adminctl.py cache.reload what=item id=0_Demon_Bound_Bracelet
    adminctl.py weather.start name=LabChar over=true                                      # a storm over that player now; weather.get/stop/restart
    adminctl.py server.property.get category=registry                                       # or key=..., match=...; none: categories
    adminctl.py server.property.set key=xp_rate value=2 reason="double XP weekend"
    adminctl.py --arg-file value=~/new_token server.property.set key=registry_token reason="new token"  # secrets: from a file

Arguments are key=value; a whole number is sent as a number, true and false as booleans. --arg-file key=PATH
sends the file's text (trimmed) as a string, so a secret never appears on the command line. Socket: --socket, else
$OPENDAOC_ADMIN_SOCKET, else ./admin.sock. Actor (who is acting, for the audit log): --actor, else $USER.
Exit code 0 when the answer is ok, 1 when it is an error, 2 for usage or connection problems.
"""

import argparse
import json
import os
import socket
import sys


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("op")
    ap.add_argument("args", nargs="*", metavar="key=value")
    ap.add_argument("--socket", default=os.environ.get("OPENDAOC_ADMIN_SOCKET", "admin.sock"))
    ap.add_argument("--actor", default=os.environ.get("USER", "unknown"))
    ap.add_argument("--timeout", type=float, default=10.0)
    ap.add_argument("--arg-file", action="append", default=[], metavar="key=PATH",
                    help="send the text of PATH (trimmed) as the string argument key")
    a = ap.parse_args()

    args = {}
    for kv in a.args:
        key, sep, value = kv.partition("=")
        if not sep or not key:
            print(f"bad argument {kv!r}: expected key=value", file=sys.stderr)
            return 2
        if value.lstrip("-").isdigit():
            args[key] = int(value)
        elif value in ("true", "false"):
            args[key] = value == "true"
        else:
            args[key] = value

    for kv in a.arg_file:
        key, sep, path = kv.partition("=")
        if not sep or not key or not path:
            print(f"bad --arg-file {kv!r}: expected key=PATH", file=sys.stderr)
            return 2
        try:
            with open(os.path.expanduser(path), encoding="utf-8") as f:
                args[key] = f.read().strip()
        except OSError as e:
            print(f"can't read {path}: {e.strerror}", file=sys.stderr)
            return 2

    request = {"id": "1", "actor": a.actor, "op": a.op, "args": args}
    try:
        with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as s:
            s.settimeout(a.timeout)
            s.connect(a.socket)
            s.sendall((json.dumps(request) + "\n").encode())
            buf = b""
            while not buf.endswith(b"\n"):
                chunk = s.recv(65536)
                if not chunk:
                    break
                buf += chunk
    except OSError as e:
        print(f"can't reach the admin host at {a.socket}: {e}", file=sys.stderr)
        return 2

    if not buf:
        print("the admin host closed the connection without answering", file=sys.stderr)
        return 2
    answer = json.loads(buf)
    print(json.dumps(answer, indent=2))
    return 0 if answer.get("ok") else 1


if __name__ == "__main__":
    sys.exit(main())
