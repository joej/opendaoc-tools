# Admin host: weather (design and test results, 2026-12-25)

Four ops show, start, stop and restart the weather in any region. Core's `/weather` GM command does
the same, but only in the region the GM is standing in. These ops let a tester set up a storm from
outside the game, for example over a test character before checking how the client draws rain and fog.

## How Core's weather works

`GameServer.Instance.WorldManager.WeatherManager` keeps one `RegionWeather` for each region that has
zones and isn't a dungeon. Cities have one too. A storm is a band of weather that covers every Y in the
region and moves east along X:

- `position`: the X where the band's front starts.
- `width`: how far the band reaches behind its front. A point is inside the storm when
  `front - width < X < front`.
- `speed`: game units a second.
- `intensity`: rain and fog strength. Core's own comment says values above 120 give odd results.
- `diffusion`: fog spread.

The storm is due when its back edge passes the region's east edge. At that moment Core rolls its
`weather_chance` server property (5% by default): it either starts a new random storm at once or clears
the sky, and then rolls again every `weather_check_interval` (5 minutes by default). A random storm starts at the region's west edge, so it can take minutes to reach
a player. Nothing about the weather is saved: a restart clears it.

Every change goes to every player in the region as one `Weather` packet (S>C 0x92), and again to
anyone who enters the region later. Core's `StopWeather` also tells the players inside the storm
"The sky clears up again as the storm clouds disperse!".

## Ops

| Op | Args | What it does |
|---|---|---|
| `weather.get` | `region` (an id) or `name` (an online player); neither: every region with a storm | The storm's values, its `front` now, `durationSeconds` and `remainingSeconds`. With `name`, also the player's X, `inStorm`, and `arrivesInSeconds` or `clearsInSeconds` |
| `weather.start` | `region` or `name`; optional `over=true` (needs `name`), `position`, `width`, `speed`, `intensity`, `diffusion` | Starts a storm, replacing any storm there. With no values it is Core's random storm. Each value left out is drawn from Core's random range |
| `weather.stop` | `region` or `name` | Clears the storm; `changed: false` if none was running |
| `weather.restart` | `region` or `name` | Runs the current storm again from its start position, with the same values |

`over=true` puts the front half a width east of the player, so the storm covers them at once and for
`width / 2 / speed` seconds.

| Value | Range | Left out: drawn from (Core's random range) |
|---|---|---|
| `position` | 0 to the region's east edge plus `width` | the region's west edge, or the player's X plus half the width with `over=true` |
| `width` | 1000 to 1000000 | 25000 to 90000 |
| `speed` | 1 to 5000 | 100 to 700 |
| `intensity` | 0 to 120 | 30 to 110 |
| `diffusion` | 0 to 65535 | 16000 to 32000 |

The checks are the admin host's. Core's `StartWeather` with explicit values checks none of them, and two
of them break it:
- **Speed 0.** Core floors the stored speed at 1, but computes the end time with the speed it was given.
  The division by zero throws after the storm is half set up.
- **A start position past the east edge plus the width.** Core uses unsigned arithmetic, so the end time
  wraps around to a huge value.

`weather.restart` is refused (`not_running`) when no storm is running: Core would restart an empty
storm, with a speed of 0.

Each op is audited, with the storm before and after. Weather affects everyone in the region, so on a
shared server it follows the same rules as an announcement.

## Tested (2026-12-25, lab)

| Check | Result |
|---|---|
| Loaded | `Script compilation: True` |
| `weather.get`, no args | Listed the regions with random storms already running (Hibernia Housing, Wilton and others) |
| `weather.get region=1` | `running: false`, with Albion's X span 286720 to 663552 |
| Random start, restart, stop | `start region=1` gave a storm at the west edge (286720). `restart` kept its values. `stop` gave `running: false`, `changed: true`. A second `stop` gave `changed: false` |
| Explicit values | `position=550000 width=40000 speed=200 intensity=80 diffusion=20000`: `durationSeconds: 767`, which is (663552 + 40000 − 550000) / 200 |
| `over=true` on an online character | Front at the player's X + 15000. `inStorm: true`, `clearsInSeconds: 149`, which is (581900 − (596901 − 30000)) / 100 |
| What the client got | A capture held S>C `Weather` (0x92) with body `00091BA5 00007530 41CA 0064 005A 0000`: front 596901, width 30000, diffusion 16842, speed 100 and intensity 90. After `stop`, the same packet with all zeros |
| Refusals | Unknown region; both or neither of `name` and `region`; `speed=0`; `intensity=121`; `position` past the east edge plus the width; `over=true` without `name`; `restart` with no storm (`not_running`) |
| Audit | One line per change, with `running` before and after |

Not tested: how a retail client draws the storm.
