# Admin host: privilege level (design and test results, 2026-12-09)

Follows [moderation](admin-host-moderation.md). Making a player a GM, or taking it away, is today
done in game with `/plvl <level> <name>` by an admin character, or by editing the `account` row.
`player.priv.set` does it from the operator's tools, audited, with a reason. It is a production op,
in `AdminHost.cs`.

| Op | Args | What it does |
|---|---|---|
| `player.priv.set` | `name` (any saved character, online or not) or `account`, `level` (1 player, 2 GM, 3 admin), `reason`, and `confirm=true` for level 3 | Sets the account's privilege level and saves it. The level belongs to the account, so it covers every character on it |

**Why a reason and a confirm.** A privilege change is the one op that gives someone else powers in
the game, so the audit line has to say why: `reason` is required and recorded with the change. Level
3 gives every admin command, including `/plvl` itself, so it is refused without `confirm=true`.

**Online, it takes effect at once.** Core reads the level from the logged-in account object whenever
it checks it (who can be attacked, which commands work, and so on). The op changes that object, never
a second copy, and saves it, so a later save of the account can't undo it. Offline, it changes the
account row.

**Refresh.** As `/plvl` means to: the objects in view are sent again and the equipment is broadcast,
so the character doesn't show without it. (Core's `/plvl` refreshes the GM who typed it instead of
the target.) The player gets a line in the staff channel: "<actor> has changed your account's
privilege level to <n>!"

**Stealth.** Core stealths a GM or admin only when the character enters the world. A GM demoted to
player would otherwise stay hidden until the next login, so a demotion to 1 ends the stealth
(`unstealthed: true` in the result). A promotion doesn't stealth anyone; it applies at the next
login. A player who was stealthed by their own class's stealth and is demoted to 1 loses that
stealth too: the op can't tell the two apart.

`player.get` now returns `privLevel` and `stealthed`, so the change can be read back.

## Tested (lab server, 2026-12-09)

| Test | Result |
|---|---|
| Refusals: level 0, no reason, a blank reason, neither name nor account, an unknown character, an unknown account, level 3 without `confirm` | Each refused with its own code (`invalid`, `bad_request`, `not_found`, `confirm_required`); nothing changed |
| Offline, by character name, 3 → 2 | Account row 2; audit line with before, after and reason |
| Same level again | `changed: false`, still audited |
| Character entered as a GM | `player.get`: `privLevel` 2, `stealthed` true |
| Online, 2 → 1 | `unstealthed: true`; `player.get`: `privLevel` 1, `stealthed` false |
| Online, 1 → 3 with `confirm=true` | `player.get`: `privLevel` 3; account row 3 after logout |

## Tested (retail client, test server, 2026-12-10)

| Test | Result |
|---|---|
| A GM in the world, stealthed, set to 1 | The staff line arrived; the character was no longer stealthed; with a heavy backpack the player was at once "encumbered", as Core slows only players (`MaxSpeedCalculator`), so the new level was live without a relog |
| Set back to 2 | The staff line arrived; the character stayed visible until the next login |

Not tested: what other players see when the level changes.

## Stealth on and off (2026-12-11)

Core hides every character of a GM or admin account as it enters the world
(`WorldInitRequestHandler`, `player.Stealth(PrivLevel >= GM)`). In game, `/gmstealth off` undoes it;
`player.stealth.set` does the same from the operator's tools, audited.

| Op | Args | What it does |
|---|---|---|
| `player.stealth.set` | `name` (a character in the world), `on` (true or false) | Calls Core's `Stealth(on)`, as `/gmstealth` does |

- Online only: there is nothing to queue, as Core stealths a staff account again at every world entry.
  Turning that off would be a change to Core, not an admin host op.
- Core refuses stealth while crafting or with a pulsing spell, and tells the player why. The result
  then has `refused: true`, with the real state in `stealthed`.
- `player.get` and the result both return `hiding`: `stealth`, `vanish`, `camouflage` and
  `wireframe`. Vanish and camouflage work together with stealth, so stealth off ends the hiding.
  Wireframe only changes how the character is drawn. Core has no other invisibility effect.

| Test (lab server, 2026-12-11) | Result |
|---|---|
| Admin character after entering the world, `on=false` | `changed: true`, `stealthed: false` |
| The same again | `changed: false` |
| `on=true` | `changed: true`, `stealthed: true`, `hiding.stealth` true |
| No `on` | `bad_request` |
| Character not in the world | `not_online` |
| Audit | One line per call, with `before` and `after` `hiding` |

Not tested: on a retail client (does the character show at once to others and to itself).
