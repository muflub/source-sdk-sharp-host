# plan_build_patch.md — build distribution: NuGet ingest, server-side IL diffing, pushed build events, delta apply, hot reload

Companion to `plan_host.md` (the host plan; rulings D-H19…D-H26 live here, its §0
remains the spine). Adds **Phase H10** to that plan's sequence and a new lane **P**.
Written 2026-10-03. **Parked 2026-11-15: reviewed and kept, not scheduled.** The rulings below are
proposals until this phase is picked up; revisit when deploys (new mod image, pods recreated)
drop players often enough to matter. Only `bench/` (the §3.1 measurements) exists in code.

The feature: the sharp repo publishes the full client & server build as a versioned
NuGet package; the service ingests it, content-addresses it, classifies and reports the
per-assembly IL changes against the retained versions, and serves whole-file and
delta frames over the fastdl listener. Game servers are pushed a `BuildAvailable`
event over the SDK, download what their current version lacks, materialize the new
assemblies in a new directory, and hot-reload from it where the IL diff says that is
safe; pods boot already patched; clients are gated on their announced build and fetch
their side's file set from the same endpoint. One pure-managed core — `Host.Patcher` —
does the differ, the applier, the analysis and the materializer, and runs identically
inside the service, inside the game server (through the SDK), in a pod init container,
and in the admin.

**Measured budget (§3, commands in that section; host: Ryzen 9 9950X):**
the whole shipped managed payload is 9.96 MB raw / 2.97 MB zstd-19; a 2-method code
change moves 74 % of a dll's *bytes* but the delta of that dll is ~2 KB — which is why
the design is content-addressed whole-file frames plus dictionary deltas, not IL
patching; and why the ingest *repacks* (strips timestamp + MVID) so same-source builds
become byte-identical and unchanged files are really detected as unchanged.

---

## 0. Proposed rulings and defaults

| # | question | proposal |
|---|---|---|
| D-H19 | the build artifact's identity | **proposed 2026-10-03: the NuGet package is the channel; the content hash is the identity.** The sharp repo publishes `SourceSharp.Game.<mod>.<version>.nupkg` (contract `docs/build-package.md`, §2). The host validates the layout, **repacks** every dll (strip PE `TimeDateStamp`, re-normalize MVID — §3.3), content-addresses the result, and records `build_files(path, sha256, size, role)`. Identity is the declared `(PackageId, Version)`; integrity is the manifest hash (sha256 over the canonical manifest). Measured: same sources in two dirs differ by 73 bytes (timestamp + MVID), so raw upload bytes cannot be the identity — two byte-streams for one declared version are refused unless `Builds.Force` (the ledger's one-owner rule, applied to versions). |
| D-H20 | the diff format | **proposed 2026-10-03: zstd raw-dictionary frames (§3.1), in managed C# (`ZstdSharp.Port`), no bespoke container.** A file's frame is `zstd-19(target, dict = base-file-bytes)`; the baseline's bytes are the dictionary, the output is a standard frame any `zstd`/`--patch-from` can read — cross-applied both directions against the CLI this session (§3.1). Whole unchanged files transfer as nothing (the manifest is the join); a changed file ships its delta when the delta beats its whole frame (ratio guard §3.4). IL-level patching was considered and refused: one method change reindexes the metadata heaps (74 % of bytes move, §3.1), so an IL patch must still reconstruct the same shifted heaps on the client — a metadata writer costs more than the delta it saves. **Repacking the payload at ingest (not shipping the compiler's output) is the ruling that makes "unchanged" observable.** |
| D-H21 | what may hot-reload | **proposed 2026-10-03: the IL analysis says so, conservatively (`hot` / `restart` / `full`, §5).** `hot` only when every changed file is a patchable-managed dll outside the ABI boundary set (`SourceSharp.Abi`, `Host.Sdk`, `Host.Contracts`, `Host.Proto`), no public shape or `AssemblyRef` changed, no native file changed, and the rules module hash is approved. The sharp repo's own reload already refuses the boundary and says so — *"[the ABI] is the one assembly a hot reload does NOT reload… RESTART THE GAME"* (`Entry.cs`, the negative-control comment) — and CoreCLR's native half can never swap. Everything else is `restart`: new pods take the build, running level pods drain per §9.4, the hub is recreated by an admin action with drain-first. |
| D-H22 | how a build reaches a pod | **proposed 2026-10-03: an `apply-build` init container materializes the activated build onto the game volume before the game container starts.** The D-H6 mod image stays the baseline; the build is an overlay of hardlinks + changed frames (no copy of unchanged files — same emptyDir volume, `File.CreateHardLink`). Pod creation compares the build's `base_image_digest` with the pod's `Instances.ModImage` and **refuses a mismatch** (`build.base_mismatch`) — a pod boots the baseline or the build, never half of each. A failed apply falls back to the baseline (`Builds.OnApplyFailure`) with an audit row; the canary rule (§5.3) is what stops a fleet-wide version of that. |
| D-H23 | the push, and who may run a client | **proposed 2026-10-03: the SDK pushes `BuildAvailable` (a `ServerCommand`, the D-H14 `NextLevel` pattern); the server's report and the join gate are the proofs.** `IHostCommands.BuildAvailable(BuildOffer)` arrives on `Pump()`; the game calls `session.ApplyBuildAsync(offer)` — the SDK downloads, verifies, materializes `builds/current`, and the *game* owns the quiescent ALC recycle (§5.1); the result lands as an `ApplyBuildReport` RPC and the `Booting.build_id` field on any boot. Clients announce their build in `PlayerJoinedRequest.client_build_id`; below `Builds.MinClientBuild` the join is refused — the same message the game shows the player. |
| D-H24 | public surface | **proposed 2026-10-03: the fastdl listener serves manifests and frames and nothing else; the nupkg never leaves the cluster.** `GET /builds/{mod}/{to}/manifest.json` and `GET /builds/{mod}/frames/{sha}.zst` (+ `?delta_from=`, §4.3), ETag = sha, `If-None-Match` supported; a fact extends the `FastDlListenerFacts` negative-control set: `.nupkg`, `.pdb`, traversal encodings, cross-mod all 404. Ingest is one admin-listener form POST (§6.1), the Packs pattern. |
| D-H25 | the core | **proposed 2026-10-03: one pure-managed library, `Host.Patcher`, is the only implementation.** Analysis (`System.Reflection.Metadata`), differ/applier (`ZstdSharp.Port`), materializer (hardlink + atomic swap), and the nupkg reader/writer all live there; the service, the SDK, the pod init container and the admin consume the same code. `Host.Patcher.dll` packs inside the SDK nupkg like `Host.Proto.dll` already does, and the R15 self-read fact learns its allowed deps (`Host.Patcher`, `ZstdSharp.Port`). The pod's init container runs `dotnet /opt/sourcesharp/patch-cli.dll apply-build …`, the CLI baked into the engine image beside `game-entrypoint.sh`. `Host.Patcher` references no engine assembly — TF2-plan R15 holds through the SDK. |
| D-H26 | retention and generation | **proposed 2026-10-03: last `Builds.KeepVersions` (8) are retained; deltas exist as files and are generated lazily, never on the fetch path.** Within `Builds.DeltaWindow` (5) of the newest, deltas between retained pairs are computed on first demand (bounded workers) and cached as immutable files; older bases get whole frames — bounded bytes, no queue in the download path. GC is *by query* over retained builds, assignments and running instances — never a counter (the ledger rule: a counter that drifts is a bug, a query that lies is fixable). |

