# Touch'N'Stars plugin: agent instructions

These instructions apply to the whole repository. The app that uses this server lives in
[Touch-N-Stars](https://github.com/Touch-N-Stars/Touch-N-Stars).

## Active rebuild: binding for every task

This plugin becomes the only backend of the app next to the PINS daemon, and replaces the ninaAPI
(Advanced API). The rules, the contract and the status live once, in the app repository:

| File | Read it |
| --- | --- |
| `docs/rebuild/GUIDELINES.md` | before every task |
| `docs/rebuild/STATUS.md` | before every task: current phase, open questions |
| `docs/rebuild/CONTRACT.md` | before touching `/api/v3`, `/ws/events` or `/ws/mount` |
| `docs/rebuild/PLAN.md` (German) | before starting a phase or an area |

Find them in the app checkout next to this repository (`../Touch-N-Stars/docs/rebuild/`), otherwise at
<https://github.com/Touch-N-Stars/Touch-N-Stars/tree/develop/docs/rebuild>. If you can reach neither,
say so and do not work on v3 code.

The essentials, in case of doubt the files above win:

- New backend functions belong here, not into new ninaAPI calls of the app.
- `Server/V3/Core/` references neither NINA nor PINS types. Only `Server/V3/Platform/` knows the
  difference between the two.
- Device state comes from the NINA mediators, never from the ninaAPI over HTTP.
- No device call and no network send may block a NINA callback. One failing device or client never
  affects another one.
- Existing `/api` endpoints keep their behavior; shipped app versions depend on them.
- Commands that move or switch hardware are never repeated automatically.
- Code taken from the ninaAPI keeps its MPL 2.0 header and author.

## One plugin for NINA and PINS

The NINA plugin and its PINS fork (`nitr57`) are being merged into one code base with two builds:
`net10.0-windows` for NINA 3.3 and `net10.0` with the constant `PINS` for PINS. The work happens on
branches based on `nitr57/unstable`.

- Until the merge is released, `develop` (`net8.0-windows`) stays the shipped NINA plugin and the fork the
  shipped PINS plugin. Check `Touch-N-Stars.csproj` to see where you are.
- `#if PINS` guards only what needs types that exist on PINS alone. Whole PINS-only files belong into the
  `PinsOnly` list of the project file.
- Do not push to or merge into the shipped branches without the explicit go-ahead of the maintainer.

## Working here

- Run `git status --short` first and preserve existing work. Other worktrees may use the same
  repository: `git worktree list`.
- A new controller has to be registered in `Touch-N-Stars/Server/TouchNStarsServer.cs`; routes are not
  discovered automatically. Keep logic in `Server/Services/`, not in the controller.
- A build copies the plugin into the local NINA plugin folder. The PINS variant can skip that with
  `-p:SkipPluginDeployment=true`; check the project file whether your branch supports it.
- Add tests to `Touch-N-Stars.Tests`. Tests never command real equipment.
- Write code comments in English.
- Do not commit or push unless explicitly asked. Otherwise suggest a commit title.
