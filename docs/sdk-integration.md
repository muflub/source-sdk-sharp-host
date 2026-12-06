# Integrating Host.Sdk into the game (source-sdk-sharp)

What the Descent server side must do so the hosting service can run it. Until the game calls
`Booting` and `MapReady`, a real game pod boots the engine and is then killed by the service's
boot timeout (120 s, `Instances.BootTimeout`). That is the first milestone; the rest makes
players, characters and items real.

**The working reference is `src/Host.FakeGame/FakeGameServer.cs`** in this repo: a game server
written only against `Host.Sdk` that passes every live gate (h4, h7, the one-hour h9 soak).
When this guide and the fake disagree, the fake is right — copy its shape.

Every API below is in `src/Host.Sdk` (namespace `SourceSharp.Host.Sdk`); every call returns a
`HostResult` / `HostResult<T>`: check `r.Ok`, then use `r.Value`, else `r.Refusal` (`Error`,
`Reason`, `Detail`). Reading `r.Value` on a refusal throws, so always branch on `Ok` first.

---

## 1. Reference the packages

```
cd source-sdk-sharp-host && make pack        # → bin/nupkg/SourceSharp.Host.Sdk.*.nupkg, SourceSharp.Host.Contracts.*.nupkg
```

Add `bin/nupkg` as a local NuGet source in the sharp repo, then:

| assembly in the game | references |
|---|---|
| the Descent **server** assembly (the code that runs per frame on the dedicated server) | `SourceSharp.Host.Sdk` |
| the Descent **rules** assembly (`TF2.Descent.Rules`, the `IGameRules` implementation) | `SourceSharp.Host.Contracts` only |

Rules that are checked or will bite:

- Managed only, as the game already is (TF2 plan R15): the SDK has no native code.
- The rules assembly must not reference the SDK, the server assembly, or any engine
  assembly: the service loads it alone, in its own process, to replay rolls.
- `Host.Contracts` is never shipped as part of the module; the host's copy is the one that
  binds. Version today: `HostContract.Version = "1.0.0"`; a mismatch is refused at Booting
  with `HostError.ContractVersion`.

## 2. Mark the rules module

In the rules assembly:

```csharp
[assembly: SourceSharp.Host.Contracts.HostRulesModule(typeof(DescentRules))]

public sealed class DescentRules : IGameRules { … }   // src/Host.Contracts/IGameRules.cs
```

At `Booting` the SDK finds the loaded assembly carrying that attribute
(`LoadedAssemblyModuleSource`), announces its SHA-256 plus the hashes of the DLLs it
references that sit beside it, and uploads them only if the service has never seen that
hash. So: **the rules assembly must already be loaded in the process when `Booting` runs**
(touch a type from it first), and its dependencies must be next to it on disk.

The service replays item rolls with this module, so it must be deterministic: same inputs,
same output, no clock, no `Random` without the given seed, no I/O.

## 3. Start, pump, stop

```csharp
HostSdk sdk = await HostSdk.StartAsync();     // once, at server load; reads args + env (§8)
…
sdk.Pump();                                   // once per server frame, on the main thread
…
await sdk.DisposeAsync();                     // at shutdown
```

**The threading rule — the one that matters most.** Every `Task` the SDK returns completes
*inside `Pump()`*, on the thread that calls it, and every command event (§6) is raised there
too. So:

- Call SDK methods and `await` them on the main thread. The continuation runs during a later
  `Pump()`, i.e. on a later frame, back on the main thread — safe to touch engine state.
- **Never block on an SDK task** (`.Result`, `.Wait()`, `GetAwaiter().GetResult()`) on the
  main thread: the completion can only be delivered by the `Pump()` you are blocking. Deadlock.
- If the main thread stops calling `Pump()` for 15 s (`MainThreadStallLimit`), the SDK stops
  heartbeating on purpose and the service treats the instance as hung (suspect, then reaped).
  A long map load *before the first* `Pump()` is fine; after that, keep pumping during loads.

`HostSdk.StartAsync` throws `HostConfigException` only at start, with the missing setting
named (§8). It never throws from a game call.

## 4. Boot: Booting, then MapReady

```csharp
var boot = await sdk.Session.Booting(mapName);          // as soon as the map name is known
if (!boot.Ok) { /* see below */ }
BootInfo info = boot.Value;   // InstanceKind "hub" | "level", Depth, LevelHash, InstanceSeed, Module (Known/Send/Pending)

// … the map loads, the server socket is bound …

var ready = await sdk.Session.MapReady(boundPort, mapName);   // the port the socket REPORTS
```

