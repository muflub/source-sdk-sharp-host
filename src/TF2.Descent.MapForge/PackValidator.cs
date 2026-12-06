using System.Diagnostics;
using System.Text.Json;
using SourceSharp.Host.Abstractions;
using SourceSharp.Host.Contracts;
using SourceSharp.MapTools.Nav;
using SourceSharp.MapTools.Rooms;

namespace TF2.Descent.MapForge;

/// <summary>
/// §9.4's validation of a pack on its way in (an upload or a bake's POST), as library calls:
/// it opens with the tools' pack reader; its namespace is the library key; the mod is the
/// service's and library.json names it; every room passes lint from the pack's own metadata;
/// every room fits the engine's entity budget on its own; and a trial link of one small fixed
/// level succeeds. Every problem is reported, not only the first.
/// </summary>
public sealed class PackValidator(string mod, int depths, LinkSettings? link = null) : IPackValidator
{
    readonly LinkSettings _link = link ?? new LinkSettings();

    public const string Corrupt = "corrupt";
    public const string WrongMod = "wrong_mod";
    public const string WrongLibrary = "wrong_library";
    public const string Lint = "lint";
    public const string Budget = "entity_budget";
    public const string TrialLink = "trial_link";

    /// <summary>
    /// The trial level: the tools' generator, seed 1, 2 × 2, over the pack's rooms (fixed per library and pack), at
    /// the shallowest depth they serve (<see cref="TrialDepth"/>).
    /// </summary>
    public const int TrialSeed = 1, TrialSize = 2;

    public async Task<PackInspection> ValidateAsync(PackCandidate c, CancellationToken ct = default)
    {
        var problems = new List<string>();
        var report = new Dictionary<string, object?> { ["mod"] = c.Mod, ["library"] = c.Library };
        if (c.Mod != mod) problems.Add($"{WrongMod}: the pack is for mod '{c.Mod}'; this service hosts '{mod}'");

        OpenPack pack;
        try
        {
            pack = await OpenPack.OpenAsync(c.Path, c.Library, requireNamespace: true, ct);
        }
        catch (MapCompileFailure e)
        {
            problems.Add($"{WrongLibrary}: {e.Message}");
            return Done(problems, report, null, null, [], TimeSpan.Zero);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            problems.Add($"{Corrupt}: the tools' pack reader refused it: {e.Message}");
            return Done(problems, report, null, null, [], TimeSpan.Zero);
        }

        await using (pack)
        {
            var packId = pack.PackGuid?.ToString("D") ?? "";
            var version = MapIdentity.LibraryVersion(pack.Space!.VmfSha256, c.LibraryJson);
            report["packId"] = packId;
            report["libraryVersion"] = version;
            report["rooms"] = pack.Names;

            // Lint from the pack's own metadata: its rooms, their entity classes and local names.
            IReadOnlyDictionary<string, RoomEntityCounts> counts;
            IReadOnlyDictionary<string, RoomNameSummary> names;
            IReadOnlyDictionary<string, IReadOnlySet<string>> pois;
            try
            {
                counts = await RoomPack.ReadEntityCountsAsync(pack.Stream, pack.Index, ct);
                names = await RoomPack.ReadNameSummariesAsync(pack.Stream, pack.Index, ct);
                pois = await PoiTypesAsync(pack, ct);
            }
            catch (Exception e) when (e is LinkException or InvalidDataException or IOException)
            {
                problems.Add($"{Corrupt}: {e.Message}");
                return Done(problems, report, packId, version, [], TimeSpan.Zero);
            }
            var facts = pack.Names.Select(n =>
            {
                var markers = new HashSet<string>(StringComparer.Ordinal);
                if (counts.TryGetValue(pack.PackName(n), out var cnt)) foreach (var k in cnt.Classes) markers.Add(k.ClassName);
                if (names.TryGetValue(pack.PackName(n), out var nm)) foreach (var l in nm.LocalNames) markers.Add(l);
                if (pois.TryGetValue(pack.PackName(n), out var pt)) markers.UnionWith(pt);
                return new RoomFacts(n, null, markers, RoleKnown: false);
            }).ToList();
            var findings = MapForgeLint.GameRules(c.LibraryJson, facts, mod, depths);
            report["lint"] = findings.Select(f => f.ToString()).ToList();
            report["notChecked"] = MapForgeLint.NotChecked;
            problems.AddRange(findings.Select(f => $"{Lint}: {f}"));

            // Entity budget: every room must fit the engine's edict budget on its own.
            var reserve = LevelEntityBudget.ReserveFor(new LevelLinkOptions(), pack.Options);
            var table = EntityClassTable.Default;
            var perRoom = new Dictionary<string, long>();
            foreach (var n in pack.Names)
            {
                if (!counts.TryGetValue(pack.PackName(n), out var cnt))
                {
                    problems.Add($"{Budget}: room '{n}' has no entity counts in the pack; rebake it");
                    continue;
                }
                var one = LevelEntityBudget.Check([(n, cnt)], reserve, table);
                perRoom[n] = one.Edicts;
                if (one.Edicts > one.Budget) problems.Add($"{Budget}: room '{n}' alone needs {one.Edicts} edicts of a budget of {one.Budget}");
            }
            report["entities"] = perRoom;

            var rooms = RoomsFor(c.LibraryJson, pack.Names);
            var trial = TimeSpan.Zero;
            if (problems.Count == 0)
            {
                var sw = Stopwatch.StartNew();
                var dir = Path.Combine(Path.GetTempPath(), "mapforge-trial-" + Guid.NewGuid().ToString("N"));
                try
                {
                    var larger = OnlyLarger(rooms, "start") || OnlyLarger(rooms, "stairs");
                    var link = larger ? _link with { Transitions = false } : _link;
                    report["trialTransitions"] = larger
                        ? "off: the library's up or down rooms are all larger than one cell, which the tools' generator leaves out"
                        : link.Transitions ? "on" : "off";
                    var request = new LinkRequest($"{mod}-trial-{c.Library}", TrialDepth(rooms), 0, TrialSeed, c.Library, c.Path, null, dir)
                    {
                        UpMap = "trial-up", DownMap = "trial-down", GeneratedRows = TrialSize, GeneratedColumns = TrialSize, Rooms = rooms,
                    };
                    var yaml = await LinkedMapCompiler.LevelFileAsync(pack, request, link, ct);
                    var level = LevelYaml.Parse(yaml, request.MapName);
                    var (_, _, _, log) = await PackLinker.LinkAsync(pack, level, System.Text.Encoding.UTF8.GetBytes(yaml), request.MapName, dir, link, ct);
                    report["trialLevel"] = yaml;
                    report["trialLog"] = log;
                }
                catch (MapCompileFailure e) { problems.Add($"{TrialLink}: {e.Message}"); }
                catch (LevelFileException e) { problems.Add($"{TrialLink}: {e.Message}"); }
                finally
                {
                    trial = sw.Elapsed;
                    if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
                }
                report["trialLinkMs"] = (long)trial.TotalMilliseconds;
            }
            return Done(problems, report, packId, version, rooms, trial);
        }
    }