Defaults (§8 config table): `Builds.Enabled=true`, `KeepVersions=8`, `DeltaWindow=5`,
`RequireApproval=true`, `Canary=1`, `MaxUploadBytes=200 MiB`, `ZstdLevel=19`,
`DeltaMaxRatio=0.9`, `MinClientBuild=""` (off), `OnApplyFailure=fallback_baseline`.

---

## 1. Where this lands

| path | what |
|---|---|
| `src/Host.Patcher/` | the shared core: `NupkgReader` (zip read, layout validate, repack), `Analysis` (PEReader semantics, change classification, changelog), `Differ`/`Applier` (zstd rawdict frames via `ZstdSharp.Port`), `Materializer` (hardlink staging + atomic swap), `Manifest` (canonical JSON, sign/verify). No engine refs, no `DllImport` — the same facts that guard `Host.Sdk` guard it. |
| `src/Host.Patcher.Tests/` | the property + mutation facts (§9.1). |
| `deploy/patch-cli/` | the thin CLI (`apply-build`, `verify`) over `Host.Patcher`, published + baked into the engine image (`deploy/Dockerfile.engine`). |
| `src/Host.Data/` | `BuildRow`, `BuildFileRow`, `BuildDeltaRow` + store, one EF migration (mirror `AnchorRow`/`RulesModuleRow`). |
| `src/Host.Modules/` or new `src/Host.Builds/` | `BuildStore` (nupkg → blobs on the data PVC), `BuildService` (activation, canary, GC), the fastdl/internal build endpoints — own the `Builds:*` config section. |
| `proto/game.proto` | `ServerCommand.build_available = 22`; `BootingRequest.build_id = 7`; `PlayerJoinedRequest.client_build_id = 4`; `rpc ApplyBuildReport` (§7). |
| `src/Host.Sdk/` | `IHostCommands.BuildAvailable`, `BuildOffer` + `session.ApplyBuildAsync`, static `BuildClient.DownloadAsync` for the game's client side (the D-H14 `MapUrl` pattern; first `HttpClient` in the SDK — it is the package that ships to the game, so the R15 fact's dep list grows by exactly `Host.Patcher`, `ZstdSharp.Port`). |
| `src/Host.Instances/GamePodBuilder` | the `apply-build` init container (§5.2), between `mod` and `fetch-level`. |
| `src/Host.Admin/` | the Builds page + nav + CSV + upload form (§8). |
| `docs/build-package.md` | the nupkg contract, produced by the H10a gate; `docs/ops.md` gains the rollout procedure. |

The sharp repo (§12) publishes the nupkg and owns the game-side reload hook; nothing
here compiles against it.

---

## 2. The build package contract (`docs/build-package.md`)