- `mapName` is the `+map` argument the pod passed.
- `boundPort` must be what the socket actually bound, not the `-port` that was asked for:
  an engine that silently walks to a higher port is refused with `HostError.PortMismatch`
  (that has cost a day before).
- Send `MapReady` only when a client could connect. The instance goes `Live` on it and the
  gateway starts routing players.
- `BootInfo.InstanceSeed` seeds this instance's kill rolls; `Depth` / `LevelHash` say which
  level this is (the map file is already in `pool/maps/`, on the search path the mod's gameinfo adds).

**The server-browser entry (SDK 2.6.0, plan_steam_auth S-18).** Before `Booting`, hand the SDK the mod's
`browser` block from `mods.yaml` (the resolved `mod.dedicated.yaml` carries it; docs/mod-image.md):

```csharp
sdk.Session.Browser = new BrowserBlock(Name: "Descent ({levels_open} open)", Description: "TF2 Descent",
    Tags: "rpg,coop", Region: "eu", Map: "depth {deepest}",
    Rules: new Dictionary<string, string> { ["players_by_level"] = "{players_by_level}" });
```

The host renders the braces from the world as it is and lists the result (A2S and the Steam browser).
A key the host does not publish refuses `Booting` with the list of keys it does publish: fix the
block, don't ship it.

On a refusal: retry `HostError.Unreachable` (the host restarted, or a new pod's network is
not admitted yet — about 2 s on k3s) with a short delay; **log every other refusal loudly
and exit non-zero.** The fake gives up silently on other errors, and a silent stall is
indistinguishable from a hang: it cost two investigations here.

## 5. Players

On a client fully connecting (the engine's "client active" point):

```csharp
var j = await sdk.Session.PlayerJoined(peer, engineSteamId);   // peer = the address string the engine has for this client, unchanged
if (!j.Ok) { kick(j.Refusal!.Reason); return; }
if (!j.Value.Allowed) { kick(j.Value.Reason); return; }      // e.g. single_presence, steamid_mismatch
var steamId = j.Value.SteamId;                               // SDK 2.6.0: use THIS one from here on (see below)

var list = await sdk.Characters.List(steamId);
HostCharacter ch = list.Value.FirstOrDefault()
                   ?? (isHub ? (await sdk.Characters.Create(steamId, className, name)).Value : null);  // only the hub creates
var lease = (await sdk.Characters.Lease(ch.Id)).Value;
lease.LeaseLost += (l, why, detail) => { /* stop writing for this player; kick or freeze them */ };

if (!isHub)
{
    reserve = sdk.Items.OpenReserve(lease);                         // the kill-drop cache (§7)
    if (info.Depth > ch.ReachedDepth) await lease.SetReachedDepth(info.Depth);
}
sdk.Session.Players = playerCount;                                  // reported on every heartbeat
```

On disconnect, and before a hop (§6):

```csharp
await lease.Checkpoint(sheetPayload);   // the character sheet, opaque bytes + schema version
await lease.Release();                  // the final call; the lease refuses use after this
await sdk.Session.PlayerLeft(steamId, peer);
```

- The lease is the fencing token: every item and character write carries it. After
  `LeaseLost` every call for that player is refused locally (`HostError.LeaseLost`) — stop the
  player from acting rather than letting their actions silently fail.
- Checkpoint on a timer as well (every minute or so) and at notable moments (level-up,
  quest): a crash loses only what came after the last checkpoint.
- `sdk.Peers.Resolve(peer)` returns who is behind an address (real client address, session,
  SteamID) for logs and bans.
- **Steam is the gateway's (plan_steam_auth S-6, S-7).** Hosted, the engine runs with `sv_lan 1` and no
  Steam of its own: the gateway validated every player's ticket before any of their traffic reached this
  pod. So the engine's own idea of a player is wrong: `GetClientSteamID` / `GetPlayerNetworkIDString` /
  `status` give a LAN or invalid id, and the address the engine sees is a per-player loopback one
  (127.x), not the player's. **Never key anything on them.** `PlayerJoined` answers the real SteamID
  (`j.Value.SteamId`) and `Peers.Resolve(peer)` the real address. Engine bans (`banid`, `addip`) do
  nothing useful; bans are the host's (admin Bans page), enforced at the gateway. The engine's id is
  used only when nobody knows the peer (local mode, no gateway).

## 6. Commands from the service

Raised inside `Pump()` (`sdk.Commands.*`):

| event | the game does |
|---|---|
| `PrepareHop(h)` | the player is moving to `h.TargetInstance`: Checkpoint, Release, then `await h.Ready()`. **Never call `Ready()` before the release** — the target can't lease the character until this instance lets go. |
| `Retry(r)` | tell that client to reconnect (the engine's `retry` on the client). Its route now points at the new instance; it lands there. Treat the player as left (§5 leave, without a second Release). |
| `Kick(k)` | kick `k.SteamId` with `k.Reason` |
| `Drain(d)` | accept no new players; tell current ones the server is closing. The service shuts the instance down when it is empty. |
| `Shutdown(s)` | checkpoint and release everyone still here, `DisposeAsync` the SDK, exit 0 |
| `Say(s)` | print `s.Text` to all players |
| `Exec(e)` | run `e.Command` as a server console command; `await e.Reply(output)` |
| `Reauth(r)` | SDK 2.6.0 (plan_steam_auth S-20). The gateway restarted and lost this player's Steam session; the player keeps playing. Send the player's client a game message carrying `r.Nonce` and `r.GameServerSteamId`; the client calls `ISteamUser::GetAuthSessionTicket` (cancelling its previous ticket handle) and sends the bytes back; then `await r.Submit(ticket)` before `r.Deadline`. A client that never answers is kicked with "please reconnect" (or trusted, by the host's setting); a ticket Steam refuses gets the player kicked (`Kick` with Steam's reason). |

Order of a hop, for reference: travel call (§7) → service picks/boots the target → gateway
route flips → `PrepareHop` here → checkpoint + release + `Ready()` → `Retry` here → the client
reconnects and `PlayerJoined` fires on the target.

**Same-process hop (local mode only).** Hosted, a game process runs one map for its whole life
and a hop always goes to another pod. A local service with `Instances.LocalTravel = SameProcess`
(the default for `make local`) instead lets one game go up and down by itself: `PrepareHop` then
has `h.IsSameProcess` set and `h.Map` names the target's map. The game:

1. checkpoints and releases **every** player (the whole process moves), then `await h.Ready()`
   (once per player's hop, as usual);
2. links the target's level files (`h.Target.LevelFiles`; empty for the hub) into
   `<mod>/pool/maps/` and runs `changelevel h.Map` — no `Retry` comes;
3. on the new map runs its normal level start: `Booting(h.Map)` then `MapReady`. The SDK
   becomes the target instance at that `Booting`, so the `BootInfo` (kind, depth, seed) is the
   target's; then the players join again (`PlayerJoined`, `Lease`) as on any level.

`Booting` with any other map stays the current instance. The instance the process left is
reaped when its stream closes, never counted as a crash.

**Only a same-process hop calls `Booting` again.** A `changelevel` that no `PrepareHop` began
(an admin's console command, a map vote) is still the same instance: keep its boot (the
`BootInfo` you already have) and call only `MapReady` once the map is up; with the port
unchanged it answers live at once. `Booting` there is refused `HostError.NotBooting`
(`not_booting`, detail `instance … is Live`) for as long as you retry it.

## 7. Items, kills, travel

- **Kill drop (the hot path, no I/O):** roll with your rules (`KillRoll(info.InstanceSeed,
  killSeq, robot, depth, partySize)`); if it drops, `reserve.NextForTier(tier)` gives an
  item the service already minted. Spawn it, then `await reserve.Reveal(item, killSeq, robot)`.
  If the tier is empty, fall back to `sdk.Items.MintDrops(lease, killSeq, robot, tier)`.
  Bosses and champions: `MintDrops(..., tier: -1)`. `killSeq` increments per kill on this
  instance.
- **Pickup:** `Items.Claim(lease, itemId)`. **Drop:** `Items.Drop`. Inventory moves, stash,
  vendors, crafting: the other `IItems` methods, all with the lease.
- **Death:** `Items.RecordDeath(lease, position)` — everything carried becomes the corpse's in
  that one call, and (2.9) a softcore character is minted the class's starting kit; the
  Australium stays with the character. A corpse left behind goes to Lost & Found when the
  level ends; `LostAndFound.List` / `Reclaim` (the fee is charged in Australium).
- **Travel:** from the hub `Travel.RequestDescent(lease, partyId, depth)`; on a level
  `Travel.StairsDown(...)`, `TownPortal(lease)`, `ReturnThroughPortal`, `ReturnToCorpse`.
  `Started` means a `PrepareHop` follows; `Waiting` means a level is being prepared (show a
  message, try again on `Eta`); `Refused` carries the reason.
- **Parties and trades:** `sdk.Parties` (create / invite / accept), `sdk.Trades` (offer, lock,
  confirm).

### SDK 2.7.0 / Contracts 1.1.0 (plan_sdk_2_7)

Every new contract member has a default body, so a rules module built on Contracts 1.0 still
loads and behaves as before (the host supports any 1.x module up to its own minor). Implement
the members to get the behavior:

| game side (`IItems`, with the lease) | rules side (`IGameRules`, 1.1) | what the host does |
|---|---|---|
| `Move(lease, item, container, slot)`; `HostItem.Container` is `Backpack`, `Equipped` (slot = index into `EquipSlots`; map it to the name with your rules) or `Belt`. The 2.6 `Move(lease, item, slot)` is a backpack move | `EquipSlots`, `ContainerSlots(sheet, container)`, `PlaceRefusal(sheet, item, container, slot)` | refuses `bad_slot` (outside the container), `slot_taken` (same container), or your reason (`potions_only`, `wrong_slot`, …). Only backpack items take cells: pickups and mints land in the first free backpack cell. Death takes all three containers to the corpse; looting puts them back in backpack cells |
| `Consume(lease, item, count = 1)`: a potion from the belt, a tome | `Consume(sheet, item, count)`: `Consumed = [0]`, or `Produced = [the stack re-encoded with its lower count]` | ends the item or lowers its count in place, audited `item.consumed`. The returned `HostItem.State` is `Consumed` when the last one is used. The effect (the heal) is yours. Without the member, a partial stack is refused `unsupported` |
| nothing: it happens at `Characters.Create` (and, from 2.9, at every softcore death) | `StartingKit(className, sheet, seed)` → `StartingItem(item, container, slot)` | mints the kit in the creating transaction. Every kit item must replay (`Replays`), as every carried item must at a checkpoint; a kit that breaks its own containers refuses the creation, `rules_bad_kit` |
| `Repair(lease, item, HostRepairKind.Town)` (hub only, costs Australium) or `Repair(lease, item, HostRepairKind.Field, kitId)` (anywhere, uses the kit up) | `Repair(item, kind, kit, seed)`; `Produced[0]` is the item in place, `Consumed` may name the kit (index 1) | changes the item in place (same id, same slot) and terminates the kit in the same write. The 2.6 `Repair(lease, item)` is the town repair |
| `Wear(lease, [HostWear(item, amount), …])`: up to 64 items per call, batch it | `Wear(item, amount)`: `Produced[0]` is the item in place | one transaction; any refusal refuses the whole batch |
| `OpenContainer(lease, containerSeq)`: a supply crate, a locker, numbered per level | `ContainerDrops(instanceSeed, containerSeq, depth, opener)`, pure | replays the roll and mints it to this floor for the opener (`ForCharacter`), once per container and character; a second open is `already_opened`, even when the first gave nothing. Pick it up with `Claim` |

Also in 2.7.0: a call keeps the instance identity it started with, so a `Reveal` still
retrying across a same-process hop lands on the level the kill happened on (or is refused),
never the next one.

### SDK 2.8.0 / Contracts 1.2.0 (plan_sdk_2_8)

Every 1.2 member has a default body; a 1.0 or 1.1 rules module still loads and behaves as before.

| game side (`IItems`, with the lease) | rules side (`IGameRules`, 1.2) | what the host does |
|---|---|---|
| `KillAustralium(killer, killSeq, robot, partySize, position)` for **every** kill whose roll has Australium, item or not; then `ClaimAustralium(lease, pileId)` when a hero walks over it (`HostItem.IsAustraliumPile`, base type `host:australium`) | `AustraliumShares(total, killerFirst)`: one share per member, in order (the split plus each one's found share) | mints one floor pile per kill (`already_minted` after; `no_australium` for a roll of none). The pickup, by the killer or one of their party, credits every party member on the level their share at once (each 0..the pile, else `rules_bad_shares`) and ends the pile. `Claim` refuses a pile (`australium_pile`). **The 2.8 SDK's `Reveal` credits nothing** (it sets `australium_pile`), so a game that does not call `KillAustralium` pays no kill Australium. Without the member, every member gets the whole roll |
| nothing new: `Repair` as in 2.7 | `Repair(item, kind, kit, sheet, seed)`: the repairer's sheet | the rules size a field repair by the hero and price a town repair by their perks: a waived price (`town_free`) is `Cost = 0`. There is no host waiver call |
| `Break(lease, breakableSeq)` once per hero in the room, each with their own lease; numbered apart from containers | `BreakableDrops(instanceSeed, breakableSeq, depth, opener)` → `BreakableRoll(Australium, Items)`; the empty roll for a blast, a cloud or an ambush | replays each hero's roll: Australium credited to them, items to the floor for them (`HostBreak`). Once per breakable and hero, `already_broken` after, even when the roll was empty |
| `Swap(lease, a, b)`: equip ↔ backpack, belt ↔ backpack, an equip through a full backpack | `PlaceRefusal` for both destinations | exchanges the two items' container and slot in one write; one refusal refuses both |
| `Merge(lease, from, into)`: two partial stacks | `Merge(source, target)`: `[target]` with the source `Consumed`, or `[target, what is left]`, re-encoded | keeps the count (`rules_bad_merge` if the two stacks' total changes); returns [into, from]. Without the member, `unsupported` |

### SDK 2.9.1

`LootCorpse(lease)` places the corpse as the game's own recovery does (Descent's
`InventoryRules.Recover`); until 2.9.0 it put everything into backpack cells.

1. Worn items go back on to their old equipment slot, in slot order, when that slot is free and
   `PlaceRefusal` takes the item there; then belt items to their old belt slot, the same way.
2. Everything else, and whatever could not go back, goes into the first free backpack cell. What
   does not fit stays on the corpse with its place kept, for the next loot.
3. An item packed only because a **starting-kit item** (minted at creation or at a death) holds
   its old equipment or belt slot takes that slot back when `PlaceRefusal` takes it, and the kit
   item moves to the backpack cell it got: a swap, so the backpack never fills by it.

The result is every item that moved, as it is after: the corpse's items, then any kit item they
displaced. No proto or contract change: Contracts stays 1.3.0. Not published as a package of its own: SDK
2.10.0 is the first package that carries it.

### SDK 2.9.0 / Contracts 1.3.0

Rulings of 2026-11-22, and one 1.3 member (with a default body; a 1.0 to 1.2 rules module
still loads and behaves as before).

| game side | rules side | what the host does |
|---|---|---|
| `RecordDeath(lease, position)`, as before | nothing new: `StartingKit(className, sheet, seed)` (1.1) | **the Australium stays with the character**: the corpse takes items only. A corpse written before 2.9 still holds what it took, and looting, the reap and Lost & Found still return it. After the carried items move to the corpse, a softcore character is minted the class's `StartingKit` in the same write (audit `character.death` counts it as `kit`, mint reason `respawn_kit`). The death result is still the corpse's items alone; the kit is on the character. A hardcore character falls and gets none. A kit your rules refuse refuses the death (`rules_bad_kit`), which then moves nothing. Every death mints a kit, so price kit items at 0 in `Price(…, Sell)` or dying farms them |
| nothing: the admin UI's character edit | `ValidateEdit(before, after)` | the edit asks this, never `ValidateCheckpoint`, so rules that make an empty `CheckpointEvidence` earn nothing can still let an operator raise XP or level. The default is the 1.2 behavior: `ValidateCheckpoint(before, after, empty evidence)`. A game server's checkpoint still asks `ValidateCheckpoint` |

No proto change.

### SDK 2.10.1 / Contracts 1.4.1

One 1.4.1 addition, optional: a 1.0 to 1.4.0 rules module still loads and behaves as before.

| game side | rules side | what the host does |
|---|---|---|
| `MintDrops(lease, killSeq, robot, KillTiers.Potion)` (tier -2) when the seat's roll gave a potion, not an item | `KillPotion(instanceSeed, killSeq, robot, depth, partySize, roller)`: the potion that roll gave, as the `RolledItem` to mint, or null | replays it with the killer's sheet, as a fallback mint replays `KillRoll`, and mints the potion to the floor for the killer (mint reason `kill_potion`), once per kill; a roll with no potion is refused `forged_reveal`. The SDK counts it in neither `ReserveFallbacks` nor `BossMints`. The default is none, so a module without the member refuses every potion mint |

No proto change (the tier field's comment names -2).

### SDK 2.10.0 / Contracts 1.4.0

Two 1.4 additions, both optional: a 1.0 to 1.3 rules module still loads and behaves as before.

| game side | rules side | what the host does |
|---|---|---|
| nothing new: `Reveal`, `MintDrops` (a fallback tier) and `KillAustralium` as before | `KillRoll(instanceSeed, killSeq, robot, depth, partySize, roller)`: the rolling character's sheet, so a hero's magic find can raise the item chance | replays every reveal and fallback mint with the sheet it holds for the revealing character (the killer for a mint and a pile): **the sheet of the last checkpoint**, so roll in the game with the sheet the host holds, or a find gained since then reveals an item the replay does not give (`forged_reveal`). The default is the 1.0 `KillRoll`, which takes no player |
| nothing | `LayoutKey.Rooms`' `RoomInfo` gains `CellsX`, `CellsY` and `Sockets` (`DoorSocket(RoomSide, Offset)`: the unturned wall and the cell edge along it, the map tools' `east1` = `(East, 1)`) | fills them from `library.json`: a room's `sockets` by the tools' names (with `cells` for a larger, square room), else a one-cell room's `doors`, else `Sockets = null` (also a larger room listing only its doors, which do not say which cell edges open) (a pack uploaded before 2.10, whose `.rooms.json` has none: read the doors from the name as before). Lint refuses a socket that is not a wall and a cell edge (`socket`) |

No proto change.

### SDK 2.8.1

`HostError.NotBooting` names the `not_booting` refusal, which until 2.8.0 came back as
`Rejected`: `Booting` (or a first `MapReady`) on an instance whose row is not `Booting`.

- **Early in a boot it passes:** the process can call `Booting` before the service has marked
  the instance booting (detail `instance … is Creating`). **Retry `NotBooting` the way you
  retry `Rejected`.** A game that retries only `Unreachable` and `Rejected` and gives up on
  anything else now gives up on a boot that would have gone through a second later.
- **On a live instance it never passes:** detail `instance … is Live`. The usual cause is
  calling `Booting` at a level start that no hop began (§6).

No proto or contract change.

## 8. What the pod gives the process

The SDK reads these itself; the game only needs `HostSdk.StartAsync()`.

| input | value |
|---|---|
| args | `-game <modDir> -console -port 27015 -ip 0.0.0.0 +maxplayers N +map <map>` |
| `SOURCESHARP_HOST_SERVICE` | the game API (gRPC h2c) |
| `SOURCESHARP_HOST_INSTANCE_ID`, `SOURCESHARP_HOST_INSTANCE_TOKEN` | who this instance is (the token comes from a per-pod Secret) |
| `SOURCESHARP_HOST_SIDECAR_INFO` | the launcher's peer-info endpoint on loopback (default `127.0.0.1:5011`) |
| `SOURCESHARP_MOD` | the mod name (`tf2_descent`), for SourceSharp's Bootstrap |

The mod image layout (where the server assembly and the SDK DLLs go) is `docs/mod-image.md`.

## 9. Testing without a cluster

| mode | how |
|---|---|
| a real local service | `make local` in this repo, then start the game with `-hostlocal bin/local/local-host.json` (or `SOURCESHARP_HOST_LOCAL=<file>`) |
| the service inside the game process (dev builds only) | ship `SourceSharp.Host.Local` beside the game in a dev build and start with `-hostlocal inproc` (data in `./sourcesharp-local/`). A release build omits that DLL; the SDK then says so instead of starting. |

Both connect exactly as a pod does, so everything above runs unchanged. With
`Instances.LocalTravel = Process` each level is its own game process instead: start it from
`bin/local/local-level-<id>.json` with `-hostlocal <file> +map <map> -port <port>` (the file's
`map` and `port`; MapReady is compared with that port), after linking its `levelFiles` into
`<mod>/pool/maps/`.

## 10. Done when

1. **Boots:** with the real tier deployed (`make deploy TIER=real MOD_IMAGE=…`), the hub's
   audit shows `instance.boot_reported` → `instance.map_ready` → `instance.live`, and the pod
   stays up past 120 s.
2. **Joins:** a Steam client connecting to the LoadBalancer address appears on the hub, with
   a lease (`/ops/leases`) and a session bound to its SteamID (`/ops/sessions`).
3. **Hops:** a descent moves the player to a level pod and back to town, with the character
   leased on the instance they stand on after each hop and the inventory unchanged.
4. **Survives a restart:** `kubectl rollout restart statefulset/tf2-descent-service` while
   playing; the instance is adopted (`instance.adopted`), the player stays connected.

Then the `TIER=real` live gates and the packet captures (`docs/net-protocol.md`) can run.
Note the current gates drive players through the fake's control port; the real tier needs a
small driver of its own (bots or console commands) to automate 2–4.
