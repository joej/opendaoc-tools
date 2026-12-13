# Admin host: server properties (design and test results, 2026-12-13)

OpenDAoC keeps several hundred settings (XP rates, PvP rules, the registry token, and so on) as rows of
the `serverproperty` table. Each is a static field with a `[ServerProperty(category, key, description,
default)]` attribute, in Core or in a script. Core loads them at startup; in game an admin can reload
them with `/serverproperties refresh`, but there is no command to change one, so a change meant editing
the table by hand. These two ops read and change them from the operator's tools, audited.

| Op | Args | What it does |
|---|---|---|
| `server.property.get` | `key` (exact), or `category`, or `match` (text in the key or description); none: the categories and their counts | Key, category, description, type, default, live value, read-only flag; `savedValue` when the table row differs from the live value |
| `server.property.set` | `key`, `value`, `reason` | Converts the value to the property's type as Core does at load, saves the row, then reloads every property as `/serverproperties refresh` does |

```
adminctl.py server.property.get category=rates
adminctl.py server.property.set key=xp_rate value=2 reason="double XP weekend"
adminctl.py --arg-file value=~/new_token server.property.set key=registry_token reason="new token"
```

**Live, or at restart.** After a set, the property's field holds the new value at once, so code that
reads it each time sees it. Some values are copied elsewhere when a class loads and change only at
restart (14 static fields in this Core, see admin-host.md Appendix A, as `cache.reload
what=properties` already notes). Known cases get a `note` in the result; `registry_token` says the
registry heartbeat reads its token at start, and version 0.8.0 and later also re-read it within 10
minutes after the registry rejects the old one.

**Secrets.** A text property whose key looks secret (token, password, secret, api key, webhook) is
never returned or written to the audit line: its values show as "set (n characters)" or "not set",
and the request's `value` is masked in the audit line. `--arg-file key=PATH` in adminctl sends a
file's text, so a secret isn't on the command line either. Core itself logs every property's value at
debug level when it loads them, secrets included; that is Core's log, not the admin host's.

**Cost.** The reload reads every property row and walks every loaded assembly, on the game loop: about
a quarter of a second on the lab server. Fine for an occasional change; not for a script that sets
many properties in a row.

**What it doesn't do.** A server whose startup script writes properties into the table (for example
from an environment file) will overwrite a change made here at the next start: change it there too,
or stop doing it there.

## Tested (lab server, 2026-12-13)

| Test | Result |
|---|---|
| No args | Every category with its count |
| `match=xp_rate` | The matching properties, with type, default and value |
| `key=nope` | `not_found` |
| `xp_rate` set to 2.5 | `changed: true`; a following get shows 2.5; the row says 2.5; about 240 ms for the request |
| `xp_rate` set to `abc` | `invalid`: "xp_rate is a Double; 'abc' doesn't convert to one" |
| No `reason`, no `value` | `bad_request` for each |
| `disable_quit_timer` set to `true` | Stored and live as `True` |
| `api_password` from a file with `--arg-file` | Result shows "set (20 characters)"; the value isn't in the audit log (0 matches); the audit args say "set (20 characters)" |
| Restored all three | Done |

Not tested: a property that is read-only (none in this Core), and a change seen in game.