    /// <summary>
    /// Each room's points of interest by type, from its navigation (turn 0): the tools compile an
    /// <c>info_poi</c> into the room's nav and strip the entity, so its <c>poi_type</c> (a marker
    /// library.json names) is in no entity count. A room without navigation has none.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, IReadOnlySet<string>>> PoiTypesAsync(OpenPack pack, CancellationToken ct)
    {
        var result = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        foreach (var entry in pack.Index.Entries)
        {
            if (entry.Find(RoomNavSection.Tag(0)) is not { } section) continue;
            var bytes = await RoomPack.ReadSectionAsync(pack.Stream, pack.Index, section, ct);
            if (RoomNavSection.Read(bytes) is not { } nav) continue;
            result[entry.Name] = nav.Pois.Select(p => p.Type).ToHashSet(StringComparer.Ordinal);
        }
        return result;
    }

    /// <summary>
    /// The depth the trial level is linked at: the shallowest any room serves, so a library built for one
    /// depth (a game's per-depth library, every room at [n, n]) links its own rooms; 1 when none says.
    /// </summary>
    public static int TrialDepth(IReadOnlyList<RoomInfo> rooms) => rooms.Count == 0 ? 1 : Math.Max(1, rooms.Min(r => r.MinDepth));

    /// <summary>
    /// Whether the rooms tagged <paramref name="tag"/> exist and are all larger than one cell. The tools'
    /// generator (the trial's layout) leaves larger rooms out, so it cannot place that role from such a
    /// library (a boss depth's arrival and exit, plan X2): the trial level links the library's rooms of one
    /// cell without transitions. A real level of it is laid by the rules module (D-H7), which places them.
    /// </summary>
    public static bool OnlyLarger(IReadOnlyList<RoomInfo> rooms, string tag)
    {
        var tagged = rooms.Where(r => r.Tags.Contains(tag)).ToList();
        return tagged.Count > 0 && tagged.All(r => r.CellsX * r.CellsY > 1);
    }

    static IReadOnlyList<RoomInfo> RoomsFor(string? json, IReadOnlyList<string> names)
    {
        if (json is null) return [];
        try
        {
            var set = names.ToHashSet(StringComparer.Ordinal);
            return LibraryManifest.Parse(json).RoomInfos().Where(r => set.Contains(r.Name)).ToList();
        }
        catch (InvalidDataException) { return []; }
    }

    static PackInspection Done(List<string> problems, Dictionary<string, object?> report, string? packId, string? version,
        IReadOnlyList<RoomInfo> rooms, TimeSpan trial)
    {
        report["ok"] = problems.Count == 0;
        report["problems"] = problems;
        return new PackInspection(problems, packId, version, rooms, JsonSerializer.Serialize(report), trial);
    }
}
