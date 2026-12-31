# AI, please read this

Rules for every AI (Claude, GPT, Gemini, whichever) and every human who changes something in this repository.
Several people build plugins for the same Rust server at the same time, each with an AI. These rules bring features to the server
fast when nothing collides, and only after a checked merge when something does.

**The version** is the newest commit of `origin/main`. **A feature** is one branch, `feature/<short-name>`, cut from it.
**The merge handoff** is the signature of an AI that its feature works together with everything else that is finished.

## Never

- Never build on `main`. The only way there is step 5.
- Never sign what you did not read and test. Never write or edit a file in `handoffs/` by hand, only `tools/handoff.ps1` does that.
- Never throw away the work of the other side to get rid of a conflict. If you cannot keep both, ask your player.
- Never rewrite a branch that is on GitHub (no force, no rebase, no squash): the server recognises a merged feature by its commits.
- Never commit Steam IDs, IP or tunnel addresses, passwords. The repository is public.

## Step by step

### 1. Start: a branch of its own, from the newest main

```powershell
git fetch origin
git switch -c feature/<short-name> --no-track origin/main
```

One feature per branch. Two things that have nothing to do with each other are two branches, then one never waits for the other.
Use letters, digits and `-` in the name; players type it: `/git update <short-name>`.

### 2. Build

- Touch only the plugins you need. A new plugin of its own never collides with a file of somebody else.
- Leave `plugins/UpdateNews.cs` alone (the list players read): every feature would collide there. The news line is written in step 5.
- Keep the self-tests alive (`*.test`, `*.check` in the README) and add one for what you build.

### 3. Before every upload: is there something newer?

```powershell
powershell -ExecutionPolicy Bypass -File tools/handoff.ps1 -Refs <folder>
```

It fetches, then checks for a newer `main`, other open features that change the same plugins, conflicts, the same command twice, and
whether every plugin compiles (`-Refs`: README, "Compile check"; without that folder leave it out, the handoff then says so).

| It says | Do |
|---|---|
| `main is ... newer` | `git merge origin/main`, solve it, then all of step 4 again |
| `feature X is finished and changes the same plugins` | `git merge origin/feature/X`. Your branch then contains both and says so in the handoff |
| `feature X ... is not signed yet` (warning) | nothing to do. Who signs last does the merge |
| `exists more than once` | rename your command |
| `OUTDATED` | something changed after signing: step 4 again |
| `STOP` | it could not check at all; the line says why |

Exit code: 0 = valid handoff, 1 = a problem, 2 = could not check, 3 = nothing found, but no valid handoff yet.

### 4. Read both sides, test, sign, push

A clean git merge does not mean that it works. Read the changes of the other side (`git diff origin/main...origin/feature/X`) and check:

- **Buttons and menus**: is everything of both sides still there, nothing twice, nothing on top of something else?
- **Commands and keys**: does each do one thing? Does every button still call a command that exists?
- **Hooks**: do two plugins answer the same hook differently (`OnPlayerInput`, `CanBuild`, `OnEntityTakeDamage` ...)?
- **Calls between plugins**: do names and parameters still fit (`// Requires:`, `Call`, `UiKit`)?
- **Saved data**: can the new code read the old files in `carbon/data`? Do two plugins write the same file?
- **Tests**: run the self-tests of **both** sides on a server, not only yours.

Everything is fine? Then sign and push:

```powershell
powershell -ExecutionPolicy Bypass -File tools/handoff.ps1 -Sign -Author "<player>" -Ai "<which AI>" -Tests "keys.test PASS, plot.test PASS" -Notes "Both tabs are in the build menu" -Refs <folder>
git push -u origin feature/<short-name>
```

Write in `-Tests` only what really ran, and what did not. If something is broken and you cannot solve it: do not sign, push the branch without a
handoff if you like, and tell your player what does not go together. The server then warns before it copies anything that collides.

Now the players can take it: `/git update <short-name>`.

### 5. To main

As soon as the feature ran on the server and the player says it is good. Soon rather than late: branches that stay open for long are what collides.

1. `tools/handoff.ps1` once more. It has to end with `VALID` (exit code 0). If `main` moved in the meantime: steps 3 and 4 again.
2. On the feature branch, commit the news line in `plugins/UpdateNews.cs` and what the README needs, nothing else.
3. `git push origin HEAD:main`. Your branch contains the newest `main`, so this only moves `main` forward.
   Refused? Somebody was faster. Do not force it: steps 3 and 4 again.
4. `git push origin --delete feature/<short-name>`. The branch is done, the next feature starts a new one.

Everybody else with an open feature now has a newer `main` and starts at step 3.

## The handoff

`handoffs/<short-name>.json`, written and committed by `tools/handoff.ps1 -Sign`:

| Field | Meaning |
|---|---|
| `feature`, `author`, `ai`, `date` | whose signature it is |
| `main` | the commit of `main` it was checked against, and which is merged into the branch |
| `files` | every plugin the feature changes, with its git hash (`null` = removed) |
| `with` | the other open features it was checked with: commit, files, `contains` = its work is merged in here |
| `compile`, `tests`, `notes` | what ran, with the result |

A file cannot contain the hash of its own commit, so the hashes of the plugins stand for it. It is valid for exactly this content: a changed plugin, a newer
`main` under the branch or another state of the other feature makes it outdated, for the script and for the server.

## What the server does with it (`plugins/Ver.cs`)

- `/git` shows main and the open features: author, version, handoff, whether it fits what runs on the server.
- `/git update` copies main, `/git update <short-name>` one feature. `/git back` undoes the last step.
- Made for the installed version and no plugin changed twice: copied at once, also without a handoff.
- The same plugin as another installed feature: needs a valid handoff that knows the installed state of that feature.
- Made for an older `main` than the server has: needs `main` merged in and, if that changed anything else, a new handoff.
- Otherwise: `Warning, no merge handoff`, nothing is copied, the player chooses. Different files: `/git confirm` takes both. The same file: only one
  of the two, `/git 1` or `/git 2`. Plugins are copied as whole files, so both is only possible with a real merge, which is your job.

## Setting up a server on another PC

- README, "The same lobby on another PC". There are two maps, `lobby_v3` and `lobby_v4`: `tools/setup-lobby.ps1 -Map lobby_v4`. The arena data has to fit the map
  in `StartServer.bat`, which the script never overwrites. After a change of map run `lobbyworld.build` once, then `forge.verify`, `lobbyworld.check` and `lobby.check`.
- Back up `carbon\data`, `StartServer.bat` and `server\<identity>` first. `Wrong Connection Protocol` on joining means that the server or Carbon is too old.
- Copying plugins restarts them: `Lobby` sends everybody back to the lobby, `RaidSim` deletes open raid rooms. Only when nobody plays.
- Do not make a player who joins through playit.gg an admin: the plugin refuses admins from the tunnel, except those in
  `carbon/data/AdminChatCommands_TunnelFriends.json`. Never open the RCON port 28016 to the outside.