Produced by the sharp repo's CI (`make host-pack`, §12). Shape:

- `SourceSharp.Game.<mod>.<version>.nupkg`, deterministic zip entry order (ordinal,
  deflate level fixed). `.nuspec`: `Id = SourceSharp.Game.<mod>`, `Version` strict
  semver (`major.minor.patch[-prerelease]`), `<repository><commit>` metadata, and
  `<file-list source="mods.yaml">` entries the packer wrote (client/server closure).
- Payload (paths inside the package mirror the game dir):
  - `game/bin/managed/**.dll` — every shipped managed assembly, server closure a
    superset of the client's; `.pdb` and `*.deps.json`/`runtimeconfig.json` for
    framework assemblies are **excluded** (pdbs present today in `bin/release` — 20
    of them; excluded by the contract, checked by ingest).
  - `game/bin/linux64/**` — natives (server `.so`s, launcher NOT included),
  - `game/mods/<mod>/**` — mod content,
  - `game/mods.yaml`.
- **Never inside** (ingest refuses, `Builds.AllowFramework` is the admin override for
  nothing): `bin/dotnet/**` (the framework rides the mod image; the manifest records
  `runtime_version` and a mismatch is `full`), `mods/*` other than `<mod>`, the
  launcher `source#` (never patched live — its change is a mod-image action).
- The assembly marked `[HostRulesModule]` MUST be in `bin/managed` (D-H9 lineage, §6.2).

Validation at ingest (facts in §9.1): zip-slip refusal (`../`, absolute, symlink
entries); required paths present; `mods.yaml` entry key == `Mod.Name` (the mod-image
contract's rule, reused); `[HostRulesModule]` assembly present and unique; declared
`PackageId`/`Version` match the nuspec *and* the declared file lists resolve to files
present; oversize → `too_large`; a second upload with the same `(PackageId, Version)`
and a different repacked content hash → refused unless forced; identical content →
idempotent `already_exists`.

---

## 3. The core: `Host.Patcher`

### 3.1 Delta primitive and why it wins (measured)

| measurement | command / how | number |
|---|---|---|
| shipped managed payload | `ls bin/release/bin/managed/*.dll` at sharp tip `c8a3f0e7`, summed | 31 dlls, **9,956,488 B** |
| brotli (q=SmallestSize, `System.IO.Compression`) | /tmp/bench probe this session | 2,776,535 B |
| zstd-19 (`ZstdSharp.Port` 0.8.8, pure managed) | same probe | 2,970,665 B (+7 %) |
| shipped natives | `bin/linux64/*.so` summed | 9,342,601 B → zstd-19 2,236,170 B |
| **byte sensitivity of IL** | `make bench` (`bench/`, this session): fixture 200 classes × 3 small static methods = **600 MethodDefs**, `big.dll` 30,208 B; change **2 method bodies** — T7.`G` gains an interpolated string, T42.`F` gains a `Math.Sqrt`/`Math.Abs` call (new names + signature blobs inserted into `#Strings`/`#Blob`, one `#US` entry appended); ~60 B of real source change | **22,476 / 30,208 B differ (74 %)** |
| delta of that change | managed `Compressor(19).LoadDictionary(base)` frame | **2,129 B** vs 4,672 B whole-file brotli / 6,470 B whole zstd |
| **why the whole file "changed"** | same harness: the `#~` stream diffs 11,332 B after only 28 common bytes; **577 of 600 MethodDef bodies moved RVAs (96 %)**; `#Strings` keeps a 1289/1412-byte prefix (Roslyn dedups + end-appends) | the format encodes *position*: one insert (a heap string, a bigger body) shifts every later offset — table rows pointing past it rewrite wholesale, and the grown body re-aligns every later body (4-byte alignment → the `.text` tail goes out of phase: 22,465-byte in-place diff, common prefix 0). The delta's entropy is the reconstruction of those shifted offsets; zstd's long-range matcher finds the shifted identical regions itself |
| **causal control: insertions are the cost** | same harness, arm C: content-only edit (T42 `42→43` same-size IL; T7 `"7"→"8"`, a `#US` *append*, no body grows, no heap entry inserted before an existing one) | content-only: **0 of 600 RVAs moved**, `#~` byte-diff **0**, delta **361 B (1.2 %)**. Heap-inserting: the 74 % / 2,129 B rows above. The 74 % is *insertion cascade*, not code change — and it is what dictionary matching already eats |
| **segmentation negative control** | same harness: split the dll into its real PE streams (`#~/#Strings/#US/#GUID/#Blob`, `.text`, `.reloc`, headers), delta each separately against the whole-file dictionary frames | **3,844 B total vs 2,129 B flat — 1.81× worse**, though the 2 edited bodies are the only real change (577/600 moved RVAs). Splitting kills cross-region redundancy (`.text` ↔ `#~` correlation), each frame pays ~30 B header + entropy-table restart, and the cascade isn't even locally confined (`.text` common prefix = 0). The four heaps together cost only **130 B** of the delta. Ruling: **whole-file content-addressing + dictionary delta, not chunked/segmented diff** |
| same-source reproducibility | two `dotnet build`s of the same source, different output dirs (`DebugType=none`) | **byte-identical (0 B)** with `Deterministic=true`. With the PDB debug directory present the same rebuild drifts 142 B (embedded output paths — the §2 nupkg contract builds to one canonical path, so it cannot vary); the sharp repo's own measured cross-dir drift was 73 B of PE `TimeDateStamp` (`0x3EDA9CF6` vs `0x37252B94`) + MVID, which §3.3's repack normalises. |
| format cross-check | CLI `zstd --patch-from` frame → managed `Decompressor.LoadDictionary+Unwrap` = MATCH; managed frame → CLI decompress = MATCH | the wire format is plain RFC 8878; no container of ours |

Decision this grounds: **frame every file with zstd-19; for a changed file prefer the
rawdict delta when it beats the whole frame** (`Builds.DeltaMaxRatio=0.9`). Brotli
loses: no dictionary primitive, so the unchanged-file dedup + delta story collapses;
the 7 % whole-file penalty is paid once (frames are content-addressed and cached) while
the delta win is per release. One codec, `Builds.ZstdLevel=19`, is a measured knob.

Every row above is asserted by `make bench` (`bench/Bench.csproj` + `fixtures/gen.{A,B,C}.cs`,
outside `Host.slnx`; exit ≠ 0 when the measured basis moves — mutation-verified: crippling
any single threshold, negating the causal control, or unloading the dictionary each turns
the run red). Why not a bespoke IL-table delta in v1: the same 74 % / 361 B pair says the
*semantic* half (which methods changed) is cheap for §3.2's analysis but useless as a wire
format — the applier would still need a metadata writer to re-emit shifted offsets, while
the dictionary applier is one streaming decode. The stronger design (exediff-style value
recovery) is §13's item with its trigger.

### 3.2 Analysis (`Analysis.cs`)

`PEReader` → per-assembly normalized fingerprint table (no third-party dependency):
MVID (excluded — always changes), `AssemblyRef[]`, all types (ns, name, attrs, base)
and methods (name, normalized signature hash via `BlobEncoder`, IL body sha256 via
`GetMethodBody` span, local-sig hash), field/property/event lists, embedded resources,
custom attributes **with the sharp repo's build-stamp attributes normalized out**
(the stamp must not read as a change; the negative control in §9.1 proves the
normalizer is actually loaded). The **semantic diff** per file pair (old fingerprint,
new fingerprint) yields `added/removed/changed types & methods`, `public_api_changed`
(any public-visible token), `deps_changed`, `rid_slot_changed`, `native_changed`,
`resource_added` — which drive the class (§5.1) and the admin changelog ("+12 types,
−40 methods changed in `SourceSharp.Server.dll`"). A second gate: if the rules-module
assembly is in the overlay its hash must equal an approved `rules_modules` row (§6.2).

### 3.3 Repack (the user's "repack the dlls" ask, adopted)

At ingest each dll is round-tripped through `System.Reflection.Metadata`:
PE header `TimeDateStamp` := 0, MVID := `sha256(normalized content)` (deterministic).
Same sources then produce **byte-identical files across machines**, which (a) makes
D-H19's "one version, one content" enforceable, (b) turns the same-source rebuild into
the dedup's free win — a rebuild costs zero bytes on the wire, and (c) keeps the
manifest's hashes stable as the cache key. Neither field is checked at load; the fact
suite applies `ildasm`-equivalent round-trip equality (fingerprint equal before and
after repack) so the repack cannot be silently wrong.

**Not done, measured:** re-sorting the heap strings. The heaps are already ~free
(§3.1: the four heaps together cost 130 B of the 2,129 B delta) and Roslyn already dedups
and end-appends (`#Strings` keeps a 1289/1412-byte prefix). The delta cost is in the
`#~` offset columns and `.text` re-alignment — a *shift* caused by insertions, and a
sorted heap has the identical shift-on-insert property (a new name lands mid-heap and
renumbers every later reference). Sorting changes the permutation, not the cost. The
one layout idea with real leverage would be gapped/stable heap slots so a rebuild
fills gaps instead of moving existing offsets — but both sides of every patch chain
must agree on gap placement (fragile), and the ceiling is the ~2 KB dictionary
matching already reconstructs. Refused for v1, same measured bar as §13's IL-delta
item. The repack stays exactly the two normalizations above.

### 3.4 Materializer (apply-to-a-new-dir)

`apply(baseDir, targetDir, manifest, frames)` — stream each frame, verify sha256
**while writing**, write `.tmp` → rename into `.staged/<id>/bin/managed/…`, unchanged
files **hardlink** from the base (same volume; measured `CreateSymbolicLink`
equivalence unnecessary on the pod's emptyDir/ext4), then the caller activates.
`current` is a symlink; activation = write `.current.new` → atomic `rename`. A corrupt
or mismatched frame leaves nothing in `current` (the D-H9 atomic-move pattern).
No full-file buffers: streaming window, no second hash pass (verify is inline).

### 3.5 Efficiency list (each measured in §9's gate table)

1. Content-addressed frames: a file never uploaded, stored or transferred twice
   (unchanged files = 0 bytes; measured: full release delta = manifest + changed
   frames only).
2. Per-side file sets: server pods never fetch client-only dlls, clients never fetch
   server-only ones (`mods.yaml` closure + `AssemblyRef` closure computed at ingest).
3. Deltas only for plausible base→target pairs within the retained window; a wrong
   base is *impossible* (content-addressed request keys, §4.3), and a broken delta
   fails closed (never half-applied).
4. O(n) streaming apply, no 32-sliding-window hashing on our side.
5. Immutable, cached, ETag'd: repeated binaries across builds are paid once.
6. Prefetch: the manifest is a few KB — a client/server can fetch it and its frames
   in the background **before** the offer (the D-H14 zero-perceived-cost pattern); the
   event then only flips the pointer.
7. Parallel bounded fetch, small-first, over the existing fastdl listener (HTTP/2,
   `Range` for resume).
8. Hardlink materialization: boot-time apply of a 20-dll build is ms of writes, not a
   re-copy of the base (the D-H6 `cp -a` already paid that once).

---

## 4. Ingest, storage, delivery

### 4.1 Storage on the data PVC (`Builds:Path` default `<dir of Data.Path>/../builds`)

```
builds/
  packages/<mod>/<version>/<sha256-of-package>.nupkg   # admin-only source of truth, re-ingestable
  frames/<sha256[:2]>/<sha256>.zst                     # zstd-19 whole-file frames, content-addressed
  deltas/<from-sha>/<to-sha>/<to-file-sha>.zst          # rawdict frame; generated lazily, immutable
  keys/                                                # signing key (created on first start)
```

mirroring `LevelStorage`'s write-by-rename and `RulesModuleRegistry.DirectoryOf`.
The DB (`Host.Data`, one migration): `builds(id, mod, version, package_sha256,
manifest_sha256, base_image_digest, runtime_version, state {staged=1, activated,
retired, quarantined}, uploaded_at, note, changelog_json)`,
`build_files(build_id, path, sha256, size, side {server, client, native}, role)`,
`build_deltas(from_build_id, to_build_id, file_sha, size)` (existence = file present).
Store shape mirrors `RulesModuleStore`.

### 4.2 Upload path

`POST /admin/builds/upload` — multipart form, the Packs page pattern
(`AntiforgeryToken` first, file last; `AdminOptions.MaxUploadBytes` reused). The
service validates (§2), repacks (§3.3), writes frames + `build_files`, computes the
semantic diff + class against every retained build, signs the manifest (§6.3), audits
`build.uploaded`. State is `staged`: **nothing runs it until activated** (admin action).
CI reaches it the same way the bake Job reaches its ingest today (`kubectl`-sidecar'ed
port-forward; a first-class CI ingest token on the internal listener is a §13 ask).

### 4.3 Download endpoints (fastdl listener, role-gated like `MapFastDl`)

```
GET /builds/<mod>/<to-version-or-latest>/manifest.json        # public; ETag = manifest sha
GET /builds/<mod>/frames/<sha256>.zst                          # whole-file frames
GET /builds/<mod>/frames/<sha256>.zst?delta_from=<base-sha>    # rawdict delta vs <base-sha> file
```

`delta_from` is validated server-side: the pair must exist in `build_deltas` (a delta
that was never generated → lazy generate for in-window pairs, else 404 → the client
falls back to the whole frame — the fallback is a *measured* arm in §9). A client
never asks for bytes it cannot verify: the target file hash is pinned in the signed
manifest it already has, so a wrong-base or corrupt delta fails the inline verify and
is refused without landing (§3.4). The nupkg has no route on this listener (fact), and
`BuildStore` lives on the **data** PVC so it can never be mistaken for the maps volume.

---

## 5. Classification, rollout, the reload seam

### 5.1 Class per build (from §3.2's diff vs the activated build *and* vs the baseline)

- **`hot`** — all of: changed dlls ∉ {`SourceSharp.Abi`, `SourceSharp.Host.Sdk`,
  `SourceSharp.Host.Contracts`, `SourceSharp.Host.Proto`}; no `public_api_changed`
  (method added/removed/renamed, signature or attrs changed, or IL of public members
  changed — the safe reading: a collectible-ALC swap shares the default context, so
  public shape or type-layout change can leave already-JITted/other-ALC code stale);
  no `deps_changed`; no native change; rules-module hash approved.
- **`restart`** — anything else in managed/native: the boundary set, a public change,
  a new dependency needing a new file, a native `.so` delta.
- **`full`** — framework (`bin/dotnet`), launcher, `mods.yaml` mod-table change, or a
  baseline mismatch → refused at ingest; this needs a mod image (§2, D-H6), not a patch.

### 5.2 Server apply (SDK)

`IHostCommands.BuildAvailable(BuildOffer)` — raised inside `Pump()` on the main thread
(the `NextLevelInfo` pattern, `Commands.cs`/`OnCommand`): `(BuildId, Version,
ManifestUrl, ManifestSha256, Signature, Kid, Kind hot|restart)`. The game:

1. may ignore it (nothing happens — no side effect until called), or call
   `session.ApplyBuildAsync(offer)`;
2. the SDK fetches manifest → verifies signature + hash → per side-file: cached frame?
   skip; delta available? fetch; else whole frame → verifies sha256 inline →
   `Materializer.apply` into `…/builds/.staged/<id>` → returns staged path;
3. the **game** performs the quiescent recycle — its existing dev-loop reload
   (`Entry.ReloadCheck` + unload/load of the collectible ALC via `GameLoadContext`) —
   and only then flips the `current` symlink. Mixed-version processes are impossible by
   construction: the pointer moves only inside the game's own pause.
4. the SDK reports: `ApplyBuildReport { build_id, manifest_sha256, outcome:
   applied_hot|applied_at_boot|refused:<reason>, loaded[] }`; the service updates
   `instances.build_id` and audits. `Booting.build_id` covers pods (§5.3).

The same staged dir serves a client: `Host.Sdk.BuildClient.DownloadAsync(url, sha,
dir)` static (pure HTTP + Host.Patcher; the client is in the sharp repo, talks to
fastdl only, R11-clean like the bz2 fetch) applies the **client file set** at the menu;
the game server relays the offer to players over its own channel (a §12 ask — the host
does not own in-game UI).

### 5.3 Pods (the `restart` half, and the boot path for everything)

`Builds.Rollout` = `manual | canary | active`. Activation is an admin action (§8); it
sets the fleet assignment. `GamePodBuilder.Build` then, between the `mod` and
`fetch-level` init containers:

```
apply-build — image = o.EngineImage, ["/opt/sourcesharp/patch-cli.dll", "apply-build"]
  env: SOURCESHARP_HOST_INTERNAL_MAPS-style internal URL (Builds.InternalUrl),
       SOURCESHARP_BUILD=<build id>, SOURCESHARP_BUILD_KEYS=<kid:pem,…> (config)
  mounts: GameVolume at /game
```

it fetches the manifest + frames for that build from the **internal listener** (pod
network, no public hop, like `fetch-level`), materializes
`/game/bin/managed/… ← builds/current` hardlinked over the mod image's copy, and
verifies the whole tree against the manifest before exiting 0; non-zero →
`Builds.OnApplyFailure=fallback_baseline` leaves the unpatched `cp -a` tree (the
`mod` init already ran) + audit `build.fallback` + the pod boots baseline, the admin
sees `N pods on baseline after M apply failures`. The CLI is baked into the engine
image (`deploy/Dockerfile.engine`, beside `game-entrypoint.sh`) — no extra runtime:
the pods already ship `bin/dotnet` via the mod volume's CoreCLR host.

Canary: activating with `Rollout=canary` assigns only to the next `Builds.Canary` (1)
instance creations; their `Booting.build_id`/`ApplyBuildReport` within
2 × `Instances.BootTimeout` releases the assignment to the fleet, else auto-`rollback`
(assignment reverted, audit `build.canary_failed`). Rollback is reassignment only —
the old build's frames are retained (D-H26) and the machinery is the same, reversed.

### 5.4 Client gate

`PlayerJoinedRequest.client_build_id` (additive proto field; none exists today — the
only client version today is the UDP product string, `net-protocol.md` §wire). The
server forwards it from its connected clients at join; the service compares against
`Builds.MinClientBuild` (semver) and answers `PlayerJoinedResponse {allowed=false,
reason="build <v> is too old; latest <v>, get it from <fastdl>/builds/<mod>/latest/manifest.json"}`.
Unknown/empty (old clients): allowed, audited `build.client_unknown` — the admin's
client-builds table (§8) shows the fleet before enforcement flips on. Enforcement at
join, never mid-game (no kick without the party notice; that stays §13).

---

## 6. Consistency with the existing subsystems

### 6.1 Listener roles
Every new endpoint declares `.On(...)` in `ServiceComposition.MapDescentService` or it
404s everywhere (the `Listeners.cs` gate): manifest/frames on `FastDl`; the internal
build-fetch on `Internal`; upload + activation actions on `Admin`. A fact mirrors
`AdminEndpointFacts`: build endpoints must 404 on the wrong roles.

### 6.2 The rules module is now a lineage, not a stray upload
The build's managed set includes the `[HostRulesModule]` assembly; at activation the
service compares its content hash with the approved `rules_modules` row (§1.2
approval): mismatch or unapproved → activation **refused** (`build.needs_module`,
audit) — which closes the open hole where unapproved rules code could ride in inside a
mod build. Conversely the manifest's recorded hash is what D-H9's `Announce` must see
at boot: `Booting.build_id` + `Announce` + the manifest form the three-way check
(pod reports build → build's manifest pins module hash → announced hash matches),
audit `build.module_mismatch` + refuse-to-route on failure.

### 6.3 Signing
The service holds an ECDSA P-256 key (`keys/`, generated on first start if absent); it
signs the canonical manifest bytes (RSA/ECDSA-P256-SHA256, BCL — no new deps, R15
compatible). The manifest carries `kid`; verifiers (SDK, patch-cli, admin) check
against `Builds.TrustedKeys` (`kid → PEM` config; empty = refuse). Self-trust: the
public keys are config, the file hashes are the content's own — a MITM that cannot
forge a manifest cannot forge either. Key rotation = add kid; removal of a still-used
kid is refused by the admin action.

### 6.4 What is *not* changed
D-H15's `loaded` report stays information. The mod image (D-H6) is unchanged — the
golden baseline and the fallback. The bake/pool machinery never sees builds.

---

## 7. Proto additions (`proto/game.proto`; SDK + contract versions bump together)

```
message BuildAvailable { string build_id = 1; string version = 2; string manifest_url = 3;
                         bytes manifest_sha256 = 4; bytes signature = 5; string kid = 6;
                         BuildKind kind = 7; }          // HOT | RESTART
ServerCommand += BuildAvailable build_available = 22;
BootingRequest += string build_id = 7;
PlayerJoinedRequest += string client_build_id = 4;
message BuildAppliedReport { string request_id = 1; string build_id = 2;
                             bytes manifest_sha256 = 3; string outcome = 4;
                             repeated LoadedModule loaded = 5; }
InstanceService += rpc ApplyBuild(BuildAppliedReport) returns (Ack);
```

The fake must express all of it (the SDK-completeness rule): `Host.FakeGame` gains a
control RPC `PatchTo(build_id)` that drives the exact same `ApplyBuildAsync` path, and
`FakeGameServer` keeps a `Builds` log the gates assert on.

---

## 8. Config (`ServiceOptions.Builds`) and the admin page

| key | default | meaning |
|---|---|---|
| `Enabled` | true | subsystem on/off |
| `Path` | `<data>/../builds` | store root |
| `Mod` | — (validated == `Mod.Name`) | package id suffix |
| `MaxUploadBytes` | 200 MiB | upload cap |
| `KeepVersions` | 8 | retained blobs |
| `DeltaWindow` | 5 | lazy-delta reach |
| `ZstdLevel` | 19 | frame level (measured knob) |
| `DeltaMaxRatio` | 0.9 | prefer whole frame past this |
| `RequireApproval` | true | activation gate (also §6.2's module check) |
| `Rollout` | manual | manual / canary / active |
| `Canary` | 1 | canary pod count |
| `MinClientBuild` | "" | join gate semver |
| `TrustedKeys` | {} | `kid → PEM` (verifiers) |
| `InternalUrl` | — | pod-side fetch base |
| `OnApplyFailure` | fallback_baseline | `fail` is the other value |

`Builds:*` joins `ServiceOptionsValidator` (absolute http `InternalUrl`, positive
windows, semver `MinClientBuild`). `appsettings.json` + `LocalProfile` gain the
`builds/` directory. Admin: **Builds page** mirroring `Modules.razor` — version,
uploader, size, class chip (`hot`/`restart`/`full`), changelog (types/methods per
assembly, `public_api_changed` warning), state, per-version the instances/clients
running it (from `Booting.build_id` + reports); actions upload (the Packs form),
activate (confirm shows class + canary), rollback, quarantine (pods fall back to
baseline on recreate), retire (GC-eligible), re-verify (re-hash from store).
`GET /admin/export/builds.csv` + `AdminCsv.Tables`.

---

## 9. Tests and gates

### 9.1 `Host.Patcher.Tests` (the tier that carries this feature)

Properties: apply(base, delta) == target for randomized mutations (body edit, type
add/remove, resource add, method shift) — including the **negative control**: a delta
generated against a *different* base must fail inline verify, and the unpatched
request must be *accepted* first (prove the setup took effect). Determinism: same
inputs → byte-identical delta and manifest (they are cache keys). Repack: fingerprint
invariance + same-source-two-dirs byte-equality (breaks today, passes after — the
measured 73-byte fact is the before-arm). Class table: body-only → `hot`; public
method added → `restart`; AssemblyRef added → `restart`; native changed → `restart`;
framework present → refuse; mods.yaml changed → `full`; stamp-attribute-only → `hot`
**and** the non-normalized analysis sees it as changed (the negative control again).
Zip-slip / traversal / symlink-entry / oversize refusals. Corrupt/truncated frame →
refused mid-stream, nothing on disk. Hardlink materialization: `FileLinkCount` > 1 on
an unchanged file, and an interrupted apply leaves `current` untouched.

### 9.2 Per-lane facts

`Host.Data.Tests`: migration + store round-trips, audit rows (`build.uploaded`,
`.activated`, `.rollback`, `.quarantined`, `.fallback`, `.canary_failed`,
`.module_mismatch`, `.client_unknown`), upload idempotency (`package_sha256` replay),
GC keep-N-by-query with a live-assignment pin (count-in = count-out: every retained
blob is referenced; an orphan is a bug). `Host.Instances.Tests`: pod spec —
`apply-build` init container present iff assigned, ordered between `mod` and
`fetch-level`, env/args exact; baseline-digest mismatch refuses creation (first show
the same input *with* a matching digest accepted). `Host.Sdk.Tests` (SdkHarness): the
offer arrives on `Pump()` only; ignoring it changes nothing; apply → staged dir →
report, with the fake asserting the report; bad signature / unknown kid → refused,
nothing on disk; delta-missing → the whole-frame fallback observed via the fake
fastdl's request log (positive arm: it *asked*); concurrent offers coalesce to
newest. `Host.Admin.Tests`: page/action dispatch (quarantined cannot activate), role
gating. Service facts with `FakeGameHost`: upload → activate (canary) → fake applies
→ row + audit flips; poisoned build → canary auto-rollback observed.

### 9.3 Live gate `live/h10.sh` (H10's proof; `TIER=fake` then `real`)

Fixture builder (`tests/fixtures/BuildFixture.*`, committed): builds two tiny
nupkgs differing in exactly one method body. Upload via the admin listener →
activate hot → assert **hash change proves reload, pod-uid invariance proves it
wasn't a recreate** (`BuildApplied` reports new manifest sha; instance uid unchanged;
before ≠ after). Then crash-style: delete pod, recreated pod boots with
`Booting.build_id` (init container arm). Budget table (stamp tip + exit codes):

| measure | how | budget |
|---|---|---|
| ingest of full build (~40 MB) | timer around upload at `TIER=real` | < 20 s |
| N=8×7 pairwise deltas, one build | worker log counts + bytes | < 60 s |
| per-patch fleet bytes | fastdl access log per pod | manifest + changed frames only; ≤ 15 % of whole payload for a code-only change (the 74 % fact says whole-file would be ~100 %) |
| server apply | timer in fake/real | < 2 s LAN |
| pod-boot delta from apply | init-container duration | < 3 s |
| delta size, 2-method change | fixture | < 5 KB (measured ~2.2–3.5 KB) |

A check that cannot fail is not evidence: the gate first uploads an identical-content
package (expect 0 bytes fetched, `already_exists`), and poisons one delta (expect
refusal + fallback baseline + audit).

---

## 10. Efficiency budget as a contract

The user asked for minimum download; the plan's numbers (all reproducible, §3.1):
code-only release to a pod already on the baseline ≈ manifest (~2–5 KB) + one delta
per changed dll (~2–4 KB each) — the fixture's 2-method change moved 22 KB of dll
*bytes* for a 3 KB delta and 0 bytes of the other 30 dlls. The full payload (2.97 MB
zstd-19) is the cold path only. Repeat upgrades skip cached frames by ETag. The
budget is a gate table (§9.3), not an aspiration.

---

## 11. Lanes and order

Lane **P** (new): `Host.Patcher` + tests + patch-cli + the contract doc.
Order: **H10a = P** (core, pure facts, no cluster); then **D** (proto + `Host.Data`
tables + `Host.Builds` store/endpoints + signing + SDK event/report/`BuildClient`) and,
serialized behind D's proto (the contract rule), **I** (pod builder + rollout/canary
state machine) and **A** (Builds page) in parallel. `make pack` + `pack-check` keep
proving the packed SDK (now with `Host.Patcher.dll` inside) restores and consumes.
H10 gate = §9.3.

## 12. Asks of the sharp repo (TF2-plan side)

1. `make host-pack <mod> <version>` producing the §2 nupkg (deterministic zip order,
   the exact layout; `SOURCE_SHARP_ROOT` stays out of this repo's build).
2. A reload entry point callable by the SDK after staging: recycle the side's
   collectible ALC quiescently (the dev-loop reload, host-triggered), and the client's
   at-menu apply of `BuildClient`'s staged dir.
3. Announce the client's build id (from the staged dir / loaded set) into
   `PlayerJoined`, and relay the offer notice to players over the game channel.

## 13. Open / later

CI ingest token on the internal listener (mirroring the bake Job); mid-game forced
client update with a party notice; TLS/authenticated fastdl (until then: hashes +
signature are the integrity story, `https` is not trusted here for a reason — plan
§12's TLS item); a `full_update` path that requests a *new mod image* from the admin
instead of refusing; metrics (`build.applied`, deltas served, bytes per release).

**The IL-exediff upgrade** (Baker/Manber/Muth '99, *Compressing Differences of
Executable Code* — the exediff paper): pre-match with a lossy transform (IL bodies →
opcode-only sequences, operands stripped), then *value recovery* so secondary changes
are recomputed by the applier instead of shipped. Its recovery schemes are exactly our
ECMA-table problem — `TranslateAddress` is the `MethodDef.Offset` column under known
body insertions, `EqualValue`/`CloseValue` are heap-offset columns under a known
per-insertion delta — and we are the compiler-side generator the paper wished it had
(it left that as "further research"). Deferred because our baseline is not 1999
`bindiff`: dictionary-LZ already performs the shift-absorption half (§3.1's 74 %-byte
/ 2,129 B-delta gap *is* value recovery done by the codec). The measured floor is the
A→C arm — **361 B** for the same two edits without the insertion cascade — so the
headroom is ~2.1 KB → ~0.4–1 KB per changed dll, a few KB on a 10-dll release — against a bespoke
container plus a deterministic differ/applier pair (their self-tuning alignment loop
must tie-break identically on both sides) whose bugs ship silently to every client.
**Trigger to adopt:** a measured release exceeds §10's per-release byte budget, or a
slow-link client target appears. Then it is a delta-format version bump, the manifest
pinning both codec ids so an old applier never sees a new frame kind.
